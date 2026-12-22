namespace AmiaReforged.Core.Services.Sailing;

public enum FishingWater { Shallows, OpenOcean }
public enum FishingMotion { Still, Moving }
public enum FishingGear { Rod, Net }

/// <summary>One kind of fish: its cargo id (shown title-cased in the trade window) and port price.</summary>
public sealed record FishSpecies(string Id, int Price);

/// <summary>
/// Fishing odds, in one place to tune. Pure (no game objects), so it is fully testable.
/// Tuned so one player with nets out and a rod, trawling open water, earns about the same per hour
/// as cargo trading (about 400,000 gp), allowing for trips to port to sell. See FISHING_PLAN.md.
/// </summary>
public static class FishingOdds
{
    /// <summary>Water within this many units of traced land counts as shallows.</summary>
    public const float ShallowsDistance = 12f;
    public const float MaximumChance = 0.95f;

    public static readonly FishSpecies SilverscaleHerring = new("silverscale_herring", 600);
    public static readonly FishSpecies SunfinSnapper = new("sunfin_snapper", 800);
    public static readonly FishSpecies GlimmerEel = new("glimmer_eel", 1300);
    public static readonly FishSpecies DragonscaleMarlin = new("dragonscale_marlin", 4200);
    public static readonly FishSpecies[] Species = [SilverscaleHerring, SunfinSnapper, GlimmerEel, DragonscaleMarlin];

    /// <summary>Chance a rod cast or a net haul brings in a fish, before any bonus.</summary>
    public static float BaseChance(FishingGear gear, FishingWater water, FishingMotion motion)
    {
        float rod = (water, motion) switch
        {
            (FishingWater.Shallows, FishingMotion.Still) => 0.70f,
            (FishingWater.Shallows, FishingMotion.Moving) => 0.50f,
            (FishingWater.OpenOcean, FishingMotion.Still) => 0.35f,
            _ => 0.50f
        };
        return gear == FishingGear.Net ? Math.Min(0.9f, rod * 1.2f) : rod; // Nets catch more often.
    }

    /// <summary>The catch chance with a bonus in percentage points (stats later; treasure map fishing spots now).</summary>
    public static float Chance(FishingGear gear, FishingWater water, FishingMotion motion, int bonus = 0) =>
        Math.Clamp(BaseChance(gear, water, motion) + Math.Max(0, bonus) / 100f, 0f, MaximumChance);

    /// <summary>Which fish a catch is, by weight. Shallows: herring and snapper. Open ocean: herring, eel and marlin,
    /// more marlin while moving (trolling). Nets bring in half as many marlin.</summary>
    public static (FishSpecies Fish, int Weight)[] Table(FishingGear gear, FishingWater water, FishingMotion motion)
    {
        (FishSpecies, int)[] table = (water, motion) switch
        {
            (FishingWater.Shallows, _) => [(SilverscaleHerring, 50), (SunfinSnapper, 45), (GlimmerEel, 5)],
            (FishingWater.OpenOcean, FishingMotion.Still) => [(SilverscaleHerring, 60), (GlimmerEel, 32), (DragonscaleMarlin, 8)],
            _ => [(SilverscaleHerring, 45), (GlimmerEel, 35), (DragonscaleMarlin, 20)]
        };
        return gear == FishingGear.Net ? table.Select(e => e.Item1 == DragonscaleMarlin ? (e.Item1, e.Item2 / 2) : e).ToArray() : table;
    }

    /// <summary>One cast or haul: a fish, or null for nothing.</summary>
    public static FishSpecies? Roll(FishingGear gear, FishingWater water, FishingMotion motion, int bonus, Random random)
    {
        if (random.NextDouble() >= Chance(gear, water, motion, bonus)) return null;
        var table = Table(gear, water, motion);
        int pick = random.Next(table.Sum(e => e.Weight));
        foreach (var (fish, weight) in table)
            if ((pick -= weight) < 0) return fish;
        return table[^1].Fish;
    }

    /// <summary>Average gold per cast or haul (for tuning and tests).</summary>
    public static float ExpectedValue(FishingGear gear, FishingWater water, FishingMotion motion, int bonus = 0)
    {
        var table = Table(gear, water, motion);
        return Chance(gear, water, motion, bonus) * table.Sum(e => (float)e.Fish.Price * e.Weight) / table.Sum(e => e.Weight);
    }

    /// <summary>Shallows within ShallowsDistance of traced land (ship_ocean1 only); everywhere else is open ocean.</summary>
    public static FishingWater Water(string area, float x, float y) =>
        string.Equals(area, NauticalChartGeometry.OceanArea, StringComparison.OrdinalIgnoreCase) &&
        NearLand(ShipLandData.Polygons, x, y, ShallowsDistance) ? FishingWater.Shallows : FishingWater.OpenOcean;

    public static bool NearLand(IReadOnlyList<ShipLandPolygon> polygons, float x, float y, float distance)
    {
        if (ShipLand.Contains(polygons, x, y)) return true;
        float limit = distance * distance;
        foreach (var polygon in polygons)
        {
            // Only outlines whose box is within reach are measured.
            if (x < polygon.MinX - distance || x > polygon.MaxX + distance || y < polygon.MinY - distance || y > polygon.MaxY + distance) continue;
            var p = polygon.Points;
            for (int i = 0; i + 3 < p.Length; i += 2)
                if (SegmentDistanceSquared(x, y, p[i], p[i + 1], p[i + 2], p[i + 3]) <= limit) return true;
        }
        return false;
    }

    private static float SegmentDistanceSquared(float px, float py, float ax, float ay, float bx, float by)
    {
        float dx = bx - ax, dy = by - ay, length = dx * dx + dy * dy;
        float t = length == 0 ? 0 : Math.Clamp(((px - ax) * dx + (py - ay) * dy) / length, 0, 1);
        float cx = ax + t * dx - px, cy = ay + t * dy - py;
        return cx * cx + cy * cy;
    }
}
