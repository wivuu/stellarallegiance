using StellarAllegiance.Shared;
using static StellarAllegiance.Shared.Vec3;

namespace SimServer.Sim;

// Carriers: ships other ships land on. A friendly light ship (HullRoles.LandsOnCarrier) that flies in through the
// bay door is repaired, refuelled and rearmed at once and for free, and flies on out of the bow. In Allegiance the
// ship is put on the carrier's launch slot and thrown out again; here it keeps its own flight, so its pilot's
// prediction has nothing to correct.
//
// The bay is only open while the carrier's shield is down. A drone carrier has no shield. The pilot of an Attack
// Carrier lowers it (MsgShieldSwitch) and raises it again, from nothing.
public sealed partial class Simulation
{
    private readonly Queue<(int ClientId, bool Down)> _shieldSwitchQueue = new();

    // MsgShieldSwitch from the socket threads.
    public void EnqueueShieldSwitch(int clientId, bool down)
    {
        lock (_qLock)
            _shieldSwitchQueue.Enqueue((clientId, down));
    }

    // Called from DrainQueues (already under _qLock, on the sim thread).
    private void DrainShieldSwitchQueue()
    {
        while (_shieldSwitchQueue.Count > 0)
        {
            var (cid, down) = _shieldSwitchQueue.Dequeue();
            if (_byClient.TryGetValue(cid, out var ship) && ship.Alive && BayOf(ship) is not null)
                ship.ShieldLowered = down;
        }
    }

    private ShipBay? BayOf(ShipSim s) => s.IsPod ? null : World.ShipHull(s.Class, false)?.Bay;

    // The collision parts this ship is made of right now: null = its one hull.
    private ConvexHull[]? OpenBayParts(ShipSim s) => s.BayOpen ? BayOf(s)?.Parts : null;

    // Before the ship-vs-ship pass: open and close the bays, then refit whoever crosses a door this tick.
    private void StepCarriers(uint tick)
    {
        RelaunchCarrierDrones(tick);
        foreach (var carrier in _order)
        {
            if (!carrier.Alive || BayOf(carrier) is not { } bay)
                continue;
            bool shieldUp = ShieldsEnabled && ShieldCapacityFor(carrier) > 0f && !carrier.ShieldLowered;
            // A shield can't go up through a friend in the bay: it waits until they are out.
            carrier.BayOpen = !shieldUp || (carrier.BayOpen && FriendInBay(carrier));
            if (!carrier.BayOpen)
                continue;
            carrier.Shield = 0f;
            foreach (var s in _order)
                if (CanLandOn(s, carrier))
                    StepLanding(s, carrier, bay);
        }
    }

    private bool CanLandOn(ShipSim s, ShipSim carrier) =>
        s != carrier
        && s.Alive
        && !s.IsPod
        && s.Team == carrier.Team
        && s.SectorId == carrier.SectorId
        && (HullDefFor(s).Roles & HullRoles.LandsOnCarrier) != 0;

    // One refit per visit: a ship that landed must leave the carrier behind before it can land on it again.
    private void StepLanding(ShipSim s, ShipSim carrier, ShipBay bay)
    {
        if (s.LandedOnShip == carrier.ShipId)
        {
            float clear = World.ShipHull(carrier.Class, false)!.Value.BoundingRadius + World.ShipRadius;
            if ((s.State.Pos - carrier.State.Pos).LengthSquared() > clear * clear)
                s.LandedOnShip = 0;
            return;
        }
        if (!bay.Crosses(s.State.Pos, s.State.Vel, carrier.State.Pos, carrier.State.Rot, carrier.State.Vel))
            return;
        s.LandedOnShip = carrier.ShipId;
        Refit(s);
        if (s.OwnerClientId >= 0)
            Events.CarrierLandings.Add((s.OwnerClientId, carrier.ShipId));
    }

    private bool FriendInBay(ShipSim carrier)
    {
        if (World.ShipHull(carrier.Class, false) is not World.ShipBody body)
            return false;
        foreach (var s in _order)
            if (
                s != carrier
                && s.Alive
                && s.Team == carrier.Team
                && s.SectorId == carrier.SectorId
                && Collide.SphereVsHull(
                    s.State.Pos,
                    World.ShipRadius,
                    body.Hull,
                    carrier.State.Pos,
                    carrier.State.Rot,
                    1f,
                    out _,
                    out _
                )
            )
                return true;
        return false;
    }

