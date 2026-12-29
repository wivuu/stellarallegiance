// How special ordnance works (issue #136): shots that explode or ignore their ship's speed, rocks that break and
// probes that shoot. No stock weapon does most of this yet, so each section arms a stock one for it. Console
// PASS/FAIL in the repo's test idiom; exits non-zero on any failure. Sections:
//   1. The blast rule by itself, and guns whose shots explode.
//   2. Shots that ignore the motion of the ship that fires them.
//   3. Rocks shot apart, by guns and by missiles.
//   4. Armed probes: when, at what and how well they shoot, and who gets the kill.
//   5. The Aleph Resonators: the lock on a gate, the 10 second fuse and the blast, at both mouths or only the far one,
//      which spares nobody.
// Salvos and missiles that are shot down are in tests/MissileTest, mines that wear out in tests/MineTest.
using SimServer.Content;
using SimServer.Sim;
using StellarAllegiance.Shared;

int failures = 0;
void Check(bool cond, string pass, string fail)
{
    Console.WriteLine(cond ? $"PASS: {pass}" : $"FAIL: {fail}");
    if (!cond)
        failures++;
}

bool Near(float a, float b) => MathF.Abs(a - b) < 0.02f;

string stockPath = Path.Combine(AppContext.BaseDirectory, "content", "core", "core.manifest.yaml");
string worldPath = Path.Combine(AppContext.BaseDirectory, "content", "core", "world.yaml");
const uint EmptySector = 999; // unregistered sector: boundless, rock-free
const byte Fighter = FlightModel.ClassFighter;
const uint GatGun1 = 0,
    Seeker1 = 3,
    EwsProbe1 = 8,
    RailGun = 33;

WeaponDef Of(ContentSet c, uint id) => c.Weapons.First(w => w.WeaponId == id);
WeaponDef Weapon(Simulation sim, uint id) => Of(sim.Content, id);

// `tweak` changes the content before the sim reads it. Every hull takes every gun, and the Gat Gun shoots straight.
Simulation Boot(Action<ContentSet>? tweak = null, bool fog = false)
{
    var content = ContentLoader.Load(stockPath, worldPath);
    foreach (string tech in new[] { "supremacy-1", "shipyard-1" }) // the Enh Fighter, the Rail Gun
        content.Start.BaseTechs.Add(tech);
    foreach (var h in content.Ships.SelectMany(s => s.Hardpoints))
        h.AcceptMask = 0;
    Of(content, GatGun1).SpreadRad = 0f;
    tweak?.Invoke(content);
    var sim = new Simulation(
        new World(7, content.World, content.Bases[0].MaxHealth, content.Start, content.Ships, content.Bases),
        content,
        rngSeed: 7
    )
    {
        PigsEnabled = false,
        MinersEnabled = false,
        FogEnabled = fog,
        VisionSynchronous = true,
        ShieldsEnabled = false,
        AttributesEnabled = false,
    };
    sim.StartMatch();
    foreach (var ts in sim.World.TeamStates.Values)
        ts.Credits += 100000;
    return sim;
}

// A fighter with one centre gun and maybe a rack, parked where the test wants it, nose along +Z.
Simulation.ShipSim Spawn(Simulation sim, int cid, byte team, Vec3 pos, uint gun = GatGun1, uint rack = HardpointDef.NoWeapon)
{
    const uint None = HardpointDef.NoWeapon;
    sim.EnqueueJoin(cid, team, Fighter, [], 0, [(0, None), (1, None), (3, gun), (2, rack)]);
    sim.Step();
    var s = sim.Ships.First(x => x.OwnerClientId == cid && !x.IsPod);
    Park(s, pos);
    return s;
}

void Park(Simulation.ShipSim s, Vec3 pos, uint sector = EmptySector)
{
    s.SectorId = sector;
    s.State.Pos = pos;
    s.State.Vel = default;
    s.State.AngVel = default;
    s.State.Rot = Quat.Identity;
}

