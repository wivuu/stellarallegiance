// Guided-missile sim tests (Stage 3, plan section "10. Tests" / tests/MissileTest). Console
// PASS/FAIL in the repo's test idiom (mirrors FlightModelTest/ContentTest): exits non-zero on any
// failure so CI / a manual run can gate on it.
//
// Boots the real Simulation from the live content bundle (server/content/core, copied next to
// the test binary — same seam as ContentTest) and drives it tick-by-tick with Step(), exactly the
// way SimServer's Program.cs boots it (World -> Simulation -> StartMatch), but with no network hub
// and PIGs forced off so nothing but the two ships under test ever moves.
//
// Scenarios:
//   1. Lock -> fire -> hit: hold LockTargetId on the attacker for LockTicks, assert Locked flips,
//      then hold Firing2 and assert ammo decrements, a MissileSim appears, and the target's Health
//      drops by exactly Damage * DirectHitMult within the missile's lifetime (impact gone-reason 1).
//   2. Coast and expire: kill the target (Alive = false) right after launch — the seeker's target
//      seam (ResolveSeekerTarget) invalidates it, so the missile must NOT retarget/hit anything and
//      must eventually expire (gone-reason 0).
//   3. Ammo exhaustion: hold Firing2 through the full magazine — assert exactly MagazineSize
//      launches happen (cadence-gated by FireIntervalTicks) and further Firing2 launches nothing once
//      ammo hits 0.
//   4. Determinism: run scenario 1's script twice from two freshly constructed Simulations (same
//      seed) and assert bit-identical missile positions/velocities tick-by-tick plus the same
//      impact tick and final target health.
//   5. Dumbfire: Firing2 with no completed lock still launches — unguided (TargetShipId 0), flying
//      dead straight and expiring harmlessly when aimed at nothing.
//   6. Blast splash: an enemy bystander inside BlastRadius takes exactly the inverse-square splash
//      (BlastPower * (fuse/d)^2, d measured from the reported detonation point); a friendly at the
//      same offset and an enemy parked outside BlastRadius take nothing.
//   17. SRM Dumbfire (Iron ordnance import, weapon-id 24): quick-locks in LockTicks==15, then
//       steers (low turn-rate) onto an off-boresight target and hits it.
//   19. Salvo: a rack with a launch count fires that many rounds at once, fanned out, and what is left of a
//       magazine that has fewer.
//   19b. One Frigate's Tactical Nukes bring down a garrison of either tier, shield and all, and its chaff comes out behind the hull.
//   20. Shot down: enemy fire takes a missile's hit points and sets it off where it is; its own side's shots pass it.
//   21. Enemy missiles that meet destroy each other; two of the same side fly on.
//   18. SRM Dumbfire is non-siege: never locks a base lock id, and an unlocked launch at a base
//       detonates without damaging it (CanDamageBase is false for the whole line).

using System.Linq;
using SimServer.Content;
using SimServer.Sim;
using StellarAllegiance.Shared;

int failures = 0;
void Check(bool cond, string pass, string fail)
{
    if (cond)
        Console.WriteLine($"PASS: {pass}");
    else
    {
        Console.WriteLine($"FAIL: {fail}");
        failures++;
    }
}

// The stock bundle manifest is copied next to the test binary (csproj Content), not the cwd
// `dotnet run` uses (same seam as ContentTest).
string stockPath = Path.Combine(AppContext.BaseDirectory, "content", "core", "core.manifest.yaml");
string worldPath = Path.Combine(AppContext.BaseDirectory, "content", "core", "world.yaml");

// An unregistered sector id: World.RockGrid(sector) falls back to an empty grid and
// World.SectorRadius(sector) falls back to float.MaxValue for any id not in World.Sectors — i.e. a
// clean, boundless, asteroid-free patch of space. Parking both duelists here (instead of their real
// team bases, which sit in different sectors full of procedurally-placed rocks) keeps the missile's
// flight path deterministic and unobstructed without touching any sim/content code.
const uint EmptySector = 999;

// Boot a fresh Simulation exactly the way SimServer's Program.cs does (World -> Simulation ->
// StartMatch), but with PIGs forced off (no network hub is present to gate them, and a stray
// SIM_PIGS env var must not be able to spawn a drone into the test).
Simulation BootSim(ulong seed)
{
    var content = ContentLoader.Load(stockPath, worldPath);
    // The bomber (class 2, the torpedo carrier) is tech-gated behind the `bomber` tech at match start
    // (StrategyTest's subject); this suite sieges bases with bombers, so seed the tech into the
    // faction base so StartMatch unlocks class 2.
    content.Start.BaseTechs.Add("bomber");
    content.Start.BaseTechs.Add("supremacy-1"); // unlock the Enh Fighter hull (gated since Phase 4)
    foreach (var b in content.Bases)
        b.HullRegen = 0f; // isolate raw base damage from repair too (also ShieldTest)
    var world = new World(seed, content.World, content.Bases[0].MaxHealth, content.Start, content.Ships);
    var sim = new Simulation(world, content);
    sim.PigsEnabled = false;
    sim.MinersEnabled = false; // isolate from the auto-seeded team miner (mirrors PigsEnabled)
    sim.ShieldsEnabled = false; // isolate raw missile/blast damage from shield absorption (ShieldTest covers shields)
    sim.AttributesEnabled = false; // Phase 6: neutral ×1.0 — this suite asserts pre-multiplier missile/base damage
    sim.FogEnabled = false; // isolate lock mechanics from the fog radar-visibility gate (FogTest covers fog); vision is a 2 Hz async pass this suite never waits on

    sim.StartMatch(); // Lobby -> Active: resolves team unlocks + seeds economy, so spawns are allowed
    return sim;
}

// Spawn a seeker-armed attacker vs an enemy fighter. The Iron Coalition fighter is an all-gun
// hull whose gun-typed mounts no longer take racks (mount-type gate), so the attacker is a SCOUT
// carrying a seeker rack (weapon-id 3) on its untyped empty hardpoint 1, with the old default 2
// sensor-decoy hold — so the lock/launch scenarios below still have a seeker to fire. Reposition
// them nose-to-nose in the empty sector well inside LockRange, and return the seeker missile's
// projected WeaponDef (weapon-id 3) alongside the two ShipSims.
(Simulation sim, Simulation.ShipSim attacker, Simulation.ShipSim target, WeaponDef seeker) SetupDuel(ulong seed)
{
    var sim = BootSim(seed);
    sim.EnqueueJoin(
        1,
        team: 0,
        cls: FlightModel.ClassScout,
        cargo: new (uint, byte)[] { (3u, 2) }, // 2 sensor-decoy (old default hold)
        mounts: new (byte, uint)[] { (1, 3u) }
    ); // scout hp index 1 = seeker rack
    sim.EnqueueJoin(2, team: 1, cls: FlightModel.ClassFighter);
    sim.Step(); // tick 1: DrainQueues -> ProcessRespawns spawns both ships this very step

    var attacker = sim.Ships.First(s => s.OwnerClientId == 1);
    var target = sim.Ships.First(s => s.OwnerClientId == 2);

    // Reposition clear of the real bases/asteroids: attacker at the origin facing +Z, target
    // 300 units straight down the attacker's nose (LockRange is 1200, well clear).
    attacker.SectorId = EmptySector;
    attacker.State.Pos = new Vec3(0f, 0f, 0f);
    attacker.State.Vel = new Vec3(0f, 0f, 0f);
    attacker.State.Rot = Quat.Identity;
    attacker.State.AngVel = new Vec3(0f, 0f, 0f);

    target.SectorId = EmptySector;
    target.State.Pos = new Vec3(0f, 0f, 300f);
    target.State.Vel = new Vec3(0f, 0f, 0f);
    target.State.Rot = Quat.Identity;
    target.State.AngVel = new Vec3(0f, 0f, 0f);

    var seeker = sim.Content.Weapons.First(w => w.WeaponId == 3);
    return (sim, attacker, target, seeker);
}

Simulation.MissileSim? FindMissile(Simulation sim, ulong id)
{
    foreach (var m in sim.Missiles)
        if (m.MissileId == id)
            return m;
    return null;
}

// ---- 1. Lock -> fire -> hit -------------------------------------------------------------------
{
    var (sim, attacker, target, seeker) = SetupDuel(seed: 1);

    Check(
        attacker.MissileAmmo == seeker.MagazineSize && !attacker.Locked && attacker.LockProgress == 0,
        $"attacker spawns with a full magazine ({seeker.MagazineSize}) and no lock",
        $"attacker spawn state wrong (ammo {attacker.MissileAmmo}, locked {attacker.Locked}, progress {attacker.LockProgress})"
    );

    // Hold LockTargetId for LockTicks-1 ticks: still building, not yet locked.
    for (uint i = 1; i < seeker.LockTicks; i++)
    {
        attacker.HeldInput = new ShipInputState { LockTargetId = target.ShipId };
        sim.Step();
    }
    Check(
        !attacker.Locked && attacker.LockProgress == seeker.LockTicks - 1,
        $"lock still building after {seeker.LockTicks - 1} ticks (progress {attacker.LockProgress})",
        $"lock state wrong before completion (locked={attacker.Locked}, progress={attacker.LockProgress})"
    );

    // One more valid tick reaches LockTicks -> Locked flips.
    attacker.HeldInput = new ShipInputState { LockTargetId = target.ShipId };
    sim.Step();
    Check(
        attacker.Locked && attacker.LockProgress == seeker.LockTicks,
        $"locked after {seeker.LockTicks} ticks (~{seeker.LockTicks / (double)Simulation.TickHz:0.0}s)",
        $"failed to lock after {seeker.LockTicks} ticks (locked={attacker.Locked}, progress={attacker.LockProgress})"
    );

    // Firing2 launches exactly one missile (ammo decrements, MissileSim appears).
    byte ammoBeforeFire = attacker.MissileAmmo;
    attacker.HeldInput = new ShipInputState { LockTargetId = target.ShipId, Firing2 = true };
    sim.Step();
    Check(
        attacker.MissileAmmo == ammoBeforeFire - 1,
        $"MissileAmmo decremented on launch ({ammoBeforeFire} -> {attacker.MissileAmmo})",
        $"MissileAmmo did not decrement on launch (stayed {attacker.MissileAmmo})"
    );
    Check(
        sim.Missiles.Count == 1,
        "exactly one MissileSim appears after launch",
        $"expected 1 missile in flight, found {sim.Missiles.Count}"
    );
    var mis = sim.Missiles[0];
    Check(
        mis.OwnerShipId == attacker.ShipId && mis.TargetShipId == target.ShipId && mis.WeaponId == seeker.WeaponId,
        "launched missile carries the right owner/target/weapon-id",
        $"launched missile fields wrong (owner {mis.OwnerShipId}, target {mis.TargetShipId}, weapon {mis.WeaponId})"
    );
    ulong missileId = mis.MissileId;

    // Stop firing (single-shot for this scenario) and let the missile fly to impact.
    attacker.HeldInput = new ShipInputState { LockTargetId = target.ShipId, Firing2 = false };
    float healthBeforeImpact = target.Health;
    bool impactSeen = false;
    byte impactReason = 255;
    for (uint i = 0; i < seeker.ProjectileLifeTicks + 5 && !impactSeen; i++)
    {
        sim.Step();
        foreach (var g in sim.Events.MissileGone)
            if (g.id == missileId)
            {
                impactSeen = true;
                impactReason = g.reason;
            }
    }
    Check(
        impactSeen,
        "missile resolves within its lifetime (Events.MissileGone fires)",
        "missile never resolved (no Events.MissileGone entry) within ProjectileLifeTicks"
    );
    Check(
        impactReason == 1,
        $"missile gone-reason is impact (1), got {impactReason}",
        $"missile gone-reason was {impactReason}, expected impact (1)"
    );
    Check(
        sim.Missiles.Count == 0,
        "missile removed from Missiles after resolving",
        $"missile list still has {sim.Missiles.Count} entries"
    );
    float directDamage = seeker.Damage * seeker.DirectHitMult;
    Check(
        target.Health == healthBeforeImpact - directDamage,
        $"target took exactly Damage * DirectHitMult = {directDamage} damage (health {healthBeforeImpact} -> {target.Health})",
        $"target health wrong after impact: {healthBeforeImpact} -> {target.Health}, expected {healthBeforeImpact - directDamage}"
    );
}

