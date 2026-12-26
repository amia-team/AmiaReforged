using System.Globalization;
using AmiaReforged.Core.Models.Sailing;

namespace AmiaReforged.Core.Services.Sailing;

/// <summary>Text for the combat station's ship status panel. Presentation only; nothing here changes a ship.</summary>
public static class CombatStationStatus
{
    private static string Text(FormattableString text) => FormattableString.Invariant(text);
    private static string Seconds(TimeSpan time) => Math.Max(1, Math.Ceiling(time.TotalSeconds)).ToString("0", CultureInfo.InvariantCulture) + "s";

    public static string Hull(ShipState ship) => Text($"HULL: {ship.Hull}/{ship.MaximumHull} | ") +
        NauticalChartGeometry.HeadingSuffix(ship.Heading).ToUpperInvariant() + " | " +
        (ship.IsDisabled ? "DISABLED" : ship.Underway ? "UNDERWAY" : "STOPPED");

    public static string Weapon(ShipWeapon weapon, TimeSpan reload) => weapon.Damage <= 0 ? "WEAPON: NONE" :
        $"WEAPON: {weapon.DisplayName.ToUpperInvariant()} | " + (reload > TimeSpan.Zero ? $"RELOADING {Seconds(reload)}" : "READY");

    public static string WeaponDetails(ShipWeapon weapon) => weapon.Damage <= 0 ? "This vessel is unarmed." :
        Text($"{weapon.DisplayName}: {weapon.Damage} damage, range {weapon.MaxRange:0.#}, reload {weapon.Cooldown.TotalSeconds:0.#}s, ") +
        (weapon.Arc == WeaponArc.Broadside ? "fires to either side." : weapon.Arc == WeaponArc.Forward ? "fires ahead." : $"arc {weapon.Arc}.");

    public static string Effects(ShipState ship, IEnumerable<ShipSpellEffectInstance> effects, DateTime now)
    {
        var active = new List<string>();
        if (ship.ActiveWard(now) is > 0 and var ward) active.Add(Text($"Shield -{ward} per hit ({Seconds(ship.WardRemaining(now))})"));
        if (ship.IsHidden(now)) active.Add($"Hidden ({Seconds(ship.HiddenRemaining(now))})");
        foreach (var effect in effects.Where(e => e.ExpiresAt > now).OrderBy(e => e.SpellName, StringComparer.Ordinal))
            active.Add(Text($"{effect.SpellName} {effect.SpeedMultiplier * 100:0}% speed ({Seconds(effect.ExpiresAt - now)})"));
        return "EFFECTS: " + (active.Count == 0 ? "NONE" : string.Join(", ", active));
    }

    public static string Crew(TimeSpan spellWait, bool netsOut, bool raided) =>
        "YOUR SHIP SPELL: " + (spellWait > TimeSpan.Zero ? Seconds(spellWait) : "READY") +
        " | NETS: " + (netsOut ? "OUT" : "IN") + (raided ? " | BOARDERS ON DECK" : "");
}
