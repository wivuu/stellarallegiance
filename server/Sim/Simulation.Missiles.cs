using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SimServer.Assets;
using SimServer.Content;
using StellarAllegiance.Shared;
using static StellarAllegiance.Shared.Vec3;

namespace SimServer.Sim;

// Guided missiles: lock acquisition from the pilot's requested target (UpdateLock, including the
// being-locked threat warning), rack launch (TryFireMissile), the seeker/chaff substitution seam,
// turn-rate pursuit + segment sweep + detonation (StepMissiles), warhead splash (ApplyBlast), and the
// base-lock lookup shared by both (TryGetLockableBase).
// Split out of Simulation.cs on 2026-09-09 — a pure move: no behaviour, order, or signature change.

public sealed partial class Simulation
{
    // ---- Guided missiles (server-authoritative lock + launch + turn-rate pursuit) ----

    // Advance this ship's missile lock timer from its input's LockTargetId. A hull with no rack
    // never locks (early out). A valid target (alive enemy ship — NOT a pod — in the same sector,
    // within LockRange, inside the LockAngle nose cone) advances progress; anything else resets it.
    // Progress reaching LockTicks latches Locked. Also bakes the wire LockState byte.
    private void UpdateLock(ShipSim ship, in ShipInputState input, uint tick)
    {
        if (MissileMountFor(ship) is not (_, WeaponDef w))
            return; // no effective launcher on this ship (none authored, or rack emptied) — never locks

        if (w.GateFuseTicks > 0)
        {
            // A gate bomb picks its own target: the gate nearest the ship's nose. Turning to another starts over.
            ulong gate = GateAhead(ship, w);
            if (gate != ship.LockTargetId)
                ship.LockProgress = 0;
            ship.LockTargetId = gate;
            Advance(gate != 0);
            return;
        }

        ship.LockTargetId = input.LockTargetId; // mirror the client's requested target
        bool valid = false;
        ShipSim? threatTarget = null; // the ship being locked (A2 being-locked warning), if any
        if (GameContent.IsBaseLock(input.LockTargetId))
        {
            // Base lock: only a CanDamageBase weapon may lock a base at all (D3); otherwise
            // reuse the exact same range/cone test as a ship target, aimed at the base's pos.
            if (w.CanDamageBase && TryGetLockableBase(input.LockTargetId, ship.Team, ship.SectorId, out int bi))
            {
                Vec3 to = World.Bases[bi].Pos - ship.State.Pos;
                float d = to.Length();
                if (d > 1e-4f && d <= w.LockRange)
                {
                    Vec3 nose = ship.State.Rot.Rotate(new Vec3(0f, 0f, 1f));
                    if (Dot(nose, to * (1f / d)) >= MathF.Cos(w.LockAngleRad))
                        valid = true;
                }
            }
        }
        else if (
            input.LockTargetId != 0
            && _ships.TryGetValue(input.LockTargetId, out var t)
            && t.Alive
            && t.Team != ship.Team
            && !t.IsPod // locking a helpless pod is bad feel — pods are never lockable
            && t.SectorId == ship.SectorId
            // Fog of war: only a RADAR-detected foe is lockable (eyeball-tier / ghosts are not). An
            // in-flight missile keeps tracking a target that later fogs out — this gates ACQUISITION.
            && TeamRadarSees(ship.Team, t.ShipId)
        )
        {
            Vec3 to = t.State.Pos - ship.State.Pos;
            float d = to.Length();
            if (d > 1e-4f && d <= w.LockRange)
            {
                Vec3 nose = ship.State.Rot.Rotate(new Vec3(0f, 0f, 1f));
                if (Dot(nose, to * (1f / d)) >= MathF.Cos(w.LockAngleRad))
                {
                    valid = true;
                    threatTarget = t; // resolve its warning below, after ship.Locked updates this tick
                }
            }
        }

        Advance(valid);

        // Being-locked warning (A2): raise the threat state on the TARGET ship so its wire record
        // carries the amber (locking) / red (locked) flag bits. Uses the freshly-updated ship.Locked
        // so the red banner fires the same tick the lock completes. A completed lock wins over a
        // merely-progressing one from another attacker (max, not overwrite). Base locks never warn.
        if (threatTarget is not null)
            threatTarget.ThreatLockState = ship.Locked ? (byte)2 : Math.Max(threatTarget.ThreatLockState, (byte)1);

        // One tick of the timer, and the wire byte that shows it.
        void Advance(bool onTarget)
        {
            ship.LockProgress = onTarget ? ship.LockProgress + 1 : 0;
            ship.Locked = onTarget && ship.LockProgress >= w.LockTicks;
            uint pct = w.LockTicks > 0 ? Math.Min(100u, ship.LockProgress * 100u / w.LockTicks) : 100u;
            ship.LockState = (byte)((ship.Locked ? 0x80 : 0) | (int)pct);
        }
    }

