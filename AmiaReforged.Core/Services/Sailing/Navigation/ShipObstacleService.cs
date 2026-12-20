using AmiaReforged.Core.Models.Sailing;
using Anvil.Services;
using NLog;

namespace AmiaReforged.Core.Services.Sailing;

[ServiceBinding(typeof(ShipObstacleService))]
public class ShipObstacleService
{
    /// <summary>Land in ship_ocean1 is the outline traced from the sailing map (Navigation/ShipLandData.cs).
    /// Set false to go back to registered boxes only. The old hand-placed boxes below are commented out, so
    /// switching this off means no land in ship_ocean1, as before.</summary>
    public bool UseTracedLand { get; set; } = true;

    private bool Traced(string? area) => UseTracedLand && string.Equals(area, NauticalChartGeometry.OceanArea, StringComparison.OrdinalIgnoreCase);

    private static readonly SailingObstacle[] TracedObstacles = ShipLandData.Polygons.Select((p, i) => new SailingObstacle
        { Name = $"Traced land {i + 1}", AreaResRef = NauticalChartGeometry.OceanArea, MinX = p.MinX, MaxX = p.MaxX, MinY = p.MinY, MaxY = p.MaxY }).ToArray();

    /// <summary>Swept segment/rectangle collision, including edges and arbitrarily thin obstacles.</summary>
    public bool IsSegmentClear(string area, float fromX, float fromY, float toX, float toY, float clearance = 0)
    {
        if (!float.IsFinite(fromX) || !float.IsFinite(fromY) || !float.IsFinite(toX) || !float.IsFinite(toY)) return false;
        // The traced outline already sits offshore, so clearance is not added to it.
        if (Traced(area)) return !ShipLand.SegmentHitsLand(ShipLandData.Polygons, fromX, fromY, toX, toY);
        foreach (var obstacle in GetObstacles(area))
        {
            float enter = 0, leave = 1;
            bool Axis(float start, float delta, float min, float max)
            {
                if (delta == 0) return start >= min && start <= max;
                float a = (min - start) / delta, b = (max - start) / delta;
                enter = Math.Max(enter, Math.Min(a, b)); leave = Math.Min(leave, Math.Max(a, b));
                return enter <= leave;
            }
            if (Axis(fromX, toX - fromX, obstacle.MinX - clearance, obstacle.MaxX + clearance) &&
                Axis(fromY, toY - fromY, obstacle.MinY - clearance, obstacle.MaxY + clearance)) return false;
        }
        return true;
    }
    private readonly Dictionary<string, List<SailingObstacle>>
        _obstaclesByArea = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Logger Log =
        LogManager.GetCurrentClassLogger();

    public ShipObstacleService()
    {
        RegisterObstacles();

        //Log.Info(
            //$"Ship Obstacle Service initialized. " +
            //$"Registered {_obstaclesByArea.Values.Sum(x => x.Count)} obstacle(s).");
    }

