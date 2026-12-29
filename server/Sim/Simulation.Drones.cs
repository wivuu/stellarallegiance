using StellarAllegiance.Shared;

namespace SimServer.Sim;

// The drones the commander buys besides miners and constructors (drones.yaml -> DroneDef): layers and carriers.
// They wait and build in the same per-base queue as constructor orders (ConstructorSlot, Product and DroneIndex), so
// queue limits, cancelling and the Build tab's roster are the constructor's. Unlike a constructor, which only a
// garrison launches, a drone can be bought at every base its hull can launch from.
public sealed partial class Simulation
{
    // (team, drone index, launch base). Drained under _qLock in DrainQueues.
    private readonly Queue<(byte Team, byte Drone, ulong LaunchBase)> _droneBuyQueue = new();

    // launchBaseId 0 = the first base the drone can launch from.
    public void EnqueueDroneBuy(byte team, byte droneIndex, ulong launchBaseId)
    {
        lock (_qLock)
            _droneBuyQueue.Enqueue((team, droneIndex, launchBaseId));
    }

    private void DrainDroneBuys()
    {
        while (_droneBuyQueue.Count > 0)
        {
            var (team, drone, launchBase) = _droneBuyQueue.Dequeue();
            TryBuyDrone(team, drone, launchBase);
        }
    }

    // Does some drone fly this hull? Then no pilot can launch it.
    public bool IsDroneClass(byte cls) => Content.Drones.Any(d => d.ClassId == cls);

    // The catalog entry of a carrier or layer order; null for a base or a miner.
    private DroneDef? DroneOf(ConstructorSlot slot) =>
        slot.Product >= BuildProduct.Carrier ? Content.Drones[slot.DroneIndex] : null;

    private void TryBuyDrone(byte team, byte droneIndex, ulong launchBaseId)
    {
        void Notice(string t) => Events.ConstructorNotices.Add((team, t));
        if (droneIndex >= Content.Drones.Count)
        {
            Notice("No such drone.");
            return;
        }
        var drone = Content.Drones[droneIndex];
        if (!ConstructorsEnabled)
        {
            Notice("Construction is disabled on this server.");
            return;
        }
        if (Phase != PhaseActive)
        {
            Notice("Drones can only be bought during a match.");
            return;
        }
        if (!World.TeamStates.TryGetValue(team, out var ts))
            return;
        if (!AvailableTo(ts, drone.RequiredCaps, drone.RequiredTechIdx, drone.ObsoletedByTechIdx))
        {
            Notice($"{drone.Name} is locked for your team.");
            return;
        }
        if (ts.Credits < drone.Price)
        {
            Notice($"Not enough credits for a {drone.Name} ({drone.Price}).");
            return;
        }
        if (!TryResolveLaunchSite(team, drone.ClassId, launchBaseId, out var site) || site is not World.BaseSite at)
        {
            Notice($"A {drone.Name} can't launch from there.");
            return;
        }
        if (BuildPipelineCountForBase(at.Id) >= World.Build.QueueLimit)
        {
            Notice($"This base's build queue is full ({World.Build.QueueLimit}).");
            return;
        }
        ts.Credits -= drone.Price;
        Events.TeamStateChanged = true;
        _constructors.Add(
            new ConstructorSlot
            {
                ConstructorId = _nextConstructorId++,
                Team = team,
                Product = drone.Product,
                DroneIndex = droneIndex,
                LaunchBaseId = at.Id,
                State = ConstructorState.Queued,
                ProductionTicks = SecondsToTicks(drone.BuildTimeSeconds),
            }
        );
        Events.ConstructorChanged = true;
        Notice($"{drone.Name} ordered.");
    }

    // Its build time is over: put it into space. The slot stays Producing until the drone's own code moves it on.
    private void LaunchDrone(ConstructorSlot slot, DroneDef drone, uint tick)
    {
        switch (drone.Product)
        {
            case BuildProduct.Carrier:
                SpawnCarrierDrone(slot, tick);
                break;
            case BuildProduct.Layer:
                SpawnLayer(slot, drone, tick);
                break;
        }
    }

    // Written in Simulation.Carriers.cs; until then a carrier order never launches.
    partial void SpawnCarrierDrone(ConstructorSlot slot, uint tick);

    partial void SpawnLayer(ConstructorSlot slot, DroneDef drone, uint tick);
}
