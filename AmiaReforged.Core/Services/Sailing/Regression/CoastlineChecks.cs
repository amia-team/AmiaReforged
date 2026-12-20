using AmiaReforged.Core.Models.Sailing;
using AmiaReforged.Core.Services.Sailing;
using Anvil.API;

/// <summary>Traced coastlines: data sanity, in-game orientation, and tactical 4x/8x drawing under the fog.</summary>
static class CoastlineChecks
{
    private static ShipState Ship(string id, float x = 320, float y = 320) => new()
    { ShipId = id, ShipName = id, DeckAreaResRef = "deck", AreaResRef = "ship_ocean1", X = x, Y = y, HelmsmanPCKey = "captain" };

    private static bool InsideCoast(float x, float y)
    {
        foreach (var line in ChartCoastlineData.Lines.Where(l => l.Kind == ChartCoastKind.Coast))
        {
            var p = line.Points; int n = p.Length / 2;
            if (p[0] != p[^2] || p[1] != p[^1]) continue; // Only closed coasts have an inside.
            bool inside = false;
            for (int i = 0, j = n - 1; i < n; j = i++)
            {
                float xi = p[i * 2], yi = p[i * 2 + 1], xj = p[j * 2], yj = p[j * 2 + 1];
                if ((yi > y) != (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi) inside = !inside;
            }
            if (inside) return true;
        }
        return false;
    }

    public static void Run(Action<bool, string> check)
    {
        var lines = ChartCoastlineData.Lines;
        check(lines.Count(l => l.Kind == ChartCoastKind.Coast) >= 40 && lines.Any(l => l.Kind == ChartCoastKind.Shallow) &&
              lines.Any(l => l.Kind == ChartCoastKind.Sounding), "The traced chart has coastlines and both shallow-water line kinds.");
        check(lines.All(l => l.Points.Length >= 4 && l.Points.Length % 2 == 0 && l.Points.All(float.IsFinite) &&
              l.Points.Where((_, i) => i % 2 == 0).All(x => x >= l.MinX && x <= l.MaxX && x >= 0 && x <= 640) &&
              l.Points.Where((_, i) => i % 2 == 1).All(y => y >= l.MinY && y <= l.MaxY && y >= 0 && y <= 640)),
            "Every traced line is in world units inside the ocean, within its own bounds.");
        // Points picked from the map as players see it in-game (the stored DDS is flipped by NWN).
        check(InsideCoast(336.4f, 263.6f) && InsideCoast(80.4f, 127.6f),
            "The central island and the large south-west island are inside traced coastlines.");
        check(!InsideCoast(240.4f, 399.6f) && !InsideCoast(160.4f, 279.6f),
            "Open water is outside every traced coastline.");
        check(!InsideCoast(336.4f, 376.4f) && !InsideCoast(80.4f, 512.4f),
            "The coastlines are not upside down: the islands' mirrored positions are open water.");

        var values = new Dictionary<string, object>();
        NauticalChartRenderer.CoastValues(SailingChartMode.Tactical, ChartViewport.Create(640, 2, 336, 263), values);
        check(values["chart_coast_on"] is false && !values.Any(v => v.Key.StartsWith("chart_c") && v.Key.EndsWith("_on") && v.Value is true),
            "Coastlines stay off below 4x.");
        values.Clear();
        NauticalChartRenderer.CoastValues(SailingChartMode.Exploration, ChartViewport.Create(640, 8, 336, 263), values);
        check(values["chart_coast_on"] is false, "Exploration mode never shows the traced coastlines.");
        foreach (int zoom in new[] { 4, 8 })
        {
            values.Clear();
            var viewport = ChartViewport.Create(640, zoom, 336, 263);
            NauticalChartRenderer.CoastValues(SailingChartMode.Tactical, viewport, values);
            int shown = values.Count(v => v.Key.StartsWith("chart_c") && v.Key.EndsWith("_on") && v.Key != "chart_coast_on" && v.Value is true);
            check(values["chart_coast_on"] is true && shown > 0 && shown < lines.Length,
                $"Tactical {zoom}x shows the coastlines in view and skips the rest.");
            check(values.Where(v => v.Key.EndsWith("_points")).All(v => v.Value is List<float> { Count: >= 4 } list && list.All(float.IsFinite)),
                $"Tactical {zoom}x sends projected screen points for every visible coastline.");
        }

        // End to end: the real renderer adds the veil and coastlines under the fog in tactical local layouts.
        var areas = new SailingAreaService(); var obstacles = new ShipObstacleService();
        var navigation = new ShipNavigationService(obstacles, areas);
        var own = Ship("own", 336, 263); var target = Ship("target", 340, 266); target.ShipType = ShipType.Merchant;
        var registry = new ShipRegistryService(); registry.Register(own); registry.Register(target);
        var combat = new ShipCombatService(registry, new ShipEncounterService(), new ShipStatePersistenceService(null!), null!);
        NauticalChartFrame Frame()
        {
            var f = NauticalChartProjection.Capture(own, navigation, new ShipVisibilityService().GetVisibleShips(own, [own, target]),
                [], [], [], [], (_, _) => true, target.ShipId);
            return f with { Tactical = TacticalChartProjection.Capture(f, own, target, combat, true) };
        }
        var renderer = new NauticalChartRenderer();
        renderer.ToggleMode();
        while (renderer.Zoom < 4) renderer.HandleZoomControl("chart_zoom_in");
        var update = renderer.Prepare(Frame(), 640);
        var drawings = update.Layout!.DrawList!;
        int firstCoast = drawings.FindIndex(d => d is ChartBoundPolyLine b && b.Points.Key.StartsWith("chart_c"));
        int veil = drawings.FindIndex(d => d.Enabled is NuiBind<bool> { Key: "chart_coast_on" });
        int firstFog = drawings.FindIndex(d => d.Enabled is NuiBind<bool> { Key: "chart_f0_0" });
        check(veil >= 0 && firstCoast > veil && firstFog > firstCoast &&
              drawings.Count(d => d is ChartBoundPolyLine b && b.Points.Key.StartsWith("chart_c")) == lines.Length,
            "Tactical 4x draws the veil, then every coastline, all under the fog.");
        check(update.Changes.Any(c => c.Key == "chart_coast_on" && c.Value is true), "Tactical 4x switches the coastlines on.");
        renderer.ToggleMode();
        var exploration = renderer.Prepare(Frame(), 640);
        check(!exploration.Layout!.DrawList!.Any(d => d is ChartBoundPolyLine b && b.Points.Key.StartsWith("chart_c")),
            "Exploration layouts contain no coastline drawings.");
    }
}
