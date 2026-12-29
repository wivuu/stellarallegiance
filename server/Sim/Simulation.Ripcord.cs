using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;
using static StellarAllegiance.Shared.Vec3;
using GameAttribute = Allegiance.Factions.Model.GameAttribute;

namespace SimServer.Sim;

// Ripcord: a pilot asks for a sector (or "the nearest"), the sim picks one of the team's receivers there
// (a base or a deployed probe whose def carries a ripcord multiplier), the ship drifts through a countdown
// it can't steer, and then appears at the receiver. Damage never stops it; the pilot's own controls do.
//
//   EnqueueRipcord -> DrainQueues parks the ask on the ship -> InputFor starts it once the controls are
//   neutral (TryStartRipcord), then flies the countdown (RipcordInput) -> Pass A jumps (TryRipcordJump).
//
// Combat drones jump too, on a commander's order (TryDroneRipcord); miners and constructors by themselves
// (Simulation.UtilityRipcord.cs). No draw from _rng anywhere here, so a match in which nobody ripcords is unchanged.
public sealed partial class Simulation
{
    // Test kill-switch (the ShieldsEnabled precedent); world.yaml `ripcord.enabled` is the server's own.
    public bool RipcordEnabled = true;

    // Inputs are stamped a few ticks ahead, so a request can overtake the pilot's own release of the stick.
    // It waits this long for the controls to go neutral before it is refused.
    private const uint RipcordAskTicks = (uint)(FlightModel.TickRate / 3);

    // ShipRecord.RipcordLeft counts in 0.2 s steps.
    private const uint RipcordWireTicks = (uint)(FlightModel.TickRate / 5);

    private readonly Queue<(int clientId, byte mode, uint sector)> _ripcordQueue = new();

    // BaseTypeId -> BaseDef.RipcordMult (0 = no receiver), filled in the ctor.
    private readonly float[] _ripcordMultByBaseType = new float[256];

    // A receiver as the picker sees it. Base ids and probe ids are separate id spaces, hence IsBase.
    private readonly record struct RipcordTarget(bool IsBase, ulong Id, uint Sector, Vec3 Pos, float Mult);

    // MsgRipcord from the socket threads: mode is a RipcordMessage.Mode*.
    public void EnqueueRipcord(int clientId, byte mode, uint sector)
    {
        lock (_qLock)
            _ripcordQueue.Enqueue((clientId, mode, sector));
    }

    // Called from DrainQueues (already under _qLock, on the sim thread), after the autopilot queue.
    private void DrainRipcordQueue(uint tick)
    {
        while (_ripcordQueue.Count > 0)
        {
            var (cid, mode, sector) = _ripcordQueue.Dequeue();
            if (!_byClient.TryGetValue(cid, out var ship) || !ship.Alive || mode > RipcordMessage.ModeNearest)
                continue;
            if (mode == RipcordMessage.ModeCancel)
            {
                CancelRipcord(ship, "Ripcord cancelled.");
                continue;
            }
            ship.RipAskMode = mode;
            ship.RipAskSector = sector;
            ship.RipAskUntil = tick + RipcordAskTicks;
        }
    }

    // Neutral controls: what a request needs and what the countdown keeps needing. Dispensers, the lock and
    // the cloak key don't count, and neither do the turret gunners.
    private static bool RipcordNeutral(in ShipInputState i) => !ManualOverride(i) && !i.Firing && !i.Firing2;

