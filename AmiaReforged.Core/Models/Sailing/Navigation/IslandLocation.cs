namespace AmiaReforged.Core.Models.Sailing;

public sealed class IslandLocation
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string OceanArea { get; set; } = string.Empty;

    public float OceanX { get; set; }

    public float OceanY { get; set; }

    public float DockRadius { get; set; }

    public string LandingArea { get; set; } = string.Empty;

    public float LandingX { get; set; }

    public float LandingY { get; set; }

    public float LandingZ { get; set; }

    public string? ShipyardTag { get; set; }

    /// <summary>Treasure map dock: the map id a ship needs someone aboard to know (and to be stopped) to dock here. Null for fixed ports.</summary>
    public string? RequiresMap { get; set; }
}