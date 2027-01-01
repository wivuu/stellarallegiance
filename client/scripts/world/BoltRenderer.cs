using System;
using System.Collections.Generic;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;

// Client-synthesized projectile visuals — every live bolt (no server Projectile rows exist): the local
// ship's from fire prediction (SpawnLocalBolt), remote ships' rebuilt from LastFireTick (SpawnBoltFor), armed
// probes' from MsgProbeShots (SpawnProbeBolt).
// Bolts are cosmetic; the server resolved the real damage analytically at fire time. Each bolt's flight
// time is clipped at spawn against the static ClipCache geometry (rocks + base hulls), and per-frame the
// swept path is tested against ships/probes/missiles/alephs for a hit spark (CheckBoltImpacts); expired bolts
// are culled (CullTick). BoltField moves and draws them; beams are nodes under the injected `_projectiles` container.
public sealed class BoltRenderer
{
    private readonly Node3D _projectiles;
    private readonly DefRegistry _defs;
    private readonly TeamStateStore _teams; // range research decides how fast and far a team's shots go
    private readonly SectorView _sectors;
    private readonly ClipCache _clip;
    private readonly CollisionWorld _collisionWorld;
    private readonly IEffectSink _effects;
    private readonly ShipRenderer _ships; // concrete: needs Nodes/TryHitShield/LocalShip + MountsFor/MountShadow
    private readonly IProbeQuery _probes;
    private readonly IMissileQuery _missiles;
    private readonly IAlephQuery _aleph;
    private readonly Func<float> _pingMs;

    // Enemy-shot masking lead (see Bolt). -1 = auto (derive from measured one-way latency);
    // >= 0 = a fixed override in ms, pinned via SHOT_MASK_MS for playtest tuning. Parsed once at boot.
    private readonly float _shotMaskMs;

    // Client-side hit-spark tuning. A bolt sparks when its swept path this frame passes within
    // VisualHitRadius of a ship's rendered centre, or enters the hull of a ship bigger than that. The
    // firing ship is excluded by bolt OwnerId (see CheckBoltImpacts), so a shot never sparks on its
    // own hull; otherwise team-agnostic by design (friendly fire sparks too).
    private const float VisualHitRadius = 5f;

    private const float ShotRadius = 1f; // World.ProjectileRadius: how thick the server's shots are against anything but a ship

    // Smallest impact time we treat as "past the muzzle": a hit inside this window is the gun firing
    // from within/against the hull, and is killed silently rather than sparked on itself.
    private const float ImpactEps = 1e-3f;

    // How far back (ticks, ~0.4 s) a shot's muzzle is rewound to where the ship was when it fired.
    public const uint MaxFireRewindTicks = 2 * (uint)FlightModel.TickRate / 5;

    // Every live bolt, all client-synthesized. Culled on TTL expiry (CullTick) or on visually striking a
    // ship (CheckBoltImpacts).
    private readonly BoltField _field;
    private IReadOnlyList<Bolt> _bolts => _field.Bolts;
    public int LiveCount => _bolts.Count;

    // Bolts are no nodes, so the coordinator's sector sweeps pass them by: only those in this sector are drawn.
    public void ShowSector(uint sector)
    {
        foreach (var bolt in _bolts)
            bolt.Visible = bolt.Sector == sector;
    }

    // The first half of a warp hides and shows nothing yet.
    public void HideOutside(uint sector)
    {
        foreach (var bolt in _bolts)
            bolt.Visible &= bolt.Sector == sector;
    }

    // Beams other ships fired, waiting until their ship is drawn where it was when it fired: remote hulls are
    // drawn a little in the past, and a beam that stays in view would otherwise start beside its gun and miss
    // the ship it hit.
    private readonly List<PendingBeam> _pendingBeams = new();

    private readonly record struct PendingBeam(
        ulong ShipId,
        uint FireTick,
        uint Sector,
        Vector3 Muzzle, // on the ship, in its own space
        Vector3 LocalDir,
        Vector3 Dir, // the shot itself, world space
        WeaponDef Weapon
    );

    // SpawnBoltFor's fired-barrel output, reused per call.
    private readonly List<byte> _firedScratch = new();

    public BoltRenderer(
        BoltField field,
        Node3D projectiles,
        DefRegistry defs,
        TeamStateStore teams,
        SectorView sectors,
        ClipCache clip,
        CollisionWorld collisionWorld,
        IEffectSink effects,
        ShipRenderer ships,
        IProbeQuery probes,
        IMissileQuery missiles,
        IAlephQuery aleph,
        Func<float> pingMs,
        float shotMaskMs
    )
    {
        _field = field;
        _projectiles = projectiles;
        _defs = defs;
        _teams = teams;
        _sectors = sectors;
        _clip = clip;
        _collisionWorld = collisionWorld;
        _effects = effects;
        _ships = ships;
        _probes = probes;
        _missiles = missiles;
        _aleph = aleph;
        _pingMs = pingMs;
        _shotMaskMs = shotMaskMs;
    }

