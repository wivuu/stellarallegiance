using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SimServer.Assets;
using SimServer.Content;
using StellarAllegiance.Shared;
using static StellarAllegiance.Shared.Vec3;

namespace SimServer.Sim;

// Primary (gun) fire and the projectile-resolution pipeline behind it: the per-mount cadence gate
// (TryFire), the per-bolt analytic first-entry cast over the sector grid (FireBolt), the base-damage
// sink + win-condition/match-end latch both projectile paths feed (ApplyBaseDamage), the deferred
// shot ring that applies a bolt at its impact tick (ResolveDueShots), and the shared ray/ship-grid
// helpers (FirstEntryTime / CellsAlongRay / RebuildShipGrid) the missile and vision passes also use.
// Split out of Simulation.cs on 2026-09-09 — a pure move: no behaviour, order, or signature change.

public sealed partial class Simulation
{
    // ---- Firing (module TryFire: analytic first-entry solve over grid ray walk) ----

    private void TryFire(ShipSim ship, uint tick)
    {
        var muzzles = ship.Class < ClassMuzzles.Length ? ClassMuzzles[ship.Class] : System.Array.Empty<Muzzle>();
        if (muzzles.Length == 0)
            return; // no authored weapon hardpoint ⇒ this hull doesn't fire (e.g. a pod)

        // Primary fire is the GUNS, and each gun mount gates on its OWN cadence (mixed loadouts):
        // FireCadence.MountFires is THE shared eligibility rule — the client derives WHICH mounts
        // fired at a replicated LastFireTick by replaying it against a per-ship shadow, so the
        // wire carries no per-mount data. TryGetValue skips an empty/unbound mount (WeaponId ==
        // HardpointDef.NoWeapon never resolves); missile racks have their own cadence in
        // TryFireMissile. IMPORTANT: the loop still visits every weapon hardpoint and KEEPS the
        // array index as `barrel` (the per-barrel spread seed) — skipped slots consume their
        // index, so gun seeds stay aligned with the client (SpawnBoltFor/PredictionController)
        // regardless of where racks or emptied slots sit in the array.
        //
        // Eligibility is cadence AND the resource gate (equipment PR, shared/ShipResources.cs): a
        // cadence-ready mount fires only if TrySpendShot covers its EnergyPerShot / AmmoPerShot from
        // the ship's pools, in barrel declaration order (an earlier mount can starve a later one).
        // A BLOCKED mount does not stamp MountLastFire — it stays ready and fires on the first tick
        // the pools allow. A client replaying a row whose LastFireTick == LastInputTick runs this same
        // loop on the row's Pools (the pools this fire phase started with), so it knows exactly which
        // mounts fired without any per-mount wire data.
        bool fired = false;
        for (byte barrel = 0; barrel < muzzles.Length; barrel++)
        {
            if (!WeaponDefs.TryGetValue(WeaponIdAt(ship, barrel), out var w) || !w.Kind.IsGun())
                continue; // empty/unbound mount, or a rack (fired by Firing2, not primary fire)
            ship.MountLastFire ??= new uint[muzzles.Length];
            if (!FireCadence.MountFires(tick, ship.MountLastFire[barrel], w.FireIntervalTicks))
                continue;
            if (!SpendShot(ship, w))
                continue; // out of energy / ammo: no shot, no stamp
            ship.MountLastFire[barrel] = tick;
            FireBolt(ship, tick, w, muzzles[barrel], barrel, ship.OwnerClientId);
            fired = true;
        }
        if (fired)
            ship.LastFireTick = tick; // wire stamp: "a gun fired this tick" — clients derive which
    }

