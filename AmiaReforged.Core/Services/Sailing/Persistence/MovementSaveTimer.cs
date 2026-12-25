using AmiaReforged.Core.Models.Sailing;

namespace AmiaReforged.Core.Services.Sailing;

/// <summary>
/// Position changes are saved at most once per Interval per ship. A ship that has since stopped is still saved, so its
/// last position is never lost. Damage, docking, trades, course changes and shutdown save at once, not through this.
/// </summary>
public sealed class MovementSaveTimer
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);
    private readonly Dictionary<string, DateTime> _due = new(StringComparer.Ordinal);

    public void Moved(ShipState ship, DateTime now) => _due.TryAdd(ship.ShipId, now + Interval);

    /// <summary>True once when the ship should be saved. Waits while the ship cannot be saved.</summary>
    public bool TakeDue(ShipState ship, DateTime now) =>
        _due.TryGetValue(ship.ShipId, out var due) && now >= due &&
        !ship.IsInitializing && !ship.IsDocking && !ship.IsEconomyBusy && _due.Remove(ship.ShipId);
}