    // A REMOTE ship's row showed a new LastFireTick: rebuild the shot the server fired — the exact mirror
    // of the module's TryFire muzzle math. The spread direction is deterministic in (ShipId, fire tick) via
    // the shared FlightModel.SpreadDirection, and WHICH mounts fired is derived by replaying THE shared
    // fire gate (ResourceMirror.SelectBarrels) against this ship's per-mount shadow (per-mount cooldowns;
    // the wire carries only LastFireTick), so every client and the server derive the same bolts from the
    // same replicated row. When the row IS the fire tick (LastFireTick == LastInputTick) its Pools are the
    // pools that fire phase started with, so the replay runs the resource gate too (energy / ammo, in
    // barrel order — a starved later mount is skipped exactly as the server skipped it); otherwise the
    // pools belong to a later tick and it falls back to the cadence alone (cosmetic, self-correcting). A
    // fresh shadow (first sight / loadout change / reconnect) renders the first volley from every
    // off-cooldown mount and is in lockstep from then on; a lossy far-tier ship that skips fire events
    // drifts and self-corrects — visual only.
    public void SpawnBoltFor(Ship row)
    {
        var slots = _defs.SlotsForShip((byte)row.Class, _ships.MountsFor(row.ShipId));
        if (slots.Count == 0)
            return;
        var shadow = _ships.MountShadow(row.ShipId, slots.Count);

        var state = ShipMath.StateFromRow(row);

        // Under server catch-up, one row update can span several sim ticks; the row's position is at
        // LastInputTick while the shot left at LastFireTick. Rewind the ship along its (constant-velocity
        // approximation) path to the fire tick so the muzzle sits where the ship was when it fired.
        uint ticksPast =
            row.LastInputTick > row.LastFireTick
                ? System.Math.Min(row.LastInputTick - row.LastFireTick, MaxFireRewindTicks)
                : 0u;
        Vec3 firePos = state.Pos - state.Vel * (ticksPast * FlightModel.Dt);

        _firedScratch.Clear();
        var pools = row.Pools; // a copy: the replay deducts each fired shot, like the server's fire phase
        ResourceMirror.SelectBarrels(
            slots,
            shadow,
            row.LastFireTick,
            ref pools,
            _firedScratch,
            cadence: true,
            resources: row.LastFireTick == row.LastInputTick,
            loading: false,
            out _,
            _ships.ReadyTicksOf(row.ShipId),
            _ships.GunsOffOf(row.ShipId)
        );

        // One bolt per FIRING weapon slot, each from its own muzzle offset and with its own barrel-seeded
        // scatter — the exact mirror of the server's TryFire. The barrel index is the slot's position
        // (empties and racks consumed their index), so the spread seed stays aligned with the server.
        foreach (byte barrel in _firedScratch)
        {
            var (hp, weapon) = slots[barrel];
            if (weapon is null)
                continue; // (the gate only ever fires a bolt gun — this just narrows the nullable)
            weapon = _defs.TeamGun(row.Team, weapon, _teams);
            Vec3 fwd = state.Rot.Rotate(new Vec3(hp.DirX, hp.DirY, hp.DirZ));
            Vec3 shotDir = FlightModel.SpreadDirection(fwd, weapon.SpreadRad, row.ShipId, row.LastFireTick, barrel);
            if (weapon.Kind == WeaponKind.Beam)
            {
                _pendingBeams.Add(
                    new(
                        row.ShipId,
                        row.LastFireTick,
                        row.SectorId,
                        new Vector3(hp.OffX, hp.OffY, hp.OffZ),
                        new Vector3(hp.DirX, hp.DirY, hp.DirZ),
                        ShipMath.ToGodot(shotDir),
                        weapon
                    )
                );
                continue;
            }
            Vec3 mp = firePos + state.Rot.Rotate(new Vec3(hp.OffX, hp.OffY, hp.OffZ));
            Vec3 mv = weapon.ShotVelocity(shotDir, state.Vel);

            AddBolt(
                ShipMath.ToGodot(mp),
                ShipMath.ToGodot(mv),
                ShipMath.ToGodot(shotDir),
                row.SectorId,
                row.ShipId,
                row.Team,
                ShotMaskLeadSec(),
                weapon
            );
            // On the hull as drawn, which trails the row the shot is rebuilt from.
            if (_ships.Nodes.TryGetValue(row.ShipId, out var ship))
                MuzzleFlash.Spawn(
                    ship,
                    new Vector3(hp.OffX, hp.OffY, hp.OffZ),
                    new Vector3(hp.DirX, hp.DirY, hp.DirZ),
                    weapon.Look
                );
        }
    }