    // InputFor, after this tick's held input is in: start, refuse or keep waiting on a parked request. A
    // request made during a countdown retargets it and starts over; refused, it leaves the countdown alone.
    private void TryStartRipcord(ShipSim s, uint tick)
    {
        if (!RipcordNeutral(s.HeldInput) && tick < s.RipAskUntil)
            return;
        s.RipAskUntil = 0;

        string? refusal = null;
        RipcordTarget target = default;
        float hullMult = RipcordHullMult(s);
        if (!RipcordEnabled || !Content.World.Ripcord.Enabled)
            refusal = "Ripcord is disabled on this server.";
        else if (hullMult <= 0f)
            refusal = s.IsPod ? "An escape pod can't ripcord." : "This ship can't ripcord.";
        else if (!RipcordNeutral(s.HeldInput))
            refusal = "Release the controls to ripcord.";
        else if (
            !PickRipcordTarget(
                s,
                s.RipAskMode == RipcordMessage.ModeSector ? s.RipAskSector : null,
                out target,
                out float wait
            )
        )
            refusal =
                float.IsPositiveInfinity(wait) ? "The ripcord probe can't hold enough energy for this ship."
                : wait > 0f ? $"The ripcord probe is recharging: ready for this ship in {MathF.Ceiling(wait):0} s."
                : s.RipAskMode == RipcordMessage.ModeSector ? "No ripcord receiver in that sector."
                : "No ripcord receiver in reach.";
        if (refusal is not null)
        {
            Events.PilotNotices.Add((s.OwnerClientId, refusal));
            return;
        }

        s.ApEngaged = false; // the countdown owns the helm now
        s.RipStartTick = tick;
        s.RipEndTick = tick + RipcordTicks(s, target);
        SetRipcordTarget(s, target);
    }

    // A drone ordered into another sector: jump if there is a receiver in it and the countdown beats the
    // flight. True while it counts down; its brain asks again every decision and drops the countdown when it
    // no longer wants to go there (PigBrainStep).
    private bool TryDroneRipcord(ShipSim s, uint sector, uint tick)
    {
        if (s.RipEndTick != 0 && s.RipTargetSector == sector)
            return true;
        if (!RipcordEnabled || !Content.World.Ripcord.Enabled || RipcordHullMult(s) <= 0f)
            return false;
        if (!PickRipcordTarget(s, sector, out var target, out _))
            return false;
        uint countdown = RipcordTicks(s, target);
        if (countdown * FlightModel.Dt >= FlightSeconds())
            return false;
        s.RipStartTick = tick;
        s.RipEndTick = tick + countdown;
        SetRipcordTarget(s, target);
        return true;

        // To the next gate, then about a sector's radius for every gate after it.
        float FlightSeconds()
        {
            int hops = World.SectorHops(s.SectorId, sector);
            if (hops <= 0 || World.NextGateTo(s.SectorId, sector) is not World.Gate gate)
                return hops == 0 ? 0f : float.PositiveInfinity;
            float way = (gate.Pos - s.State.Pos).Length() + (hops - 1) * World.SectorRadius(s.SectorId);
            return way / s.Stats.MaxSpeed;
        }
    }

    private float RipcordHullMult(ShipSim s) =>
        ShipDefs.TryGetValue(s.IsPod ? GameContent.PodClassId : s.Class, out var d) ? d.RipcordMult : 0f;

    private uint RipcordTicks(ShipSim s, in RipcordTarget t)
    {
        float seconds = Content.World.Ripcord.DelaySeconds(
            RipcordHullMult(s),
            t.Mult,
            TeamAttr(s.Team, GameAttribute.RipcordTime)
        );
        return (uint)MathF.Max(1f, MathF.Round(seconds * FlightModel.TickRate));
    }

    private static void SetRipcordTarget(ShipSim s, in RipcordTarget t)
    {
        s.RipTargetIsBase = t.IsBase;
        s.RipTargetId = t.Id;
        s.RipTargetSector = t.Sector;
    }

    // Stop a countdown (and forget a request still waiting). Silent when there was neither.
    private void CancelRipcord(ShipSim s, string notice)
    {
        if (s.RipEndTick == 0 && s.RipAskUntil == 0)
            return;
        ClearRipcord(s);
        Events.PilotNotices.Add((s.OwnerClientId, notice));
    }

    private static void ClearRipcord(ShipSim s)
    {
        s.RipAskUntil = 0;
        s.RipEndTick = 0;
        s.RipcordLeft = 0;
    }

    // Every receiver the team owns right now, bases first.
    private IEnumerable<RipcordTarget> RipcordTargets(byte team)
    {
        for (int i = 0; i < World.Bases.Count; i++)
        {
            var b = World.Bases[i];
            if (b.Team == team && World.BaseHealth[i] > 0f && _ripcordMultByBaseType[b.BaseTypeId] is > 0f and var m)
                yield return new RipcordTarget(true, b.Id, b.SectorId, b.Pos, m);
        }
        foreach (var p in _probes)
            if (p.Team == team && WeaponDefs.TryGetValue(p.WeaponId, out var w) && w.ProbeRipcordMult > 0f)
                yield return new RipcordTarget(false, p.ProbeId, p.SectorId, p.Pos, w.ProbeRipcordMult);
    }