// ---- 2. Coast and expire -----------------------------------------------------------------------
{
    var (sim, attacker, target, seeker) = SetupDuel(seed: 2);
    for (uint i = 0; i < seeker.LockTicks; i++)
    {
        attacker.HeldInput = new ShipInputState { LockTargetId = target.ShipId };
        sim.Step();
    }
    attacker.HeldInput = new ShipInputState { LockTargetId = target.ShipId, Firing2 = true };
    sim.Step();
    Check(
        sim.Missiles.Count == 1,
        "one missile launched before killing the target",
        $"expected 1 missile in flight, found {sim.Missiles.Count}"
    );
    ulong missileId = sim.Missiles[0].MissileId;
    ulong lockedTargetId = sim.Missiles[0].TargetShipId;

    // Kill the target right after launch: ResolveSeekerTarget's first check is `!t.Alive` -> the
    // missile's target becomes invalid THIS tick on, with no retargeting seam to fall back to.
    target.Alive = false;
    attacker.HeldInput = new ShipInputState { LockTargetId = target.ShipId, Firing2 = false };

    float attackerHealthBefore = attacker.Health;
    bool impactSeen = false;
    bool expiredSeen = false;
    for (uint i = 0; i < seeker.ProjectileLifeTicks + 5 && !expiredSeen; i++)
    {
        sim.Step();
        foreach (var g in sim.Events.MissileGone)
        {
            if (g.id != missileId)
                continue;
            if (g.reason == 1)
                impactSeen = true;
            else
                expiredSeen = true;
        }
    }
    Check(
        sim.Missiles.Count == 0 || FindMissile(sim, missileId)?.TargetShipId == lockedTargetId,
        "coasting missile never retargets (TargetShipId field is never reassigned)",
        "coasting missile's TargetShipId changed after its target died"
    );
    Check(
        !impactSeen,
        "coasting missile never impacts anyone after its target dies",
        "coasting missile impacted despite a dead/invalid target"
    );
    Check(
        expiredSeen,
        "coasting missile eventually expires (gone-reason 0)",
        "coasting missile never expired within its lifetime"
    );
    Check(
        sim.Missiles.Count == 0,
        "missile removed from Missiles after expiring",
        $"missile list still has {sim.Missiles.Count} entries"
    );
    Check(
        attacker.Health == attackerHealthBefore,
        "attacker (owner) took no damage from its own coasting missile",
        $"attacker health changed unexpectedly ({attackerHealthBefore} -> {attacker.Health})"
    );
}

// ---- 3. Ammo exhaustion -------------------------------------------------------------------------
{
    var (sim, attacker, target, seeker) = SetupDuel(seed: 3);
    for (uint i = 0; i < seeker.LockTicks; i++)
    {
        attacker.HeldInput = new ShipInputState { LockTargetId = target.ShipId };
        sim.Step();
    }

    byte launches = 0;
    byte lastAmmo = attacker.MissileAmmo;
    // LockTicks would need to be re-earned if the target ever actually died to the barrage, so keep
    // it topped up every tick (irrelevant to this scenario — it only cares about launch/ammo
    // bookkeeping, not damage) — set BEFORE Step() so the same-tick impact never brings it to 0.
    uint exhaustTicks = seeker.FireIntervalTicks * (uint)seeker.MagazineSize + 40;
    for (uint i = 0; i < exhaustTicks; i++)
    {
        target.Health = 1_000_000f;
        attacker.HeldInput = new ShipInputState { LockTargetId = target.ShipId, Firing2 = true };
        sim.Step();
        if (attacker.MissileAmmo < lastAmmo)
        {
            launches += (byte)(lastAmmo - attacker.MissileAmmo);
            lastAmmo = attacker.MissileAmmo;
        }
    }
    Check(
        launches == seeker.MagazineSize,
        $"fired exactly MagazineSize ({seeker.MagazineSize}) missiles before running dry",
        $"launched {launches} missiles, expected {seeker.MagazineSize}"
    );
    Check(attacker.MissileAmmo == 0, "ammo reached exactly 0", $"ammo left at {attacker.MissileAmmo}");

    // Further Firing2 (held, still locked) launches nothing further: no new missile id ever appears.
    var knownIds = new HashSet<ulong>(sim.Missiles.Select(m => m.MissileId));
    bool sawNewMissile = false;
    for (int i = 0; i < 60; i++)
    {
        target.Health = 1_000_000f;
        attacker.HeldInput = new ShipInputState { LockTargetId = target.ShipId, Firing2 = true };
        sim.Step();
        foreach (var m in sim.Missiles)
            if (knownIds.Add(m.MissileId))
                sawNewMissile = true;
    }
    Check(
        !sawNewMissile && attacker.MissileAmmo == 0,
        "Firing2 held at 0 ammo launches nothing further (ammo stays pinned at 0)",
        $"ammo-exhausted attacker still launched a missile (ammo={attacker.MissileAmmo}, sawNewMissile={sawNewMissile})"
    );
}

// ---- 4. Determinism ------------------------------------------------------------------------------
(List<Vec3> pos, List<Vec3> vel, uint impactTick, float finalHealth) RunScenario1(ulong seed)
{
    var (sim, attacker, target, seeker) = SetupDuel(seed);
    for (uint i = 0; i < seeker.LockTicks; i++)
    {
        attacker.HeldInput = new ShipInputState { LockTargetId = target.ShipId };
        sim.Step();
    }
    attacker.HeldInput = new ShipInputState { LockTargetId = target.ShipId, Firing2 = true };
    sim.Step();
    ulong missileId = sim.Missiles[0].MissileId;
    attacker.HeldInput = new ShipInputState { LockTargetId = target.ShipId, Firing2 = false };

    var positions = new List<Vec3>();
    var velocities = new List<Vec3>();
    uint impactTick = 0;
    for (uint i = 0; i < seeker.ProjectileLifeTicks + 5 && impactTick == 0; i++)
    {
        sim.Step();
        var mis = FindMissile(sim, missileId);
        if (mis is not null)
        {
            positions.Add(mis.Pos);
            velocities.Add(mis.Vel);
        }
        foreach (var g in sim.Events.MissileGone)
            if (g.id == missileId && g.reason == 1)
                impactTick = sim.Tick;
    }
    return (positions, velocities, impactTick, target.Health);
}

{
    var run1 = RunScenario1(555);
    var run2 = RunScenario1(555);

    bool same =
        run1.impactTick != 0
        && run1.impactTick == run2.impactTick
        && run1.finalHealth == run2.finalHealth
        && run1.pos.Count == run2.pos.Count
        && run1.vel.Count == run2.vel.Count;
    if (same)
    {
        for (int i = 0; i < run1.pos.Count; i++)
        {
            var (a, b) = (run1.pos[i], run2.pos[i]);
            var (va, vb) = (run1.vel[i], run2.vel[i]);
            if (a.X != b.X || a.Y != b.Y || a.Z != b.Z || va.X != vb.X || va.Y != vb.Y || va.Z != vb.Z)
            {
                same = false;
                break;
            }
        }
    }
    Check(
        same,
        $"two fresh Simulations produce bit-identical missile flight ({run1.pos.Count} ticks, impact tick {run1.impactTick}, final health {run1.finalHealth})",
        "missile trajectories/impact/final-health diverged between two fresh Simulation runs (determinism broken)"
    );
}