    // A crew-served TURRET station on `row` fired at `fireTick` (v42 crews slice 2): rebuild that one
    // bolt the way SpawnBoltFor rebuilds a pilot's, but along the gunner's streamed ship-local AIM
    // instead of the hardpoint's authored Dir (which for a turret is only the station's zenith). The
    // spread seed's "barrel" is TurretAim.SpreadBarrel(hp.Index) — disjoint from the pilot's barrel
    // indices, so a turret volley never shares a scatter seed with a hull gun on the same tick. There
    // is no cadence shadow to replay: MsgTurrets carries this station's OWN LastFireTick, so one
    // observed advance is exactly one shot.
    public void SpawnTurretBolt(Ship row, HardpointDef hp, WeaponDef weapon, Vec3 aimShipLocal, uint fireTick)
    {
        weapon = _defs.TeamGun(row.Team, weapon, _teams);
        var state = ShipMath.StateFromRow(row);
        Vec3 off = new Vec3(hp.OffX, hp.OffY, hp.OffZ);
        Vec3 fwd,
            pivot,
            shipVel;
        if (_ships.LocalShip is { } pc && pc.ShipId == row.ShipId)
        {
            // OUR OWN hull (we are the captain, a gunner fired): it renders at the PREDICTED pose, a
            // few ticks + RTT ahead of the authoritative row, so a bolt rebuilt from the row would
            // leave from empty space behind the turret. Anchor it to the rendered transform instead —
            // the same reasoning PredictionController's own muzzles use.
            Transform3D t = pc.GlobalTransform;
            fwd = ShipMath.ToShared(t.Basis * ShipMath.ToGodot(aimShipLocal));
            pivot = ShipMath.ToShared(t.Origin + t.Basis * ShipMath.ToGodot(off));
            shipVel = ShipMath.ToShared(pc.Velocity);
        }
        else
        {
            // Same catch-up rewind SpawnBoltFor does: the row's position is at LastInputTick while the
            // shot left at fireTick, so walk the ship back along its path to the muzzle it fired from.
            uint ticksPast =
                row.LastInputTick > fireTick ? System.Math.Min(row.LastInputTick - fireTick, MaxFireRewindTicks) : 0u;
            Vec3 firePos = state.Pos - state.Vel * (ticksPast * FlightModel.Dt);
            fwd = state.Rot.Rotate(aimShipLocal);
            pivot = firePos + state.Rot.Rotate(off);
            shipVel = state.Vel;
        }

        Vec3 shotDir = FlightModel.SpreadDirection(
            fwd,
            weapon.SpreadRad,
            row.ShipId,
            fireTick,
            TurretAim.SpreadBarrel(hp.Index)
        );
        // The tracer starts at the END of the barrel (TurretBarrelView runs pivot → aim × length), not
        // at the pivot buried in the mount. Same line the server resolves (it fires from the pivot
        // along this aim); only the visible start moves out, by well under a tick of flight.
        float barrel = _ships.TurretBarrelLength(row.ShipId, hp);
        if (weapon.Kind == WeaponKind.Beam)
        {
            _pendingBeams.Add(
                new(
                    row.ShipId,
                    fireTick,
                    row.SectorId,
                    ShipMath.ToGodot(off + aimShipLocal * barrel),
                    ShipMath.ToGodot(aimShipLocal),
                    ShipMath.ToGodot(shotDir),
                    weapon
                )
            );
            return;
        }
        Vec3 mp = pivot + fwd * barrel;
        Vec3 mv = weapon.ShotVelocity(shotDir, shipVel);

        AddBolt(
            ShipMath.ToGodot(mp),
            ShipMath.ToGodot(mv),
            ShipMath.ToGodot(shotDir),
            row.SectorId,
            row.ShipId,
            row.Team,
            ShotMaskLeadSec(),
            weapon
        );
        if (_ships.Nodes.TryGetValue(row.ShipId, out var ship))
            MuzzleFlash.Spawn(
                ship,
                ShipMath.ToGodot(off + aimShipLocal * barrel),
                ShipMath.ToGodot(aimShipLocal),
                weapon.Look
            );
    }

    // An armed probe fired (MsgProbeShots). It says where the shot was aimed; the scatter is the server's, seeded by
    // the probe and the tick.
    public void SpawnProbeBolt(in ProbeShotRecord shot, uint tick, uint sector)
    {
        if (_defs.GetWeapon(shot.WeaponId) is not { } def)
            return;
        WeaponDef weapon = _defs.TeamGun(shot.Team, def, _teams);
        Vec3 dir = FlightModel.SpreadDirection(shot.Aim, weapon.SpreadRad, shot.ProbeId, tick, 0);
        Vector3 muzzle = ShipMath.ToGodot(shot.Pos);
        Vector3 aim = ShipMath.ToGodot(dir);
        Vector3 vel = ShipMath.ToGodot(weapon.ShotVelocity(dir, default));
        AddBolt(muzzle, vel, aim, sector, shot.ProbeId, shot.Team, ShotMaskLeadSec(), weapon);
        // The shot starts at the tower's middle, as the server has it; only the flash is at a barrel.
        if (_probes.Nodes.TryGetValue(shot.ProbeId, out var tower))
            FlashAt(tower, tower.Fire(aim, muzzle), aim, weapon);
    }

    // The LOCAL gunner's own turret prediction produced a shot (TurretController). Like SpawnLocalBolt
    // — no masking lead, the shot is already now-correct — but the owner is the CAPTAIN'S ship we ride,
    // so the tracer never sparks on the hull it left.
    public void SpawnLocalTurretBolt(Vector3 pos, Vector3 vel, Vector3 aimDir, WeaponDef weapon, ulong ownerShipId)
    {
        if (weapon.Kind == WeaponKind.Beam)
            FireBeam(pos, aimDir, _sectors.LocalSector, ownerShipId, weapon);
        else
            AddBolt(pos, vel, aimDir, _sectors.LocalSector, ownerShipId, TeamOf(ownerShipId), 0f, weapon);
        FlashAt(_ships.RidingNode, pos, aimDir, weapon);
    }

    // The LOCAL ship's fire prediction produced a shot this tick (ShipController). Same rendering as a
    // remote bolt, no masking lead (prediction is already now-correct).
    public void SpawnLocalBolt(Vector3 pos, Vector3 vel, Vector3 aimDir, WeaponDef weapon)
    {
        ulong shipId = _ships.LocalShip?.ShipId ?? 0;
        if (weapon.Kind == WeaponKind.Beam)
            FireBeam(pos, aimDir, _sectors.LocalSector, shipId, weapon);
        else
            AddBolt(pos, vel, aimDir, _sectors.LocalSector, shipId, TeamOf(shipId), 0f, weapon);
        FlashAt(_ships.LocalShip, pos, aimDir, weapon);
    }

