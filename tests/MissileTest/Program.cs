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
//   0. Flight: MissileGuidance flies as the original's own code does, from recorded flights.
//   1. Lock -> fire -> hit: hold LockTargetId on the attacker until Locked flips (sooner or later by the target's
//      ecm), then hold Firing2 and assert ammo decrements, a MissileSim appears, and the target's Health
//      drops by exactly Damage within the missile's lifetime (impact gone-reason 1).
//   1b. How the lock builds: slower off the nose, draining outside the cone, gone after a shot.
//   2. Coast and expire: kill the target (Alive = false) right after launch — the seeker's target
//      seam (ResolveSeekerTarget) invalidates it, so the missile must NOT retarget/hit anything and
//      must eventually expire (gone-reason 0).
//   3. Ammo exhaustion: hold Firing2 through the full magazine — assert exactly MagazineSize
//      launches happen (cadence-gated by FireIntervalTicks) and further Firing2 launches nothing once
//      ammo hits 0.
//   4. Determinism: run scenario 1's script twice from two freshly constructed Simulations (same
//      seed) and assert bit-identical missile positions/velocities tick-by-tick plus the same
//      impact tick and final target health.
//   5. Without a lock a missile still goes for its target, and trails one that crosses; with a full lock it hits it.
//      Without a target it flies straight.
//   6. No splash: what flies beside the target takes nothing.
//   12-13. Decoys: what a puff's chance is, tier by tier; what the missile does then.
//   17. SRM Dumbfire (weapon-id 24): needs no lock, goes for its target and never leads.
//   17b. The fastest missile can't skip over a ship between two ticks.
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
using TestKit;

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
    var content = ContentLoader.Load(stockPath, worldPath).WithPlainRacks();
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

// Aim the ship's rack at `targetId` until it is locked. Returns how many ticks that took.
int HoldLock(Simulation sim, Simulation.ShipSim ship, ulong targetId)
{
    int ticks = 0;
    for (; ticks < 300 && !ship.Locked; ticks++)
    {
        ship.HeldInput = new ShipInputState { LockTargetId = targetId };
        sim.Step();
    }
    return ticks;
}

// What one of this missile takes off a garrison's hull.
float BaseHit(WeaponDef w) => w.Damage * w.Against(5); // the damage table's `station` column