    // The lock id of the gate closest to the ship's nose that a gate bomb could lock onto from here, or 0.
    private ulong GateAhead(ShipSim ship, WeaponDef w)
    {
        Vec3 nose = ship.State.Rot.Rotate(new Vec3(0f, 0f, 1f));
        float best = MathF.Cos(w.LockAngleRad);
        ulong found = 0;
        foreach (var g in World.Alephs)
        {
            if (g.SectorId != ship.SectorId)
                continue;
            Vec3 to = g.Pos - ship.State.Pos;
            float d = to.Length();
            if (d <= 1e-4f || d > w.LockRange)
                continue;
            float along = Dot(nose, to * (1f / d));
            if (along < best)
                continue;
            best = along;
            found = GameContent.GateLockId(g.Id);
        }
        return found;
    }

    // ---- Gate blasts (the Aleph Resonator) ----

    // A gate a resonator has flown into: at AtTick both of its mouths blow up. The gate itself stays open throughout.
    private readonly record struct GateBlast(
        uint AtTick,
        World.Gate Gate,
        WeaponDef Weapon,
        byte Team,
        int OwnerClientId,
        ulong OwnerShipId
    );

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
            Mouth(b.Gate.SectorId, b.Gate.Pos);
            Mouth(b.Gate.DestSectorId, b.Gate.PartnerPos);
            if (due)
                _gateBlasts.RemoveAt(i--);

