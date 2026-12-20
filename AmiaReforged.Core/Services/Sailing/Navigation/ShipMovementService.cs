using AmiaReforged.Core.Models.Sailing;
using Anvil.Services;

namespace AmiaReforged.Core.Services.Sailing;

/// <summary>Atomic abstract movement; physical synchronization belongs to PhysicalShipService.</summary>
[ServiceBinding(typeof(ShipMovementService))]
public sealed class ShipMovementService(SailingAreaService areas, ShipObstacleService obstacles)
{
    private static (float X, float Y) NextPosition(ShipState ship, float distance)
    {
        // Preserve the existing per-axis policy: diagonal distance is sqrt(2) times cardinal distance.
        var delta = ship.Heading switch
        {
            Heading.North => (0f, distance), Heading.NorthEast => (distance, distance),
            Heading.East => (distance, 0f), Heading.SouthEast => (distance, -distance),
            Heading.South => (0f, -distance), Heading.SouthWest => (-distance, -distance),
            Heading.West => (-distance, 0f), Heading.NorthWest => (-distance, distance), _ => (0f, 0f)
        };
        return (ship.X + delta.Item1, ship.Y + delta.Item2);
    }
    private static string? ExitDirection(SailingArea area, float x, float y) =>
        x > area.MaxX ? "East" : x < area.MinX ? "West" : y > area.MaxY ? "North" : y < area.MinY ? "South" : null;

    /// <summary>The next step would leave the map: there is no connected sailing area on that side.</summary>
    public bool IsAtMapEdge(ShipState ship, float distance)
    {
        if (!areas.TryGetArea(ship.AreaResRef, out SailingArea? area) || area == null) return false;
        var (x, y) = NextPosition(ship, distance);
        string? neighbour = ExitDirection(area, x, y) switch
        {
            "East" => area.EastAreaResRef, "West" => area.WestAreaResRef,
            "North" => area.NorthAreaResRef, "South" => area.SouthAreaResRef, _ => ship.AreaResRef
        };
        return neighbour == null;
    }

    /// <summary>Ships may not sail onto land, but a ship already on land (for example restored there after
    /// the land changed) may always move, so it can sail back to open water.</summary>
    public static bool CanEnter(bool destinationIsWater, bool startsOnLand) => destinationIsWater || startsOnLand;

    public bool TryMove(ShipState ship, float distance)
    {
        if (!ship.IsActiveWorld || ship.IsDisabled || !float.IsFinite(distance) ||
            !areas.TryGetArea(ship.AreaResRef, out SailingArea? area) || area == null) return false;
        var (x, y) = NextPosition(ship, distance);
        float z = ship.Z;
        string nextArea = ship.AreaResRef;
        string? direction = ExitDirection(area, x, y);
        if (direction != null)
        {
            string? destination = direction switch
            {
                "East" => area.EastAreaResRef, "West" => area.WestAreaResRef,
                "North" => area.NorthAreaResRef, "South" => area.SouthAreaResRef, _ => null
            };
            if (destination == null || !areas.TryGetArea(destination, out SailingArea? target) || target == null)
                return false;
            string entrySide = direction switch { "East" => "West", "West" => "East", "North" => "South", _ => "North" };
            SailingLocation? entry = areas.GetEntryLocation(destination, entrySide);
            x = entry?.X ?? (direction == "East" ? target.MinX + 5 : direction == "West" ? target.MaxX - 5 :
                Math.Clamp(ship.X, target.MinX, target.MaxX));
            y = entry?.Y ?? (direction == "North" ? target.MinY + 5 : direction == "South" ? target.MaxY - 5 :
                Math.Clamp(ship.Y, target.MinY, target.MaxY));
            z = entry?.Z ?? ship.Z;
            if (x < target.MinX || x > target.MaxX || y < target.MinY || y > target.MaxY) return false;
            nextArea = destination;
        }
        // if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z) || !obstacles.CanMoveTo(nextArea, x, y)) return false;
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z) ||
            !CanEnter(obstacles.CanMoveTo(nextArea, x, y), nextArea == ship.AreaResRef && !obstacles.CanMoveTo(ship.AreaResRef, ship.X, ship.Y))) return false;
        ship.AreaResRef = nextArea;
        ship.X = x;
        ship.Y = y;
        ship.Z = z;
        return true;
    }
}
