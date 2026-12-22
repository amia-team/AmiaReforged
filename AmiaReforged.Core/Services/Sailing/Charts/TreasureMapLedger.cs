using AmiaReforged.Core.Models.Sailing;

namespace AmiaReforged.Core.Services.Sailing;

public enum TreasureMapLearn { Learned, Known }

/// <summary>A ship stopped at a learned map's spot. Characters: everyone aboard at that moment.</summary>
public sealed record TreasureMapArrival(ShipState Ship, TreasureMap Map, IReadOnlyList<string> Characters);

/// <summary>
/// Learned maps per character, one-time claims, and arrivals. Pure (no game objects), so it is fully testable;
/// TreasureMapService feeds it characters aboard and acts on what it returns.
/// </summary>
public sealed class TreasureMapLedger
{
    public const string DockIdPrefix = "tmap:";
    private readonly Dictionary<string, TreasureMapBook> _books = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (float X, float Y)> _last = new(StringComparer.Ordinal);
    private readonly HashSet<string> _stopped = new(StringComparer.Ordinal);
    private readonly HashSet<string> _inside = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dirty = new(StringComparer.Ordinal);
    // Characters aboard each stopped ship at the last tick, so dock checks never touch game objects.
    private readonly Dictionary<string, IReadOnlyList<string>> _crew = new(StringComparer.Ordinal);

    public TreasureMapBook Book(string character)
    {
        if (!_books.TryGetValue(character, out var book)) _books[character] = book = new TreasureMapBook { CharacterKey = character };
        return book;
    }

    public TreasureMapLearn Learn(string character, TreasureMap map)
    {
        var book = Book(character);
        if (book.Maps.Any(m => string.Equals(m.Id, map.Id, StringComparison.Ordinal))) return TreasureMapLearn.Known;
        book.Maps.Add(map);
        _dirty.Add(character);
        return TreasureMapLearn.Learned;
    }

    public bool Knows(string character, string id) =>
        _books.TryGetValue(character, out var book) && book.Maps.Any(m => string.Equals(m.Id, id, StringComparison.Ordinal));

    public bool IsClaimed(string character, string id) =>
        _books.TryGetValue(character, out var book) && book.Claimed.Contains(id, StringComparer.Ordinal);

    private void Claim(string character, string id)
    {
        var book = Book(character);
        if (book.Claimed.Contains(id, StringComparer.Ordinal)) return;
        book.Claimed.Add(id);
        _dirty.Add(character);
    }