// ---- 5. Dumbfire (no lock) -----------------------------------------------------------------------
// A launch does NOT require a lock: Firing2 before the lock completes releases an UNGUIDED round —
// TargetShipId 0, dead-straight flight (no steering), expiring harmlessly if aimed at nothing.
{
    var (sim, attacker, target, seeker) = SetupDuel(seed: 4);

    // Park the target far off the attacker's boresight so a straight +Z shot cannot clip it, while
    // keeping it lockable-range close (proves the miss is "unguided", not "out of reach").
    target.State.Pos = new Vec3(400f, 0f, 300f);

    // Fire on the very first tick: lock is still at progress 1 (nowhere near LockTicks).
    byte ammoBefore = attacker.MissileAmmo;
    attacker.HeldInput = new ShipInputState { LockTargetId = target.ShipId, Firing2 = true };
    sim.Step();
    Check(
        !attacker.Locked && attacker.MissileAmmo == ammoBefore - 1 && sim.Missiles.Count == 1,
        "unlocked Firing2 still launches (dumbfire)",
        $"dumbfire launch wrong (locked={attacker.Locked}, ammo {ammoBefore} -> {attacker.MissileAmmo}, missiles {sim.Missiles.Count})"
    );
    var dumb = sim.Missiles[0];
    ulong dumbId = dumb.MissileId;
    Check(
        dumb.TargetShipId == 0,
        "dumbfire round carries no seeker target (TargetShipId 0)",
        $"dumbfire round has TargetShipId {dumb.TargetShipId}, expected 0 (must not inherit the un-locked request)"
    );

    // Straight flight: with no target the round only accelerates along its launch direction —
    // the velocity's lateral (X/Y) components stay exactly zero every tick it lives.
    attacker.HeldInput = new ShipInputState { LockTargetId = target.ShipId, Firing2 = false };
    float targetHealthBefore = target.Health;
    bool veered = false;
    bool expiredSeen = false;
    bool impactSeen = false;
    for (uint i = 0; i < seeker.ProjectileLifeTicks + 5 && !expiredSeen && !impactSeen; i++)
    {
        sim.Step();
        var m = FindMissile(sim, dumbId);
        if (m is not null && (m.Vel.X != 0f || m.Vel.Y != 0f))
            veered = true;
        foreach (var g in sim.Events.MissileGone)
            if (g.id == dumbId)
            {
                if (g.reason == 1)
                    impactSeen = true;
                else
                    expiredSeen = true;
            }
    }
    Check(
        !veered,
        "dumbfire round flies dead straight (no steering without a lock)",
        "dumbfire round veered off its launch direction"
    );
    Check(
        expiredSeen && !impactSeen && target.Health == targetHealthBefore,
        "off-boresight dumbfire expires harmlessly (no homing, no damage)",
        $"dumbfire resolved wrong (expired={expiredSeen}, impact={impactSeen}, target health {targetHealthBefore} -> {target.Health})"
    );
}

// ---- 6. Blast splash (inverse-square indirect damage) ---------------------------------------------
{
    var (sim, attacker, target, seeker) = SetupDuel(seed: 6);

    // Three bystanders around the target at (0,0,300): an enemy 15u off (inside BlastRadius 25), a
    // friendly at the mirrored offset, and an enemy 500u downrange (far outside the blast). 15u
    // lateral also keeps them clear of the missile's sweep corridor (hull bounding + fuse width).
    sim.EnqueueJoin(3, team: 1, cls: FlightModel.ClassFighter);
    sim.EnqueueJoin(4, team: 0, cls: FlightModel.ClassFighter);
    sim.EnqueueJoin(5, team: 1, cls: FlightModel.ClassFighter);
    sim.Step();
    var enemyNear = sim.Ships.First(s => s.OwnerClientId == 3);
    var friendlyNear = sim.Ships.First(s => s.OwnerClientId == 4);
    var enemyFar = sim.Ships.First(s => s.OwnerClientId == 5);
    foreach (
        var (s, pos) in new[]
        {
            (enemyNear, new Vec3(15f, 0f, 300f)),
            (friendlyNear, new Vec3(-15f, 0f, 300f)),
            (enemyFar, new Vec3(0f, 0f, 800f)),
        }
    )
    {
        s.SectorId = EmptySector;
        s.State.Pos = pos;
        s.State.Vel = new Vec3(0f, 0f, 0f);
        s.State.Rot = Quat.Identity;
        s.State.AngVel = new Vec3(0f, 0f, 0f);
    }

    for (uint i = 0; i < seeker.LockTicks; i++)
    {
        attacker.HeldInput = new ShipInputState { LockTargetId = target.ShipId };
        sim.Step();
    }
    attacker.HeldInput = new ShipInputState { LockTargetId = target.ShipId, Firing2 = true };
    sim.Step();
    Check(
        sim.Missiles.Count == 1,
        "blast scenario launched one missile",
        $"expected 1 missile in flight, found {sim.Missiles.Count}"
    );
    ulong missileId = sim.Missiles[0].MissileId;
    attacker.HeldInput = new ShipInputState { LockTargetId = target.ShipId, Firing2 = false };

    float targetBefore = target.Health;
    float enemyNearBefore = enemyNear.Health;
    float friendlyNearBefore = friendlyNear.Health;
    float enemyFarBefore = enemyFar.Health;
    bool impactSeen = false;
    Vec3 hitPos = default;
    for (uint i = 0; i < seeker.ProjectileLifeTicks + 5 && !impactSeen; i++)
    {
        sim.Step();
        foreach (var g in sim.Events.MissileGone)
            if (g.id == missileId && g.reason == 1)
            {
                impactSeen = true;
                hitPos = g.pos;
            }
    }
    Check(impactSeen, "blast scenario missile impacts its target", "blast scenario missile never impacted");

    // Direct victim: multiplied damage only — it is excluded from its own splash.
    Check(
        target.Health == targetBefore - seeker.Damage * seeker.DirectHitMult,
        "direct victim took Damage * DirectHitMult and no splash on top",
        $"direct victim health wrong ({targetBefore} -> {target.Health}, expected {targetBefore - seeker.Damage * seeker.DirectHitMult})"
    );

    // Enemy bystander: exact inverse-square splash, replicating the sim's f32 math bit-for-bit
    // (distance from the REPORTED detonation point; falloff = (fuse/d)^2 since d > fuse width).
    float d = (enemyNear.State.Pos - hitPos).Length();
    Check(
        d > seeker.ProjectileRadius && d <= seeker.BlastRadius,
        $"enemy bystander sits in the falloff band (fuse {seeker.ProjectileRadius} < d {d} <= blast {seeker.BlastRadius})",
        $"blast scenario geometry broken: bystander distance {d} not in ({seeker.ProjectileRadius}, {seeker.BlastRadius}]"
    );
    float expectedSplash = seeker.BlastPower * ((seeker.ProjectileRadius / d) * (seeker.ProjectileRadius / d));
    Check(
        enemyNear.Health == enemyNearBefore - expectedSplash,
        $"enemy bystander took exactly the inverse-square splash ({expectedSplash} at d {d})",
        $"enemy bystander health wrong ({enemyNearBefore} -> {enemyNear.Health}, expected {enemyNearBefore - expectedSplash})"
    );

    // No friendly fire, no over-range splash.
    Check(
        friendlyNear.Health == friendlyNearBefore,
        "friendly bystander inside the blast took nothing",
        $"friendly bystander took splash ({friendlyNearBefore} -> {friendlyNear.Health})"
    );
    Check(
        enemyFar.Health == enemyFarBefore,
        "enemy outside BlastRadius took nothing",
        $"out-of-range enemy took splash ({enemyFarBefore} -> {enemyFar.Health})"
    );
}

// ==== Base siege (anti-base torpedo + can-damage-base) ==========================================
//
// Bases only exist in their REAL sectors (World.Bases[0] team 0 in HomeSector, World.Bases[1] team
// 1 in VergeSector) — unlike the ship-vs-ship duel scenarios above, these can't be relocated to the
// sentinel EmptySector. VergeSector carries a procedural asteroid belt (World.SeedAsteroidBelt), but
// a short (~200u) dead-straight nose-on approach with the fixed content seed stays clear of it; every
// scenario below asserts gone-reason (and, for siege hits, the exact base-health delta) so a stray
// rock intercept fails loudly instead of silently passing.

// Park a ship nose-on toward `basePos`, `standoff` units back along its own +Z (world +Z, since Rot
// is set to Identity here) — mirrors SetupDuel's "target straight down the nose" convention, so an
// unguided (dumbfire) round launched dead straight already flies directly at the base.
void PositionNoseOnBase(Simulation.ShipSim ship, Vec3 basePos, float standoff = 200f)
{
    ship.SectorId = 1u; // team 1's garrison sector (the belt), where World.Bases[1] lives
    ship.State.Pos = basePos - new Vec3(0f, 0f, standoff);
    ship.State.Vel = new Vec3(0f, 0f, 0f);
    ship.State.Rot = Quat.Identity;
    ship.State.AngVel = new Vec3(0f, 0f, 0f);
}

// Join a bomber (class 2 — the only hull mounting the anti-base-torpedo rack, weapon-id 5) and
// place it nose-on ~200u from the enemy (other-team) base. Returns the ship, the projected torpedo
// WeaponDef, and the enemy base's index into World.Bases/World.BaseHealth.
(Simulation sim, Simulation.ShipSim bomber, WeaponDef torpedo, int baseIdx) SetupBaseSiege(
    ulong seed,
    int clientId = 1,
    byte team = 0
)
{
    var sim = BootSim(seed);
    sim.EnqueueJoin(clientId, team: team, cls: FlightModel.ClassBomber);
    sim.Step();
    var bomber = sim.Ships.First(s => s.OwnerClientId == clientId);

    int baseIdx = sim.World.Bases.FindIndex(b => b.Team != team);
    PositionNoseOnBase(bomber, sim.World.Bases[baseIdx].Pos);

    var torpedo = sim.Content.Weapons.First(w => w.WeaponId == 5);
    return (sim, bomber, torpedo, baseIdx);
}

