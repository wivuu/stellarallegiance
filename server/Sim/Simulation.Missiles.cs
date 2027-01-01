using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SimServer.Assets;
using SimServer.Content;
using StellarAllegiance.Shared;
using static StellarAllegiance.Shared.Vec3;

namespace SimServer.Sim;

// Guided missiles: lock acquisition on the pilot's requested target (UpdateLock, including the
// being-locked threat warning), rack launch (TryFireMissile), steering by MissileGuidance + segment sweep +
// detonation (StepMissiles), splash (ApplyBlast), and the base-lock lookup shared by both (TryGetLockableBase).
// Split out of Simulation.cs on 2026-09-09 — a pure move: no behaviour, order, or signature change.

public sealed partial class Simulation
{
    // ---- Guided missiles (server-authoritative lock + launch + flight) ----

    // Build up this ship's missile lock on its input's LockTargetId, as Allegiance does (magazineigc.cpp): the
    // closer the target to the nose the faster, and it drains while the target is outside the cone. A lock only
    // decides how well the missile leads (MissileGuidance.Fly): one fired without still goes for its target. A
    // missile that needs no lock (MaxLock 0) counts as locked whenever its target is in range, wherever it is.
    // Nothing builds while the next round is loading. Also bakes the wire LockState byte.
    private void UpdateLock(ShipSim ship, in ShipInputState input, uint tick)
    {
        if (MissileMountFor(ship) is not (_, WeaponDef w))
            return; // no effective launcher on this ship (none authored, or rack emptied) — never locks
        if (!IsArmed(ship, MountKind.Barrel, RackBarrel(ship), tick))
            return; // nor does one that is still arming (mounting it cleared the lock)

        // A gate bomb picks its own target: the gate nearest the ship's nose.
        ulong wanted = w.GateFuseTicks > 0 ? GateAhead(ship) : input.LockTargetId;
        if (wanted != ship.LockTargetId)
            ship.Lock = 0f;
        ship.LockTargetId = wanted;
        if (
            ship.MissileAmmo > 0
            && FireCadence.MountFires(
                tick,
                ship.LastMissileTick,
                FireCadence.LoadIntervalTicks(w.FireIntervalTicks, w.ReloadTicks)
            )
        )
            Build();
        ship.LockState = (byte)((ship.Locked ? 0x80 : 0) | (w.MaxLock > 0f ? (int)(ship.Lock * 100f) : 0));

        void Build()
        {
            if (!TryMissileTarget(ship, w, out Vec3 at, out _, out ShipSim? target))
            {
                ship.Lock = 0f;
                return;
            }
            Vec3 to = at - ship.State.Pos;
            float d = to.Length();
            if (!(d > 1f && d < w.LockRange))
            {
                ship.Lock = 0f;
                return;
            }
            if (w.MaxLock <= 0f)
            {
                ship.Lock = 1f;
                return; // and no warning for the target: nobody is taking aim
            }
            float off = MathF.Acos(Math.Clamp(Dot(ship.State.Rot.Rotate(new Vec3(0f, 0f, 1f)), to * (1f / d)), -1f, 1f));
            float rate = 1f - off / w.LockAngleRad;
            if (rate < 0f)
                rate *= w.LockTime; // drains by how far it is outside, whatever the lock time
            float ecm = target is not null && ShipDefs.TryGetValue(target.Class, out var hull) ? hull.Ecm : 1f;
            ship.Lock = Math.Clamp(ship.Lock + rate * FlightModel.Dt / (w.LockTime * ecm), 0f, 1f);
            if (ship.Lock > 0.9999f)
                ship.Lock = 1f; // thirty thirtieths fall just short

            // Being-locked warning: raise the threat state on the TARGET ship so its wire record carries the amber
            // (locking) / red (locked) flag bits. A completed lock wins over a merely-progressing one from another
            // attacker (max, not overwrite). Base locks never warn.
            if (target is not null && ship.Lock > 0f)
                target.ThreatLockState = ship.Locked ? (byte)2 : Math.Max(target.ThreatLockState, (byte)1);
        }
    }

