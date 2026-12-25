using AmiaReforged.Core.Models.Sailing;
using Anvil.API;
using Anvil.API.Events;
using Anvil.Services;
using NLog;

namespace AmiaReforged.Core.Services.Sailing;

/// <summary>
/// Fishing. A: a placeable tagged SAILING_FISHING on a ship deck; anyone aboard clicks it to cast (8 seconds, stay
/// within 3 metres). B: the helmsman's NETS button; while out, the nets haul every 10 seconds. Catches go into the
/// ship's cargo hold through the maritime ledger (saved like any cargo) and sell at port markets. Odds depend on
/// water (shallows or open ocean), motion (still or moving) and gear; a known treasure map fishing spot adds its bonus.
/// Deck visuals SAILING_FISH_ROD and SAILING_FISH_NET show while in use.
/// </summary>
[ServiceBinding(typeof(FishingService))]
public sealed class FishingService
{
    public const string StationTag = "SAILING_FISHING";
    /// <summary>How close (metres) a player must be to the fishing station to cast.</summary>
    public const float StationReach = 6f;
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();
    private readonly FishingState _state = new();
    private readonly FishingDeckVisuals _visuals = new(ShowOnDeck);
    private readonly PhysicalShipService _physical;
    private readonly ShipRegistryService _registry;
    private readonly MaritimeLedgerService _ledger;
    private readonly TreasureMapService _treasureMaps;
    private readonly Random _random = new();

    public FishingService(PhysicalShipService physical, ShipRegistryService registry, MaritimeLedgerService ledger, TreasureMapService treasureMaps)
    {
        _physical = physical; _registry = registry; _ledger = ledger; _treasureMaps = treasureMaps;
    }

    public FishingState State => _state;

    /// <summary>Hooks up every fishing station's click (safe to call again).</summary>
    public void RegisterInteractions()
    {
        foreach (NwPlaceable station in NwObject.FindObjectsWithTag<NwPlaceable>(StationTag))
        {
            station.OnLeftClick -= HandleStationClick;
            station.OnLeftClick += HandleStationClick;
        }
    }

    // ------------------------------------------------------------------ A: fishing station

    private void HandleStationClick(PlaceableEvents.OnLeftClick evt)
    {
        try { Cast(evt.ClickedBy, evt.Placeable); }
        catch (Exception ex) { Log.Error(ex, "Fishing station click failed."); }
    }

    private void Cast(NwPlayer player, NwPlaceable station)
    {
        if (!player.IsValid || player.ControlledCreature is not { IsValid: true } creature) return;
        if (_state.IsCasting(player.PlayerName)) return; // One cast at a time; a second click does nothing.
        ShipState? ship = _physical.GetShipForPlayer(player.PlayerName) is { } name ? _registry.GetShip(name) : null;
        if (ship == null || !_physical.IsPlayerPresent(ship.ShipName, player) ||
            !string.Equals(station.Area?.ResRef, ship.DeckAreaResRef, StringComparison.OrdinalIgnoreCase))
        { player.SendServerMessage("You must be aboard this ship to fish from it."); return; }
        if (!ship.IsActiveWorld) { player.SendServerMessage("The ship must be at sea to fish."); return; }
        if (creature.IsInCombat) { player.SendServerMessage("You cannot fish while fighting."); return; }
        if (creature.Distance(station) > StationReach) { player.SendServerMessage("Move closer to the fishing station to cast."); return; }
        if (HoldFull(ship)) { player.SendServerMessage("The hold is full."); return; }
        _state.TryCast(player.PlayerName, ship.ShipId, DateTime.UtcNow, creature.Position.X, creature.Position.Y);
        player.SendServerMessage("You cast your line...");
    }

    // ------------------------------------------------------------------ B: nets

    /// <summary>The helmsman's NETS button.</summary>
    public void ToggleNets(ShipState ship, NwPlayer player)
    {
        if (_state.NetsOut(ship))
        {
            _state.SetNets(ship, false, DateTime.UtcNow);
            Tell(ship, "The nets are hauled in.");
            return;
        }
        if (!ship.IsActiveWorld) { player.SendServerMessage("The ship must be at sea to cast nets."); return; }
        if (HoldFull(ship)) { player.SendServerMessage("The hold is full."); return; }
        _state.SetNets(ship, true, DateTime.UtcNow);
        Tell(ship, "The nets are cast over the side.");
    }

    public bool NetsOut(ShipState ship) => _state.NetsOut(ship);

    // ------------------------------------------------------------------ tick

