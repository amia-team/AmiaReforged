using AmiaReforged.Core.Models.Sailing;
using Anvil.API;
using Anvil.Services;

namespace AmiaReforged.Core.Services.Sailing;

/// <summary>
/// Deck wake: a non-static placeable tagged SAILING_WAKE in a ship's deck area is shown while the ship moves and
/// hidden while it doesn't. "Moving" means its sea position changed since the last fleet tick, so it covers every way
/// a ship starts or stops. The placeable is only touched when that flips. Decks without one are skipped.
/// </summary>
public sealed class ShipWakeService
{
    public const string WakeTag = "SAILING_WAKE";
    private readonly Dictionary<string, (float X, float Y, bool On)> _last = new(StringComparer.Ordinal);
    private readonly Action<ShipState, bool> _show;

    public ShipWakeService(Action<ShipState, bool>? show = null) => _show = show ?? ShowOnDeck;

    /// <summary>Call once per fleet tick, after ships move, on the main thread.</summary>
    public void Update(IEnumerable<ShipState> fleet)
    {
        foreach (ShipState ship in fleet)
        {
            if (string.IsNullOrWhiteSpace(ship.ShipId) || string.IsNullOrWhiteSpace(ship.DeckAreaResRef)) continue;
            bool seen = _last.TryGetValue(ship.ShipId, out var last);
            bool on = seen && ship.IsActiveWorld && (ship.X != last.X || ship.Y != last.Y);
            if (!seen || on != last.On) _show(ship, on); // First sight hides it, so a restart starts every wake off.
            _last[ship.ShipId] = (ship.X, ship.Y, on);
        }
    }

    private static void ShowOnDeck(ShipState ship, bool on)
    {
        foreach (NwPlaceable wake in NwObject.FindObjectsWithTag<NwPlaceable>(WakeTag))
            if (wake.IsValid && wake.Area is { IsValid: true } area &&
                string.Equals(area.ResRef, ship.DeckAreaResRef, StringComparison.OrdinalIgnoreCase))
                wake.VisibilityOverride = on ? VisibilityMode.Default : VisibilityMode.Hidden;
    }
}
