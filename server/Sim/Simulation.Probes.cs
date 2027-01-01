using System.Collections.Generic;
using StellarAllegiance.Shared;
using static StellarAllegiance.Shared.Vec3;

namespace SimServer.Sim;

// Deployable recon probes (WP5 of the Fog plan). A probe is a passive, STATIONARY vision-sphere
// contributor: TryDeployProbe drops one just behind the deploying ship exactly like
// TryDropChaff/TryDeployMine (ammo + cadence gate mirrors those dispensers, riding the SAME
// cargo/ammo accounting — SeedDispenserAmmo/_dispenserByCargo), and StepProbes expires it after
// its authored lifespan (ProbeLifespanSec).
//
// A probe is a small SOLID collision body — it's the first "deployable" handled by the generic
// Simulation.ResolveDeployableCollisions: a ship bounces off it like a miniature base and takes
// collision damage, and — because it has LOW HP — the impact damages the probe too (DamageProbe),
// so a solid ram (or weapon fire) is enough to kill it; it never needs the base-health system. They are a DESTRUCTIBLE combat target (HitPoints/HitRadius): a bolt or missile
// blast from an enemy team removes one (DamageProbe → gone reason 2). Their vision contribution is
// an unoccluded team vision sphere of ProbeSightRadius,
// folded into Simulation.Vision.cs's existing ViewerSnap list (see CaptureVisionInput) — no new
// code path in the vision worker. They stream to the OWNING team unconditionally, PLUS any enemy
// team that can currently radar-detect them (Simulation.Vision.cs VisibleEnemyProbes → ClientHub
// BuildProbesFor), so an enemy can see what it is allowed to shoot.
//
// An ARMED probe (WeaponRules.IsArmedProbe: a tower drone) also shoots, at the closest enemy its team sees within
// its scanner range (TryFireProbe). Its shots run through the guns' own CastShot, and reach clients as
// Events.ProbeShots → MsgProbeShots.
public sealed partial class Simulation
{
    // A deployed recon probe: stationary from the moment it's dropped (no velocity/integration).
    public sealed class ProbeSim
    {
        public ulong ProbeId;
        public byte Team; // owner team (the vision sphere it grants is team-scoped)
        public uint WeaponId; // probe-kind WeaponDef (ProbeSightRadius/ProbeLifespanSec/ModelName)
        public uint SectorId;
        public Vec3 Pos;
        public uint ExpireAtTick; // deploy tick + ProbeLifespanSec × TickRate
        public float RipcordEnergy; // left for ripcords (WeaponDef.ProbeRipcordEnergy; deploys full, refills in StepProbes)
        public float Health; // remaining hit points (seeded from WeaponDef.HitPoints; 0 = invulnerable)

        // Armed probes only.
        public int OwnerClientId = -1; // the pilot who dropped it, credited with its kills (-1 = a PIG or a layer drone)
        public ulong TargetId; // what that pilot had targeted, for a probe that shoots nothing else
        public uint NextFireTick; // it may shoot from this tick on (deploy tick + ProbeArmTicks at first)
        public int Ammo; // shots left; -1 = endless
        public bool Exposed; // it has shot: enemies in its sector see it whatever its signature
    }

    // Live probes (appended by TryDeployProbe, stepped in StepProbes). Exposed to the hub for the
    // owner-team-only MsgProbes stream.
    private readonly List<ProbeSim> _probes = new();
    public IReadOnlyList<ProbeSim> Probes => _probes;