    private int TeamOf(ulong shipId) => _ships.Nodes.TryGetValue(shipId, out var ship) ? ShipRenderer.ShipTeamOf(ship) : -1;

    // For shots that start on the hull as drawn this frame: `pos` and `dir` are in world space.
    private static void FlashAt(Node3D? ship, Vector3 pos, Vector3 dir, WeaponDef weapon)
    {
        if (ship is not null)
            MuzzleFlash.Spawn(ship, ship.ToLocal(pos), ship.GlobalBasis.Inverse() * dir, weapon.Look);
    }

    // Once a frame: draw the remote beams whose ship has reached the moment it fired.
    public void DrawDueBeams()
    {
        for (int i = 0; i < _pendingBeams.Count; i++)
        {
            var b = _pendingBeams[i];
            bool gone = !_ships.Nodes.TryGetValue(b.ShipId, out var ship);
            if (!gone && ship is RemoteShip remote && remote.DrawnMs < b.FireTick * MatchClock.MsPerTick)
                continue;
            _pendingBeams.RemoveAt(i--);
            if (gone)
                continue;
            FireBeam(ship!.GlobalTransform * b.Muzzle, b.Dir, b.Sector, b.ShipId, b.Weapon, b.FireTick);
            MuzzleFlash.Spawn(ship, b.Muzzle, b.LocalDir, b.Weapon.Look);
        }
    }

    // A beam is over the moment it is fired: find what it meets, draw the line up to there and mark the hit. Like
    // the server's cast it goes straight along `dir`, whatever the ship's speed, and passes through the ships the
    // gun has no effect on. Cosmetic, like every shot here.
    //
    // It goes on through a ship it kills. For our own shot that is a forecast from the target's newest hull and
    // shield. Another ship's beam is drawn late (`firedAt`), when its victims are already gone from view: whoever
    // is still there stopped it, except a pod or ship that only appeared since.
    private void FireBeam(
        Vector3 muzzle,
        Vector3 dir,
        uint sector,
        ulong ownerShipId,
        WeaponDef weapon,
        uint? firedAt = null
    )
    {
        dir = dir.Normalized();
        Vector3 ray = dir * weapon.BeamRange;
        // Everything below is a fraction of the ray.
        float reach = ClipBoltTtl(sector, muzzle, ray, 1f, out _, out bool spark, out bool rock);
        float clipped = reach;

        if (sector == _sectors.LocalSector)
        {
            GatherBoltTargets();
            int team = TeamOf(ownerShipId);
            if (!weapon.IsHealing)
            {
                foreach (var (_, c, r) in _probeTargets)
                    spark |= Meets(c, r);
                foreach (var m in _missileTargets)
                    if (m.Team != team)
                        spark |= Meets(m.Pos, m.Radius);
            }
            foreach (var c in _alephTargets)
                if (Meets(c, AlephView.BlockRadius))
                    spark = false; // a gate swallows it

            _beamHits.Clear();
            foreach (var (shipId, pose, _) in _shipTargets)
            {
                Node3D ship = _ships.Nodes[shipId];
                if (
                    shipId == ownerShipId
                    || (ShipRenderer.ShipTeamOf(ship) == team) != weapon.IsHealing
                    || (firedAt is { } tick && ship is RemoteShip late && late.FirstTick > tick)
                    || (firedAt is not null && ship is PredictionController { IsPod: true })
                )
                    continue;
                Vector3 at = ClosestPointOnSegment(muzzle, muzzle + ray, pose.Origin);
                bool met = _ships.BigHull(shipId, 0f) is { } hull
                    ? EntersHull(hull, pose, muzzle, muzzle + ray, ref at, CollisionConfig.ShotShipMargin)
                    : pose.Origin.DistanceSquaredTo(at) <= VisualHitRadius * VisualHitRadius;
                if (met)
                    _beamHits.Add((SegmentTime(muzzle, ray, at), shipId));
            }
            _beamHits.Sort();
            foreach (var (t, shipId) in _beamHits)
            {
                if (t >= reach)
                    break;
                StrikeShip(shipId, weapon, muzzle + ray * t, ray);
                if (firedAt is null && _ships.WouldKill(shipId, weapon, team, weapon.BeamPower(t * weapon.BeamRange)))
                    continue;
                reach = t;
                spark = false; // the ship showed it
                break;
            }
        }

        var beam = BeamView.New(muzzle, dir, Mathf.Max(weapon.BeamRange * reach, 0.01f), weapon);
        _projectiles.AddChild(beam);
        _sectors.SetNodeSector(beam, sector);
        SfxManager.Instance?.PlayShot(ownerShipId, weapon, muzzle);
        if (spark)
            Spark(muzzle + ray * reach, sector);
        else if (rock && reach == clipped)
            SfxManager.Instance?.PlayAt(SfxManager.SfxId.RockImpact, muzzle + ray * reach);

        bool Meets(Vector3 centre, float radius)
        {
            float before = reach;
            ClipSphere(muzzle, ray, centre, radius, ref reach);
            return reach < before;
        }
    }

    // FireBeam's ships on the line, reused per call.
    private readonly List<(float At, ulong ShipId)> _beamHits = new();

