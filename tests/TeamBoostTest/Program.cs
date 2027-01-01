// TeamBoostTest - the stat upgrades (developments with `attributes:`) in the real Simulation: researching them,
// and what each team multiplier does to flight, hulls, shots, missiles and sensors. PIGs, miners and shields are
// off, and the ships under test sit in a sector that holds nothing else.

using Allegiance.Factions.Model;
using SimServer.Content;
using SimServer.Sim;
using StellarAllegiance.Shared;
using Development = Allegiance.Factions.Model.Development;

int failures = 0;
void Check(bool cond, string pass, string fail)
{
    Console.WriteLine(cond ? $"PASS: {pass}" : $"FAIL: {fail}");
    if (!cond)
        failures++;
}

string stockPath = Path.Combine(AppContext.BaseDirectory, "content", "core", "core.manifest.yaml");
string worldPath = Path.Combine(AppContext.BaseDirectory, "content", "core", "world.yaml");

const uint EmptySector = 999; // unregistered: no rocks, bases or gates
const byte Supremacy = 2; // base type
const int Commander = 50;

Simulation BootSim(Action<ContentSet>? tune = null, bool fog = false)
{
    var c = ContentLoader.Load(stockPath, worldPath);
    c.Start.BaseTechs.Add("supremacy-1");
    tune?.Invoke(c);
    var world = new World(7, c.World, c.Bases[0].MaxHealth, c.Start, c.Ships, c.Bases);
    var sim = new Simulation(world, c)
    {
        PigsEnabled = false,
        MinersEnabled = false,
        ShieldsEnabled = false,
        FogEnabled = fog,
        VisionSynchronous = fog,
    };
    sim.StartMatch();
    return sim;
}

Simulation.ShipSim Spawn(
    Simulation sim,
    int client,
    byte team = 0,
    byte cls = FlightModel.ClassScout,
    (byte, uint)[]? mounts = null
)
{
    sim.EnqueueJoin(client, team, cls, [], 0, mounts, null);
    sim.Step();
    var s = sim.Ships.First(x => x.OwnerClientId == client);
    Park(s, new Vec3(0f, 0f, 400f * client));
    return s;
}

void Park(Simulation.ShipSim s, Vec3 pos)
{
    s.SectorId = EmptySector;
    s.State.Pos = pos;
    s.State.Vel = default;
    s.State.Rot = Quat.Identity;
    s.State.AngVel = default;
}

// Give a team multipliers on top of its faction's, without researching anything.
void Boost(Simulation sim, byte team, params (GameAttribute attr, float mult)[] boosts)
{
    var attrs = sim.World.TeamAttributes(team).ToArray();
    foreach (var (attr, mult) in boosts)
        attrs[(int)attr] *= mult;
    sim.World.SetTeamAttributes(team, attrs);
}

ushort Dev(Simulation sim, string id) => (ushort)sim.Content.Developments.ToList().FindIndex(d => d.Id == id);

// Research a development for team 0 to the end. False = the server refused it.
bool Research(Simulation sim, string id, ulong baseId)
{
    ushort dev = Dev(sim, id);
    sim.World.TeamStates[0].Credits = 100_000;
    sim.EnqueueResearchOp(Commander, 0, Simulation.ResearchOpStart, baseId, dev);
    sim.Step();
    if (!sim.World.ResearchByBase.Any(r => r.Active.Exists(a => a.DevIndex == dev)))
        return false;
    int ticks = sim.Content.Developments[dev].BuildTimeSeconds * (int)Simulation.TickHz + 2;
    for (int i = 0; i < ticks; i++)
        sim.Step();
    return sim.World.TeamStates[0].CompletedDevs.Contains(dev);
}

ulong SupremacyBase(Simulation sim)
{
    var home = sim.World.Bases.First(b => b.Team == 0);
    return sim.World.CreateBase(0, Supremacy, home.SectorId, home.Pos + new Vec3(0f, 2000f, 0f));
}

bool Near(float a, float b, float tolerance = 1e-3f) => MathF.Abs(a - b) <= tolerance * MathF.Max(1f, MathF.Abs(b));

