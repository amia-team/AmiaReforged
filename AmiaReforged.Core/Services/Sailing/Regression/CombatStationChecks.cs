#if SAILING_REGRESSION
using System.Reflection;
using AmiaReforged.Core.Models.Sailing;
using AmiaReforged.Core.Services;
using AmiaReforged.Core.Services.Sailing;
using Anvil.API;
using Microsoft.EntityFrameworkCore;

/// <summary>The combat station's chart, status panel, weapon switch and layout.</summary>
static class CombatStationChecks
{
    private static ShipState Ship(string id, float x = 320, float y = 320) => new()
    { ShipId = id, ShipName = id, DeckAreaResRef = "deck", AreaResRef = "ship_ocean1", X = x, Y = y };

    private static IEnumerable<NuiElement> All(NuiElement element)
    {
        yield return element;
        IEnumerable<NuiElement> children = element switch
        {
            NuiGroup { Layout: { } layout } => [layout],
            NuiColumn column => column.Children,
            NuiRow row => row.Children,
            _ => []
        };
        foreach (var child in children) foreach (var inner in All(child)) yield return inner;
    }

    public static void Run(Action<bool, string> check)
    {
        Chart(check); Status(check); Window(check);
        Console.WriteLine("PASS: combat station chart at 4x/8x, ship status text, weapon switch and window layout.");
    }

    private static void Chart(Action<bool, string> check)
    {
        NauticalChartFrame Frame(float x) => new("own", "ship_ocean1", new string('1', 256),
            [new("foe", "Foe", x + 20, 330, Heading.East, "brig_e", ChartContactKind.Pirate, true), new("own", "Own", x, 320, Heading.East, "sloop_e", ChartContactKind.OwnShip)],
            [], [], "H", "M", "MANUAL", "Destination: --", "0");
        var chart = NauticalChartRenderer.ForCombatStation();
        var opened = chart.Prepare(Frame(320), 416);
        check(chart.Zoom == 8 && chart.Mode == SailingChartMode.Tactical && opened.Layout != null, "The combat chart opens tactical at 8x.");
        var surface = opened.Layout!.Children.OfType<NuiImage>().Single();
        check(surface.Id == NauticalChartRenderer.CombatSurfaceId && !((NuiValue<string>)surface.Tooltip!).Value!.Contains("Click"),
            "The combat chart is not the helm's course surface and does not offer to plot.");
        foreach (string id in new[] { "chart_zoom_in", "chart_zoom_out", "chart_zoom_reset" }) check(!chart.HandleZoomControl(id) && chart.Zoom == 8, "Helm zoom controls cannot move the combat chart.");
        chart.ToggleMode(); check(chart.Mode == SailingChartMode.Tactical, "The combat chart stays tactical.");
        chart.ToggleCombatZoom();
        check(chart.Zoom == 4 && chart.Prepare(Frame(320), 416).Layout == null && chart.Viewport!.Value.Span == 160, "Switching to 4x reuses the drawing.");
        chart.ToggleCombatZoom(); check(chart.Zoom == 8, "The second switch returns to 8x.");
        chart.ToggleCombatZoom(); chart.InvalidateLayout();
        check(chart.Prepare(Frame(320), 416).Layout != null && chart.Zoom == 4, "REFRESH redraws the chart and keeps the chosen view.");
        check(!chart.Prepare(Frame(322), 416).Changes.Any(c => c.Key.StartsWith("chart_f")), "Charted water costs no fog traffic.");
        var helm = new NauticalChartRenderer(); helm.ToggleCombatZoom();
        check(helm.Zoom == 1 && helm.Prepare(Frame(320), 416).Layout!.Children.OfType<NuiImage>().Single().Id == SailingNuiService.ChartSurfaceId,
            "The helm chart is unchanged.");
    }

    private static void Status(Action<bool, string> check)
    {
        DateTime now = DateTime.UtcNow;
        var ship = Ship("own"); ship.Hull = 80; ship.Underway = true;
        check(CombatStationStatus.Hull(ship) == "HULL: 80/100 | E | UNDERWAY", "Hull line shows hull, heading and movement.");
        check(CombatStationStatus.Effects(ship, [], now) == "EFFECTS: NONE", "No effects reads NONE.");
        ship.WardHull(5, now.AddSeconds(42)); ship.Hide(now.AddSeconds(12));
        check(CombatStationStatus.Effects(ship, [new() { SpellName = "Slow", SpeedMultiplier = .5f, ExpiresAt = now.AddSeconds(30) },
                new() { SpellName = "Old", SpeedMultiplier = .5f, ExpiresAt = now }], now) ==
            "EFFECTS: Shield -5 per hit (42s), Hidden (12s), Slow 50% speed (30s)", "Running effects show their time left; expired ones do not.");
        check(CombatStationStatus.Effects(ship, [], now.AddSeconds(42)) == "EFFECTS: NONE", "Effects leave the panel when they end.");
        ship.Hull = 0; check(CombatStationStatus.Hull(ship).EndsWith("DISABLED"), "A ship at 0 hull reads DISABLED.");
        var states = new ShipSpellEffectStateService(); states.ApplySpeedBoost(ship, "Gust of Wind", 20, TimeSpan.FromSeconds(10));
        check(states.GetActiveEffects(ship, DateTime.UtcNow).Count == 1 && states.GetActiveEffects(ship, DateTime.UtcNow.AddSeconds(11)).Count == 0 &&
            states.GetActiveEffects(Ship("other"), DateTime.UtcNow).Count == 0, "Speed effects are listed per ship while they last.");
        check(CombatStationStatus.Crew(TimeSpan.FromSeconds(3.2), true, true) == "YOUR SHIP SPELL: 4s | NETS: OUT | BOARDERS ON DECK" &&
            CombatStationStatus.Crew(TimeSpan.Zero, false, false) == "YOUR SHIP SPELL: READY | NETS: IN", "Crew line shows spell wait, nets and boarders.");
    }

