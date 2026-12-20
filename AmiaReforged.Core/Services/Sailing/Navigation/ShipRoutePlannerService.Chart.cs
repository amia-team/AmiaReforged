using AmiaReforged.Core.Models.Sailing;

namespace AmiaReforged.Core.Services.Sailing;

public partial class ShipRoutePlannerService
{
    /// <summary>OFF: the old planner. It only sailed north/south/east/west, so courses were L-shaped and the
    /// ship set off at a different heading than the click. Kept for reference; BuildChartRoute below replaces it.
    /// Bounded same-area rectilinear search. Axis-aligned legs match the existing eight-heading
    /// steering exactly, unlike a straight visibility edge that the ship would approximate.
    /// Two units of clearance allow for the existing one-unit waypoint arrival radius.
    /// </summary>
    public ShipNavigationRoute? BuildChartRouteAxisGrid(ShipState ship, ChartPoint destination, ShipObstacleService obstacles)
    {
        if (!string.Equals(ship.AreaResRef, NauticalChartGeometry.OceanArea, StringComparison.OrdinalIgnoreCase) ||
            !_sailingAreaService.TryGetArea(ship.AreaResRef, out var area) || area == null ||
            !NauticalChartGeometry.InWorld(ship.X, ship.Y) || !NauticalChartGeometry.InWorld(destination.X, destination.Y) ||
            !float.IsFinite(ship.Z) || !obstacles.CanMoveTo(ship.AreaResRef, ship.X, ship.Y) ||
            !obstacles.CanMoveTo(ship.AreaResRef, destination.X, destination.Y)) return null;

        var xs = new SortedSet<float> { ship.X, destination.X, area.MinX, area.MaxX };
        var ys = new SortedSet<float> { ship.Y, destination.Y, area.MinY, area.MaxY };
        foreach (var obstacle in obstacles.GetObstacles(ship.AreaResRef))
        {
            if (obstacle.MinX - 2 >= area.MinX) xs.Add(obstacle.MinX - 2);
            if (obstacle.MaxX + 2 <= area.MaxX) xs.Add(obstacle.MaxX + 2);
            if (obstacle.MinY - 2 >= area.MinY) ys.Add(obstacle.MinY - 2);
            if (obstacle.MaxY + 2 <= area.MaxY) ys.Add(obstacle.MaxY + 2);
        }
        float[] x = xs.ToArray(), y = ys.ToArray();
        if ((long)x.Length * y.Length > 16384) return null; // Configuration cannot cause an unbounded search.
        int Index(float px, float py) => Array.IndexOf(x, px) * y.Length + Array.IndexOf(y, py);
        var start = Index(ship.X, ship.Y); var goal = Index(destination.X, destination.Y);
        var costs = new Dictionary<int, float> { [start] = 0 };
        var previous = new Dictionary<int, int>();
        var queue = new PriorityQueue<int, float>(); queue.Enqueue(start, 0);
        while (queue.TryDequeue(out int current, out float cost))
        {
            if (cost > costs[current]) continue;
            if (current == goal) break;
            int cx = current / y.Length, cy = current % y.Length;
            foreach (var (nx, ny) in new[] { (cx - 1, cy), (cx + 1, cy), (cx, cy - 1), (cx, cy + 1) })
            {
                if (nx < 0 || ny < 0 || nx >= x.Length || ny >= y.Length ||
                    !obstacles.IsSegmentClear(ship.AreaResRef, x[cx], y[cy], x[nx], y[ny])) continue;
                int next = nx * y.Length + ny;
                float candidate = cost + MathF.Abs(x[nx] - x[cx]) + MathF.Abs(y[ny] - y[cy]);
                if (costs.TryGetValue(next, out float best) && candidate >= best) continue;
                costs[next] = candidate; previous[next] = current; queue.Enqueue(next, candidate);
            }
        }
        if (!costs.ContainsKey(goal)) return null;
        var points = new List<ChartPoint>();
        for (int node = goal; node != start; node = previous[node]) points.Add(new(x[node / y.Length], y[node % y.Length]));
        points.Reverse();
        if (points.Count == 0) points.Add(destination);
        // Remove only collinear graph nodes, retaining every actual turn.
        for (int i = points.Count - 2; i >= 0; i--)
        {
            ChartPoint before = i == 0 ? new(ship.X, ship.Y) : points[i - 1];
            if (before.X == points[i].X && points[i].X == points[i + 1].X ||
                before.Y == points[i].Y && points[i].Y == points[i + 1].Y) points.RemoveAt(i);
        }
        var route = new ShipNavigationRoute { ShipName = ship.ShipName, IsChartCourse = true };
        foreach (var point in points)
            route.Waypoints.Add(new() { AreaResRef = ship.AreaResRef, X = point.X, Y = point.Y, Z = ship.Z,
                Description = "Chart course" });
        return route;
    }