// ---- 7. Torpedo siege: base-lock -> volley -> exact base damage -> match ends ------------------
{
    var (sim, bomber, torpedo, baseIdx) = SetupBaseSiege(seed: 101);
    ulong lockId = GameContent.BaseLockId(sim.World.Bases[baseIdx].Id);

    Check(
        bomber.MissileAmmo == torpedo.MagazineSize && !bomber.Locked && bomber.LockProgress == 0,
        $"bomber spawns with a full torpedo rack ({torpedo.MagazineSize}) and no base lock",
        $"bomber spawn state wrong (ammo {bomber.MissileAmmo}, locked {bomber.Locked}, progress {bomber.LockProgress})"
    );

    // Hold the base-lock target for LockTicks-1 ticks: still building, not yet locked.
    for (uint i = 1; i < torpedo.LockTicks; i++)
    {
        bomber.HeldInput = new ShipInputState { LockTargetId = lockId };
        sim.Step();
    }
    Check(
        !bomber.Locked && bomber.LockProgress == torpedo.LockTicks - 1,
        $"base lock still building after {torpedo.LockTicks - 1} ticks (progress {bomber.LockProgress})",
        $"base lock state wrong before completion (locked={bomber.Locked}, progress={bomber.LockProgress})"
    );

    // One more valid tick reaches LockTicks -> Locked flips.
    bomber.HeldInput = new ShipInputState { LockTargetId = lockId };
    sim.Step();
    Check(
        bomber.Locked && bomber.LockProgress == torpedo.LockTicks,
        $"base locked after {torpedo.LockTicks} ticks (~{torpedo.LockTicks / (double)Simulation.TickHz:0.0}s)",
        $"failed to lock the base after {torpedo.LockTicks} ticks (locked={bomber.Locked}, progress={bomber.LockProgress})"
    );

    // Volley the rack at the locked garrison until it falls. Every impact drops BaseHealth by EXACTLY
    // Damage * DirectHitMultiplier (a direct-hit-only warhead — blast never touches a base) except the
    // killing hit, which clamps at 0. ONE bomber-load must carry the whole hull: the rack magazine is
    // sized for it (launchers.yaml "MAGAZINE SIZING RULE"), with a spare round for a wasted shot.
    float directDamage = torpedo.Damage * torpedo.DirectHitMult;
    float healthBefore = sim.World.BaseHealth[baseIdx];
    int hitsToKill = (int)MathF.Ceiling(healthBefore / directDamage);
    Check(
        hitsToKill < torpedo.MagazineSize,
        $"one torpedo rack ({torpedo.MagazineSize} rounds) covers the {hitsToKill} hits a garrison takes ({healthBefore} armor / {directDamage} per hit) with a round to spare",
        $"rack too small to crack a garrison alone: {torpedo.MagazineSize} rounds vs {hitsToKill} hits needed at {directDamage}/hit"
    );

    var healthDeltas = new List<float>();
    byte launches = 0;
    byte lastAmmo = bomber.MissileAmmo;
    // A launcher's real cycle is the reload-widened window (the torpedo's load-time dominates its
    // fire interval), not the bare cadence; budget the whole magazine plus the last round's flight.
    uint cycle = FireCadence.LoadIntervalTicks(torpedo.FireIntervalTicks, torpedo.ReloadTicks);
    uint rackTicks = cycle * (uint)torpedo.MagazineSize + 200;
    for (uint i = 0; i < rackTicks && sim.Phase != Simulation.PhaseEnded; i++)
    {
        float before = sim.World.BaseHealth[baseIdx];
        bomber.HeldInput = new ShipInputState { LockTargetId = lockId, Firing2 = true };
        sim.Step();
        if (bomber.MissileAmmo < lastAmmo)
        {
            launches += (byte)(lastAmmo - bomber.MissileAmmo);
            lastAmmo = bomber.MissileAmmo;
        }
        float after = sim.World.BaseHealth[baseIdx];
        if (after != before)
            healthDeltas.Add(before - after);
    }
    float healthAfterRack = sim.World.BaseHealth[baseIdx];
    Check(
        healthAfterRack == 0f && healthDeltas.Count == hitsToKill,
        $"ONE bomber's rack destroyed the garrison in {hitsToKill} direct hits ({healthBefore} -> 0)",
        $"one rack did not crack the garrison (health {healthAfterRack} after {healthDeltas.Count} impacts, {launches} torpedoes launched)"
    );
    Check(
        launches == hitsToKill && bomber.MissileAmmo > 0,
        $"the kill cost {launches} of the rack's {torpedo.MagazineSize} rounds ({bomber.MissileAmmo} left in the rack)",
        $"rack bookkeeping wrong (launched {launches}, expected {hitsToKill}; ammo left {bomber.MissileAmmo} of {torpedo.MagazineSize})"
    );
    Check(
        healthDeltas.Count > 0
            && healthDeltas.Take(healthDeltas.Count - 1).All(d => d == directDamage)
            && healthDeltas.Sum() == healthBefore,
        $"every base impact dealt exactly Damage * DirectHitMultiplier ({directDamage}), the killing hit clamping at 0",
        $"base health deltas wrong: [{string.Join(", ", healthDeltas)}], expected {directDamage} each (a stray delta usually means a rock/ship intercepted a torpedo)"
    );

    Check(
        sim.Phase == Simulation.PhaseEnded && sim.Winner == 0,
        $"destroying the enemy base ends the match (team 0 wins) (phase={sim.Phase}, winner={sim.Winner})",
        $"match didn't end correctly after the base fell (phase={sim.Phase}, winner={sim.Winner}, base health {sim.World.BaseHealth[baseIdx]})"
    );
}

// ---- 8. Non-siege: a seeker rack can never lock a base ------------------------------------------
{
    var sim = BootSim(seed: 102);
    // No hull mounts a seeker by default — arm a scout's empty missile-typed hp1 with one (the
    // fighter's gun mounts no longer take racks) so this scenario actually exercises a seeker-vs-base lock.
    sim.EnqueueJoin(
        1,
        team: 0,
        cls: FlightModel.ClassScout,
        cargo: new (uint, byte)[] { (3u, 2) },
        mounts: new (byte, uint)[] { (1, 3u) }
    );
    sim.Step();
    var ship = sim.Ships.First(s => s.OwnerClientId == 1);
    int baseIdx = sim.World.Bases.FindIndex(b => b.Team != ship.Team);
    PositionNoseOnBase(ship, sim.World.Bases[baseIdx].Pos);

    var seeker = sim.Content.Weapons.First(w => w.WeaponId == 3);
    ulong lockId = GameContent.BaseLockId(sim.World.Bases[baseIdx].Id);

    bool everLocked = false;
    for (uint i = 0; i < seeker.LockTicks * 2; i++)
    {
        ship.HeldInput = new ShipInputState { LockTargetId = lockId };
        sim.Step();
        if (ship.Locked)
            everLocked = true;
    }
    Check(
        !everLocked && !ship.Locked && ship.LockProgress == 0,
        "a seeker (non-siege weapon) never locks a base lock id",
        $"ship unexpectedly progressed/latched a base lock (everLocked={everLocked}, locked={ship.Locked}, progress={ship.LockProgress})"
    );
}

// ---- 9. Non-siege: a dumbfired seeker detonates on the base hull but deals no base damage --------
{
    var sim = BootSim(seed: 103);
    // Arm a scout's empty missile-typed hp1 with the seeker (see scenario 8) so it actually has
    // something to dumbfire — no stock hull mounts one by default.
    sim.EnqueueJoin(
        1,
        team: 0,
        cls: FlightModel.ClassScout,
        cargo: new (uint, byte)[] { (3u, 2) },
        mounts: new (byte, uint)[] { (1, 3u) }
    );
    sim.Step();
    var ship = sim.Ships.First(s => s.OwnerClientId == 1);
    int baseIdx = sim.World.Bases.FindIndex(b => b.Team != ship.Team);
    PositionNoseOnBase(ship, sim.World.Bases[baseIdx].Pos);

    var seeker = sim.Content.Weapons.First(w => w.WeaponId == 3);
    float baseHealthBefore = sim.World.BaseHealth[baseIdx];

    ship.HeldInput = new ShipInputState { Firing2 = true }; // no lock -> dumbfire, straight at the base
    sim.Step();
    Check(
        sim.Missiles.Count == 1,
        "dumbfire seeker launched toward the base",
        $"expected 1 missile, found {sim.Missiles.Count}"
    );
    ulong dumbId = sim.Missiles[0].MissileId;
    Check(
        sim.Missiles[0].TargetShipId == 0,
        "dumbfire seeker carries no target (unguided)",
        $"dumbfire seeker has target {sim.Missiles[0].TargetShipId}"
    );
    ship.HeldInput = new ShipInputState { Firing2 = false };

    bool impactSeen = false;
    byte impactReason = 255;
    for (uint i = 0; i < seeker.ProjectileLifeTicks + 5 && !impactSeen; i++)
    {
        sim.Step();
        foreach (var g in sim.Events.MissileGone)
            if (g.id == dumbId)
            {
                impactSeen = true;
                impactReason = g.reason;
            }
    }
    Check(
        impactSeen && impactReason == 1,
        $"dumbfire seeker detonates on the base hull (gone-reason 1), got {impactReason}",
        $"dumbfire seeker never impacted (impactSeen={impactSeen}, reason={impactReason})"
    );
    Check(
        sim.World.BaseHealth[baseIdx] == baseHealthBefore,
        "the seeker's base impact leaves BaseHealth unchanged (non-siege weapon)",
        $"BaseHealth changed from a non-siege missile impact ({baseHealthBefore} -> {sim.World.BaseHealth[baseIdx]})"
    );
}

// ---- 10. Non-siege: bomber cannon fire point-blank on the base leaves it untouched ---------------
{
    var sim = BootSim(seed: 104);
    sim.EnqueueJoin(1, team: 0, cls: FlightModel.ClassBomber);
    sim.Step();
    var bomber = sim.Ships.First(s => s.OwnerClientId == 1);
    int baseIdx = sim.World.Bases.FindIndex(b => b.Team != bomber.Team);
    PositionNoseOnBase(bomber, sim.World.Bases[baseIdx].Pos, standoff: 60f); // point-blank

    var cannon = sim.Content.Weapons.First(w => w.WeaponId == 2);
    float baseHealthBefore = sim.World.BaseHealth[baseIdx];
    for (uint i = 0; i < cannon.FireIntervalTicks * 3 + 20; i++)
    {
        bomber.HeldInput = new ShipInputState { Firing = true };
        sim.Step();
    }
    Check(
        sim.World.BaseHealth[baseIdx] == baseHealthBefore,
        "bomber cannon fire point-blank on the base leaves BaseHealth unchanged (guns no longer damage bases)",
        $"BaseHealth changed from bomber cannon fire ({baseHealthBefore} -> {sim.World.BaseHealth[baseIdx]})"
    );
}

