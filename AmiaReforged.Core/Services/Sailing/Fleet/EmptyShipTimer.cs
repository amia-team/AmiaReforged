using AmiaReforged.Core.Models.Sailing;

namespace AmiaReforged.Core.Services.Sailing;

/// <summary>Tracks how long each active player ship has had nobody aboard. Starts again after a server restart.</summary>
public sealed class EmptyShipTimer
{
    public static readonly TimeSpan ReturnAfter = TimeSpan.FromMinutes(20);
    private readonly Dictionary<ShipState, DateTime> _emptySince = new();

    /// <summary>Call every tick. True once the ship has been empty at sea for the whole period.</summary>
    public bool IsDue(ShipState ship, bool occupied, DateTime now)
    {
        if (occupied || ship.ShipType != ShipType.Player || !ship.IsActiveWorld || ship.IsDocking || ship.IsEconomyBusy)
        { _emptySince.Remove(ship); return false; }
        if (_emptySince.TryAdd(ship, now)) return false;
        return now - _emptySince[ship] >= ReturnAfter;
    }
}