// Fires one shot and steps until it has landed.
void OneShot(Simulation sim, Simulation.ShipSim shooter, int ticks = 60)
{
    uint fired = shooter.LastFireTick;
    for (int i = 0; i < ticks; i++)
    {
        shooter.HeldInput = new ShipInputState { Firing = shooter.LastFireTick == fired };
        sim.Step();
    }
}

float Size(Simulation sim, Simulation.ShipSim s) => sim.World.ShipHull(s.Class, s.IsPod)?.BoundingRadius ?? World.ShipRadius;

// ---- 1. Shots that explode ------------------------------------------------------------------------------------
{
    var wanted = new (float Distance, float Left)[] { (-3f, 1f), (0f, 1f), (5f, 0.25f), (10f, 0f), (12f, 0f) };
    Check(
        wanted.All(x => Near(WeaponRules.BlastLeft(x.Distance, 10f), x.Left)),
        "a blast does all of its damage at a target's surface, a quarter half way out and nothing at its edge",
        string.Join(", ", wanted.Select(x => $"{x.Distance}: {WeaponRules.BlastLeft(x.Distance, 10f)}"))
    );
}
{
    var sim = Boot(c => (Of(c, GatGun1).BlastPower, Of(c, GatGun1).BlastRadius) = (20f, 30f));
    var gat = Weapon(sim, GatGun1);
    var a = Spawn(sim, 1, 0, default);
    var hit = Spawn(sim, 2, 1, new Vec3(0f, 0f, 60f));
    float size = Size(sim, hit);
    var beside = Spawn(sim, 3, 1, new Vec3(size + 15f, 0f, 60f)); // its surface is 15 u from the line of fire
    var far = Spawn(sim, 4, 1, new Vec3(-size - 60f, 0f, 60f));
    var friend = Spawn(sim, 5, 0, new Vec3(0f, size + 15f, 60f));
    float full = hit.Health,
        friendFull = friend.Health;
    OneShot(sim, a);
    Check(
        Near(full - hit.Health, gat.Damage + gat.BlastPower),
        $"what an exploding shot hits takes the hit and the whole blast ({full - hit.Health})",
        $"it took {full - hit.Health}, expected {gat.Damage + gat.BlastPower}"
    );
    float splash = full - beside.Health;
    Check(
        splash > 0f && splash <= gat.BlastPower * 0.26f,
        $"an enemy beside it takes splash, less with distance ({splash} of {gat.BlastPower})",
        $"the ship beside it took {splash}"
    );
    Check(
        far.Health == full && friend.Health == friendFull,
        "one out of reach and a friend take nothing",
        $"far took {full - far.Health}, the friend {friendFull - friend.Health}"
    );
}
{
    // Nothing on the line of fire: the shot goes off at the end of its flight.
    var sim = Boot(c => (Of(c, GatGun1).BlastPower, Of(c, GatGun1).BlastRadius) = (20f, 30f));
    var gat = Weapon(sim, GatGun1);
    float range = gat.ProjectileSpeed * gat.ProjectileLifeTicks * FlightModel.Dt;
    var a = Spawn(sim, 1, 0, default);
    var b = Spawn(sim, 2, 1, new Vec3(0f, 0f, 9000f));
    float full = b.Health;
    Park(b, new Vec3(Size(sim, b) + 10f, 0f, range));
    OneShot(sim, a, (int)gat.ProjectileLifeTicks + 5);
    Check(
        b.Health < full,
        $"a shot that hits nothing explodes at the end of its flight ({full - b.Health})",
        "it did nothing"
    );
}
{
    // The Gat Gun can't hurt a station. Its exploding shot stops at one all the same, and splashes who is next to it.
    float Splash(float blastRadius)
    {
        var sim = Boot(c => (Of(c, GatGun1).BlastPower, Of(c, GatGun1).BlastRadius) = (20f, blastRadius));
        var a = Spawn(sim, 1, 0, default);
        var b = Spawn(sim, 2, 1, default);
        int site = sim.World.Bases.FindIndex(x => x.Team == 1);
        var station = sim.World.Bases[site];
        float full = b.Health,
            armor = sim.World.BaseHealth[site];
        for (int i = 0; i < 90; i++)
        {
            Park(a, station.Pos + new Vec3(0f, 0f, -300f), station.SectorId);
            Park(b, station.Pos + new Vec3(0f, 150f, -250f), station.SectorId);
            a.HeldInput = new ShipInputState { Firing = a.LastFireTick == 0 };
            sim.Step();
        }
        return sim.World.BaseHealth[site] == armor ? full - b.Health : -1f;
    }
    float near = Splash(400f),
        narrow = Splash(20f);
    Check(
        near > 0f && narrow == 0f,
        $"a shot that can't hurt a station explodes against it ({near} to the ship beside it) and leaves it whole",
        $"splash {near} with a wide blast, {narrow} with a narrow one (-1: the station lost armor)"
    );
}