    // Deploy a stationary recon probe just ahead of the ship (ammo + cadence gated, mirroring
    // TryDropChaff/TryDeployMine's held-input debounce — the SERVER's cadence gate is the only
    // drop-input debounce; we never client-edge-detect). One deploy consumes ONE probe-cargo unit.
    private void TryDeployProbe(ShipSim ship, uint tick)
    {
        // Ammo + cadence/reload gate, shared with the other dispensers and the rack
        // (Simulation.ConsumeDispenserCharge). Returns the buoy's def only once the charge is spent.
        if (!IsArmed(ship, MountKind.Bay, MountKind.BayProbe, tick))
            return;
        if (ConsumeDispenserCharge(ref ship.ProbeAmmo, ship.ProbeWeaponId, ref ship.LastProbeTick, tick) is not WeaponDef w)
            return;

        // Behind the ship's engine (local −Z), clear of the hull — deployed out the back like a
        // dropped buoy. It's a solid collision body (ResolveProbeCollisions), so it ejects far
        // enough back that the deploying ship starts OUTSIDE the probe's collision sphere
        // (ShipRadius + HitRadius + the authored clearance); otherwise dropping one would
        // kick/damage your own ship. It never moves afterward — it sits where dropped for life.
        Vec3 fwd = ship.State.Rot.Rotate(new Vec3(0f, 0f, 1f));
        float hitR = w.HitRadius > 0f ? w.HitRadius : 4f;
        Vec3 pos = ship.State.Pos - fwd * (World.ShipRadius + hitR + _mech.ProbeEjectClearance);

        PlaceProbe(w, ship.Team, ship.SectorId, pos, tick, ship.OwnerClientId, ship.LockTargetId);
    }

    // Put a probe into space, from a ship's dispenser or a layer drone.
    private void PlaceProbe(WeaponDef w, byte team, uint sector, Vec3 pos, uint tick, int ownerClient, ulong target)
    {
        _probes.Add(
            new ProbeSim
            {
                ProbeId = _nextShipId++,
                Team = team,
                WeaponId = w.WeaponId,
                SectorId = sector,
                Pos = pos,
                ExpireAtTick = tick + w.ProbeLifeTicks(),
                RipcordEnergy = w.ProbeRipcordEnergy,
                Health = w.HitPoints, // 0 = authored-invulnerable (no combat target this deploy)
                OwnerClientId = ownerClient,
                TargetId = target,
                NextFireTick = tick + w.ProbeArmTicks,
                Ammo = w.ProbeAmmo,
            }
        );
        Events.ProbesChanged = true;
    }

    // Apply damage to a live probe: a bolt or missile blast by weapon `by`, scaled by the damage table, or a
    // ship ramming it (null). At/below zero health the probe is removed and a gone reason-2 (destroyed) is
    // queued for broadcast. A 0-health (invulnerable) probe never
    // reaches this path — the shooter's target scan skips it. Sim-thread only (called from the shot
    // resolution / missile passes, exactly where ship/base damage is applied).
    private void DamageProbe(ProbeSim p, float dmg, uint tick, WeaponDef? by = null)
    {
        if (p.Health <= 0f)
            return; // invulnerable — should not have been targeted
        if (by is not null && WeaponDefs.TryGetValue(p.WeaponId, out var probe))
            dmg *= by.Against(probe.DefenseType);
        p.Health -= dmg;
        if (p.Health > 0f)
            return;
        int idx = _probes.IndexOf(p);
        if (idx < 0)
            return; // already removed this step (e.g. a second bolt resolving the same tick)
        _probes.RemoveAt(idx);
        Events.ProbeGone.Add((p.ProbeId, 2, p.Team, p.SectorId, p.Pos));
        Events.ProbesChanged = true;
    }

    // Find a live, damageable (Health > 0) probe by id — used by the shot/missile resolution passes to
    // resolve a queued probe hit (the probe may already be gone by resolution time; caller skips null).
    private ProbeSim? FindDamageableProbe(ulong id)
    {
        for (int i = 0; i < _probes.Count; i++)
            if (_probes[i].ProbeId == id && _probes[i].Health > 0f)
                return _probes[i];
        return null;
    }

    // Whether a probe id is still live (any health, incl. invulnerable 0-health probes) — used by the
    // vision apply to prune a stale enemy-visibility id whose probe expired during the compute window.
    private bool ProbeExists(ulong id)
    {
        for (int i = 0; i < _probes.Count; i++)
            if (_probes[i].ProbeId == id)
                return true;
        return false;
    }