    // Everything a dock and a relaunch would give back, without leaving space: hull, shield, tank, energy, magazine,
    // missiles and the packs it launched with. What it picked up on the way stays, so a pack that no longer fits
    // beside a salvaged gun is left out. Missiles and probes with a price are not replaced: as in Allegiance a carrier only
    // restocks what is free.
    private void Refit(ShipSim s)
    {
        s.Health = HullFor(s);
        s.Shield = ShieldsEnabled && !s.BayOpen ? ShieldCapacityFor(s) : 0f;
        s.ReadyTicks = null; // what was still arming is ready too
        s.BoosterArmTick = 0;
        s.Stats = StatsFor(HullDefFor(s), s.AfterburnerPart, s.Team);
        s.State.Fuel = s.Stats.MaxFuel;
        s.FuelLoadEndTick = 0;
        if (MissileMountFor(s) is (_, WeaponDef { RoundPrice: 0 } rack))
            s.MissileAmmo = Math.Max(s.MissileAmmo, MagazineOf(s, rack));

        // The racks in the hold too; what was fired or dropped whole is gone.
        for (int i = 0; i < (s.Hold?.Count ?? 0); i++)
            if (s.Hold![i] is { Kind: ItemKind.Missiles } held && WeaponDefOrNull(held.ItemId) is { RoundPrice: 0 } spare)
                s.Hold[i] = held with { Count = Math.Max(held.Count, MagazineOf(s, spare)) };

        float capacity = HullDefFor(s).PayloadCapacity;
        foreach (var line in s.LaunchHold ?? DefaultCargoFor(s.Class))
        {
            if (RoundPrice(s.Team, ItemKind.Cargo, line.cargoId) > 0)
                continue;
            // One probe, one mine and one chaff bay: another line picked up on the way keeps it until it is spent.
            if (_dispenserByCargo.TryGetValue(line.cargoId, out var w))
            {
                if (w.Kind == WeaponKind.Probe && s.ProbeAmmo > 0 && s.ProbeCargoId != line.cargoId)
                    continue;
                if (w.Kind == WeaponKind.Mine && s.MineAmmo > 0 && s.MineCargoId != line.cargoId)
                    continue;
                if (w.Kind == WeaponKind.Chaff && s.ChaffAmmo > 0 && s.ChaffCargoId != line.cargoId)
                    continue;
            }
            var had = (s.ChaffAmmo, s.MineAmmo, s.ProbeAmmo, s.FuelPodAmmo, s.Pools.AmmoPacks);
            // The two reserves add up; the dispensers are set.
            if (_fuelPerCharge.ContainsKey(line.cargoId))
                s.FuelPodAmmo = 0;
            else if (_ammoCargoIds.Contains(line.cargoId))
                s.Pools.AmmoPacks = 0;
            SeedDispenserAmmo(s, [line]);
            s.ChaffAmmo = Math.Max(s.ChaffAmmo, had.ChaffAmmo);
            s.MineAmmo = Math.Max(s.MineAmmo, had.MineAmmo);
            s.ProbeAmmo = Math.Max(s.ProbeAmmo, had.ProbeAmmo);
            s.FuelPodAmmo = Math.Max(s.FuelPodAmmo, had.FuelPodAmmo);
            s.Pools.AmmoPacks = Math.Max(s.Pools.AmmoPacks, had.AmmoPacks);
            if (PayloadUsed(s) > capacity)
                (s.ChaffAmmo, s.MineAmmo, s.ProbeAmmo, s.FuelPodAmmo, s.Pools.AmmoPacks) = had;
        }
        Events.LoadoutsChanged = true; // the row names the probe and mine lines

        var stats = ResourceStatsFor(s);
        s.Pools = ShipResources.Full(in stats, s.Pools.AmmoPacks) with { Cloak = s.Pools.Cloak };
        s.AmmoLoadEndTick = 0;
    }

    // ---- The carrier drone ----
    // Bought in the Build tab (drones.yaml), flown by the server, and ordered on the F3 map: to a point, a sector, an
    // asteroid or a base, or to keep up with a friendly ship. It never moves on its own and never flees. Ordered to a
    // Shipyard of its team, it docks there and comes out repaired. It is a ConstructorSlot: Idle holds where it is,
    // MoveTo is on the errand below.

    private const ushort CarrierDockMask = 1 << (int)StationClassId.Shipyard; // no other base has a door it fits
    private const float CarrierFollowGap = 60f; // hull to hull, behind the ship it keeps up with
    private const float CarrierHoldRange = 200f; // off a base's hull: clear of its doors
    private const float CarrierArriveRange = 30f; // from a point: it is too slow a turner to hit one exactly
    private const float CarrierDockSeconds = 5f;

    private enum CarrierGoal : byte
    {
        Point, // the slot's MoveSector and MovePos
        Rock,
        Base,
        Ship,
    }

    private struct CarrierErrand
    {
        public CarrierGoal Goal;
        public ulong TargetId;
        public uint LaunchAtTick; // in a Shipyard's bay until then; 0 = in space
    }

