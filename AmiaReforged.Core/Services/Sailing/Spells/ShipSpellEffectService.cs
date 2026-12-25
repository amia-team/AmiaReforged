using AmiaReforged.Core.Models.Sailing;
using Anvil.API;
using Anvil.Services;
using NLog;

namespace AmiaReforged.Core.Services.Sailing;

[ServiceBinding(typeof(ShipSpellEffectService))]
public sealed class ShipSpellEffectService
{
    private static readonly Logger Log =
        LogManager.GetCurrentClassLogger();
    //new

    // -------------------------------------------------------------
    // Temporary Fireball damage
    // -------------------------------------------------------------

    // private const int definition.HullDamage = 10;

    // -------------------------------------------------------------
    // Services
    // -------------------------------------------------------------

    private readonly PhysicalShipService _physicalShipService;
    private readonly ShipRegistryService _registry;
    private readonly ShipEncounterService _shipEncounterService;

    private readonly ShipSpellVfxService _shipSpellVfxService;
    private readonly ShipStatePersistenceService _shipStatePersistenceService;
    private readonly ShipSpellEffectStateService _shipSpellEffectStateService;
    private readonly SailingNuiService _sailingNuiService;
    // private readonly ShipCombatNuiService _shipCombatNuiService;
    public ShipSpellEffectService(
    PhysicalShipService physicalShipService,
    ShipRegistryService registry,
    ShipEncounterService shipEncounterService,
    ShipStatePersistenceService shipStatePersistenceService,
    ShipSpellEffectStateService shipSpellEffectStateService,
    //ShipCombatNuiService shipCombatNuiService,
    ShipSpellVfxService shipSpellVfxService,
    SailingNuiService sailingNuiService)
    {
        _physicalShipService =
            physicalShipService;

        //_shipCombatNuiService =
        //   shipCombatNuiService;

        _registry = registry;

        _shipEncounterService =
            shipEncounterService;

        _shipStatePersistenceService =
            shipStatePersistenceService;

        _shipSpellEffectStateService =
            shipSpellEffectStateService;

        _sailingNuiService =
            sailingNuiService;

        _shipSpellVfxService =
        shipSpellVfxService;

        //Log.Info(
        //"Ship Spell Effect Service initialized.");
    }

    //process spell
    public bool CanProcessSpell(NwPlayer player, NwCreature caster, NwSpell spell, ShipState? selectedTarget)
    {
        if (!TryGetDefinition(spell, out ShipSpellEffectDefinition? definition) || definition == null) return false;
        string? sourceName = _physicalShipService.GetShipForPlayer(player.PlayerName);
        ShipState? source = sourceName == null ? null : _registry.GetShip(sourceName);
        string? reason = DefinitionRejection(source, definition, selectedTarget);
        // Was: !ReferenceEquals(player.ControlledCreature, caster). Anvil returns a new wrapper object each
        // time a creature is read, so that test always failed. Compare the game object id instead.
        reason ??= CasterRejection(_physicalShipService.IsPlayerPresent(source!.ShipName, player), caster.IsValid,
            player.ControlledCreature?.ObjectId, caster.ObjectId);
        if (reason == null && !caster.IsDMAvatar && caster.Area?.GetObjectVariable<LocalVariableInt>("NoCasting").Value == 1)
            reason = "NoCasting area restriction";
        if (reason == null) return true;
        Log.Warn("Ship spell validation rejected: player={0}, spell={1}, source={2}, target={3}, reason={4}.",
            player.PlayerName, spell.Id, source?.ShipId, selectedTarget?.ShipId, reason);
        return false;
    }

    public static string? CasterRejection(bool presentAboard, bool casterValid, uint? controlledId, uint casterId) =>
        !presentAboard ? "caster not on the ship's deck or cabin" :
        !casterValid || controlledId != casterId ? "caster is not the controlled character" : null;

