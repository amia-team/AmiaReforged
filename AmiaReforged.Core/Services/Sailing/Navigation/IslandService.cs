using AmiaReforged.Core.Models.Sailing;
using Anvil.Services;

namespace AmiaReforged.Core.Services.Sailing;

[ServiceBinding(typeof(IslandService))]
public sealed class IslandService
{
    public string? ShipyardTag { get; set; }

    // Not readonly: treasure map docks are added at runtime by swapping in a new list, so a caller iterating the old one is safe.
    private List<IslandLocation> _islands =
    [
        // -------------------------------------------------------------
        // Driftwood Isle
        // -------------------------------------------------------------
        new IslandLocation
        {
            Id = "driftwood_isle",
            Name = "Driftwood Isle",

            OceanArea = "ship_ocean1",

            OceanX = 120f,
            OceanY = 90f,

            DockRadius = 10f,

            LandingArea = "ts_islet1",
            LandingX = 24f,
            LandingY = 207f,
            LandingZ = 0f,

            // Docking needs one placeable with this tag in ts_islet1.
            ShipyardTag = "driftwood_shipyard"
        },

        // -------------------------------------------------------------
        // Southport
        // -------------------------------------------------------------
        new IslandLocation
        {
            Id = "southport",
            Name = "Southport",
            
            OceanArea = "ship_ocean1",

            // Moved off the traced land into open water (at least 3 units clear all round). Was 90, 100.
            // OceanX = 90f,
            // OceanY = 100f,
            OceanX = 93.75f,
            OceanY = 95.5f,

            DockRadius = 10f,

            // ---------------------------------------------------------
            // 
            // Replace these once the Southport area is built.
            // ---------------------------------------------------------
            LandingArea = "cordor_west",
            LandingX = 75f,
            LandingY = 45f,
            LandingZ = 0f,

            ShipyardTag = "southport_shipyard",
        }
    ];

    /// <summary>Set by TreasureMapService: may this ship use this treasure map dock right now.</summary>
    public Func<ShipState, IslandLocation, bool>? Usable { get; set; }

    /// <summary>Fixed ports are always usable; a treasure map dock only by a stopped ship with someone aboard who knows the map.</summary>
    public bool IsUsable(ShipState ship, IslandLocation island) =>
        island.RequiresMap == null || Usable?.Invoke(ship, island) == true;

    /// <summary>Adds a treasure map dock as a port (storage, retrieval, landing). False if it is not a map dock or the id exists.</summary>
    public bool RegisterMapDock(IslandLocation dock)
    {
        if (string.IsNullOrWhiteSpace(dock.RequiresMap) || string.IsNullOrWhiteSpace(dock.Id) ||
            _islands.Any(i => string.Equals(i.Id, dock.Id, StringComparison.Ordinal))) return false;
        _islands = [.. _islands, dock];
        return true;
    }

    public IslandLocation? GetNearestIsland(
        ShipState ship)
    {
        return _islands
            .Where(i => IsUsable(ship, i)) // Treasure map docks only for ships that may use them.
            .Where(i =>
                string.Equals(
                    i.OceanArea,
                    ship.AreaResRef,
                    StringComparison.OrdinalIgnoreCase))
            .OrderBy(i =>
            {
                float dx = i.OceanX - ship.X;
                float dy = i.OceanY - ship.Y;

                return dx * dx + dy * dy;
            })
            .FirstOrDefault();
    }
    public IReadOnlyCollection<IslandLocation>
    GetIslands()
{
    return _islands;
}
public IslandLocation? GetIslandByShipyardTag(
    string shipyardTag)
{
    if (string.IsNullOrWhiteSpace(shipyardTag))
    {
        return null;
    }

    return _islands.FirstOrDefault(
        island =>
            string.Equals(
                island.ShipyardTag,
                shipyardTag,
                StringComparison.OrdinalIgnoreCase));
}
}
