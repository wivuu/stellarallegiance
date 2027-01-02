// The damage table (tests/DamageTest): damage type against defense type, damage.yaml. Console PASS/FAIL in the
// repo's test idiom; exits non-zero on any failure. Boots the real Simulation from the stock bundle. Sections:
//   1. Stock data: which hull, shield, station and probe has which defense type, and Allegiance's numbers.
//   2. The hit rule by itself (WeaponRules.Hit), which the server and the client's beam forecast share.
//   3. Guns, missiles, mines and repairs against a hull of every type, and a hit that goes through a shield.
//   4. Stations and probes.
//   5. Collisions have no damage type.
//   6. What a weapon is good and bad against, in the hangar's words.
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
    AntiBase1 = 5,
    ProxMine1 = 7,
    EwsProbe1 = 8,
    MiniGun1 = 9,
    Nanite1 = 15,
    RailGun = 33;

// The columns of damage.yaml, in order.
string[] defense =
[
    "light",
    "medium",
    "heavy",
    "super-heavy",
    "utility",
    "station",
    "station-shield",
    "ship-shield",
    "large-shield",
    "probe",
    "asteroid",
];
byte Type(string name) => (byte)Array.IndexOf(defense, name);

// Every hull takes every gun, so a fighter can fire whatever is under test.
Simulation Boot(Action<ContentSet>? tweak = null, bool shields = false)
{
    var content = ContentLoader.Load(stockPath, worldPath);
    foreach (string tech in new[] { "supremacy-1", "shipyard-1" }) // the Enh Fighter, the Rail Gun
        content.Start.BaseTechs.Add(tech);
    foreach (var h in content.Ships.SelectMany(s => s.Hardpoints))
        h.AcceptMask = 0;
    foreach (var b in content.Bases)
        b.HullRegen = 0f; // stations are measured by what one shot takes off them
    tweak?.Invoke(content);
    var sim = new Simulation(
        new World(7, content.World, content.Bases[0].MaxHealth, content.Start, content.Ships, content.Bases),
        content,
        rngSeed: 7
    )
    {
        PigsEnabled = false,
        MinersEnabled = false,
        FogEnabled = false,
        ShieldsEnabled = shields,
        AttributesEnabled = false,
    };
    sim.StartMatch();
    foreach (var ts in sim.World.TeamStates.Values)
        ts.Credits += 100000;
    return sim;
}

WeaponDef Weapon(Simulation sim, uint id) => sim.Content.Weapons.First(w => w.WeaponId == id);
ShipClassDef HullOf(ContentSet c, byte cls) => c.Ships.First(s => s.ClassId == cls);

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
void OneShot(Simulation sim, Simulation.ShipSim shooter)
{
    for (int i = 0; i < 40; i++)
    {
        shooter.HeldInput = new ShipInputState { Firing = shooter.LastFireTick == 0 };
        sim.Step();
    }
}