// ---- 1. Research: a finished upgrade counts once, tiers stack, and what is in play is brought up to it. ----
{
    // Station hull has no upgrade yet (#140), so give the ship hull one a station half to test with.
    var sim = BootSim(c =>
    {
        c.Catalog.Developments.First(d => d.Id == "dev-ship-hull-1").Attributes[GameAttribute.MaxArmorStation] = 1.1;
        foreach (var b in c.Bases)
            b.HullRegen = 0f; // the quarter-dead station must stay so while the research runs
    });
    var ts = sim.World.TeamStates[0];
    ulong lab = SupremacyBase(sim);
    int home = sim.World.Bases.FindIndex(b => b.Team == 0);
    var healthy = Spawn(sim, 1);
    var hurt = Spawn(sim, 2);
    var enemy = Spawn(sim, 3, team: 1);
    float hull = healthy.Health;
    hurt.Health = hull / 2f;
    float station = sim.World.BaseHealth[home];
    sim.World.BaseHealth[home] = station / 4f;

    Check(Research(sim, "dev-ship-hull-1", lab), "Ship Hull 1 researches at a Supremacy", "Ship Hull 1 never finished");
    Check(
        Near(healthy.Health, hull * 1.1f) && Near(hurt.Health, hull * 0.55f) && Near(enemy.Health, hull),
        "ship hull +10%: an undamaged ship in flight stays undamaged, a half-dead one half dead, the enemy's is untouched",
        $"hulls {healthy.Health}, {hurt.Health}, enemy {enemy.Health} (was {hull})"
    );
    Check(
        Near(sim.World.BaseHealth[home], station * 1.1f / 4f),
        "station hull +10%: a station at a quarter of its hull stays there",
        $"station hull {sim.World.BaseHealth[home]} (was {station / 4f})"
    );

    int credits = ts.Credits = 100_000;
    sim.EnqueueResearchOp(Commander, 0, Simulation.ResearchOpStart, lab, Dev(sim, "dev-ship-hull-1"));
    sim.Step();
    Check(
        ts.Credits >= credits && sim.Events.ResearchNotices.Exists(n => n.Text.Contains("already researched")),
        "a finished upgrade can't be bought again",
        $"second purchase went through (credits {ts.Credits})"
    );

    Check(!Research(sim, "dev-ship-hull-2", lab), "Ship Hull 2 waits for the Adv Supremacy", "Ship Hull 2 opened early");
    ts.OwnedTechs.Add("supremacy-adv");
    int techs = ts.OwnedTechs.Count;
    Check(
        Research(sim, "dev-ship-hull-2", lab) && ts.OwnedTechs.Count == techs && Near(healthy.Health, hull * 1.21f),
        "Ship Hull 2 grants no tech, yet counts as finished and stacks to +21%",
        $"tier 2: hull {healthy.Health} of {hull}, techs {techs} -> {ts.OwnedTechs.Count}"
    );
    Check(!Research(sim, "dev-ship-hull-2", lab), "nor can a finished tier 2 that granted nothing", "tier 2 was sold twice");
    Check(
        Near(Spawn(sim, 4).Health, hull * 1.21f),
        "a ship launched afterwards starts with the stronger hull",
        "a new ship launched with the old hull"
    );

    sim.ReturnToLobby();
    sim.StartMatch();
    Check(
        ts.CompletedDevs.Count == 0 && sim.World.TeamAttr(0, (int)GameAttribute.MaxArmorShip) == 1f,
        "a new match starts without the last one's upgrades",
        $"{ts.CompletedDevs.Count} upgrades survived the match"
    );
}

