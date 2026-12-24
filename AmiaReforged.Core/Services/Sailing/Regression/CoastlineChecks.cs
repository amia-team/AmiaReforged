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
        // Coastlines were off below 4x; they now show at every tactical zoom (checked in the loop below).
        // NauticalChartRenderer.CoastValues(SailingChartMode.Tactical, ChartViewport.Create(640, 2, 336, 263), values);
        // check(values["chart_coast_on"] is false && ..., "Coastlines stay off below 4x.");
        NauticalChartRenderer.CoastValues(SailingChartMode.Exploration, ChartViewport.Create(640, 8, 336, 263), values);
        check(values["chart_coast_on"] is false, "Exploration mode never shows the traced coastlines.");
        // foreach (int zoom in new[] { 4, 8 })
        // foreach (int zoom in new[] { 1, 2, 4, 8 })
        NauticalChartRenderer.CoastValues(SailingChartMode.Tactical, ChartViewport.Create(640, 1, 336, 263), values);
        check(values["chart_coast_on"] is false && !values.Any(v => v.Key.StartsWith("chart_c") && v.Key.EndsWith("_on") && v.Value is true),
            "Tactical 1x shows the plain map, with no drawn coastlines.");
        foreach (int zoom in new[] { 2, 4, 8 })
        {
            values.Clear();
            var viewport = ChartViewport.Create(640, zoom, 336, 263);
            NauticalChartRenderer.CoastValues(SailingChartMode.Tactical, viewport, values);
            int shown = values.Count(v => v.Key.StartsWith("chart_c") && v.Key.EndsWith("_on") && v.Key != "chart_coast_on" && v.Value is true);
            check(values["chart_coast_on"] is true && shown > 0 && (zoom == 1 ? shown == lines.Length : shown < lines.Length),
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
        foreach (int low in new[] { 2, 1 })
        {
            renderer.HandleZoomControl(low == 2 ? "chart_zoom_out" : "chart_zoom_reset");
            var lowUpdate = renderer.Prepare(Frame(), 640);
            drawings = lowUpdate.Layout?.DrawList ?? drawings; var lowDrawings = drawings; // 4x to 2x keeps the same layout.
            int lowVeil = lowDrawings.FindIndex(d => d.Enabled is NuiBind<bool> { Key: "chart_coast_on" });
            int lowCoast = lowDrawings.FindIndex(d => d is ChartBoundPolyLine b && b.Points.Key.StartsWith("chart_c"));
            int lowFog = lowDrawings.FindIndex(d => d.Enabled is NuiBind<bool> { Key: "chart_f0_0" });
            int lastArt = lowDrawings.FindLastIndex(d => d is NuiDrawListImage);
            if (low == 1)
            {
                check(renderer.Zoom == 1 && lowVeil < 0 && lowCoast < 0, "Tactical 1x layouts contain no coastline drawings.");
                continue;
            }
            check(renderer.Zoom == low && lowVeil > lastArt && lowCoast > lowVeil && lowFog > lowCoast &&
                  (lowUpdate.Changes.Any(c => c.Key == "chart_coast_on" && c.Value is true) ||
                   lowUpdate.Layout == null && !lowUpdate.Changes.Any(c => c.Key == "chart_coast_on")), // still on from 4x
                $"Tactical {low}x draws the veil over the map art, then the coastlines, all under the fog.");
        }
        renderer.ToggleMode();
        var exploration = renderer.Prepare(Frame(), 640);
        check(!exploration.Layout!.DrawList!.Any(d => d is ChartBoundPolyLine b && b.Points.Key.StartsWith("chart_c")),
            "Exploration layouts contain no coastline drawings.");
    }
}

/// <summary>Traced land used for movement: real coast is solid, open water is clear, and a stranded ship can leave.</summary>
static class TracedLandChecks
{
    private static ShipState Ship(string id, float x, float y, Heading heading) => new()
    { ShipId = id, ShipName = id, DeckAreaResRef = "deck", AreaResRef = "ship_ocean1", X = x, Y = y, Heading = heading, HelmsmanPCKey = id };

    public static void Run(Action<bool, string> check)
    {
        var land = ShipLandData.Polygons;
        check(land.Length >= 30 && land.All(p => p.Points.Length >= 8 && p.Points.Length % 2 == 0 && p.Points[0] == p.Points[^2] &&
              p.Points[1] == p.Points[^1] && p.Points.All(v => float.IsFinite(v) && v >= 0 && v <= 640)),
            "Every traced land outline is closed and inside the ocean.");

        var obstacles = new ShipObstacleService();
        check(obstacles.UseTracedLand, "Traced land is on by default.");
        check(!obstacles.CanMoveTo("ship_ocean1", 336.4f, 263.6f) && !obstacles.CanMoveTo("ship_ocean1", 80.4f, 127.6f),
            "Ships cannot sail onto the central island or the large south-west island.");
        check(obstacles.CanMoveTo("ship_ocean1", 240.4f, 399.6f) && obstacles.CanMoveTo("ship_ocean1", 160.4f, 279.6f) &&
              obstacles.CanMoveTo("ship_ocean1", 336.4f, 376.4f), "Open water, including the islands' mirrored positions, is sailable.");
        var coastPoints = ChartCoastlineData.Lines.Where(l => l.Kind == ChartCoastKind.Coast && l.Points[0] == l.Points[^2] && l.Points[1] == l.Points[^1])
            .SelectMany(l => Enumerable.Range(0, l.Points.Length / 2).Select(i => (X: l.Points[i * 2], Y: l.Points[i * 2 + 1]))).ToArray();
        check(coastPoints.Count(p => !obstacles.CanMoveTo("ship_ocean1", p.X, p.Y)) >= coastPoints.Length * 0.98,
            "The collision outline sits offshore: the drawn island coastlines are inside the blocked area.");
        check(!obstacles.IsSegmentClear("ship_ocean1", 300, 263.6f, 395, 263.6f) && obstacles.IsSegmentClear("ship_ocean1", 200, 400, 260, 400),
            "A straight path across an island is blocked; a path across open water is clear.");
        check(obstacles.GetObstacleAt("ship_ocean1", 336.4f, 263.6f)?.Name.StartsWith("Traced land") == true &&
              obstacles.GetObstacleAt("ship_ocean1", 240.4f, 399.6f) == null && obstacles.GetObstacles("ship_ocean1").Count == land.Length,
            "Heading checks and the chart planner see the traced land.");
        check(obstacles.CanMoveTo("some_other_area", 336.4f, 263.6f), "Traced land applies to ship_ocean1 only.");
        var boxes = new ShipObstacleService { UseTracedLand = false };
        boxes.RegisterObstacle(new SailingObstacle { Name = "test box", AreaResRef = "ship_ocean1", MinX = 70, MaxX = 80, MinY = 70, MaxY = 80 });
        check(boxes.CanMoveTo("ship_ocean1", 336.4f, 263.6f) && !boxes.CanMoveTo("ship_ocean1", 75, 75),
            "Switching traced land off goes back to registered boxes only (the old hand-placed boxes are already off).");

        check(!ShipMovementService.CanEnter(false, false) && ShipMovementService.CanEnter(true, false) && ShipMovementService.CanEnter(false, true),
            "Ships may not enter land, unless they are already on land and sailing off it.");
        var areas = new SailingAreaService(); var movement = new ShipMovementService(areas, obstacles);
        var stranded = Ship("stranded", 336.4f, 263.6f, Heading.West);
        check(movement.TryMove(stranded, 1) && stranded.X < 336.4f, "A ship stuck on land can still move, so it can sail back to open water.");
        var sailing = Ship("sailing", 300, 263.6f, Heading.East);
        int steps = 0; while (steps < 200 && movement.TryMove(sailing, 1)) steps++;
        check(steps > 0 && steps < 200 && obstacles.CanMoveTo("ship_ocean1", sailing.X, sailing.Y) && sailing.X < 336.4f,
            "A ship sailing at an island stops at the coast, still in open water.");

        var planner = new ShipRoutePlannerService(areas);
        var start = Ship("planner", 300, 263.6f, Heading.East);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var route = planner.BuildChartRoute(start, new ChartPoint(395, 263.6f), obstacles);
        watch.Stop();
        bool clear = route != null;
        float x = start.X, y = start.Y;
        foreach (var w in route?.Waypoints ?? []) { clear &= obstacles.IsSegmentClear("ship_ocean1", x, y, w.X, w.Y); x = w.X; y = w.Y; }
        check(clear && route!.Waypoints.Count >= 2, "A chart course to the far side of an island goes around the traced coast.");

        // Step 2: every port and merchant stop is open water with room to manoeuvre, and the merchant's leg is clear.
        bool OpenWater(float px, float py) => obstacles.CanMoveTo("ship_ocean1", px, py) &&
            Enumerable.Range(0, 16).All(i => obstacles.CanMoveTo("ship_ocean1", px + 3 * MathF.Cos(i * MathF.PI / 8), py + 3 * MathF.Sin(i * MathF.PI / 8)));
        var ports = new IslandService().GetIslands().Where(p => p.OceanArea == "ship_ocean1").ToArray();
        check(ports.Length >= 2 && ports.All(p => OpenWater(p.OceanX, p.OceanY)),
            "Every port's sea position (dock centre, new and returned ships, rental cutters) is open water with 3 units clear all round.");
        var merchantNav = new ShipNavigationService(obstacles, areas);
        var merchant = Ship("merchant", 120, 90, Heading.West); merchant.ShipType = ShipType.Merchant;
        new MerchantTradeRouteService(merchantNav).AssignDriftwoodSouthportRoute(merchant);
        var stops = merchantNav.GetRoute(merchant)!.Waypoints;
        check(stops.All(s => OpenWater(s.X, s.Y)) && stops.All(s => ports.Any(p => p.OceanX == s.X && p.OceanY == s.Y)),
            "The merchant's stops are open water and match their ports' sea positions.");
        check(obstacles.IsSegmentClear("ship_ocean1", stops[0].X, stops[0].Y, stops[1].X, stops[1].Y),
            "The merchant's leg between Driftwood and Southport crosses no land.");
        Console.WriteLine($"Traced land: {land.Length} outlines; chart course around an island planned in {watch.ElapsedMilliseconds} ms.");
    }
}

