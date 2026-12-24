using AmiaReforged.Core.Models.Sailing;

namespace AmiaReforged.Core.Services.Sailing;

/// <summary>One rod cast: who, on which ship, when it ends, and where the player stood when casting.</summary>
public sealed record FishingCast(string Player, string ShipId, DateTime Ends, float X, float Y);

/// <summary>
/// Casts (per player), nets (per ship), ship motion and the deck visuals. Pure (no game objects), so it is fully
/// testable; FishingService feeds it the clock and the world and acts on what it returns. Nothing here is saved:
/// after a restart nobody is casting and every net is in.
/// </summary>
public sealed class FishingState
{
    public static readonly TimeSpan CastTime = TimeSpan.FromSeconds(8);
    public static readonly TimeSpan NetInterval = TimeSpan.FromSeconds(10);
    /// <summary>How far (metres) a player may step from where they cast before the line is lost.</summary>
    public const float CastLeash = 3f;

    private readonly Dictionary<string, FishingCast> _casts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _nets = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (float X, float Y, bool Moving)> _motion = new(StringComparer.Ordinal);

    // ------------------------------------------------------------------ rod casts

    public bool IsCasting(string player) => _casts.ContainsKey(player);

    /// <summary>Starts a cast; false while that player is already casting.</summary>
    public bool TryCast(string player, string shipId, DateTime now, float x, float y)
    {
        if (_casts.ContainsKey(player)) return false;
        _casts[player] = new(player, shipId, now + CastTime, x, y);
        return true;
    }

    public FishingCast? Cancel(string player) => _casts.Remove(player, out var cast) ? cast : null;

    public IReadOnlyCollection<FishingCast> Casts => _casts.Values;

    /// <summary>True when the player has stepped too far from where they cast.</summary>
    public static bool Strayed(FishingCast cast, float x, float y) =>
        (x - cast.X) * (x - cast.X) + (y - cast.Y) * (y - cast.Y) > CastLeash * CastLeash;

    /// <summary>Removes and returns the casts that have finished.</summary>
    public IReadOnlyList<FishingCast> Finished(DateTime now)
    {
        var done = _casts.Values.Where(c => c.Ends <= now).OrderBy(c => c.Player, StringComparer.Ordinal).ToArray();
        foreach (var cast in done) _casts.Remove(cast.Player);
        return done;
    }

    public bool RodOut(ShipState ship) => _casts.Values.Any(c => c.ShipId == ship.ShipId);

    // ------------------------------------------------------------------ nets

    /// <summary>Nets need the ship at sea and at least one player aboard to work them.</summary>
    public static bool NetsMustComeIn(bool atSea, bool anyoneAboard) => !atSea || !anyoneAboard;

    public bool NetsOut(ShipState ship) => _nets.ContainsKey(ship.ShipId);

    /// <summary>Puts the nets out (the first haul comes one interval later) or brings them in.</summary>
    public void SetNets(ShipState ship, bool on, DateTime now)
    {
        if (!on) _nets.Remove(ship.ShipId);
        else if (!_nets.ContainsKey(ship.ShipId)) _nets[ship.ShipId] = now + NetInterval;
    }

    /// <summary>Ships whose nets haul now. Each haul sets the next one interval later (missed hauls are not stacked).</summary>
    public IReadOnlyList<string> NetHauls(DateTime now)
    {
        var due = _nets.Where(n => n.Value <= now).Select(n => n.Key).OrderBy(id => id, StringComparer.Ordinal).ToArray();
        foreach (string id in due) _nets[id] = now + NetInterval;
        return due;
    }

    // ------------------------------------------------------------------ motion

    /// <summary>Once per fleet tick: a ship is moving when its sea position changed since the last tick.</summary>
    public void UpdateMotion(IEnumerable<ShipState> fleet)
    {
        foreach (ShipState ship in fleet)
        {
            if (string.IsNullOrWhiteSpace(ship.ShipId)) continue;
            bool moving = _motion.TryGetValue(ship.ShipId, out var last) && ship.IsActiveWorld && (ship.X != last.X || ship.Y != last.Y);
            _motion[ship.ShipId] = (ship.X, ship.Y, moving);
        }
    }

    public FishingMotion Motion(ShipState ship) =>
        _motion.TryGetValue(ship.ShipId, out var m) && m.Moving ? FishingMotion.Moving : FishingMotion.Still;
}

/// <summary>
/// Deck visuals, like the deck wake: non-static placeables tagged SAILING_FISH_ROD (shown while anyone on that ship
/// is casting) and SAILING_FISH_NET (shown while its nets are out) in the ship's deck area. Only touched when the
/// state flips; the first sighting hides them, so a restart starts every rod and net hidden.
/// </summary>
public sealed class FishingDeckVisuals
{
    public const string RodTag = "SAILING_FISH_ROD";
    public const string NetTag = "SAILING_FISH_NET";
    private readonly Dictionary<string, (bool Rod, bool Net)> _last = new(StringComparer.Ordinal);
    private readonly Action<ShipState, string, bool> _show;

    public FishingDeckVisuals(Action<ShipState, string, bool> show) => _show = show;

    public void Update(IEnumerable<ShipState> fleet, Func<ShipState, bool> rod, Func<ShipState, bool> net)
    {
        foreach (ShipState ship in fleet)
        {
            if (string.IsNullOrWhiteSpace(ship.ShipId) || string.IsNullOrWhiteSpace(ship.DeckAreaResRef)) continue;
            bool seen = _last.TryGetValue(ship.ShipId, out var last);
            bool rodOn = seen && rod(ship), netOn = seen && net(ship);
            if (!seen || rodOn != last.Rod) _show(ship, RodTag, rodOn);
            if (!seen || netOn != last.Net) _show(ship, NetTag, netOn);
            _last[ship.ShipId] = (rodOn, netOn);
        }
    }
}
