using Anvil.API;

namespace AmiaReforged.Core.Models.Sailing;

public static class ShipSpellDefinitions
{
    public static readonly Dictionary<int, ShipSpellEffectDefinition>
        All =
            new()
            {
                {
                    (int)Spell.Fireball,
                    new ShipSpellEffectDefinition
                    {
                        SpellId = (int)Spell.Fireball,
                        DisplayName = "Fireball",
                        EffectType =
                            ShipSpellEffectType.Offensive,
                        HullDamage = 10,
                        MaxRange = 20.0f,
                        RequiresEnemyTarget = true,
                        RequiresEncounter = true
                    }
                },

                {
                    (int)Spell.LightningBolt,
                    new ShipSpellEffectDefinition
                    {
                        SpellId = (int)Spell.LightningBolt,
                        DisplayName = "Lightning Bolt",
                        EffectType =
                            ShipSpellEffectType.Offensive,
                        HullDamage = 10,
                        MaxRange = 25.0f,
                        RequiresEnemyTarget = true,
                        RequiresEncounter = true
                    }
                },

                {
                    // A level 1 spell, so half the damage of the level 3 ones.
                    (int)Spell.MagicMissile,
                    new ShipSpellEffectDefinition
                    {
                        SpellId = (int)Spell.MagicMissile,
                        DisplayName = "Magic Missile",
                        EffectType =
                            ShipSpellEffectType.Offensive,
                        HullDamage = 5,
                        ImpactVfx = VfxType.ImpMagblue,
                        MaxRange = 20.0f,
                        RequiresEnemyTarget = true,
                        RequiresEncounter = true
                    }
                },

                {
                    (int)Spell.GustOfWind,
                    new ShipSpellEffectDefinition
                    {
                        SpellId = (int)Spell.GustOfWind,
                        DisplayName = "Gust of Wind",
                        EffectType =
                            ShipSpellEffectType.Movement,
                        SpeedMultiplier = 2.0f,
                        Duration =
                            TimeSpan.FromSeconds(60),
                        RequiresEnemyTarget = false,
                        RequiresEncounter = false
                    }
                },

                // Wizard and sorcerer. Bards also get Slow and Invisibility, druids Stoneskin.
                { (int)Spell.IsaacsGreaterMissileStorm, Attack(Spell.IsaacsGreaterMissileStorm, "Greater Missile Storm", 20, 20, VfxType.ImpMagblue) },
                {
                    (int)Spell.Slow,
                    new ShipSpellEffectDefinition
                    {
                        SpellId = (int)Spell.Slow, DisplayName = "Slow", EffectType = ShipSpellEffectType.Control,
                        SpeedMultiplier = 0.5f, Duration = TimeSpan.FromSeconds(60), MaxRange = 20,
                        ImpactVfx = VfxType.ImpSlow, RequiresEnemyTarget = true, RequiresEncounter = true
                    }
                },
                { (int)Spell.Stoneskin, Ward(Spell.Stoneskin, "Stoneskin", 10, VfxType.ImpMagicProtection) },
                {
                    (int)Spell.Invisibility,
                    new ShipSpellEffectDefinition
                    {
                        SpellId = (int)Spell.Invisibility, DisplayName = "Invisibility", EffectType = ShipSpellEffectType.Concealment,
                        Duration = TimeSpan.FromSeconds(60), ImpactVfx = VfxType.FnfSmokePuff
                    }
                },

                // Cleric and druid spells. Other classes with the spell on their list may use it too.
                { (int)Spell.SearingLight, Attack(Spell.SearingLight, "Searing Light", 10, 25, VfxType.ImpSunstrike) },
                { (int)Spell.CallLightning, Attack(Spell.CallLightning, "Call Lightning", 10, 25, VfxType.ImpLightningM) },
                { (int)Spell.FlameStrike, Attack(Spell.FlameStrike, "Flame Strike", 15, 20, VfxType.ImpDivineStrikeFire) },
                { (int)Spell.Crumble, Attack(Spell.Crumble, "Crumble", 20, 20, VfxType.ImpDustExplosion) },
                {
                    (int)Spell.Entangle,
                    new ShipSpellEffectDefinition
                    {
                        SpellId = (int)Spell.Entangle, DisplayName = "Entangle", EffectType = ShipSpellEffectType.Control,
                        SpeedMultiplier = 0.5f, Duration = TimeSpan.FromSeconds(30), MaxRange = 20,
                        ImpactVfx = VfxType.FnfGasExplosionNature, RequiresEnemyTarget = true, RequiresEncounter = true
                    }
                },
                { (int)Spell.CureSeriousWounds, Repair(Spell.CureSeriousWounds, "Cure Serious Wounds", 10, VfxType.ImpHealingM) },
                { (int)Spell.Regenerate, Repair(Spell.Regenerate, "Regenerate", 30, VfxType.ImpHealingX) },
                { (int)Spell.ShieldOfFaith, Ward(Spell.ShieldOfFaith, "Shield of Faith", 5, VfxType.ImpAcBonus) },
                { (int)Spell.Barkskin, Ward(Spell.Barkskin, "Barkskin", 5, VfxType.ImpHeadNature) }
            };

    private static ShipSpellEffectDefinition Attack(Spell spell, string name, int damage, float range, VfxType impact) => new()
    {
        SpellId = (int)spell, DisplayName = name, EffectType = ShipSpellEffectType.Offensive, HullDamage = damage,
        MaxRange = range, ImpactVfx = impact, RequiresEnemyTarget = true, RequiresEncounter = true
    };

    private static ShipSpellEffectDefinition Repair(Spell spell, string name, int hull, VfxType impact) => new()
    { SpellId = (int)spell, DisplayName = name, EffectType = ShipSpellEffectType.Repair, HullRepair = hull, ImpactVfx = impact };

    private static ShipSpellEffectDefinition Ward(Spell spell, string name, int ward, VfxType impact) => new()
    {
        SpellId = (int)spell, DisplayName = name, EffectType = ShipSpellEffectType.Defensive, HullWard = ward,
        Duration = TimeSpan.FromSeconds(60), ImpactVfx = impact
    };
}