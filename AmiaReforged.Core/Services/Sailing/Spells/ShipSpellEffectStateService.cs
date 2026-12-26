using AmiaReforged.Core.Models.Sailing;
using Anvil.API;
using Anvil.Services;
using NLog;

namespace AmiaReforged.Core.Services.Sailing;

[ServiceBinding(typeof(ShipSpellEffectStateService))]
public sealed class ShipSpellEffectStateService
{

    private readonly Dictionary<
        string,
        List<ShipSpellEffectInstance>>
        _activeEffects =
            new(StringComparer.Ordinal);

    private static readonly Logger Log =
        LogManager.GetCurrentClassLogger();

    /// <summary>Read-only view of the speed effects still running on a ship, for status displays.</summary>
    public IReadOnlyList<ShipSpellEffectInstance> GetActiveEffects(ShipState ship, DateTime now) =>
        _activeEffects.TryGetValue(ship.ShipId, out List<ShipSpellEffectInstance>? effects)
            ? effects.Where(e => e.ExpiresAt > now).ToArray() : [];

    public float GetMovementMultiplier(
        ShipState ship)
    {
        if (!_activeEffects.TryGetValue(
                ship.ShipId,
                out List<ShipSpellEffectInstance>? effects))
        {
            return 1.0f;
        }

        DateTime now = DateTime.UtcNow;

        effects.RemoveAll(
            effect =>
                effect.ExpiresAt <= now);

        if (effects.Count == 0)
        {
            _activeEffects.Remove(
                ship.ShipId);

            return 1.0f;
        }

        float multiplier = 1.0f, slowest = 1.0f;

        foreach (ShipSpellEffectInstance effect in effects)
        {
            // Slowing spells (Slow, Entangle) do not add up: only the strongest counts.
            if (effect.SpeedMultiplier < 1.0f) slowest = Math.Min(slowest, effect.SpeedMultiplier);
            else multiplier *=
                effect.SpeedMultiplier;
        }

        return multiplier * slowest;
    }

    public void ApplySpeedBoost(
        ShipState ship,
        string spellName,
        float bonusPercent,
        TimeSpan duration)
    {
        if (!_activeEffects.TryGetValue(
                ship.ShipId,
                out List<ShipSpellEffectInstance>? effects))
        {
            effects =
                new List<ShipSpellEffectInstance>();

            _activeEffects[ship.ShipId] =
                effects;
        }

        effects.RemoveAll(
            effect =>
                string.Equals(
                    effect.SpellName,
                    spellName,
                    StringComparison.OrdinalIgnoreCase));

        effects.Add(
            new ShipSpellEffectInstance
            {
                SpellName = spellName,
                SpeedMultiplier =
                    1.0f + (bonusPercent / 100.0f),
                ExpiresAt =
                    DateTime.UtcNow.Add(duration)
            });

        //Log.Info(
            //$"Ship spell speed boost applied: " +
            //$"Ship={ship.ShipId}, " +
            //$"Spell={spellName}, " +
            //$"Bonus={bonusPercent:0}%, " +
            //$"Duration={duration.TotalSeconds:0.0}s.");
    }

}