    // The team's newest carrier drone: what an order launches and what a docked one comes back as.
    private DroneDef BestCarrierDrone(ConstructorSlot slot)
    {
        var bought = DroneOf(slot)!;
        if (World.TeamStates.TryGetValue(slot.Team, out var ts))
            for (int i = 0; i < Content.Drones.Count; i++)
            {
                var d = Content.Drones[i];
                if (
                    d.Product != BuildProduct.Carrier
                    || !AvailableTo(ts, d.RequiredCaps, d.RequiredTechIdx, d.ObsoletedByTechIdx)
                )
                    continue;
                slot.DroneIndex = (byte)i;
                return d;
            }
        return bought;
    }

    // Its build time is over. With no base left to launch from it waits for one.
    partial void SpawnCarrierDrone(ConstructorSlot slot, uint tick)
    {
        if (LaunchCarrierDrone(slot, tick) is { } drone)
            Events.ConstructorNotices.Add((slot.Team, $"{drone.Name} launched: order it on the sector map."));
    }

    private DroneDef? LaunchCarrierDrone(ConstructorSlot slot, uint tick)
    {
        var drone = BestCarrierDrone(slot);
        if (
            !TryResolveLaunchSite(slot.Team, drone.ClassId, slot.LaunchBaseId, out var site)
            && !TryResolveLaunchSite(slot.Team, drone.ClassId, 0, out site)
        )
            return null;
        if (site is not World.BaseSite at)
            return null;
        var s = new ShipSim
        {
            ShipId = _nextShipId++,
            OwnerClientId = -1,
            Team = slot.Team,
            Class = drone.ClassId,
            Kind = ShipKind.Carrier,
            Alive = true,
        };
        PlaceAtBase(s, World.ShipRadius + 6f, tick, at);
        ApplyEquipment(s, null);
        s.State.Mass = s.Stats.Mass;
        s.Health = HullFor(s);
        FillPools(s);
        _ships[s.ShipId] = s;
        _order.Add(s);

        slot.Ship = s;
        slot.State = ConstructorState.MoveTo; // straight ahead, out of the way of the doors, and hold there
        slot.Carrier = default;
        slot.MoveSector = s.SectorId;
        slot.MoveFromEntry = false;
        slot.MovePos = s.State.Pos + s.State.Rot.Rotate(new Vec3(0f, 0f, 1f)) * CarrierHoldRange;
        Events.ConstructorChanged = true;
        return drone;
    }

    // It flew in through a Shipyard's door: out of space for a moment, then back out as good as new.
    private void DockCarrierDrone(ShipSim s, World.BaseSite b, uint tick)
    {
        s.GoneReason = GoneClean;
        _toRemove.Add(s);
        if (ConstructorSlotFor(s) is not { } slot)
            return;
        slot.Ship = null;
        slot.State = ConstructorState.Idle;
        slot.LaunchBaseId = b.Id;
        slot.Carrier.LaunchAtTick = tick + SecondsToTicks(CarrierDockSeconds);
        Events.ConstructorChanged = true;
        Events.ConstructorNotices.Add((s.Team, $"{ClassNameOf(s.Class)} docked for repairs."));
    }

    private void RelaunchCarrierDrones(uint tick)
    {
        foreach (var slot in _constructors)
            if (slot is { Product: BuildProduct.Carrier, Ship: null, Carrier.LaunchAtTick: > 0 and var at } && tick >= at)
                LaunchCarrierDrone(slot, tick);
    }

    // A commander's order. Clear is ClearConstructorOrder's: it holds where it is.
    private void ApplyCarrierOrder(
        int cid,
        ConstructorSlot slot,
        ShipSim ship,
        byte targetKind,
        ulong targetId,
        uint sector,
        Vec3 pos
    )
    {
        string name = ClassNameOf(ship.Class);
        switch (targetKind)
        {
            case OrderTargetPoint:
            case OrderTargetSector:
                if (!SectorKnown(sector))
                {
                    Notice("No such sector.");
                    return;
                }
                Go(CarrierGoal.Point, 0, sector, $"{name} moving to {World.SectorName(sector)}.");
                slot.MovePos = pos;
                slot.MoveFromEntry = targetKind == OrderTargetSector;
                return;
            case OrderTargetRock:
                if (World.RockById(targetId) is not World.Rock rock)
                    Notice("No such asteroid.");
                else
                    Go(CarrierGoal.Rock, targetId, rock.SectorId, $"{name} moving to the asteroid.");
                return;
            case OrderTargetBase:
                if (World.BaseById(targetId) is not World.BaseSite b || !TeamHoldsBase(slot.Team, targetId))
                    Notice("Carriers move to your own bases only.");
                else
                    Go(
                        CarrierGoal.Base,
                        targetId,
                        b.SectorId,
                        CarrierDocksAt(b) ? $"{name} returning for repairs." : $"{name} moving to the base."
                    );
                return;
            case OrderTargetShip:
                if (!_ships.TryGetValue(targetId, out var lead) || !lead.Alive || lead == ship || lead.Team != slot.Team)
                    Notice("Carriers follow friendly ships only.");
                else
                    Go(CarrierGoal.Ship, targetId, lead.SectorId, $"{name} following {DescribeShipTarget(lead)}.");
                return;
            default:
                Notice("Carriers take move orders only.");
                return;
        }

        void Notice(string text) => Events.OrderNotices.Add((cid, text));

        void Go(CarrierGoal goal, ulong id, uint to, string notice)
        {
            slot.Carrier = new CarrierErrand { Goal = goal, TargetId = id };
            slot.MoveSector = to;
            slot.MoveFromEntry = false;
            slot.State = ConstructorState.MoveTo;
            ClearRipcord(ship);
            (ship.ApDockPhase, ship.ApDockDoor, ship.ApDockPhaseTick) = (0, -1, 0);
            Events.ConstructorChanged = true;
            Notice(notice);
        }
    }