// ---- 2. Shots that ignore their ship's speed -------------------------------------------------------------------
foreach (bool ignore in new[] { false, true })
{
    var sim = Boot(c => Of(c, GatGun1).IgnoreShipVelocity = ignore);
    var a = Spawn(sim, 1, 0, default);
    var b = Spawn(sim, 2, 1, new Vec3(100f * FlightModel.Dt, 0f, 120f)); // dead ahead of where it fires from, half a second away
    float full = b.Health;
    Park(a, default);
    a.State.Vel = new Vec3(100f, 0f, 0f);
    OneShot(sim, a);
    Check(
        a.LastFireTick != 0 && b.Health < full == ignore,
        ignore
            ? "a shot that ignores its ship's speed goes where the nose points"
            : "an ordinary shot drifts sideways with the ship that fired it",
        $"ignore {ignore}: the ship dead ahead lost {full - b.Health}"
    );
}

// ---- 3. Rocks -------------------------------------------------------------------------------------------------
{
    // A rock of this kind with nothing in front of it, seen from `Gap` u down the Z axis.
    const float Gap = 60f;
    World.Rock Target(Simulation sim, bool helium)
    {
        bool Blocks(World.Rock r, World.Rock other)
        {
            Vec3 to = other.Pos - r.Pos;
            float along = Math.Clamp(-to.Z, 0f, r.Radius + Gap);
            return other.Id != r.Id
                && other.SectorId == r.SectorId
                && (to + new Vec3(0f, 0f, along)).Length() < other.Radius + 15f;
        }
        return sim.World.Asteroids.First(r =>
            sim.World.RockClassOf(r.Id) == RockClass.Helium3 == helium && !sim.World.Asteroids.Any(o => Blocks(r, o))
        );
    }

    // Fires at the rock until it is gone, and returns how many shots that took (0: it stood through 12).
    int ShotsToBreak(Simulation sim, World.Rock rock, Simulation.ShipSim a, bool missile = false)
    {
        for (int shots = 1; shots <= 12; shots++)
        {
            uint fired = missile ? a.LastMissileTick : a.LastFireTick;
            for (int i = 0; i < 60; i++)
            {
                Park(a, rock.Pos - new Vec3(0f, 0f, rock.Radius + Gap), rock.SectorId);
                a.MissileAmmo = 5;
                bool pull = (missile ? a.LastMissileTick : a.LastFireTick) == fired;
                a.HeldInput = new ShipInputState { Firing = pull && !missile, Firing2 = pull && missile };
                sim.Step();
                if (sim.World.RocksRemovedThisStep.Count == 0)
                    continue;
                bool right =
                    sim.World.RocksRemovedThisStep.Contains(rock.Id) && sim.World.RocksBrokenThisStep.Contains(rock.Id);
                return right && sim.World.RockById(rock.Id) is null ? shots : -1;
            }
        }
        return 0;
    }

    byte RockColumn(ContentSet c) => (byte)c.Catalog.DefenseTypes.IndexOf(c.World.Combat.RockDefenseType);
    void Asteroids(ContentSet c, uint weapon, float multiplier) => Of(c, weapon).DamageVs[RockColumn(c)] = multiplier;

    foreach (bool helium in new[] { false, true })
    {
        var sim = Boot(c => Asteroids(c, GatGun1, 2f));
        var rock = Target(sim, helium);
        var tuning = sim.Content.World.Combat;
        float hitPoints = rock.Radius * (helium ? tuning.He3RockHitPoints : tuning.RockHitPoints);
        Weapon(sim, GatGun1).Damage = hitPoints * 0.2f; // ×2 against rocks, so three shots
        int shots = ShotsToBreak(sim, rock, Spawn(sim, 1, 0, default));
        Check(
            shots == 3,
            $"a {(helium ? "helium" : "common")} rock of radius {rock.Radius:F0} breaks when its {hitPoints:F0} hit points are gone",
            $"helium {helium}: it took {shots} shots, expected 3"
        );
    }
    {
        var sim = Boot(c => Of(c, GatGun1).Damage = 1e6f);
        Check(
            ShotsToBreak(sim, Target(sim, false), Spawn(sim, 1, 0, default)) == 0,
            "a stock gun does nothing to a rock, however hard it hits",
            "a Gat Gun broke a rock"
        );
        sim = Boot(c => Of(c, RailGun).Damage = 1e6f);
        Check(
            ShotsToBreak(sim, Target(sim, false), Spawn(sim, 1, 0, default, RailGun)) == 0,
            "neither does a weapon without a damage type",
            "a Rail Gun broke a rock"
        );
    }
    {
        var sim = Boot(c => Asteroids(c, Seeker1, 1f));
        var rock = Target(sim, false);
        var w = Weapon(sim, Seeker1);
        w.Damage = rock.Radius * sim.Content.World.Combat.RockHitPoints * 0.6f / w.DirectHitMult;
        int shots = ShotsToBreak(sim, rock, Spawn(sim, 1, 0, default, rack: Seeker1), missile: true);
        Check(
            shots == 2,
            "missiles break rocks by the same rule, with their direct hit",
            $"it took {shots} missiles, expected 2"
        );

        sim = Boot(c => Of(c, Seeker1).Damage = 1e6f);
        shots = ShotsToBreak(sim, Target(sim, false), Spawn(sim, 1, 0, default, rack: Seeker1), missile: true);
        Check(shots == 0, "a stock Seeker leaves them standing", $"a Seeker broke a rock after {shots}");
    }
    {
        var c = Boot().Content;
        float biggest = c.World.Seeding.FieldRockMax * c.World.Combat.RockHitPoints;
        var antiBase = Of(c, 5);
        float each = antiBase.Damage * antiBase.DirectHitMult * antiBase.AgainstRock(RockColumn(c));
        Check(
            biggest / each is > 2f and < 6f,
            $"the biggest common rock takes {MathF.Ceiling(biggest / each)} stock Anti-Base missiles",
            $"{biggest} hit points against {each} a missile"
        );
    }
}