// ---- 0. Flight ------------------------------------------------------------------------------------
// Where the original's own code (missileigc.cpp, compiled as it is) has a missile after 1.5 and 2.5 seconds, fired at the
// origin along +Z from a ship at rest or sliding sideways at (40, 0, 60).
{
    (string Name, float Accel, float Speed, float Turn, float Lead)[] missiles =
    [
        ("seeker-full", 60f, 25f, 0.9599311f, 1f),
        ("seeker-none", 60f, 25f, 0.9599311f, 0f),
        ("dumbfire", 200f, 10f, 0.8f, 0f),
        ("quickfire", 90f, 1f, 6f, 1f),
    ];
    (string Flight, Vec3 At45, Vec3 At75)[] original =
    [
        ("seeker-full/still/rest", new(6.5988f, 2.1996f, 85.0937f), new(22.1968f, 7.3989f, 214.7793f)),
        ("seeker-full/still/slide", new(48.9559f, 3.4326f, 174.0062f), new(60.8396f, 12.1957f, 360.5990f)),
        ("seeker-full/crossing/rest", new(15.1078f, 1.6907f, 82.5177f), new(57.4094f, 6.4295f, 203.6986f)),
        ("seeker-full/crossing/slide", new(55.3866f, 3.8097f, 175.2400f), new(84.5671f, 12.6774f, 365.2947f)),
        ("seeker-full/turning/rest", new(18.4050f, 2.2253f, 80.0482f), new(73.7462f, 12.5751f, 190.4794f)),
        ("seeker-full/turning/slide", new(73.2036f, 5.9912f, 172.7670f), new(126.9965f, 26.9300f, 355.8125f)),
        ("seeker-none/still/rest", new(6.5988f, 2.1996f, 85.0937f), new(22.1968f, 7.3989f, 214.7793f)),
        ("seeker-none/still/slide", new(48.9559f, 3.4326f, 174.0062f), new(60.8396f, 12.1957f, 360.5990f)),
        ("seeker-none/crossing/rest", new(-8.2204f, 2.0017f, 84.7373f), new(-12.0529f, 7.1339f, 213.3863f)),
        ("seeker-none/crossing/slide", new(41.4275f, 1.6549f, 169.9085f), new(28.0286f, 9.5578f, 341.1120f)),
        ("seeker-none/turning/rest", new(6.4684f, 3.5358f, 84.9247f), new(35.9452f, 12.2420f, 209.3983f)),
        ("seeker-none/turning/slide", new(49.9941f, 5.0404f, 173.9463f), new(89.5835f, 21.7707f, 358.0502f)),
        ("dumbfire/still/rest", new(19.0887f, 6.3629f, 174.0867f), new(64.3091f, 21.4364f, 534.1054f)),
        ("dumbfire/still/slide", new(48.9377f, 8.8859f, 264.7893f), new(64.0292f, 29.3034f, 686.5604f)),
        ("dumbfire/crossing/rest", new(-22.2461f, 5.9434f, 173.2484f), new(-2.0521f, 21.0250f, 521.6967f)),
        ("dumbfire/crossing/slide", new(11.3769f, 6.1032f, 254.8228f), new(-41.5057f, 34.7179f, 653.6813f)),
        ("dumbfire/turning/rest", new(20.7028f, 10.1422f, 173.1862f), new(137.1915f, 35.5898f, 500.6332f)),
        ("dumbfire/turning/slide", new(52.5077f, 13.5185f, 263.7171f), new(164.6425f, 52.6360f, 656.8959f)),
        ("quickfire/still/rest", new(8.6266f, 2.8755f, 73.1244f), new(27.6923f, 9.2308f, 231.8487f)),
        ("quickfire/still/slide", new(47.3449f, 4.3949f, 162.4388f), new(59.4167f, 14.1393f, 379.6572f)),
        ("quickfire/crossing/rest", new(19.8421f, 2.7622f, 70.8317f), new(63.9056f, 8.9135f, 224.4537f)),
        ("quickfire/crossing/slide", new(53.2618f, 4.4569f, 163.2464f), new(78.2849f, 14.2787f, 382.2343f)),
        ("quickfire/turning/rest", new(34.1805f, 4.6289f, 64.6212f), new(94.8231f, 17.3008f, 209.4635f)),
        ("quickfire/turning/slide", new(77.7691f, 8.0059f, 160.8489f), new(122.5919f, 28.2525f, 366.6259f)),
    ];
    const float ready = 0.25f;
    float worst = 0f;
    string worstAt = "";
    foreach (var (flight, at45, at75) in original)
    {
        string[] part = flight.Split('/');
        var m = missiles.First(x => x.Name == part[0]);
        (Vec3 Pos, Vec3 Vel) Target(float t) =>
            part[1] switch
            {
                "still" => (new Vec3(60f, 20f, 500f), default),
                "crossing" => (new Vec3(-150f + 80f * t, 20f, 500f), new Vec3(80f, 0f, 0f)),
                _ => (
                    new Vec3(120f * MathF.Sin(0.6f * t), 30f, 380f + 120f * MathF.Cos(0.6f * t)),
                    new Vec3(72f * MathF.Cos(0.6f * t), 0f, -72f * MathF.Sin(0.6f * t))
                ),
            };
        Vec3 pos = default;
        Vec3 nose = new(0f, 0f, 1f);
        Vec3 vel = (part[2] == "slide" ? new Vec3(40f, 0f, 60f) : default) + nose * m.Speed;
        float impact = MissileGuidance.FirstImpact(Target(0f).Pos, Target(0f).Vel - vel, m.Accel, ready);
        float coast = ready;
        for (int i = 1; i <= 75; i++)
        {
            float powered = MathF.Min(FlightModel.Dt, FlightModel.Dt - coast);
            coast = MathF.Max(0f, coast - FlightModel.Dt);
            var target = Target(i * FlightModel.Dt);
            if (powered > 0f)
                MissileGuidance.Fly(
                    ref nose,
                    ref vel,
                    ref impact,
                    target.Pos - pos,
                    target.Vel,
                    m.Lead,
                    m.Accel,
                    m.Turn,
                    powered
                );
            pos += vel * FlightModel.Dt;
            if (i is not (45 or 75))
                continue;
            float off = (pos - (i == 45 ? at45 : at75)).Length();
            if (off > worst)
                (worst, worstAt) = (off, $"{flight} tick {i}");
        }
    }
    Check(
        worst < 0.05f,
        $"{original.Length} flights match the original's to {worst:0.000} u",
        $"{worst} u away from the original's flight at {worstAt}"
    );
}

