using System.Text.Json;
using AmiaReforged.Core.Models.Sailing;
using Anvil.Services;
namespace AmiaReforged.Core.Services.Sailing;

public sealed class RentalVesselOption
{
    public string ShipId { get; set; } = "southport-rental-cutter-01";
    public string ShipName { get; set; } = "Southport Cutter 01";
    public string VesselClass { get; set; } = "Cutter";
    public string PortId { get; set; } = "southport";
    public int Fee { get; set; } = 100;
    public int Deposit { get; set; } = 200;
    public int DamageRate { get; set; } = 2;
    public int MaximumHull { get; set; } = 75;
    public int CargoCapacity { get; set; } = 60;
    // These are operator-supplied mappings, not invented module resources.
    public string DeckAreaResRef { get; set; } = "";
    public string CabinAreaResRef { get; set; } = ""; // A cutter may have only a deck.
    public string HelmTag { get; set; } = "";
    public string ExitTag { get; set; } = "";
    public string PlaceableTag { get; set; } = "";
    public string SpritePrefix { get; set; } = "sloop";
    // The exit tag is optional now: ships are no longer left through an exit placeable.
    // public bool IsConfigured => new[] { DeckAreaResRef, HelmTag, ExitTag, PlaceableTag }.All(s => !string.IsNullOrWhiteSpace(s));
    public bool IsConfigured => new[] { DeckAreaResRef, HelmTag, PlaceableTag }.All(s => !string.IsNullOrWhiteSpace(s));
}
[ServiceBinding(typeof(MaritimeOptions))]
public sealed class MaritimeOptions
{
    public HostileBoardingOptions HostileBoarding { get; set; } = new();
    // Rentals used to be off unless the variable said "true". They are now on unless it says "false".
    // public bool RentalsEnabled { get; set; } = Environment.GetEnvironmentVariable("AMIA_SAILING_RENTALS_ENABLED") == "true";
    public bool RentalsEnabled { get; set; } = Environment.GetEnvironmentVariable("AMIA_SAILING_RENTALS_ENABLED") != "false";
    public List<RentalVesselOption> RentalVessels { get; set; } = CutterRentalFleet.DefaultSlots();
    public int MarketAdjustmentSeconds { get; set; } = 300;
    public int MaximumQuantity { get; set; } = 1000;
    public float PartyBoardingRadius { get; set; } = 12;
    public int PartyConfirmationSeconds { get; set; } = 60;
    public int MerchantGoldLimit { get; set; } = 100000;
    public int MerchantPurchaseQuantity { get; set; } = 10;
    // How long unsold cargo on a shared ship stays reserved for the player who bought it.
    public int CargoClaimHours { get; set; } = 24;
    public int MerchantWorkingGold { get; set; } = 25000;
    public List<MaritimeMarket> Markets { get; set; } = Defaults();