// ---- 4. Armed probes -----------------------------------------------------------------------------------------
// The EWS probe with a gun of 10 damage, 300 u/s and 2 s, five shots a second from one second after it is dropped.
void Arm(ContentSet c, ProbeTargets targets)
{
    var w = Of(c, EwsProbe1);
    (w.Damage, w.ProjectileSpeed, w.ProjectileLifeTicks) = (10f, 300f, 60);
    (w.ProbeFireTicks, w.ProbeArmTicks, w.ProbeAccuracy, w.ProbeAmmo, w.ProbeTargets) = (6, 30, 1f, -1, targets);
    w.DamageVs = Enumerable.Repeat(1f, c.Catalog.DefenseTypes.Count).ToArray();
}

// A pilot of team 0 drops it at the origin (near enough) and leaves.
(Simulation Sim, Simulation.ProbeSim Probe, Simulation.ShipSim Owner) Drop(
    ProbeTargets targets = ProbeTargets.Ships,
    Action<WeaponDef>? tweak = null,
    bool fog = false,
    ulong lockOn = 0
)
{
    var sim = Boot(
        c =>
        {
            Arm(c, targets);
            tweak?.Invoke(Of(c, EwsProbe1));
        },
        fog
    );
    var owner = Spawn(sim, 1, 0, default);
    owner.ProbeAmmo = 1;
    owner.ProbeWeaponId = EwsProbe1;
    owner.LockTargetId = lockOn;
    owner.HeldInput = new ShipInputState { DropProbe = true, LockTargetId = lockOn };
    sim.Step();
    owner.HeldInput = default;
    Park(owner, new Vec3(90000f, 0f, 0f));
    return (sim, sim.Probes[0], owner);
}
{
    var (sim, probe, _) = Drop();
    var w = Weapon(sim, EwsProbe1);
    uint dropped = sim.Tick;
    var friend = Spawn(sim, 2, 0, probe.Pos + new Vec3(0f, 60f, 0f));
    var enemy = Spawn(sim, 3, 1, probe.Pos + new Vec3(0f, 0f, 200f));
    float friendFull = friend.Health,
        full = enemy.Health;
    List<uint> shots = [];
    for (int i = 0; i < 90; i++)
    {
        enemy.Health = full;
        sim.Step();
        if (sim.Events.ProbeShots.Count > 0)
            shots.Add(sim.Tick);
    }
    Check(
        shots.Count > 3 && shots[0] == dropped + w.ProbeArmTicks,
        $"an armed probe holds its fire for {w.ProbeArmTicks} ticks",
        $"dropped {dropped}, first shot {shots.FirstOrDefault()}"
    );
    Check(
        shots.Zip(shots.Skip(1)).All(p => p.Second - p.First == w.ProbeFireTicks),
        $"then it shoots every {w.ProbeFireTicks} ticks",
        $"it shot at {string.Join(", ", shots)}"
    );
    enemy.Health = full;
    for (int i = 0; i < 6; i++)
        sim.Step();
    Check(
        Near(full - enemy.Health, 10f) && friend.Health == friendFull,
        "each shot does its damage to the enemy and none to a friend beside it",
        $"in one interval the enemy lost {full - enemy.Health}, the friend {friendFull - friend.Health}"
    );
    enemy.Health = 5f;
    for (int i = 0; i < 12 && sim.Ships.Contains(enemy); i++)
        sim.Step();
    var row = sim.MatchStats.GetValueOrDefault(1);
    Check(row is { Kills: 1 }, "the pilot who dropped it gets the kill", $"kills {row?.Kills}");
}
foreach (float accuracy in new[] { 1f, 0f })
{
    var (sim, probe, _) = Drop(tweak: w => w.ProbeAccuracy = accuracy);
    var enemy = Spawn(sim, 3, 1, default);
    float full = enemy.Health;
    Vec3 vel = new(80f, 0f, 0f);
    int shots = 0;
    for (int i = 0; i < 90; i++)
    {
        // Straight past the probe at 300 u, a second of flight away.
        Park(enemy, probe.Pos + new Vec3(-120f, 0f, 300f) + vel * (i * FlightModel.Dt));
        enemy.State.Vel = vel;
        sim.Step();
        shots += sim.Events.ProbeShots.Count;
    }
    Check(
        shots > 3 && (enemy.Health < full) == (accuracy > 0f),
        accuracy > 0f ? "an accurate one leads a moving target" : "one without accuracy shoots where its target was",
        $"accuracy {accuracy}: {shots} shots, damage {full - enemy.Health}"
    );
}
{
    var (sim, probe, _) = Drop();
    var enemy = Spawn(sim, 3, 1, probe.Pos + new Vec3(0f, 0f, 700f)); // its shots fly 600
    int shots = 0;
    for (int i = 0; i < 60; i++)
    {
        sim.Step();
        shots += sim.Events.ProbeShots.Count;
    }
    enemy.State.Pos = probe.Pos + new Vec3(0f, 0f, 500f);
    for (int i = 0; i < 30; i++)
        sim.Step();
    Check(
        shots == 0 && probe.Exposed,
        "it holds its fire until a target is within reach of its shots",
        $"{shots} shots out of reach, fired within reach: {probe.Exposed}"
    );
}
{
    var (sim, _, _) = Drop(tweak: w => w.ProbeAmmo = 3);
    Spawn(sim, 3, 1, sim.Probes[0].Pos + new Vec3(0f, 0f, 200f));
    int shots = 0;
    for (int i = 0; i < 90; i++)
    {
        sim.Step();
        shots += sim.Events.ProbeShots.Count;
    }
    Check(
        shots == 3 && sim.Probes.Count == 0,
        "one with three shots fires them and is done",
        $"{shots} shots, {sim.Probes.Count} probes left"
    );
}
{
    // A Seeker coming at a probe that only shoots missiles; the ship that fired it is close by too.
    var (sim, probe, _) = Drop(ProbeTargets.Missiles);
    var enemy = Spawn(sim, 3, 1, probe.Pos - new Vec3(0f, 0f, 500f), rack: Seeker1);
    float full = enemy.Health;
    for (int i = 0; i < 40; i++)
        sim.Step();
    enemy.MissileAmmo = 1;
    enemy.HeldInput = new ShipInputState { Firing2 = true };
    sim.Step();
    enemy.HeldInput = default;
    var seeker = sim.Missiles.Single();
    float end = 0f;
    for (int i = 0; i < 90 && sim.Missiles.Count > 0; i++)
    {
        sim.Step();
        foreach (var g in sim.Events.MissileGone)
            end = g.reason == 1 ? (g.pos - probe.Pos).Length() : -1f;
    }
    Check(
        end > 0f && enemy.Health == full && seeker.Health <= 0f,
        $"one that shoots missiles brings a Seeker down ({end:F0} u out) and leaves the ship alone",
        $"the missile ended {end} u away with {seeker.Health} hit points; the ship lost {full - enemy.Health}"
    );
}
{
    // Told to shoot only what its pilot had targeted.
    var (sim, probe, _) = Drop(ProbeTargets.Ships | ProbeTargets.OnlyItsTarget);
    var first = Spawn(sim, 3, 1, probe.Pos + new Vec3(0f, 0f, 150f));
    var second = Spawn(sim, 4, 1, probe.Pos + new Vec3(200f, 0f, 0f));
    float full = first.Health;
    for (int i = 0; i < 60; i++)
        sim.Step();
    bool idle = first.Health == full && second.Health == full;
    probe.TargetId = second.ShipId;
    for (int i = 0; i < 60; i++)
        sim.Step();
    Check(
        idle && first.Health == full && second.Health < full,
        "one that shoots only its pilot's target ignores everything else",
        $"without a target it was idle: {idle}; then the other lost {full - first.Health}, the target {full - second.Health}"
    );
}
{
    var sim0 = Boot();
    int site = sim0.World.Bases.FindIndex(b => b.Team == 1);
    var station = sim0.World.Bases[site];
    var (sim, probe, _) = Drop(ProbeTargets.Bases, w => w.CanDamageBase = true);
    float armor = sim.World.BaseHealth[site];
    probe.SectorId = station.SectorId;
    probe.Pos = station.Pos + new Vec3(0f, 0f, -300f);
    for (int i = 0; i < 120; i++)
        sim.Step();
    Check(
        sim.World.BaseHealth[site] < armor,
        $"one that shoots stations takes armor off one ({armor - sim.World.BaseHealth[site]})",
        "the station is whole"
    );
}
{
    // With fog on: a probe too faint to be found, until it shoots.
    var (sim, probe, _) = Drop(fog: true, tweak: w => (w.ProbeArmTicks, w.ProbeSignature) = (120, 0.01f));
    var enemy = Spawn(sim, 3, 1, default);
    float full = enemy.Health;
    bool Seen() => sim.VisionFor(1) is { } v && v.VisibleEnemyProbes.Contains(probe.ProbeId);
    bool before = false;
    for (int i = 0; i < 200; i++)
    {
        Park(enemy, probe.Pos + new Vec3(0f, 0f, 500f));
        enemy.State.Rot = new Quat(0f, 1f, 0f, 0f); // facing it
        enemy.Health = full;
        sim.Step();
        if (!probe.Exposed)
            before |= Seen();
    }
    Check(
        probe.Exposed && !before && Seen(),
        "with fog on, a probe gives itself away when it shoots",
        $"seen before: {before}, shot: {probe.Exposed}, seen after: {Seen()}"
    );
}