    // The receiver to use. In a named sector: the quickest. Anywhere (sector null): the fewest gates away
    // (no route ranks last but still counts), then the closest in the ship's own sector or the quickest in
    // another. Ties go to a base, then the lowest id. One near the ship in its own sector is never offered,
    // nor is a probe short of energy: with nothing else to use, `wait` = seconds until the first of those is ready
    // (infinite = never; 0 = there is none).
    private bool PickRipcordTarget(ShipSim s, uint? sector, out RipcordTarget best, out float wait)
    {
        best = default;
        wait = 0f;
        (int hops, float score, bool probe, ulong id)? bestKey = null;
        float minDist = Content.World.Ripcord.MinDistance;
        foreach (var t in RipcordTargets(s.Team))
        {
            if (sector is uint want && t.Sector != want)
                continue;
            bool here = t.Sector == s.SectorId;
            float dist = here ? (t.Pos - s.State.Pos).Length() : 0f;
            if (here && dist < minDist)
                continue;
            if (!t.IsBase && RipcordProbeWait(s, t.Id) is > 0f and var w)
            {
                wait = wait > 0f ? MathF.Min(wait, w) : w;
                continue;
            }
            int hops = 0;
            float score = t.Mult;
            if (sector is null)
            {
                hops = World.SectorHops(s.SectorId, t.Sector);
                if (hops < 0)
                    hops = int.MaxValue;
                if (here)
                    score = dist;
            }
            var key = (hops, score, !t.IsBase, t.Id);
            if (bestKey is { } bk && key.CompareTo(bk) >= 0)
                continue;
            bestKey = key;
            best = t;
        }
        return bestKey is not null;
    }

    // Seconds until a probe can take this ship: 0 = now, infinite = never. What the ships already counting
    // down to it will take is spoken for, so a countdown that started can't be starved by a later one.
    private float RipcordProbeWait(ShipSim s, ulong probeId)
    {
        if (
            _probes.Find(p => p.ProbeId == probeId) is not { } probe
            || !WeaponDefs.TryGetValue(probe.WeaponId, out var w)
            || w.ProbeRipcordEnergy <= 0f
        )
            return 0f;
        float cost = RipcordCost(s);
        if (cost > w.ProbeRipcordEnergy)
            return float.PositiveInfinity;
        float need = cost - probe.RipcordEnergy;
        foreach (var o in _order)
            if (o != s && o.RipEndTick != 0 && !o.RipTargetIsBase && o.RipTargetId == probeId)
                need += RipcordCost(o);
        return need <= 0f ? 0f : need / w.ProbeRipcordRecharge;
    }

    // The ripcord energy a probe holds when full (0 = it needs none).
    public float RipcordCapacity(ProbeSim p) => WeaponDefs.TryGetValue(p.WeaponId, out var w) ? w.ProbeRipcordEnergy : 0f;

    private float RipcordCost(ShipSim s) => ShipDefs.TryGetValue(s.Class, out var d) ? d.RipcordCost : 0f;

    private bool FindRipcordTarget(ShipSim s, out RipcordTarget target)
    {
        foreach (var t in RipcordTargets(s.Team))
            if (t.IsBase == s.RipTargetIsBase && t.Id == s.RipTargetId)
            {
                target = t;
                return true;
            }
        target = default;
        return false;
    }

    // The countdown's input: throttle off and a slow turn to one side. The dispensers and the lock still
    // answer; the cloak drops. Any real control input ends it and flies the ship this same tick.
    private ShipInputState RipcordInput(ShipSim s, uint tick)
    {
        if (!RipcordNeutral(s.HeldInput))
        {
            CancelRipcord(s, "Ripcord cancelled.");
            return s.HeldInput;
        }
        if (!FindRipcordTarget(s, out _))
        {
            // The receiver is gone: another one in the same sector takes over. Never sooner than planned.
            if (!PickRipcordTarget(s, s.RipTargetSector, out var next, out _))
            {
                CancelRipcord(s, "Ripcord cancelled: the receiver was lost.");
                return s.HeldInput;
            }
            SetRipcordTarget(s, next);
            s.RipEndTick = Math.Max(s.RipEndTick, s.RipStartTick + RipcordTicks(s, next));
        }
        uint left = s.RipEndTick > tick ? s.RipEndTick - tick : 0;
        s.RipcordLeft = (byte)Math.Min((left + RipcordWireTicks - 1) / RipcordWireTicks, 255);

        float side = MinefieldLayout.Hash01(s.ShipId, s.RipStartTick) < 0.5f ? -1f : 1f;
        return new ShipInputState
        {
            Yaw = side * Content.World.Ripcord.SpinYaw,
            Roll = side * Content.World.Ripcord.SpinRoll,
            LockTargetId = s.HeldInput.LockTargetId,
            DropChaff = s.HeldInput.DropChaff,
            DropMine = s.HeldInput.DropMine,
            DropProbe = s.HeldInput.DropProbe,
        };
    }

