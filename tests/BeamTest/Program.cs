// Beam guns (tests/BeamTest). Console PASS/FAIL in the repo's test idiom: exits non-zero on any failure.
//
// Boots the real Simulation from the stock content with a Rail Gun on a Fighter and checks what makes a beam a
// beam: it lands on the next tick at any distance, goes straight whatever the shooter's or the target's speed,
// stops at the first thing in its way, loses power past beam-full-range and ends at beam-range.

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

string stockPath = Path.Combine(AppContext.BaseDirectory, "content", "core", "core.manifest.yaml");
string worldPath = Path.Combine(AppContext.BaseDirectory, "content", "core", "world.yaml");
const uint EmptySector = 999; // unregistered sector: boundless, rock-free
const uint GatGun1 = 0;

(Simulation Sim, WeaponDef Rail) Boot()
{
    var content = ContentLoader.Load(stockPath, worldPath);
    content.Start.BaseTechs.Add("supremacy-1"); // the Enh Fighter
    content.Start.BaseTechs.Add("shipyard-1"); // the Rail Gun
    foreach (var h in content.Ships.SelectMany(s => s.Hardpoints))
        h.AcceptMask = 0; // the fighter stands in for the Devastator, whose bow mount is the only one that takes it
    var sim = new Simulation(
        new World(7, content.World, content.Bases[0].MaxHealth, content.Start, content.Ships),
        content,
        rngSeed: 7
    )
    {
        PigsEnabled = false,
        MinersEnabled = false,
        FogEnabled = false,
        ShieldsEnabled = false,
        AttributesEnabled = false,
    };
    sim.StartMatch();
    foreach (var ts in sim.World.TeamStates.Values)
        ts.Credits += 100000;
    return (sim, sim.Content.Weapons.Single(w => w.Kind == WeaponKind.Beam));
}

Simulation.ShipSim Spawn(Simulation sim, int cid, byte team, Vec3 pos, uint gun = HardpointDef.NoWeapon)
{
    sim.EnqueueJoin(
        cid,
        team,
        FlightModel.ClassFighter,
        Array.Empty<(uint, byte)>(),
        0,
        new (byte, uint)[] { (0, HardpointDef.NoWeapon), (1, HardpointDef.NoWeapon), (3, gun) } // centre gun only
    );
    sim.Step();
    var s = sim.Ships.First(x => x.OwnerClientId == cid && !x.IsPod);
    s.SectorId = EmptySector;
    s.State.Pos = pos;
    s.State.Vel = default;
    s.State.AngVel = default;
    s.State.Rot = Quat.Identity;
    s.Health = 100000f; // so nothing dies mid-measurement
    return s;
}

// Fires one shot from the origin along +Z and returns the ticks until `target` lost health (-1 = never).
int TicksToHit(Simulation sim, Simulation.ShipSim shooter, Simulation.ShipSim target)
{
    float before = target.Health;
    uint fired = 0;
    for (int i = 0; i < 60; i++)
    {
        shooter.HeldInput = new ShipInputState { Firing = fired == 0 };
        sim.Step();
        if (fired == 0 && shooter.LastFireTick != 0)
            fired = shooter.LastFireTick;
        if (target.Health < before)
            return (int)(sim.Tick - fired);
    }
    return -1;
}

// Shooter at the origin, enemy on the gun's line `away` u ahead. The centre gun sits a little off the hull centre,
// so the target is put on the line of the muzzle itself.
(Simulation, Simulation.ShipSim Shooter, Simulation.ShipSim Target, WeaponDef Rail) Duel(float away, uint? gun = null)
{
    var (sim, rail) = Boot();
    var a = Spawn(sim, 1, 0, default, gun ?? rail.WeaponId);
    var hp = sim
        .Content.Ships.First(d => d.ClassId == FlightModel.ClassFighter)
        .Hardpoints.First(h => h.Kind == HardpointKind.Weapon && h.Index == 3);
    var b = Spawn(sim, 2, 1, new Vec3(hp.OffX, hp.OffY, away));
    a.State.Pos = default;
    a.State.Vel = default;
    return (sim, a, b, rail);
}

// ---- 1. Instant, and weaker past its full range ------------------------------------------------------------
{
    var (sim, a, b, _) = Duel(900f);
    int ticks = TicksToHit(sim, a, b);
    Check(ticks == 1, "a beam lands on the tick after it is fired, 900 u away", $"beam took {ticks} ticks to land");
}
foreach (float away in new[] { 550f, 800f, 950f })
{
    var (sim, a, b, rail) = Duel(away);
    float before = b.Health;
    TicksToHit(sim, a, b);
    for (int i = 0; i < 10; i++)
        sim.Step();
    // The beam meets the hull a few units short of its centre and starts a few ahead of the shooter's.
    float power = (before - b.Health) / rail.Damage,
        slack = 10f / (rail.BeamRange - rail.BeamFullRange),
        expected = Math.Clamp((rail.BeamRange - away) / (rail.BeamRange - rail.BeamFullRange), 0f, 1f);
    Check(
        MathF.Abs(power - expected) <= slack,
        $"one shot at {away} u deals {power:P0} of its damage, once (full to {rail.BeamFullRange}, none at {rail.BeamRange})",
        $"damage at {away} u wrong ({power:P1}, expected about {expected:P1})"
    );
}