// ---- 1. Stock data ----------------------------------------------------------------------------------------
{
    var c = Boot().Content;
    Dictionary<string, string> hulls = new()
    {
        ["Scout"] = "light",
        ["Enh Fighter"] = "light",
        ["Adv Fighter"] = "light",
        ["Pod"] = "light",
        ["Lt Interceptor"] = "medium",
        ["Bomber"] = "medium",
        ["Devastator"] = "heavy",
        ["Miner"] = "utility",
        ["Constructor"] = "utility",
        ["Adv Scout"] = "light",
        ["Fighter/Bomber"] = "light",
        ["Gunship"] = "medium",
        ["Hvy Bomber"] = "medium",
        ["Carrier"] = "utility",
        ["Enh Carrier"] = "utility",
        ["Attack Carrier"] = "heavy",
        ["Interceptor"] = "medium",
        ["Hvy Interceptor"] = "medium",
        ["Hvy Scout"] = "light",
        ["Hvy Troop Transport"] = "medium",
        ["Enh Miner"] = "utility",
        ["Adv Miner"] = "utility",
        ["Enh Constructor"] = "utility",
        ["Adv Constructor"] = "utility",
        ["Stealth Fighter"] = "light",
        ["Adv Stl Fighter"] = "light",
        ["Stealth Bomber"] = "light",
        ["Tower Layer"] = "utility",
        ["Caltrop Layer"] = "utility",
        ["Frigate"] = "heavy",
        ["Assault Ship"] = "heavy",
        ["Cruiser"] = "super-heavy",
    };
    string Name(byte type) => type < defense.Length ? defense[type] : "plain";
    var odd = c
        .Ships.Where(s => hulls.GetValueOrDefault(s.Name) != Name(s.DefenseType))
        .Select(s => $"{s.Name} {Name(s.DefenseType)}");
    Check(!odd.Any(), $"all {c.Ships.Count} hulls have Allegiance's armor type", $"wrong armor: {string.Join(", ", odd)}");
    Check(
        c.Equipment.Where(e => e.Slot == EquipmentDef.SlotShield)
            .All(e => Name(e.DefenseType) == (e.Name.StartsWith("Lrg") ? "large-shield" : "ship-shield"))
            && c.Bases.All(b => Name(b.DefenseType) == "station" && Name(b.ShieldDefenseType) == "station-shield")
            && c.Weapons.Where(w => w.Kind is WeaponKind.Probe or WeaponKind.Missile)
                .All(w => Name(w.DefenseType) == "probe")
            && c.World.Combat.RockDefenseType == "asteroid",
        "shields, stations, probes, missiles and asteroids have theirs",
        "a shield, station, probe, missile or asteroid has the wrong defense type"
    );

    // ac_20.igc, by damage type and defense type. Station and asteroid values are scaled (see damage.yaml).
    var expected = new (uint Weapon, float[] Row)[]
    {
        (GatGun1, [1f, 0.75f, 0.75f, 0.5f, 0.4f, 0f, 0f, 0.5f, 0.5f, 1f, 0f]),
        (MiniGun1, [1f, 0.7f, 0.5f, 0.4f, 0.25f, 0f, 0f, 0.5f, 0.5f, 1f, 0f]),
        (12, [1f, 0.85f, 0.5f, 0.25f, 0.5f, 0f, 0f, 0.75f, 0.75f, 1f, 0f]), // AutoCan
        (Nanite1, [1f, 1f, 1.1f, 1.2f, 1.1f, 0.29f, 0f, 1f, 1f, 1f, 0f]),
        (Seeker1, [1f, 1f, 1.33f, 1f, 0.5f, 0f, 0f, 1f, 1f, 1f, 0f]),
        (24, [1f, 1f, 1.33f, 1f, 0.5f, 0f, 0f, 1f, 1f, 1f, 0f]), // Dumbfire
        (4, [1f, 0.85f, 0.25f, 0.25f, 0.25f, 0f, 0f, 0.5f, 0.25f, 1f, 0f]), // Quickfire
        (AntiBase1, [1f, 1f, 1f, 1f, 1f, 2.92f, 2.92f, 1f, 1f, 1f, 2.92f]),
        (ProxMine1, [1f, 0.75f, 0.75f, 0.5f, 0.25f, 0f, 0f, 0.5f, 0.5f, 1f, 0f]),
        (RailGun, []), // no damage type: the same against everything
    };
    foreach (var (id, row) in expected)
    {
        var w = c.Weapons.First(x => x.WeaponId == id);
        Check(
            w.DamageVs.SequenceEqual(row),
            $"{w.Name} has its row of the table",
            $"{w.Name}: [{string.Join(", ", w.DamageVs)}], expected [{string.Join(", ", row)}]"
        );
    }
    var tiers = c.Weapons.Where(w =>
        c.Weapons.Any(n => n.WeaponId == w.SucceededByWeaponId && !n.DamageVs.SequenceEqual(w.DamageVs))
    );
    Check(
        !tiers.Any(),
        "every tier of a line has the same row",
        $"differs in the next tier: {string.Join(", ", tiers.Select(w => w.Name))}"
    );
}