/// <summary>Step 3: chart courses start on the heading nearest the click and every leg is one the autopilot sails exactly.</summary>
static class ChartPlannerChecks
{
    private static bool ExactHeading(ChartPoint a, ChartPoint b)
    { float dx = MathF.Abs(b.X - a.X), dy = MathF.Abs(b.Y - a.Y); return dx < .001f || dy < .001f || MathF.Abs(dx - dy) < .01f; }

    private static float Bearing(ChartPoint a, ChartPoint b) => MathF.Atan2(b.Y - a.Y, b.X - a.X) * 180 / MathF.PI;
    private static float AngleGap(float a, float b) { float d = MathF.Abs(a - b) % 360; return d > 180 ? 360 - d : d; }

    public static void Run(Action<bool, string> check)
    {
        var areas = new SailingAreaService(); var obstacles = new ShipObstacleService();
        var planner = new ShipRoutePlannerService(areas); var nav = new ShipNavigationService(obstacles, areas);
        ShipState Ship(float x, float y) => new()
        { ShipId = "planner", ShipName = "planner", DeckAreaResRef = "deck", AreaResRef = "ship_ocean1", X = x, Y = y, HelmsmanPCKey = "planner" };
        bool Valid(ShipState ship, ShipNavigationRoute? route, ChartPoint goal)
        {
            if (route == null || route.Waypoints.Count == 0 || route.Waypoints[^1].X != goal.X || route.Waypoints[^1].Y != goal.Y) return false;
            var from = new ChartPoint(ship.X, ship.Y);
            foreach (var w in route.Waypoints)
            {
                var to = new ChartPoint(w.X, w.Y);
                if (!ExactHeading(from, to) || !obstacles.IsSegmentClear("ship_ocean1", from.X, from.Y, to.X, to.Y)) return false;
                from = to;
            }
            return true;
        }

        // Open water, every direction: two legs at most, starting within 22.5 degrees of the click's bearing.
        var origin = new ChartPoint(200, 330);
        bool openValid = true, openShort = true, openBearing = true, steering = true;
        for (int degrees = 0; degrees < 360; degrees += 7)
        {
            var goal = new ChartPoint(origin.X + 30 * MathF.Cos(degrees * MathF.PI / 180), origin.Y + 30 * MathF.Sin(degrees * MathF.PI / 180));
            if (!obstacles.CanMoveTo("ship_ocean1", goal.X, goal.Y)) continue; // A click on land is refused, as intended.
            var ship = Ship(origin.X, origin.Y);
            var route = planner.BuildChartRoute(ship, goal, obstacles);
            openValid &= Valid(ship, route, goal);
            if (route == null) continue;
            openShort &= route.Waypoints.Count <= 2;
            var first = new ChartPoint(route.Waypoints[0].X, route.Waypoints[0].Y);
            openBearing &= AngleGap(Bearing(origin, first), Bearing(origin, goal)) <= 22.5f + .01f;
            nav.SetRoute(ship, route);
            var expected = NauticalChartGeometry.HeadingVector(nav.GetDesiredHeading(ship));
            steering &= AngleGap(MathF.Atan2(-expected.Y, expected.X) * 180 / MathF.PI, Bearing(origin, first)) < .5f;
            nav.CancelNavigation(ship);
        }
        check(openValid, "Open-water chart courses end exactly on the click, with every leg on one exact heading and clear of land.");
        check(openShort, "Open-water chart courses use at most two legs.");
        check(openBearing, "The ship sets off within 22.5 degrees of the click's bearing (the nearest of its eight headings).");
        check(steering, "The autopilot's first heading is exactly the course's first leg.");

        // Around land, and across the map.
        var start = Ship(300, 263.6f);
        check(Valid(start, planner.BuildChartRoute(start, new ChartPoint(395, 263.6f), obstacles), new ChartPoint(395, 263.6f)),
            "A course around an island uses only exact-heading legs that stay clear of the traced land.");
        var random = new Random(7); int tried = 0, found = 0; bool allValid = true; long slowest = 0;
        while (tried < 40)
        {
            var a = new ChartPoint(40 + random.NextSingle() * 560, 40 + random.NextSingle() * 560);
            var b = new ChartPoint(40 + random.NextSingle() * 560, 40 + random.NextSingle() * 560);
            if (!obstacles.CanMoveTo("ship_ocean1", a.X, a.Y) || !obstacles.CanMoveTo("ship_ocean1", b.X, b.Y)) continue;
            tried++;
            var ship = Ship(a.X, a.Y);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var route = planner.BuildChartRoute(ship, b, obstacles);
            slowest = Math.Max(slowest, watch.ElapsedMilliseconds);
            if (route == null) continue;
            found++; allValid &= Valid(ship, route, b);
        }
        check(found >= 36 && allValid, $"Courses between random open-water points are found ({found}/40) and every leg is exact and clear of land.");
        check(slowest < 1000, $"Chart course planning stays quick (slowest of 40: {slowest} ms).");
        Console.WriteLine($"Chart planner: {found}/40 random courses found; slowest {slowest} ms.");
    }
}

/// <summary>Scrolling the zoomed tactical chart past another ship must not rebuild the chart (that made ships skip and snap back).</summary>
static class ChartScrollChecks
{
    public static void Run(Action<bool, string> check)
    {
        var areas = new SailingAreaService(); var obstacles = new ShipObstacleService();
        var navigation = new ShipNavigationService(obstacles, areas);
        ShipState Ship(string id, float x, float y) => new()
        { ShipId = id, ShipName = id, DeckAreaResRef = "deck", AreaResRef = "ship_ocean1", X = x, Y = y, HelmsmanPCKey = id };
        var own = Ship("own", 200, 330); var other = Ship("other", 246, 330); other.ShipType = ShipType.Merchant;
        var registry = new ShipRegistryService(); registry.Register(own); registry.Register(other);
        var combat = new ShipCombatService(registry, new ShipEncounterService(), new ShipStatePersistenceService(null!), null!);
        NauticalChartFrame Frame()
        {
            var f = NauticalChartProjection.Capture(own, navigation, new ShipVisibilityService().GetVisibleShips(own, [own, other]), [], [], [], [], (_, _) => true, null);
            return f with { Tactical = TacticalChartProjection.Capture(f, own, null, combat, true) };
        }
        var renderer = new NauticalChartRenderer(); renderer.ToggleMode();
        while (renderer.Zoom < 8) renderer.HandleZoomControl("chart_zoom_in");
        renderer.Prepare(Frame(), 640);
        int builds = renderer.LayoutBuilds;
        bool startedOutside = !renderer.Viewport!.Value.Contains(other.X, other.Y);
        // Own ship sails east one unit a tick; the 80-unit view scrolls until the other ship is inside it.
        bool hiddenWhileOutside = true;
        for (int tick = 0; tick < 12; tick++)
        {
            own.X += 1; other.X += .5f;
            var update = renderer.Prepare(Frame(), 640);
            if (!renderer.Viewport!.Value.Contains(other.X, other.Y))
            {
                var markers = TacticalChartProjection.PlaceMarkers(Frame() with { Viewport = renderer.Viewport }, 640);
                var hidden = markers.Single(m => m.Ship.Id == "other");
                hiddenWhileOutside &= hidden.Anchor.X > 640 && hidden.Center == hidden.Anchor;
            }
        }
        bool endedInside = renderer.Viewport!.Value.Contains(other.X, other.Y);
        check(startedOutside && endedInside, "The test scrolls the zoomed view until another ship crosses into it.");
        check(renderer.LayoutBuilds == builds, "Scrolling past another ship updates positions only; the chart is not rebuilt.");
        check(hiddenWhileOutside, "A ship outside the zoomed view keeps its true off-screen position, hidden by the clipped chart.");
    }
}