    // `pos` is the muzzle; `ownerId` is the ship or probe that fired.
    private void AddBolt(
        Vector3 pos,
        Vector3 vel,
        Vector3 aimDir,
        uint sector,
        ulong ownerId,
        int team,
        float leadSec,
        WeaponDef weapon
    )
    {
        float lifeSec = weapon.ProjectileLifeTicks * FlightModel.Dt;
        float ttl = ClipBoltTtl(sector, pos, vel, lifeSec, out Vector3 impact, out bool impactAtExpiry, out bool rock);
        // The mesh is centred on its position, so start it half a length down the shot: its tail leaves from the
        // muzzle and nothing trails back through the gun.
        _field.Add(
            new Bolt(pos + aimDir * weapon.Look.Length * 0.5f, vel, aimDir, ttl, ownerId, weapon.Look, leadSec)
            {
                Weapon = weapon,
                Team = team,
                ImpactPoint = impact,
                ImpactAtExpiry = impactAtExpiry,
                EndsOnRock = rock,
                Sector = sector,
                Visible = sector == _sectors.ViewSector,
            }
        );
        // Single chokepoint for every shot (local + remote), so the muzzle report fires once per bolt at
        // the muzzle position.
        SfxManager.Instance?.PlayShot(ownerId, weapon, pos);
    }

    // How far ahead to render an enemy/remote shot to mask its ~1 RTT-late pop-in (see
    // Bolt._leadSec). Auto mode uses the measured one-way latency (≈ half RTT);
    // SHOT_MASK_MS pins a fixed value. Clamped so a bad reading can't fling shots downrange. Returns 0 on
    // localhost (PingMs unmeasured) — no masking needed.
    private float ShotMaskLeadSec()
    {
        if (_shotMaskMs >= 0f)
            return Mathf.Min(_shotMaskMs, 400f) / 1000f;
        float oneWayMs = _pingMs() * 0.5f;
        return Mathf.Clamp(oneWayMs, 0f, 250f) / 1000f;
    }

    // Clip a bolt's flight time at the first STATIC obstruction (asteroid / enemy-or-any base) along its
    // line, so the visual stops at a rock the way the server's analytic solve does. Static geometry is
    // fully replicated, so this is a spawn-time pass over the local caches — ships stay dynamic and are
    // handled by the per-frame spark sweep.
    //
    // `impact`/`impactAtExpiry` report where — and whether — the bolt terminates on a base's VISIBLE
    // surface: the TTL-expiry cull drops a HitFlash + impact sound at that point, so a shot no longer
    // vanishes in the empty space between the coarse BaseDef sphere and the real superstructure. COSMETIC
    // ONLY, and a deliberately looser fit than the server: the server kills real bolts / applies damage at
    // CONVEX-HULL entry, so this visual may fly slightly farther (to the actual mesh face) or slip through a
    // concave gap the hull shrink-wraps over. Accepted for Phase A; Phase B's authored compound hulls close
    // that gap.
    //
    // `rock` = an asteroid ends it, and not at the muzzle.
    private float ClipBoltTtl(
        uint sector,
        Vector3 pos,
        Vector3 vel,
        float ttl,
        out Vector3 impact,
        out bool impactAtExpiry,
        out bool rock
    )
    {
        impact = Vector3.Zero;
        impactAtExpiry = false;

        float free = ttl;
        // Asteroids first (no spark): whatever they clip to bounds the base ray below, so a rock
        // nearer than the base ends the segment before it reaches the base and no base spark registers — the
        // asteroid clip naturally "wins" without any explicit flag bookkeeping. (Asteroid impact sparks are
        // a later follow-up; today the tracer just stops at the rock.)
        foreach (var a in _clip.Asteroids)
        {
            if (a.Sector != sector)
                continue;
            ClipSphere(pos, vel, a.Pos, a.Radius, ref ttl);
        }
        float atRock = ttl;

        float baseR = _defs.GetBaseDef(BaseRenderer.DefaultBaseTypeId)?.Radius ?? BaseModelLoader.FallbackRadius;
        foreach (var b in _clip.Bases)
        {
            if (b.Sector != sector)
                continue;
            // Cheap broadphase: reject bolts whose (already asteroid-clipped) segment can't come near the
            // base at all. A touch fatter than the sphere so a near-graze still gets the precise test. Never
            // mutates ttl — that's the tiered narrow-phase's job.
            if (!SegmentNearSphere(pos, vel, b.Pos, baseR * 1.1f, ttl))
                continue;

            if (b.Ray != null)
            {
                // Tier 1: the real visible mesh. A hit past the muzzle terminates the bolt on the rendered
                // surface (spark there); a hit at/behind the muzzle (t ≤ eps) means the gun is inside/against
                // the hull — kill the bolt silently, mirroring ClipSphere's c ≤ 0 path and the server killing
                // at t ≈ 0 (no self-spark on your own hull).
                if (b.Ray.IntersectSegment(pos, pos + vel * ttl, out Vector3 hitW, out _))
                {
                    float tHit = SegmentTime(pos, vel, hitW);
                    if (tHit > ImpactEps)
                    {
                        ttl = tHit;
                        impact = hitW;
                        impactAtExpiry = true;
                    }
                    else
                    {
                        ttl = 0f;
                        impactAtExpiry = false;
                    }
                }
            }
            else if (
                _collisionWorld.BaseRayEntry(
                    sector,
                    new Vec3(pos.X, pos.Y, pos.Z),
                    new Vec3(vel.X, vel.Y, vel.Z),
                    ttl,
                    out float tHull
                )
            )
            {
                // Tier 2: procedural placeholder rendered, but the server-parity convex hull is loaded —
                // still far tighter than the sphere. Spark at the hull-entry point, unless the muzzle is
                // already inside (t ≤ eps), which is silent like tier 1.
                if (tHull > ImpactEps)
                {
                    ttl = tHull;
                    impact = pos + vel * tHull;
                    impactAtExpiry = true;
                }
                else
                {
                    ttl = 0f;
                    impactAtExpiry = false;
                }
            }
            else
            {
                // Tier 3: no hull either (sphere-collision fallback) — the coarse sphere is too far from the
                // real surface to decorate, so clip silently, exactly as before.
                ClipSphere(pos, vel, b.Pos, baseR, ref ttl);
            }
        }
        rock = ttl < free && ttl == atRock && ttl > 0f;
        return ttl;
    }

