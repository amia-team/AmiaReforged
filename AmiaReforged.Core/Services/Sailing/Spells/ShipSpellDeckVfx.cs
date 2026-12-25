using System.Numerics;
using AmiaReforged.Core.Models.Sailing;
using Anvil.API;
using NLog;
using NWN.Core;

namespace AmiaReforged.Core.Services.Sailing;

/// <summary>
/// Shows an attack spell leaving the caster's deck: it flies from the caster toward the target
/// ship's true direction and bursts out over the water. Visual only; hull damage is applied elsewhere.
/// </summary>
public static class ShipSpellDeckVfx
{
    /// <summary>Every ship deck area is built with the bow facing east (0 degrees), the helm at the west end.</summary>
    public const float DeckBowDegrees = 0f;
    public const float FlightDistance = 30f;
    private const float EdgeMargin = 2f, TileSize = 10f, LaunchHeight = 1.5f;
    private const int MissileCount = 5, StormMissileCount = 20;
    private const float MissileInterval = 0.1f;
    private const string MarkerResRef = "plc_invisobj";
    private static readonly TimeSpan MarkerLifetime = TimeSpan.FromSeconds(8), BoltTime = TimeSpan.FromSeconds(1.5);
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    /// <summary>A fireball flies out and explodes. Call on the main thread.</summary>
    public static void Fireball(NwCreature caster, ShipState source, ShipState target) => Show("fireball", caster, source, target, (start, end) =>
    {
        // Thrown by an invisible object, not the caster: it cannot count as another cast or interrupt the player.
        if (Marker(start) is not { } launcher) return;
        NWScript.AssignCommand(launcher, () =>
            NWScript.ActionCastFakeSpellAtLocation((int)Spell.Fireball, end, NWScript.PROJECTILE_PATH_TYPE_HOMING));
        _ = BurstAsync(end, FlightTime(Vector3.Distance(start.Position, end.Position)), VfxType.FnfFireball);
    });

    /// <summary>A bolt strikes out from the caster's hand. Call on the main thread.</summary>
    public static void LightningBolt(NwCreature caster, ShipState source, ShipState target) =>
        Ray("lightning bolt", caster, source, target, VfxType.BeamLightning, VfxType.ImpLightningM);

    private static void Ray(string name, NwCreature caster, ShipState source, ShipState target, VfxType beam, VfxType burst) => Show(name, caster, source, target, (start, end) =>
    {
        bool fromHand = OnDeck(caster.Area, source);
        NwGameObject? emitter = fromHand ? caster : Marker(start);
        if (emitter == null || Marker(end) is not { } strike) return;
        strike.ApplyEffect(EffectDuration.Temporary, Effect.Beam(beam, emitter, fromHand ? BodyNode.Hand : BodyNode.Chest), BoltTime);
        end.ApplyEffect(EffectDuration.Instant, Effect.VisualEffect(burst));
    });

    /// <summary>A volley of homing missiles, as the server's own Magic Missile shows them. Call on the main thread.</summary>
    public static void MagicMissile(NwCreature caster, ShipState source, ShipState target, int missiles = MissileCount) => Show("missile volley", caster, source, target, (start, end) =>
    {
        NwGameObject? emitter = OnDeck(caster.Area, source) ? caster : Marker(start);
        if (emitter == null || Marker(end) is not { } strike) return;
        // The missiles fly from whoever applies the effect, so the emitter has to apply it.
        NWScript.AssignCommand(emitter, () =>
        {
            for (int i = 0; i < missiles; i++)
                NWScript.DelayCommand(i * MissileInterval, () =>
                { if (strike.IsValid) strike.ApplyEffect(EffectDuration.Instant, Effect.VisualEffect(VfxType.ImpMirv)); });
        });
        _ = BurstAsync(end, FlightTime(Vector3.Distance(start.Position, end.Position)), VfxType.ImpMagblue);
    });

    /// <summary>The deck effect of every attack spell without its own message code. Call on the main thread.</summary>
    public static void Attack(int spellId, NwCreature caster, ShipState source, ShipState target)
    {
        switch ((Spell)spellId)
        {
            case Spell.MagicMissile: MagicMissile(caster, source, target); break;
            case Spell.IsaacsGreaterMissileStorm: MagicMissile(caster, source, target, StormMissileCount); break;
            case Spell.Slow: Strikes("slow", caster, source, target, VfxType.ImpSlow); break;
            case Spell.SearingLight: Ray("searing light", caster, source, target, VfxType.BeamHoly, VfxType.ImpSunstrike); break;
            case Spell.CallLightning: Strikes("call lightning", caster, source, target, VfxType.ImpLightningM, VfxType.ImpLightningM, VfxType.ImpLightningM); break;
            case Spell.FlameStrike: Strikes("flame strike", caster, source, target, VfxType.ImpDivineStrikeFire); break;
            case Spell.Crumble: Strikes("crumble", caster, source, target, VfxType.ImpDustExplosion, VfxType.ComChunkStoneMedium); break;
            case Spell.Entangle: Strikes("entangle", caster, source, target, VfxType.FnfGasExplosionNature); break;
        }
    }