// ---- 1. Lock -> fire -> hit -------------------------------------------------------------------
{
    var (sim, attacker, target, seeker) = SetupDuel(seed: 1);

    Check(
        attacker.MissileAmmo == seeker.MagazineSize && !attacker.Locked && attacker.Lock == 0f,
        $"attacker spawns with a full magazine ({seeker.MagazineSize}) and no lock",
        $"attacker spawn state wrong (ammo {attacker.MissileAmmo}, locked {attacker.Locked}, lock {attacker.Lock})"
    );

    // Dead ahead it builds in LockTime, times the target's ecm.
    const float ecm = 0.6f; // a capital ship's
    sim.Content.Ships.First(s => s.ClassId == target.Class).Ecm = ecm;
    int wanted = (int)MathF.Ceiling(seeker.LockTime * ecm * Simulation.TickHz - 0.01f);
    int took = HoldLock(sim, attacker, target.ShipId);
    Check(
        wanted == 18 && took == wanted && attacker.LockState == (0x80 | 100),
        $"locked onto a ship with an ecm of {ecm} after {took} ticks",
        $"locked after {took} ticks, expected {wanted} (ecm {ecm}, wire {attacker.LockState})"
    );
    Check(target.ThreatLockState == 2, "the target is told it is locked onto", $"threat state {target.ThreatLockState}");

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
    float directDamage = seeker.Damage;
    Check(
        target.Health == healthBeforeImpact - directDamage,
        $"target took exactly Damage = {directDamage} (health {healthBeforeImpact} -> {target.Health})",
        $"target health wrong after impact: {healthBeforeImpact} -> {target.Health}, expected {healthBeforeImpact - directDamage}"
    );
}

// ---- 1b. How a lock builds ------------------------------------------------------------------------
{
    var (sim, attacker, target, seeker) = SetupDuel(seed: 10);
    void Aim(float offNose)
    {
        target.State.Pos = new Vec3(300f * MathF.Sin(offNose), 0f, 300f * MathF.Cos(offNose));
        target.State.Vel = default;
        attacker.HeldInput = new ShipInputState { LockTargetId = target.ShipId };
        sim.Step();
    }
    Aim(0f);
    float ahead = attacker.Lock;
    Aim(seeker.LockAngleRad / 2f);
    float half = attacker.Lock - ahead;
    Check(
        MathF.Abs(half / ahead - 0.5f) < 0.01f,
        "halfway to the edge of its cone a lock builds half as fast",
        $"{ahead} dead ahead, {half} at half the angle"
    );
    while (!attacker.Locked)
        Aim(0f);
    Aim(seeker.LockAngleRad * 2f);
    Check(
        !attacker.Locked && attacker.Lock > 0.9f,
        "outside the cone it drains, and isn't lost at once",
        $"lock {attacker.Lock} one tick after the target left the cone"
    );
    Aim(0f);
    Aim(0f);
    attacker.HeldInput = new ShipInputState { LockTargetId = target.ShipId, Firing2 = true };
    sim.Step();
    float fired = sim.Missiles[0].Lead;
    Aim(0f);
    Check(
        fired == 1f && attacker.Lock == 0f,
        "firing uses the lock up, and none builds while the next round loads",
        $"fired with {fired}, lock {attacker.Lock} a tick later"
    );
    for (int i = 0; i < 90; i++)
        Aim(0f);
    bool again = attacker.Locked;
    target.State.Pos = new Vec3(0f, 0f, seeker.LockRange + 50f);
    sim.Step();
    Check(
        again && attacker.Lock == 0f,
        $"past {seeker.LockRange:0} u, as far as a Seeker flies, there is no lock",
        $"locked again: {again}; lock {attacker.Lock} out of range"
    );
}