    // Crew-served TURRET fire (v42 crews slice 2) — the gunners' half of Pass A, run right after the
    // pilot's TryFire for every ship that flies a bound crew. Each manned station reads its gunner's
    // HELD input (Simulation.Crew.cs): turret aim is CLIENT-AUTHORITATIVE, so the gun simply goes
    // where the gunner says it is — the only thing done to the aim is the SHARED TurretAim.Clamp
    // into the station's arc (so a stale or forged aim can never fire through the hull). No traverse,
    // no wind-up: the station's slew SPEED is the cap the gunner's own client puts on how fast its
    // look may turn. While Firing is held the station fires on its OWN cadence along that same aim,
    // which is what TurretAim[slot] (and so TurretRecord.Aim) carries to every other client.
    //
    // Two invariants:
    //   - A turret bolt is credited to the GUNNER, not the captain (FireBolt's attackerClientId), so
    //     a kill scores on the pilot who actually pulled the trigger.
    //   - It NEVER stamps ship.LastFireTick / ship.MountLastFire. Those two drive the client's
    //     PILOT-bolt rebuild; a turret bolt is rebuilt from its own TurretRecord instead, and its
    //     spread seed is TurretAim.SpreadBarrel (0x80 | hp index), disjoint from the pilot's barrels.
    private void TryFireTurrets(ShipSim s, uint tick)
    {
        if (s.CrewSeats is not { } seats || s.TurretAim is not { } aims || s.TurretLastFire is not { } stamps)
            return;
        var stations = StationsOf(s.Class);
        int n = Math.Min(Math.Min(seats.Length, stations.Length), Math.Min(aims.Length, stamps.Length));
        for (int slot = 0; slot < n; slot++)
        {
            int gunner = seats[slot];
            if (gunner < 0 || !_turretHeld.TryGetValue(gunner, out var held))
                continue; // unmanned, or a gunner who has sent nothing yet: the gun HOLDS its aim

            var st = stations[slot];
            Vec3 aim = TurretAim.Clamp(st.Zenith, held.Aim);
            if (
                MathF.Abs(aim.X - aims[slot].X) > TurretAimEpsilon
                || MathF.Abs(aim.Y - aims[slot].Y) > TurretAimEpsilon
                || MathF.Abs(aim.Z - aims[slot].Z) > TurretAimEpsilon
            )
                s.TurretDirty = true;
            aims[slot] = aim;
            if (!held.Firing)
                continue;

            // The station's EFFECTIVE gun: the captain's resolved swap, else the authored one (the
            // same value AuthoredTurretIds(s.Class)[slot] carries — both read this hardpoint's def).
            uint wid = s.TurretWeaponIds is { } ids && slot < ids.Length ? ids[slot] : st.WeaponId;
            if (!WeaponDefs.TryGetValue(wid, out var w) || !w.Kind.IsGun())
                continue; // an emptied / non-bolt station fires nothing
            if (!FireCadence.MountFires(tick, stamps[slot], w.FireIntervalTicks))
                continue; // the server's cadence is the ONLY debounce — held input replays every tick
            // The stations draw on the SAME pools as the pilot's barrels, after them (Pass A calls
            // TryFire first): a dry ship's turrets stop too, and a blocked station doesn't stamp.
            if (!SpendShot(s, w))
                continue;
            FireBolt(s, tick, w, new Muzzle(st.Off, aim, wid), TurretAim.SpreadBarrel(st.HpIndex), gunner);
            stamps[slot] = tick;
            s.LastTurretFireTick = tick;
            s.TurretDirty = true;
        }
    }

    // How far a clamped aim must move before it is worth a MsgTurrets record (a unit vector, so this
    // is ~0.006°) — the gunner's mouse jitters every tick and the stream is per-client.
    private const float TurretAimEpsilon = 1e-4f;

    // The resource gate for ONE cadence-ready gun shot (shared ShipResources.TrySpendShot): deducts
    // the weapon's energy + ammo cost from the ship's live pools when both are covered, else changes
    // nothing and returns false. The test kill-switches zero a cost rather than skipping the call, so
    // the gate's ordering is identical either way.
    private bool SpendShot(ShipSim ship, WeaponDef w) =>
        ShipResources.TrySpendShot(
            ref ship.Pools,
            EnergyEnabled ? w.EnergyPerShot : 0f,
            AmmoEnabled ? w.AmmoPerShot : (ushort)0
        );

    // Cast one shot from a single muzzle: spawn it at the hardpoint, walk the spatial grid for the
    // first hull/base/rock it enters, and queue the damage at the impact tick. The bolt direction
    // is seeded by (ShipId, fire tick, barrel), so the client renders the same bolt from the same
    // muzzle and the per-barrel scatter agrees on both sides.
    // attackerClientId is the PILOT the hit is credited to: the ship's owner for the pilot's own
    // guns, the seated GUNNER for a crew-served turret (-1 = a PIG / nobody).
    //
    // A BEAM is the same cast with everything standing still: the ray covers its whole range in "time" 1, ignores
    // the speed of its own ship and of its targets, and lands on the next tick, the earliest the ring allows.
    // A beam that kills the ship it hits goes on through it to whatever is behind, losing power only with distance (BeamPower).
    private void FireBolt(ShipSim ship, uint tick, WeaponDef w, in Muzzle muzzle, byte barrel, int attackerClientId)
    {
        w = TeamGun(ship.Team, w);
        _beamKills.Clear();
        while (CastShot(ship, tick, w, muzzle, barrel, attackerClientId) is { } killed)
            _beamKills.Add(killed);
    }