    // Pass A, after the ship's own move: the countdown is over, so put it at the receiver.
    private void TryRipcordJump(ShipSim s, uint tick)
    {
        if (s.RipEndTick == 0 || tick < s.RipEndTick || !FindRipcordTarget(s, out var target))
            return; // a target can't vanish between RipcordInput and here; if it did, the next tick re-picks
        Events.RipcordFx.Add((s.ShipId, s.Team, s.SectorId, s.State.Pos, RipcordFxMessage.PhaseDepart));

        if (!target.IsBase && _probes.Find(p => p.ProbeId == target.Id) is { } probe)
        {
            probe.RipcordEnergy = MathF.Max(0f, probe.RipcordEnergy - RipcordCost(s));
            Events.ProbesChanged = true;
        }
        var (pos, dir, speed) = RipcordArrival(s, target, tick);
        s.SectorId = target.Sector;
        s.State.Pos = pos;
        s.State.Vel = dir * speed;
        s.State.Rot = LookRotationZ(dir);
        s.State.AngVel = default;
        s.State.AbPower = 0f;
        ClearRipcord(s);
        s.RipArriveTick = tick; // a spike on enemy radar (CaptureVisionInput)
        BreakMissileHomingOn(s.ShipId);
        ArriveInSector(s);

        Events.RipcordFx.Add((s.ShipId, s.Team, s.SectorId, s.State.Pos, RipcordFxMessage.PhaseArrive));
    }

    // Where the ship appears. A base with an exit throws it out along that exit like a launch, starting a
    // hull's reach out so a long ship's tail clears the bay (or the receiver's lens). Anything else — a
    // probe — gets a point on the sphere around it, at rest and facing away.
    private (Vec3 pos, Vec3 dir, float speed) RipcordArrival(ShipSim s, in RipcordTarget target, uint tick)
    {
        var cfg = Content.World.Ripcord;
        uint sector = target.Sector;
        ulong arriveBase = target.IsBase ? target.Id : 0;
        ulong roll = s.ShipId ^ ((ulong)tick << 32);
        byte baseType = 0;
        Quat turn = Quat.Identity;
        if (target.IsBase)
        {
            foreach (var b in World.Bases)
                if (b.Id == target.Id)
                    (baseType, turn) = (b.BaseTypeId, b.Rot);
            var exits = World.BaseExitsOf(baseType);
            if (World.BaseHullOf(baseType) is not null && exits.Length > 0)
            {
                var exit = exits[(int)(MinefieldLayout.Hash01(roll, target.Id) * exits.Length)];
                float reach = World.ShipHull(s.Class, s.IsPod) is World.ShipBody body ? body.BoundingRadius : 0f;
                Vec3 dir = turn.Rotate(exit.Dir);
                Vec3 start =
                    target.Pos + turn.Rotate(exit.Pos) + dir * MathF.Max(World.ShipRadius + _mech.WarpExitOffset, reach);
                // Something is parked in the way: come out further along.
                return (LeastBlocked(i => start + dir * (i * cfg.ArrivalClearance), dir * LaunchSpeed), dir, LaunchSpeed);
            }
        }

        float radius = target.IsBase ? World.BaseRadiusOf(baseType) : RipcordProbeRadius(target.Id);
        float r = radius + World.ShipRadius + cfg.ArrivalStandoff;
        Vec3 center = target.Pos;
        int first = (int)(MinefieldLayout.Hash01(roll, target.Id) * cfg.ArrivalCandidates);
        Vec3 pos = LeastBlocked(
            i =>
                ClampInsideSector(
                    center + SpherePoint((first + i) % cfg.ArrivalCandidates, cfg.ArrivalCandidates) * r,
                    sector
                ),
            default
        );
        return (pos, NormalizeOr(pos - center, new Vec3(0f, 0f, 1f)), 0f);

        // The first candidate with the authored clearance, else the one with the most room. `ahead` = what
        // the ship covers in its first second.
        Vec3 LeastBlocked(Func<int, Vec3> candidate, Vec3 ahead)
        {
            Vec3 best = candidate(0);
            float bestGap = float.NegativeInfinity;
            for (int i = 0; i < cfg.ArrivalCandidates; i++)
            {
                Vec3 p = candidate(i);
                float gap = ArrivalGap(s, p, ahead, sector, arriveBase);
                if (gap >= cfg.ArrivalClearance)
                    return p;
                if (gap > bestGap)
                    (best, bestGap) = (p, gap);
            }
            return best;
        }
    }