// ---- 11. Determinism: replay the base-siege script on two fresh Simulations ----------------------
// A self-contained replica of scenario 7's script (lock -> volley, with a second bomber joining only
// if the first one's rack somehow runs dry first), tracking every in-flight missile's position/
// velocity per tick + every gone event, so a replay diverging anywhere (steering, collision order,
// base-health bookkeeping) is caught.
(
    List<(uint tick, ulong id, Vec3 pos, Vec3 vel)> flight,
    List<(uint tick, ulong id, byte reason)> gone,
    float finalHealth,
    byte finalPhase,
    byte finalWinner
) RunSiegeScript(ulong seed)
{
    var (sim, bomber, torpedo, baseIdx) = SetupBaseSiege(seed);
    ulong lockId = GameContent.BaseLockId(sim.World.Bases[baseIdx].Id);

    var flight = new List<(uint, ulong, Vec3, Vec3)>();
    var gone = new List<(uint, ulong, byte)>();
    void Record()
    {
        foreach (var m in sim.Missiles)
            flight.Add((sim.Tick, m.MissileId, m.Pos, m.Vel));
        foreach (var g in sim.Events.MissileGone)
            gone.Add((sim.Tick, g.id, g.reason));
    }

    for (uint i = 0; i < torpedo.LockTicks; i++)
    {
        bomber.HeldInput = new ShipInputState { LockTargetId = lockId };
        sim.Step();
        Record();
    }

    var active = bomber;
    int nextClientId = 2;
    bool waitingForSecond = false;
    uint budget = torpedo.FireIntervalTicks * (uint)torpedo.MagazineSize * 2 + 400;
    for (uint i = 0; i < budget && sim.Phase != Simulation.PhaseEnded; i++)
    {
        if (active.MissileAmmo > 0)
        {
            active.HeldInput = new ShipInputState { LockTargetId = lockId, Firing2 = true };
        }
        else if (!waitingForSecond)
        {
            active.HeldInput = new ShipInputState();
            sim.EnqueueJoin(nextClientId, team: 0, cls: FlightModel.ClassBomber);
            waitingForSecond = true;
        }
        else
        {
            var next = sim.Ships.FirstOrDefault(s => s.OwnerClientId == nextClientId);
            if (next is not null)
            {
                PositionNoseOnBase(next, sim.World.Bases[baseIdx].Pos);
                active = next;
                waitingForSecond = false;
                active.HeldInput = new ShipInputState { Firing2 = true }; // already nose-on: dumbfire finishes it
            }
        }
        sim.Step();
        Record();
    }

    return (flight, gone, sim.World.BaseHealth[baseIdx], sim.Phase, sim.Winner);
}

{
    var run1 = RunSiegeScript(seed: 777);
    var run2 = RunSiegeScript(seed: 777);

    bool same =
        run1.finalPhase == Simulation.PhaseEnded
        && run1.finalPhase == run2.finalPhase
        && run1.finalWinner == run2.finalWinner
        && run1.finalHealth == run2.finalHealth
        && run1.flight.Count == run2.flight.Count
        && run1.gone.Count == run2.gone.Count;
    if (same)
    {
        for (int i = 0; i < run1.flight.Count; i++)
        {
            var (t1, id1, p1, v1) = run1.flight[i];
            var (t2, id2, p2, v2) = run2.flight[i];
            if (
                t1 != t2
                || id1 != id2
                || p1.X != p2.X
                || p1.Y != p2.Y
                || p1.Z != p2.Z
                || v1.X != v2.X
                || v1.Y != v2.Y
                || v1.Z != v2.Z
            )
            {
                same = false;
                break;
            }
        }
    }
    if (same)
    {
        for (int i = 0; i < run1.gone.Count; i++)
        {
            var (t1, id1, r1) = run1.gone[i];
            var (t2, id2, r2) = run2.gone[i];
            if (t1 != t2 || id1 != id2 || r1 != r2)
            {
                same = false;
                break;
            }
        }
    }
    Check(
        same,
        $"two fresh Simulations replay the base-siege script bit-identically ({run1.flight.Count} flight samples, {run1.gone.Count} gone events, final base health {run1.finalHealth}, winner {run1.finalWinner})",
        "base-siege script diverged between two fresh Simulation runs (determinism broken)"
    );
}

// ==== Chaff / dock-refund (Track A) =============================================================
//
// Chaff decoys use MinefieldLayout.Hash01(missileId, chaffId) < strength/(strength+resistance) as a
// STATELESS pure-hash roll (D5), so a decoy's outcome is fully determined by the two ids. The
// scenarios below exploit that: they drop a real cloud of puffs, then reposition (mutate) the puffs
// — ChaffSim is a reference type exposed via sim.Chaff — to place a KNOWN-winning (or known-losing)
// puff squarely on the missile's path and banish the rest to another sector. That makes the decoy
// (or non-decoy) deterministic without depending on flight-geometry luck, and asserts the exact
// substitution/resistance behaviour rather than a coin flip.

// Lock the attacker onto `targetId` for the full LockTicks, then Firing2 once to launch a single
// guided round; returns its MissileSim (asserts exactly one launched).
Simulation.MissileSim LockAndFire(Simulation sim, Simulation.ShipSim attacker, ulong targetId, WeaponDef w)
{
    for (uint i = 0; i < w.LockTicks; i++)
    {
        attacker.HeldInput = new ShipInputState { LockTargetId = targetId };
        sim.Step();
    }
    attacker.HeldInput = new ShipInputState { LockTargetId = targetId, Firing2 = true };
    sim.Step();
    attacker.HeldInput = new ShipInputState { LockTargetId = targetId, Firing2 = false };
    return sim.Missiles.Single();
}

// Force `ship` to eject `count` chaff puffs in `count` consecutive ticks by zeroing the cadence gate
// each step (the server's LastChaffTick debounce is what a normal held-input replay trips over — a
// test may legitimately bypass it to lay a cloud fast). The dropper stays put, so every puff spawns
// clustered at its aft; the caller repositions the ones it cares about afterwards.
void LayChaffCloud(Simulation sim, Simulation.ShipSim ship, int count)
{
    ship.ChaffAmmo = (byte)count;
    for (int i = 0; i < count; i++)
    {
        ship.LastChaffTick = 0; // bypass the FireIntervalTicks debounce for a dense cloud
        ship.HeldInput = new ShipInputState { DropChaff = true };
        sim.Step();
    }
    ship.HeldInput = new ShipInputState();
}

// ---- 12. Chaff decoys a seeker (lock breaks, missile pops on the puff, target unharmed) ----------
{
    var (sim, attacker, target, seeker) = SetupDuel(seed: 12);
    var mis = LockAndFire(sim, attacker, target.ShipId, seeker);
    ulong missileId = mis.MissileId;
    Check(
        mis.TargetShipId == target.ShipId,
        "seeker launched locked onto the target ship",
        $"seeker target wrong ({mis.TargetShipId})"
    );

    // Lay a cloud from the target (puffs spawn ~4u aft of it at z≈296, far from the missile still
    // near the origin — no premature decoy), then find a puff whose id WINS the decoy roll.
    LayChaffCloud(sim, target, 12);
    Simulation.ChaffSim? winner = null;
    foreach (var c in sim.Chaff)
    {
        float pWin = c.Strength / MathF.Max(1e-3f, c.Strength + seeker.ChaffResistance);
        if (MinefieldLayout.Hash01(missileId, c.ChaffId) < pWin)
        {
            winner = c;
            break;
        }
    }
    Check(
        winner is not null,
        "the chaff cloud contains a puff that wins the seeker decoy roll",
        "no winning puff found in the cloud (seeker decoy roll)"
    );

    // Plant the winner squarely on the missile's +Z path at z=200 (80u short of the target at 300,
    // well beyond the 25u blast so its detonation can't splash the target); banish every other puff
    // to a different sector so the missile can only ever roll against this one.
    Vec3 interceptPos = new(0f, 0f, 200f);
    foreach (var c in sim.Chaff)
    {
        if (c == winner)
        {
            c.Pos = interceptPos;
            c.Vel = new Vec3(0f, 0f, 0f);
        }
        else
        {
            c.SectorId = 998; // out of the missile's sector (999) → never a decoy candidate
        }
    }

    float targetHealthStart = target.Health;
    bool decoyed = false;
    ulong decoyId = 0;
    bool goneSeen = false;
    byte goneReason = 255;
    Vec3 gonePos = default;
    for (uint i = 0; i < seeker.ProjectileLifeTicks + 5 && !goneSeen; i++)
    {
        sim.Step();
        var m = FindMissile(sim, missileId);
        if (m is not null && m.TargetShipId == 0 && m.DecoyChaffId != 0)
        {
            decoyed = true;
            decoyId = m.DecoyChaffId;
        }
        foreach (var g in sim.Events.MissileGone)
            if (g.id == missileId)
            {
                goneSeen = true;
                goneReason = g.reason;
                gonePos = g.pos;
            }
    }
    Check(
        decoyed && decoyId == winner!.ChaffId,
        "seeker's ship-lock breaks and it homes on the winning puff (TargetShipId→0, DecoyChaffId set)",
        $"seeker was not decoyed onto the winning puff (decoyed={decoyed}, decoyId={decoyId}, winner={winner!.ChaffId})"
    );
    Check(
        goneSeen && goneReason == 1,
        $"decoyed seeker detonates (MissileGone reason 1), got {goneReason}",
        $"decoyed seeker never detonated (goneSeen={goneSeen}, reason={goneReason})"
    );
    Check(
        (gonePos - target.State.Pos).Length() > seeker.BlastRadius,
        $"decoy detonation is clear of the target (>{seeker.BlastRadius}u away)",
        $"decoy detonated within blast range of the target (dist {(gonePos - target.State.Pos).Length()})"
    );
    Check(
        target.Health == targetHealthStart,
        "decoyed target takes no damage (no direct hit, no splash)",
        $"target took damage despite being decoyed away ({targetHealthStart} -> {target.Health})"
    );
}