            void Mouth(uint sector, Vec3 pos)
            {
                Events.GateBlasts.Add((sector, pos, b.Weapon.BlastRadius, (byte)((b.AtTick - tick) / FlightModel.TickRate)));
                if (!due)
                    return;
                float scale = TeamAttr(b.Team, Allegiance.Factions.Model.GameAttribute.MissileDamage);
                ApplyBlast(b.Team, b.OwnerClientId, b.OwnerShipId, b.Weapon, scale, pos, 0, tick, sector);
            }
        }
    }

    // Secondary fire (Firing2): launch one missile from the rack when armed and off cooldown.
    // A lock is NOT required — unlocked launches are dumbfire (no target, ballistic straight
    // out of the tube); a completed lock makes the round guided. Spawns at the mount
    // hardpoint's world pose (like FireBolt), inheriting ship velocity plus the missile's
    // initial boost along the mount forward. Appended directly to _missiles (safe — Pass A
    // iterates _order, not _missiles). A rack with a launch count fires that many at once, or all it has left.
    private void TryFireMissile(ShipSim ship, uint tick)
    {
        if (MissileMountFor(ship) is not (Muzzle mount, WeaponDef w))
            return; // no effective rack (none authored, or emptied in the hangar)
        if (!ConsumeCargoCharge(ref ship.MissileAmmo, ref ship.LastMissileTick, tick, w))
            return; // empty rack, or still cycling/reloading

        // The gate above took the first round of the salvo; the rest come out of the rack with it.
        int rounds = Math.Min(w.LaunchCount, 1 + ship.MissileAmmo);
        ship.MissileAmmo -= (byte)(rounds - 1);
        for (int i = 0; i < rounds; i++)
            LaunchMissile(ship, mount, w, i, rounds, tick);
    }

    private void LaunchMissile(ShipSim ship, Muzzle mount, WeaponDef w, int index, int rounds, uint tick)
    {
        ulong id = _nextShipId++;
        ship.LastMissileId = id;
        Vec3 fwd = ship.State.Rot.Rotate(mount.Dir);
        if (rounds > 1)
        {
            // Side by side across the rack's spread, each a little off its place so they don't fly in formation.
            float half = w.SpreadRad / rounds;
            float yaw = (2 * index + 1 - rounds + 1.5f * (MinefieldLayout.Hash01(id, 1) - 0.5f)) * half;
            float pitch = 0.2f * (MinefieldLayout.Hash01(id, 2) - 0.5f) * w.SpreadRad;
            Vec3 right = ship.State.Rot.Rotate(new Vec3(1f, 0f, 0f));
            Vec3 up = ship.State.Rot.Rotate(new Vec3(0f, 1f, 0f));
            fwd = NormalizeOr(fwd * MathF.Cos(yaw) + right * MathF.Sin(yaw) + up * MathF.Sin(pitch), fwd);
        }
        Vec3 mp = ship.State.Pos + ship.State.Rot.Rotate(mount.Off);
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
                Vel = ship.State.Vel + fwd * w.ProjectileSpeed, // ProjectileSpeed = InitialSpeed
                // Guided only when the lock completed; LockTargetId alone is just the client's
                // REQUEST (mirrored every tick by UpdateLock) and must not steer a dumbfire.
                TargetShipId = ship.Locked ? ship.LockTargetId : 0,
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

    // Resolve a missile's seeker target — the isolated chaff/flare substitution seam. Returns the
    // homed ship, or null (missile coasts ballistic) when the target is dead / friendly / a pod /
    // in another sector / gone.
    private ShipSim? ResolveSeekerTarget(MissileSim mis)
    {
        if (mis.TargetShipId == 0 || !_ships.TryGetValue(mis.TargetShipId, out var t))
            return null;
        if (!t.Alive || t.Team == mis.Team || t.IsPod || t.SectorId != mis.SectorId)
            return null;
        return t;
    }

    // Step every in-flight missile: steer (turn-rate-limited pure pursuit) + accelerate, sweep this
    // tick's segment for the first enemy ship (skip owner, friendlies, pods), enemy missile or rock, detonate
    // (direct Damage * DirectHitMult on the fuse-triggering ship + ApplyBlast splash around the
    // detonation point) or expire. Deterministic f32 math, no RNG. Between Pass A and Pass C.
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

            // (1) aim point (chaff seam for ships; base-lock resolves to the base's pos, else the
            // missile coasts unguided — D4) → (2) steer + accelerate. ResolveSeekerTarget stays the
            // untouched chaff substitution seam.
            Vec3? aimPos = null;
            bool chaffDetonate = false;
            Vec3 chaffDetonatePos = default;
            // Chaff substitution seam (Track A fills TryChaffAim; the Track-0 stub returns false so a
            // seeker behaves exactly as before). A decoyed missile homes on the puff, and once it
            // reaches the puff `detonateAtChaff` forces a proximity detonation at the chaff position.
            if (TryChaffAim(mis, out Vec3 chaffAim, out bool detonateAtChaff))
            {
                aimPos = chaffAim;
                chaffDetonate = detonateAtChaff;
                chaffDetonatePos = chaffAim;
            }
            else if (GameContent.IsBaseLock(mis.TargetShipId))
            {
                if (TryGetLockableBase(mis.TargetShipId, mis.Team, mis.SectorId, out int aimBase))
                    aimPos = World.Bases[aimBase].Pos;
            }
            else if (GameContent.IsGateLock(mis.TargetShipId))
            {
                foreach (var g in World.Alephs)
                    if (g.Id == GameContent.GateIdOf(mis.TargetShipId) && g.SectorId == mis.SectorId)
                        aimPos = g.Pos;
            }
            else if (ResolveSeekerTarget(mis) is ShipSim tg)
            {
                aimPos = tg.State.Pos;
            }
            float speed = mis.Vel.Length();
            Vec3 dir = speed > 1e-4f ? mis.Vel * (1f / speed) : new Vec3(0f, 0f, 1f);
            if (aimPos is Vec3 ap)
            {
                Vec3 to = ap - mis.Pos;
                float d = to.Length();
                if (d > 1e-4f)
                {
                    float turn =
                        w.MissileTurnRateRad * TeamAttr(mis.Team, Allegiance.Factions.Model.GameAttribute.MissileTurnRate);
                    dir = TurnToward(dir, to * (1f / d), turn * dt);
                }
            }
            float newSpeed = speed + w.MissileAccel * dt;
            if (w.MissileMaxSpeed > 0f && newSpeed > w.MissileMaxSpeed)
                newSpeed = w.MissileMaxSpeed;
            Vec3 vel = dir * newSpeed;
            mis.Vel = vel;

            // Chaff detonation: TryChaffAim reported the missile is now within fuse range of the puff
            // it was decoyed onto — detonate here (splash only; no direct-hit ship) and drop it.
            if (chaffDetonate)
            {
                Detonate(mis, w, chaffDetonatePos, 0, tick);
                continue;
            }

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
                float md = TeamAttr(mis.Team, Allegiance.Factions.Model.GameAttribute.MissileDamage);
                if (w.GateFuseTicks > 0)
                {
                    if (hitGate >= 0)
                        _gateBlasts.Add(
                            new(
                                tick + w.GateFuseTicks,
                                World.Alephs[hitGate],
                                w,
                                mis.Team,
                                mis.OwnerClientId,
                                mis.OwnerShipId
                            )
                        );
                }
                else if (hitShip != 0 && _ships.TryGetValue(hitShip, out var victim) && victim.Alive)
                    ApplyDamage(victim, w.Damage * w.DirectHitMult * md, tick, w, mis.OwnerClientId, mis.OwnerShipId); // end-of-step death pass resolves 0 health
                else if (hitBase >= 0 && w.CanDamageBase)
                    ApplyBaseDamage(hitBase, w.Damage * w.DirectHitMult * md, tick, w, mis.OwnerClientId); // blast never touches the base
                else if (hitRock != 0)
                    DamageRock(hitRock, w.Damage * w.DirectHitMult * md * w.AgainstRock(_rockDefense));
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
    // A warhead's splash is full inside its fuse radius (ProjectileRadius = authored width) and fades with the
    // inverse square beyond it — falloff = (fuse/d)² — measured from the target's middle. A shot's is measured
    // from the target's surface and fades to nothing at the edge (WeaponRules.BlastLeft), and so is a gate bomb's. `directHit` (a ship,
    // probe or missile id) is left out: it already took the hit itself; friendlies/pods never take splash,
    // matching the sweep's no-friendly-fire rule. A gate bomb is the exception: it hits everybody, its own side and
    // pods included, and asteroids. Grid cube query keeps this off the O(ships) path; fixed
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
        bool warhead = w.Kind == WeaponKind.Missile && w.GateFuseTicks == 0;
        float fuseR = w.ProjectileRadius;
        float power = w.BlastPower * scale;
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

        if (everyone && w.AgainstRock(_rockDefense) is > 0f and var vsRock)
            foreach (var cell in World.RockGrid(sector).Values)
            foreach (var rock in cell)
                DamageRock(rock.Id, power * vsRock * Left(rock.Pos, rock.Radius));

        if (!_shipGrid.TryGetValue(sector, out var shipGrid))
            return;
        // Ships are filed under the cell of their middle, so a blast that counts from their surface looks one further.
        float reach = warhead ? w.BlastRadius : w.BlastRadius + World.GridCell;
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
                bool friend = s.Team == team;
                if (!s.Alive || s.ShipId == directHit || (!everyone && (friend || s.IsPod)))
                    continue;
                float size = World.ShipHull(s.Class, s.IsPod)?.BoundingRadius ?? World.ShipRadius;
                // Nobody scores off their own side. The end-of-step death pass resolves 0 health.
                ApplyDamage(
                    s,
                    power * Left(s.State.Pos, size),
                    tick,
                    w,
                    friend ? -1 : attackerClientId,
                    friend ? 0 : attackerShipId
                );
            }
        }

        // The share of the splash a target of this size takes there.
        float Left(Vec3 pos, float size)
        {
            float d = (pos - hitPos).Length();
            if (!warhead)
                return WeaponRules.BlastLeft(d - size, w.BlastRadius);
            return d > w.BlastRadius ? 0f
                : d <= fuseR ? 1f
                : (fuseR / d) * (fuseR / d);
        }
    }

    // Rotate unit `dir` toward unit `desired` by at most `maxRad`. Linear blend + renormalize (a
    // small-angle slerp approximation, exact enough per tick); deterministic f32 (server-only).
    private static Vec3 TurnToward(Vec3 dir, Vec3 desired, float maxRad)
    {
        float dot = Dot(dir, desired);
        if (dot > 1f)
            dot = 1f;
        else if (dot < -1f)
            dot = -1f;
        float ang = MathF.Acos(dot);
        if (ang <= maxRad || ang < 1e-5f)
            return desired;
        float f = maxRad / ang;
        Vec3 blended = dir * (1f - f) + desired * f;
        float n = blended.Length();
        return n > 1e-6f ? blended * (1f / n) : desired;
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