    // Parameter t along pos + vel·t of a point known to lie on that line (the mesh/hull hit).
    private static float SegmentTime(Vector3 pos, Vector3 vel, Vector3 point)
    {
        float a = vel.LengthSquared();
        return a < 1e-6f ? 0f : (point - pos).Dot(vel) / a;
    }

    // Does the segment pos + vel·[0, ttl] come within `radius` of `center`? A pure boolean broadphase
    // (mirrors ClipSphere's quadratic) that never touches ttl — used to skip the precise base ray-cast for
    // bolts that clearly miss the base entirely.
    private static bool SegmentNearSphere(Vector3 pos, Vector3 vel, Vector3 center, float radius, float ttl)
    {
        Vector3 d = center - pos;
        float a = vel.LengthSquared();
        if (a < 1e-6f)
            return d.LengthSquared() <= radius * radius;
        float c = d.LengthSquared() - radius * radius;
        if (c <= 0f)
            return true; // muzzle already inside the broadphase sphere
        float b = -2f * d.Dot(vel);
        float disc = b * b - 4f * a * c;
        if (disc < 0f)
            return false;
        float t = (-b - Mathf.Sqrt(disc)) / (2f * a);
        return t > 0f && t < ttl;
    }

    // How much of the Sun's line-of-sight is clear (1 = fully visible, 0 = fully blocked) from a camera at
    // camPos looking along the unit sunDir. The disc is depth-tested and its glare reads the depth buffer;
    // this rough answer is for SunGlare's exposure, which the sky needs before the depth buffer exists, and
    // for a sun just outside the picture. Analytic ray-vs-sphere over the static caches the bolt clip uses,
    // in the viewed sector only. A soft feather ring around each occluder avoids popping at its edge.
    public float SunVisibility(Vector3 camPos, Vector3 sunDir)
    {
        float occ = 0f; // strongest single occluder wins
        uint sector = _sectors.ViewSector;
        foreach (var a in _clip.Asteroids)
        {
            if (a.Sector == sector)
                occ = Mathf.Max(occ, RayOcclusion(camPos, sunDir, a.Pos, a.Radius));
        }
        float baseR = _defs.GetBaseDef(BaseRenderer.DefaultBaseTypeId)?.Radius ?? BaseModelLoader.FallbackRadius;
        foreach (var b in _clip.Bases)
        {
            if (b.Sector == sector)
                occ = Mathf.Max(occ, RayOcclusion(camPos, sunDir, b.Pos, baseR));
        }
        return 1f - occ;
    }

    // Occlusion (0..1) of a ray from origin along unit dir by a sphere: 1 when the ray passes through the
    // sphere, easing to 0 across a feather ring of half a radius outside it, and 0 for any sphere behind the
    // camera. The sun sits far beyond any sector geometry, so a sphere in front along the ray always lies
    // between camera and disc — no far-limit needed.
    private static float RayOcclusion(Vector3 origin, Vector3 dir, Vector3 center, float radius)
    {
        Vector3 l = center - origin;
        float t = l.Dot(dir); // distance to the point on the ray closest to the sphere centre
        if (t <= 0f)
            return 0f; // occluder is behind the camera
        float perp = Mathf.Sqrt(Mathf.Max(0f, l.LengthSquared() - t * t));
        float feather = radius * 0.5f;
        // perp <= radius: fully inside -> 1; perp >= radius+feather: clear -> 0.
        return 1f - Mathf.SmoothStep(radius, radius + feather, perp);
    }

    // Smallest positive entry time of the line pos+vel·t into a static sphere, if it is within the current
    // ttl — the client-side mirror of the module's FirstEntryTime specialized to a static target.
    private static void ClipSphere(Vector3 pos, Vector3 vel, Vector3 center, float radius, ref float ttl)
    {
        Vector3 d = center - pos;
        float a = vel.LengthSquared();
        if (a < 1e-6f)
            return;
        float b = -2f * d.Dot(vel);
        float c = d.LengthSquared() - radius * radius;
        if (c <= 0f)
        {
            ttl = 0f;
            return;
        } // spawned inside (e.g. muzzle against the rock)
        float disc = b * b - 4f * a * c;
        if (disc < 0f)
            return;
        float t = (-b - Mathf.Sqrt(disc)) / (2f * a);
        if (t > 0f && t < ttl)
            ttl = t;
    }

    // This frame's visible bolt targets, gathered ONCE (one Visible + GlobalPosition read per target)
    // and then tested against every bolt in plain memory — reading them inside the per-bolt loop cost
    // two native calls per bolt per ship.
    // BigHull is set only for a ship that reaches beyond VisualHitRadius; Pose is its rendered transform.
    private readonly List<(ulong Id, Transform3D Pose, ConvexHull? BigHull)> _shipTargets = new();
    private readonly List<(ulong Id, Vector3 Pos, float Radius)> _probeTargets = new();
    private readonly List<(Vector3 Pos, Vector3 Vel, float Radius, byte Team)> _missileTargets = new();
    private readonly List<Vector3> _alephTargets = new();

