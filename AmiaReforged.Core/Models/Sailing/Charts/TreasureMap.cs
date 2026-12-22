using System.Globalization;

namespace AmiaReforged.Core.Models.Sailing;

/// <summary>What happens when a ship stops at a learned map's spot.</summary>
public enum TreasureMapKind { Dock, Fishing, Treasure, Monster }

/// <summary>One learned map. The whole map is saved, so the mark outlives the item it was read from.</summary>
public sealed record TreasureMap
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string AreaResRef { get; init; }
    public float X { get; init; }
    public float Y { get; init; }
    public TreasureMapKind Kind { get; init; }
    public float Radius { get; init; } = TreasureMapRules.DefaultRadius;
    /// <summary>Dock: tag of the waypoint players land at.</summary>
    public string? Landing { get; init; }
    /// <summary>Dock: tag of the shipyard placeable at the landing (ship storage and retrieval).</summary>
    public string? Shipyard { get; init; }
    /// <summary>Monster: creature resref and how many.</summary>
    public string? Monster { get; init; }
    public int Count { get; init; } = 1;
    /// <summary>Fishing: bonus to the fishing odds at this spot (used once fishing is built).</summary>
    public int Bonus { get; init; }
}

/// <summary>One character's learned maps and one-time claims, saved as one file.</summary>
public sealed class TreasureMapBook
{
    public string CharacterKey { get; set; } = "";
    public List<TreasureMap> Maps { get; set; } = [];
    public List<string> Claimed { get; set; } = [];
}

/// <summary>Reads a map from the item's local variables. Pure, so it is fully testable.</summary>
public static class TreasureMapRules
{
    public const string ItemTag = "SAILING_TMAP";
    public const float DefaultRadius = 8f, MaxRadius = 40f, WorldSize = 640f;
    public const int MaxCount = 8, MaxBonus = 100, MaxText = 64;

    public static bool TryParse(Func<string, string?> value, out TreasureMap? map, out string error)
    {
        map = null;
        string? Text(string key) => value(key) is { } v && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
        bool Number(string key, out float result) =>
            float.TryParse(Text(key), NumberStyles.Float, CultureInfo.InvariantCulture, out result);
        int Whole(string key, int fallback) =>
            Text(key) is { } t && float.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out float f) ? (int)f : fallback;

        if (Text("TMAP_ID") is not { } id) { error = "TMAP_ID is missing."; return false; }
        if (Text("TMAP_AREA") is not { } area) { error = "TMAP_AREA is missing."; return false; }
        if (!Number("TMAP_X", out float x) || !Number("TMAP_Y", out float y)) { error = "TMAP_X or TMAP_Y is missing or not a number."; return false; }
        TreasureMapKind? kind = Text("TMAP_KIND")?.ToLowerInvariant() switch
        {
            "dock" => TreasureMapKind.Dock, "fishing" => TreasureMapKind.Fishing,
            "treasure" => TreasureMapKind.Treasure, "monster" => TreasureMapKind.Monster, _ => null
        };
        if (kind == null) { error = "TMAP_KIND must be dock, fishing, treasure or monster."; return false; }
        float radius = Number("TMAP_RADIUS", out float r) ? r : DefaultRadius;
        map = new TreasureMap
        {
            Id = id, Name = Text("TMAP_NAME") ?? id, AreaResRef = area, X = x, Y = y, Kind = kind.Value, Radius = radius,
            Landing = Text("TMAP_LANDING"), Shipyard = Text("TMAP_SHIPYARD"), Monster = Text("TMAP_MONSTER"), Count = Whole("TMAP_COUNT", 1), Bonus = Whole("TMAP_BONUS", 0)
        };
        if (Problem(map) is { } problem) { map = null; error = problem; return false; }
        error = "";
        return true;
    }

    public static bool IsValid(TreasureMap map) => Problem(map) == null;

    /// <summary>Why a map cannot be used, or null. Also checked on maps loaded from disk.</summary>
    public static string? Problem(TreasureMap map)
    {
        if (string.IsNullOrWhiteSpace(map.Id) || map.Id.Length > MaxText) return "TMAP_ID is missing or too long.";
        if (string.IsNullOrWhiteSpace(map.Name) || map.Name.Length > MaxText) return "TMAP_NAME is too long.";
        if (string.IsNullOrWhiteSpace(map.AreaResRef)) return "TMAP_AREA is missing.";
        if (!float.IsFinite(map.X) || !float.IsFinite(map.Y) || map.X < 0 || map.Y < 0 || map.X > WorldSize || map.Y > WorldSize)
            return "TMAP_X and TMAP_Y must be inside the sea area (0 to 640).";
        if (!float.IsFinite(map.Radius) || map.Radius <= 0 || map.Radius > MaxRadius) return "TMAP_RADIUS must be above 0 and at most 40.";
        if (!Enum.IsDefined(map.Kind)) return "TMAP_KIND is unknown.";
        if (map.Kind == TreasureMapKind.Dock && string.IsNullOrWhiteSpace(map.Landing)) return "A dock map needs TMAP_LANDING (a waypoint tag).";
        if (map.Kind == TreasureMapKind.Dock && string.IsNullOrWhiteSpace(map.Shipyard)) return "A dock map needs TMAP_SHIPYARD (a shipyard placeable tag).";
        if (map.Kind == TreasureMapKind.Monster && string.IsNullOrWhiteSpace(map.Monster)) return "A monster map needs TMAP_MONSTER (a creature resref).";
        if (map.Count < 1 || map.Count > MaxCount) return "TMAP_COUNT must be 1 to 8.";
        if (map.Bonus < 0 || map.Bonus > MaxBonus) return "TMAP_BONUS must be 0 to 100.";
        return null;
    }
}