    private string? DefinitionRejection(ShipState? source, ShipSpellEffectDefinition definition, ShipState? selectedTarget)
    {
        if (!_registry.IsCurrent(source) || !ShipActionRules.IsActive(source) || source!.IsDisabled) return "source inactive/unregistered/disabled";
        if (definition.RequiresEnemyTarget || definition.RequiresEncounter)
        {
            if (!_registry.IsCurrent(selectedTarget) || !ShipActionRules.CanInteract(source, selectedTarget) ||
                selectedTarget!.IsDisabled || !_shipEncounterService.IsInEncounter(source, selectedTarget)) return "target missing/inactive/outside encounter";
            if (definition.MaxRange > 0 && ShipActionRules.Distance(source, selectedTarget) > definition.MaxRange) return "target outside spell range";
        }
        return null;
    }

    private bool ApplyHullSpell(ShipState source, ShipState target, ShipSpellEffectDefinition definition,
        Action<ShipState> impact, out int damage)
    {
        damage = 0;
        if (definition.EffectType != ShipSpellEffectType.Offensive || DefinitionRejection(source, definition, target) != null) return false;
        damage = target.ApplyHullDamage(definition.HullDamage);
        impact(target);
        Log.Info("Ship spell damage: spell={0}, source={1}, target={2}, damage={3}, hull={4}.",
            definition.SpellId, source.ShipId, target.ShipId, damage, target.Hull);
        return true;
    }

    private bool ApplyMovementSpell(ShipState source, ShipSpellEffectDefinition definition)
    {
        if (definition.EffectType != ShipSpellEffectType.Movement || DefinitionRejection(source, definition, null) != null) return false;
        _shipSpellEffectStateService.ApplySpeedBoost(source, definition.DisplayName,
            (definition.SpeedMultiplier - 1f) * 100f, definition.Duration);
        return true;
    }

    public bool ProcessSpell(
      NwPlayer player,
      NwCreature caster,
      NwSpell spell,
      ShipState? selectedTarget,
      bool playCasterAnimation = true)
    {
        if (!TryGetDefinition(
                spell,
                out ShipSpellEffectDefinition? definition) ||
            definition == null)
        {
            Log.Debug(
                $"No sailing spell definition found: " +
                $"Spell={spell.Name}, " +
                $"SpellId={spell.Id}.");

            return false;
        }

        if (!CanProcessSpell(player, caster, spell, selectedTarget)) return false;
        if (playCasterAnimation) _shipSpellVfxService.PlayCasterSpellVfx(caster, spell);

        //Log.Info(
        //$"Processing sailing spell definition: " +
        //$"Spell={definition.DisplayName}, " +
        //$"Type={definition.EffectType}.");

        switch (definition.EffectType)
        {
            case ShipSpellEffectType.Offensive:

                if (spell.Id == (int)Spell.Fireball)
                {
                    return ProcessFireball(
                       player,
                       caster,
                       definition,
                       selectedTarget);
                }

                if (spell.Id == (int)Spell.LightningBolt)
                {
                    return ProcessLightningBolt(
                     player,
                     caster,
                     definition,
                     selectedTarget);
                }

                if (spell.Id == (int)Spell.MagicMissile) return ProcessMagicMissile(player, caster, definition, selectedTarget);

                return false;

            case ShipSpellEffectType.Movement:

                if (spell.Id == (int)Spell.GustOfWind)
                {
                    return ProcessGustOfWind(
                        player,
                        caster);
                }

                return false;

            case ShipSpellEffectType.Defensive:
            case ShipSpellEffectType.Control:

                Log.Debug(
                    $"Sailing spell type " +
                    $"'{definition.EffectType}' " +
                    $"has no processor yet.");

                return false;

            default:

                return false;
        }
    }
    // -------------------------------------------------------------
    // Fireball
    // -------------------------------------------------------------