    // A gun as `team` fires it, range upgrades included (WeaponRules.Boosted). The client resolves its shots
    // through the same rule (DefRegistry.TeamGun).
    private WeaponDef TeamGun(byte team, WeaponDef w)
    {
        float speed = TeamAttr(team, Allegiance.Factions.Model.GameAttribute.AmmoSpeed);
        float life = TeamAttr(team, Allegiance.Factions.Model.GameAttribute.EnergyLifespan);
        if (speed == 1f && life == 1f)
            return w;
        var key = (w.WeaponId, speed, life);
        if (!_boostedGuns.TryGetValue(key, out var gun))
            _boostedGuns[key] = gun = w.Boosted(speed, life);
        return gun;
    }

    private readonly Dictionary<(uint weapon, float speed, float life), WeaponDef> _boostedGuns = new();

    // The ships the beam being fired has already gone through.
    private readonly HashSet<ulong> _beamKills = new();

    // One cast to the first thing hit. Returns the ship a beam kills on the way, else null.
    private ulong? CastShot(ShipSim ship, uint tick, WeaponDef w, in Muzzle muzzle, byte barrel, int attackerClientId)
    {
        Vec3 fwd = ship.State.Rot.Rotate(muzzle.Dir);
        Vec3 shotDir = FlightModel.SpreadDirection(fwd, w.SpreadRad, ship.ShipId, tick, barrel);
        Vec3 mp = ship.State.Pos + ship.State.Rot.Rotate(muzzle.Off);
        bool beam = w.Kind == WeaponKind.Beam;
        Vec3 mv = beam ? shotDir * w.BeamRange : shotDir * w.ProjectileSpeed + ship.State.Vel;

        float maxT = beam ? 1f : w.ProjectileLifeTicks * FlightModel.Dt;
        float bestT = maxT;
        ulong targetShip = 0;
        int targetBase = -1;
        ulong targetProbe = 0;

        // A bolt that can't damage bases passes through them; a beam always stops at one.
        if (w.CanDamageBase || beam)
        {
            for (int i = 0; i < World.Bases.Count; i++)
            {
                var b = World.Bases[i];
                bool target = w.CanDamageBase && b.Team != ship.Team;
                if (b.SectorId != ship.SectorId || (!target && !beam))
                    continue;
                bool hit = World.BaseHullOf(b.BaseTypeId) is not null
                    ? BaseHullsRayEntry(b, mp, mv, World.ProjectileRadius, bestT, out float t)
                    : FirstEntryTime(
                        mp,
                        mv,
                        b.Pos,
                        default,
                        World.BaseRadiusOf(b.BaseTypeId) + World.ProjectileRadius,
                        bestT,
                        out t
                    );
                if (hit && t < bestT)
                {
                    bestT = t;
                    targetBase = target ? i : -1;
                    targetShip = 0;
                }
            }
        }

        var shipGrid = _shipGrid.TryGetValue(ship.SectorId, out var sg) ? sg : null;
        var rockGrid = World.RockGrid(ship.SectorId);
        foreach (var cell in CellsAlongRay(mp, mv, bestT))
        {
            if (shipGrid is not null && shipGrid.TryGetValue(cell, out var shipsInCell))
            {
                foreach (var s in shipsInCell)
                {
                    if (!s.Alive || _beamKills.Contains(s.ShipId))
                        continue;
                    // A HEALING gun (ER Nanite) targets SAME-team ships (to heal them) and skips the
                    // shooter itself; a normal gun targets the ENEMY and skips friendlies. Enemy hits by
                    // a heal bolt are a pure client-side spark (zero server effect), so the server simply
                    // never targets them here — the heal path can only ever resolve on a friendly.
                    if (w.IsHealing ? (s.Team != ship.Team || s.ShipId == ship.ShipId) : s.Team == ship.Team)
                        continue;
                    Vec3 drift = beam ? default : s.State.Vel;
                    var body = World.ShipHull(s.Class, s.IsPod);
                    if (body is World.ShipBody sb)
                    {
                        // Bounding-sphere pre-test (accounts for the ship's drift via its velocity),
                        // then the ship's convex hull. The hull is static at the ship's current pose
                        // for the bolt's short flight; the ship's linear drift is folded into the ray
                        // by using the bolt-relative velocity (mv − ship velocity), exactly as the
                        // sphere FirstEntryTime uses the relative velocity.
                        float br = sb.BoundingRadius + World.ProjectileRadius;
                        if (!FirstEntryTime(mp, mv, s.State.Pos, drift, br, bestT, out _))
                            continue;
                        Vec3 vrel = mv - drift;
                        if (
                            HullRayEntry(
                                sb.Hull,
                                s.State.Pos,
                                s.State.Rot,
                                1f,
                                mp,
                                vrel,
                                World.ProjectileRadius,
                                bestT,
                                out float th
                            )
                            && th < bestT
                        )
                        {
                            bestT = th;
                            targetShip = s.ShipId;
                            targetBase = -1;
                        }
                    }
                    else
                    {
                        float r = World.ShipRadius + World.ProjectileRadius;
                        if (FirstEntryTime(mp, mv, s.State.Pos, drift, r, bestT, out float t) && t < bestT)
                        {
                            bestT = t;
                            targetShip = s.ShipId;
                            targetBase = -1;
                        }
                    }
                }
            }
            if (rockGrid.TryGetValue(cell, out var rocks))
            {
                foreach (var a in rocks)
                {
                    // Resolution radius = the rock's CURRENT (mined-down) surface; a mined He3 rock
                    // stops a bolt only at its live shell. The broad-phase pre-test stays at the SPAWN
                    // radius (conservative — rocks only shrink, so it never rejects a real hit; the hull
                    // path below tests the live-scaled body, the sphere fallback tests the live `r`).
                    float r = World.RockCurrentRadius(a.Id) * World.AsteroidCollisionScale + World.ProjectileRadius;
                    if (!FirstEntryTime(mp, mv, a.Pos, default, a.Radius + World.ProjectileRadius, bestT, out _))
                        continue;
                    bool hit = World.RockBodies.TryGetValue(a.Id, out var body)
                        ? HullRayEntry(
                            body.Hull,
                            a.Pos,
                            body.Rot,
                            body.Scale,
                            mp,
                            mv,
                            World.ProjectileRadius,
                            bestT,
                            out float t
                        )
                        : FirstEntryTime(mp, mv, a.Pos, default, r, bestT, out t);
                    if (hit && t < bestT)
                    {
                        bestT = t;
                        targetShip = 0;
                        targetBase = -1; // stopped by a rock
                    }
                }
            }
        }

        // Alephs are solid barriers to weapon fire: a gate mouth absorbs a bolt with no damage target.
        // The mouth's known extent is its warp-trigger radius (a ship warps at that distance, so it
        // never reaches the barrier — only projectiles are stopped). Few gates per sector, not in any
        // grid → a linear scan (like the probe scan below) is cheap and replay-deterministic in list
        // order. A closer aleph hit wins and clears any target.
        float alephR = _mech.AlephTriggerRadius + World.ProjectileRadius;
        for (int i = 0; i < World.Alephs.Count; i++)
        {
            var g = World.Alephs[i];
            if (g.SectorId != ship.SectorId)
                continue;
            if (FirstEntryTime(mp, mv, g.Pos, default, alephR, bestT, out float at) && at < bestT)
            {
                bestT = at;
                targetShip = 0;
                targetBase = -1;
                targetProbe = 0; // stopped by an aleph
            }
        }

        // Deployed enemy probes are destructible: a stationary hit-sphere scan (probes are few and
        // not in the ship grid, so a linear scan is cheap and stays replay-deterministic in list
        // order). A closer probe hit wins and clears any ship/base target.
        for (int i = 0; i < _probes.Count && !w.IsHealing; i++) // a healing gun never targets enemy probes
        {
            var p = _probes[i];
            if (p.SectorId != ship.SectorId || p.Team == ship.Team || p.Health <= 0f)
                continue;
            float pr = (WeaponDefs.TryGetValue(p.WeaponId, out var pw) ? pw.ProbeHitRadius : 0f) + World.ProjectileRadius;
            if (pr > World.ProjectileRadius && FirstEntryTime(mp, mv, p.Pos, default, pr, bestT, out float pt) && pt < bestT)
            {
                bestT = pt;
                targetProbe = p.ProbeId;
                targetShip = 0;
                targetBase = -1;
            }
        }

        if (targetShip != 0 || targetBase >= 0 || targetProbe != 0)
        {
            uint resolveTicks = beam ? 1u : Math.Max(1u, (uint)MathF.Ceiling(bestT / FlightModel.Dt));
            // GunDamage: scale by the shooter team's multiplier. Applies to healing bolts
            // too — Iron's better guns heal harder (ApplyHeal reads this same Damage field as heal power),
            // consistent + simpler than a separate heal path. Bakes into PendingShot so the base-damage
            // path (ApplyBaseDamage via shot.Damage) inherits it as well.
            float dmg = w.Damage * TeamAttr(ship.Team, Allegiance.Factions.Model.GameAttribute.GunDamage);
            if (beam)
                dmg *= w.BeamPower(bestT * w.BeamRange);
            _shotRing[(tick + resolveTicks) % ShotRingSize]
                .Add(new PendingShot(targetShip, targetBase, dmg, w, targetProbe, attackerClientId));
            if (
                beam
                && !w.IsHealing
                && targetShip != 0
                && _ships.TryGetValue(targetShip, out var hit)
                && w.Kills(dmg, hit.ShieldPart, ShieldsEnabled ? hit.Shield : 0f, HullDefFor(hit), hit.Health)
            )
                return targetShip;
        }
        return null;
    }

