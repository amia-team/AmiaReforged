using System.Globalization;
using AmiaReforged.Core.Models.Sailing;
using Anvil.API;
using Anvil.API.Events;
using Anvil.Services;
using NLog;

namespace AmiaReforged.Core.Services.Sailing;

/// <summary>
/// Treasure maps: an item tagged SAILING_TMAP is read (used) to teach its spot to the reader's character for good.
/// The chart shows every map known by anyone aboard as a drawn red X. A ship stopped at the spot arrives:
/// dock (a real port: store the ship at TMAP_SHIPYARD, land at TMAP_LANDING; only for a stopped ship with a knower aboard), fishing (message; odds bonus once fishing exists), monster (creatures on deck,
/// once per character). Treasure maps are shown but have no arrival yet. Saved per character to files.
/// </summary>
[ServiceBinding(typeof(TreasureMapService))]
public sealed class TreasureMapService : IDisposable
{
    public const string MonsterTag = "SAILING_TMAP_MONSTER";
    public const string DeckSpawnTag = "SAILING_DECK_SPAWN";
    private static readonly TimeSpan MonsterDelay = TimeSpan.FromSeconds(4);
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();
    private readonly TreasureMapLedger _ledger = new();
    private readonly PhysicalShipService _physical;
    private readonly SailingFileStore _files;
    private readonly bool _saving;
    private readonly HashSet<string> _loaded = new(StringComparer.Ordinal);
    private readonly HashSet<string> _loading = new(StringComparer.Ordinal);
    private readonly HashSet<string> _broken = new(StringComparer.Ordinal);
    private readonly CoalescingSaveQueue<string, TreasureMapBook> _saves = new();
    private readonly Dictionary<string, (string Area, float X, float Y, float Z)> _landings = new(StringComparer.Ordinal);
    private readonly IslandService _islands;
    // Every dock map read on this server, saved to treasure-maps/docks.json and registered as ports at module load.
    private readonly List<IslandLocation> _docks = [];
    private bool _docksBroken;
    private NwModule? _module;
    private bool _cleaned;

    /// <summary>A newly read dock map became a port: its shipyard needs hooking up.</summary>
    public event System.Action? DockRegistered;
    private bool _disposed;

    public TreasureMapService(PhysicalShipService physical, SailingFileStore files, ShipPersistenceOptions options, IslandService islands)
    {
        _physical = physical; _files = files; _islands = islands;
        islands.Usable = (ship, dock) => dock.RequiresMap is { } id && _ledger.CanUseDock(ship, id);
        _saving = options.Enabled && options.Backend != SailingPersistenceBackend.Disabled;
    }

    public TreasureMapLedger Ledger => _ledger;

    internal void InitializeModule(NwModule module)
    {
        if (_disposed || _module != null) return;
        module.OnActivateItem += HandleActivate;
        _module = module;
        LoadDocks(); // Before ships are restored (HelmService initializes before the fleet bootstrap).
    }

    // ------------------------------------------------------------------ dock ports

    private void LoadDocks()
    {
        if (!_saving) return;
        List<IslandLocation>? saved;
        try { saved = _files.LoadTreasureDocks(); }
        catch (Exception ex)
        {
            _docksBroken = true; // Never overwrite a dock file that could not be read.
            Log.Error(ex, "Treasure dock file could not be read; it was left untouched. Ships stored at map docks will be moved to Southport.");
            return;
        }
        foreach (IslandLocation dock in saved ?? [])
        {
            if (dock == null || !TreasureMapLedger.ValidDock(dock)) { Log.Warn("A saved treasure dock is invalid and was skipped."); continue; }
            if (_islands.RegisterMapDock(dock)) _docks.Add(dock);
        }
        Log.Info("Treasure map docks registered: {0}.", _docks.Count);
    }