// ---- 6. In words --------------------------------------------------------------------------------------------
{
    var c = Boot().Content;
    foreach (
        var (id, words) in new (uint, string)[]
        {
            (GatGun1, "Weak against shields and all but light ships. No effect on stations."),
            (Seeker1, "Good against heavy ships. Weak against utility ships. No effect on stations."),
            (AntiBase1, "Good against stations and asteroids."),
            (Nanite1, "Good on heavy, super-heavy and utility ships. Weak on stations."),
            (RailGun, ""), // its plain damage to everything, stations too
            (84, "Good against heavy and super-heavy ships, shields and asteroids. Weak against stations."), // SkyRip
        }
    )
    {
        var w = c.Weapons.First(x => x.WeaponId == id);
        string said = DamageWords.Describe(w, c.DefenseTypes);
        Check(said == words, $"{w.Name}: {(words.Length > 0 ? words : "nothing to say")}", $"{w.Name}: {said}");
    }
    var emp = c.Weapons.First(w => w.Name == "SRM EMP");
    string burst = DamageWords.Describe(emp, c.DefenseTypes);
    Check(
        burst == "Weak against station shields. No effect on station hulls or ships.",
        $"{emp.Name}: {burst}",
        $"{emp.Name}: {burst}"
    );
    var rail = c.Weapons.First(w => w.WeaponId == RailGun);
    (rail.CanDamageBase, rail.ShieldMult) = (false, 2f);
    string changed = DamageWords.Describe(rail, c.DefenseTypes);
    Check(
        changed == "Good against shields. No effect on stations.",
        "can-damage-base and the weapon's own shield multiplier count too",
        $"without can-damage-base, ×2 on shields: {changed}"
    );
}

// ---- 2. The hit rule ----------------------------------------------------------------------------------------
foreach (
    var (what, damage, vsShield, vsHull, shield, down, left, hull) in new (
        string,
        float,
        float,
        float,
        float,
        float,
        float,
        float
    )[]
    {
        ("the shield holds", 40f, 0.5f, 2f, 30f, 0f, 10f, 0f),
        ("the shield breaks: what it couldn't hold goes on at the hull's multiplier", 40f, 0.5f, 2f, 10f, 0f, 0f, 40f),
        ("no shield", 40f, 0.5f, 0.75f, 0f, 0f, 0f, 30f),
        ("a shield it can't hurt stops it", 40f, 0f, 1f, 5f, 0f, 5f, 0f),
        ("a hull it can't hurt", 40f, 1f, 0f, 10f, 0f, 0f, 0f),
        ("only the charge above the line counts", 40f, 1f, 1f, 45f, 5f, 5f, 0f),
        ("a hit past the line leaks, and all of it comes off the shield", 40f, 0.5f, 2f, 22f, 10f, 2f, 32f),
        ("a shield that is down stops nothing and is pushed further down", 4f, 0.5f, 2f, 8f, 10f, 6f, 8f),
        ("...but never below empty", 40f, 0.5f, 2f, 8f, 10f, 0f, 80f),
    }
)
{
    float pool = shield;
    float lost = WeaponRules.Hit(damage, vsShield, vsHull, ref pool, down);
    Check(
        Near(pool, left) && Near(lost, hull),
        $"{what}: shield {shield} -> {pool}, hull -{lost}",
        $"{what}: shield {pool}, hull -{lost}"
    );
}