    // What the ship's missile would go for: the target its pilot asked for, if its warhead has business with it and
    // its team sees it. At any range and in any direction. `target` is the ship, if it is one.
    private bool TryMissileTarget(ShipSim ship, WeaponDef w, out Vec3 at, out Vec3 vel, out ShipSim? target)
    {
        at = vel = default;
        target = null;
        ulong id = ship.LockTargetId;
        if (GameContent.IsBaseLock(id))
        {
            if (!w.CanDamageBase || !TryGetLockableBase(id, ship.Team, ship.SectorId, out int bi))
                return false;
            at = World.Bases[bi].Pos;
            return true;
        }
        if (GameContent.IsGateLock(id))
            return w.GateFuseTicks > 0 && TryGetGate(id, ship.SectorId, out at);
        if (
            id == 0
            || !_ships.TryGetValue(id, out var t)
            || !t.Alive
            || t.Team == ship.Team
            || t.IsPod // locking a helpless pod is bad feel — pods are never lockable
            || t.SectorId != ship.SectorId
            // Fog of war: only a RADAR-detected foe can be fired at (eyeball-tier / ghosts can't). An in-flight
            // missile keeps tracking a target that later fogs out.
            || !TeamRadarSees(ship.Team, t.ShipId)
        )
            return false;
        target = t;
        at = t.State.Pos;
        vel = t.State.Vel;
        return true;
    }

    private bool TryGetGate(ulong lockId, uint sectorId, out Vec3 at)
    {
        foreach (var g in World.Alephs)
            if (g.Id == GameContent.GateIdOf(lockId) && g.SectorId == sectorId)
            {
                at = g.Pos;
                return true;
            }
        at = default;
        return false;
    }

    // The lock id of the gate closest to the ship's nose, or 0 in a sector without one.
    private ulong GateAhead(ShipSim ship)
    {
        Vec3 nose = ship.State.Rot.Rotate(new Vec3(0f, 0f, 1f));
        float best = float.NegativeInfinity;
        ulong found = 0;
        foreach (var g in World.Alephs)
        {
            if (g.SectorId != ship.SectorId)
                continue;
            Vec3 to = g.Pos - ship.State.Pos;
            float d = to.Length();
            float along = d > 1e-4f ? Dot(nose, to * (1f / d)) : 1f;
            if (along <= best)
                continue;
            best = along;
            found = GameContent.GateLockId(g.Id);
        }
        return found;
    }

    // ---- Gate blasts (the Aleph Resonators) ----

    // A gate a resonator has flown into: at AtTick both of its mouths blow up, or only the far one
    // (WeaponDef.GateFarOnly). The gate itself stays open throughout.
    private readonly record struct GateBlast(uint AtTick, World.Gate Gate, WeaponDef Weapon, byte Team);

    private readonly List<GateBlast> _gateBlasts = new();

    // Count the pending blasts down, telling clients once a second, and set off those that are due.
    private void StepGateBlasts(uint tick)
    {
        for (int i = 0; i < _gateBlasts.Count; i++)
        {
            var b = _gateBlasts[i];
            bool due = tick >= b.AtTick;
            if (!due && (b.AtTick - tick) % FlightModel.TickRate != 0)
                continue;
            if (!b.Weapon.GateFarOnly)
                Mouth(b.Gate.SectorId, b.Gate.Pos);
            Mouth(b.Gate.DestSectorId, b.Gate.PartnerPos);
            if (due)
                _gateBlasts.RemoveAt(i--);

            void Mouth(uint sector, Vec3 pos)
            {
                Events.GateBlasts.Add((sector, pos, b.Weapon.BlastRadius, (byte)((b.AtTick - tick) / FlightModel.TickRate)));
                if (!due)
                    return;
                // As in Allegiance it is the gate that blows up: no team's damage upgrades, and nobody's kill.
                ApplyBlast(b.Team, -1, 0, b.Weapon, 1f, pos, 0, tick, sector);
            }
        }
    }