    // Refill ripcord energy, let armed probes shoot, and expire probes past their lifespan or out of ammo. Fixed index-loop order (like StepMines) keeps this
    // replay-deterministic; removal-safe so a client's next (possibly empty) MsgProbes reconciles.
    private void StepProbes(uint tick)
    {
        for (int i = 0; i < _probes.Count; i++)
        {
            var p = _probes[i];
            if (tick < p.ExpireAtTick)
            {
                var w = WeaponDefs[p.WeaponId];
                if (p.RipcordEnergy < w.ProbeRipcordEnergy)
                    p.RipcordEnergy = MathF.Min(
                        p.RipcordEnergy + w.ProbeRipcordRecharge * FlightModel.Dt,
                        w.ProbeRipcordEnergy
                    );
                if (w.IsArmedProbe() && tick >= p.NextFireTick)
                    TryFireProbe(p, TeamGun(p.Team, w), tick);
                if (!w.IsArmedProbe() || p.Ammo != 0)
                    continue; // still going; one that has fired its last shot is done
            }
            _probes.RemoveAt(i);
            i--;
            Events.ProbeGone.Add((p.ProbeId, 0, p.Team, p.SectorId, p.Pos));
            Events.ProbesChanged = true;
        }
    }

    // One shot at the closest target, if there is one. It fires from its middle; the scatter is seeded by the
    // probe's id and the tick, like a ship's by the ship's, so clients draw the shot that was fired.
    private void TryFireProbe(ProbeSim p, WeaponDef w, uint tick)
    {
        if (AimProbe(p, w) is not Vec3 aim)
            return; // nothing to shoot at: it looks again next tick
        CastShot(new Shooter(p.ProbeId, p.Team, p.SectorId, p.Pos, aim, default, p.OwnerClientId, 0), tick, w, 0);
        p.NextFireTick = tick + w.ProbeFireTicks;
        if (p.Ammo > 0)
            p.Ammo--;
        p.Exposed = true;
        Events.ProbeShots.Add((p, aim));
    }

    // Where the probe points its gun: at the closest target of the first kind it has any of, in Allegiance's order
    // (bases; missiles, if its shots explode; ships; missiles), led by as much of its motion as the probe's accuracy
    // allows. Null = nothing in range.
    private Vec3? AimProbe(ProbeSim p, WeaponDef w)
    {
        // A little short of the shot's full flight, so what it fires at doesn't slip out of reach.
        float reach = MathF.Min(w.ProjectileSpeed * w.ProjectileLifeTicks * FlightModel.Dt / 1.05f, w.ProbeSightRadius);
        float closest = reach;
        Vec3? aim = null;

        if (Shoots(ProbeTargets.Bases))
            for (int i = 0; i < World.Bases.Count; i++)
            {
                var b = World.Bases[i];
                if (
                    b.SectorId == p.SectorId
                    && b.Team != p.Team
                    && World.BaseHealth[i] > 0f
                    && Wanted(GameContent.BaseLockId(b.Id))
                )
                    Consider(b.Pos, default, World.BaseRadiusOf(b.BaseTypeId));
            }
        if (aim is null && w.Explodes())
            ConsiderMissiles();
        if (aim is null && Shoots(ProbeTargets.Ships))
            foreach (var s in _order)
                if (
                    s.SectorId == p.SectorId
                    && s.Team != p.Team
                    && s.Alive
                    && !s.IsPod
                    && Wanted(s.ShipId)
                    && TeamRadarSees(p.Team, s.ShipId)
                )
                    Consider(s.State.Pos, s.State.Vel, 0f);
        if (aim is null && !w.Explodes())
            ConsiderMissiles();
        return aim;

        void ConsiderMissiles()
        {
            if (Shoots(ProbeTargets.Missiles))
                foreach (var m in _missiles)
                    if (m.SectorId == p.SectorId && m.Team != p.Team && !m.Gone && m.Health > 0f && Wanted(m.MissileId))
                        Consider(m.Pos, m.Vel, 0f);
        }

        bool Shoots(ProbeTargets kind) => (w.ProbeTargets & kind) != 0;

        bool Wanted(ulong id) => (w.ProbeTargets & ProbeTargets.OnlyItsTarget) == 0 || id == p.TargetId;

        void Consider(Vec3 pos, Vec3 vel, float size)
        {
            Vec3 to = pos - p.Pos;
            float d = to.Length() - size;
            if (d >= closest)
                return;
            if (!TryIntercept(to, vel, w, out float t) && size <= 0f)
                return; // it would outrun the shot (a base's far side doesn't matter: the shot stops at its near one)
            closest = d;
            aim = NormalizeOr(to + vel * (t * w.ProbeAccuracy), new Vec3(0f, 0f, 1f));
        }
    }
}