/// <summary>Deck wake: shown while the ship moves, hidden when it stops, touched only when that flips.</summary>
static class ShipWakeChecks
{
    public static void Run(Action<bool, string> check)
    {
        var calls = new List<(string Ship, bool On)>();
        var wake = new ShipWakeService((ship, on) => calls.Add((ship.ShipId, on)));
        var ship = new ShipState { ShipId = "wake", ShipName = "wake", DeckAreaResRef = "deck", AreaResRef = "ship_ocean1", X = 200, Y = 330 };
        var noDeck = new ShipState { ShipId = "nodeck", ShipName = "nodeck", DeckAreaResRef = "", AreaResRef = "ship_ocean1", X = 10, Y = 10 };
        wake.Update([ship, noDeck]);
        check(calls.SequenceEqual([("wake", false)]), "The wake starts hidden; a ship with no deck is skipped.");
        ship.X += 1; wake.Update([ship]);
        check(calls.Count == 2 && calls[^1] == ("wake", true), "The wake shows once the ship moves.");
        ship.X += 1; wake.Update([ship]); ship.Y += 1; wake.Update([ship]);
        check(calls.Count == 2, "Nothing is re-sent while the ship keeps sailing.");
        wake.Update([ship]);
        check(calls.Count == 3 && calls[^1] == ("wake", false), "The wake hides when the ship stops.");
        wake.Update([ship]);
        check(calls.Count == 3, "Nothing is re-sent while the ship stays stopped.");
    }
}

/// <summary>Fixed deeds: only retrieval needs the deed; boarding, helm and command stay communal.</summary>
static class ShipDeedChecks
{
    public static void Run(Action<bool, string> check)
    {
        ShipState Ship(string name) => new() { ShipId = name, ShipName = name, DeckAreaResRef = "deck", AreaResRef = "ship_ocean1", ShipType = ShipType.Player };
        ShipState pearl = Ship("Black Pearl"), storm = Ship("Stormrunner"), sprite = Ship("Sea Sprite");
        check(ShipDeeds.TagFor(pearl) == "SAILING_DEED_BLACK_PEARL" && ShipDeeds.TagFor(storm) == "SAILING_DEED_STORMRUNNER" &&
              ShipDeeds.TagFor(sprite) == null, "Black Pearl and Stormrunner have fixed deeds; Sea Sprite has none.");
        check(ShipDeeds.Satisfied(pearl, ["sailing_deed_black_pearl"]) && ShipDeeds.Satisfied(storm, ["torch", "SAILING_DEED_STORMRUNNER"]),
            "Carrying the ship's deed satisfies it (tag match ignores case).");
        check(!ShipDeeds.Satisfied(pearl, []) && !ShipDeeds.Satisfied(pearl, ["SAILING_DEED_STORMRUNNER"]) && !ShipDeeds.Satisfied(storm, ["SAILING_DEED_BLACK_PEARL"]),
            "No deed, or another ship's deed, does not satisfy it.");
        check(ShipDeeds.Satisfied(sprite, []), "A communal ship needs no deed.");
        check(new[] { pearl, storm }.All(s => ShipAccessService.MayBoard(s, "anyone") && ShipAccessService.MayCommand(s, "anyone")),
            "Deeded ships stay open to anyone for boarding, the helm and crew.");
    }
}

/// <summary>Treasure maps: reading, per-character learning, everyone aboard, the drawn X, arrivals, docks and saving.</summary>
static class TreasureMapChecks
{
    static Func<string, string?> Item(Dictionary<string, string> values) => key => values.GetValueOrDefault(key);
    static Dictionary<string, string> Values(string id, string kind, float x = 200, float y = 330) => new()
    {
        ["TMAP_ID"] = id, ["TMAP_NAME"] = id + " name", ["TMAP_AREA"] = "ship_ocean1", ["TMAP_X"] = x.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["TMAP_Y"] = y.ToString(System.Globalization.CultureInfo.InvariantCulture), ["TMAP_KIND"] = kind,
        ["TMAP_LANDING"] = "land_wp", ["TMAP_SHIPYARD"] = "cove_yard", ["TMAP_MONSTER"] = "sea_beast", ["TMAP_COUNT"] = "2"
    };
    static TreasureMap Map(string id, string kind, float x = 200, float y = 330)
    {
        TreasureMapRules.TryParse(Item(Values(id, kind, x, y)), out var map, out _);
        return map!;
    }