    // Secondary fire (Firing2): launch one missile from the rack when armed and off cooldown. It goes for the
    // pilot's target with or without a lock; the lock it has at this moment is how well it leads. Spawns at the mount
    // hardpoint's world pose (like FireBolt), inheriting ship velocity plus the missile's
    // initial boost along the mount forward. Appended directly to _missiles (safe — Pass A
    // iterates _order, not _missiles). A rack with a launch count fires that many at once, or all it has left.
    private void TryFireMissile(ShipSim ship, uint tick)
    {
        if (MissileMountFor(ship) is not (Muzzle mount, WeaponDef w))
            return; // no effective rack (none authored, or emptied in the hangar)
        if (!IsArmed(ship, MountKind.Barrel, RackBarrel(ship), tick))
            return;
        if (!ConsumeCargoCharge(ref ship.MissileAmmo, ref ship.LastMissileTick, tick, w))
            return; // empty rack, or still cycling/reloading

        // The gate above took the first round of the salvo; the rest come out of the rack with it.
        int rounds = Math.Min(w.LaunchCount, 1 + ship.MissileAmmo);
        ship.MissileAmmo -= (byte)(rounds - 1);
        for (int i = 0; i < rounds; i++)
            LaunchMissile(ship, mount, w, i, rounds, tick);
        ship.Lock = 0f; // the next round starts over
        ship.LockState = 0;
    }

    private void LaunchMissile(ShipSim ship, Muzzle mount, WeaponDef w, int index, int rounds, uint tick)
    {
        ulong id = _nextShipId++;
        ship.LastMissileId = id;
        Vec3 fwd = ship.State.Rot.Rotate(mount.Dir);
        if (w.SpreadRad > 0f)
        {
            // Side by side across the rack's spread, each at random within its part of it; one alone has all of it.
            float half = w.SpreadRad / rounds;
            float side = (2 * index + 1 - rounds + 1.5f * (MinefieldLayout.Hash01(id, 1) - 0.5f)) * half;
            float rise = 0.2f * (MinefieldLayout.Hash01(id, 2) - 0.5f) * w.SpreadRad;
            Vec3 right = ship.State.Rot.Rotate(new Vec3(1f, 0f, 0f));
            Vec3 up = ship.State.Rot.Rotate(new Vec3(0f, 1f, 0f));
            fwd = NormalizeOr(fwd + right * side + up * rise, fwd);
        }
        Vec3 mp = ship.State.Pos + ship.State.Rot.Rotate(mount.Off);
        Vec3 vel = ship.State.Vel + fwd * w.ProjectileSpeed; // ProjectileSpeed = InitialSpeed
        bool aimed = TryMissileTarget(ship, w, out Vec3 at, out Vec3 targetVel, out _);
        _missiles.Add(
            new MissileSim
            {
                MissileId = id,
                OwnerShipId = ship.ShipId,
                OwnerClientId = ship.OwnerClientId,
                Team = ship.Team,
                WeaponId = w.WeaponId,
                SectorId = ship.SectorId,
                Pos = mp,
                Vel = vel,
                Nose = fwd,
                Lead = aimed ? ship.Lock * w.MaxLock : 0f,
                TImpact = aimed
                    ? MissileGuidance.FirstImpact(at - mp, targetVel - vel, w.MissileAccel, w.MissileReadyTime)
                    : 0f,
                CoastLeft = w.MissileReadyTime,
                TargetShipId = aimed ? ship.LockTargetId : 0,
                ExpireAtTick = tick + w.ProjectileLifeTicks,
                Health = w.HitPoints,
            }
        );
    }

    private MissileSim? FindMissile(ulong id)
    {
        foreach (var mis in _missiles)
            if (mis.MissileId == id)
                return mis;
        return null;
    }

    // Damage to a missile in flight, scaled by the damage table. One that can't take any more goes off where it is.
    private void DamageMissile(MissileSim mis, float dmg, uint tick, WeaponDef by)
    {
        if (mis.Gone || mis.Health <= 0f)
            return; // already gone, or authored as something that can't be shot
        var w = WeaponDefs[mis.WeaponId];
        mis.Health -= dmg * by.Against(w.DefenseType);
        if (mis.Health <= 0f)
            Detonate(mis, w, mis.Pos, 0, tick);
    }

