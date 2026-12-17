using AmiaReforged.Core.Models.Sailing;
using Anvil.Services;
using NLog;

namespace AmiaReforged.Core.Services.Sailing;

[ServiceBinding(typeof(ShipStorageService))]
public sealed class ShipStorageService
{
    private static readonly Logger Log =
        LogManager.GetCurrentClassLogger();

    /// <summary>
    /// Seeds a configured new ship at its port. An existing record, even an
    /// invalid one, must be restored or repaired rather than replaced by defaults.
    /// </summary>
    public bool InitializeDefaultStorage(ShipState ship, SavedShipState? saved, IslandLocation? port)
    {
        if (saved != null || port == null || !StoreShip(ship, port.Id)) return false;
        ship.AreaResRef = port.OceanArea;
        ship.X = port.OceanX;
        ship.Y = port.OceanY;
        ship.HelmsmanPCKey = null;
        ship.CanDock = false;
        ship.NearbyIslandId = null;
        return true;
    }

    /// <summary>Stores a restored ship at its own port, or Southport. Cargo, hull and rental are kept,
    /// and anyone who was aboard is put ashore there when they log in.</summary>
    public bool ReturnToPort(ShipState ship, IEnumerable<IslandLocation> ports)
    {
        string portId = ship.StoredPortId ?? ship.Rental?.PortId ?? ship.RentalPoolId ?? "southport";
        if (ports.FirstOrDefault(p => p.Id == portId) is not { } port) return false;
        ship.IsStored = false;
        return InitializeDefaultStorage(ship, null, port);
    }

    public bool StoreShip(
        ShipState ship,
        string portId)
    {
        if (ship == null)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(portId))
        {
            return false;
        }

        if (ship.IsStored)
        {
            //Log.Info(
                //$"Ship '{ship.ShipName}' is already stored " +
                //$"at '{ship.StoredPortId}'.");

            return false;
        }

        ship.IsStored = true;
        ship.StoredPortId = portId;

        ship.Underway = false;
        ship.IsNavigating = false;
        ship.DestinationAreaResRef = null;

        //Log.Info(
            //$"Ship '{ship.ShipName}' stored at port " +
            //$"'{portId}'.");

        return true;
    }

    public bool RetrieveShip(
        ShipState ship,
        string portId)
    {
        if (ship == null)
        {
            return false;
        }

        if (!ship.IsStored)
        {
            //Log.Info(
                //$"Ship '{ship.ShipName}' is not currently stored.");

            return false;
        }

        if (!string.Equals(
                ship.StoredPortId,
                portId,
                StringComparison.OrdinalIgnoreCase))
        {
            //Log.Info(
                //$"Ship '{ship.ShipName}' is stored at " +
                //$"'{ship.StoredPortId}', not '{portId}'.");

            return false;
        }

        ship.IsStored = false;
        ship.StoredPortId = null;

        //Log.Info(
            //$"Ship '{ship.ShipName}' retrieved from port " +
            //$"'{portId}'.");

        return true;
    }

public IEnumerable<ShipState> GetStoredShips(
    IEnumerable<ShipState> ships,
    string portId)
{
    if (string.IsNullOrWhiteSpace(portId))
    {
        return Enumerable.Empty<ShipState>();
    }

    return ships.Where(
        ship =>
            ship.IsStored && !ship.IsInitializing && !ship.IsDocking &&
            string.Equals(
                ship.StoredPortId,
                portId,
                StringComparison.OrdinalIgnoreCase));
}

public bool IsStored(
    ShipState ship)
{
    return ship.IsStored;
}

    public bool IsStoredAtPort(
        ShipState ship,
        string portId)
    {
        return ship.IsStored &&
               string.Equals(
                   ship.StoredPortId,
                   portId,
                   StringComparison.OrdinalIgnoreCase);
    }
}
