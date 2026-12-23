using AmiaReforged.Core.Models.Sailing;
using Anvil.Services;

namespace AmiaReforged.Core.Services.Sailing;

[ServiceBinding(typeof(OceanContactService))]
public sealed class OceanContactService
{
    public const float RevealRange = 40.0f;
    public const float DiscoveryRange = 30.0f;
    public const float SpawnRange = 15.0f;
    public const float AttackRange = 10.0f;
    public const float BoardRange = 5.0f;

    // Set to false to switch pirate encounters off. While off, the
    // configured pirate contact is not added and saved pirate ships are not restored;
    // their save files are left untouched. See SAILING_RULES.md.
    // public static readonly bool PirateEncountersEnabled = false;
    // Back on: pirates chase players and raid their decks (DeckRaidService).
    public static readonly bool PirateEncountersEnabled = true;

    private readonly List<OceanContact> contacts =
        PirateEncountersEnabled ? [CreateBlackFang()] : [];

    // The existing Black Fang definition. Its representation is
    // optional; the configured ocean/contact position already belongs to
    // the sailing world, so pirate combat also works with an abstract ship.
    public static OceanContact CreateBlackFang() => new()
    {
        Id="pirate_001",
        Name="Black Fang",
        Type=EncounterType.Pirate,
        // Open water in the middle of the map, far from Southport (90,100) and Driftwood (120,90).
        AreaResRef="ship_ocean1",
        X=320f,
        Y=320f,
        ShipTag="pirate_black_fang",
        ShipResRef="pirate_brig"
    };

    public static bool ShouldRestore(ShipState npc) =>
        (PirateEncountersEnabled || npc.ShipType != ShipType.Pirate) && !SailingAreaService.IsRetired(npc.AreaResRef);

    public IEnumerable<OceanContact> GetContacts(
        string areaResRef)
    {
        return contacts.Where(
            c => string.Equals(
                c.AreaResRef,
                areaResRef,
                StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    public void RegisterContact(OceanContact contact)
    {
        if (string.IsNullOrWhiteSpace(contact.Id) || string.IsNullOrWhiteSpace(contact.Name) ||
            string.IsNullOrWhiteSpace(contact.AreaResRef) || !Enum.IsDefined(contact.Type) ||
            !float.IsFinite(contact.X) || !float.IsFinite(contact.Y) || !float.IsFinite(contact.Z))
            throw new ArgumentException("Invalid ocean contact.", nameof(contact));
        if (contacts.Any(c => c.Id == contact.Id)) throw new ArgumentException("Ocean contact identity already registered.", nameof(contact));
        contacts.Add(contact);
    }

    public void ReconcileRestoredShips(IEnumerable<ShipState> ships)
    {
        HashSet<string> identities = ships.Select(ship => ship.ShipId).ToHashSet(StringComparer.Ordinal);
        foreach (OceanContact contact in contacts.Where(contact => identities.Contains(contact.Id)).ToArray())
        {
            contact.Spawned = contact.ConvertedToShip = true;
            contacts.Remove(contact);
        }
    }

    public IEnumerable<OceanContact> GetVisibleContacts(
        ShipState ship)
    {
        if (!ShipActionRules.IsActive(ship)) yield break;
        foreach (OceanContact contact
            in GetContacts(ship.AreaResRef).Where(c => c.Visible && !c.ConvertedToShip))
        {
            float dx = contact.X - ship.X;
            float dy = contact.Y - ship.Y;

            float distance =
                MathF.Sqrt(dx * dx + dy * dy);

            if (distance <= RevealRange)
            {
                yield return contact;
            }
        }
    }

public OceanContact? GetClosestContact(
    ShipState ship)
{
    return GetVisibleContacts(ship)
        .OrderBy(c =>
        {
            float dx = c.X - ship.X;
            float dy = c.Y - ship.Y;
            return dx * dx + dy * dy;
        })
        .FirstOrDefault();
}

public void RemoveContact(
    OceanContact contact)
{
    contacts.Remove(contact);
}


}