    private void GatherBoltTargets()
    {
        _shipTargets.Clear();
        foreach (var (shipId, ship) in _ships.Nodes)
            if (ship.Visible)
                _shipTargets.Add((shipId, ship.GlobalTransform, _ships.BigHull(shipId, VisualHitRadius)));
        _probeTargets.Clear();
        foreach (var (probeId, probe) in _probes.Nodes)
            if (probe.Visible)
                _probeTargets.Add((probeId, probe.GlobalPosition, Mathf.Max(VisualHitRadius, probe.HitRadius)));
        _missileTargets.Clear();
        foreach (var missile in _missiles.Nodes.Values)
            if (missile.Visible && missile.HitRadius > 0f)
                _missileTargets.Add(
                    (missile.GlobalPosition, missile.Velocity, missile.HitRadius + ShotRadius, missile.Team)
                );
        _alephTargets.Clear();
        foreach (var node in _aleph.Nodes.Values)
            if (node.Visible)
                _alephTargets.Add(node.GlobalPosition);
    }

    // The gathered targets by place, numbered in this order: ships, probes, missiles, gates.
    private readonly TargetGrid _targets = new();

    private void PlaceBoltTargets(float delta)
    {
        _targets.Clear();
        foreach (var (_, pose, bigHull) in _shipTargets)
            _targets.Add(
                pose.Origin,
                Mathf.Max(VisualHitRadius, bigHull is null ? 0f : bigHull.BoundingRadius + CollisionConfig.ShotShipMargin)
            );
        foreach (var (_, at, radius) in _probeTargets)
            _targets.Add(at, radius);
        foreach (var m in _missileTargets)
            _targets.Add(m.Pos, m.Radius + m.Vel.Length() * delta); // it moves while the bolt does
        foreach (var at in _alephTargets)
            _targets.Add(at, AlephView.BlockRadius);
    }

    // Purely client-side hit sparks: flash where a rendered bolt visually meets a ship this frame, then
    // consume the bolt so it stops on impact. Cosmetic and team-agnostic (friendly fire sparks like anything
    // else); the server resolved the real damage analytically at fire time. The muzzle-clearance gate keeps
    // a bolt from sparking on the ship that fired it. Visibility gates both bolt and ship to the local
    // sector — sectors share world coordinates, so this also avoids cross-sector hits.
    public void CheckBoltImpacts(double delta)
    {
        if (
            _bolts.Count == 0
            || (_ships.Nodes.Count == 0 && _probes.Nodes.Count == 0 && _missiles.Nodes.Count == 0 && _aleph.Nodes.Count == 0)
        )
            return;

        bool gathered = false; // targets are gathered on the first visible bolt (none visible = no work)
        for (int i = _bolts.Count - 1; i >= 0; i--)
        {
            var pv = _bolts[i];
            if (!pv.Visible)
                continue;
            if (!gathered)
            {
                GatherBoltTargets();
                PlaceBoltTargets((float)delta);
                gathered = true;
            }
            Vector3 b = pv.Position;
            Vector3 a = b - pv.Velocity * (float)delta; // swept path across this frame
            foreach (int target in _targets.Near(a, b))
                if (Meets(target, pv, a, b, (float)delta, out Vector3 hit))
                {
                    Strike(target, pv, hit);
                    EndBolt(i, hit); // consumed by one target, it skips the rest
                    break;
                }
        }
    }

    // Does a bolt that flew from `a` to `b` this frame meet this target?
    private bool Meets(int target, Bolt bolt, Vector3 a, Vector3 b, float delta, out Vector3 hit)
    {
        if (target < _shipTargets.Count)
        {
            var (shipId, pose, bigHull) = _shipTargets[target];
            hit = ClosestPointOnSegment(a, b, pose.Origin);
            // Never spark on the firing ship. Skipping by owner id (rather than a static muzzle-distance
            // gate) holds even when the ship flies forward with its own bolt — flying straight while
            // shooting no longer sparks on your own hull.
            return shipId != bolt.OwnerId
                && (
                    (bigHull != null && EntersHull(bigHull, pose, a, b, ref hit, CollisionConfig.ShotShipMargin))
                    || pose.Origin.DistanceSquaredTo(hit) <= VisualHitRadius * VisualHitRadius
                );
        }
        target -= _shipTargets.Count;

        // A deployed probe is a solid, shootable object too: spark + consume the bolt where it meets a
        // visible probe (the server resolved the real damage). Team-agnostic, like ships.
        if (target < _probeTargets.Count)
        {
            var (id, c, r) = _probeTargets[target];
            hit = ClosestPointOnSegment(a, b, c);
            return id != bolt.OwnerId && c.DistanceSquaredTo(hit) <= r * r;
        }
        target -= _probeTargets.Count;

        // Missiles in flight can be shot too, but only the enemy's: a pilot's own guns fire past the missile
        // they just launched. Swept against the missile, which is about as fast as the bolt.
        if (target < _missileTargets.Count)
        {
            var m = _missileTargets[target];
            hit = m.Pos;
            if (m.Team == bolt.Team || bolt.Weapon is { IsHealing: true })
                return false;
            Vector3 from = b - (bolt.Velocity - m.Vel) * delta;
            return m.Pos.DistanceSquaredTo(ClosestPointOnSegment(from, b, m.Pos)) <= m.Radius * m.Radius;
        }
        target -= _missileTargets.Count;

        // An aleph is a solid barrier: the server already stopped the shot with no damage
        // (Simulation.FireBolt), so mirror that visually by absorbing the tracer at the gate mouth. Team-agnostic
        // like ships/probes.
        Vector3 gate = _alephTargets[target];
        hit = ClosestPointOnSegment(a, b, gate);
        return gate.DistanceSquaredTo(hit) <= AlephView.BlockRadius * AlephView.BlockRadius;
    }