    public bool ProcessFireball(
      NwPlayer player,
      NwCreature caster,
      ShipSpellEffectDefinition definition,
      ShipState? selectedTarget)
    {

        string? shipName =
            _physicalShipService.GetShipForPlayer(
                player.PlayerName);

        // rest of existing code...

        if (shipName == null)
        {
            Log.Debug(
                $"Fireball ignored: " +
                $"Player={player.PlayerName} is not aboard a ship.");

            return false;
        }

        ShipState? attackingShip =
            _registry.GetShip(shipName);

        if (attackingShip == null)
        {
            Log.Warn(
                $"Fireball failed: " +
                $"Could not resolve ShipState for '{shipName}'.");

            return false;
        }

        ShipState? targetShip = null;
        ShipEncounter? encounter = null;

        if (definition.RequiresEncounter)
        {
            targetShip = selectedTarget;

            if (targetShip == null ||
                !_shipEncounterService.TryGetEncounter(
                    attackingShip,
                    targetShip,
                    out encounter) ||
                encounter == null)
            {
                player.SendServerMessage(
                    "There is no enemy ship in range.");

                //Log.Info(
                //$"Fireball failed: " +
                //$"Ship={attackingShip.ShipName} " +
                //$"requires an encounter target.");

                return false;
            }
        }

        if (targetShip == null)
        {
            Log.Warn(
                $"Fireball failed: " +
                $"No target ship was resolved.");

            return false;
        }

        if (!string.Equals(
                attackingShip.AreaResRef,
                targetShip.AreaResRef,
                StringComparison.OrdinalIgnoreCase))
        {
            Log.Warn(
                $"Fireball rejected: " +
                $"Ships are no longer in the same area. " +
                $"Attacker={attackingShip.AreaResRef}, " +
                $"Target={targetShip.AreaResRef}.");

            return false;
        }
        if (definition.MaxRange > 0.0f &&
            ShipActionRules.Distance(attackingShip, targetShip) > definition.MaxRange)
        {
            player.SendServerMessage(
                $"{definition.DisplayName} is out of range. " +
                $"Range: {definition.MaxRange:0.0}, " +
                $"Distance: {ShipActionRules.Distance(attackingShip, targetShip):0.0}.");

            //Log.Info(
            //$"{definition.DisplayName} rejected: " +
            //$"Ship={attackingShip.ShipName}, " +
            //$"Target={targetShip.ShipName}, " +
            //$"Distance={encounter.Distance:0.00}, " +
            //$"MaxRange={definition.MaxRange:0.00}.");

            return false;
        }

        int previousHull =
        targetShip.Hull;

        if (!ApplyHullSpell(attackingShip, targetShip, definition, _shipSpellVfxService.PlayFireball, out int actualDamage)) return false;
        ShipSpellDeckVfx.Fireball(caster, attackingShip, targetShip); // Seen on the caster's own deck.
        if (targetShip.Hull <= 0)
        {
            targetShip.Hull = 0;
            targetShip.Underway = false;
        }

        _ = _shipStatePersistenceService.SaveState(
            targetShip);

        player.SendServerMessage(
            $"Your Fireball strikes the {targetShip.ShipName} " +
            $"for {actualDamage} hull damage.");

        _sailingNuiService.ShowCombatMessage(
            player,
            $"🔥 FIREBALL\n" +
            $"{targetShip.ShipName}\n" +
            $"Hull: {previousHull}/{targetShip.MaximumHull} → {targetShip.Hull}/{targetShip.MaximumHull}");

        foreach (
            string playerName
            in _physicalShipService.GetPlayersAboard(
                targetShip.ShipName))
        {
            NwPlayer? targetPlayer =
                NwModule.Instance.Players.FirstOrDefault(
                    p =>
                        string.Equals(
                            p.PlayerName,
                            playerName,
                            StringComparison.Ordinal));

            if (targetPlayer == null)
                continue;

            targetPlayer.SendServerMessage(
                $"The {targetShip.ShipName} is struck by a Fireball " +
                $"for {actualDamage} hull damage.");

            _sailingNuiService.ShowCombatMessage(
                targetPlayer,
                $"🔥 FIREBALL IMPACT\n" +
                $"{targetShip.ShipName}\n" +
                $"Hull: {previousHull}/{targetShip.MaximumHull} → {targetShip.Hull}/{targetShip.MaximumHull}");
        }

        //Log.Info(
        //$"Ship Fireball hit: " +
        //$"Attacker={attackingShip.ShipName}, " +
        //$"Target={targetShip.ShipName}, " +
        //$"Distance={encounter?.Distance:0.00}, " +
        //$"Damage={definition.HullDamage}, " +
        //$"Hull={previousHull}->{targetShip.Hull}.");

        return true;
    }
    //lightning bolt
    public bool ProcessLightningBolt(
    NwPlayer player,
    NwCreature caster,
    ShipSpellEffectDefinition definition,
    ShipState? selectedTarget)
    {
        string? shipName =
            _physicalShipService.GetShipForPlayer(
                player.PlayerName);

        if (shipName == null)
        {
            Log.Debug(
                $"Lightning Bolt ignored: " +
                $"Player={player.PlayerName} is not aboard a ship.");

            return false;
        }

        ShipState? attackingShip =
            _registry.GetShip(shipName);

        if (attackingShip == null)
        {
            Log.Warn(
                $"Lightning Bolt failed: " +
                $"Could not resolve ShipState for '{shipName}'.");

            return false;
        }

        ShipState? targetShip = selectedTarget;

        if (targetShip == null ||
            !_shipEncounterService.TryGetEncounter(
                attackingShip,
                targetShip,
                out ShipEncounter? encounter) ||
            encounter == null)
        {
            player.SendServerMessage(
                "There is no enemy ship in range.");

            //Log.Info(
            //$"Lightning Bolt failed: " +
            //$"Ship={attackingShip.ShipName} has no encounter target.");

            return false;
        }

        if (!string.Equals(
                attackingShip.AreaResRef,
                targetShip.AreaResRef,
                StringComparison.OrdinalIgnoreCase))
        {
            Log.Warn(
                $"Lightning Bolt rejected: " +
                $"Ships are no longer in the same area. " +
                $"Attacker={attackingShip.AreaResRef}, " +
                $"Target={targetShip.AreaResRef}.");

            return false;
        }
        if (definition.MaxRange > 0.0f &&
            ShipActionRules.Distance(attackingShip, targetShip) > definition.MaxRange)
        {
            player.SendServerMessage(
                $"{definition.DisplayName} is out of range. " +
                $"Range: {definition.MaxRange:0.0}, " +
                $"Distance: {ShipActionRules.Distance(attackingShip, targetShip):0.0}.");

            //Log.Info(
            //$"{definition.DisplayName} rejected: " +
            //$"Ship={attackingShip.ShipName}, " +
            //$"Target={targetShip.ShipName}, " +
            //$"Distance={encounter.Distance:0.00}, " +
            //$"MaxRange={definition.MaxRange:0.00}.");

            return false;
        }
        int damage =
        definition.HullDamage;

        int previousHull =
            targetShip.Hull;

        if (!ApplyHullSpell(attackingShip, targetShip, definition, _shipSpellVfxService.PlayLightningBolt, out damage)) return false;
        ShipSpellDeckVfx.LightningBolt(caster, attackingShip, targetShip); // Seen on the caster's own deck.
        if (targetShip.Hull <= 0)
        {
            targetShip.Hull = 0;
            targetShip.Underway = false;
        }

        _ = _shipStatePersistenceService.SaveState(
            targetShip);

        player.SendServerMessage(
            $"Your Lightning Bolt strikes the " +
            $"{targetShip.ShipName} for {damage} hull damage.");

        _sailingNuiService.ShowCombatMessage(
            player,
            $"⚡ LIGHTNING BOLT\n" +
            $"{targetShip.ShipName}\n" +
            $"Hull: {previousHull}/{targetShip.MaximumHull} → {targetShip.Hull}/{targetShip.MaximumHull}");

        foreach (
            string playerName
            in _physicalShipService.GetPlayersAboard(
                targetShip.ShipName))
        {
            NwPlayer? targetPlayer =
                NwModule.Instance.Players.FirstOrDefault(
                    p =>
                        string.Equals(
                            p.PlayerName,
                            playerName,
                            StringComparison.Ordinal));

            if (targetPlayer == null)
                continue;

            targetPlayer.SendServerMessage(
                $"The {targetShip.ShipName} is struck by " +
                $"a Lightning Bolt for {damage} hull damage.");

            _sailingNuiService.ShowCombatMessage(
                targetPlayer,
                $"⚡ LIGHTNING BOLT IMPACT\n" +
                $"{targetShip.ShipName}\n" +
                $"Hull: {previousHull}/{targetShip.MaximumHull} → {targetShip.Hull}/{targetShip.MaximumHull}");
        }

        //Log.Info(
        //$"Ship Lightning Bolt hit: " +
        //$"Attacker={attackingShip.ShipName}, " +
        //$"Target={targetShip.ShipName}, " +
        //$"Distance={encounter.Distance:0.00}, " +
        //$"Damage={damage}, " +
        //$"Hull={previousHull}->{targetShip.Hull}.");

        return true;
    }
    // -------------------------------------------------------------
    // Magic Missile
    // -------------------------------------------------------------