    // Point i of n spread evenly over the unit sphere (Fibonacci spiral).
    private static Vec3 SpherePoint(int i, int n)
    {
        float y = 1f - 2f * (i + 0.5f) / n;
        float ring = MathF.Sqrt(MathF.Max(0f, 1f - y * y));
        float a = i * 2.39996323f; // the golden angle
        return new Vec3(ring * MathF.Cos(a), y, ring * MathF.Sin(a));
    }

    private float RipcordProbeRadius(ulong probeId)
    {
        foreach (var p in _probes)
            if (p.ProbeId == probeId && WeaponDefs.TryGetValue(p.WeaponId, out var w))
                return w.HitRadius;
        return 0f;
    }

    // Free space around an arrival point: the gap from the ship's collision sphere to the nearest ship,
    // rock, base (except the one it arrives at) or gate mouth. A probe also counts anywhere on the way out:
    // one left in front of a bay would be rammed at launch speed.
    private float ArrivalGap(ShipSim s, Vec3 p, Vec3 ahead, uint sector, ulong arriveBase)
    {
        float gap = float.PositiveInfinity;
        void Near(Vec3 center, float radius) => gap = MathF.Min(gap, (center - p).Length() - radius - World.ShipRadius);

        foreach (var o in _order)
            if (o != s && o.SectorId == sector)
                Near(
                    o.State.Pos,
                    World.ShipHull(o.Class, o.IsPod) is World.ShipBody body ? body.BoundingRadius : World.ShipRadius
                );
        foreach (var probe in _probes)
            if (probe.SectorId == sector)
            {
                float along = ahead.LengthSquared() > 0f ? Dot(probe.Pos - p, ahead) / ahead.LengthSquared() : 0f;
                Near(probe.Pos - ahead * Math.Clamp(along, 0f, 1f), RipcordProbeRadius(probe.ProbeId));
            }
        foreach (var b in World.Bases)
            if (b.SectorId == sector && b.Id != arriveBase)
                Near(b.Pos, World.BaseRadiusOf(b.BaseTypeId));
        foreach (var g in World.Alephs)
            if (g.SectorId == sector)
                Near(g.Pos, _mech.AlephTriggerRadius);
        // Rocks sit in the cell of their center, so the neighbours cover any that could touch the ship.
        var grid = World.RockGrid(sector);
        var (cx, cy, cz) = (World.CellOf(p.X), World.CellOf(p.Y), World.CellOf(p.Z));
        for (int gx = cx - 1; gx <= cx + 1; gx++)
        for (int gy = cy - 1; gy <= cy + 1; gy++)
        for (int gz = cz - 1; gz <= cz + 1; gz++)
            if (grid.TryGetValue((gx, gy, gz), out var cell))
                foreach (var rock in cell)
                    Near(rock.Pos, World.RockCurrentRadius(rock.Id) * World.AsteroidCollisionScale);
        return gap;
    }

    // Missiles chasing the ship lose it when it jumps. One that changed sector would be dropped by
    // ResolveSeekerTarget anyway; a jump within the sector would not.
    private void BreakMissileHomingOn(ulong shipId)
    {
        foreach (var m in _missiles)
            if (m.TargetShipId == shipId)
                m.TargetShipId = 0;
    }
}
