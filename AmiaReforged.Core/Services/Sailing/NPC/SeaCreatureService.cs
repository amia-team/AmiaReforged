using AmiaReforged.Core.Models.Sailing;
using Anvil.Services;
using NLog;

namespace AmiaReforged.Core.Services.Sailing;

/// <summary>The one table for sea creature raids. Retune here only.</summary>
public static class SeaCreatureOdds
{
    /// <summary>On average one raid every 20 minutes in open ocean.</summary>
    public static readonly TimeSpan OpenOceanAverage = TimeSpan.FromMinutes(20);
    /// <summary>A rod cast or the nets out draws creatures in: twice as often.</summary>
    public const double FishingMultiplier = 2;

    /// <summary>Chance per fleet tick (one second). None in the shallows for now.</summary>
    public static double ChancePerSecond(FishingWater water, bool fishing) =>
        water == FishingWater.Shallows ? 0 : 1 / OpenOceanAverage.TotalSeconds * (fishing ? FishingMultiplier : 1);
}

/// <summary>
/// While a player ship is out in open ocean with someone aboard, sea creatures may climb onto its deck
/// (a DeckRaidService raid). Never in the shallows, at a port, while docking, or during a raid's cooldown.
/// </summary>
[ServiceBinding(typeof(SeaCreatureService))]
public sealed class SeaCreatureService(DeckRaidService raids, FishingService fishing, PhysicalShipService physical, IslandService islands)
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    public static bool Eligible(ShipState ship, bool someoneAboard, bool atPort) =>
        ship.ShipType == ShipType.Player && ship.IsActiveWorld && !ship.IsDisabled && someoneAboard && !atPort &&
        string.Equals(ship.AreaResRef, NauticalChartGeometry.OceanArea, StringComparison.OrdinalIgnoreCase);

    /// <summary>Once per fleet tick, on the main thread.</summary>
    public void Tick(IReadOnlyCollection<ShipState> fleet)
    {
        foreach (ShipState ship in fleet)
        {
            try
            {
                if (!Eligible(ship, physical.GetPlayersAboard(ship.ShipName).Count > 0, AtPort(ship)) || !raids.CanStart(ship)) continue;
                bool fishingNow = fishing.NetsOut(ship) || fishing.State.RodOut(ship);
                double chance = SeaCreatureOdds.ChancePerSecond(FishingOdds.Water(ship.AreaResRef, ship.X, ship.Y), fishingNow);
                if (chance > 0 && Random.Shared.NextDouble() < chance) raids.StartCreatureRaid(ship);
            }
            catch (Exception ex) { Log.Error(ex, "Sea creature check failed for {0}.", ship.ShipId); }
        }
    }

    private bool AtPort(ShipState ship) => islands.GetIslands().Any(i =>
        string.Equals(i.OceanArea, ship.AreaResRef, StringComparison.OrdinalIgnoreCase) &&
        MathF.Sqrt(MathF.Pow(ship.X - i.OceanX, 2) + MathF.Pow(ship.Y - i.OceanY, 2)) <= i.DockRadius);
}
