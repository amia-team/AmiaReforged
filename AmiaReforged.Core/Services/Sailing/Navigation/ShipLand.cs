namespace AmiaReforged.Core.Services.Sailing;

/// <summary>One closed land outline in world units (x, y pairs, first point repeated last).</summary>
public sealed record ShipLandPolygon(float MinX, float MinY, float MaxX, float MaxY, float[] Points);

/// <summary>Point and path tests against traced land. Inside/outside uses even-odd over every outline,
/// so a lake (an outline inside an outline) counts as water.</summary>
public static class ShipLand
{
    public static bool Contains(IReadOnlyList<ShipLandPolygon> polygons, float x, float y) => IndexAt(polygons, x, y) >= 0;

    /// <summary>The innermost outline whose inside holds the point, or -1 for water.</summary>
    public static int IndexAt(IReadOnlyList<ShipLandPolygon> polygons, float x, float y)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y)) return -1;
        bool inside = false; int last = -1;
        for (int i = 0; i < polygons.Count; i++)
        {
            var polygon = polygons[i];
            if (x < polygon.MinX || x > polygon.MaxX || y < polygon.MinY || y > polygon.MaxY) continue;
            if (!Crosses(polygon.Points, x, y)) continue;
            inside = !inside; last = i;
        }
        return inside ? last : -1;
    }

    private static bool Crosses(float[] p, float x, float y)
    {
        bool inside = false; int n = p.Length / 2;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            float xi = p[i * 2], yi = p[i * 2 + 1], xj = p[j * 2], yj = p[j * 2 + 1];
            if ((yi > y) != (yj > y) && x < (xj - xi) * (y - yi) / (yj - yi) + xi) inside = !inside;
        }
        return inside;
    }

    /// <summary>True when the straight path starts or ends on land, or crosses any coastline.</summary>
    public static bool SegmentHitsLand(IReadOnlyList<ShipLandPolygon> polygons, float ax, float ay, float bx, float by)
    {
        if (Contains(polygons, ax, ay) || Contains(polygons, bx, by)) return true;
        float minX = Math.Min(ax, bx), maxX = Math.Max(ax, bx), minY = Math.Min(ay, by), maxY = Math.Max(ay, by);
        foreach (var polygon in polygons)
        {
            if (maxX < polygon.MinX || minX > polygon.MaxX || maxY < polygon.MinY || minY > polygon.MaxY) continue;
            var p = polygon.Points;
            for (int i = 0; i + 3 < p.Length; i += 2)
                if (Intersects(ax, ay, bx, by, p[i], p[i + 1], p[i + 2], p[i + 3])) return true;
        }
        return false;
    }

    private static float Cross(float ax, float ay, float bx, float by, float cx, float cy) => (bx - ax) * (cy - ay) - (by - ay) * (cx - ax);

    private static bool Intersects(float ax, float ay, float bx, float by, float cx, float cy, float dx, float dy)
    {
        if (Math.Max(ax, bx) < Math.Min(cx, dx) || Math.Max(cx, dx) < Math.Min(ax, bx) ||
            Math.Max(ay, by) < Math.Min(cy, dy) || Math.Max(cy, dy) < Math.Min(ay, by)) return false;
        float d1 = Cross(cx, cy, dx, dy, ax, ay), d2 = Cross(cx, cy, dx, dy, bx, by);
        float d3 = Cross(ax, ay, bx, by, cx, cy), d4 = Cross(ax, ay, bx, by, dx, dy);
        if ((d1 > 0 && d2 < 0 || d1 < 0 && d2 > 0) && (d3 > 0 && d4 < 0 || d3 < 0 && d4 > 0)) return true;
        // Touching counts as hitting the coast.
        return d1 == 0 && Between(cx, cy, dx, dy, ax, ay) || d2 == 0 && Between(cx, cy, dx, dy, bx, by) ||
               d3 == 0 && Between(ax, ay, bx, by, cx, cy) || d4 == 0 && Between(ax, ay, bx, by, dx, dy);
    }

    private static bool Between(float ax, float ay, float bx, float by, float px, float py) =>
        px >= Math.Min(ax, bx) && px <= Math.Max(ax, bx) && py >= Math.Min(ay, by) && py <= Math.Max(ay, by);
}