// ---- 13. Chaff resistance: a torpedo (resistance 2.5) shrugs off a losing-roll cloud -------------
{
    var sim = BootSim(seed: 13);
    sim.EnqueueJoin(1, team: 0, cls: FlightModel.ClassBomber); // bomber mounts the torpedo rack (id 5)
    sim.EnqueueJoin(2, team: 1, cls: FlightModel.ClassBomber);
    sim.Step();
    var attacker = sim.Ships.First(s => s.OwnerClientId == 1);
    var target = sim.Ships.First(s => s.OwnerClientId == 2);
    foreach (var (s, pos) in new[] { (attacker, new Vec3(0f, 0f, 0f)), (target, new Vec3(0f, 0f, 400f)) })
    {
        s.SectorId = EmptySector;
        s.State.Pos = pos;
        s.State.Vel = new Vec3(0f, 0f, 0f);
        s.State.Rot = Quat.Identity;
        s.State.AngVel = new Vec3(0f, 0f, 0f);
    }
    var torpedo = sim.Content.Weapons.First(w => w.WeaponId == 5);
    var seekerDef = sim.Content.Weapons.First(w => w.WeaponId == 3);
    Check(
        torpedo.ChaffResistance > seekerDef.ChaffResistance,
        "torpedo authored with higher chaff-resistance than the seeker",
        $"torpedo chaff-resistance ({torpedo.ChaffResistance}) not greater than the seeker's ({seekerDef.ChaffResistance})"
    );

    var mis = LockAndFire(sim, attacker, target.ShipId, torpedo);
    ulong torpId = mis.MissileId;
    Check(
        mis.TargetShipId == target.ShipId,
        "torpedo launched locked onto the target ship",
        $"torpedo target wrong ({mis.TargetShipId})"
    );

    // Lay a cloud, then keep ONLY the puffs whose id LOSES the torpedo's roll on the missile's path
    // (banish any winner to another sector). Every puff the torpedo can see is a guaranteed loser, so
    // its high resistance must carry it through untouched.
    LayChaffCloud(sim, target, 16);
    int losersOnPath = 0;
    foreach (var c in sim.Chaff)
    {
        float pWin = c.Strength / MathF.Max(1e-3f, c.Strength + torpedo.ChaffResistance);
        bool loses = MinefieldLayout.Hash01(torpId, c.ChaffId) >= pWin;
        if (loses)
        {
            c.Pos = new Vec3(0f, 0f, 200f); // on the torpedo's +Z path, within DecoyRadius
            c.Vel = new Vec3(0f, 0f, 0f);
            losersOnPath++;
        }
        else
        {
            c.SectorId = 998; // a winner — keep it out of the torpedo's sector
        }
    }
    Check(
        losersOnPath > 0,
        $"cloud has losing-roll puffs on the torpedo's path ({losersOnPath})",
        "no losing-roll puffs available to prove resistance"
    );

    float targetHealthStart = target.Health;
    bool everDecoyed = false;
    bool impactSeen = false;
    byte impactReason = 255;
    for (uint i = 0; i < torpedo.ProjectileLifeTicks + 5 && !impactSeen; i++)
    {
        sim.Step();
        var m = FindMissile(sim, torpId);
        if (m is not null && (m.TargetShipId != target.ShipId || m.DecoyChaffId != 0))
            everDecoyed = true;
        foreach (var g in sim.Events.MissileGone)
            if (g.id == torpId)
            {
                impactSeen = true;
                impactReason = g.reason;
            }
    }
    Check(
        !everDecoyed,
        "torpedo is NOT decoyed by a losing-roll chaff cloud (keeps its ship lock)",
        "torpedo was decoyed despite losing every chaff roll"
    );
    Check(
        impactSeen && impactReason == 1,
        $"torpedo flies through the cloud and impacts its target (reason 1), got {impactReason}",
        $"torpedo never impacted its target (impactSeen={impactSeen}, reason={impactReason})"
    );
    Check(
        target.Health == targetHealthStart - torpedo.Damage * torpedo.DirectHitMult,
        $"undeterred torpedo deals its full direct hit ({torpedo.Damage * torpedo.DirectHitMult})",
        $"target health wrong after the torpedo hit ({targetHealthStart} -> {target.Health})"
    );
}

// ---- 14. Chaff ammo + load window: held DropChaff yields exactly ammo puffs, one per window ------
// The gap is the DISPENSER'S LOAD WINDOW — max(fire-interval-ticks, the counter expendable's
// load-time in ticks), the shared FireCadence.LoadIntervalTicks rule the server gates on — so a
// content retune of either number keeps this test honest (tests/ReloadTest owns the rule itself).
{
    var (sim, _, target, _) = SetupDuel(seed: 14);
    var dispenser = sim.Content.Weapons.First(w => w.WeaponId == 6); // decoy dispenser
    uint window = FireCadence.LoadIntervalTicks(dispenser.FireIntervalTicks, dispenser.ReloadTicks);
    const byte ammo = 5;
    target.ChaffAmmo = ammo;
    target.LastChaffTick = 0;

    var spawnTicks = new List<uint>();
    uint budget = window * ammo + 60;
    for (uint i = 0; i < budget; i++)
    {
        target.HeldInput = new ShipInputState { DropChaff = true }; // held every tick (no client edge-detect)
        sim.Step();
        if (sim.Events.ChaffSpawned.Count > 0)
            spawnTicks.Add(sim.Tick);
    }

    Check(
        spawnTicks.Count == ammo,
        $"held DropChaff ejects exactly ChaffAmmo ({ammo}) puffs then stops",
        $"expected {ammo} chaff spawns, got {spawnTicks.Count}"
    );
    Check(target.ChaffAmmo == 0, "chaff ammo reaches exactly 0", $"chaff ammo left at {target.ChaffAmmo}");
    bool spacingOk = true;
    for (int i = 1; i < spawnTicks.Count; i++)
        if (spawnTicks[i] - spawnTicks[i - 1] != window)
            spacingOk = false;
    Check(
        spacingOk,
        $"consecutive puffs are spaced exactly one load window ({window} ticks) apart",
        $"chaff spacing wrong: [{string.Join(", ", spawnTicks)}] (want {window}-tick gaps)"
    );
}

// ---- 15. Dock refund: voluntary dock returns the paid cost; death→pod→dock refunds nothing --------

// Move `ship` onto its OWN base's dock trigger (a dock disc when the base has a hull, else the legacy
// core-sphere) so the next Step docks it — mirrors how the real docking pass resolves a friendly base.
void DockAtOwnBase(Simulation sim, Simulation.ShipSim ship)
{
    int bi = sim.World.Bases.FindIndex(b => b.Team == ship.Team);
    var b = sim.World.Bases[bi];
    ship.SectorId = b.SectorId;
    bool onFace = sim.World.BaseHull is not null && sim.World.BaseDockFaces.Length > 0;
    ship.State.Pos = onFace
        ? b.Pos + sim.World.BaseDockFaces[0].Center // land on a docking-door face centre
        : b.Pos; // legacy core-sphere dock
    // Close on the face inside the angle-of-attack cone — a parked ship no longer docks.
    ship.State.Vel = onFace ? sim.World.BaseDockFaces[0].Normal * 2f : new Vec3(0f, 0f, 0f);
    ship.State.Rot = Quat.Identity;
    ship.State.AngVel = new Vec3(0f, 0f, 0f);
    ship.HeldInput = new ShipInputState();
}

{
    var sim = BootSim(seed: 15);
    const byte team = 0;
    int creditsStart = sim.World.TeamStates[team].Credits;
    sim.Content.Ships.First(s => s.ClassId == FlightModel.ClassFighter).Cost = 250; // fighters are free: give this one a price

    // (a) Spawn a fighter — the spawn deducts the hull cost — then dock it and confirm the exact refund.
    sim.EnqueueJoin(1, team: team, cls: FlightModel.ClassFighter);
    sim.Step();
    var ship = sim.Ships.First(s => s.OwnerClientId == 1);
    int paid = ship.PaidCost;
    int creditsAfterSpawn = sim.World.TeamStates[team].Credits;
    Check(
        paid > 0 && creditsAfterSpawn == creditsStart - paid,
        $"spawn deducts the hull cost ({paid}) from team credits",
        $"spawn cost bookkeeping wrong (paid {paid}, credits {creditsStart} -> {creditsAfterSpawn})"
    );

    DockAtOwnBase(sim, ship);
    for (int i = 0; i < 5 && sim.Ships.Any(s => s.OwnerClientId == 1); i++)
        sim.Step();
    Check(
        !sim.Ships.Any(s => s.OwnerClientId == 1),
        "fighter docks at its own base",
        "fighter never docked at its own base"
    );
    int creditsAfterDock = sim.World.TeamStates[team].Credits;
    Check(
        creditsAfterDock == creditsAfterSpawn + paid,
        $"voluntary dock refunds exactly the paid cost (credits {creditsAfterSpawn} -> {creditsAfterDock})",
        $"dock refund wrong ({creditsAfterSpawn} -> {creditsAfterDock}, expected +{paid})"
    );

    // (b) Death → pod → dock must refund NOTHING (the pod never inherits PaidCost).
    sim.EnqueueJoin(2, team: team, cls: FlightModel.ClassFighter);
    sim.Step();
    var ship2 = sim.Ships.First(s => s.OwnerClientId == 2);
    int creditsBeforeDeath = sim.World.TeamStates[team].Credits;
    ship2.HeldInput = new ShipInputState();
    ship2.Health = 0f;
    sim.Step(); // resolves death → ejects a pod
    var pod = sim.Ships.First(s => s.IsPod && s.Team == team);
    Check(
        sim.World.TeamStates[team].Credits == creditsBeforeDeath,
        "a ship's death refunds nothing",
        $"death changed credits ({creditsBeforeDeath} -> {sim.World.TeamStates[team].Credits})"
    );

    DockAtOwnBase(sim, pod);
    for (int i = 0; i < 5 && sim.Ships.Any(s => s == pod); i++)
        sim.Step();
    Check(!sim.Ships.Any(s => s == pod), "the escape pod docks at its own base", "pod never docked");
    Check(
        sim.World.TeamStates[team].Credits == creditsBeforeDeath,
        "death → pod → dock refunds nothing (only a real hull's voluntary dock refunds)",
        $"pod dock wrongly changed credits ({creditsBeforeDeath} -> {sim.World.TeamStates[team].Credits})"
    );
}