    /// <summary>Once per fleet tick, on the main thread, after ships move.</summary>
    public void Tick(IReadOnlyCollection<ShipState> fleet)
    {
        DateTime now = DateTime.UtcNow;
        _state.UpdateMotion(fleet);
        var players = NwModule.Instance.Players.Where(p => p.IsValid).ToDictionary(p => p.PlayerName, StringComparer.Ordinal);
        var ships = fleet.Where(s => !string.IsNullOrWhiteSpace(s.ShipId)).GroupBy(s => s.ShipId).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        // Casts: cancel any that can no longer finish, then land the finished ones.
        foreach (var cast in _state.Casts.ToArray())
        {
            string? reason = CancelReason(cast, players, ships);
            if (reason == null) continue;
            _state.Cancel(cast.Player);
            if (players.TryGetValue(cast.Player, out var p)) p.SendServerMessage(reason);
        }
        foreach (var cast in _state.Finished(now))
            if (players.TryGetValue(cast.Player, out var player) && ships.TryGetValue(cast.ShipId, out var ship))
                Land(ship, FishingGear.Rod, player);

        // Nets: in on docking, storage, a full hold or nobody aboard; otherwise haul on time.
        foreach (var ship in ships.Values.Where(_state.NetsOut))
        {
            if (FishingState.NetsMustComeIn(ship.IsActiveWorld, _physical.GetPlayersAboard(ship.ShipName).Count > 0))
            { _state.SetNets(ship, false, now); continue; }
            if (HoldFull(ship)) { _state.SetNets(ship, false, now); Tell(ship, "The hold is full. The nets are hauled in."); }
        }
        foreach (string id in _state.NetHauls(now))
            if (ships.TryGetValue(id, out var ship)) Land(ship, FishingGear.Net, null);

        _visuals.Update(ships.Values, _state.RodOut, _state.NetsOut);
    }

    private string? CancelReason(FishingCast cast, Dictionary<string, NwPlayer> players, Dictionary<string, ShipState> ships)
    {
        if (!players.TryGetValue(cast.Player, out var player) || player.ControlledCreature is not { IsValid: true } creature) return "Your line is lost.";
        if (!ships.TryGetValue(cast.ShipId, out var ship) || !ship.IsActiveWorld) return "The ship is no longer at sea. You reel in your line.";
        if (!_physical.IsPlayerPresent(ship.ShipName, player)) return "You left the deck. Your line is lost.";
        if (creature.IsInCombat) return "Combat breaks your concentration. Your line is lost.";
        if (FishingState.Strayed(cast, creature.Position.X, creature.Position.Y)) return "You walked away from your line.";
        return null;
    }

    // ------------------------------------------------------------------ the catch

    private static bool HoldFull(ShipState ship) => ship.Cargo.Sum(c => (long)c.Quantity) >= ship.CargoCapacity;

    /// <summary>Rolls one cast or haul with the ship's water, motion and any treasure map bonus, then stows the fish.</summary>
    private void Land(ShipState ship, FishingGear gear, NwPlayer? fisher)
    {
        var water = FishingOdds.Water(ship.AreaResRef, ship.X, ship.Y);
        var motion = _state.Motion(ship);
        int bonus = _treasureMaps.FishingBonus(ship);
        FishSpecies? fish = FishingOdds.Roll(gear, water, motion, bonus, _random);
        if (fish == null)
        {
            if (fisher != null) fisher.SendServerMessage("Nothing bites this time.");
            return; // Empty net hauls stay quiet.
        }
        if (HoldFull(ship)) { fisher?.SendServerMessage("The hold is full. You let the fish go."); return; }
        _ = StowAsync(ship, fish, gear, fisher);
    }

    private async Task StowAsync(ShipState ship, FishSpecies fish, FishingGear gear, NwPlayer? fisher)
    {
        try
        {
            string name = FishName(fish);
            MaritimeResult result = await _ledger.ExecuteAsync([ship], state =>
            {
                var vessel = state.Vessels[ship.ShipId];
                if (vessel.Cargo.Sum(c => (long)c.Quantity) >= ship.CargoCapacity) throw new InvalidOperationException("The hold is full.");
                MaritimeMarketEngine.AddCargo(vessel, fish.Id, 1);
                return 0;
            }, () => _registry.IsCurrent(ship) && ship.IsActiveWorld, kind: "fishing", waitForGate: true, reserveShips: false);
            await NwTask.SwitchToMainThread();
            if (!result.Success)
            {
                if (fisher is { IsValid: true }) fisher.SendServerMessage("The fish slips away before it reaches the hold.");
                return;
            }
            if (gear == FishingGear.Rod) { if (fisher is { IsValid: true }) fisher.SendServerMessage($"You haul in a {name}. It goes into the hold."); }
            else Tell(ship, $"The nets bring in a {name}.");
        }
        catch (Exception ex) { Log.Error(ex, "Stowing a catch failed."); }
    }

    public static string FishName(FishSpecies fish) =>
        System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(fish.Id.Replace('_', ' '));

    private void Tell(ShipState ship, string message)
    {
        var names = _physical.GetPlayersAboard(ship.ShipName);
        foreach (NwPlayer player in NwModule.Instance.Players)
            if (player.IsValid && names.Contains(player.PlayerName)) player.SendServerMessage(message);
    }

    private static void ShowOnDeck(ShipState ship, string tag, bool on)
    {
        foreach (NwPlaceable placeable in NwObject.FindObjectsWithTag<NwPlaceable>(tag))
            if (placeable.IsValid && placeable.Area is { IsValid: true } area &&
                string.Equals(area.ResRef, ship.DeckAreaResRef, StringComparison.OrdinalIgnoreCase))
                placeable.VisibilityOverride = on ? VisibilityMode.Default : VisibilityMode.Hidden;
    }
}
