using Anvil.API;

namespace AmiaReforged.Core.Models.Sailing;

/// <summary>One ship spell per caster every 6 seconds, shared by normal casting and the combat window. Not saved.</summary>
public sealed class ShipSpellCooldown
{
    public static readonly TimeSpan Length = TimeSpan.FromSeconds(6);
    /// <summary>A normal cast already takes a full round, so small server timing differences must not block it.</summary>
    public static readonly TimeSpan NormalCastGrace = TimeSpan.FromSeconds(0.5);
    private readonly Dictionary<string, DateTime> _readyAt = new(StringComparer.Ordinal);

    public TimeSpan Remaining(string player, DateTime now) =>
        _readyAt.TryGetValue(player, out DateTime ready) && ready > now ? ready - now : TimeSpan.Zero;

    public void Start(string player, DateTime now) => _readyAt[player] = now + Length;

    public static string Message(TimeSpan remaining) =>
        $"You can cast another ship spell in {Math.Max(1, Math.Ceiling(remaining.TotalSeconds)):0} seconds.";
}

/// <summary>Pure rules for who may cast a ship spell, and when a cast aboard is an ordinary spell instead.</summary>
public static class ShipSpellCastRules
{
    // The engine blocks these for normal casting; the combat window has to check them itself.
    private static readonly HashSet<EffectType> Incapacitating =
    [
        EffectType.Stunned, EffectType.Paralyze, EffectType.CutsceneParalyze, EffectType.Petrify, EffectType.Sleep,
        EffectType.Dazed, EffectType.Confused, EffectType.Frightened, EffectType.Charmed, EffectType.Dominated,
        EffectType.CutsceneDominated, EffectType.Turned, EffectType.Knockdown
    ];

    /// <summary>Aimed at another creature (a raider, a monster), a spell cast aboard is an ordinary spell.
    /// Aimed at the ground, an object or the caster, it is a ship spell. Repairs, shields and invisibility differ: aimed at the
    /// caster they are ordinary too, so a cleric can still heal themselves aboard.</summary>
    public static bool IsOrdinaryCast(uint casterId, uint? targetCreatureId, bool aidsOwnShip = false) =>
        targetCreatureId is { } target && (aidsOwnShip || target != casterId);

    /// <summary>Why a spell on the caster's own ship would be wasted or is not allowed, or null.</summary>
    public static string? AidRefusal(ShipSpellEffectDefinition definition, ShipState ship, bool rentalCutter, DateTime now) => definition.EffectType switch
    {
        ShipSpellEffectType.Repair => RepairRefusal(rentalCutter, ship.Hull, ship.MaximumHull),
        ShipSpellEffectType.Defensive when ship.ActiveWard(now) > definition.HullWard => "A stronger shield already protects your ship.",
        _ => null
    };

    /// <summary>Why a repair spell cannot mend this ship, or null. A hull at 0 can be repaired.</summary>
    public static string? RepairRefusal(bool rentalCutter, int hull, int maximumHull) =>
        rentalCutter ? "Repair spells do not work on rental cutters." :
        hull >= maximumHull ? "Your ship's hull is already undamaged." : null;

    /// <summary>Why the caster's condition stops a combat window cast, or null.</summary>
    public static string? ConditionRefusal(bool dead, int hitPoints, IEnumerable<EffectType> effects)
    {
        if (dead || hitPoints <= 0) return "You cannot cast while dead or dying.";
        bool silenced = false;
        foreach (EffectType effect in effects)
        {
            if (Incapacitating.Contains(effect)) return "You cannot cast in your current condition.";
            silenced |= effect == EffectType.Silence;
        }
        return silenced ? "You cannot cast while silenced." : null;
    }
}