// ---- 3. Against ships ---------------------------------------------------------------------------------------
foreach (string type in defense)
{
    var sim = Boot(c => HullOf(c, Fighter).DefenseType = Type(type));
    var gat = Weapon(sim, GatGun1);
    var a = Spawn(sim, 1, 0, default);
    var b = Spawn(sim, 2, 1, new Vec3(0f, 0f, 60f));
    float before = b.Health;
    OneShot(sim, a);
    float lost = before - b.Health,
        expected = gat.Damage * gat.DamageVs[Type(type)];
    Check(
        Near(lost, expected),
        $"a Gat bolt takes {lost} off a {type} target",
        $"Gat against {type}: {lost}, expected {expected}"
    );
}
{
    var sim = Boot(c => HullOf(c, Fighter).DefenseType = Type("heavy"));
    var w = Weapon(sim, Seeker1);
    var a = Spawn(sim, 1, 0, default, rack: Seeker1);
    var b = Spawn(sim, 2, 1, new Vec3(0f, 0f, 200f));
    b.Health = 1000f;
    for (int i = 0; i < 200 && b.Health == 1000f; i++)
    {
        a.HeldInput = new ShipInputState { LockTargetId = b.ShipId, Firing2 = a.Locked };
        sim.Step();
    }
    float expected = w.Damage * 1.33f;
    Check(
        Near(1000f - b.Health, expected),
        $"a Seeker does ×1.33 to heavy armor ({expected})",
        $"Seeker took {1000f - b.Health}, expected {expected}"
    );
}
{
    // The same slide through the same field, by hull type.
    float MineDamage(string type)
    {
        var sim = Boot(c => HullOf(c, Fighter).DefenseType = Type(type));
        var a = Spawn(sim, 1, 0, default);
        a.MineAmmo = 1;
        a.MineWeaponId = ProxMine1;
        a.HeldInput = new ShipInputState { DropMine = true };
        sim.Step();
        a.HeldInput = default;
        var b = Spawn(sim, 2, 1, default);
        float before = b.Health;
        for (int i = 0; i < 120; i++)
        {
            Park(b, sim.Minefields[0].Center);
            b.State.Vel = new Vec3(20f, 0f, 0f);
            sim.Step();
        }
        return before - b.Health;
    }
    float light = MineDamage("light"),
        medium = MineDamage("medium"),
        station = MineDamage("station");
    Check(
        light > 0f && Near(medium, light * 0.75f) && station == 0f,
        $"a minefield does ×0.75 to medium armor ({light} -> {medium})",
        $"mines: light {light}, medium {medium}, station {station}"
    );
}
{
    var sim = Boot(c => HullOf(c, Fighter).DefenseType = Type("heavy"));
    var w = Weapon(sim, Nanite1);
    var a = Spawn(sim, 1, 0, default, Nanite1);
    var b = Spawn(sim, 2, 0, new Vec3(0f, 0f, 60f));
    b.Health = 10f;
    OneShot(sim, a);
    Check(
        Near(b.Health, 10f + w.Damage * 1.1f),
        $"an ER Nanite repairs heavy armor at ×1.1 (10 -> {b.Health})",
        $"repaired to {b.Health}"
    );
}
{
    // Through a shield: half a point of shield stops 1 of the bolt at ×0.5, and the rest does ×0.75 to the hull.
    var sim = Boot(c => HullOf(c, Fighter).DefenseType = Type("medium"), shields: true);
    var gat = Weapon(sim, GatGun1);
    var a = Spawn(sim, 1, 0, default);
    var b = Spawn(sim, 2, 1, new Vec3(0f, 0f, 60f));
    float before = b.Health;
    while (b.Health == before && sim.Tick < 200)
    {
        a.HeldInput = new ShipInputState { Firing = a.LastFireTick == 0 };
        b.Shield = 0.1f * sim.ShieldCapacityFor(b) + 0.5f; // the last tenth of a shield stops nothing
        sim.Step();
    }
    float expected = (gat.Damage - 0.5f / 0.5f) * 0.75f;
    Check(
        MathF.Abs(before - b.Health - expected) < 0.1f, // the shield regained a little before the hit
        $"a bolt that breaks a shield reaches the hull with what is left ({before - b.Health})",
        $"through the shield: {before - b.Health}, expected {expected}"
    );
}
{
    // EMP-style: a damage type that does nothing to hulls must not claim the kill.
    var sim = Boot(c => c.Weapons.First(w => w.WeaponId == GatGun1).DamageVs = new float[defense.Length]);
    var a = Spawn(sim, 1, 0, default);
    var b = Spawn(sim, 2, 1, new Vec3(0f, 0f, 60f));
    float before = b.Health;
    OneShot(sim, a);
    Check(
        b.Health == before,
        "a weapon that does nothing to this armor leaves the hull alone",
        $"it took {before - b.Health}"
    );
}