    // The end of a missile that goes off: splash around it (nothing more for `directHit`, which took the hit
    // itself) and the explosion clients draw. It leaves the list at the end of StepMissiles. Marked gone FIRST:
    // its splash can set off an enemy missile whose own splash reaches back here.
    private void Detonate(MissileSim mis, WeaponDef w, Vec3 at, ulong directHit, uint tick)
    {
        mis.Gone = true;
        Events.MissileGone.Add((mis.MissileId, 1, mis.SectorId, at));
        if (w.GateFuseTicks > 0)
            return; // a gate bomb's blast comes out of the gate it reached (StepGateBlasts), nowhere else
        // The splash scales with the team's missile upgrades, like the direct hit.
        float scale = TeamAttr(mis.Team, Allegiance.Factions.Model.GameAttribute.MissileDamage);
        ApplyBlast(mis.Team, mis.OwnerClientId, mis.OwnerShipId, w, scale, at, directHit, tick, mis.SectorId);
    }

    // The ship a missile is after, or null (it flies on straight) when that is dead / friendly / a pod /
    // in another sector / gone.
    private ShipSim? ResolveSeekerTarget(MissileSim mis)
    {
        if (mis.TargetShipId == 0 || !_ships.TryGetValue(mis.TargetShipId, out var t))
            return null;
        if (!t.Alive || t.Team == mis.Team || t.IsPod || t.SectorId != mis.SectorId)
            return null;
        return t;
    }