    /// <summary>
    /// Determines whether a ship can occupy the specified
    /// position in the specified sailing area.
    /// </summary>
    public bool CanMoveTo(
        string areaResRef,
        float x,
        float y)
    {
        if (Traced(areaResRef)) return !ShipLand.Contains(ShipLandData.Polygons, x, y);
        if (!_obstaclesByArea.TryGetValue(
                areaResRef,
                out List<SailingObstacle>? obstacles))
        {
            return true;
        }

        foreach (SailingObstacle obstacle in obstacles)
        {
            if (x >= obstacle.MinX &&
                x <= obstacle.MaxX &&
                y >= obstacle.MinY &&
                y <= obstacle.MaxY)
            {
                //Log.Info(
                    //$"Movement blocked by obstacle: " +
                    //$"Obstacle={obstacle.Name}, " +
                    //$"Area={areaResRef}, " +
                    //$"X={x:0.00}, " +
                    //$"Y={y:0.00}");

                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Returns the obstacle occupying the specified position,
    /// if one exists.
    /// </summary>
    public SailingObstacle? GetObstacleAt(
        string areaResRef,
        float x,
        float y)
    {
        if (Traced(areaResRef)) { int land = ShipLand.IndexAt(ShipLandData.Polygons, x, y); return land < 0 ? null : TracedObstacles[land]; }
        if (!_obstaclesByArea.TryGetValue(
                areaResRef,
                out List<SailingObstacle>? obstacles))
        {
            return null;
        }

        foreach (SailingObstacle obstacle in obstacles)
        {
            if (x >= obstacle.MinX &&
                x <= obstacle.MaxX &&
                y >= obstacle.MinY &&
                y <= obstacle.MaxY)
            {
                return obstacle;
            }
        }

        return null;
    }
    /// <summary>
/// Returns every obstacle registered in the specified sailing area.
/// </summary>
public IReadOnlyCollection<SailingObstacle> GetObstacles(
    string areaResRef)
{
    // Traced land: each outline's bounding box, which the chart course planner uses to place its turns.
    if (Traced(areaResRef)) return TracedObstacles;
    if (!_obstaclesByArea.TryGetValue(
            areaResRef,
            out List<SailingObstacle>? obstacles))
    {
        return Array.Empty<SailingObstacle>();
    }

    return obstacles;
}

private void RegisterObstacles()
{
    // =============================================================
    // Main Amia landmass
    // Ocean scale: 640 x 640
    // These are coarse collision volumes matching the chart.
    // =============================================================
/*
    RegisterObstacle(new SailingObstacle
    {
        Name = "Amia North",
        AreaResRef = "ship_ocean1",
        MinX = 63f,
        MaxX = 90f,
        MinY = 34f,
        MaxY = 60f
    });

    RegisterObstacle(new SailingObstacle
    {
        Name = "Amia Central",
        AreaResRef = "ship_ocean1",
        MinX = 55f,
        MaxX = 95f,
        MinY = 60f,
        MaxY = 90f
    });

    RegisterObstacle(new SailingObstacle
    {
        Name = "Amia South",
        AreaResRef = "ship_ocean1",
        MinX = 60f,
        MaxX = 88f,
        MinY = 90f,
        MaxY = 120f
    });

    RegisterObstacle(new SailingObstacle
    {
        Name = "West Peninsula",
        AreaResRef = "ship_ocean1",
        MinX = 46f,
        MaxX = 62f,
        MinY = 52f,
        MaxY = 122f
    });

    RegisterObstacle(new SailingObstacle
    {
        Name = "East Coast",
        AreaResRef = "ship_ocean1",
        MinX = 90f,
        MaxX = 103f,
        MinY = 46f,
        MaxY = 92f
    });

    RegisterObstacle(new SailingObstacle
    {
        Name = "South-east Peninsula",
        AreaResRef = "ship_ocean1",
        MinX = 82f,
        MaxX = 102f,
        MinY = 92f,
        MaxY = 118f
    });

    RegisterObstacle(new SailingObstacle
    {
        Name = "South-west Hook",
        AreaResRef = "ship_ocean1",
        MinX = 42f,
        MaxX = 56f,
        MinY = 104f,
        MaxY = 138f
    });
*/
    RegisterObstacle(new SailingObstacle
    {
        Name = "North-east Isle",
        AreaResRef = "ship_ocean1",
        MinX = 90f,
        MaxX = 120f,
        MinY = 18f,
        MaxY = 36f
    });
}
 
    public void RegisterObstacle(
        SailingObstacle obstacle)
    {
        if (string.IsNullOrWhiteSpace(obstacle.AreaResRef) ||
            !float.IsFinite(obstacle.MinX) || !float.IsFinite(obstacle.MaxX) ||
            !float.IsFinite(obstacle.MinY) || !float.IsFinite(obstacle.MaxY) ||
            obstacle.MinX > obstacle.MaxX || obstacle.MinY > obstacle.MaxY)
            throw new ArgumentException("Invalid obstacle rectangle.", nameof(obstacle));
        if (!_obstaclesByArea.TryGetValue(
                obstacle.AreaResRef,
                out List<SailingObstacle>? obstacles))
        {
            obstacles = new List<SailingObstacle>();

            _obstaclesByArea[
                obstacle.AreaResRef] =
                obstacles;
        }

        obstacles.Add(obstacle);

        //Log.Info(
            //$"Sailing obstacle registered: " +
            //$"Name={obstacle.Name}, " +
            //$"Area={obstacle.AreaResRef}, " +
            //$"X={obstacle.MinX:0.00}-{obstacle.MaxX:0.00}, " +
            //$"Y={obstacle.MinY:0.00}-{obstacle.MaxY:0.00}");
    }
}