// ---- 1b. The Tactical researches five upgrades of its own, two tiers each. ----
{
    var sim = BootSim(c => c.Start.BaseTechs.Add("tactical-1"));
    var home = sim.World.Bases.First(b => b.Team == 0);
    byte tactical = (byte)sim.Content.StationCatalog.Single(x => x.Id == "tactical").BaseTypeId;
    ulong lab = sim.World.CreateBase(0, tactical, home.SectorId, home.Pos + new Vec3(0f, 2000f, 0f));
    var ship = Spawn(sim, 1);
    float speed = ship.Stats.MaxSpeed;
    var upgrades = new (string Id, GameAttribute Attr, float Tier)[]
    {
        ("ew-range", GameAttribute.EnergyLifespan, 1.1f),
        ("missile-track", GameAttribute.MissileTurnRate, 1.2f),
        ("ship-agility", GameAttribute.TurnRate, 1.1f),
        ("ship-energy", GameAttribute.MaxEnergy, 1.1f),
        ("ship-speed", GameAttribute.MaxSpeed, 1.1f),
    };
    var before = upgrades.Select(u => sim.World.TeamAttr(0, (int)u.Attr)).ToArray(); // the faction's own
    bool one = upgrades.All(u => Research(sim, $"dev-{u.Id}-1", lab));
    bool early = Research(sim, "dev-ship-speed-2", lab);
    sim.World.TeamStates[0].OwnedTechs.Add("tactical-adv");
    bool two = upgrades.All(u => Research(sim, $"dev-{u.Id}-2", lab));
    var got = upgrades.Select((u, i) => sim.World.TeamAttr(0, (int)u.Attr) / before[i]).ToArray();
    Check(
        one && !early && two && upgrades.Zip(got).All(x => Near(x.Second, x.First.Tier * x.First.Tier)),
        "a Tactical researches its five upgrades, the second tiers once it is Adv, and both tiers stack",
        $"Tactical upgrades: tier 1 {one}, tier 2 before Adv {early}, tier 2 {two}, factors [{string.Join(", ", got)}]"
    );
    Check(
        Near(ship.Stats.MaxSpeed, speed * 1.21f),
        "a ship in flight gets the higher top speed at once",
        $"top speed {speed} -> {ship.Stats.MaxSpeed}"
    );
}

// ---- 2. Flight: speed, thrust and turning, on a ship already in the air. ----
{
    var sim = BootSim(c =>
    {
        var attrs = c.Catalog.Developments.First(d => d.Id == "dev-ship-hull-1").Attributes;
        attrs[GameAttribute.MaxSpeed] = 1.05;
        attrs[GameAttribute.Thrust] = 1.1;
        attrs[GameAttribute.TurnRate] = 1.1;
        attrs[GameAttribute.TurnTorque] = 1.21;
    });
    ulong lab = SupremacyBase(sim);
    var s = Spawn(sim, 1);
    var before = s.Stats;

    // Turn rate at full stick, then top speed flying straight.
    (float speed, float turn) Fly()
    {
        Park(s, default);
        for (int i = 0; i < 300; i++)
        {
            s.HeldInput = new ShipInputState { Thrust = 1f, Yaw = 1f };
            sim.Step();
        }
        float turn = s.State.AngVel.Length();
        for (int i = 0; i < 1800; i++) // drag only closes on top speed slowly
        {
            s.HeldInput = new ShipInputState { Thrust = 1f };
            sim.Step();
        }
        return (s.State.Vel.Length(), turn);
    }
    var slow = Fly();
    Research(sim, "dev-ship-hull-1", lab);
    var fast = Fly();
    Check(
        Near(fast.speed / slow.speed, 1.05f, 0.01f) && Near(fast.turn / slow.turn, 1.1f, 0.01f),
        "a ship in flight picks up +5% top speed and +10% turn rate when the research lands",
        $"speed {slow.speed} -> {fast.speed}, turn {slow.turn} -> {fast.turn}"
    );
    Check(
        Near(s.Stats.Thrust / before.Thrust, 1.1f)
            && Near(s.Stats.AbThrust, before.AbThrust * 1.1f)
            && Near(s.Stats.TorqueYawRad / before.TorqueYawRad, 1.21f)
            && Near(s.Stats.TorqueRollRad / before.TorqueRollRad, 1.21f),
        "engine and afterburner thrust gain 10%, turning torque 21%",
        $"thrust {before.Thrust} -> {s.Stats.Thrust}, torque {before.TorqueYawRad} -> {s.Stats.TorqueYawRad}"
    );
}