    private void SaveDocks()
    {
        if (!_saving || _docksBroken) return;
        var snapshot = _docks.Select(d => new IslandLocation
        {
            Id = d.Id, Name = d.Name, OceanArea = d.OceanArea, OceanX = d.OceanX, OceanY = d.OceanY, DockRadius = d.DockRadius,
            LandingArea = d.LandingArea, LandingX = d.LandingX, LandingY = d.LandingY, LandingZ = d.LandingZ,
            ShipyardTag = d.ShipyardTag, RequiresMap = d.RequiresMap
        }).ToList();
        _ = _dockSaves.Enqueue("docks", snapshot, async docks =>
        {
            try { await _files.SaveTreasureDocks(docks).ConfigureAwait(false); return true; }
            catch (Exception ex) { Log.Error(ex, "Treasure dock save failed."); return false; }
        });
    }

    private readonly CoalescingSaveQueue<string, List<IslandLocation>> _dockSaves = new();

    private void RegisterDock(TreasureMap map)
    {
        string id = TreasureMapLedger.DockIdPrefix + map.Id;
        if (Landing(map.Landing!) is not { } landing) return; // Logged; the map still shows its X.
        if (_docks.FirstOrDefault(d => d.Id == id) is { } known)
        {
            // First reading wins the sea spot. Reading it again picks up a moved landing waypoint or a new shipyard tag.
            if (known.LandingArea == landing.Area && known.LandingX == landing.X && known.LandingY == landing.Y &&
                known.LandingZ == landing.Z && known.ShipyardTag == map.Shipyard) return;
            known.LandingArea = landing.Area; known.LandingX = landing.X; known.LandingY = landing.Y; known.LandingZ = landing.Z;
            known.ShipyardTag = map.Shipyard;
            SaveDocks();
            Log.Info("Treasure dock {0} landing updated.", map.Id);
            DockRegistered?.Invoke();
            return;
        }
        if (_islands.GetIslands().Any(i => string.Equals(i.Id, id, StringComparison.Ordinal))) return;
        if (!NwObject.FindObjectsWithTag<NwPlaceable>(map.Shipyard!).Any(p => p.IsValid &&
                string.Equals(p.Area?.ResRef, landing.Area, StringComparison.OrdinalIgnoreCase)))
            Log.Warn("Treasure dock {0}: no shipyard placeable tagged {1} in the landing area {2}; docking there will be refused.",
                map.Id, map.Shipyard, landing.Area);
        var dock = TreasureMapLedger.DockFor(map, landing);
        if (!_islands.RegisterMapDock(dock)) return;
        _docks.Add(dock);
        SaveDocks();
        Log.Info("Treasure dock {0} registered at {1} ({2}, {3}).", map.Id, map.AreaResRef, map.X, map.Y);
        DockRegistered?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_module != null) _module.OnActivateItem -= HandleActivate;
        try
        {
            if (!_saves.FlushAsync().Wait(TimeSpan.FromSeconds(10))) Log.Error("Timed out writing treasure maps during shutdown.");
            if (!_dockSaves.FlushAsync().Wait(TimeSpan.FromSeconds(10))) Log.Error("Timed out writing treasure docks during shutdown.");
        }
        catch (Exception ex) { Log.Error(ex, "Treasure map shutdown flush failed."); }
    }

    // ------------------------------------------------------------------ reading

    private void HandleActivate(ModuleEvents.OnActivateItem evt)
    {
        try
        {
            if (evt.ActivatedItem is not { IsValid: true } item || item.Tag != TreasureMapRules.ItemTag) return;
            if (!evt.ItemActivator.IsLoginPlayerCharacter(out NwPlayer? player)) return;
            Read(player, item);
        }
        catch (Exception ex) { Log.Error(ex, "Reading a treasure map failed."); }
    }

    private void Read(NwPlayer player, NwItem item)
    {
        if (!TreasureMapRules.TryParse(key => Local(item, key), out TreasureMap? map, out string error))
        {
            player.SendServerMessage("The map is smudged and unreadable.");
            Log.Warn("Treasure map {0} ({1}) is not set up correctly: {2}", item.Tag, item.ResRef, error);
            return;
        }
        string character = MaritimeIdentity.Character(player);
        EnsureLoaded(character);
        if (map!.Kind == TreasureMapKind.Dock) RegisterDock(map);
        if (_ledger.Learn(character, map!) == TreasureMapLearn.Known)
        { player.SendServerMessage($"You already know the way to {map!.Name}."); return; }
        player.SendServerMessage($"You study the map. {map!.Name} is now marked on your sea chart.");
        SaveDirty();
    }

    /// <summary>A local variable as text, whether it was set as a string, float or int in the toolset.</summary>
    private static string? Local(NwItem item, string key)
    {
        var text = item.GetObjectVariable<LocalVariableString>(key);
        if (text.HasValue && !string.IsNullOrWhiteSpace(text.Value)) return text.Value;
        var number = item.GetObjectVariable<LocalVariableFloat>(key);
        if (number.HasValue) return number.Value.ToString(CultureInfo.InvariantCulture);
        var whole = item.GetObjectVariable<LocalVariableInt>(key);
        return whole.HasValue ? whole.Value.ToString(CultureInfo.InvariantCulture) : null;
    }

    // ------------------------------------------------------------------ saving

    private void EnsureLoaded(string character)
    {
        if (!_saving) { _loaded.Add(character); return; }
        if (_loaded.Contains(character) || _broken.Contains(character) || !_loading.Add(character)) return;
        _ = LoadAsync(character);
    }

    private async Task LoadAsync(string character)
    {
        try
        {
            TreasureMapBook? saved = await _files.LoadTreasureMaps(character);
            await NwTask.SwitchToMainThread();
            if (saved != null) _ledger.Merge(saved); // Keeps anything learned while the load was pending.
            _loaded.Add(character);
            SaveDirty();
        }
        catch (Exception ex)
        {
            await NwTask.SwitchToMainThread();
            _broken.Add(character); // Never overwrite a file that could not be read.
            Log.Error(ex, "Treasure map file could not be read; it was left untouched and nothing will be saved over it.");
        }
        finally
        {
            await NwTask.SwitchToMainThread();
            _loading.Remove(character);
        }
    }

    private void SaveDirty()
    {
        foreach (string character in _ledger.TakeDirty())
        {
            if (!_saving || _broken.Contains(character)) continue;
            if (!_loaded.Contains(character)) continue; // Saved after the load merges.
            var book = _ledger.Book(character);
            var snapshot = new TreasureMapBook { CharacterKey = character, Maps = book.Maps.ToList(), Claimed = book.Claimed.ToList() };
            _ = _saves.Enqueue(character, snapshot, Write);
        }
    }

    private async Task<bool> Write(TreasureMapBook book)
    {
        try { await _files.SaveTreasureMaps(book).ConfigureAwait(false); return true; }
        catch (Exception ex) { Log.Error(ex, "Treasure map save failed."); return false; }
    }

    // ------------------------------------------------------------------ aboard, chart and docks

    private List<(NwPlayer Player, string Character)> Aboard(ShipState ship)
    {
        var names = _physical.GetPlayersAboard(ship.ShipName);
        if (names.Count == 0) return [];
        var aboard = new List<(NwPlayer, string)>();
        foreach (NwPlayer player in NwModule.Instance.Players)
            if (player.IsValid && names.Contains(player.PlayerName))
            {
                string character = MaritimeIdentity.Character(player);
                EnsureLoaded(character);
                aboard.Add((player, character));
            }
        return aboard;
    }

    /// <summary>Chart marks for this viewer: every map known by anyone aboard, plus the viewer's own.</summary>
    public IReadOnlyList<ChartFeature> Marks(ShipState ship, NwPlayer viewer)
    {
        string own = MaritimeIdentity.Character(viewer);
        EnsureLoaded(own);
        return _ledger.Marks(Aboard(ship).Select(a => a.Character).Append(own), own, ship.AreaResRef);
    }

    /// <summary>Fishing bonus from known treasure map fishing spots the ship is inside (used by FishingService).</summary>
    public int FishingBonus(ShipState ship) => _ledger.FishingBonus(ship, Aboard(ship).Select(a => a.Character).ToArray());

    /// <summary>Learned dock maps this ship can put players ashore at right now (stopped, a knower aboard).</summary>
    public IReadOnlyList<IslandLocation> Docks(ShipState ship) =>
        _ledger.Docks(ship, Aboard(ship).Select(a => a.Character).ToArray(), Landing);

    private (string Area, float X, float Y, float Z)? Landing(string tag)
    {
        if (_landings.TryGetValue(tag, out var known)) return known;
        NwWaypoint? waypoint = NwObject.FindObjectsWithTag<NwWaypoint>(tag).FirstOrDefault(w => w.IsValid && w.Area is { IsValid: true });
        if (waypoint == null) { Log.Warn("Treasure map landing waypoint {0} was not found.", tag); return null; }
        var spot = (waypoint.Area!.ResRef, waypoint.Position.X, waypoint.Position.Y, waypoint.Position.Z);
        _landings[tag] = spot;
        return spot;
    }

    // ------------------------------------------------------------------ arrival

    /// <summary>Once per fleet tick, on the main thread, after ships move.</summary>
    public void Tick(IEnumerable<ShipState> fleet)
    {
        if (!_cleaned)
        {
            _cleaned = true; // Leftover monsters from before a restart.
            foreach (NwCreature leftover in NwObject.FindObjectsWithTag<NwCreature>(MonsterTag)) leftover.Destroy();
        }
        var aboard = new Dictionary<string, List<(NwPlayer Player, string Character)>>(StringComparer.Ordinal);
        var arrivals = _ledger.Update(fleet, ship =>
        {
            var list = aboard[ship.ShipId] = Aboard(ship);
            return list.Select(a => a.Character).ToArray();
        });
        foreach (var arrival in arrivals)
        {
            var players = aboard.TryGetValue(arrival.Ship.ShipId, out var list) ? list.Select(a => a.Player).ToArray() : [];
            void Tell(string message) { foreach (var p in players) if (p.IsValid) p.SendServerMessage(message); }
            switch (arrival.Map.Kind)
            {
                // case TreasureMapKind.Dock: Tell($"{arrival.Map.Name}: you can go ashore here."); break;
                case TreasureMapKind.Dock: Tell($"{arrival.Map.Name}: the helmsman can dock and store the ship here."); break;
                case TreasureMapKind.Fishing: Tell($"{arrival.Map.Name}: the fishing here looks good."); break;
                case TreasureMapKind.Monster:
                    Tell($"{arrival.Map.Name}: the water churns beneath the hull...");
                    _ = SpawnMonstersAsync(arrival.Ship, arrival.Map);
                    break;
            }
        }
        SaveDirty();
    }

    private async Task SpawnMonstersAsync(ShipState ship, TreasureMap map)
    {
        try
        {
            await NwTask.Delay(MonsterDelay);
            await NwTask.SwitchToMainThread();
            NwWaypoint? spawn = NwObject.FindObjectsWithTag<NwWaypoint>(DeckSpawnTag).FirstOrDefault(w => w.IsValid &&
                w.Area is { IsValid: true } area && string.Equals(area.ResRef, ship.DeckAreaResRef, StringComparison.OrdinalIgnoreCase));
            if (spawn?.Location == null) { Log.Warn("Treasure map monster: no {0} waypoint on deck {1}.", DeckSpawnTag, ship.DeckAreaResRef); return; }
            for (int i = 0; i < map.Count; i++)
                if (NwCreature.Create(map.Monster!, spawn.Location, false, MonsterTag) == null)
                { Log.Warn("Treasure map monster {0} could not be created (map {1}).", map.Monster, map.Id); return; }
        }
        catch (Exception ex) { Log.Error(ex, "Treasure map monster spawn failed."); }
    }
}