// ---- 2. Coast and expire -----------------------------------------------------------------------
{
    var (sim, attacker, target, seeker) = SetupDuel(seed: 2);
    HoldLock(sim, attacker, target.ShipId);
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
    HoldLock(sim, attacker, target.ShipId);

    byte launches = 0;
    byte lastAmmo = attacker.MissileAmmo;
    // The target is kept alive every tick: this only cares about launch/ammo bookkeeping — set BEFORE Step() so the
    // same-tick impact never brings it to 0.
    uint exhaustTicks =
        FireCadence.LoadIntervalTicks(seeker.FireIntervalTicks, seeker.ReloadTicks) * (uint)seeker.MagazineSize + 40;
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
    HoldLock(sim, attacker, target.ShipId);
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

// ---- 5. With and without a lock ------------------------------------------------------------------
// The same shot at the same ship crossing at 80 u/s, kept on its course: a full lock leads it, no lock trails behind.
{
    (bool Hit, ulong Target, float Lead) Shoot(bool locked)
    {
        var (sim, attacker, target, seeker) = SetupDuel(seed: 4);
        seeker.SpreadRad = 0f;
        if (locked)
            HoldLock(sim, attacker, target.ShipId);
        void Cross(int tick)
        {
            target.State.Pos = new Vec3(-150f + 80f * tick * FlightModel.Dt, 0f, 500f);
            target.State.Vel = new Vec3(80f, 0f, 0f);
            target.State.AngVel = default;
        }
        Cross(0);
        attacker.Lock = locked ? 1f : 0f; // moving it aside started to drain it
        attacker.HeldInput = new ShipInputState
        {
            LockTargetId = locked ? attacker.LockTargetId : target.ShipId,
            Firing2 = true,
        };
        sim.Step();
        attacker.HeldInput = new ShipInputState();
        var (id, lead) = (sim.Missiles[0].TargetShipId == target.ShipId ? target.ShipId : 0, sim.Missiles[0].Lead);
        bool hit = false;
        for (int i = 1; i <= seeker.ProjectileLifeTicks && !hit; i++)
        {
            Cross(i);
            sim.Step();
            hit = sim.Events.MissileGone.Any(g => g.reason == 1);
        }
        return (hit, id, lead);
    }
    var with = Shoot(true);
    var without = Shoot(false);
    Check(
        with is { Hit: true, Lead: > 0.9f },
        "a locked Seeker leads a crossing ship and hits it",
        $"hit {with.Hit}, lead {with.Lead}"
    );
    Check(
        without is { Hit: false, Target: not 0, Lead: < 0.1f },
        "one fired without a lock goes for it all the same, but trails behind",
        $"hit {without.Hit}, target {without.Target}, lead {without.Lead}"
    );
}
{
    var (sim, attacker, target, seeker) = SetupDuel(seed: 5);
    attacker.HeldInput = new ShipInputState { Firing2 = true };
    target.State.Pos = new Vec3(400f, 0f, 300f);
    sim.Step();
    attacker.HeldInput = new ShipInputState();
    var mis = sim.Missiles[0];
    Vec3 nose = mis.Nose;
    float off = 0f;
    for (int i = 0; i < seeker.ProjectileLifeTicks && sim.Missiles.Count > 0; i++)
    {
        sim.Step();
        off = MathF.Max(off, Vec3.Cross(mis.Vel, nose).Length());
    }
    Check(
        mis.TargetShipId == 0 && mis.Nose.Equals(nose) && off < 0.01f && mis.Vel.Length() > 300f,
        $"with nothing targeted it flies straight and speeds up all the way ({mis.Vel.Length():0} u/s)",
        $"target {mis.TargetShipId}, {off} u/s off its line, {mis.Vel.Length()} u/s at the end"
    );
}

// ---- 6. No splash ---------------------------------------------------------------------------------
{
    var (sim, attacker, target, seeker) = SetupDuel(seed: 6);
    sim.EnqueueJoin(3, team: 1, cls: FlightModel.ClassFighter);
    sim.Step();
    var beside = sim.Ships.First(s => s.OwnerClientId == 3);
    beside.SectorId = EmptySector;
    beside.State.Pos = new Vec3(15f, 0f, 300f);
    beside.State.Vel = default;
    float before = beside.Health;
    LockAndFire(sim, attacker, target.ShipId, seeker);
    bool impact = false;
    for (int i = 0; i < seeker.ProjectileLifeTicks + 5 && !impact; i++)
    {
        sim.Step();
        impact = sim.Events.MissileGone.Any(g => g.reason == 1);
    }
    Check(
        impact && beside.Health == before,
        "a warhead hurts only what it hits, not the ship beside it",
        $"impact {impact}, target {target.Health}, beside {before} -> {beside.Health}"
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
        bomber.MissileAmmo == torpedo.MagazineSize && !bomber.Locked && bomber.Lock == 0f,
        $"bomber spawns with a full torpedo rack ({torpedo.MagazineSize}) and no base lock",
        $"bomber spawn state wrong (ammo {bomber.MissileAmmo}, locked {bomber.Locked}, lock {bomber.Lock})"
    );

    // It needs no lock: with the target in range it is ready at once, which the wire says as locked with no progress.
    int took = HoldLock(sim, bomber, lockId);
    Check(
        torpedo.MaxLock == 0f && took == 1 && bomber.LockState == 0x80,
        "an Anti-Base needs no lock on a station in range",
        $"max lock {torpedo.MaxLock}, ready after {took} ticks, wire {bomber.LockState}"
    );

    // Volley the rack at the locked garrison until it falls. Every impact drops BaseHealth by EXACTLY
    // what the damage table makes of its Damage except the
    // killing hit, which clamps at 0. ONE bomber-load must carry the whole hull: the rack magazine is
    // sized for it (launchers.yaml "MAGAZINE SIZING RULE"), with a spare round for a wasted shot.
    float directDamage = BaseHit(torpedo);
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
            && healthDeltas.Take(healthDeltas.Count - 1).All(d => MathF.Abs(d - directDamage) < 0.01f)
            && MathF.Abs(healthDeltas.Sum() - healthBefore) < 0.01f,
        $"every base impact dealt its full damage ({directDamage}), the killing hit clamping at 0",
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
    for (uint i = 0; i < 60; i++)
    {
        ship.HeldInput = new ShipInputState { LockTargetId = lockId };
        sim.Step();
        if (ship.Locked)
            everLocked = true;
    }
    Check(
        !everLocked && !ship.Locked && ship.Lock == 0f,
        "a seeker (non-siege weapon) never locks a base lock id",
        $"ship unexpectedly progressed/latched a base lock (everLocked={everLocked}, locked={ship.Locked}, lock={ship.Lock})"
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

    bomber.HeldInput = new ShipInputState { LockTargetId = lockId };
    sim.Step();
    Record();

    var active = bomber;
    int nextClientId = 2;
    bool waitingForSecond = false;
    uint budget =
        FireCadence.LoadIntervalTicks(torpedo.FireIntervalTicks, torpedo.ReloadTicks) * (uint)torpedo.MagazineSize * 2 + 400;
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
// A puff gets one chance at every missile that is after the ship dropping it, decided by MinefieldLayout.Hash01 of the two
// ids: the same ids always give the same answer.

// Lock the attacker onto `targetId` until it has it, then Firing2 once to launch a single
// guided round; returns its MissileSim (asserts exactly one launched).
Simulation.MissileSim LockAndFire(Simulation sim, Simulation.ShipSim attacker, ulong targetId, WeaponDef w)
{
    HoldLock(sim, attacker, targetId);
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

// ---- 12. Decoys: their chances ---------------------------------------------------------------------
// The original draws a number from 0..strength and one from 0..resistance and the decoy wins if its own is higher.
{
    var weapons = BootSim(12).Content.Weapons;
    var dice = new Random(12);
    foreach (var (puff, missile) in new (uint, uint)[] { (6, 3), (6, 19), (6, 18), (6, 74), (6, 49) })
    {
        float strength = weapons.First(w => w.WeaponId == puff).ChaffStrength;
        foreach (float tier in new[] { 1f, 1.5f, 2.25f }) // Counter 1, 2 and 3
        {
            var m = weapons.First(w => w.WeaponId == missile);
            float chance = Simulation.DecoyChance(strength * tier, m.ChaffResistance);
            const int rolls = 20000;
            int original = 0;
            int ours = 0;
            for (uint i = 0; i < rolls; i++)
            {
                if (dice.NextDouble() * strength * tier > dice.NextDouble() * m.ChaffResistance)
                    original++;
                if (MinefieldLayout.Hash01(1000 + i, 77 + i * 3) < chance)
                    ours++;
            }
            Check(
                Math.Abs(original - ours) < rolls * 0.02,
                $"a decoy of {strength * tier} draws off {ours * 100f / rolls:0} % of {m.Name} ({m.ChaffResistance}), as in the original",
                $"decoy of {strength * tier} against {m.Name}: {ours} of {rolls}, the original's rule {original}"
            );
        }
    }
}

// ---- 13. Decoys: what the missile does ---------------------------------------------------------------
foreach (bool resists in new[] { false, true })
{
    var (sim, attacker, target, seeker) = SetupDuel(seed: 12);
    (seeker.SpreadRad, seeker.ChaffResistance) = (0f, resists ? 1e6f : 1e-6f);
    var mis = LockAndFire(sim, attacker, target.ShipId, seeker);
    // A puff from somebody it isn't after does nothing to it, however close.
    LayChaffCloud(sim, attacker, 3);
    Check(
        mis.TargetShipId == target.ShipId && sim.Chaff.Count == 3,
        "a puff dropped by another ship leaves a missile alone",
        $"target {mis.TargetShipId}, {sim.Chaff.Count} puffs"
    );
    LayChaffCloud(sim, target, 1);
    var puff = sim.Chaff[^1];
    float health = target.Health;
    if (resists)
    {
        bool hit = false;
        for (int i = 0; i < seeker.ProjectileLifeTicks && !hit; i++)
        {
            sim.Step();
            hit = sim.Events.MissileGone.Any(g => g.id == mis.MissileId && g.reason == 1);
        }
        Check(
            hit && mis.DecoyChaffId == 0 && MathF.Abs(health - target.Health - seeker.Damage) < 0.01f,
            "a missile the decoy loses against flies on and hits its target",
            $"hit {hit}, decoy {mis.DecoyChaffId}, health {health} -> {target.Health}"
        );
        continue;
    }
    Check(
        mis.TargetShipId == 0 && mis.DecoyChaffId == puff.ChaffId && (puff.Pos - mis.Pos).Length() > 150f,
        "a decoy draws the missile off its dropper, from any distance",
        $"target {mis.TargetShipId}, decoy {mis.DecoyChaffId}, {(puff.Pos - mis.Pos).Length()} u away"
    );
    (puff.Pos, puff.Vel, puff.ExpireAtTick) = (new Vec3(60f, 0f, 300f), default, sim.Tick + 400);
    target.State.Pos = new Vec3(-60f, 0f, 300f);
    float closest = float.MaxValue;
    bool gone = false;
    for (int i = 0; i < seeker.ProjectileLifeTicks && !gone; i++)
    {
        sim.Step();
        closest = MathF.Min(closest, (puff.Pos - mis.Pos).Length());
        gone = sim.Events.MissileGone.Any(g => g.id == mis.MissileId);
        if (gone)
            Check(
                sim.Events.MissileGone.All(g => g.reason == 0) && closest < 15f && target.Health == health,
                "it flies through the puff and on until it burns out, and its target is unharmed",
                $"reason {sim.Events.MissileGone[0].reason}, {closest} u from the puff, health {health} -> {target.Health}"
            );
    }
    Check(gone, "a decoyed missile ends with its life", "it is still flying");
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
// "Dumbfire" is the name of a missile, not of a way to fire one: it needs no lock, goes for its pilot's target all the
// same and never leads it. Like every missile that is no siege weapon it can't be used on a base.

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

// ---- 17. Dumbfire: no lock, steers onto a target off the nose, never leads -------------------------
{
    // Far enough off the nose that only a missile that steers can hit it.
    var (sim, attacker, target, dumbfire) = SetupDumbfireDuel(seed: 17, targetPos: new Vec3(60f, 0f, 300f));
    Check(
        dumbfire is { MaxLock: 0f, LockTime: 0f, CanDamageBase: false },
        "a Dumbfire needs no lock and is not a siege weapon",
        $"dumbfire content wrong (max lock {dumbfire.MaxLock}, canDamageBase {dumbfire.CanDamageBase})"
    );

    var mis = LockAndFire(sim, attacker, target.ShipId, dumbfire);
    ulong missileId = mis.MissileId;
    Check(
        mis.WeaponId == 24 && mis.TargetShipId == target.ShipId && mis.Lead == 0f,
        "a Dumbfire goes for its pilot's target and won't lead it",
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
    float directDamage = dumbfire.Damage;
    Check(
        target.Health == healthBeforeImpact - directDamage,
        $"target took exactly Damage = {directDamage}",
        $"target health wrong after dumbfire impact: {healthBeforeImpact} -> {target.Health}, expected {healthBeforeImpact - directDamage}"
    );
}

// ---- 17b. The fastest missile can't skip a ship ------------------------------------------------------
// At the end of its flight a Dumbfire covers 20 u a tick, more than a Fighter is long.
{
    int through = 0;
    float step = 0f;
    for (int i = 0; i < 20; i++)
    {
        var (sim, attacker, target, dumbfire) = SetupDumbfireDuel(seed: 171, targetPos: new Vec3(0f, 0f, 900f));
        dumbfire.SpreadRad = 0f;
        attacker.HeldInput = new ShipInputState { Firing2 = true };
        sim.Step();
        attacker.HeldInput = new ShipInputState();
        var mis = sim.Missiles[0];
        mis.Vel = new Vec3(0f, 0f, 610f);
        step = 610f * FlightModel.Dt;
        mis.CoastLeft = 10f;
        mis.Pos = new Vec3(0f, 0f, 800f + i);
        bool hit = false;
        for (int t = 0; t < 20 && !hit; t++)
        {
            sim.Step();
            hit = sim.Events.MissileGone.Any(g => g.reason == 1);
        }
        if (!hit)
            through++;
    }
    Check(through == 0, $"a missile covering {step:0} u a tick never skips a Fighter", $"{through} of 20 flew through");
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
    for (uint i = 0; i < 60; i++)
    {
        ship.HeldInput = new ShipInputState { LockTargetId = lockId };
        sim.Step();
        if (ship.Locked)
            everLocked = true;
    }
    Check(
        !everLocked && !ship.Locked && ship.Lock == 0f,
        "a dumbfire rack (non-siege weapon) never locks a base lock id",
        $"dumbfire unexpectedly progressed/latched a base lock (everLocked={everLocked}, locked={ship.Locked}, lock={ship.Lock})"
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
        yaw.Zip(yaw.Skip(1)).All(p => p.Second > p.First)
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
    int Nukes() => frigate.MissileAmmo + (frigate.Hold?.Where(h => h.Kind == ItemKind.Missiles).Sum(h => h.Count) ?? 0);
    int rounds = Nukes(); // two in the rack and three racks in the hold
    ulong lockId = GameContent.BaseLockId(world.Bases[enemy].Id);
    int ticks = 0;
    for (; ticks < 90 * 30 && world.BaseHealth[enemy] > 0f; ticks++)
    {
        frigate.HeldInput = new ShipInputState { LockTargetId = lockId, Firing2 = frigate.Locked };
        sim.Step();
    }
    Check(
        rounds == 8 && shield > 0f && world.BaseHealth[enemy] <= 0f,
        $"one Frigate's nukes ({rounds} x {nuke.Damage}) destroy a garrison (type {tier}) of {shield} shield and {hull} hull: "
            + $"{rounds - Nukes()} launched in {ticks / 30f:0} s",
        $"shield {world.BaseShield[enemy]}, hull {world.BaseHealth[enemy]} left after {rounds - Nukes()} of {rounds} nukes"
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
            && Hits(3) == 2
            && Hits(5) == 7,
        "every stock missile can be shot down: a Seeker with two Gat 1 hits, an Anti-Base with seven",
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