    // The BaseDef for a live base's type (garrison 0, outpost 1, …); null if the content has none.
    private Dictionary<byte, BaseDef>? _baseDefByType;

    private BaseDef? BaseDefForType(byte typeId)
    {
        if (_baseDefByType is null)
        {
            _baseDefByType = new Dictionary<byte, BaseDef>();
            foreach (var d in Content.Bases)
                _baseDefByType[d.BaseTypeId] = d;
        }
        return _baseDefByType.TryGetValue(typeId, out var def) ? def : null;
    }

    // A base type is a win-condition ("headquarters") base when its def carries WinCondition (the
    // `start` ability — only the garrison, in stock content). A team loses when ALL its WinCondition
    // bases are destroyed; a forward base (outpost) at 0 HP never ends the match.
    private bool IsWinConditionBase(byte typeId) => BaseDefForType(typeId)?.WinCondition ?? false;

    // Does `team` still hold a live WinCondition base (optionally excluding one index)?
    private bool TeamHasAliveWinBase(byte team, int excludeIndex)
    {
        for (int i = 0; i < World.Bases.Count; i++)
            if (
                i != excludeIndex
                && World.Bases[i].Team == team
                && World.BaseHealth[i] > 0f
                && IsWinConditionBase(World.Bases[i].BaseTypeId)
            )
                return true;
        return false;
    }