    // Step every in-flight missile: steer + accelerate (MissileGuidance), sweep this
    // tick's segment for the first enemy ship (skip owner, friendlies, pods), enemy missile or rock, detonate
    // or expire. Deterministic, no RNG. Between Pass A and Pass C.
    // Whatever went off or expired this step, here or earlier, comes off the list at the end.
    private void StepMissiles(uint tick, float dt)
    {
        if (_missiles.Count == 0)
            return;

        for (int mi = 0; mi < _missiles.Count; mi++)
        {
            var mis = _missiles[mi];
            if (mis.Gone)
                continue;
            var w = WeaponDefs[mis.WeaponId];

            // (1) what it is after: the puff that drew it off, or else its base, gate or ship.
            Vec3? aimPos = null;
            Vec3 aimVel = default;
            if (DecoyOf(mis) is ChaffSim puff)
            {
                aimPos = puff.Pos;
                aimVel = puff.Vel;
            }
            else if (GameContent.IsBaseLock(mis.TargetShipId))
            {
                if (TryGetLockableBase(mis.TargetShipId, mis.Team, mis.SectorId, out int aimBase))
                    aimPos = World.Bases[aimBase].Pos;
            }
            else if (GameContent.IsGateLock(mis.TargetShipId))
            {
                if (TryGetGate(mis.TargetShipId, mis.SectorId, out Vec3 gateAt))
                    aimPos = gateAt;
            }
            else if (ResolveSeekerTarget(mis) is ShipSim tg)
            {
                aimPos = tg.State.Pos;
                aimVel = tg.State.Vel;
            }

            // (2) fly: it coasts at first, and is under power for what is left of the step after that.
            float powered = MathF.Min(dt, dt - mis.CoastLeft);
            mis.CoastLeft = MathF.Max(0f, mis.CoastLeft - dt);
            if (powered > 0f)
                MissileGuidance.Fly(
                    ref mis.Nose,
                    ref mis.Vel,
                    ref mis.TImpact,
                    aimPos - mis.Pos,
                    aimVel,
                    mis.Lead,
                    w.MissileAccel,
                    w.MissileTurnRateRad * TeamAttr(mis.Team, Allegiance.Factions.Model.GameAttribute.MissileTurnRate),
                    powered
                );
            Vec3 vel = mis.Vel;

            // (3) sweep the tick segment (mp + vel·t, t∈[0,dt]) against enemy bases + ships + rocks.
            // Bases go first (mirrors FireBolt's base-then-grid order): EVERY missile sweeps bases
            // regardless of lock, using the RAW hull/sphere test (no w.ProjectileRadius fuse-margin
            // inflation — D5) so a torpedo always registers an exact hull-surface contact, never a
            // near-miss short of the base. The ship/rock grid walk below then competes against the
            // (possibly already-reduced) bestT exactly as it did before bases existed; whichever is
            // closer wins and clears the other's hit slot.
            Vec3 mp = mis.Pos;
            float bestT = dt;
            ulong hitShip = 0;
            int hitBase = -1;
            ulong hitRock = 0;
            int hitGate = -1;
            bool detonate = false;
            for (int bi = 0; bi < World.Bases.Count; bi++)
            {
                var b = World.Bases[bi];
                if (b.SectorId != mis.SectorId || b.Team == mis.Team)
                    continue; // friendly bases are non-colliding, matching bolts
                bool bhit = World.BaseHullOf(b.BaseTypeId) is not null
                    ? BaseHullsRayEntry(b, mp, vel, 0f, bestT, out float bt)
                    : FirstEntryTime(mp, vel, b.Pos, default, World.BaseRadiusOf(b.BaseTypeId), bestT, out bt);
                if (bhit && bt < bestT)
                {
                    bestT = bt;
                    hitBase = bi;
                    hitShip = 0;
                    detonate = true;
                }
            }
            var shipGrid = _shipGrid.TryGetValue(mis.SectorId, out var sg) ? sg : null;
            var rockGrid = World.RockGrid(mis.SectorId);
            foreach (var cell in CellsAlongRay(mp, vel, bestT))
            {
                if (shipGrid is not null && shipGrid.TryGetValue(cell, out var shipsInCell))
                {
                    foreach (var s in shipsInCell)
                    {
                        // Skip the owner, friendlies, dead ships, and pods (strays must not gib
                        // podded pilots; seekers only ever target ships anyway).
                        if (s.Team == mis.Team || !s.Alive || s.ShipId == mis.OwnerShipId || s.IsPod)
                            continue;
                        var body = World.ShipHull(s.Class, s.IsPod);
                        if (body is World.ShipBody sb)
                        {
                            float br = sb.BoundingRadius + w.ProjectileRadius;
                            if (!FirstEntryTime(mp, vel, s.State.Pos, s.State.Vel, br, bestT, out _))
                                continue;
                            Vec3 vrel = vel - s.State.Vel;
                            if (
                                HullRayEntry(
                                    sb.Hull,
                                    s.State.Pos,
                                    s.State.Rot,
                                    1f,
                                    mp,
                                    vrel,
                                    w.ProjectileRadius,
                                    bestT,
                                    out float th
                                )
                                && th < bestT
                            )
                            {
                                bestT = th;
                                hitShip = s.ShipId;
                                hitBase = -1;
                                hitRock = 0;
                                detonate = true;
                            }
                        }
                        else
                        {
                            float r = World.ShipRadius + w.ProjectileRadius;
                            if (FirstEntryTime(mp, vel, s.State.Pos, s.State.Vel, r, bestT, out float t) && t < bestT)
                            {
                                bestT = t;
                                hitShip = s.ShipId;
                                hitBase = -1;
                                hitRock = 0;
                                detonate = true;
                            }
                        }
                    }
                }
                if (rockGrid.TryGetValue(cell, out var rocks))
                {
                    foreach (var a in rocks)
                    {
                        // Pre-test at spawn radius (conservative broad-phase); resolve against the live
                        // (mined-down) surface — the hull path uses the live-scaled body, the sphere
                        // fallback uses `r` = current radius.
                        if (!FirstEntryTime(mp, vel, a.Pos, default, a.Radius + w.ProjectileRadius, bestT, out _))
                            continue;
                        float r = World.RockCurrentRadius(a.Id) * World.AsteroidCollisionScale + w.ProjectileRadius;
                        bool hit = World.RockBodies.TryGetValue(a.Id, out var rbody)
                            ? HullRayEntry(
                                rbody.Hull,
                                a.Pos,
                                rbody.Rot,
                                rbody.Scale,
                                mp,
                                vel,
                                w.ProjectileRadius,
                                bestT,
                                out float t
                            )
                            : FirstEntryTime(mp, vel, a.Pos, default, r, bestT, out t);
                        if (hit && t < bestT)
                        {
                            bestT = t;
                            hitShip = 0; // a rock stops the missile
                            hitBase = -1;
                            hitRock = a.Id;
                            detonate = true;
                        }
                    }
                }
            }

            // Alephs are solid barriers: a gate mouth (sized by its warp-trigger radius) on the
            // segment stops the missile, which detonates on the barrier (blast splash still applies)
            // with no direct-hit target.
            float alephR = _mech.AlephTriggerRadius + w.ProjectileRadius;
            for (int i = 0; i < World.Alephs.Count; i++)
            {
                var g = World.Alephs[i];
                if (g.SectorId != mis.SectorId)
                    continue;
                if (FirstEntryTime(mp, vel, g.Pos, default, alephR, bestT, out float at) && at < bestT)
                {
                    bestT = at;
                    hitShip = 0;
                    hitBase = -1;
                    hitRock = 0;
                    hitGate = i;
                    detonate = true; // an aleph stops the missile
                }
            }

            // Enemy missiles that meet destroy each other. Only those further down the list are left to test: an
            // earlier one tested this pair on its own turn.
            MissileSim? hitMissile = null;
            for (int oi = mi + 1; oi < _missiles.Count && w.HitRadius > 0f; oi++)
            {
                var other = _missiles[oi];
                if (other.Gone || other.Team == mis.Team || other.SectorId != mis.SectorId)
                    continue;
                float reach = WeaponDefs[other.WeaponId].HitRadius;
                if (
                    reach > 0f
                    && FirstEntryTime(mp, vel, other.Pos, other.Vel, w.HitRadius + reach, bestT, out float ot)
                    && ot < bestT
                )
                {
                    bestT = ot;
                    hitShip = 0;
                    hitBase = -1;
                    hitRock = 0;
                    hitGate = -1;
                    hitMissile = other;
                    detonate = true;
                }
            }

            if (detonate)
            {
                Vec3 hitPos = mp + vel * bestT;
                // MissileDamage (v41): scale the warhead by the firing team's faction multiplier (direct
                // hit + base hit here; the splash inherits it inside ApplyBlast off the same mis.Team).
                float md =
                    TeamAttr(mis.Team, Allegiance.Factions.Model.GameAttribute.MissileDamage) * KillBonus(mis.OwnerClientId);
                if (w.GateFuseTicks > 0)
                {
                    if (hitGate >= 0)
                        _gateBlasts.Add(new(tick + w.GateFuseTicks, World.Alephs[hitGate], w, mis.Team));
                }
                else if (hitShip != 0 && _ships.TryGetValue(hitShip, out var victim) && victim.Alive)
                    ApplyDamage(victim, w.Damage * md, tick, w, mis.OwnerClientId, mis.OwnerShipId); // end-of-step death pass resolves 0 health
                else if (hitBase >= 0 && w.CanDamageBase)
                    ApplyBaseDamage(hitBase, w.Damage * md, tick, w, mis.Team, mis.OwnerClientId); // blast never touches the base
                else if (hitRock != 0)
                    DamageRock(hitRock, w.Damage * md * w.AgainstRock(_rockDefense));
                Detonate(mis, w, hitPos, hitShip, tick);
                if (hitMissile is { Gone: false })
                    Detonate(hitMissile, WeaponDefs[hitMissile.WeaponId], hitMissile.Pos + hitMissile.Vel * bestT, 0, tick);
                continue;
            }

            // (6) integrate, then expiry / world-boundary.
            mis.Pos = mp + vel * dt;
            if (tick >= mis.ExpireAtTick || mis.Pos.Length() > World.SectorRadius(mis.SectorId))
            {
                mis.Gone = true;
                Events.MissileGone.Add((mis.MissileId, 0, mis.SectorId, mis.Pos)); // expired
            }
        }

        _missiles.RemoveAll(static mis => mis.Gone);
    }