// ---- 16. Determinism: replay a lock→fire→chaff-drop script bit-identically on two fresh sims ------
(
    List<(uint tick, Vec3 pos, Vec3 vel)> flight,
    List<(uint tick, ulong id, Vec3 pos)> chaff,
    List<(uint tick, ulong id, byte reason)> gone,
    float finalHealth
) RunChaffScript(ulong seed)
{
    var (sim, attacker, target, seeker) = SetupDuel(seed);
    var mis = LockAndFire(sim, attacker, target.ShipId, seeker);
    ulong missileId = mis.MissileId;
    target.ChaffAmmo = 3;

    var flight = new List<(uint, Vec3, Vec3)>();
    var chaff = new List<(uint, ulong, Vec3)>();
    var gone = new List<(uint, ulong, byte)>();
    bool done = false;
    for (uint i = 0; i < seeker.ProjectileLifeTicks + 5 && !done; i++)
    {
        attacker.HeldInput = new ShipInputState { LockTargetId = target.ShipId };
        target.HeldInput = new ShipInputState { DropChaff = true }; // scripted chaff drop (cadence-gated)
        sim.Step();
        var m = FindMissile(sim, missileId);
        if (m is not null)
            flight.Add((sim.Tick, m.Pos, m.Vel));
        foreach (var c in sim.Chaff)
            chaff.Add((sim.Tick, c.ChaffId, c.Pos));
        foreach (var g in sim.Events.MissileGone)
        {
            gone.Add((sim.Tick, g.id, g.reason));
            if (g.id == missileId)
                done = true;
        }
    }
    return (flight, chaff, gone, target.Health);
}

{
    var r1 = RunChaffScript(seed: 888);
    var r2 = RunChaffScript(seed: 888);
    bool same =
        r1.finalHealth == r2.finalHealth
        && r1.flight.Count == r2.flight.Count
        && r1.chaff.Count == r2.chaff.Count
        && r1.gone.Count == r2.gone.Count;
    for (int i = 0; same && i < r1.flight.Count; i++)
    {
        var (t1, p1, v1) = r1.flight[i];
        var (t2, p2, v2) = r2.flight[i];
        if (t1 != t2 || p1.X != p2.X || p1.Y != p2.Y || p1.Z != p2.Z || v1.X != v2.X || v1.Y != v2.Y || v1.Z != v2.Z)
            same = false;
    }
    for (int i = 0; same && i < r1.chaff.Count; i++)
    {
        var (t1, id1, p1) = r1.chaff[i];
        var (t2, id2, p2) = r2.chaff[i];
        if (t1 != t2 || id1 != id2 || p1.X != p2.X || p1.Y != p2.Y || p1.Z != p2.Z)
            same = false;
    }
    for (int i = 0; same && i < r1.gone.Count; i++)
        if (r1.gone[i] != r2.gone[i])
            same = false;
    Check(
        same && r1.chaff.Count > 0,
        $"two fresh sims replay the chaff-drop script bit-identically ({r1.flight.Count} flight, {r1.chaff.Count} chaff samples)",
        "chaff-drop replay diverged between two fresh Simulation runs (determinism broken)"
    );
}

// ==== SRM Dumbfire (Iron ordnance import, weapon-id 24) ==========================================
//
// A quick-lock (0.5s -> 10 ticks), low-turn-rate (67 deg/s) GUIDED missile — NOT an unguided fire
// mode (user decision #5: "dumbfire" here names a missile TYPE, an in-Allegiance near-instant-lock
// short-range brawler round, not the legacy "Firing2 without a completed lock" path scenario 5
// exercises on the seeker). These scenarios prove it locks fast, actually STEERS to correct an
// off-boresight target within its low turn budget, and — like every non-anti-base missile — can
// never lock or damage a base.

// Join a scout carrying the dumbfire rack on its untyped empty hp index 1 (same override
// convention as SetupDuel — the fighter's gun-typed mounts don't take racks) and park it
// nose-to-nose with an enemy fighter.
(Simulation sim, Simulation.ShipSim attacker, Simulation.ShipSim target, WeaponDef dumbfire) SetupDumbfireDuel(
    ulong seed,
    Vec3 targetPos
)
{
    var sim = BootSim(seed);
    sim.EnqueueJoin(
        1,
        team: 0,
        cls: FlightModel.ClassScout,
        cargo: new (uint, byte)[] { (3u, 2) },
        mounts: new (byte, uint)[] { (1, 24u) }
    ); // scout hp index 1 = dumbfire rack (weapon-id 24)
    sim.EnqueueJoin(2, team: 1, cls: FlightModel.ClassFighter);
    sim.Step();

    var attacker = sim.Ships.First(s => s.OwnerClientId == 1);
    var target = sim.Ships.First(s => s.OwnerClientId == 2);

    attacker.SectorId = EmptySector;
    attacker.State.Pos = new Vec3(0f, 0f, 0f);
    attacker.State.Vel = new Vec3(0f, 0f, 0f);
    attacker.State.Rot = Quat.Identity;
    attacker.State.AngVel = new Vec3(0f, 0f, 0f);

    target.SectorId = EmptySector;
    target.State.Pos = targetPos;
    target.State.Vel = new Vec3(0f, 0f, 0f);
    target.State.Rot = Quat.Identity;
    target.State.AngVel = new Vec3(0f, 0f, 0f);

    var dumbfire = sim.Content.Weapons.First(w => w.WeaponId == 24);
    return (sim, attacker, target, dumbfire);
}

// ---- 17. Dumbfire: quick lock (10 ticks) then low-turn-rate steering onto an off-boresight target --
{
    // Target sits 80u off the attacker's +Z boresight at the same 300u range scenario 1 uses — well
    // within a 67 deg/s turn budget over the missile's flight (unlike scenario 5's 400u/no-lock miss),
    // so a genuinely GUIDED round must visibly steer (pick up lateral velocity) to connect.
    var (sim, attacker, target, dumbfire) = SetupDumbfireDuel(seed: 17, targetPos: new Vec3(80f, 0f, 300f));
    Check(
        dumbfire.LockTicks == 15 && !dumbfire.CanDamageBase,
        $"dumbfire rack quick-locks in {dumbfire.LockTicks} ticks (0.5s) and is not a siege weapon",
        $"dumbfire content wrong (lockTicks {dumbfire.LockTicks}, canDamageBase {dumbfire.CanDamageBase})"
    );

    var mis = LockAndFire(sim, attacker, target.ShipId, dumbfire);
    ulong missileId = mis.MissileId;
    Check(
        mis.WeaponId == 24 && mis.TargetShipId == target.ShipId,
        "dumbfire launch carries weapon-id 24, locked onto the off-boresight target",
        $"dumbfire launch wrong (weapon {mis.WeaponId}, target {mis.TargetShipId})"
    );

    float healthBeforeImpact = target.Health;
    bool steered = false;
    bool impactSeen = false;
    byte impactReason = 255;
    for (uint i = 0; i < dumbfire.ProjectileLifeTicks + 5 && !impactSeen; i++)
    {
        sim.Step();
        var m = FindMissile(sim, missileId);
        if (m is not null && MathF.Abs(m.Vel.X) > 1e-3f)
            steered = true; // proves guidance is actually correcting heading (a dumbfire launch is NOT dead-straight)
        foreach (var g in sim.Events.MissileGone)
            if (g.id == missileId)
            {
                impactSeen = true;
                impactReason = g.reason;
            }
    }
    Check(
        steered,
        "the guided dumbfire round steers off its launch axis to correct onto the target (low turn-rate still tracks)",
        "dumbfire round never picked up lateral velocity — flew dead-straight like an unguided round"
    );
    Check(
        impactSeen && impactReason == 1,
        $"dumbfire round tracks the off-boresight target to impact (gone-reason 1), got {impactReason}",
        $"dumbfire round never impacted the off-boresight target (impactSeen={impactSeen}, reason={impactReason})"
    );
    float directDamage = dumbfire.Damage * dumbfire.DirectHitMult;
    Check(
        target.Health == healthBeforeImpact - directDamage,
        $"target took exactly Damage * DirectHitMult = {directDamage}",
        $"target health wrong after dumbfire impact: {healthBeforeImpact} -> {target.Health}, expected {healthBeforeImpact - directDamage}"
    );
}

// ---- 18. Dumbfire is non-siege: never locks a base, and an unlocked launch leaves BaseHealth alone --
{
    var sim = BootSim(seed: 18);
    sim.EnqueueJoin(
        1,
        team: 0,
        cls: FlightModel.ClassScout,
        cargo: new (uint, byte)[] { (3u, 2) },
        mounts: new (byte, uint)[] { (1, 24u) }
    );
    sim.Step();
    var ship = sim.Ships.First(s => s.OwnerClientId == 1);
    int baseIdx = sim.World.Bases.FindIndex(b => b.Team != ship.Team);
    PositionNoseOnBase(ship, sim.World.Bases[baseIdx].Pos);

    var dumbfire = sim.Content.Weapons.First(w => w.WeaponId == 24);
    ulong lockId = GameContent.BaseLockId(sim.World.Bases[baseIdx].Id);

    bool everLocked = false;
    for (uint i = 0; i < dumbfire.LockTicks * 2; i++)
    {
        ship.HeldInput = new ShipInputState { LockTargetId = lockId };
        sim.Step();
        if (ship.Locked)
            everLocked = true;
    }
    Check(
        !everLocked && !ship.Locked && ship.LockProgress == 0,
        "a dumbfire rack (non-siege weapon) never locks a base lock id",
        $"dumbfire unexpectedly progressed/latched a base lock (everLocked={everLocked}, locked={ship.Locked}, progress={ship.LockProgress})"
    );

    float baseHealthBefore = sim.World.BaseHealth[baseIdx];
    ship.HeldInput = new ShipInputState { Firing2 = true }; // no lock -> unguided launch, straight at the base
    sim.Step();
    Check(
        sim.Missiles.Count == 1,
        "unlocked dumbfire launched toward the base",
        $"expected 1 missile, found {sim.Missiles.Count}"
    );
    ulong dumbId = sim.Missiles[0].MissileId;
    ship.HeldInput = new ShipInputState { Firing2 = false };

    bool impactSeen = false;
    byte impactReason = 255;
    for (uint i = 0; i < dumbfire.ProjectileLifeTicks + 5 && !impactSeen; i++)
    {
        sim.Step();
        foreach (var g in sim.Events.MissileGone)
            if (g.id == dumbId)
            {
                impactSeen = true;
                impactReason = g.reason;
            }
    }
    Check(
        impactSeen && impactReason == 1,
        $"dumbfire round detonates on the base hull (gone-reason 1), got {impactReason}",
        $"dumbfire round never impacted (impactSeen={impactSeen}, reason={impactReason})"
    );
    Check(
        sim.World.BaseHealth[baseIdx] == baseHealthBefore,
        "the dumbfire's base impact leaves BaseHealth unchanged (non-siege weapon, CanDamageBase false)",
        $"BaseHealth changed from a non-siege dumbfire impact ({baseHealthBefore} -> {sim.World.BaseHealth[baseIdx]})"
    );
}

