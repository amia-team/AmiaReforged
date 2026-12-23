using AmiaReforged.Core.Models.Sailing;
using Anvil.API;
using Anvil.Services;
using NLog;

namespace AmiaReforged.Core.Services.Sailing;

/// <summary>
/// Pirates and sea creatures raid a player ship's own deck, so nobody changes area.
/// Raiders spawn at SAILING_RAID_SPAWN waypoints on the deck (spread across them), else at SAILING_DECK_SPAWN.
/// The raid ends when every raider is down, or after the deck has had no player on it for five minutes:
/// the raiders leave, and pirates take half of each good in the hold. The ship cannot dock or put anyone ashore meanwhile.
/// Nothing about a raid is saved; leftover raiders are removed after a restart.
/// </summary>
[ServiceBinding(typeof(DeckRaidService))]
public sealed class DeckRaidService
{
    public const string RaiderTag = "SAILING_DECK_RAIDER";
    public const string RaidShipVariable = "SAILING_RAID_SHIP";
    public const string RaidSpawnTag = "SAILING_RAID_SPAWN";
    public const string DeckSpawnTag = "SAILING_DECK_SPAWN";
    public const string DockRefusal = "Boarders are on deck. Drive them off before the ship can dock or anyone goes ashore.";
    /// <summary>Creature blueprints (UTC resrefs from the module). One is picked at random for each raider.</summary>
    public static readonly string[] PirateRaiders = ["bloodwaterpirate", "bloodwaterpir001"];
    public static readonly string[] SeaCreatureRaiders = ["sahuaginhunter", "sahuaginberserke", "sahuaginpriest"];

    private static readonly Logger Log = LogManager.GetCurrentClassLogger();
    private readonly DeckRaidBook _book = new();
    private readonly Dictionary<string, List<NwCreature>> _raiders = new(StringComparer.Ordinal);
    private readonly PhysicalShipService _physical;
    private readonly ShipRegistryService _registry;
    private readonly MaritimeLedgerService _ledger;
    private bool _cleaned;

    public DeckRaidService(PhysicalShipService physical, ShipRegistryService registry, MaritimeLedgerService ledger)
    { _physical = physical; _registry = registry; _ledger = ledger; }

    public DeckRaidBook Book => _book;
    public bool IsRaided(ShipState ship) => _book.IsRaided(ship.ShipId);
    public bool IsRaiding(ShipState pirate) => _book.IsRaiding(pirate.ShipId);
    public bool CanStart(ShipState ship) => _book.CanStart(ship.ShipId, DateTime.UtcNow);
    public DeckRaidOutcome TakePirateOutcome(ShipState pirate) => _book.TakePirateOutcome(pirate.ShipId);

    public bool StartPirateRaid(ShipState pirate, ShipState target)
    {
        if (target.ShipType != ShipType.Player || !target.IsActiveWorld) return false;
        var raid = _book.Start(target.ShipId, DeckRaidKind.Pirate, pirate.ShipId, DeckRaidBook.RollRaiders(Random.Shared), DateTime.UtcNow);
        if (raid == null) return false;
        Tell(target, $"The {pirate.ShipName} grapples alongside! Pirates are swarming over the rail!");
        Log.Info("{0} raids {1} with {2} boarders.", pirate.ShipName, target.ShipName, raid.Count);
        return true;
    }

    public bool StartCreatureRaid(ShipState ship)
    {
        if (ship.ShipType != ShipType.Player || !ship.IsActiveWorld) return false;
        var raid = _book.Start(ship.ShipId, DeckRaidKind.Creature, null, DeckRaidBook.RollRaiders(Random.Shared), DateTime.UtcNow);
        if (raid == null) return false;
        Tell(ship, "Something stirs beneath the hull... claws scrape up the side of the ship!");
        Log.Info("Sea creatures raid {0} with {1} attackers.", ship.ShipName, raid.Count);
        return true;
    }

    /// <summary>Once per fleet tick, on the main thread.</summary>
    public void Tick(IReadOnlyCollection<ShipState> fleet)
    {
        if (!_cleaned)
        {
            _cleaned = true; // Leftover raiders from before a restart.
            foreach (NwCreature leftover in NwObject.FindObjectsWithTag<NwCreature>(RaiderTag).ToArray())
                if (leftover.IsValid) leftover.Destroy();
        }
        DateTime now = DateTime.UtcNow;
        foreach (DeckRaid raid in _book.Active.ToArray())
        {
            try
            {
                ShipState? ship = fleet.FirstOrDefault(s => s.ShipId == raid.ShipId);
                if (ship == null || !_registry.IsCurrent(ship) || ship.IsStored)
                { End(raid, DeckRaidOutcome.Cancelled, now); continue; }
                if (!raid.Spawned)
                {
                    if (now < raid.SpawnAt) continue;
                    if (!Spawn(ship, raid)) { End(raid, DeckRaidOutcome.Cancelled, now); continue; }
                    _book.MarkSpawned(raid, now);
                    continue;
                }
                int alive = _raiders.TryGetValue(raid.ShipId, out var list) ? list.Count(c => c.IsValid && !c.IsDead) : 0;
                var outcome = DeckRaidBook.Evaluate(raid, alive, PlayerOnDeck(ship), now);
                if (outcome == DeckRaidOutcome.None) continue;
                if (outcome == DeckRaidOutcome.Defeated)
                    Tell(ship, raid.Kind == DeckRaidKind.Pirate ? "The last of the pirates falls. Their ship cuts the grapples and runs!"
                        : "The last of the creatures falls. The deck is yours again.");
                else if (raid.Kind == DeckRaidKind.Creature) Tell(ship, "The creatures slip back into the sea.");
                else _ = LootAsync(ship);
                End(raid, outcome, now);
            }
            catch (Exception ex) { Log.Error(ex, "Deck raid update failed for {0}.", raid.ShipId); }
        }
    }