    // The splash of a warhead, or of a gun shot that explodes, at `hitPos`: every enemy ship, probe and missile
    // within BlastRadius takes BlastPower × `scale` (the team's damage upgrades), and minefields wear.
    // It is measured from the target's surface and fades to nothing at the edge (WeaponRules.BlastLeft). `directHit` (a ship,
    // probe or missile id) is left out: it already took the hit itself; friendlies/pods never take splash,
    // matching the sweep's no-friendly-fire rule. A gate bomb is the exception: it hits everybody, its own side and
    // pods included. Grid cube query keeps this off the O(ships) path; fixed
    // dx/dy/dz iteration order + one damage write per ship keeps it deterministic.
    // attackerClientId is the pilot who fired (-1 for a PIG) — the splash credits exactly
    // what the direct hit would have, so a kill made by the blast rather than the impact still lands
    // on the shooter's row. attackerShipId is the ship they fired from (0 = none).
    private void ApplyBlast(
        byte team,
        int attackerClientId,
        ulong attackerShipId,
        WeaponDef w,
        float scale,
        Vec3 hitPos,
        ulong directHit,
        uint tick,
        uint sector
    )
    {
        if (w.BlastRadius <= 0f || w.BlastPower <= 0f)
            return;
        float power = w.BlastPower * scale * KillBonus(attackerClientId);
        bool everyone = w.GateFuseTicks > 0; // a gate bomb knows no friends

        WearMinefields(hitPos, sector, power, w.BlastRadius);

        // Probes and missiles are in no grid: linear scans of the few there are, in list order. Backwards, as a
        // dead probe leaves the list.
        for (int i = _probes.Count - 1; i >= 0; i--)
        {
            var p = _probes[i];
            if (p.SectorId == sector && (everyone || p.Team != team) && p.Health > 0f && p.ProbeId != directHit)
                DamageProbe(p, power * Left(p.Pos, WeaponDefs[p.WeaponId].HitRadius), tick, w);
        }
        for (int i = 0; i < _missiles.Count; i++)
        {
            var m = _missiles[i];
            if (m.SectorId == sector && (everyone || m.Team != team) && m.MissileId != directHit)
                DamageMissile(m, power * Left(m.Pos, WeaponDefs[m.WeaponId].HitRadius), tick, w);
        }

        if (!_shipGrid.TryGetValue(sector, out var shipGrid))
            return;
        // Ships are filed under the cell of their middle, so a blast that counts from their surface looks one further.
        float reach = w.BlastRadius + World.GridCell;
        int x0 = World.CellOf(hitPos.X - reach),
            x1 = World.CellOf(hitPos.X + reach);
        int y0 = World.CellOf(hitPos.Y - reach),
            y1 = World.CellOf(hitPos.Y + reach);
        int z0 = World.CellOf(hitPos.Z - reach),
            z1 = World.CellOf(hitPos.Z + reach);
        for (int cx = x0; cx <= x1; cx++)
        for (int cy = y0; cy <= y1; cy++)
        for (int cz = z0; cz <= z1; cz++)
        {
            if (!shipGrid.TryGetValue((cx, cy, cz), out var shipsInCell))
                continue;
            foreach (var s in shipsInCell)
            {
                if (!s.Alive || s.ShipId == directHit || (!everyone && (s.Team == team || s.IsPod)))
                    continue;
                float size = World.ShipHull(s.Class, s.IsPod)?.BoundingRadius ?? World.ShipRadius;
                // The end-of-step death pass resolves 0 health.
                ApplyDamage(s, power * Left(s.State.Pos, size), tick, w, attackerClientId, attackerShipId);
            }
        }

        // The share of the splash a target of this size takes there.
        float Left(Vec3 pos, float size) => WeaponRules.BlastLeft((pos - hitPos).Length() - size, w.BlastRadius);
    }

    // Find the enemy base this lock id refers to: `lockId` must decode (GameContent.BaseIdOf) to a
    // base on the OTHER team, in the ship's sector, still standing (BaseHealth > 0). Used by both
    // UpdateLock (ship-issued base locks) and StepMissiles (in-flight missile aim-point/collision).
    private bool TryGetLockableBase(ulong lockId, byte team, uint sectorId, out int baseIndex)
    {
        ulong id = GameContent.BaseIdOf(lockId);
        for (int i = 0; i < World.Bases.Count; i++)
        {
            var b = World.Bases[i];
            if (b.Id == id && b.Team != team && b.SectorId == sectorId && World.BaseHealth[i] > 0f)
            {
                baseIndex = i;
                return true;
            }
        }
        baseIndex = -1;
        return false;
    }
}