    public static void Run(Action<bool, string> check)
    {
        // Reading the item.
        check(TreasureMapRules.TryParse(Item(Values("cove", "dock")), out var dock, out _) && dock!.Kind == TreasureMapKind.Dock &&
              dock.Radius == TreasureMapRules.DefaultRadius && dock.Landing == "land_wp" && dock.Name == "cove name",
            "A dock map reads from the item's variables, with the default radius.");
        var plain = Values("plain", "fishing"); plain.Remove("TMAP_NAME"); plain["TMAP_BONUS"] = "15";
        check(TreasureMapRules.TryParse(Item(plain), out var fishing, out _) && fishing!.Name == "plain" && fishing.Bonus == 15,
            "A map without a name uses its id; the fishing bonus is kept.");
        foreach (var (key, bad) in new[] { ("TMAP_ID", ""), ("TMAP_AREA", ""), ("TMAP_X", "east"), ("TMAP_Y", "-5"), ("TMAP_KIND", "kraken"),
                     ("TMAP_RADIUS", "0"), ("TMAP_COUNT", "9") })
        {
            var values = Values("bad", "monster"); values[key] = bad;
            check(!TreasureMapRules.TryParse(Item(values), out var refused, out string error) && refused == null && error.Length > 0,
                $"A map with a bad {key} is refused with a reason.");
        }
        var noLanding = Values("nl", "dock"); noLanding.Remove("TMAP_LANDING");
        var noMonster = Values("nm", "monster"); noMonster.Remove("TMAP_MONSTER");
        var noYard = Values("ny", "dock"); noYard.Remove("TMAP_SHIPYARD");
        check(!TreasureMapRules.TryParse(Item(noYard), out _, out string yardError) && yardError.Contains("TMAP_SHIPYARD"),
            "A dock map needs a shipyard placeable for storage and retrieval.");
        check(!TreasureMapRules.TryParse(Item(noLanding), out _, out _) && !TreasureMapRules.TryParse(Item(noMonster), out _, out _),
            "A dock needs a landing waypoint and a monster map needs a creature.");

        // Learning per character, everyone aboard.
        var ledger = new TreasureMapLedger();
        check(ledger.Learn("alice", Map("cove", "dock")) == TreasureMapLearn.Learned && ledger.Learn("alice", Map("cove", "dock")) == TreasureMapLearn.Known,
            "Reading a map teaches it once; reading it again changes nothing.");
        ledger.Learn("bob", Map("reef", "fishing", 300, 300)); ledger.Learn("bob", Map("cove", "dock"));
        ledger.Learn("bob", new TreasureMap { Id = "far", Name = "far", AreaResRef = "ship_ocean2", X = 5, Y = 5 });
        check(ledger.Knows("alice", "cove") && !ledger.Knows("alice", "reef"), "Learning is per character.");
        var known = ledger.Known(["alice", "bob"], "ship_ocean1");
        check(known.Select(m => m.Id).SequenceEqual(["cove", "reef"]), "Everyone aboard sees the union of their maps, once each, in the ship's area only.");
        var marks = ledger.Marks(["alice", "bob"], "alice", "ship_ocean1");
        check(marks.Count == 2 && marks.All(m => m.Mark && !m.Claimed && !m.Port && m.Sprite == ""), "Chart marks are drawn X marks, not ports or artwork.");
        check(ledger.TakeDirty().OrderBy(c => c).SequenceEqual(["alice", "bob"]) && ledger.TakeDirty().Length == 0, "Learning marks the book for saving once.");

        // The mark shows in uncharted fog, and is drawn as a red X at 1x and zoomed.
        var areas = new SailingAreaService(); var navigation = new ShipNavigationService(new ShipObstacleService(), areas);
        var own = new ShipState { ShipId = "tm-own", ShipName = "tm-own", DeckAreaResRef = "deck", AreaResRef = "ship_ocean1", X = 200, Y = 330 };
        NauticalChartFrame Frame(IReadOnlyList<ChartFeature> m) => NauticalChartProjection.Capture(own, navigation, [], [], [], [], [], (_, _) => false, null, m);
        var frame = Frame(marks);
        check(frame.Features.Count(f => f.Mark) == 2, "Learned marks show even where the chart is uncharted.");
        static bool Red(NuiDrawListItem d) => d is NuiDrawListLine { Color: NuiValue<Color> ink } && ink.Value.Equals(new Color(214, 38, 38, 255));
        var renderer = new NauticalChartRenderer();
        var layout = renderer.Prepare(frame, 640).Layout!.DrawList!;
        int lastFog = layout.FindLastIndex(d => d.Enabled is NuiBind<bool> b && b.Key.StartsWith("chart_f"));
        check(layout.Count(Red) == 4 && layout.FindIndex(Red) > lastFog, "At 1x each mark is two red strokes, drawn above the fog.");
        float cx = NauticalChartGeometry.Project(200, 330, 640).X + 6, cy = NauticalChartGeometry.Project(200, 330, 640).Y - 5;
        check(renderer.SnapToMark(ChartViewport.Create(640), ref cx, ref cy) && Math.Abs(cx - NauticalChartGeometry.Project(200, 330, 640).X) < 0.01f,
            "A click next to the X snaps onto it, so the course runs to the spot.");
        float fx = 10, fy = 10;
        check(!renderer.SnapToMark(ChartViewport.Create(640), ref fx, ref fy) && fx == 10, "A click away from any X is left alone.");
        renderer.ToggleMode();
        while (renderer.Zoom < 4) renderer.HandleZoomControl("chart_zoom_in");
        var zoomed = renderer.Prepare(frame, 640);
        var zoomLayout = zoomed.Layout!.DrawList!;
        int firstCoast = zoomLayout.FindIndex(d => d is ChartBoundPolyLine b && b.Points.Key.StartsWith("chart_c"));
        check(zoomLayout.Count(Red) == 4 && zoomLayout.FindIndex(Red) > firstCoast && firstCoast >= 0 &&
              zoomed.Changes.Any(c => c.Key.EndsWith("_x1a") && c.Value is ChartPoint),
            "Tactical 4x draws the red X above the coastlines, positioned by binds.");
        var again = renderer.Prepare(frame, 640);
        check(again.Layout == null && again.Changes.Count == 0, "Nothing is re-sent while the marks are unchanged.");

        // Arrivals: stopped inside the radius with a knower aboard.
        var arrivals = new TreasureMapLedger();
        arrivals.Learn("alice", Map("cove", "dock")); arrivals.Learn("alice", Map("beast", "monster", 260, 330));
        arrivals.Learn("alice", Map("chest", "treasure", 300, 330)); arrivals.Learn("alice", Map("reef", "fishing", 220, 330));
        var crew = new List<string> { "alice" };
        var ship = new ShipState { ShipId = "tm-ship", ShipName = "tm-ship", DeckAreaResRef = "deck", AreaResRef = "ship_ocean1", X = 203, Y = 331 };
        check(arrivals.Update([ship], _ => crew).Count == 0 && !arrivals.IsStopped(ship), "First sighting is not a stop.");
        var first = arrivals.Update([ship], _ => crew);
        check(first.Count == 1 && first[0].Map.Id == "cove" && arrivals.IsStopped(ship), "Stopped inside the radius arrives at that map.");
        check(arrivals.Update([ship], _ => crew).Count == 0, "Staying stopped does not arrive again.");
        ship.X = 230; arrivals.Update([ship], _ => crew);
        check(arrivals.Update([ship], _ => crew).Count == 0, "Stopped outside every radius arrives nowhere (reef is 10 units away).");
        ship.X = 222; arrivals.Update([ship], _ => crew);
        check(arrivals.Update([ship], _ => []).Count == 0, "Nobody aboard who knows the map: no arrival.");
        check(arrivals.Update([ship], _ => crew) is [{ Map.Id: "reef" }], "Fishing spots arrive once a knower is aboard.");
        ship.X = 300; arrivals.Update([ship], _ => crew);
        check(arrivals.Update([ship], _ => crew).Count == 0, "Treasure maps have no arrival yet.");
        ship.X = 260; arrivals.Update([ship], _ => crew); arrivals.TakeDirty();
        crew.Add("carol");
        var beast = arrivals.Update([ship], _ => crew);
        check(beast is [{ Map.Kind: TreasureMapKind.Monster, Characters.Count: 2 }] && arrivals.IsClaimed("alice", "beast") && arrivals.IsClaimed("carol", "beast") &&
              arrivals.TakeDirty().Length == 2, "A monster map arrives once, and everyone aboard claims it.");
        ship.X = 250; arrivals.Update([ship], _ => crew); ship.X = 260; arrivals.Update([ship], _ => crew);
        check(arrivals.Update([ship], _ => crew).Count == 0, "Coming back: no second monster for the same crew.");
        crew.Add("dave"); ship.X = 250; arrivals.Update([ship], _ => crew); ship.X = 260; arrivals.Update([ship], _ => crew);
        check(arrivals.Update([ship], _ => crew).Count == 1, "A character who has not claimed it brings the monster again (once per character).");
        check(arrivals.Marks(["alice"], "alice", "ship_ocean1").Single(m => m.Id == "tmap:beast").Claimed &&
              !arrivals.Marks(["alice"], "alice", "ship_ocean1").Single(m => m.Id == "tmap:cove").Claimed, "A claimed map is drawn grey for that viewer.");
        var grey = new NauticalChartRenderer().Prepare(Frame(arrivals.Marks(["alice"], "alice", "ship_ocean1")), 640).Layout!.DrawList!;
        check(grey.Count(d => d is NuiDrawListLine { Color: NuiValue<Color> ink } && ink.Value.Equals(new Color(150, 150, 150, 255))) == 2, "The claimed X is drawn in grey.");
        var moving = new ShipState { ShipId = "tm-moving", ShipName = "tm-moving", DeckAreaResRef = "deck", AreaResRef = "ship_ocean1", X = 200, Y = 330 };
        arrivals.Update([moving], _ => crew); moving.X += 0.5f;
        check(arrivals.Update([moving], _ => crew).Count == 0, "A moving ship never arrives.");

        // Docks: only stopped, only with a knower aboard, landing at the waypoint.
        (string, float, float, float)? Landing(string tag) => tag == "land_wp" ? ("island_area", 10, 20, 0) : null;
        ship.X = 202; arrivals.Update([ship], _ => crew);
        check(arrivals.Docks(ship, crew, Landing).Count == 0, "A ship that just moved has no dock.");
        arrivals.Update([ship], _ => crew);
        var docks = arrivals.Docks(ship, crew, Landing);
        check(docks is [{ Id: "tmap:cove", LandingArea: "island_area", DockRadius: TreasureMapRules.DefaultRadius }] && arrivals.Docks(ship, ["zed"], Landing).Count == 0,
            "A stopped ship with a knower aboard can go ashore at a learned dock; without a knower it cannot.");
        var landfall = ShipDisembarkRules.Resolve(ship, docks, area => area == "ship_ocean1");
        check(landfall is { PortId: "tmap:cove", AreaResRef: "island_area", X: 10, Y: 20 }, "The disembark rules land players at the dock map's waypoint.");
        check(arrivals.Docks(ship, crew, _ => null).Count == 0, "A missing landing waypoint gives no dock.");

        // Dock ports with storage: registered in the island list, usable only stopped with a knower aboard.
        var port = TreasureMapLedger.DockFor(Map("cove", "dock"), ("island_area", 10, 20, 0));
        check(port is { Id: "tmap:cove", RequiresMap: "cove", ShipyardTag: "cove_yard", LandingArea: "island_area" } &&
              TreasureMapLedger.ValidDock(port) && ShipPortService.AcceptsStorage(ship, port),
            "A dock map becomes a port with a shipyard, so ships can be stored and retrieved there.");
        var noShipyard = TreasureMapLedger.DockFor(Map("cove", "dock"), ("island_area", 10, 20, 0)); noShipyard.ShipyardTag = null;
        check(!TreasureMapLedger.ValidDock(new IslandLocation { Id = "southport", RequiresMap = "x", ShipyardTag = "y", OceanArea = "a", LandingArea = "b", DockRadius = 5 }) &&
              !TreasureMapLedger.ValidDock(noShipyard), "Saved docks must be map docks with a shipyard.");
        var islands = new IslandService();
        int fixedPorts = islands.GetIslands().Count;
        var before = islands.GetIslands();
        check(islands.RegisterMapDock(port) && !islands.RegisterMapDock(TreasureMapLedger.DockFor(Map("cove", "dock"), ("x", 1, 1, 0))) &&
              islands.GetIslands().Count == fixedPorts + 1 && before.Count == fixedPorts &&
              !islands.RegisterMapDock(new IslandLocation { Id = "plain" }),
            "A map dock registers once, never twice; a list already being read is untouched; only map docks register.");
        var docking = new TreasureMapLedger(); docking.Learn("alice", Map("cove", "dock"));
        islands.Usable = (s, d) => d.RequiresMap is { } id && docking.CanUseDock(s, id);
        var harbour = new ShipState { ShipId = "tm-harbour", ShipName = "tm-harbour", DeckAreaResRef = "deck", AreaResRef = "ship_ocean1", X = 201, Y = 330 };
        docking.Update([harbour], _ => ["alice"]);
        check(islands.GetNearestIsland(harbour)?.Id != "tmap:cove", "A ship that just arrived (not yet stopped) cannot dock at the map dock.");
        docking.Update([harbour], _ => ["bob"]);
        check(islands.GetNearestIsland(harbour)?.Id != "tmap:cove" && !islands.IsUsable(harbour, port), "Without a knower aboard the map dock is invisible to docking.");
        docking.Update([harbour], _ => ["bob", "alice"]);
        check(islands.GetNearestIsland(harbour)?.Id == "tmap:cove" && islands.IsUsable(harbour, port) &&
              islands.GetIslands().Where(p => p.Id != "tmap:cove").All(p => islands.IsUsable(harbour, p)),
            "Stopped with a knower aboard, the map dock is the nearest port; fixed ports are always usable.");
        check(ShipDisembarkRules.Resolve(harbour, islands.GetIslands().Where(p => islands.IsUsable(harbour, p)), a => a == "ship_ocean1") is { PortId: "tmap:cove" },
            "Going ashore lands at the map dock's waypoint too.");
        harbour.X += 1; docking.Update([harbour], _ => ["alice"]);
        check(!islands.IsUsable(harbour, port), "Moving off again closes the map dock.");
        var chartPorts = NauticalChartProjection.Capture(harbour, navigation, [], [], [], [], islands.GetIslands(), (_, _) => true);
        check(chartPorts.Features.All(f => f.Id != "port:tmap:cove") && chartPorts.Features.Any(f => f.Port),
            "Map docks draw no port diamond; fixed ports still do.");

        // Saving: merge keeps what was learned before the load, skips bad saved maps; the file round trips.
        var load = new TreasureMapLedger();
        load.Learn("erin", Map("new", "fishing")); load.TakeDirty();
        var saved = new TreasureMapBook { CharacterKey = "erin", Maps = [Map("old", "dock"), Map("old", "dock") with { Name = "dup" },
            Map("cove", "dock") with { X = 9999 }], Claimed = ["beast", "", "beast"] };
        check(load.Merge(saved) && load.Book("erin").Maps.Select(m => m.Id).OrderBy(i => i).SequenceEqual(["new", "old"]) &&
              load.Book("erin").Claimed.SequenceEqual(["beast"]) && load.TakeDirty().SequenceEqual(["erin"]),
            "Loading merges the saved book with maps learned before it arrived, and skips bad or repeated entries.");
        var fresh = new TreasureMapLedger();
        check(!fresh.Merge(new TreasureMapBook { CharacterKey = "finn", Maps = [Map("old", "dock")] }) && fresh.TakeDirty().Length == 0,
            "Loading an unchanged book does not save it again.");
        string directory = Path.Combine(Path.GetTempPath(), "sailing-tmap-" + Guid.NewGuid().ToString("N"));
        try
        {
            var files = new SailingFileStore(new ShipPersistenceOptions { DataDirectory = directory });
            files.SaveTreasureMaps(load.Book("erin")).GetAwaiter().GetResult();
            var back = files.LoadTreasureMaps("erin").GetAwaiter().GetResult();
            check(back != null && back.Maps.Select(m => m.Id).OrderBy(i => i).SequenceEqual(["new", "old"]) &&
                  back.Maps.Single(m => m.Id == "old").Kind == TreasureMapKind.Dock && back.Claimed.SequenceEqual(["beast"]),
                "Learned maps and claims survive a save and reload.");
            check(files.LoadTreasureMaps("nobody").GetAwaiter().GetResult() == null, "A character with no file has no maps.");
            check(files.LoadTreasureDocks() == null, "No dock file: no map docks.");
            files.SaveTreasureDocks([TreasureMapLedger.DockFor(Map("cove", "dock"), ("island_area", 10, 20, 0))]).GetAwaiter().GetResult();
            var restarted = new IslandService();
            var loaded = files.LoadTreasureDocks()!;
            check(loaded.All(TreasureMapLedger.ValidDock) && loaded.All(restarted.RegisterMapDock) &&
                  restarted.GetIslands().Any(i => i.Id == "tmap:cove" && i.ShipyardTag == "cove_yard" && i.LandingX == 10),
                "After a restart the dock file registers the map docks again, so ships stored there stay there.");
            File.Delete(Path.Combine(directory, "treasure-maps", "docks.json"));
            string path = Directory.GetFiles(Path.Combine(directory, "treasure-maps")).Single();
            File.WriteAllText(path, File.ReadAllText(path).Replace("\"erin\"", "\"mallory\""));
            bool refused = false;
            try { files.LoadTreasureMaps("erin").GetAwaiter().GetResult(); } catch (InvalidDataException) { refused = true; }
            check(refused, "A file whose owner does not match is refused, never loaded into the wrong character.");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }
}

/// <summary>The SAILING_REPAIR deck station: full repair, one a minute per ship, never on cutters.</summary>
static class RepairStationChecks
{
    public static void Run(Action<bool, string> check)
    {
        var station = new ShipRepairStation(); var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        ShipState Ship(string id) => new() { ShipId = id, ShipName = id, DeckAreaResRef = "deck", AreaResRef = "ship_ocean1", MaximumHull = 140, Hull = 140 };
        var sea = Ship("sea"); var other = Ship("other"); var cutter = Ship("cutter"); cutter.DefinitionId = CutterRentalFleet.DefinitionId;
        check(!station.TryRepair(sea, now).Repaired, "A full hull needs no repair and does not start the wait.");
        sea.Hull = 0;
        check(station.TryRepair(sea, now).Repaired && sea.Hull == 140 && !sea.IsDisabled && !sea.Underway, "The repair station restores a sunk ship to full hull, stopped.");
        sea.Hull = 50; other.Hull = 50;
        check(!station.TryRepair(sea, now.AddSeconds(59)).Repaired && sea.Hull == 50 && station.TryRepair(other, now.AddSeconds(59)).Repaired, "Each ship waits a minute between its own repairs.");
        check(station.TryRepair(sea, now + ShipRepairStation.Cooldown).Repaired && sea.Hull == 140, "After the wait it repairs again.");
        cutter.Hull = 10;
        check(!station.TryRepair(cutter, now).Repaired && cutter.Hull == 10, "Rental cutters keep their damage until the renter is charged.");
        other.Hull = 5; other.IsStored = true;
        check(!station.TryRepair(other, now.AddHours(1)).Repaired && other.Hull == 5, "A stored ship is not repaired from the deck.");
    }
}

/// <summary>Fishing: odds, water, casts, nets, deck visuals, markets and the treasure map bonus.</summary>
static class FishingChecks
{
    public static void Run(Action<bool, string> check)
    {
        // Odds.
        foreach (FishingWater water in Enum.GetValues<FishingWater>())
            foreach (FishingMotion motion in Enum.GetValues<FishingMotion>())
            {
                float rodChance = FishingOdds.Chance(FishingGear.Rod, water, motion), netChance = FishingOdds.Chance(FishingGear.Net, water, motion);
                check(rodChance is > 0 and < 1 && netChance > rodChance && netChance <= 0.9f, $"{water} {motion}: nets catch more often than a rod.");
                check(FishingOdds.Chance(FishingGear.Rod, water, motion, 15) > rodChance && FishingOdds.Chance(FishingGear.Rod, water, motion, 500) == FishingOdds.MaximumChance,
                    $"{water} {motion}: a bonus raises the odds, capped.");
                check(FishingOdds.Table(FishingGear.Net, water, motion).Where(e => e.Fish == FishingOdds.DragonscaleMarlin).Sum(e => e.Weight) * 2 ==
                      FishingOdds.Table(FishingGear.Rod, water, motion).Where(e => e.Fish == FishingOdds.DragonscaleMarlin).Sum(e => e.Weight),
                    $"{water} {motion}: nets bring in half as many marlin.");
            }
        check(FishingOdds.Chance(FishingGear.Rod, FishingWater.Shallows, FishingMotion.Still) > FishingOdds.Chance(FishingGear.Rod, FishingWater.OpenOcean, FishingMotion.Still),
            "Still in the shallows bites more than still in open water.");
        check(FishingOdds.Table(FishingGear.Rod, FishingWater.Shallows, FishingMotion.Still).All(e => e.Fish != FishingOdds.DragonscaleMarlin) &&
              FishingOdds.Table(FishingGear.Rod, FishingWater.OpenOcean, FishingMotion.Moving).Single(e => e.Fish == FishingOdds.DragonscaleMarlin).Weight >
              FishingOdds.Table(FishingGear.Rod, FishingWater.OpenOcean, FishingMotion.Still).Single(e => e.Fish == FishingOdds.DragonscaleMarlin).Weight,
            "Marlin only in open water, more while trolling.");
        var random = new Random(7); int rolls = 40000, caught = 0, marlin = 0;
        for (int i = 0; i < rolls; i++)
            if (FishingOdds.Roll(FishingGear.Rod, FishingWater.OpenOcean, FishingMotion.Moving, 0, random) is { } fish) { caught++; if (fish == FishingOdds.DragonscaleMarlin) marlin++; }
        check(Math.Abs(caught / (float)rolls - 0.5f) < 0.02f && Math.Abs(marlin / (float)caught - 0.2f) < 0.02f, "Seeded rolls match the table's chance and weights.");

        // About as profitable as trading: one player trawling open water with a rod (about 300 casts an hour) and the
        // nets out (360 hauls an hour), losing about a fifth of the time to sailing to port and selling.
        float hour = 300 * FishingOdds.ExpectedValue(FishingGear.Rod, FishingWater.OpenOcean, FishingMotion.Moving) +
                     360 * FishingOdds.ExpectedValue(FishingGear.Net, FishingWater.OpenOcean, FishingMotion.Moving);
        float shallows = 300 * FishingOdds.ExpectedValue(FishingGear.Rod, FishingWater.Shallows, FishingMotion.Still) +
                         360 * FishingOdds.ExpectedValue(FishingGear.Net, FishingWater.Shallows, FishingMotion.Still);
        Console.WriteLine($"Fishing income per hour (one player, rod and nets, 80% of the time fishing): trawling open water {hour * 0.8f:0}, anchored in the shallows {shallows * 0.8f:0}.");
        check(hour * 0.8f is > 350000 and < 450000, "Trawling open water with rod and nets earns about what trading does (400,000 gp an hour).");
        check(shallows < hour && shallows * 0.8f > 250000, "Anchoring in the shallows earns less, but steadily.");

        // Water.
        check(FishingOdds.Water("ship_ocean1", 346, 520) == FishingWater.Shallows && !ShipLand.Contains(ShipLandData.Polygons, 346, 520),
            "Water just off an island is shallows.");
        (float X, float Y)? open = null;
        for (int x = 20; x < 620 && open == null; x += 10) for (int y = 20; y < 620 && open == null; y += 10)
            if (!ShipLand.Contains(ShipLandData.Polygons, x, y) && !FishingOdds.NearLand(ShipLandData.Polygons, x, y, FishingOdds.ShallowsDistance)) open = (x, y);
        check(open is { } o && FishingOdds.Water("ship_ocean1", o.X, o.Y) == FishingWater.OpenOcean, "Water far from land is open ocean.");
        check(FishingOdds.Water("ship_ocean2", 346, 520) == FishingWater.OpenOcean, "Untraced areas count as open ocean.");

        // Casts.
        var state = new FishingState(); var t = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var ship = new ShipState { ShipId = "fish-ship", ShipName = "fish-ship", DeckAreaResRef = "fish_deck", AreaResRef = "ship_ocean1", X = 200, Y = 330 };
        check(state.TryCast("ann", ship.ShipId, t, 10, 10) && !state.TryCast("ann", ship.ShipId, t, 10, 10) && state.RodOut(ship),
            "One cast at a time per player; the rod is out while casting.");
        check(state.Finished(t + FishingState.CastTime - TimeSpan.FromSeconds(1)).Count == 0 && state.Finished(t + FishingState.CastTime) is [{ Player: "ann" }] &&
              !state.RodOut(ship) && !state.IsCasting("ann"), "A cast lands after the cast time.");
        state.TryCast("ann", ship.ShipId, t, 10, 10); state.TryCast("bob", ship.ShipId, t.AddSeconds(4), 12, 10);
        check(!FishingState.Strayed(state.Casts.First(c => c.Player == "ann"), 12, 11) && FishingState.Strayed(state.Casts.First(c => c.Player == "ann"), 14, 10),
            "Stepping more than 3 metres away loses the line.");
        state.Cancel("ann");
        check(state.RodOut(ship) && state.Finished(t + FishingState.CastTime).Count == 0 && state.Finished(t.AddSeconds(12)).Count == 1 && !state.RodOut(ship),
            "The rod stays out while anyone on the ship is still casting.");

        // Nets.
        check(FishingState.NetsMustComeIn(true, false) && FishingState.NetsMustComeIn(false, true) && !FishingState.NetsMustComeIn(true, true),
            "Nets come in when nobody is aboard or the ship leaves the sea.");
        state.SetNets(ship, true, t);
        check(state.NetsOut(ship) && state.NetHauls(t.AddSeconds(9)).Count == 0 && state.NetHauls(t.AddSeconds(10)).Count == 1 &&
              state.NetHauls(t.AddSeconds(15)).Count == 0 && state.NetHauls(t.AddSeconds(45)).Count == 1, "Nets haul every 10 seconds; missed hauls do not stack.");
        state.SetNets(ship, true, t.AddSeconds(46));
        check(state.NetHauls(t.AddSeconds(50)).Count == 0, "Casting nets again while out changes nothing.");
        state.SetNets(ship, false, t); check(!state.NetsOut(ship) && state.NetHauls(t.AddHours(1)).Count == 0, "Hauled-in nets catch nothing.");

        // Motion.
        state.UpdateMotion([ship]); check(state.Motion(ship) == FishingMotion.Still, "First sighting is still.");
        ship.X += 1; state.UpdateMotion([ship]); check(state.Motion(ship) == FishingMotion.Moving, "A ship that moved is moving.");
        state.UpdateMotion([ship]); check(state.Motion(ship) == FishingMotion.Still, "A ship that stopped is still.");

        // Deck visuals.
        var calls = new List<(string Tag, bool On)>();
        var visuals = new FishingDeckVisuals((_, tag, on) => calls.Add((tag, on)));
        bool rod = false, net = false;
        visuals.Update([ship], _ => rod, _ => net);
        check(calls.SequenceEqual([(FishingDeckVisuals.RodTag, false), (FishingDeckVisuals.NetTag, false)]), "Rod and net start hidden.");
        rod = true; visuals.Update([ship], _ => rod, _ => net); visuals.Update([ship], _ => rod, _ => net);
        check(calls.Count == 3 && calls[^1] == (FishingDeckVisuals.RodTag, true), "The rod shows while casting, sent once.");
        net = true; rod = false; visuals.Update([ship], _ => rod, _ => net);
        check(calls.Count == 5 && calls.Contains((FishingDeckVisuals.NetTag, true)) && calls[^1] == (FishingDeckVisuals.NetTag, true) &&
              calls[^2] == (FishingDeckVisuals.RodTag, false), "The rod hides when the cast ends; the net shows while out.");
        net = false; visuals.Update([ship], _ => rod, _ => net);
        check(calls[^1] == (FishingDeckVisuals.NetTag, false) && calls.Count == 6, "The net hides when hauled in.");

        // Markets.
        var options = new MaritimeOptions();
        check(options.Markets.All(m => FishingOdds.Species.All(f => m.Goods.TryGetValue(f.Id, out var g) && g.BasePrice == f.Price)),
            "Every port buys every fish at the same base price.");
        var market = new MaritimeEconomyState { Markets = options.Markets.ToDictionary(m => m.PortId, MaritimeMarketEngine.Copy) };
        var vessel = new VesselEconomics { ShipId = "fisher" };
        MaritimeMarketEngine.AddCargo(vessel, FishingOdds.GlimmerEel.Id, 10);
        int before = MaritimeMarketEngine.Prices(market.Markets["southport"].Goods[FishingOdds.GlimmerEel.Id]).Sell;
        int paid = MaritimeMarketEngine.PortTrade(market, vessel, 50, "southport", FishingOdds.GlimmerEel.Id, 10, false, 0, DateTime.UtcNow);
        check(paid > 10 * (FishingOdds.GlimmerEel.Price - 60) && MaritimeMarketEngine.Cargo(vessel, FishingOdds.GlimmerEel.Id) == 0 &&
              MaritimeMarketEngine.Prices(market.Markets["southport"].Goods[FishingOdds.GlimmerEel.Id]).Sell == before - 10,
            "Selling fish pays about their price; each one sold lowers it 1 gp.");
        var old = new MaritimeEconomyState { Markets = new() { ["southport"] = new MaritimeMarket { PortId = "southport", IslandId = "southport",
            Goods = new() { ["grain"] = MaritimeMarketEngine.Copy(options.Markets[0].Goods["grain"]) } } } };
        old.Markets["southport"].Goods["grain"].Stock = 777;
        MaritimeMarketEngine.ApplySettings(old, options.Markets);
        check(old.Markets["southport"].Goods["grain"].Stock == 777 && FishingOdds.Species.All(f => old.Markets["southport"].Goods.ContainsKey(f.Id)),
            "A save from before fishing gains the fish and keeps its grain stock.");
        check(FishingService.FishName(FishingOdds.DragonscaleMarlin) == "Dragonscale Marlin", "Fish show by name.");

        // Treasure map fishing spots add their bonus inside the radius.
        var maps = new TreasureMapLedger();
        TreasureMapRules.TryParse(key => key switch { "TMAP_ID" => "reef", "TMAP_AREA" => "ship_ocean1", "TMAP_X" => "200", "TMAP_Y" => "330",
            "TMAP_KIND" => "fishing", "TMAP_BONUS" => "15", _ => null }, out var reef, out _);
        maps.Learn("ann", reef!);
        var spot = new ShipState { ShipId = "spot", ShipName = "spot", DeckAreaResRef = "d", AreaResRef = "ship_ocean1", X = 204, Y = 330 };
        check(maps.FishingBonus(spot, ["ann"]) == 15 && maps.FishingBonus(spot, ["bob"]) == 0, "A known fishing spot adds its bonus; unknown, none.");
        spot.X = 220; check(maps.FishingBonus(spot, ["ann"]) == 0, "Outside the spot's radius, no bonus.");
    }
}

/// <summary>Pirates back on, raids on the player's own deck (pirates and sea creatures), player boarding off.</summary>
static class DeckRaidChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        // Switches.
        check(OceanContactService.PirateEncountersEnabled, "Pirate encounters are on.");
        check(!HostileBoardingService.PlayerBoardingEnabled && !ShipBoardingService.ShipToShipBoardingEnabled,
            "Players cannot board enemy ships or other player ships (no area transitions while sailing).");
        var shipToShip = new ShipBoardingService(new ShipRegistryService(), null!, new ShipEncounterService());
        var asker = new ShipState { ShipId = "a", ShipName = "a", DeckAreaResRef = "d", AreaResRef = "ship_ocean1", ShipType = ShipType.Player };
        var helm = new ShipState { ShipId = "b", ShipName = "b", DeckAreaResRef = "d2", AreaResRef = "ship_ocean1", ShipType = ShipType.Player, HelmsmanPCKey = "bob" };
        check(!shipToShip.TryRequestBoarding(asker, helm, "ann", out var none) && none == null &&
              await shipToShip.TryAcceptBoardingAsync("bob") == null, "Ship-to-ship boarding requests are refused.");