    private bool CarrierDocksAt(World.BaseSite b) =>
        DockRules.ClassAllowed(CarrierDockMask, StationClassOfBaseType(b.BaseTypeId))
        && World.BaseHullOf(b.BaseTypeId) is not null
        && World.BaseDockFacesOf(b.BaseTypeId).Length > 0;

    // 30 Hz, via InputFor.
    private ShipInputState CarrierExecute(ShipSim s, uint tick)
    {
        if (ConstructorSlotFor(s) is not { } slot)
            return default; // being torn down this step
        if (slot.State != ConstructorState.MoveTo)
            return default; // no throttle brakes: it holds wherever it comes to rest
        ulong toRock = 0, // where it is going needs no steering clear of: the stop distance does that
            toBase = 0;

        (Vec3 Pos, float Stop) goal = (slot.MovePos, CarrierArriveRange);
        uint sector = slot.MoveSector;
        World.BaseSite? dock = null;
        switch (slot.Carrier.Goal)
        {
            case CarrierGoal.Rock when World.RockById(slot.Carrier.TargetId) is World.Rock rock:
                goal = (rock.Pos, World.RockCurrentRadius(rock.Id) + BoundOf(s));
                toRock = rock.Id;
                break;
            case CarrierGoal.Base
                when World.BaseById(slot.Carrier.TargetId) is World.BaseSite b && TeamHoldsBase(s.Team, b.Id):
                goal = (b.Pos, World.BaseRadiusOf(b.BaseTypeId) + CarrierHoldRange);
                toBase = b.Id;
                dock = CarrierDocksAt(b) ? b : null;
                break;
            case CarrierGoal.Ship when _ships.TryGetValue(slot.Carrier.TargetId, out var lead) && lead.Alive:
                goal = (lead.State.Pos, BoundOf(s) + BoundOf(lead) + CarrierFollowGap);
                if (lead.SectorId != sector)
                {
                    slot.MoveSector = sector = lead.SectorId;
                    Events.ConstructorChanged = true; // the roster names the sector it is going to
                }
                break;
            case CarrierGoal.Point:
                break;
            default: // the rock or ship is gone, or the base is no longer ours
                ClearRipcord(s);
                ClearConstructorOrder(slot);
                return default;
        }

        if (sector != s.SectorId)
        {
            if (TryDroneRipcord(s, sector, tick))
                return RipcordInput(s, tick);
            return RoutesFor(s.Team).NextGateTo(s.SectorId, sector) is World.Gate gate
                ? AutoSteer.SteerToPoint(s.State.Pos, s.State.Rot, gate.Pos, PigTurnGain, 1f, Avoid)
                : default;
        }
        if (slot.MoveFromEntry) // a sector order ends where it comes in
        {
            slot.MoveFromEntry = false;
            slot.MovePos = s.State.Pos + s.State.Vel; // a little way clear of the gate
            goal.Pos = slot.MovePos;
        }
        if (dock is World.BaseSite yard)
            return DockApproach(s, tick, yard, s.Stats, Avoid);
        return Approach(ClampInsideSector(goal.Pos, sector), goal.Stop); // the edge would wear it down

        Vec3 Avoid(Vec3 p, Vec3 d) => AvoidObstacles(s.SectorId, p, d, toRock, toBase);

        ShipInputState Approach(Vec3 point, float stop) =>
            AutoSteer.ApproachPoint(
                s.State.Pos,
                s.State.Rot,
                s.State.Vel,
                point,
                stop,
                s.Stats.MaxSpeed,
                AccelNow(s),
                s.Stats.BackMult,
                PigTurnGain,
                ApBrakeMargin,
                Avoid
            );
    }
}