    private static void Window(Action<bool, string> check)
    {
        Dictionary<Type, object> services = new()
        {
            [typeof(Anvil.Services.EventService)] = new Anvil.Services.EventService([]),
            [typeof(ShipPersistenceOptions)] = new ShipPersistenceOptions { Enabled = false, Backend = SailingPersistenceBackend.Disabled },
            [typeof(SailingPersistenceContextFactory)] = SailingPersistenceContextFactory.ForOptions(
                new DbContextOptionsBuilder<SailingPersistenceDbContext>().UseNpgsql("Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused").Options)
        };
        try
        {
            var resolve = StartupChecks.CreateResolver(services);
            var combat = (ShipCombatService)resolve(typeof(ShipCombatService)); var registry = (ShipRegistryService)resolve(typeof(ShipRegistryService));
            var ship = Ship("switcher"); registry.Register(ship);
            check(combat.GetWeapon(ship).ResRef == "ship_catapult" && combat.CanSwitchWeapon(ship, "ship_ballista") && !combat.CanSwitchWeapon(ship, "ship_catapult") &&
                !combat.CanSwitchWeapon(ship, "ship_cannon"), "Only the other weapon can be chosen, and removed weapons cannot.");
            check(combat.TryEquipWeapon(ship, "ship_ballista") && combat.CanSwitchWeapon(ship, "ship_catapult") && !combat.CanSwitchWeapon(ship, "ship_ballista"),
                "After switching, the buttons swap.");
            check(CombatStationStatus.Weapon(combat.GetWeapon(ship), TimeSpan.FromSeconds(1.2)) == "WEAPON: BALLISTA | RELOADING 2s" &&
                CombatStationStatus.Weapon(combat.GetWeapon(ship), TimeSpan.Zero) == "WEAPON: BALLISTA | READY", "Weapon line shows reload time.");
            ship.Hull = 0; check(!combat.CanSwitchWeapon(ship, "ship_catapult"), "A disabled ship cannot change weapons.");
            var unarmed = new ShipState { ShipId = "bare", ShipName = "bare", DeckAreaResRef = "deck", AreaResRef = "ship_ocean1", AllowsWeapons = false };
            check(!combat.CanSwitchWeapon(unarmed, "ship_ballista") && CombatStationStatus.Weapon(combat.GetWeapon(unarmed), TimeSpan.Zero) == "WEAPON: NONE",
                "An unarmed ship cannot be armed from the station.");

            var station = (ShipCombatNuiService)resolve(typeof(ShipCombatNuiService));
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var weapons = (NuiRow)typeof(ShipCombatNuiService).GetMethod("WeaponButtons", flags)!.Invoke(station, [])!;
            var arguments = new object?[] { new NuiColumn { Children = [weapons] }, null };
            var root = (NuiGroup)typeof(ShipCombatNuiService).GetMethod("StationLayout", flags)!.Invoke(station, arguments)!;
            var map = (NuiGroup)arguments[1]!;
            var elements = All(root).ToArray();
            check(elements.Contains(map) && map.Width == 416 && map.Height == 416 && map.Id == "combat_map_group", "The map group sent updates is the one in the window.");
            var ids = elements.OfType<NuiButton>().Select(b => b.Id).ToArray();
            check(ids.Order().SequenceEqual(new[] { "btn_combat_attack", "btn_combat_ballista", "btn_combat_catapult", "btn_combat_zoom" }),
                "The station has one view switch, ATTACK and both weapon buttons.");
            var body = (NuiRow)root.Element!; var left = (NuiColumn)body.Children[0];
            check(left.Children.Sum(c => c.Height ?? 0) == left.Height && body.Children.Sum(c => c.Width ?? 0) == body.Width &&
                body.Children.All(c => c.Height == body.Height), "Chart, status and controls fit their panels exactly.");
        }
        finally { foreach (object service in services.Values.Distinct().Reverse()) if (service is IDisposable disposable) disposable.Dispose(); }
    }
}
#endif