// ---- 3. Guns: ammo guns gain range from AmmoSpeed, energy guns from EnergyLifespan, neither from the other. ----
{
    static HardpointDef Mount(ContentSet c) =>
        c.Ships.First(s => s.ClassId == FlightModel.ClassScout).Hardpoints.First(h => h.Kind == HardpointKind.Weapon);

    // The furthest a parked target is hit from, u, for team 0 firing `weapon` with these boosts.
    float Reach(uint weapon, params (GameAttribute, float)[] boosts)
    {
        var sim = BootSim(c =>
        {
            var w = c.Weapons.First(w => w.WeaponId == weapon);
            w.SpreadRad = 0f; // straight down the axis, so range is all that is measured
            w.RequiredTechIdx = []; // and nothing to research first
            Mount(c).WeaponId = weapon; // whatever the hangar would allow
        });
        sim.EnergyEnabled = sim.AmmoEnabled = false; // the pools are AmmoEnergyTest's
        Boost(sim, 0, boosts);
        var gun = Spawn(sim, 1);
        var target = Spawn(sim, 2, team: 1);
        var hp = Mount(sim.Content);

        bool Hits(float range)
        {
            Park(gun, default);
            Park(target, new Vec3(hp.OffX, hp.OffY, hp.OffZ + range));
            target.Health = 1000f;
            for (int i = 0; i < 150; i++)
            {
                gun.HeldInput = new ShipInputState { Firing = i < 30 };
                sim.Step();
                gun.State.Vel = default;
                target.State.Vel = default;
            }
            return target.Health < 1000f;
        }
        float near = 50f,
            far = 3000f;
        while (far - near > 1f)
        {
            float mid = (near + far) / 2f;
            if (Hits(mid))
                near = mid;
            else
                far = mid;
        }
        return near;
    }

    var speed = (GameAttribute.AmmoSpeed, 1.1f);
    var life = (GameAttribute.EnergyLifespan, 1.1f);
    const uint Gat = 0,
        Rail = 33;
    float gat = Reach(Gat),
        gatFast = Reach(Gat, speed),
        gatLong = Reach(Gat, life);
    Check(
        gatFast / gat is > 1.08f and < 1.12f && Near(gatLong, gat, 0.005f),
        $"the Gat Gun (ammo) reaches 10% further with projectile range ({gat:0} -> {gatFast:0} u) and gains nothing from energy range",
        $"gat reach {gat}, projectile {gatFast}, energy {gatLong}"
    );
    float rail = Reach(Rail),
        railFast = Reach(Rail, speed),
        railLong = Reach(Rail, life);
    Check(
        railLong / rail is > 1.08f and < 1.12f && Near(railFast, rail, 0.005f),
        $"the Rail Gun (energy beam) reaches 10% further with energy range ({rail:0} -> {railLong:0} u) and gains nothing from projectile range",
        $"rail reach {rail}, energy {railLong}, projectile {railFast}"
    );

    var stock = ContentLoader.Load(stockPath, worldPath);
    Check(
        stock.Weapons.All(w => ReferenceEquals(w.Boosted(1f, 1f), w))
            && stock.Weapons.Where(w => !w.Kind.IsGun() && !w.IsArmedProbe()).All(w => ReferenceEquals(w.Boosted(2f, 2f), w))
            && stock
                .Weapons.Where(w => w.IsArmedProbe())
                .All(w => w.Boosted(2f, 1f).ProjectileSpeed == w.ProjectileSpeed * 2f),
        "missiles, mines, decoys and unarmed probes are never stretched, a tower's gun is, and an unboosted gun is the authored one",
        "a def was copied that should not have been"
    );
}