    // What a bolt does to the target it met. A gate shows no spark: the shot just vanishes into the vortex.
    private void Strike(int target, Bolt bolt, Vector3 hit)
    {
        if (target < _shipTargets.Count)
            StrikeShip(_shipTargets[target].Id, bolt.Weapon, hit, bolt.Velocity);
        else if (target < _shipTargets.Count + _probeTargets.Count + _missileTargets.Count)
            Spark(hit, _sectors.LocalSector);
    }

    // A bolt's flight is over: take it away, and if it is the kind that explodes, do that where it ended.
    private void EndBolt(int i, Vector3 at)
    {
        var pv = _bolts[i];
        if (pv.Weapon is { } weapon && weapon.Explodes())
        {
            _effects.SpawnEffect(ExplosionEffect.CreateBlast(weapon.BlastRadius), at, pv.Sector);
            SfxManager.Instance?.PlayAt(SfxManager.BlastOf(weapon.BlastRadius), at);
        }
        _field.RemoveAt(i);
    }

    // What a shot does where it meets a ship in the local sector. Cosmetic/predicted.
    private void StrikeShip(ulong shipId, WeaponDef? weapon, Vector3 hit, Vector3 direction)
    {
        if (weapon is { IsHealing: true } heal)
        {
            // ER Nanite heal impact: a spark in the bolt's own color on the (same-team) ship it
            // restores; a heal bypasses shields, so it never ripples one even if it's up.
            Color tint = BoltModels.ColorOf(heal.Look.Color);
            _effects.SpawnEffect(new HitFlash { CoreColor = tint, EmissionColor = tint }, hit, _sectors.LocalSector);
            SfxManager.Instance?.PlayAt(SfxManager.SfxId.ShieldImpact, hit, pitch: 1.15f + GD.Randf() * 0.12f);
        }
        // Shield up on the struck ship → ripples across its hull + shield sound; otherwise sparks off the hull itself.
        else if (_ships.TryHitShield(shipId, hit, direction))
            SfxManager.Instance?.PlayAt(SfxManager.SfxId.ShieldImpact, hit, pitch: 0.95f + GD.Randf() * 0.12f);
        else if (_ships.HitHull(shipId, weapon, hit, direction) is { } struck)
            ImpactSound(struck, Ours(shipId));
        else
            Spark(hit, _sectors.LocalSector, Ours(shipId));
    }

    // The ship we sit in, flying or as a gunner.
    private bool Ours(ulong shipId) => shipId == _ships.LocalShip?.ShipId || shipId == _ships.RidingShipId;

    private void Spark(Vector3 at, uint sector, bool ours = false)
    {
        _effects.SpawnEffect(new HitFlash(), at, sector);
        ImpactSound(at, ours);
    }

    private static void ImpactSound(Vector3 at, bool ours) =>
        SfxManager.Instance?.PlayAt(
            ours ? SfxManager.SfxId.Impact : SfxManager.SfxId.ShipImpact,
            at,
            pitch: 0.95f + GD.Randf() * 0.1f
        );

    // Does the segment a→b, `radius` thick, enter a ship's convex hull? If so, `hit` becomes the entry point.
    private static bool EntersHull(ConvexHull hull, Transform3D pose, Vector3 a, Vector3 b, ref Vector3 hit, float radius)
    {
        Transform3D toShip = pose.AffineInverse();
        Vec3 from = ShipMath.ToShared(toShip * a);
        Vec3 along = ShipMath.ToShared(toShip.Basis * (b - a));
        if (!hull.RayEntry(from, along, 1f, radius, out float t))
            return false;
        hit = a + (b - a) * t;
        return true;
    }

    // Cull bolts whose (obstruction-clipped) flight life has elapsed. A bolt whose TTL was clipped against a
    // base's visible surface sparks + sounds there before it frees — the same client-side interception
    // CheckBoltImpacts does for ships, at the stored impact point in the bolt's own sector (not necessarily
    // the local one). Bolts that simply outran their flight in open space (ImpactAtExpiry false) expire
    // silently, unless they explode or a rock stopped them.
    public void CullTick()
    {
        for (int i = _bolts.Count - 1; i >= 0; i--)
        {
            var pv = _bolts[i];
            if (pv.Expired)
            {
                if (pv.ImpactAtExpiry)
                    Spark(pv.ImpactPoint, pv.Sector);
                else if (pv.EndsOnRock && pv.Visible)
                    SfxManager.Instance?.PlayAt(SfxManager.SfxId.RockImpact, pv.Position);
                EndBolt(i, pv.ImpactAtExpiry ? pv.ImpactPoint : pv.Position);
            }
        }
    }

    // Closest point to p on segment [a, b], clamped to the endpoints.
    private static Vector3 ClosestPointOnSegment(Vector3 a, Vector3 b, Vector3 p)
    {
        Vector3 ab = b - a;
        float len2 = ab.LengthSquared();
        if (len2 < 1e-6f)
            return a;
        return a + ab * Mathf.Clamp((p - a).Dot(ab) / len2, 0f, 1f);
    }

    // World rebuild.
    public void Clear()
    {
        _field.Clear();
        _pendingBeams.Clear();
    }
}
