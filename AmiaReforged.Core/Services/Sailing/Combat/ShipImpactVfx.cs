using AmiaReforged.Core.Models.Sailing;
using Anvil.API;
using NLog;

namespace AmiaReforged.Core.Services.Sailing;

/// <summary>
/// Shows a weapon hit on a player ship's deck: a dust burst, flying debris and a screen shake.
/// It lands on a random SAILING_IMPACT waypoint on the deck, else at SAILING_DECK_SPAWN.
/// Ship spells draw their own effect (ShipSpellVfxService).
/// </summary>
public static class ShipImpactVfx
{
    public const string ImpactTag = "SAILING_IMPACT";
    public const string DeckSpawnTag = "SAILING_DECK_SPAWN";
    public static readonly VfxType[] Effects = [VfxType.ImpDustExplosion, VfxType.ComChunkStoneMedium, VfxType.FnfScreenShake];
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    /// <summary>Call on the main thread. Never throws: a missing effect must not spoil the attack.</summary>
    public static void Play(ShipState ship)
    {
        if (ship.ShipType != ShipType.Player) return;
        try
        {
            Location? spot = Pick(OnDeck(ship, ImpactTag)) ?? Pick(OnDeck(ship, DeckSpawnTag));
            if (spot == null)
            { Log.Warn("No {0} or {1} waypoint on the deck of {2}: the hit is not shown.", ImpactTag, DeckSpawnTag, ship.ShipName); return; }
            foreach (VfxType effect in Effects) spot.ApplyEffect(EffectDuration.Instant, Effect.VisualEffect(effect));
        }
        catch (Exception ex) { Log.Error(ex, "The hit on {0} could not be shown.", ship.ShipName); }
    }

    private static Location? Pick(NwWaypoint[] spots) => spots.Length == 0 ? null : spots[Random.Shared.Next(spots.Length)].Location;

    private static NwWaypoint[] OnDeck(ShipState ship, string tag) => NwObject.FindObjectsWithTag<NwWaypoint>(tag)
        .Where(w => w.IsValid && w.Area is { IsValid: true } area &&
            string.Equals(area.ResRef, ship.DeckAreaResRef, StringComparison.OrdinalIgnoreCase)).ToArray();
}