    private bool ProcessMagicMissile(NwPlayer player, NwCreature caster, ShipSpellEffectDefinition definition, ShipState? target)
    {
        // Range, encounter and target were checked by CanProcessSpell, and ApplyHullSpell checks them again.
        string? shipName = _physicalShipService.GetShipForPlayer(player.PlayerName);
        ShipState? source = shipName == null ? null : _registry.GetShip(shipName);
        if (source == null || target == null) return false;
        int previousHull = target.Hull;
        if (!ApplyHullSpell(source, target, definition, _shipSpellVfxService.PlayMagicMissile, out int damage)) return false;
        ShipSpellDeckVfx.MagicMissile(caster, source, target); // Seen on the caster's own deck.
        if (target.Hull <= 0) target.Underway = false;
        _ = _shipStatePersistenceService.SaveState(target);

        string hull = $"{target.ShipName}\nHull: {previousHull}/{target.MaximumHull} → {target.Hull}/{target.MaximumHull}";
        player.SendServerMessage($"Your Magic Missiles strike the {target.ShipName} for {damage} hull damage.");
        _sailingNuiService.ShowCombatMessage(player, $"✨ MAGIC MISSILE\n{hull}");
        var aboard = _physicalShipService.GetPlayersAboard(target.ShipName);
        foreach (NwPlayer crew in NwModule.Instance.Players.Where(p => p.IsValid && aboard.Contains(p.PlayerName)))
        {
            crew.SendServerMessage($"The {target.ShipName} is struck by Magic Missiles for {damage} hull damage.");
            _sailingNuiService.ShowCombatMessage(crew, $"✨ MAGIC MISSILE IMPACT\n{hull}");
        }
        return true;
    }
    // -------------------------------------------------------------
    // Gust of Wind
    // -------------------------------------------------------------