// ---- 4. Stations and probes ---------------------------------------------------------------------------------
foreach (float vs in new[] { 0f, 0.25f })
{
    var sim = Boot(c =>
    {
        var row = Enumerable.Repeat(1f, defense.Length).ToArray();
        row[Type("station")] = vs;
        c.Weapons.First(w => w.WeaponId == RailGun).DamageVs = row;
    });
    var a = Spawn(sim, 1, 0, default, RailGun);
    int site = sim.World.Bases.FindIndex(b => b.Team == 1);
    var station = sim.World.Bases[site];
    float before = sim.World.BaseHealth[site];
    Park(a, station.Pos + new Vec3(0f, 0f, -450f), station.SectorId);
    OneShot(sim, a);
    float lost = before - sim.World.BaseHealth[site],
        expected = Weapon(sim, RailGun).Damage * vs;
    Check(
        a.LastFireTick != 0 && Near(lost, expected),
        $"a ×{vs} weapon takes {lost} off a station",
        $"station lost {lost}, expected {expected}"
    );
}
{
    var sim = Boot(c =>
    {
        c.Weapons.First(w => w.WeaponId == GatGun1).DamageVs[Type("probe")] = 0.5f;
        c.Weapons.First(w => w.WeaponId == EwsProbe1).HitPoints = 100f;
    });
    var owner = Spawn(sim, 1, 0, default);
    owner.ProbeAmmo = 1;
    owner.ProbeWeaponId = EwsProbe1;
    owner.HeldInput = new ShipInputState { DropProbe = true };
    sim.Step();
    owner.HeldInput = default;
    Park(owner, new Vec3(90000f, 0f, 0f));
    var probe = sim.Probes[0];
    var a = Spawn(sim, 2, 1, probe.Pos - new Vec3(0f, 0f, 60f));
    float before = probe.Health;
    OneShot(sim, a);
    float expected = Weapon(sim, GatGun1).Damage * 0.5f;
    Check(
        Near(before - probe.Health, expected),
        $"a ×0.5 weapon takes {expected} off a probe",
        $"probe lost {before - probe.Health}, expected {expected}"
    );
}