// ---- 2. No strafe: neither ship's speed moves the shot ------------------------------------------------
foreach (bool shooterMoves in new[] { true, false })
{
    string who = shooterMoves ? "shooter" : "target";
    var (sim, a, b, _) = Duel(900f);
    (shooterMoves ? a : b).State.Vel = new Vec3(60f, 0f, 0f);
    int ticks = TicksToHit(sim, a, b);
    Check(ticks == 1, $"a {who} sliding sideways at 60 u/s does not bend the beam", $"sliding {who}: {ticks} ticks");
}
{
    // The control: the same slide carries a Gat bolt well past a target 150 u ahead.
    var (sim, a, b, _) = Duel(150f, GatGun1);
    a.State.Vel = new Vec3(60f, 0f, 0f);
    int ticks = TicksToHit(sim, a, b);
    Check(ticks == -1, "the same slide does carry a Gat bolt off its target", $"the Gat bolt hit after {ticks} ticks");
}

// ---- 3. Range, and the first thing in the way ----------------------------------------------------------
{
    var (sim, a, b, rail) = Duel(1050f);
    int ticks = TicksToHit(sim, a, b);
    Check(ticks == -1, $"a target past beam-range ({rail.BeamRange} u) is out of reach", $"hit at 1050 u after {ticks}");
}
{
    var (sim, a, far, _) = Duel(900f);
    var near = Spawn(sim, 3, 1, new Vec3(far.State.Pos.X, far.State.Pos.Y, 400f));
    var friend = Spawn(sim, 4, 0, new Vec3(far.State.Pos.X, far.State.Pos.Y, 200f));
    float farHealth = far.Health,
        friendHealth = friend.Health;
    int ticks = TicksToHit(sim, a, near);
    Check(
        ticks == 1 && far.Health == farHealth && friend.Health == friendHealth,
        "it passes a friend, hits the nearest enemy and stops there",
        $"wrong ship hit (near after {ticks}, far {farHealth - far.Health}, friend {friendHealth - friend.Health})"
    );
}

// ---- 4. Through a ship it kills --------------------------------------------------------------------------
{
    // Shield and hull together one point less than a shot does: one is just enough. The next ship survives and stops it.
    var (sim, a, last, rail) = Duel(900f);
    var weak = Spawn(sim, 3, 1, new Vec3(last.State.Pos.X, last.State.Pos.Y, 300f));
    var tough = Spawn(sim, 4, 1, new Vec3(last.State.Pos.X, last.State.Pos.Y, 600f));
    sim.ShieldsEnabled = true;
    weak.Shield = rail.Damage / 2f;
    tough.Shield = last.Shield = 0f;
    weak.Health = rail.Damage / 2f - 1f;
    float toughHealth = tough.Health,
        lastHealth = last.Health;
    int ticks = TicksToHit(sim, a, tough);
    Check(
        ticks == 1
            && !sim.Ships.Any(s => s.ShipId == weak.ShipId && !s.IsPod && s.Alive)
            && MathF.Abs(toughHealth - tough.Health - rail.Damage) < 0.05f
            && last.Health == lastHealth,
        "a beam goes on through the ship it kills, undiminished, and stops at the one that survives",
        $"pierce wrong (next ship after {ticks}, weak {weak.Health}, took {toughHealth - tough.Health}, last {lastHealth - last.Health})"
    );
}
foreach (bool own in new[] { true, false })
{
    // Stations live in a real sector: fire at an enemy on the far side of one.
    string whose = own ? "own" : "enemy";
    var (sim, a, b, rail) = Duel(900f);
    int site = Enumerable.Range(0, sim.World.Bases.Count).First(i => (sim.World.Bases[i].Team == 0) == own);
    var station = sim.World.Bases[site];
    sim.Content.Bases.First(x => x.BaseTypeId == station.BaseTypeId).HullRegen = 0f;
    float health = sim.World.BaseHealth[site];
    Vec3 line = b.State.Pos;
    a.SectorId = b.SectorId = station.SectorId;
    a.State.Pos = station.Pos + new Vec3(0f, 0f, -450f);
    b.State.Pos = station.Pos + new Vec3(line.X, line.Y, 450f);
    int ticks = TicksToHit(sim, a, b);
    float lost = own ? 0f : rail.Damage; // it stands within the beam's full range
    Check(
        ticks == -1 && a.LastFireTick != 0 && MathF.Abs(health - sim.World.BaseHealth[site] - lost) < 0.05f,
        $"the {whose} station stops the beam and loses {lost} hull",
        $"{whose} station: target hit after {ticks}, station lost {health - sim.World.BaseHealth[site]}"
    );
}

Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;