// ---- 4. Missiles turn harder. ----
{
    // The most a seeker turns its nose in one tick toward a target that has jumped out to the side, rad.
    float Bend(float mult)
    {
        var sim = BootSim();
        Boost(sim, 0, (GameAttribute.MissileTurnRate, mult));
        var s = Spawn(sim, 1, mounts: [(1, 3u)]); // a seeker rack on the scout's spare mount
        var target = Spawn(sim, 2, team: 1);
        Park(s, default);
        Park(target, new Vec3(0f, 0f, 600f));
        for (int i = 0; i < 300 && sim.Missiles.Count == 0; i++)
        {
            s.HeldInput = new ShipInputState { LockTargetId = target.ShipId, Firing2 = s.Locked };
            sim.Step();
        }
        if (sim.Missiles.Count == 0)
            return 0f;
        Park(target, new Vec3(2000f, 0f, 0f));
        var m = sim.Missiles[0];
        while (m.CoastLeft > 0f) // it doesn't steer yet
            sim.Step();
        Vec3 was = m.Nose;
        sim.Step();
        float cos = Dot(was, m.Nose);
        return MathF.Acos(Math.Clamp(cos, -1f, 1f));
    }
    float stock = Bend(1f),
        boosted = Bend(1.5f);
    Check(
        stock > 0f && Near(boosted / stock, 1.5f, 0.02f),
        "missile tracking +50% turns a seeker 50% harder",
        $"turn per tick {stock} -> {boosted} rad"
    );
}