    // Strikes out over the water in the target's direction, half a second apart.
    private static void Strikes(string name, NwCreature caster, ShipState source, ShipState target, params VfxType[] effects) =>
        Show(name, caster, source, target, (start, end) =>
        { for (int i = 0; i < effects.Length; i++) _ = BurstAsync(end, TimeSpan.FromSeconds(0.5 * (i + 1)), effects[i]); });

    // Never throws: a missing effect must not spoil the spell.
    private static void Show(string name, NwCreature caster, ShipState source, ShipState target, Action<Location, Location> play)
    {
        try
        {
            if (LaunchPoint(caster, source) is not { } from) return;
            NwArea deck = from.Area;
            Vector3 start = from.Position with { Z = from.Position.Z + LaunchHeight };
            Vector3 end = Aim(start, ShipActionRules.RelativeBearingDegrees(source, target), deck.Size.X * TileSize, deck.Size.Y * TileSize);
            play(Location.Create(deck, start, 0), Location.Create(deck, end, 0));
        }
        catch (Exception ex) { Log.Error(ex, "The {0} leaving {1} could not be shown.", name, source.ShipName); }
    }

    private static bool OnDeck(NwArea? area, ShipState ship) => area is { IsValid: true } &&
        string.Equals(area.ResRef, ship.DeckAreaResRef, StringComparison.OrdinalIgnoreCase);

    /// <summary>An invisible object to throw or anchor an effect. It removes itself.</summary>
    private static NwPlaceable? Marker(Location spot)
    {
        NwPlaceable? marker = NwPlaceable.Create(MarkerResRef, spot);
        if (marker == null) Log.Warn("Ship spell effect not shown: {0} could not be created.", MarkerResRef);
        else _ = RemoveAsync(marker);
        return marker;
    }

    private static async Task RemoveAsync(NwPlaceable marker)
    {
        try { await NwTask.Delay(MarkerLifetime); await NwTask.SwitchToMainThread(); if (marker.IsValid) marker.Destroy(); }
        catch (Exception ex) { Log.Error(ex, "A ship spell effect object could not be removed."); }
    }

    private static async Task BurstAsync(Location spot, TimeSpan flight, VfxType burst)
    {
        try
        {
            await NwTask.Delay(flight);
            await NwTask.SwitchToMainThread();
            spot.ApplyEffect(EffectDuration.Instant, Effect.VisualEffect(burst));
        }
        catch (Exception ex) { Log.Error(ex, "A ship spell burst could not be shown."); }
    }

    /// <summary>The caster when on deck; from the cabin, the deck's SAILING_DECK_SPAWN.</summary>
    private static Location? LaunchPoint(NwCreature caster, ShipState source) => OnDeck(caster.Area, source) ? caster.Location :
        NwObject.FindObjectsWithTag<NwWaypoint>(ShipImpactVfx.DeckSpawnTag).FirstOrDefault(w => w.IsValid && OnDeck(w.Area, source))?.Location;

    /// <summary>A point out from the deck in the target's direction, kept inside the area. The bearing is
    /// counterclockwise from the bow, as in ShipActionRules.</summary>
    public static Vector3 Aim(Vector3 start, double bearingDegrees, float width, float height)
    {
        double angle = (DeckBowDegrees + bearingDegrees) * Math.PI / 180;
        float dx = (float)Math.Cos(angle), dy = (float)Math.Sin(angle);
        float distance = MathF.Min(FlightDistance, MathF.Min(Room(start.X, dx, width), Room(start.Y, dy, height)));
        return new Vector3(start.X + dx * distance, start.Y + dy * distance, start.Z);
    }

    // Shortens the flight at the area's edge instead of bending its direction.
    private static float Room(float position, float direction, float size) =>
        MathF.Abs(direction) < 0.0001f ? float.MaxValue :
        MathF.Max(0, (direction > 0 ? size - EdgeMargin - position : position - EdgeMargin) / MathF.Abs(direction));

    /// <summary>The usual NWN estimate of a homing projectile's travel time.</summary>
    public static TimeSpan FlightTime(float distance) =>
        TimeSpan.FromSeconds(distance <= 1 ? 0.1 : Math.Clamp(distance / (3 * Math.Log(distance) + 2), 0.1, 5));
}