    // Apply damage to a base (health floor at 0), flag it as changed/dirty, and — when a team's LAST
    // win-condition (headquarters) base drops to 0 — latch the match end (winner = the OTHER team) and
    // schedule the return-to-lobby. Destroying a forward base (outpost) removes it from play but never
    // ends the match. Shared by the bolt path (ResolveDueShots) and missile detonation (StepMissiles).
    // attackerClientId is the pilot behind the hit (-1 = a PIG / nobody): it stamps base kill credit
    // exactly the way ApplyDamage stamps a hull's, and the killing blow is scored below.
    private void ApplyBaseDamage(int baseIndex, float damage, uint tick, WeaponDef by, int attackerClientId = -1)
    {
        damage *= by.Against(BaseDefForType(World.Bases[baseIndex].BaseTypeId)?.DefenseType ?? WeaponRules.PlainDefense);
        if (damage <= 0f)
            return; // this weapon does nothing to this kind of station
        bool wasAlive = World.BaseHealth[baseIndex] > 0f;
        float hp = MathF.Max(0f, World.BaseHealth[baseIndex] - damage);
        World.BaseHealth[baseIndex] = hp;
        Events.BasesChanged = true;
        _matchDirty = true;
        // Kill credit for structures, keyed by the base's STABLE Id (World.Bases grows mid-match and
        // the whole World is swapped at StartMatch, so an index is not a durable key).
        if (attackerClientId >= 0)
            _baseLastHit[World.Bases[baseIndex].Id] = (attackerClientId, tick);
        if (hp <= 0f && wasAlive && Phase != PhaseEnded)
        {
            byte loser = World.Bases[baseIndex].Team;
            // Score the killing blow BEFORE the latch below: ScoreBaseKill guards on Phase ==
            // PhaseActive, and the garrison whose loss ENDS the match must still count.
            ScoreBaseKill(baseIndex, tick);
            // Only the loss of a team's FINAL win-condition base ends the match.
            if (IsWinConditionBase(World.Bases[baseIndex].BaseTypeId) && !TeamHasAliveWinBase(loser, baseIndex))
            {
                Winner = (byte)(loser == 0 ? 1 : 0);
                Phase = PhaseEnded;
                JustEnded = true;
                _returnToLobbyAtTick = tick + EndedToLobbyTicks;
                _endTeardownPending = true; // next Step despawns the world (we are mid-pass here)
            }
        }
    }