    public bool ProcessGustOfWind(
        NwPlayer player,
        NwCreature caster)
    {
        string? shipName =
            _physicalShipService.GetShipForPlayer(
                player.PlayerName);

        if (shipName == null)
        {
            Log.Debug(
                $"Gust of Wind ignored: " +
                $"Player={player.PlayerName} is not aboard a ship.");

            return false;
        }

        ShipState? ship =
            _registry.GetShip(shipName);

        if (ship == null)
        {
            Log.Warn(
                $"Gust of Wind failed: " +
                $"Could not resolve ShipState for '{shipName}'.");

            return false;
        }

        if (!ApplyMovementSpell(ship, ShipSpellDefinitions.All[(int)Spell.GustOfWind])) return false;

        player.SendServerMessage(
            "Gust of Wind fills your sails! " +
            "Your ship's movement speed is doubled for 60 seconds.");

        _sailingNuiService.ShowCombatMessage(
            player,
            "🌬 GUST OF WIND\n" +
            "Movement Speed: 2x\n" +
            "Duration: 60 seconds");



        //Log.Info(
        //$"Ship Gust of Wind applied: " +
        //$"Ship={ship.ShipName}, " +
        //$"Caster={player.PlayerName}, " +
        //$"Multiplier=2.0x, " +
        //$"Duration=60s.");

        return true;
    }
    public static bool TryGetDefinition(
     NwSpell spell,
     out ShipSpellEffectDefinition? definition)
    {
        return ShipSpellDefinitions.All.TryGetValue(
            spell.Id,
            out definition);
    }
    public static IReadOnlyCollection<ShipSpellEffectDefinition>
    GetDefinitions()
    {
        return ShipSpellDefinitions.All.Values;
    }
}
