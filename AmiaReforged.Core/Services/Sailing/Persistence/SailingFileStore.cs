using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AmiaReforged.Core.Models.Sailing;
using Anvil.API;
using Anvil.Services;
using NLog;

namespace AmiaReforged.Core.Services.Sailing;

/// <summary>Sailing-owned durable files. No database/schema changes or native calls occur during I/O.</summary>
[ServiceBinding(typeof(SailingFileStore))]
public sealed class SailingFileStore
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();
    private string? _rootDirectory;
    public string RootDirectory => _rootDirectory ??
        throw new InvalidOperationException("Sailing file storage is not initialized until the module is loaded.");

    public SailingFileStore(ShipPersistenceOptions options)
    {
        // Explicit/test paths and non-file backends require no native server.
        if (options.DataDirectory != null || options.Backend != SailingPersistenceBackend.Files)
            _rootDirectory = Path.GetFullPath(options.DataDirectory ?? Path.Combine(AppContext.BaseDirectory, "sailing"));
    }

    internal void InitializeModule()
    {
        // Resolve once on the module-load main thread, never on a file worker.
        _rootDirectory ??= Path.GetFullPath(Path.Combine(NwServer.Instance.UserDirectory, "sailing"));
    }

    private static string Key(string identity) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    private string ShipPath(string identity) => Path.Combine(RootDirectory, "ships", Key(identity) + ".json");
    private string ChartDirectory(string account) => Path.Combine(RootDirectory, "charts", Key(account));

    public async Task<SavedShipState?> LoadShip(string identity)
    {
        SavedShipState? saved = await Read<SavedShipState>(ShipPath(identity)).ConfigureAwait(false);
        if (saved != null && saved.ShipId != identity)
            throw new InvalidDataException("Ship file identity does not match its storage key.");
        return saved;
    }

    public Task SaveShip(SavedShipState snapshot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshot.ShipId);
        return Write(ShipPath(snapshot.ShipId), snapshot);
    }

    public async Task<IReadOnlyCollection<SavedShipState>> LoadShips()
    {
        string directory = Path.Combine(RootDirectory, "ships");
        string[] paths;
        try { paths = Directory.GetFiles(directory, "*.json"); }
        catch (DirectoryNotFoundException) { return []; }
        List<SavedShipState> saved = [];
        foreach (string path in paths)
        {
            try
            {
                SavedShipState? ship = await Read<SavedShipState>(path).ConfigureAwait(false);
                if (ship == null || string.IsNullOrWhiteSpace(ship.ShipId) || ShipPath(ship.ShipId) != path)
                    throw new InvalidDataException("Invalid saved ship identity.");
                saved.Add(ship);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                // Known fleet ships are subsequently loaded by identity and remain
                // gated if corrupt. One unknown corrupt contact must not block them all.
                Log.Error(ex, "Invalid sailing ship file {0}; file was left untouched.", Path.GetFileName(path));
            }
        }
        return saved;
    }

    public Task<MaritimeEconomyState?> LoadEconomy() => Read<MaritimeEconomyState>(Path.Combine(RootDirectory, "economy", "maritime-v1.json"));
    public Task SaveEconomy(MaritimeEconomyState state) => Write(Path.Combine(RootDirectory, "economy", "maritime-v1.json"), state);

    public Task SaveChart(SavedChartDiscovery snapshot) => Write(
        Path.Combine(ChartDirectory(snapshot.AccountKey), Key(snapshot.AreaResRef.ToLowerInvariant()) + ".json"), snapshot);

    public async Task<IReadOnlyCollection<SavedChartDiscovery>> LoadCharts(string account)
    {
        string directory = ChartDirectory(account);
        string[] paths;
        try { paths = Directory.GetFiles(directory, "*.json"); }
        catch (DirectoryNotFoundException) { return []; }
        List<SavedChartDiscovery> saved = [];
        foreach (string path in paths)
        {
            SavedChartDiscovery? chart = await Read<SavedChartDiscovery>(path).ConfigureAwait(false);
            if (chart == null || chart.AccountKey != account || !chart.IsValid() ||
                path != Path.Combine(directory, Key(chart.AreaResRef.ToLowerInvariant()) + ".json"))
                throw new InvalidDataException("Invalid chart discovery file; existing discovery will not be overwritten.");
            saved.Add(chart);
        }
        return saved;
    }

    // Learned treasure maps: one file per character, kept apart from the chart files (LoadCharts reads every file there).
    private string TreasureMapPath(string character) => Path.Combine(RootDirectory, "treasure-maps", Key(character) + ".json");

    public async Task<TreasureMapBook?> LoadTreasureMaps(string character)
    {
        TreasureMapBook? book = await Read<TreasureMapBook>(TreasureMapPath(character)).ConfigureAwait(false);
        if (book != null && book.CharacterKey != character)
            throw new InvalidDataException("Treasure map file identity does not match its storage key.");
        return book;
    }

    // Every treasure map dock read on this server. Loaded at module load, before ships are restored, so a ship stored
    // at a map dock stays there after a restart. Read synchronously: one small file, once.
    private string TreasureDockPath => Path.Combine(RootDirectory, "treasure-maps", "docks.json");

    public List<IslandLocation>? LoadTreasureDocks()
    {
        if (!File.Exists(TreasureDockPath)) return null;
        return JsonSerializer.Deserialize<List<IslandLocation>>(File.ReadAllBytes(TreasureDockPath))
            ?? throw new InvalidDataException("Treasure dock file is empty.");
    }

    public Task SaveTreasureDocks(List<IslandLocation> docks) => Write(TreasureDockPath, docks);

    public Task SaveTreasureMaps(TreasureMapBook book)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(book.CharacterKey);
        return Write(TreasureMapPath(book.CharacterKey), book);
    }

    private static async Task<T?> Read<T>(string path) where T : class
    {
        // Open first so access errors cannot masquerade as an absent snapshot.
        FileStream stream;
        try { stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, true); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        await using (stream)
            return await JsonSerializer.DeserializeAsync<T>(stream).ConfigureAwait(false)
                ?? throw new InvalidDataException("Saved sailing data is empty.");
    }

    private static Task Write<T>(string path, T snapshot)
    {
        // Own the complete bytes before scheduling disk work.
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot);
        return Task.Run(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes);
                    stream.Flush(flushToDisk: true);
                }
                // Same-directory rename publishes a whole snapshot. Failed writes
                // leave the last committed destination intact.
                File.Move(temporary, path, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        });
    }
}
