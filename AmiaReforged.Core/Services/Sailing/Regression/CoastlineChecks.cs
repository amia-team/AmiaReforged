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
