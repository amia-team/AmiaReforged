using AmiaReforged.Core.Models.Sailing;

namespace AmiaReforged.Core.Services.Sailing;

public enum DeckRaidKind { Pirate, Creature }

/// <summary>How a raid ended. None means it is still going.</summary>
public enum DeckRaidOutcome { None, Defeated, Abandoned, Cancelled }

public sealed class DeckRaid
{
    public string ShipId { get; init; } = "";
    public DeckRaidKind Kind { get; init; }
    /// <summary>The pirate ship that sent the raiders; null for sea creatures.</summary>
    public string? RaiderShipId { get; init; }
    public int Count { get; init; }
    public DateTime SpawnAt { get; init; }
    public bool Spawned { get; set; }
    public DateTime LastPlayerOnDeck { get; set; }
}

/// <summary>
/// Raids on a player's own deck (pirates and sea creatures). No transitions: the raiders come to the players.
/// Pure bookkeeping; DeckRaidService does the spawning and messages.
/// </summary>
public sealed class DeckRaidBook
{
    /// <summary>Warning first, then the raiders arrive.</summary>
    public static readonly TimeSpan ArrivalDelay = TimeSpan.FromSeconds(4);
    /// <summary>No player on the deck this long: the raiders leave (pirates take half the cargo).</summary>
    public static readonly TimeSpan EmptyDeckTimeout = TimeSpan.FromMinutes(5);
    /// <summary>No new raid on the same ship for this long after one ends.</summary>
    public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(10);
    public const int MinimumRaiders = 2;
    public const int MaximumRaiders = 4;

    private readonly Dictionary<string, DeckRaid> _active = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _cooldownUntil = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DeckRaidOutcome> _pirateOutcomes = new(StringComparer.Ordinal);

    public IReadOnlyCollection<DeckRaid> Active => _active.Values;
    public bool IsRaided(string shipId) => _active.ContainsKey(shipId);
    public DeckRaid? Raid(string shipId) => _active.GetValueOrDefault(shipId);
    /// <summary>A pirate whose raiders are still on someone's deck.</summary>
    public bool IsRaiding(string pirateShipId) => _active.Values.Any(r => r.RaiderShipId == pirateShipId);

    public bool CanStart(string shipId, DateTime now) =>
        !_active.ContainsKey(shipId) && (!_cooldownUntil.TryGetValue(shipId, out var until) || now >= until);

    public static int RollRaiders(Random random) => random.Next(MinimumRaiders, MaximumRaiders + 1);

    public DeckRaid? Start(string shipId, DeckRaidKind kind, string? raiderShipId, int count, DateTime now)
    {
        if (!CanStart(shipId, now) || count < 1) return null;
        var raid = new DeckRaid { ShipId = shipId, Kind = kind, RaiderShipId = raiderShipId, Count = count,
            SpawnAt = now + ArrivalDelay, LastPlayerOnDeck = now + ArrivalDelay };
        _active[shipId] = raid;
        return raid;
    }

    public void MarkSpawned(DeckRaid raid, DateTime now) { raid.Spawned = true; raid.LastPlayerOnDeck = now; }

    /// <summary>Once per tick for a spawned raid: every raider down, or the deck left empty too long.</summary>
    public static DeckRaidOutcome Evaluate(DeckRaid raid, int raidersAlive, bool playerOnDeck, DateTime now)
    {
        if (!raid.Spawned) return DeckRaidOutcome.None;
        if (raidersAlive <= 0) return DeckRaidOutcome.Defeated;
        if (playerOnDeck) { raid.LastPlayerOnDeck = now; return DeckRaidOutcome.None; }
        return now - raid.LastPlayerOnDeck >= EmptyDeckTimeout ? DeckRaidOutcome.Abandoned : DeckRaidOutcome.None;
    }

    public void Finish(DeckRaid raid, DeckRaidOutcome outcome, DateTime now)
    {
        if (!_active.Remove(raid.ShipId)) return;
        _cooldownUntil[raid.ShipId] = now + Cooldown;
        if (raid.RaiderShipId != null) _pirateOutcomes[raid.RaiderShipId] = outcome;
    }

    /// <summary>The pirate AI picks up how its last raid ended (once).</summary>
    public DeckRaidOutcome TakePirateOutcome(string pirateShipId) =>
        _pirateOutcomes.Remove(pirateShipId, out var outcome) ? outcome : DeckRaidOutcome.None;

    /// <summary>What pirates carry off from an abandoned deck: half of each good, rounded down.</summary>
    public static IReadOnlyList<(string Item, int Quantity)> Loot(IEnumerable<MerchantCargo> cargo) =>
        cargo.GroupBy(c => c.ItemId, StringComparer.Ordinal)
            .Select(g => (Item: g.Key, Quantity: g.Sum(c => c.Quantity) / 2))
            .Where(l => l.Quantity > 0).ToArray();
}