    private void ResolveDueShots(uint tick)
    {
        var due = _shotRing[tick % ShotRingSize];
        foreach (var shot in due)
        {
            if (shot.TargetProbeId != 0)
            {
                // The probe may have expired/been killed since the bolt was queued — skip if gone.
                if (FindDamageableProbe(shot.TargetProbeId) is { } probe)
                    DamageProbe(probe, shot.Damage, tick, shot.Weapon);
            }
            else if (shot.BaseIndex >= 0)
            {
                ApplyBaseDamage(shot.BaseIndex, shot.Damage, tick, shot.Weapon, shot.AttackerClientId);
            }
            else if (_ships.TryGetValue(shot.TargetShipId, out var s) && s.Alive)
            {
                if (shot.Weapon.IsHealing)
                    // ER Nanite: FireBolt only ever queues a heal shot against a same-team ship, so
                    // restore hull here (clamp/no-shield inside ApplyHeal). Damage is the heal power.
                    ApplyHeal(s, shot.Damage, shot.Weapon);
                else
                    // Apply damage only; the end-of-step death/dock pass detects 0 health and
                    // ejects the pod / frees the slot — one death path, like the module.
                    ApplyDamage(s, shot.Damage, tick, shot.Weapon, shot.AttackerClientId);
            }
        }
        due.Clear();
    }

    private static bool FirstEntryTime(
        Vec3 shotPos,
        Vec3 shotVel,
        Vec3 targetPos,
        Vec3 targetVel,
        float radius,
        float maxT,
        out float t
    )
    {
        Vec3 d = targetPos - shotPos;
        Vec3 vrel = targetVel - shotVel;
        float a = vrel.LengthSquared();
        float b = 2f * Dot(d, vrel);
        float c = d.LengthSquared() - radius * radius;

        if (c <= 0f)
        {
            t = 0f;
            return true;
        }
        if (a < 1e-6f)
        {
            if (b >= -1e-6f)
            {
                t = 0f;
                return false;
            }
            t = -c / b;
        }
        else
        {
            float disc = b * b - 4f * a * c;
            if (disc < 0f)
            {
                t = 0f;
                return false;
            }
            t = (-b - MathF.Sqrt(disc)) / (2f * a);
            if (t < 0f)
            {
                t = 0f;
                return false;
            }
        }
        return t <= maxT;
    }

    private IEnumerable<(int, int, int)> CellsAlongRay(Vec3 start, Vec3 vel, float maxT)
    {
        _rayCells.Clear();
        float dist = vel.Length() * maxT;
        int steps = Math.Max(1, (int)MathF.Ceiling(dist / World.GridCell));
        for (int i = 0; i <= steps; i++)
        {
            Vec3 p = start + vel * (maxT * i / steps);
            int cx = World.CellOf(p.X),
                cy = World.CellOf(p.Y),
                cz = World.CellOf(p.Z);
            for (int dx = -1; dx <= 1; dx++)
            for (int dy = -1; dy <= 1; dy++)
            for (int dz = -1; dz <= 1; dz++)
            {
                var key = (cx + dx, cy + dy, cz + dz);
                if (_rayCells.Add(key))
                    yield return key;
            }
        }
    }

    private void RebuildShipGrid()
    {
        _shipGrid.Clear();
        foreach (var s in _order)
        {
            if (!s.Alive)
                continue;
            if (!_shipGrid.TryGetValue(s.SectorId, out var grid))
                _shipGrid[s.SectorId] = grid = new Dictionary<(int, int, int), List<ShipSim>>();
            var key = (World.CellOf(s.State.Pos.X), World.CellOf(s.State.Pos.Y), World.CellOf(s.State.Pos.Z));
            if (!grid.TryGetValue(key, out var cell))
                grid[key] = cell = new List<ShipSim>();
            cell.Add(s);
        }
    }
}
