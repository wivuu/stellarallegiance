using StellarAllegiance.Shared;
using static StellarAllegiance.Shared.Vec3;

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
        if (!InPlay(team))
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

    // ---- Layers: a drone that sets down one minefield or tower where it is ordered, and is used up by it ----

    private void SpawnLayer(ConstructorSlot slot, DroneDef drone, uint tick)
    {
        if (!TryResolveLaunchSite(slot.Team, drone.ClassId, slot.LaunchBaseId, out var at))
            return; // no base it can launch from right now: it tries again on the next brain tick
        LaunchSlotShip(slot, drone.ClassId, at, tick);
        slot.LaunchBaseId = at?.Id ?? slot.LaunchBaseId; // it waits near this one
        slot.State = ConstructorState.Idle;
        Events.ConstructorChanged = true;
        Events.ConstructorNotices.Add((slot.Team, $"{drone.Name} launched: order it to a point or a gate."));
        Speak(slot.Team, SpokenLine.LayerWantsPlace, (byte)WeaponDefs[drone.WeaponId].Kind);
    }

    // An order to a layer. A point is where it lays; a sector is only a place to go and wait. Returns what its
    // commander is told.
    private string ApplyLayerOrder(ConstructorSlot slot, DroneDef drone, byte targetKind, uint sector, Vec3 pos)
    {
        if (targetKind is not (OrderTargetPoint or OrderTargetSector))
            return $"A {drone.Name} takes orders to a point, a gate or a sector only.";
        if (!SectorKnown(sector))
            return "No such sector.";
        bool lay = targetKind == OrderTargetPoint;
        slot.MoveSector = sector;
        slot.MovePos = lay ? LayingSpot(slot, WeaponDefs[drone.WeaponId], sector, pos) : default;
        slot.MoveFromEntry = !lay;
        slot.LayThere = lay;
        slot.State = ConstructorState.MoveTo;
        Events.ConstructorChanged = true;
        return $"{drone.Name} {(lay ? "will lay its load" : "is moving to and will wait")} in {World.SectorName(sector)}.";
    }

    // A tower covers a gate from this share of its gun's reach away.
    private const float TowerGateReach = 0.8f;

    // Where a load ordered to `pos` goes. Ordered onto a gate, a minefield lies in front of the mouth, its edge at the
    // gate, and a tower stands off to one side of the way out, as in Allegiance. Then clear of rocks and bases, which
    // the drone could not fly into.
    private Vec3 LayingSpot(ConstructorSlot slot, WeaponDef load, uint sector, Vec3 pos)
    {
        foreach (var g in World.Alephs)
        {
            if (g.SectorId != sector || (g.Pos - pos).LengthSquared() > AlephShape.OuterRadius * AlephShape.OuterRadius)
                continue;
            Vec3 axis = NormalizeOr(g.Pos * -1f, new Vec3(0f, 1f, 0f)); // the mouth faces the sector's centre
            if (load.Kind == WeaponKind.Mine)
                pos = g.Pos + axis * load.MineCloudRadius;
            else
            {
                // 45 to 90 degrees off the axis, any way round.
                float tilt = MathF.PI * (0.25f + 0.25f * Roll(1));
                float around = 2f * MathF.PI * Roll(2);
                Vec3 side = NormalizeOr(
                    Cross(axis, MathF.Abs(axis.Y) < 0.9f ? new Vec3(0f, 1f, 0f) : new Vec3(1f, 0f, 0f)),
                    axis
                );
                Vec3 off = side * MathF.Cos(around) + Cross(axis, side) * MathF.Sin(around);
                float reach = load.IsArmedProbe() ? load.Reach() : load.ProbeSightRadius;
                pos = g.Pos + (axis * MathF.Cos(tilt) + off * MathF.Sin(tilt)) * (reach * TowerGateReach);
            }
            break;
        }
        return ClearOfObstacles(sector, pos, World.ShipRadius * 2f + load.HitRadius);

        float Roll(uint salt) => MinefieldLayout.Hash01(slot.ConstructorId * 4 + salt, World.Seed);
    }

    // `pos`, moved out of any rock or base that is closer to it than `clearance`.
    private Vec3 ClearOfObstacles(uint sector, Vec3 pos, float clearance)
    {
        // Leaving one rock can end in the next, so it takes a few rounds.
        for (int round = 0; round < 8; round++)
        {
            Vec3 before = pos;
            foreach (var r in World.Asteroids)
                if (r.SectorId == sector)
                    PushOut(r.Pos, World.RockCurrentRadius(r.Id));
            for (int i = 0; i < World.Bases.Count; i++)
                if (World.Bases[i].SectorId == sector && World.BaseHealth[i] > 0f)
                    PushOut(World.Bases[i].Pos, World.BaseReachOf(World.Bases[i].BaseTypeId));
            if ((pos - before).LengthSquared() == 0f)
                break;
        }
        return pos;

        void PushOut(Vec3 center, float radius)
        {
            Vec3 from = pos - center;
            float need = radius + clearance;
            if (from.LengthSquared() < need * need)
                pos = center + NormalizeOr(from, new Vec3(0f, 1f, 0f)) * (need + 1f);
        }
    }

    // Lay the load once the drone is there. It goes exactly where it was ordered, and the drone is gone.
    private void TryLay(ConstructorSlot slot, ShipSim s, uint tick)
    {
        // ConstructorExecute stops it ShipRadius + 6 short, and the autopilot brakes a margin before that.
        float near = World.ShipRadius + 6f + ApBrakeMargin + 5f;
        if (s.SectorId != slot.MoveSector || (s.State.Pos - slot.MovePos).LengthSquared() > near * near)
            return;
        var drone = Content.Drones[slot.DroneIndex];
        var load = WeaponDefs[drone.WeaponId];
        // Nobody is credited with what it kills: no pilot laid it.
        if (load.Kind == WeaponKind.Mine)
            PlaceMinefield(load, s.Team, s.SectorId, slot.MovePos, tick, -1, s.ShipId);
        else
            PlaceProbe(load, s.Team, s.SectorId, slot.MovePos, tick, -1, 0);
        Events.ConstructorNotices.Add((s.Team, $"{load.Name} in place in {World.SectorName(s.SectorId)}."));
        if (load.Kind == WeaponKind.Mine)
            Speak(s.Team, SpokenLine.MinefieldLaid);
        RetireConstructor(slot);
    }
}