        // Black Fang waits in open water with traced land solid.
        var fang = OceanContactService.CreateBlackFang();
        var land = new ShipObstacleService();
        check(land.CanMoveTo(fang.AreaResRef, fang.X, fang.Y) && FishingOdds.Water(fang.AreaResRef, fang.X, fang.Y) == FishingWater.OpenOcean,
            "Black Fang's spot is open ocean, clear of the traced land.");

        // The raid book.
        var book = new DeckRaidBook(); var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var raid = book.Start("ship", DeckRaidKind.Pirate, "fang", 3, now)!;
        check(raid != null && book.IsRaided("ship") && book.IsRaiding("fang") && !book.CanStart("ship", now) &&
              book.Start("ship", DeckRaidKind.Creature, null, 2, now) == null, "One raid per ship at a time.");
        check(DeckRaidBook.Evaluate(raid!, 0, false, now) == DeckRaidOutcome.None, "Nothing is decided before the raiders arrive.");
        check(raid!.SpawnAt == now + DeckRaidBook.ArrivalDelay, "A warning first, then the raiders arrive.");
        book.MarkSpawned(raid, now);
        check(DeckRaidBook.Evaluate(raid, 3, true, now + TimeSpan.FromMinutes(1)) == DeckRaidOutcome.None, "A fight in progress goes on.");
        check(DeckRaidBook.Evaluate(raid, 2, false, now + TimeSpan.FromMinutes(5.9)) == DeckRaidOutcome.None &&
              DeckRaidBook.Evaluate(raid, 2, false, now + TimeSpan.FromMinutes(6)) == DeckRaidOutcome.Abandoned,
            "Five minutes with no player on the deck abandons it to the raiders (timed from the last player seen).");
        check(DeckRaidBook.Evaluate(raid, 0, false, now + TimeSpan.FromMinutes(6)) == DeckRaidOutcome.Defeated, "Every raider down beats the raid.");
        book.Finish(raid, DeckRaidOutcome.Defeated, now);
        check(!book.IsRaided("ship") && !book.IsRaiding("fang") && !book.CanStart("ship", now + DeckRaidBook.Cooldown - TimeSpan.FromSeconds(1)) &&
              book.CanStart("ship", now + DeckRaidBook.Cooldown), "A raid ends with a cooldown on that ship.");
        check(book.TakePirateOutcome("fang") == DeckRaidOutcome.Defeated && book.TakePirateOutcome("fang") == DeckRaidOutcome.None,
            "The pirate learns how its raid ended, once.");
        var random = new Random(3); var counts = Enumerable.Range(0, 300).Select(_ => DeckRaidBook.RollRaiders(random)).ToHashSet();
        check(counts.SetEquals([2, 3, 4]), "Raids bring 2 to 4 raiders.");
        var loot = DeckRaidBook.Loot([new MerchantCargo { ItemId = "grain", Quantity = 31 }, new MerchantCargo { ItemId = "glimmer_eel", Quantity = 1 },
            new MerchantCargo { ItemId = "timber", Quantity = 10 }]);
        check(loot.SequenceEqual([("grain", 15), ("timber", 5)]), "Pirates take half of each good, rounded down.");
        check(DeckRaidService.PirateRaiders.Length > 0 && DeckRaidService.SeaCreatureRaiders.Length > 0 &&
              DeckRaidService.PirateRaiders.Concat(DeckRaidService.SeaCreatureRaiders).All(r => r.Length is > 0 and <= 16),
            "Raider blueprints are valid resrefs.");

