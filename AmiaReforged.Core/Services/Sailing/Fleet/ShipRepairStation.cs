using AmiaReforged.Core.Models.Sailing;

namespace AmiaReforged.Core.Services.Sailing;

/// <summary>
/// Repair station: a placeable tagged SAILING_REPAIR on a ship's deck or in its cabin. Anyone aboard clicks it and the
/// hull goes back to full, even from 0. No window. Pure rules (no game objects); HelmService handles the click.
/// </summary>
public sealed class ShipRepairStation
{
    public const string StationTag = "SAILING_REPAIR";
    /// <summary>How close (metres) a player must be to use it.</summary>
    public const float Reach = 6f;
    /// <summary>One repair per ship this often, so a ship under fire can still be sunk.</summary>
    public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(1);
    private readonly Dictionary<string, DateTime> _readyAt = new(StringComparer.Ordinal);

    /// <summary>Repairs the ship in full if allowed. Returns the message for the player.</summary>
    public (bool Repaired, string Message) TryRepair(ShipState ship, DateTime now)
    {
        // A free repair at sea would let renters dodge the damage charge; cutters are repaired when the rental ends.
        if (CutterRentalFleet.IsCutter(ship)) return (false, "Rental cutters are repaired when they are returned at Southport.");
        if (!ship.IsActiveWorld) return (false, "The ship cannot be repaired right now.");
        if (ship.Hull >= ship.MaximumHull) return (false, "The hull is already in perfect condition.");
        if (_readyAt.TryGetValue(ship.ShipId, out var ready) && now < ready)
            return (false, $"The hull was patched moments ago. Try again in {Math.Ceiling((ready - now).TotalSeconds):0} seconds.");
        ship.RepairHull(ship.MaximumHull);
        _readyAt[ship.ShipId] = now + Cooldown;
        return (true, $"The {ship.ShipName} is repaired. Hull: {ship.Hull}/{ship.MaximumHull}.");
    }
}
