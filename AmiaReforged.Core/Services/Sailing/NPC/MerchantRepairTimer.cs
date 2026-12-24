using AmiaReforged.Core.Models.Sailing;

namespace AmiaReforged.Core.Services.Sailing;

/// <summary>
/// A damaged or sunk merchant is repaired in full a while after the damage is first seen, then carries on trading.
/// The timer is not saved: after a server restart it starts again.
/// </summary>
public sealed class MerchantRepairTimer
{
    public static readonly TimeSpan RepairAfter = TimeSpan.FromMinutes(10);
    public const string GoldenGullId = "Golden Gull";
    private readonly Dictionary<string, DateTime> _damagedAt = new(StringComparer.Ordinal);

    /// <summary>Call once per fleet tick. True when the merchant was repaired just now (save it).</summary>
    public bool Tick(ShipState ship, ShipNavigationService navigation, DateTime now)
    {
        if (ship.ShipType != ShipType.Merchant || !ship.IsActiveWorld) return false;
        if (ship.Hull >= ship.MaximumHull) { _damagedAt.Remove(ship.ShipId); return false; }
        if (_damagedAt.TryAdd(ship.ShipId, now)) return false;
        if (now - _damagedAt[ship.ShipId] < RepairAfter || ship.IsEconomyBusy) return false;
        bool sunk = ship.IsDisabled;
        ship.RepairHull(ship.MaximumHull);
        _damagedAt.Remove(ship.ShipId);
        if (!sunk) return true; // It never stopped sailing.
        // Sinking stops the ship but keeps its route; a restart while sunk loses the route, so assign it again.
        if (navigation.GetRoute(ship) is { CurrentWaypoint: not null } route) navigation.SetRoute(ship, route);
        else if (ship.ShipId == GoldenGullId) new MerchantTradeRouteService(navigation).AssignDriftwoodSouthportRoute(ship);
        if (ship.IsInPort) ship.Underway = false; // It finishes its port stay first.
        return true;
    }
}