    private void End(DeckRaid raid, DeckRaidOutcome outcome, DateTime now)
    {
        if (_raiders.Remove(raid.ShipId, out var list))
            foreach (NwCreature creature in list) if (creature.IsValid) creature.Destroy();
        _book.Finish(raid, outcome, now);
    }

    private string DeckArea(ShipState ship) => _physical.GetPhysicalShip(ship.ShipName)?.DeckAreaResRef ?? ship.DeckAreaResRef;

    private bool PlayerOnDeck(ShipState ship)
    {
        string deck = DeckArea(ship);
        return NwModule.Instance.Players.Any(p => p.IsValid && p.ControlledCreature is { IsValid: true, IsDead: false } creature &&
            string.Equals(creature.Area?.ResRef, deck, StringComparison.OrdinalIgnoreCase));
    }

    private bool Spawn(ShipState ship, DeckRaid raid)
    {
        string deck = DeckArea(ship);
        bool OnDeck(NwWaypoint w) => w.IsValid && w.Area is { IsValid: true } area &&
            string.Equals(area.ResRef, deck, StringComparison.OrdinalIgnoreCase) && w.Location != null;
        NwWaypoint[] points = NwObject.FindObjectsWithTag<NwWaypoint>(RaidSpawnTag).Where(OnDeck).ToArray();
        if (points.Length == 0) points = NwObject.FindObjectsWithTag<NwWaypoint>(DeckSpawnTag).Where(OnDeck).ToArray();
        if (points.Length == 0) { Log.Warn("Deck raid: no {0} or {1} waypoint on deck {2}.", RaidSpawnTag, DeckSpawnTag, deck); return false; }
        string[] blueprints = raid.Kind == DeckRaidKind.Pirate ? PirateRaiders : SeaCreatureRaiders;
        NwCreature? player = NwModule.Instance.Players.Select(p => p.ControlledCreature)
            .FirstOrDefault(c => c is { IsValid: true } && string.Equals(c.Area?.ResRef, deck, StringComparison.OrdinalIgnoreCase));
        var created = new List<NwCreature>();
        for (int i = 0; i < raid.Count; i++)
        {
            string resRef = blueprints[Random.Shared.Next(blueprints.Length)];
            NwCreature? raider = NwCreature.Create(resRef, points[i % points.Length].Location!, false, RaiderTag);
            if (raider == null) { Log.Warn("Deck raid: creature {0} could not be created.", resRef); continue; }
            raider.GetObjectVariable<LocalVariableString>(RaidShipVariable).Value = ship.ShipId;
            if (player != null && !raider.IsEnemy(player))
                Log.Warn("Deck raid: {0} is not hostile to players; set its faction to Hostile in the toolset.", resRef);
            created.Add(raider);
        }
        if (created.Count == 0) return false;
        _raiders[raid.ShipId] = created;
        return true;
    }

    /// <summary>Pirates left alone on the deck carry off half of each good in the hold.</summary>
    private async Task LootAsync(ShipState ship)
    {
        try
        {
            int taken = 0;
            MaritimeResult result = await _ledger.ExecuteAsync([ship], state =>
            {
                var vessel = state.Vessels[ship.ShipId];
                foreach (var (item, quantity) in DeckRaidBook.Loot(vessel.Cargo))
                { MaritimeMarketEngine.AddCargo(vessel, item, -quantity); taken += quantity; }
                if (vessel.Cargo.All(c => c.Quantity == 0)) { vessel.CargoOwner = null; vessel.CargoClaimedAt = default; }
                return 0;
            }, () => _registry.IsCurrent(ship), kind: "raid", waitForGate: true);
            await NwTask.SwitchToMainThread();
            if (!result.Success) { Log.Warn("Deck raid loot on {0} was not applied: {1}", ship.ShipName, result.Message); taken = 0; }
            Tell(ship, taken > 0 ? $"With no one to stop them, the pirates carry off {taken} crates from the hold and return to their ship."
                : "With no one to stop them, the pirates ransack the empty hold and return to their ship.");
        }
        catch (Exception ex) { Log.Error(ex, "Deck raid loot failed for {0}.", ship.ShipName); }
    }

    private void Tell(ShipState ship, string message)
    {
        var names = _physical.GetPlayersAboard(ship.ShipName);
        foreach (NwPlayer player in NwModule.Instance.Players)
            if (player.IsValid && names.Contains(player.PlayerName)) player.SendServerMessage(message);
    }
}