static float Dot(Vec3 a, Vec3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

// ---- 5. Sensors see further: what the sweep finds, and the point test other systems ask between sweeps. ----
{
    // How far off team 0's scout sees an enemy fighter, and a bare point, ahead of it or behind it, u.
    (float ship, float point) Sight(float mult, float side)
    {
        var sim = BootSim(fog: true);
        Boost(sim, 0, (GameAttribute.ScanRange, mult));
        var eye = Spawn(sim, 1);
        var enemy = Spawn(sim, 2, team: 1, cls: FlightModel.ClassFighter);

        float Furthest(Func<Vec3, bool> seen)
        {
            float near = 1f,
                far = 20000f;
            while (far - near > 2f)
            {
                float mid = (near + far) / 2f;
                if (seen(new Vec3(0f, 0f, mid * side)))
                    near = mid;
                else
                    far = mid;
            }
            return near;
        }
        bool SeesShip(Vec3 at)
        {
            // Two sweeps: one to forget where the enemy was, one to look at where it is.
            for (int i = 0; i < 2 * (int)Simulation.TickHz; i++)
            {
                Park(eye, default);
                Park(enemy, at);
                sim.Step();
            }
            return sim.VisionFor(0)!.VisibleEnemyShips.Contains(enemy.ShipId);
        }
        float ship = Furthest(SeesShip);
        Park(eye, default);
        return (ship, Furthest(at => sim.IsPointVisibleToTeam(0, EmptySector, at)));
    }
    foreach (var (side, name) in new[] { (1f, "ahead"), (-1f, "behind") })
    {
        var stock = Sight(1f, side);
        var boosted = Sight(1.1f, side);
        Check(
            Near(boosted.ship / stock.ship, 1.1f, 0.02f) && Near(boosted.point / stock.point, 1.1f, 0.02f),
            $"sensors +10% see a fighter {name} from {boosted.ship:0} u instead of {stock.ship:0}",
            $"{name}: ship {stock.ship} -> {boosted.ship}, point {stock.point} -> {boosted.point}"
        );
    }
}

// ---- 6. Signature DIVIDES how far off a team is seen, whatever it owns: above 1 = harder to see. ----
{
    // How close team 0's scout must come, u, to see a fighter, station, probe and minefield of team 1.
    float[] SeenFrom(float? signature)
    {
        var sim = BootSim(fog: true);
        if (signature is { } sig)
        {
            var attrs = sim.World.TeamAttributes(1).ToArray();
            attrs[(int)GameAttribute.Signature] = sig;
            sim.World.SetTeamAttributes(1, attrs);
        }
        var eye = Spawn(sim, 1);
        var enemy = Spawn(sim, 2, team: 1, cls: FlightModel.ClassFighter);
        (enemy.ProbeAmmo, enemy.ProbeWeaponId) = (1, sim.Content.Weapons.First(w => w.ProbeSightRadius > 0f).WeaponId);
        (enemy.MineAmmo, enemy.MineWeaponId) = (1, sim.Content.Weapons.First(w => w.MineCloudCount > 0).WeaponId);
        Park(enemy, default);
        enemy.HeldInput = new ShipInputState { DropProbe = true, DropMine = true };
        for (int i = 0; i < 200 && (sim.Probes.Count == 0 || sim.Minefields.Count == 0); i++)
            sim.Step();
        enemy.HeldInput = default;
        var (probe, mines) = (sim.Probes[0], sim.Minefields[0]);
        probe.ExpireAtTick = mines.ExpireAtTick = uint.MaxValue; // looking takes longer than they last
        // Far enough apart that the scout only ever looks at one of them.
        Vec3 station = new(200000f, 0f, 0f),
            fighter = new(-200000f, 0f, 0f);
        ulong stationId = sim.World.CreateBase(1, 0, EmptySector, station);
        while (sim.Tick <= mines.ArmAtTick)
            sim.Step();
        var seen = sim.VisionFor(0)!;

        WeaponDef Weapon(uint id) => sim.Content.Weapons.First(w => w.WeaponId == id);

        // How far the signature alone carries: from behind a ship sees a quarter as far, both radii included.
        float From(Vec3 at, float radius, Func<bool> sees)
        {
            float near = 50f,
                far = 20000f;
            while (far - near > 0.5f)
            {
                float mid = (near + far) / 2f;
                for (int i = 0; i < 2 * (int)Simulation.TickHz; i++)
                {
                    Park(eye, at + new Vec3(0f, 0f, mid)); // looking away, where it sees least
                    Park(enemy, fighter);
                    seen.DiscoveredBases.Remove(stationId);
                    sim.Step();
                }
                // A found station stays on the map, so look for it on the sweep itself.
                bool found = sees();
                for (int i = 0; i < (int)Simulation.TickHz && !found; i++)
                {
                    sim.Step();
                    found = sees();
                }
                if (found)
                    near = mid;
                else
                    far = mid;
            }
            return near * 4f - World.ShipRadius - radius;
        }
        return
        [
            From(fighter, World.ShipRadius, () => seen.VisibleEnemyShips.Contains(enemy.ShipId)),
            From(station, sim.World.BaseRadiusOf(0), () => seen.DiscoveredBases.Contains(stationId)),
            From(probe.Pos, Weapon(probe.WeaponId).HitRadius, () => seen.VisibleEnemyProbes.Contains(probe.ProbeId)),
            From(mines.Center, Weapon(mines.WeaponId).MineCloudRadius, () => seen.VisibleEnemyMines.Contains(mines.FieldId)),
        ];
    }
    var neutral = SeenFrom(1f);
    var quiet = SeenFrom(1.1f);
    var iron = SeenFrom(null);
    foreach (var (i, name) in new[] { "fighter", "station", "probe", "minefield" }.Index())
        Check(
            Near(quiet[i] / neutral[i], 1f / 1.1f, 0.02f) && Near(iron[i] / neutral[i], 1f / 0.85f, 0.02f),
            $"a {name}'s signature carries {neutral[i]:0} u, {quiet[i]:0} with signature +10%, {iron[i]:0} for Iron (0.85)",
            $"{name}: neutral {neutral[i]}, +10% {quiet[i]}, Iron {iron[i]}"
        );
}

// ---- Station shield and repair attributes ------------------------------------------------------------------------
{
    var sim = BootSim(c =>
    {
        var attributes = c.Catalog.Developments.First(d => d.Id == "dev-ship-hull-1").Attributes;
        attributes[GameAttribute.MaxShieldStation] = 1.2;
        attributes[GameAttribute.ArmorRegenerationStation] = 2;
        attributes[GameAttribute.ShieldRegenerationStation] = 3;
    });
    ulong lab = SupremacyBase(sim);
    int home = sim.World.Bases.FindIndex(b => b.Team == 0);
    int theirs = sim.World.Bases.FindIndex(b => b.Team == 1);
    float full = sim.World.BaseShield[home];
    Check(
        full > 0f && Near(full, sim.World.BaseMaxShieldOf(sim.World.Bases[home].BaseTypeId, 0)),
        $"a station starts the match with its full shield ({full})",
        $"start shield {full}"
    );
    sim.ShieldsEnabled = true;
    Check(Research(sim, "dev-ship-hull-1", lab), "the station upgrade researches", "the station upgrade never finished");
    Check(
        Near(sim.World.BaseShield[home], full * 1.2f) && Near(sim.World.BaseShield[theirs], full),
        "max-shield-station +20%: a full station shield stays full, the enemy's is untouched",
        $"shields {sim.World.BaseShield[home]}, {sim.World.BaseShield[theirs]} (was {full})"
    );

    // One second of mending, hull first and then shield.
    var def = sim.Content.Bases.First(b => b.BaseTypeId == sim.World.Bases[home].BaseTypeId);
    float Mended(List<float> pool)
    {
        float before = pool[home];
        for (int i = 0; i < Simulation.TickHz; i++)
            sim.Step();
        return pool[home] - before;
    }
    sim.World.BaseHealth[home] /= 2f;
    float hull = Mended(sim.World.BaseHealth);
    Check(
        Near(hull, def.HullRegen * 2f, 0.01f),
        "armor-regeneration-station ×2 doubles repair",
        $"mended {hull} in a second"
    );
    sim.World.BaseHealth[home] = sim.World.BaseMaxHealthOf(def.BaseTypeId, 0);
    sim.World.BaseShield[home] = 0f;
    float shield = Mended(sim.World.BaseShield);
    Check(
        Near(shield, def.ShieldRegen * 3f, 0.01f),
        "shield-regeneration-station ×3 triples the recharge",
        $"recharged {shield} in a second"
    );
}

// ---- Station Defense 1 and 2, as authored: hull, shield and both repairs, 10% each, at the Expansion ----------------
{
    var sim = BootSim(c =>
    {
        c.Start.BaseTechs.Add("expansion-1");
        c.Start.BaseTechs.Add("expansion-adv");
    });
    byte expansion = (byte)sim.Content.StationCatalog.First(s => s.Id == "expansion").BaseTypeId;
    var at = sim.World.Bases.First(b => b.Team == 0);
    ulong lab = sim.World.CreateBase(0, expansion, at.SectorId, at.Pos + new Vec3(0f, 2000f, 0f));
    float hull = sim.World.BaseMaxHealthOf(expansion, 0),
        shield = sim.World.BaseMaxShieldOf(expansion, 0);
    float[] repairs = Repairs();
    float boost = 1f;
    foreach (string id in new[] { "dev-station-defense-1", "dev-station-defense-2" })
    {
        boost *= 1.1f;
        Check(Research(sim, id, lab), $"{id} researches at an Expansion", $"{id} never finished");
        float[] now = Repairs();
        Check(
            Near(sim.World.BaseMaxHealthOf(expansion, 0), hull * boost)
                && Near(sim.World.BaseMaxShieldOf(expansion, 0), shield * boost)
                && Near(now[0], repairs[0] * boost)
                && Near(now[1], repairs[1] * boost),
            $"{id}: station hull, shield and both repairs are at x{boost:0.00}",
            $"hull {hull} -> {sim.World.BaseMaxHealthOf(expansion, 0)}, shield {shield} -> {sim.World.BaseMaxShieldOf(expansion, 0)}, repair {repairs[0]}/{repairs[1]} -> {now[0]}/{now[1]}"
        );
    }

    float[] Repairs() =>
        [
            sim.World.TeamAttributes(0)[(int)GameAttribute.ArmorRegenerationStation],
            sim.World.TeamAttributes(0)[(int)GameAttribute.ShieldRegenerationStation],
        ];
}

Console.WriteLine(failures == 0 ? "\nAll team boost tests passed." : $"\n{failures} team boost test(s) FAILED.");
return failures == 0 ? 0 : 1;
