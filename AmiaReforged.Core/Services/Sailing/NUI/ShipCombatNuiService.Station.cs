using AmiaReforged.Core.Models.Sailing;
using Anvil.API;

namespace AmiaReforged.Core.Services.Sailing;

/// <summary>The combat station's chart, ship status panel and weapon switch.</summary>
public sealed partial class ShipCombatNuiService
{
    private const float MapSize = NauticalChartGeometry.MinimumDisplaySize; // 416
    private const float HeaderHeight = 28, StatusLine = 24, EffectsHeight = 48, ControlsWidth = 492, PanelGap = 12;
    private const float StationHeight = HeaderHeight + MapSize + 3 * StatusLine + EffectsHeight;
    private const float WindowWidth = MapSize + PanelGap + ControlsWidth + 28;
    private const float WindowHeight = StationHeight + 60;
    private const string ZoomButtonId = "btn_combat_zoom";

    private static readonly (string ButtonId, string ResRef, string Label)[] StationWeapons =
    [
        ("btn_combat_catapult", "ship_catapult", "CATAPULT"),
        ("btn_combat_ballista", "ship_ballista", "BALLISTA")
    ];

    private readonly ShipCombatService _shipCombatService;
    private readonly ShipRegistryService _registry;
    private readonly ShipVisibilityService _visibility;
    private readonly OceanContactService _oceanContacts;
    private readonly ShipNavigationService _navigation;
    private readonly IslandService _islands;
    private readonly ChartDiscoveryService _discovery;
    private readonly ShipSpellEffectStateService _spellStates;
    private readonly FishingService _fishing;
    private readonly DeckRaidService _raids;

    // One chart per open window. REFRESH keeps it, so the chosen zoom survives.
    private readonly Dictionary<string, NauticalChartRenderer> _charts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, NuiGroup> _mapGroups = new(StringComparer.Ordinal);

    private readonly NuiBind<string> _attackBind = new("chart_legend2"); // Written by the tactical chart.
    private readonly NuiBind<string> _zoomBind = new("combat_zoom_label");
    private readonly NuiBind<string> _ownHullBind = new("combat_own_hull");
    private readonly NuiBind<string> _ownWeaponBind = new("combat_own_weapon");
    private readonly NuiBind<string> _ownWeaponDetails = new("combat_own_weapon_details");
    private readonly NuiBind<string> _ownEffectsBind = new("combat_own_effects");
    private readonly NuiBind<string> _ownCrewBind = new("combat_own_crew");

    private NuiRow WeaponButtons()
    {
        var row = new NuiRow { Children = [Button("ATTACK", "btn_combat_attack")] };
        foreach (var weapon in StationWeapons)
        {
            // The weapon in use is greyed out.
            NuiButton button = Button(weapon.Label, weapon.ButtonId);
            button.Enabled = new NuiBind<bool>(weapon.ButtonId + "_on");
            if (_shipCombatService.GetAvailableWeapons().FirstOrDefault(w => w.ResRef == weapon.ResRef) is { } stats)
                button.Tooltip = CombatStationStatus.WeaponDetails(stats);
            row.Children.Add(button);
        }
        return row;
    }

    /// <summary>Chart and ship status on the left, the existing controls on the right.</summary>
    private NuiGroup StationLayout(NuiColumn controls, out NuiGroup mapGroup)
    {
        mapGroup = new NuiGroup { Id = "combat_map_group", Width = MapSize, Height = MapSize, Border = false, Margin = 0, Padding = 0,
            Scrollbars = NuiScrollbars.None, Scissor = true,
            Layout = new NuiRow { Width = MapSize, Height = MapSize, Margin = 0, Padding = 0, Scissor = true } };
        NuiLabel heading = SailingNuiLayout.Label("SHIP STATUS / NORTH UP", HeaderHeight);
        heading.Width = MapSize - 160;
        var header = new NuiRow { Width = MapSize, Height = HeaderHeight, Margin = 0, Padding = 0, Children =
        [
            heading,
            new NuiButton(_zoomBind) { Id = ZoomButtonId, Width = 160, Height = HeaderHeight, Margin = 0, Padding = 2,
                Tooltip = "8x: the fight, about 40 units around your ship. 4x: every ship in sight, about 80 units." }
        ] };
        NuiLabel weapon = SailingNuiLayout.Label(_ownWeaponBind, StatusLine);
        weapon.Tooltip = _ownWeaponDetails;
        var left = new NuiColumn { Width = MapSize, Height = StationHeight, Margin = 0, Padding = 0, Children =
        [
            header, mapGroup,
            SailingNuiLayout.Label(_ownHullBind, StatusLine), weapon,
            SailingNuiLayout.Label(_ownCrewBind, StatusLine), SailingNuiLayout.Text(_ownEffectsBind, EffectsHeight)
        ] };
        foreach (NuiElement line in left.Children) line.Width = MapSize;
        var right = new NuiGroup { Layout = controls, Width = ControlsWidth, Height = StationHeight, Border = false,
            Margin = 0, Padding = 0, Scrollbars = NuiScrollbars.Y };
        // The outer group scrolls on screens too small for the whole window.
        return SailingNuiLayout.Scroll(new NuiRow { Width = MapSize + PanelGap + ControlsWidth, Height = StationHeight, Margin = 0, Padding = 0,
            Children = [left, new NuiSpacer { Width = PanelGap, Height = StationHeight, Margin = 0, Padding = 0 }, right] });
    }