        // Sea creature odds.
        check(SeaCreatureOdds.ChancePerSecond(FishingWater.Shallows, true) == 0, "No creature raids in the shallows for now.");
        check(Math.Abs(SeaCreatureOdds.ChancePerSecond(FishingWater.OpenOcean, false) * 1200 - 1) < 1e-9 &&
              Math.Abs(SeaCreatureOdds.ChancePerSecond(FishingWater.OpenOcean, true) / SeaCreatureOdds.ChancePerSecond(FishingWater.OpenOcean, false) - 2) < 1e-9,
            "Open ocean: one raid per 20 minutes on average, twice as often while fishing.");
        var sea = new ShipState { ShipId = "s", ShipName = "s", DeckAreaResRef = "d", AreaResRef = "ship_ocean1", ShipType = ShipType.Player, Hull = 100, MaximumHull = 100 };
        check(SeaCreatureService.Eligible(sea, true, false) && !SeaCreatureService.Eligible(sea, false, false) && !SeaCreatureService.Eligible(sea, true, true),
            "Creatures only come for a ship at sea with someone aboard, never at a port.");
        sea.IsDocking = true; check(!SeaCreatureService.Eligible(sea, true, false), "Never while docking.");
        sea.IsDocking = false; sea.ShipType = ShipType.Pirate; check(!SeaCreatureService.Eligible(sea, true, false), "Only player ships.");