    public MaritimeOptions()
    {
        string? path = Environment.GetEnvironmentVariable("AMIA_SAILING_MARITIME_CONFIG");
        if (!string.IsNullOrWhiteSpace(path))
        {
            // Deserialize DTO properties without invoking this service constructor recursively.
            using JsonDocument json = JsonDocument.Parse(File.ReadAllText(path));
            var settings = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            foreach (var property in GetType().GetProperties().Where(p => p.CanWrite))
                if (json.RootElement.EnumerateObject().FirstOrDefault(p => p.Name.Equals(property.Name, StringComparison.OrdinalIgnoreCase)) is var entry && entry.Value.ValueKind != JsonValueKind.Undefined)
                    property.SetValue(this, JsonSerializer.Deserialize(entry.Value.GetRawText(), property.PropertyType, settings));
        }
        // A config file written before the area rename still names the old cutter decks.
        foreach (var vessel in RentalVessels?.Where(v => v != null) ?? [])
        {
            vessel.DeckAreaResRef = SailingAreaService.CurrentName(vessel.DeckAreaResRef) ?? "";
            vessel.CabinAreaResRef = SailingAreaService.CurrentName(vessel.CabinAreaResRef) ?? "";
        }
        // Retire the proof-of-concept offer without discarding its persisted agreements/deposits.
        if (RentalVessels != null && RentalVessels.Any(v => v != null && v.ShipId == "Sea Sprite"))
        {
            RentalVessels.RemoveAll(v => v != null && v.ShipId == "Sea Sprite");
            if (RentalVessels.Count == 0) RentalVessels = CutterRentalFleet.DefaultSlots();
            NLog.LogManager.GetCurrentClassLogger().Warn("Sea Sprite rental offer retired. Configure isolated cutter decks; existing voyage agreements remain returnable.");
        }
        Validate();
    }
    public void Validate()
    {
        if (HostileBoarding == null) throw new ArgumentException("Missing hostile boarding configuration.");
        HostileBoarding.Validate();
        if (!float.IsFinite(PartyBoardingRadius) || PartyBoardingRadius is < 1 or > 50 || PartyConfirmationSeconds is < 15 or > 180 ||
            MarketAdjustmentSeconds < 60 || MaximumQuantity is < 1 or > 10000 || MerchantGoldLimit < 1 || MerchantWorkingGold < 0 || CargoClaimHours is < 0 or > 8760 ||
            MerchantPurchaseQuantity is < 1 or > 1000 || RentalVessels == null || Markets == null ||
            RentalVessels.Any(v => v == null) || RentalVessels.GroupBy(v => v.ShipId, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() != 1) ||
            RentalVessels.GroupBy(v => v.ShipName, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() != 1)) throw new ArgumentException("Invalid maritime configuration.");
        foreach (var vessel in RentalVessels)
            if (string.IsNullOrWhiteSpace(vessel.ShipId) || string.IsNullOrWhiteSpace(vessel.ShipName) || vessel.VesselClass != CutterRentalFleet.DefinitionId ||
                vessel.ShipId is "Sea Sprite" or "Black Pearl" or "Stormrunner" or "Golden Gull" or "Black Fang" || vessel.PortId != "southport" ||
                vessel.MaximumHull <= 0 || vessel.CargoCapacity <= 0 || string.IsNullOrWhiteSpace(vessel.SpritePrefix) ||
                vessel.Fee < 0 || vessel.Deposit < 0 || vessel.DamageRate < 0 || (long)vessel.Fee + vessel.Deposit > int.MaxValue)
                throw new ArgumentException("Invalid rental vessel terms.");
        CutterRentalFleet.ValidateIsolation(RentalVessels);
        MaritimeMarketEngine.Validate(new MaritimeEconomyState { Markets = Markets.ToDictionary(m => m.PortId, m => m) });
    }
    private static List<MaritimeMarket> Defaults()
    {
        // Tuned for about 400,000 gp an hour for one ship with a 50-unit hold sailing both cargoes at one
        // minute per leg. Income per ship falls gradually as more ships share the route. See SAILING_RULES.md.
        static MarketCommodity Good(string id, int price, int floor, int ceiling) => new()
        { Id = id, BasePrice = price, Floor = floor, Ceiling = ceiling, Spread = 10, Stock = 1500, TargetStock = 1500, MaximumStock = 3000,
            UnitsPerPriceStep = 30, PeriodSupply = 20, RecoveryPercent = 50 };
        // Fish: caught at sea (Fishing/FishingOdds.cs), sold here; the same price at every port, so buying them is never a
        // trade route. Each fish sold lowers the price 1 gp, recovering half the gap every adjustment period. Spread 40 keeps
        // the full-hold arbitrage rule (spread above 60 / (2 x units per step)).
        static MarketCommodity Fish(FishSpecies fish) => new()
        { Id = fish.Id, BasePrice = fish.Price, Floor = fish.Price / 2, Ceiling = fish.Price * 13 / 10, Spread = 40, Stock = 300, TargetStock = 300,
            MaximumStock = 1300, UnitsPerPriceStep = 1, PeriodSupply = 10, RecoveryPercent = 50 };
        // static MaritimeMarket Port(string id, string island, MarketCommodity grain, MarketCommodity timber) => new()
        // { PortId = id, IslandId = island, Treasury = 2000000, TargetTreasury = 2000000, MaximumTreasury = 10000000, TreasuryPerPeriod = 60000,
        //     Goods = new() { ["grain"] = grain, ["timber"] = timber } };
        static MaritimeMarket Port(string id, string island, MarketCommodity grain, MarketCommodity timber)
        {
            var market = new MaritimeMarket { PortId = id, IslandId = island, Treasury = 2000000, TargetTreasury = 2000000, MaximumTreasury = 10000000,
                TreasuryPerPeriod = 60000, Goods = new() { ["grain"] = grain, ["timber"] = timber } };
            foreach (var fish in FishingOdds.Species) market.Goods[fish.Id] = Fish(fish);
            return market;
        }
        return [Port("southport", "southport", Good("grain", 90, 30, 250), Good("timber", 260, 100, 400)),
            Port("driftwood", "driftwood_isle", Good("grain", 250, 100, 400), Good("timber", 100, 30, 250))];
    }
}