// ---- 19. Salvo ---------------------------------------------------------------------------------
{
    var (sim, attacker, target, seeker) = SetupDuel(seed: 19);
    (seeker.LaunchCount, seeker.SpreadRad) = (5, 0.5f);
    attacker.MissileAmmo = 7;
    target.State.Pos = new Vec3(9000f, 0f, 0f);
    attacker.HeldInput = new ShipInputState { Firing2 = true };
    sim.Step();
    var salvo = sim.Missiles.ToList();
    // How far left (-) or right (+) of the nose each one leaves, in launch order.
    var yaw = salvo.Select(m => MathF.Atan2(m.Vel.X, m.Vel.Z)).ToList();
    Check(
        salvo.Count == 5 && attacker.MissileAmmo == 2 && salvo.Select(m => m.MissileId).Distinct().Count() == 5,
        "one pull of the trigger fires five missiles out of the magazine",
        $"{salvo.Count} missiles, {attacker.MissileAmmo} left of 7"
    );
    Check(
        yaw.Zip(yaw.Skip(1)).All(p => p.Second > p.First + 0.05f)
            && yaw[0] < -0.25f
            && yaw[^1] > 0.25f
            && yaw.All(y => MathF.Abs(y) <= 0.5f),
        $"they fan out side by side within the rack's spread ({string.Join(", ", yaw.Select(y => $"{y:F2}"))})",
        $"directions: {string.Join(", ", yaw)}"
    );
    for (int i = 0; i < 200 && attacker.MissileAmmo > 0; i++)
        sim.Step();
    Check(
        sim.Missiles.Count(m => !salvo.Contains(m)) == 2,
        "the next pull fires the two that are left",
        $"{sim.Missiles.Count(m => !salvo.Contains(m))} more, {attacker.MissileAmmo} left"
    );
}

// ---- 19b. Capital ships: a Frigate's nukes, and chaff that clears a long hull ------------------------
// As in Allegiance, one Frigate that is left alone destroys a garrison. Everything that helps the station is on: its
// shield, its repair and Iron's +15%.
foreach (byte tier in new byte[] { 0, 4 }) // Garrison, Garrison (Str)
{
    var content = ContentLoader.Load(stockPath, worldPath);
    foreach (string t in new[] { "shipyard-1", "medium-class" })
        content.Start.BaseTechs.Add(t);
    var world = new World(
        190,
        content.World,
        content.Bases[0].MaxHealth,
        content.Start,
        content.Ships,
        baseDefs: content.Bases
    );
    var sim = new Simulation(world, content)
    {
        PigsEnabled = false,
        MinersEnabled = false,
        FogEnabled = false,
    };
    sim.StartMatch();
    int enemy = world.Bases.FindIndex(b => b.Team == 1);
    world.Bases[enemy] = world.Bases[enemy] with { BaseTypeId = tier };
    world.BaseHealth[enemy] = world.BaseMaxHealthOf(tier, 1);
    world.BaseShield[enemy] = world.BaseMaxShieldOf(tier, 1);
    world.CreateBase(0, 3, world.Bases.First(b => b.Team == 0).SectorId, new Vec3(0f, 3000f, 0f));
    world.TeamStates[0].Credits = 100000;
    sim.EnqueueJoin(1, team: 0, cls: 30);
    sim.Step();
    var frigate = sim.Ships.First(s => s.OwnerClientId == 1);
    frigate.SectorId = world.Bases[enemy].SectorId;
    frigate.State.Rot = Quat.Identity;
    frigate.State.Vel = default;
    frigate.State.Pos = world.Bases[enemy].Pos + new Vec3(0f, 0f, -600f);
    var nuke = content.Weapons.First(w => w.WeaponId == 95);

    frigate.HeldInput = new ShipInputState { DropChaff = true };
    sim.Step();
    var puff = sim.Chaff.First();
    float length = content.Ships.First(s => s.ClassId == 30).ModelLength;
    Check(
        puff.Pos.Z < frigate.State.Pos.Z - length / 2f,
        "a Frigate drops its decoys behind the hull, not inside it",
        $"decoy {frigate.State.Pos.Z - puff.Pos.Z} u behind the middle of a {length} u hull"
    );

    float shield = world.BaseShield[enemy];
    float hull = world.BaseHealth[enemy];
    int rounds = frigate.MissileAmmo;
    ulong lockId = GameContent.BaseLockId(world.Bases[enemy].Id);
    int ticks = 0;
    for (; ticks < 90 * 30 && world.BaseHealth[enemy] > 0f; ticks++)
    {
        frigate.HeldInput = new ShipInputState { LockTargetId = lockId, Firing2 = frigate.Locked };
        sim.Step();
    }
    Check(
        rounds == 6 && shield > 0f && world.BaseHealth[enemy] <= 0f,
        $"one Frigate's nukes ({rounds} x {nuke.Damage}) destroy a garrison (type {tier}) of {shield} shield and {hull} hull: "
            + $"{rounds - frigate.MissileAmmo} launched in {ticks / 30f:0} s",
        $"shield {world.BaseShield[enemy]}, hull {world.BaseHealth[enemy]} left after {rounds - frigate.MissileAmmo} of {rounds} nukes"
    );
}

// ---- 20. Shot down -------------------------------------------------------------------------------
// Launch a Seeker from `attacker`, and put it where the test wants it, flying along +Z at 40 u/s.
Simulation.MissileSim Launch(Simulation sim, Simulation.ShipSim from, Vec3 pos)
{
    from.HeldInput = new ShipInputState { Firing2 = true };
    sim.Step();
    from.HeldInput = new ShipInputState();
    var m = sim.Missiles[^1];
    (m.Pos, m.Vel) = (pos, new Vec3(0f, 0f, 40f));
    return m;
}
foreach (bool friendly in new[] { false, true })
{
    var (sim, attacker, target, seeker) = SetupDuel(seed: 20);
    var gat = sim.Content.Weapons.First(w => w.WeaponId == 0);
    (gat.SpreadRad, seeker.HitRadius, seeker.HitPoints) = (0f, 5f, gat.Damage * 1.5f); // two hits; easy to line up
    var shooter = friendly ? attacker : target;
    shooter.State.Pos = default;
    var other = friendly ? target : attacker;
    other.State.Pos = new Vec3(5000f, 0f, 0f);
    var gun = sim.Content.Ships.First(s => s.ClassId == shooter.Class).Hardpoints.First(h => h.WeaponId == 0);
    Vec3 inSights = new Vec3(gun.OffX, gun.OffY, gun.OffZ + 60f);
    var mis = Launch(sim, attacker, inSights);
    float full = mis.Health;
    List<float> health = [];
    bool blew = false;
    for (int i = 0; i < 60 && !blew; i++)
    {
        shooter.State.Pos = default;
        (mis.Pos, mis.Vel) = (inSights, new Vec3(0f, 0f, 40f));
        shooter.HeldInput = new ShipInputState { Firing = true };
        sim.Step();
        if (health.LastOrDefault(full) != mis.Health)
            health.Add(mis.Health);
        blew = sim.Events.MissileGone.Any(g => g.id == mis.MissileId && g.reason == 1);
    }
    if (friendly)
        Check(
            !blew && health.Count == 0,
            "its own side's shots pass a missile by",
            $"it was hit {health.Count} times, blew up: {blew}"
        );
    else
        Check(
            full == seeker.HitPoints && blew && health.Count > 0 && health[^1] <= 0f && sim.Missiles.Count == 0,
            $"enemy fire wears a missile down and sets it off ({full} -> {string.Join(" -> ", health)})",
            $"{full} -> {string.Join(" -> ", health)}, blew up: {blew}, {sim.Missiles.Count} missiles left"
        );
}
{
    var stock = BootSim(20).Content.Weapons;
    float gat = stock.First(w => w.WeaponId == 0).Damage;
    int Hits(uint id) => (int)MathF.Ceiling(stock.First(w => w.WeaponId == id).HitPoints / gat);
    Check(
        stock.Where(w => w.Kind == WeaponKind.Missile).All(w => w is { HitPoints: > 0f, HitRadius: > 0f })
            && Hits(3) == 1
            && Hits(5) == 4,
        "every stock missile can be shot down: a Seeker with one Gat 1 hit, an Anti-Base with four",
        $"a Seeker takes {Hits(3)} hits, an Anti-Base {Hits(5)}"
    );
}

// ---- 21. Missiles that meet ----------------------------------------------------------------------
foreach (bool enemies in new[] { true, false })
{
    var (sim, attacker, target, seeker) = SetupDuel(seed: 21);
    var first = Launch(sim, attacker, default);
    attacker.LastMissileTick = 0;
    attacker.MissileAmmo = 5;
    var second = Launch(sim, attacker, default);
    (attacker.State.Pos, target.State.Pos) = (new Vec3(5000f, 0f, 0f), new Vec3(-5000f, 0f, 0f));
    if (enemies)
        second.Team = 1;
    (first.Pos, first.Vel) = (default, new Vec3(0f, 0f, 90f));
    (second.Pos, second.Vel) = (new Vec3(1f, 0f, 30f), new Vec3(0f, 0f, -90f));
    List<(ulong Id, byte Reason, Vec3 Pos)> gone = [];
    for (int i = 0; i < 20; i++)
    {
        sim.Step();
        gone.AddRange(sim.Events.MissileGone.Select(g => (g.id, g.reason, g.pos)));
    }
    if (enemies)
        Check(
            gone.Count == 2
                && gone.All(g => g.Reason == 1)
                && (gone[0].Pos - gone[1].Pos).Length() <= 2f * seeker.HitRadius + 0.1f,
            "two enemy missiles that meet blow each other up",
            $"{gone.Count} gone: {string.Join(", ", gone)}"
        );
    else
        Check(gone.Count == 0, "two of the same side fly past each other", $"{gone.Count} gone");
}

Console.WriteLine(failures == 0 ? "\nALL MISSILE TESTS PASSED" : $"\n{failures} MISSILE TEST(S) FAILED");
return failures == 0 ? 0 : 1;