        // Pirate pursuit sails around an island, then holds during its raid and flees afterwards.
        var areas = new SailingAreaService(); var navigation = new ShipNavigationService(land, areas);
        var pirate = new ShipState { ShipId = "fang", ShipName = "Black Fang", DeckAreaResRef = "pirate_brig_d", AreaResRef = "ship_ocean1",
            X = 300, Y = 263.6f, ShipType = ShipType.Pirate, Hull = 100, MaximumHull = 100, WeaponResRef = "ship_catapult" };
        var prey = new ShipState { ShipId = "prey", ShipName = "prey", DeckAreaResRef = "prey_d", AreaResRef = "ship_ocean1",
            X = 360, Y = 263.6f, ShipType = ShipType.Player, HelmsmanPCKey = "captain", Hull = 100, MaximumHull = 100 };
        var registry = new ShipRegistryService(); registry.Register(pirate); registry.Register(prey);
        var combat = new ShipCombatService(registry, new ShipEncounterService(), new ShipStatePersistenceService(null!), null!);
        var raids = new DeckRaidService(null!, registry, null!);
        var ai = new PirateAiService(navigation, combat, null, raids, new ShipRoutePlannerService(areas), land);
        bool blockedStraight = !land.IsSegmentClear("ship_ocean1", pirate.X, pirate.Y, prey.X, prey.Y);
        await ai.UpdatePirates([pirate, prey]);
        var chase = navigation.GetRoute(pirate);
        bool clear = chase is { IsChartCourse: true } && chase.Waypoints.Count >= 2;
        float x = pirate.X, y = pirate.Y;
        foreach (var w in chase?.Waypoints ?? []) { clear &= land.IsSegmentClear("ship_ocean1", x, y, w.X, w.Y); x = w.X; y = w.Y; }
        check(blockedStraight && clear && ai.GetState(pirate) == PirateCombatState.Pursue && ai.GetTarget(pirate) == prey,
            "A pirate chasing a ship behind an island plans a chart course around the traced coast.");
        var held = raids.Book.Start(prey.ShipId, DeckRaidKind.Pirate, pirate.ShipId, 2, DateTime.UtcNow)!;
        await ai.UpdatePirates([pirate, prey]);
        check(ai.GetState(pirate) == PirateCombatState.Boarding && !navigation.IsNavigating(pirate) && !pirate.Underway,
            "The pirate holds still while its raiders are on the deck.");
        raids.Book.Finish(held, DeckRaidOutcome.Defeated, DateTime.UtcNow);
        await ai.UpdatePirates([pirate, prey]);
        var away = navigation.GetRoute(pirate)?.Waypoints.LastOrDefault();
        check(ai.GetState(pirate) == PirateCombatState.Flee && ai.GetTarget(pirate) == null && away != null &&
              MathF.Sqrt(MathF.Pow(away.X - prey.X, 2) + MathF.Pow(away.Y - prey.Y, 2)) > MathF.Sqrt(MathF.Pow(pirate.X - prey.X, 2) + MathF.Pow(pirate.Y - prey.Y, 2)),
            "After a raid the pirate flees away from its victim.");
        pirate.Hull = 0;
        await ai.UpdatePirates([pirate, prey]);
        check(ai.GetState(pirate) == PirateCombatState.Disengage && !navigation.IsNavigating(pirate),
            "A fleeing pirate can still be sunk: once disabled it stops.");
    }
}

