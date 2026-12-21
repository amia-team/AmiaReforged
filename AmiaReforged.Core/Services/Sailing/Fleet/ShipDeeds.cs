using AmiaReforged.Core.Models.Sailing;
using Anvil.API;

namespace AmiaReforged.Core.Services.Sailing;

/// <summary>
/// Fixed deeds: a deeded ship can only be retrieved from port by a character carrying an item with its deed tag
/// (anywhere in the inventory, bags included). Everything else (boarding, anyone at the helm, crew, combat, docking,
/// cargo) is unchanged. Ships not listed here stay communal.
/// </summary>
public static class ShipDeeds
{
    private static readonly Dictionary<string, string> Tags = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Black Pearl"] = "SAILING_DEED_BLACK_PEARL",
        ["Stormrunner"] = "SAILING_DEED_STORMRUNNER"
    };

    public static string? TagFor(ShipState ship) => Tags.TryGetValue(ship.ShipName, out string? tag) ? tag : null;

    /// <summary>True when the ship needs no deed, or one of the carried item tags is its deed.</summary>
    public static bool Satisfied(ShipState ship, IEnumerable<string> carriedTags) =>
        TagFor(ship) is not { } tag || carriedTags.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase));

    public static bool Holds(NwPlayer player, ShipState ship) =>
        TagFor(ship) == null || player.LoginCreature is { IsValid: true } creature && Satisfied(ship, CarriedTags(creature.Inventory.Items));

    private static IEnumerable<string> CarriedTags(IEnumerable<NwItem> items)
    {
        foreach (NwItem item in items)
        {
            if (!item.IsValid) continue;
            yield return item.Tag;
            if (item.HasInventory)
                foreach (string inner in CarriedTags(item.Inventory.Items)) yield return inner;
        }
    }
}
