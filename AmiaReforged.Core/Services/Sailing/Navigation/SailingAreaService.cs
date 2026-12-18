using AmiaReforged.Core.Models.Sailing;
using Anvil.Services;
using NLog;

namespace AmiaReforged.Core.Services.Sailing;

[ServiceBinding(typeof(SailingAreaService))]
public class SailingAreaService
{
    private const float AreaMinX = 0.0f;
    private const float AreaMaxX = NauticalChartGeometry.WorldSize;

    private const float AreaMinY = 0.0f;
    private const float AreaMaxY = NauticalChartGeometry.WorldSize;

    private readonly Dictionary<
        string,
        SailingArea>
        _sailingAreas =
            new(StringComparer.OrdinalIgnoreCase);

    private static readonly Logger Log =
        LogManager.GetCurrentClassLogger();

    // Areas that are switched off. A player ship last saved in one of them returns to port at startup.
    public static bool IsRetired(string? areaResRef) =>
        areaResRef?.ToLowerInvariant() is "ocean_002" or "ocean_003" or "ocean_004" or "ocean_005";

    // Area blueprints renamed on 2026-12-17. Saved ships, rentals and older config files
    // may still hold an old name; it is translated to the new one when read.
    private static readonly Dictionary<string, string> RenamedAreas = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sp_cutter_01"] = "ship_sprc1", ["sp_cutter_02"] = "ship_sprc2",
        ["sea_sprite_d2"] = "ship_ss_d", ["sea_sprite_c"] = "ship_ss_c",
        ["black_pearl_d2"] = "ship_bp_d", ["black_pearl_c"] = "ship_bp_c",
        ["golden_gull_d2"] = "ship_gg_d", ["golden_gull_c"] = "ship_gg_c",
        ["stormrunner_d2"] = "ship_sr_d", ["stormrunner_c"] = "ship_sr_c",
        ["sea_islet1"] = "ts_islet1",
        ["ocean_01"] = "ship_ocean1"
    };

    /// <summary>Returns the current name of an area, translating an old blueprint name.</summary>
    public static string? CurrentName(string? areaResRef) =>
        areaResRef != null && RenamedAreas.TryGetValue(areaResRef, out string? renamed) ? renamed : areaResRef;

    public SailingAreaService()
    {
        RegisterSailingAreas();

        //Log.Info(
            //"Sailing Area Service initialized. " +
            //$"Registered {_sailingAreas.Count} sailing area(s).");
    }

    // -----------------------------------------------------------------
    // Registration
    // -----------------------------------------------------------------

    private void RegisterSailingAreas()
    {
        SailingArea ocean01 = new()
        {
            AreaResRef = "ship_ocean1",

            MinX = AreaMinX,
            MaxX = AreaMaxX,

            MinY = AreaMinY,
            MaxY = AreaMaxY,

            // OFF: no neighbouring areas, so every edge of ship_ocean1 is the edge of the map.
/*
            NorthAreaResRef = "ocean_005",
            SouthAreaResRef = "ocean_004",
            EastAreaResRef = "ocean_002",
            WestAreaResRef = "ocean_003",

            NorthEntry = CreateLocation(
                "ship_ocean1",
                80.0f,
                635.0f),

            SouthEntry = CreateLocation(
                "ship_ocean1",
                80.0f,
                5.0f),

            EastEntry = CreateLocation(
            "ship_ocean1",
             640.0f,
                80.0f),

            WestEntry = CreateLocation(
            "ship_ocean1",
                0.0f,
                 80.0f),
*/
        };

        // OFF: only ship_ocean1 is used. See SAILING_RULES.md before turning these back on.
/*
        SailingArea ocean02 = new()
        {
            AreaResRef = "ocean_002",

            MinX = AreaMinX,
            MaxX = AreaMaxX,

            MinY = AreaMinY,
            MaxY = AreaMaxY,

            WestAreaResRef = "ship_ocean1",

            WestEntry = CreateLocation(
    "ocean_002",
    0.0f,
    80.0f),
        };

        SailingArea ocean03 = new()
        {
            AreaResRef = "ocean_003",

            MinX = AreaMinX,
            MaxX = AreaMaxX,

            MinY = AreaMinY,
            MaxY = AreaMaxY,

            EastAreaResRef = "ship_ocean1",

EastEntry = CreateLocation(
    "ocean_003",
    640.0f,
    80.0f),
        };

        SailingArea ocean04 = new()
        {
            AreaResRef = "ocean_004",

            MinX = AreaMinX,
            MaxX = AreaMaxX,

            MinY = AreaMinY,
            MaxY = AreaMaxY,

            NorthAreaResRef = "ship_ocean1",

NorthEntry = CreateLocation(
    "ocean_004",
    80.0f,
    640.0f),
        };

        SailingArea ocean05 = new()
        {
            AreaResRef = "ocean_005",

            MinX = AreaMinX,
            MaxX = AreaMaxX,

            MinY = AreaMinY,
            MaxY = AreaMaxY,

            SouthAreaResRef = "ship_ocean1",

SouthEntry = CreateLocation(
    "ocean_005",
    80.0f,
    0.0f),
        };
*/
        _sailingAreas[
            ocean01.AreaResRef] =
            ocean01;

/*
        _sailingAreas[
            ocean02.AreaResRef] =
            ocean02;

        _sailingAreas[
            ocean03.AreaResRef] =
            ocean03;

        _sailingAreas[
            ocean04.AreaResRef] =
            ocean04;

        _sailingAreas[
            ocean05.AreaResRef] =
            ocean05;
*/

        //Log.Info(
            //"Sailing areas registered: " +
            //"ship_ocean1, ocean_002, ocean_003, " +
            //"ocean_004, ocean_005.");
    }

    // -----------------------------------------------------------------
    // Location Helper
    // -----------------------------------------------------------------

    private static SailingLocation CreateLocation(
        string areaResRef,
        float x,
        float y,
        float z = 0.0f,
        float rotation = 0.0f)
    {
        return new SailingLocation
        {
            AreaResRef =
                areaResRef,

            X =
                x,

            Y =
                y,

            Z =
                z,

            Rotation =
                rotation
        };
    }

    // -----------------------------------------------------------------
    // Lookup
    // -----------------------------------------------------------------

    public SailingArea? GetArea(
        string areaResRef)
    {
        if (string.IsNullOrWhiteSpace(
                areaResRef))
        {
            return null;
        }

        return _sailingAreas.TryGetValue(
            areaResRef,
            out SailingArea? area)
            ? area
            : null;
    }

    public bool TryGetArea(
        string areaResRef,
        out SailingArea? area)
    {
        return _sailingAreas.TryGetValue(
            areaResRef,
            out area);
    }

    public bool ContainsArea(
        string areaResRef)
    {
        return !string.IsNullOrWhiteSpace(
                   areaResRef) &&
               _sailingAreas.ContainsKey(
                   areaResRef);
    }

    public IReadOnlyCollection<SailingArea>
        GetAreas()
    {
        return _sailingAreas.Values;
    }

    // -----------------------------------------------------------------
    // Neighbors
    // -----------------------------------------------------------------

    public IEnumerable<string> GetNeighbors(
        string areaResRef)
    {
        if (!_sailingAreas.TryGetValue(
                areaResRef,
                out SailingArea? area))
        {
            yield break;
        }

        if (!string.IsNullOrWhiteSpace(
                area.NorthAreaResRef))
        {
            yield return area.NorthAreaResRef;
        }

        if (!string.IsNullOrWhiteSpace(
                area.SouthAreaResRef))
        {
            yield return area.SouthAreaResRef;
        }

        if (!string.IsNullOrWhiteSpace(
                area.EastAreaResRef))
        {
            yield return area.EastAreaResRef;
        }

        if (!string.IsNullOrWhiteSpace(
                area.WestAreaResRef))
        {
            yield return area.WestAreaResRef;
        }
    }

    // -----------------------------------------------------------------
    // Connection Direction
    // -----------------------------------------------------------------

    public string GetConnectionDirection(
        string currentAreaResRef,
        string nextAreaResRef)
    {
        if (!_sailingAreas.TryGetValue(
                currentAreaResRef,
                out SailingArea? area))
        {
            return string.Empty;
        }

        if (string.Equals(
                area.NorthAreaResRef,
                nextAreaResRef,
                StringComparison.OrdinalIgnoreCase))
        {
            return "North";
        }

        if (string.Equals(
                area.SouthAreaResRef,
                nextAreaResRef,
                StringComparison.OrdinalIgnoreCase))
        {
            return "South";
        }

        if (string.Equals(
                area.EastAreaResRef,
                nextAreaResRef,
                StringComparison.OrdinalIgnoreCase))
        {
            return "East";
        }

        if (string.Equals(
                area.WestAreaResRef,
                nextAreaResRef,
                StringComparison.OrdinalIgnoreCase))
        {
            return "West";
        }

        return string.Empty;
    }

    // -----------------------------------------------------------------
    // Area Entry
    // -----------------------------------------------------------------

    public SailingLocation? GetEntryLocation(
        string areaResRef,
        string entryDirection)
    {
        if (!_sailingAreas.TryGetValue(
                areaResRef,
                out SailingArea? area))
        {
            return null;
        }

        return entryDirection switch
        {
            "North" =>
                area.NorthEntry,

            "South" =>
                area.SouthEntry,

            "East" =>
                area.EastEntry,

            "West" =>
                area.WestEntry,

            _ =>
                null
        };
    }
}