/// <summary>With nobody to chase, a pirate sails back to its home spot, but still hunts on the way.</summary>
static class PirateHomeChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        var land = new ShipObstacleService(); var areas = new SailingAreaService(); var navigation = new ShipNavigationService(land, areas);
        var fang = OceanContactShipFactory.Create(OceanContactService.CreateBlackFang())!;
        var registry = new ShipRegistryService(); registry.Register(fang);
        var movement = new ShipMovementService(areas, land);
        var combat = new ShipCombatService(registry, new ShipEncounterService(), new ShipStatePersistenceService(null!), null!);
        var ai = new PirateAiService(navigation, combat, null, new DeckRaidService(null!, registry, null!), new ShipRoutePlannerService(areas), land);
        await ai.UpdatePirates([fang]);
        check(ai.GetState(fang) == PirateCombatState.Idle && !fang.Underway, "A pirate at home waits there.");
        fang.X = 110; fang.Y = 80; // Left outside the ports by a chase.
        await ai.UpdatePirates([fang]);
        var end = navigation.GetRoute(fang)?.Waypoints.LastOrDefault();
        check(ai.GetState(fang) == PirateCombatState.Return && fang.Underway && end is { X: 320, Y: 320 }, "With nobody to chase it plans a course home.");
        var route = navigation.GetRoute(fang);
        await ai.UpdatePirates([fang]);
        check(ReferenceEquals(route, navigation.GetRoute(fang)), "It keeps that course instead of planning again every tick.");
        // Sail the course the way the fleet tick does.
        int ticks = 0;
        for (; ticks < 1500 && ai.GetState(fang) == PirateCombatState.Return; ticks++)
        {
            if (navigation.IsNavigating(fang))
            {
                if (navigation.IsCurrentWaypointReached(fang) && navigation.AdvanceWaypoint(fang)) navigation.CancelNavigation(fang);
                else
                {
                    fang.Heading = navigation.GetNavigationHeading(fang, 1);
                    movement.TryMove(fang, navigation.GetMovementDistance(fang, fang.Heading, 1));
                }
            }
            await ai.UpdatePirates([fang]);
        }
        check(ai.GetState(fang) == PirateCombatState.Idle && !fang.Underway && MathF.Abs(fang.X - 320) <= 3 && MathF.Abs(fang.Y - 320) <= 3,
            $"It reaches home and stops (after {ticks} ticks at {fang.X}, {fang.Y}).");
        fang.X = 250; fang.Y = 320; await ai.UpdatePirates([fang]);
        var prey = new ShipState { ShipId = "prey", ShipName = "prey", DeckAreaResRef = "prey_d", AreaResRef = "ship_ocean1",
            X = 250, Y = 350, ShipType = ShipType.Player, HelmsmanPCKey = "captain", Hull = 100, MaximumHull = 100 };
        registry.Register(prey);
        bool returning = ai.GetState(fang) == PirateCombatState.Return;
        await ai.UpdatePirates([fang, prey]);
        check(returning && ai.GetState(fang) == PirateCombatState.Pursue && ai.GetTarget(fang) == prey &&
              navigation.GetRoute(fang)?.Waypoints.Last() is { X: 250, Y: 350 }, "A ship sighted on the way home is chased.");

        // Ports are safe.
        var islands = new IslandService(); var port = islands.GetIslands().Single(i => i.Id == "southport");
        var guarded = new PirateAiService(navigation, combat, null, new DeckRaidService(null!, registry, null!), new ShipRoutePlannerService(areas), land, null, islands);
        prey.X = port.OceanX + port.DockRadius + 2; prey.Y = port.OceanY; fang.X = prey.X + 4; fang.Y = prey.Y + 12;
        await guarded.UpdatePirates([fang, prey]);
        bool chasing = guarded.GetTarget(fang) == prey;
        prey.X = port.OceanX + port.DockRadius - 1; fang.X = prey.X + 2; fang.Y = prey.Y; int hull = prey.Hull; // Alongside, but inside docking range.
        await guarded.UpdatePirates([fang, prey]);
        check(chasing && guarded.GetTarget(fang) == null && guarded.GetState(fang) == PirateCombatState.Return && prey.Hull == hull,
            "A pirate breaks off and heads home once its prey is within docking range of a port, without firing or raiding.");
        prey.X = port.OceanX + port.DockRadius + 2; fang.X = prey.X + 4; fang.Y = prey.Y + 12; await guarded.UpdatePirates([fang, prey]);
        check(guarded.GetTarget(fang) == prey && guarded.GetState(fang) == PirateCombatState.Pursue, "Leaving docking range ends the protection.");
    }
}

/// <summary>Damaged merchants are repaired on a timer and carry on with their route.</summary>
static class MerchantRepairChecks
{
    public static void Run(Action<bool, string> check)
    {
        var navigation = new ShipNavigationService(new ShipObstacleService(), new SailingAreaService());
        var gull = new ShipState { ShipId = MerchantRepairTimer.GoldenGullId, ShipName = "Golden Gull", DeckAreaResRef = "ship_gg_d", AreaResRef = "ship_ocean1",
            X = 110, Y = 92, ShipType = ShipType.Merchant, MaximumHull = 140, Hull = 140 };
        new MerchantTradeRouteService(navigation).AssignDriftwoodSouthportRoute(gull); navigation.AdvanceWaypoint(gull);
        var timer = new MerchantRepairTimer(); var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc); var due = MerchantRepairTimer.RepairAfter;
        check(!timer.Tick(gull, navigation, now) && !timer.Tick(gull, navigation, now + due), "An undamaged merchant is left alone.");
        gull.Hull = 0;
        check(!timer.Tick(gull, navigation, now) && !timer.Tick(gull, navigation, now + due - TimeSpan.FromSeconds(1)) && gull.IsDisabled, "A sunk merchant waits out the timer.");
        check(timer.Tick(gull, navigation, now + due) && gull.Hull == 140 && navigation.IsNavigating(gull) && gull.Underway &&
              navigation.GetCurrentWaypoint(gull)?.PortId == "southport", "Then it is repaired in full and carries on to the same port.");
        gull.Hull = 0; navigation.CancelNavigation(gull); // As after a restart while sunk.
        timer.Tick(gull, navigation, now);
        check(timer.Tick(gull, navigation, now + due) && navigation.IsNavigating(gull) && navigation.GetRoute(gull) is { Loop: true, Waypoints.Count: 2 },
            "A Golden Gull that lost its route in a restart gets it back.");
        gull.Hull = 60; timer.Tick(gull, navigation, now);
        check(timer.Tick(gull, navigation, now + due) && gull.Hull == 140, "A damaged merchant is repaired too.");
        gull.ShipType = ShipType.Player; gull.Hull = 60; timer.Tick(gull, navigation, now);
        check(!timer.Tick(gull, navigation, now + due) && gull.Hull == 60, "Player ships are not repaired by this timer.");
    }
}

/// <summary>Sunk pirates come back after a while, repaired, at home, never on top of a player.</summary>
static class PirateRespawnChecks
{
    public static async Task Run(Action<bool, string> check)
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        check(!PirateAiService.RespawnDue(now, now + PirateAiService.RespawnAfter - TimeSpan.FromSeconds(1)) &&
              PirateAiService.RespawnDue(now, now + PirateAiService.RespawnAfter), "A sunk pirate respawns after the timer, not before.");
        var near = new ShipState { ShipId = "p", ShipName = "p", DeckAreaResRef = "d", AreaResRef = "ship_ocean1", ShipType = ShipType.Player, X = 330, Y = 320 };
        check(!PirateAiService.HomeClear(320, 320, "ship_ocean1", [near]), "It waits while a player ship is near its home spot.");
        near.X = 400; check(PirateAiService.HomeClear(320, 320, "ship_ocean1", [near]), "Home clear: it may come back.");
        near.X = 330; near.IsStored = true; check(PirateAiService.HomeClear(320, 320, "ship_ocean1", [near]), "Stored ships do not block it.");

        var land = new ShipObstacleService(); var areas = new SailingAreaService(); var navigation = new ShipNavigationService(land, areas);
        var fang = OceanContactShipFactory.Create(OceanContactService.CreateBlackFang())!;
        var registry = new ShipRegistryService(); registry.Register(fang);
        var combat = new ShipCombatService(registry, new ShipEncounterService(), new ShipStatePersistenceService(null!), null!);
        var ai = new PirateAiService(navigation, combat, null, new DeckRaidService(null!, registry, null!), new ShipRoutePlannerService(areas), land);
        fang.X = 250; fang.Y = 300; fang.Hull = 0;
        await ai.UpdatePirates([fang]);
        check(ai.SunkAt(fang) != null && fang.IsDisabled && ai.Home(fang) == (320f, 320f) && ai.GetState(fang) != PirateCombatState.Pursue,
            "A sunk pirate starts its respawn timer and stays put; Black Fang's home is its contact spot.");
        await ai.UpdatePirates([fang]);
        check(fang.IsDisabled && fang.X == 250, "Before the timer runs out it stays sunk where it went down.");
    }
}