    /// <summary>Adds a saved book to what was learned this session (nothing learned before the load is lost).
    /// Invalid saved maps are skipped. True when the result differs from the saved book.</summary>
    public bool Merge(TreasureMapBook saved)
    {
        var book = Book(saved.CharacterKey);
        var learned = book.Maps.ToList(); var claimed = book.Claimed.ToList();
        book.Maps = (saved.Maps ?? []).Where(m => m != null && TreasureMapRules.IsValid(m)).DistinctBy(m => m.Id, StringComparer.Ordinal).ToList();
        book.Claimed = (saved.Claimed ?? []).Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.Ordinal).ToList();
        bool changed = false;
        foreach (var map in learned)
            if (!book.Maps.Any(m => string.Equals(m.Id, map.Id, StringComparison.Ordinal))) { book.Maps.Add(map); changed = true; }
        foreach (var id in claimed)
            if (!book.Claimed.Contains(id, StringComparer.Ordinal)) { book.Claimed.Add(id); changed = true; }
        if (changed) _dirty.Add(saved.CharacterKey);
        return changed;
    }

    /// <summary>Characters whose book changed since the last call.</summary>
    public string[] TakeDirty()
    {
        var dirty = _dirty.ToArray();
        _dirty.Clear();
        return dirty;
    }

    /// <summary>Every map known by any of these characters in one area, once each.</summary>
    public IReadOnlyList<TreasureMap> Known(IEnumerable<string> characters, string area) =>
        characters.Distinct(StringComparer.Ordinal)
            .SelectMany(c => _books.TryGetValue(c, out var book) ? book.Maps : [])
            .Where(m => string.Equals(m.AreaResRef, area, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(m => m.Id, StringComparer.Ordinal).OrderBy(m => m.Id, StringComparer.Ordinal).ToArray();

    /// <summary>Chart marks for everyone aboard. Grey (claimed) when the viewer has claimed it.</summary>
    public IReadOnlyList<ChartFeature> Marks(IEnumerable<string> characters, string? viewer, string area) =>
        Known(characters, area).Select(m => new ChartFeature($"tmap:{m.Id}", m.Name, m.X, m.Y, "", 12, 12, false)
            { Mark = true, Claimed = viewer != null && IsClaimed(viewer, m.Id) }).ToArray();

    /// <summary>True when the ship's sea position did not change on the last fleet tick.</summary>
    public bool IsStopped(ShipState ship) => _stopped.Contains(ship.ShipId);

    private static bool Inside(ShipState ship, TreasureMap map) =>
        string.Equals(ship.AreaResRef, map.AreaResRef, StringComparison.OrdinalIgnoreCase) &&
        (ship.X - map.X) * (ship.X - map.X) + (ship.Y - map.Y) * (ship.Y - map.Y) <= map.Radius * map.Radius;

    /// <summary>
    /// Once per fleet tick. A ship arrives when it is stopped inside a map's radius and someone aboard knows the map;
    /// each stop arrives once. Monster: only while someone aboard has not claimed it, and then everyone aboard claims it.
    /// Treasure: shown on the chart but no arrival yet.
    /// </summary>
    public IReadOnlyList<TreasureMapArrival> Update(IEnumerable<ShipState> fleet, Func<ShipState, IReadOnlyList<string>> aboard)
    {
        var arrivals = new List<TreasureMapArrival>();
        var seenShips = new HashSet<string>(StringComparer.Ordinal);
        foreach (ShipState ship in fleet)
        {
            if (string.IsNullOrWhiteSpace(ship.ShipId) || !seenShips.Add(ship.ShipId)) continue;
            bool seen = _last.TryGetValue(ship.ShipId, out var last);
            _last[ship.ShipId] = (ship.X, ship.Y);
            bool stopped = seen && ship.IsActiveWorld && ship.ShipType == ShipType.Player && ship.X == last.X && ship.Y == last.Y;
            if (stopped) _stopped.Add(ship.ShipId); else _stopped.Remove(ship.ShipId);
            var characters = stopped ? aboard(ship) : [];
            if (characters.Count > 0) _crew[ship.ShipId] = characters; else _crew.Remove(ship.ShipId);
            var here = characters.Count == 0 ? [] : Known(characters, ship.AreaResRef).Where(m => Inside(ship, m)).ToArray();
            string prefix = ship.ShipId + "|";
            _inside.RemoveWhere(k => k.StartsWith(prefix, StringComparison.Ordinal) && here.All(m => prefix + m.Id != k));
            foreach (var map in here)
            {
                if (!_inside.Add(prefix + map.Id) || map.Kind == TreasureMapKind.Treasure) continue;
                if (map.Kind == TreasureMapKind.Monster)
                {
                    if (characters.All(c => IsClaimed(c, map.Id))) continue;
                    foreach (string character in characters) Claim(character, map.Id);
                }
                arrivals.Add(new(ship, map, characters));
            }
        }
        return arrivals;
    }

    /// <summary>Fishing bonus at the ship's position: the best TMAP_BONUS of the fishing spots someone aboard knows
    /// and the ship is inside (any speed). 0 elsewhere.</summary>
    public int FishingBonus(ShipState ship, IReadOnlyList<string> characters) =>
        characters.Count == 0 ? 0 : Known(characters, ship.AreaResRef)
            .Where(m => m.Kind == TreasureMapKind.Fishing && Inside(ship, m)).Select(m => m.Bonus).DefaultIfEmpty(0).Max();

    /// <summary>May this ship use a treasure map dock: stopped, with someone aboard (at the last tick) who knows the map.</summary>
    public bool CanUseDock(ShipState ship, string mapId) =>
        IsStopped(ship) && _crew.TryGetValue(ship.ShipId, out var crew) && crew.Any(c => Knows(c, mapId));

    /// <summary>The port a dock map adds: storage and retrieval at TMAP_SHIPYARD, landing at the TMAP_LANDING waypoint.</summary>
    public static IslandLocation DockFor(TreasureMap map, (string Area, float X, float Y, float Z) landing) => new()
    {
        Id = DockIdPrefix + map.Id, Name = map.Name, OceanArea = map.AreaResRef, OceanX = map.X, OceanY = map.Y,
        DockRadius = map.Radius, LandingArea = landing.Area, LandingX = landing.X, LandingY = landing.Y, LandingZ = landing.Z,
        ShipyardTag = map.Shipyard, RequiresMap = map.Id
    };

    /// <summary>A saved dock entry that can be registered as a port.</summary>
    public static bool ValidDock(IslandLocation dock) =>
        dock.Id.StartsWith(DockIdPrefix, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(dock.RequiresMap) &&
        dock.Id == DockIdPrefix + dock.RequiresMap && !string.IsNullOrWhiteSpace(dock.ShipyardTag) &&
        !string.IsNullOrWhiteSpace(dock.OceanArea) && !string.IsNullOrWhiteSpace(dock.LandingArea) &&
        float.IsFinite(dock.OceanX) && float.IsFinite(dock.OceanY) && float.IsFinite(dock.DockRadius) && dock.DockRadius > 0 &&
        float.IsFinite(dock.LandingX) && float.IsFinite(dock.LandingY) && float.IsFinite(dock.LandingZ);

    /// <summary>(Disembark-only docks, replaced by DockFor ports with storage; kept for reference.)
    /// Learned dock maps as landing spots for this ship: only while it is stopped and someone aboard knows them.
    /// landing resolves a waypoint tag to its area and position, or null when it is missing.</summary>
    public IReadOnlyList<IslandLocation> Docks(ShipState ship, IReadOnlyList<string> characters,
        Func<string, (string Area, float X, float Y, float Z)?> landing)
    {
        if (!IsStopped(ship) || characters.Count == 0) return [];
        var docks = new List<IslandLocation>();
        foreach (var map in Known(characters, ship.AreaResRef).Where(m => m.Kind == TreasureMapKind.Dock))
            if (landing(map.Landing!) is { } spot)
                docks.Add(new IslandLocation
                {
                    Id = DockIdPrefix + map.Id, Name = map.Name, OceanArea = map.AreaResRef, OceanX = map.X, OceanY = map.Y,
                    DockRadius = map.Radius, LandingArea = spot.Area, LandingX = spot.X, LandingY = spot.Y, LandingZ = spot.Z
                });
        return docks;
    }
}