    private void OpenChart(string playerName, NuiGroup mapGroup)
    {
        if (_charts.TryGetValue(playerName, out var chart)) chart.InvalidateLayout();
        else _charts[playerName] = NauticalChartRenderer.ForCombatStation();
        _mapGroups[playerName] = mapGroup;
    }

    private void CloseChart(string playerName)
    {
        _charts.Remove(playerName);
        _mapGroups.Remove(playerName);
    }

    private bool HandleStationClick(NwPlayer player, string elementId)
    {
        if (elementId == ZoomButtonId)
        {
            if (_charts.TryGetValue(player.PlayerName, out var chart)) chart.ToggleCombatZoom();
            RefreshCombatWindow(player);
            return true;
        }
        foreach (var weapon in StationWeapons)
        {
            if (weapon.ButtonId != elementId) continue;
            string? shipName = _physicalShipService.GetShipForPlayer(player.PlayerName);
            if (shipName != null && _helmService.GetShip(shipName) is { } ship)
                _ = _helmService.EquipWeaponFromStation(ship, player, weapon.ResRef); // Equips at once; only saving waits.
            RefreshCombatWindow(player);
            return true;
        }
        return false;
    }

    private void UpdateStation(NwPlayer player, ShipState ship, NuiWindowToken token)
    {
        DateTime now = DateTime.UtcNow;
        ShipWeapon weapon = _shipCombatService.GetWeapon(ship);
        token.SetBindValue(_ownHullBind, CombatStationStatus.Hull(ship));
        token.SetBindValue(_ownWeaponBind, CombatStationStatus.Weapon(weapon, _shipCombatService.GetCooldownRemaining(ship)));
        token.SetBindValue(_ownWeaponDetails, CombatStationStatus.WeaponDetails(weapon));
        token.SetBindValue(_ownEffectsBind, CombatStationStatus.Effects(ship, _spellStates.GetActiveEffects(ship, now), now));
        token.SetBindValue(_ownCrewBind, CombatStationStatus.Crew(_shipSpellService.CooldownRemaining(player.PlayerName),
            _fishing.NetsOut(ship), _raids.IsRaided(ship)));
        bool authorized = _shipCombatService.CanOperateWeapons(ship, player);
        foreach (var option in StationWeapons)
            token.SetBindValue(new NuiBind<bool>(option.ButtonId + "_on"), authorized && _shipCombatService.CanSwitchWeapon(ship, option.ResRef));

        if (!_charts.TryGetValue(player.PlayerName, out var chart) || !_mapGroups.TryGetValue(player.PlayerName, out var mapGroup)) return;
        token.SetBindValue(_zoomBind, chart.Zoom == 8 ? "VIEW: 8x > 4x" : "VIEW: 4x > 8x");
        ShipState? selected = GetSelectedTarget(player);
        string cells = _discovery.CaptureCells(player, ship.AreaResRef);
        // Same sight and fog rules as the helm chart, with the combat window's own target.
        var frame = NauticalChartProjection.Capture(ship, _navigation, _visibility.GetVisibleShips(ship, _registry.GetShips()).ToArray(),
            _oceanContacts.GetVisibleContacts(ship).ToArray(), [], [], _islands.GetIslands(), (x, y) => cells[x * 16 + y] == '1', selected?.ShipId);
        frame = frame with { Tactical = TacticalChartProjection.Capture(frame, ship, selected, _shipCombatService, authorized) };
        var update = chart.Prepare(frame, MapSize);
        if (update.Layout != null) token.SetGroupLayout(mapGroup, update.Layout);
        NauticalChartRenderer.Publish(token, update.Changes);
    }
}