// ---- 5. The Aleph Resonators ------------------------------------------------------------------------------------
{
    const uint Resonator1 = 49;
    var sim = Boot(c => c.Start.BaseTechs.Add("resonator-1"));
    var w = Weapon(sim, Resonator1);
    var gate = sim.World.Alephs[0];
    int gates = sim.World.Alephs.Count;
    Vec3 ahead = gate.Pos + new Vec3(0f, 0f, -150f);
    var a = Spawn(sim, 1, 0, default, rack: Resonator1);
    var near = Spawn(sim, 2, 1, default); // an enemy at this mouth
    var beyond = Spawn(sim, 3, 1, default); // one at the other
    var away = Spawn(sim, 4, 1, default); // one out of reach
    var friend = Spawn(sim, 5, 0, default);
    var far = Spawn(sim, 8, 1, default); // one near the edge
    float farOut = w.BlastRadius * 0.85f;
    Vec3 inward = gate.Pos * (-1f / gate.Pos.Length()); // away from the edge of the sector
    // A damage upgrade, which must not count.
    var attrs = Enumerable.Repeat(1f, Enum.GetValues<Allegiance.Factions.Model.GameAttribute>().Length).ToArray();
    attrs[(int)Allegiance.Factions.Model.GameAttribute.MissileDamage] = 2f;
    sim.World.SetTeamAttributes(0, attrs);
    sim.AttributesEnabled = true;
    int rocks = sim.World.Asteroids.Count;
    var all = new[] { near, beyond, away, friend, far };
    var full = all.Select(s => s.Health).ToArray();
    var seconds = new List<(uint Sector, byte Left)>();
    ulong locked = 0;
    int entered = -1,
        blew = -1;
    float[]? before = null;
    for (int i = 0; i < 900 && blew < 0; i++)
    {
        Park(a, ahead, gate.SectorId);
        Park(friend, ahead + new Vec3(0f, 120f, 0f), gate.SectorId);
        Park(near, gate.Pos + new Vec3(0f, 200f, 0f), gate.SectorId);
        Park(beyond, gate.PartnerPos + new Vec3(0f, 200f, 0f), gate.DestSectorId);
        Park(far, gate.Pos + inward * farOut, gate.SectorId);
        Park(away, gate.Pos + new Vec3(0f, w.BlastRadius + 100f, 0f), gate.SectorId);
        a.HeldInput = new ShipInputState { Firing2 = a.Locked };
        if (a.Locked)
            locked = a.LockTargetId;
        before = all.Select(s => s.Health).ToArray();
        sim.Step();
        seconds.AddRange(sim.Events.GateBlasts.Select(b => (b.sector, b.secondsLeft)));
        if (entered < 0 && sim.Events.GateBlasts.Count > 0)
            entered = i;
        if (sim.Events.GateBlasts.Any(b => b.secondsLeft == 0))
            blew = i;
    }
    Check(
        locked == GameContent.GateLockId(gate.Id) && a.MissileAmmo == 0,
        "a resonator locks onto the gate ahead by itself",
        $"locked {locked:X}, rounds left {a.MissileAmmo}"
    );
    Check(
        blew - entered == 300
            && before!.SequenceEqual(full)
            && seconds.Count == 22
            && seconds
                .Where(s => s.Sector == gate.DestSectorId)
                .Select(s => (int)s.Left)
                .SequenceEqual(Enumerable.Range(0, 11).Reverse()),
        "10 seconds pass between the missile entering the gate and the blast, counted down at both mouths, and nobody is hurt before",
        $"entered {entered}, blew {blew}, {seconds.Count} notices, health {string.Join("/", before!)}"
    );
    Check(
        near.Health <= 0f
            && beyond.Health <= 0f
            && friend.Health <= 0f
            && a.Health <= 0f
            && away.Health == full[2]
            && sim.World.Alephs.Count == gates,
        "it destroys everybody at both ends, a friend and its own bomber too, spares a ship out of reach, and leaves the gate open",
        $"health {string.Join("/", all.Select(s => s.Health))}, gates {sim.World.Alephs.Count}"
    );

    float size = sim.World.ShipHull(far.Class, false)!.Value.BoundingRadius;
    var hull = sim.Content.Ships.First(h => h.ClassId == far.Class);
    float expected = w.BlastPower * WeaponRules.BlastLeft(farOut - size, w.BlastRadius) * w.Against(hull.DefenseType);
    Check(
        far.Health > 0f && MathF.Abs(full[4] - far.Health - expected) < 0.5f,
        $"it fades towards its edge, and damage upgrades don't raise it ({full[4]} -> {far.Health})",
        $"at {farOut} it took {full[4] - far.Health}, expected {expected}"
    );
    Check(
        all.All(s => s.LastHitByClient < 0),
        "nobody gets the kills",
        $"credited to {string.Join("/", all.Select(s => s.LastHitByClient))}"
    );
    sim.Step();
    Check(
        rocks > 0 && sim.World.Asteroids.Count == rocks,
        $"it leaves all {rocks} rocks alone",
        $"{rocks - sim.World.Asteroids.Count} rocks broke"
    );

    // Something in the way: it is wasted.
    var b = Spawn(sim, 6, 0, default, rack: Resonator1);
    var wall = Spawn(sim, 7, 1, default);
    float whole = wall.Health;
    int notices = 0;
    for (int i = 0; i < 700; i++)
    {
        Park(b, ahead, gate.SectorId);
        Park(wall, ahead + new Vec3(0f, 0f, 60f), gate.SectorId);
        Park(a, new Vec3(0f, 0f, 0f));
        b.HeldInput = new ShipInputState { Firing2 = b.Locked };
        sim.Step();
        notices += sim.Events.GateBlasts.Count;
    }
    Check(
        b.MissileAmmo == 0 && wall.Health == whole && notices == 0,
        "a ship in its way stops a resonator, unhurt, and no gate blows up",
        $"rounds {b.MissileAmmo}, the ship lost {whole - wall.Health}, {notices} notices"
    );
}
{
    // The 1-Side Resonator: only the mouth it didn't fly into blows up.
    const uint OneSide = 50;
    var sim = Boot(c => c.Start.BaseTechs.Add("resonator-2"));
    var gate = sim.World.Alephs[0];
    Vec3 ahead = gate.Pos + new Vec3(0f, 0f, -150f);
    var a = Spawn(sim, 1, 0, default, rack: OneSide);
    var near = Spawn(sim, 2, 1, default);
    var beyond = Spawn(sim, 3, 1, default);
    float whole = near.Health;
    var notices = new List<(uint Sector, byte Left)>();
    for (int i = 0; i < 900 && notices.All(n => n.Left != 0); i++)
    {
        Park(a, ahead, gate.SectorId);
        Park(near, gate.Pos + new Vec3(0f, 200f, 0f), gate.SectorId);
        Park(beyond, gate.PartnerPos + new Vec3(0f, 200f, 0f), gate.DestSectorId);
        a.HeldInput = new ShipInputState { Firing2 = a.Locked };
        sim.Step();
        notices.AddRange(sim.Events.GateBlasts.Select(b => (b.sector, b.secondsLeft)));
    }
    Check(
        near.Health == whole
            && beyond.Health <= 0f
            && notices.Count == 11
            && notices.All(n => n.Sector == gate.DestSectorId),
        "a 1-Side Resonator blows up only the far mouth, and only that one counts down",
        $"near {near.Health} of {whole}, beyond {beyond.Health}, {notices.Count} notices in {string.Join("/", notices.Select(n => n.Sector).Distinct())}"
    );
}

Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;