    /// <summary>Grid spacing of the search around land, in world units.</summary>
    public const float ChartGridSpacing = 2f;
    private const int ChartSearchLimit = 200_000;
    private static readonly float Tan22 = MathF.Tan(MathF.PI / 8);

    /// <summary>
    /// Chart course made only of legs the autopilot sails exactly. Ships face eight headings and reach a point by
    /// sailing one heading, then turning to a second, so every leg pair is checked along that exact path.
    /// Open water: at most two legs, starting on the heading nearest the click's bearing.
    /// Around land: an eight-direction grid search, then straightened into as few legs as possible.
    /// </summary>
    public ShipNavigationRoute? BuildChartRoute(ShipState ship, ChartPoint destination, ShipObstacleService obstacles)
    {
        if (!string.Equals(ship.AreaResRef, NauticalChartGeometry.OceanArea, StringComparison.OrdinalIgnoreCase) ||
            !_sailingAreaService.TryGetArea(ship.AreaResRef, out var area) || area == null ||
            !NauticalChartGeometry.InWorld(ship.X, ship.Y) || !NauticalChartGeometry.InWorld(destination.X, destination.Y) ||
            !float.IsFinite(ship.Z) || !obstacles.CanMoveTo(ship.AreaResRef, ship.X, ship.Y) ||
            !obstacles.CanMoveTo(ship.AreaResRef, destination.X, destination.Y)) return null;
        string areaName = ship.AreaResRef;
        bool Clear(ChartPoint a, ChartPoint b) => obstacles.IsSegmentClear(areaName, a.X, a.Y, b.X, b.Y);
        var start = new ChartPoint(ship.X, ship.Y);
        var points = Legs(start, destination, Clear) ?? Search(start, destination, Clear);
        if (points == null) return null;
        var route = new ShipNavigationRoute { ShipName = ship.ShipName, IsChartCourse = true };
        foreach (var point in points)
            route.Waypoints.Add(new() { AreaResRef = ship.AreaResRef, X = point.X, Y = point.Y, Z = ship.Z,
                Description = "Chart course" });
        return route;
    }

    /// <summary>True when the bearing from a to b is within 22.5 degrees of a diagonal, so the diagonal heading is nearest.</summary>
    public static bool DiagonalNearest(ChartPoint a, ChartPoint b)
    {
        float dx = MathF.Abs(b.X - a.X), dy = MathF.Abs(b.Y - a.Y);
        return MathF.Min(dx, dy) >= Tan22 * MathF.Max(dx, dy);
    }

    /// <summary>The turning point between a and b: a diagonal leg then a straight one, or the reverse.</summary>
    public static ChartPoint Corner(ChartPoint a, ChartPoint b, bool diagonalFirst)
    {
        float dx = b.X - a.X, dy = b.Y - a.Y, ax = MathF.Abs(dx), ay = MathF.Abs(dy);
        if (diagonalFirst) { float m = MathF.Min(ax, ay); return new(a.X + MathF.Sign(dx) * m, a.Y + MathF.Sign(dy) * m); }
        return ax > ay ? new(b.X - MathF.Sign(dx) * ay, a.Y) : new(a.X, b.Y - MathF.Sign(dy) * ax);
    }