// ---- 5. Collisions --------------------------------------------------------------------------------------------
{
    float Ram(string type)
    {
        var sim = Boot(c => HullOf(c, Fighter).DefenseType = Type(type));
        var a = Spawn(sim, 1, 0, default);
        var b = Spawn(sim, 2, 1, new Vec3(0f, 0f, 30f));
        a.State.Vel = new Vec3(0f, 0f, 60f);
        float before = b.Health;
        for (int i = 0; i < 30; i++)
            sim.Step();
        return before - b.Health;
    }
    float light = Ram("light"),
        heavy = Ram("heavy");
    Check(
        light > 0f && light == heavy,
        $"ramming does the same to any armor ({light})",
        $"ram: light {light}, heavy {heavy}"
    );

    // Allegiance's rule, worked out for two ships: damage by the square of the speed change, the lighter one worse off.
    var combat = new WorldCombatTuning();
    (float mover, float other, float massRatio) Crash(float speed, byte mover = Fighter, byte team = 1, bool pod = false)
    {
        var sim = Boot();
        sim.EnqueueJoin(1, 0, mover);
        sim.Step();
        var a = sim.Ships.First(s => s.OwnerClientId == 1);
        Park(a, default);
        var b = Spawn(sim, 2, team, new Vec3(0f, 0f, 2000f));
        if (pod)
        {
            b.Health = 0f;
            sim.Step();
            b = sim.Ships.First(s => s.IsPod);
        }
        a.Health = b.Health = 10000f;
        Park(a, default);
        Park(b, new Vec3(0f, 0f, 5.5f + speed / 30f)); // it touches at the end of this one tick, however fast it is
        a.State.Vel = new Vec3(0f, 0f, speed);
        sim.Step();
        return (10000f - a.Health, 10000f - b.Health, b.State.Mass / a.State.Mass);
    }
    var (slow, _, _) = Crash(30f);
    var (fast, fastOther, _) = Crash(60f);
    Check(
        slow > 0f && MathF.Abs(fast / slow - 4f) < 0.15f,
        $"twice the speed is four times the crash ({slow:0.##} -> {fast:0.##})",
        $"crash at 30: {slow}, at 60: {fast}"
    );
    float change = (1f + combat.CollisionElasticity) * 30f;
    Check(
        MathF.Abs((fast + fastOther) / (6f * combat.CollisionDamageScale * change * change) - 1f) < 0.05f,
        "and the two together take Allegiance's amount",
        $"crash at 60 did {fast} and {fastOther}, expected a sum of {6f * combat.CollisionDamageScale * change * change}"
    );
    var (light1, heavy1, ratio) = Crash(60f, mover: 3);
    Check(
        ratio > 1.1f && MathF.Abs(light1 / heavy1 - (2f * ratio * ratio + 1f) / (ratio * ratio + 2f)) < 0.02f,
        $"the lighter ship comes off worse ({light1:0.##} against {heavy1:0.##} from one {ratio:0.##} times as heavy)",
        $"light {light1}, heavy {heavy1}, mass ratio {ratio}"
    );
    Check(
        Crash(60f, team: 0, pod: true) is (0f, 0f, _) && Crash(60f, team: 0).mover > 0f,
        "a friendly escape pod is bumped without harm, a friendly ship is not",
        $"pod {Crash(60f, team: 0, pod: true)}, ship {Crash(60f, team: 0)}"
    );

    // Straight into an asteroid at full speed: what a fighter takes is more than its hull.
    {
        var sim = Boot();
        var ship = Spawn(sim, 1, 0, default);
        var rock = sim.World.Asteroids.First(r => r.Radius > 40f);
        float hull = ship.Health,
            speed = HullOf(sim.Content, Fighter).MaxSpeed,
            strength = combat.RockHitPoints * rock.Radius;
        ship.Health = 10000f;
        Park(ship, rock.Pos - new Vec3(0f, 0f, rock.Radius * 1.5f + 20f), rock.SectorId);
        for (int i = 0; i < 90 && ship.Health == 10000f; i++)
        {
            ship.State.Vel = new Vec3(0f, 0f, speed);
            sim.Step();
        }
        float took = 10000f - ship.Health,
            c = (1f + combat.CollisionElasticity) * speed,
            most = 2f * combat.CollisionDamageScale * c * c;
        most = most * strength / (most + strength);
        Check(
            took > hull && took <= most * 1.02f,
            $"flying into a rock at full speed does {took:0} to a fighter with {hull:0} hull (head-on: {most:0})",
            $"rock took {took}, hull {hull}, at most {most}"
        );
    }
}

// ---- 6. How near a shot must pass ---------------------------------------------------------------------------------
{
    bool Hits(float aside)
    {
        var sim = Boot();
        sim.Content.Weapons.First(w => w.WeaponId == RailGun).SpreadRad = 0f;
        var shooter = Spawn(sim, 1, 0, default, gun: RailGun);
        // The gun sits off the middle: aim at the target's middle from where the shot really leaves.
        var target = Spawn(sim, 2, 1, new Vec3(0f, 0f, 300f));
        target.State.Pos = new Vec3(0f, aside, 300f);
        float before = target.Health = 5000f;
        OneShot(sim, shooter);
        return target.Health < before;
    }
    float reach = 0f;
    while (reach < 20f && Hits(reach))
        reach += 0.25f;
    Check(
        reach is > 2.25f and < 5.5f && !Hits(-20f) && !Hits(20f),
        $"a shot that passes within {CollisionConfig.ShotShipMargin} u of the hull hits ({reach} u off the middle does not)",
        $"reach {reach}"
    );
}

Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;