    /// <summary>One or two legs from a to b that the autopilot sails exactly, preferring to start on the heading
    /// nearest the bearing. Null when both ways cross land.</summary>
    public static List<ChartPoint>? Legs(ChartPoint a, ChartPoint b, Func<ChartPoint, ChartPoint, bool> clear)
    {
        float ax = MathF.Abs(b.X - a.X), ay = MathF.Abs(b.Y - a.Y);
        if (ax == 0 || ay == 0 || ax == ay) return clear(a, b) ? [b] : null;
        bool diagonal = DiagonalNearest(a, b);
        foreach (bool diagonalFirst in new[] { diagonal, !diagonal })
        {
            var corner = Corner(a, b, diagonalFirst);
            if (clear(a, corner) && clear(corner, b)) return [corner, b];
        }
        return null;
    }

    private static List<ChartPoint>? Search(ChartPoint start, ChartPoint goal, Func<ChartPoint, ChartPoint, bool> clear)
    {
        // Lattice anchored on the ship, so every grid step from it is one exact heading.
        const float s = ChartGridSpacing;
        ChartPoint At(int i, int j) => new(start.X + i * s, start.Y + j * s);
        static long Key(int i, int j) => ((long)i << 32) | (uint)j;
        float Octile(ChartPoint p) { float dx = MathF.Abs(goal.X - p.X), dy = MathF.Abs(goal.Y - p.Y); return MathF.Max(dx, dy) + (MathF.Sqrt(2) - 1) * MathF.Min(dx, dy); }
        var cost = new Dictionary<long, float> { [0] = 0 };
        var previous = new Dictionary<long, long>();
        var queue = new PriorityQueue<(int I, int J), float>(); queue.Enqueue((0, 0), Octile(start));
        (int I, int J)? reached = null; int expanded = 0;
        while (queue.TryDequeue(out var node, out _) && expanded++ < ChartSearchLimit)
        {
            var here = At(node.I, node.J); float g = cost[Key(node.I, node.J)];
            if (MathF.Max(MathF.Abs(goal.X - here.X), MathF.Abs(goal.Y - here.Y)) <= 3 * s && Legs(here, goal, clear) != null) { reached = node; break; }
            for (int di = -1; di <= 1; di++)
            for (int dj = -1; dj <= 1; dj++)
            {
                if (di == 0 && dj == 0) continue;
                int ni = node.I + di, nj = node.J + dj; var next = At(ni, nj);
                if (!NauticalChartGeometry.InWorld(next.X, next.Y)) continue;
                float candidate = g + (di != 0 && dj != 0 ? s * MathF.Sqrt(2) : s);
                if (cost.TryGetValue(Key(ni, nj), out float best) && candidate >= best) continue;
                if (!clear(here, next)) continue;
                cost[Key(ni, nj)] = candidate; previous[Key(ni, nj)] = Key(node.I, node.J);
                queue.Enqueue((ni, nj), candidate + Octile(next));
            }
        }
        if (reached is not { } end) return null;
        var path = new List<ChartPoint> { goal };
        for (long k = Key(end.I, end.J); ; k = previous[k])
        {
            path.Add(At((int)(k >> 32), (int)(uint)k));
            if (k == 0) break;
        }
        path.Reverse(); // start, grid nodes..., goal
        // Straighten: from each point, jump to the farthest later point reachable with one or two exact legs.
        var result = new List<ChartPoint>();
        for (int i = 0; i < path.Count - 1;)
        {
            int j = Math.Min(path.Count - 1, i + 600);
            List<ChartPoint>? legs = null;
            for (; j > i; j--) if ((legs = Legs(path[i], path[j], clear)) != null) break;
            if (legs == null) return null;
            result.AddRange(legs); i = j;
        }
        // Drop turning points that sit on a straight line between their neighbours.
        for (int i = result.Count - 2; i >= 0; i--)
        {
            var before = i == 0 ? start : result[i - 1]; var after = result[i + 1];
            if (SameHeading(before, result[i], after)) result.RemoveAt(i);
        }
        return result;
    }

    private static bool SameHeading(ChartPoint a, ChartPoint b, ChartPoint c)
    {
        float x1 = b.X - a.X, y1 = b.Y - a.Y, x2 = c.X - b.X, y2 = c.Y - b.Y;
        return MathF.Sign(x1) == MathF.Sign(x2) && MathF.Sign(y1) == MathF.Sign(y2) && MathF.Abs(x1 * y2 - y1 * x2) < 0.01f;
    }
}
