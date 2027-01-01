// AlertTest: what a side is told wherever its pilots are (server/Sim/AlertWatch.cs). Each alert comes once, comes
// again only after a quiet spell, and never gives away what the side's radar can't see.

using SimServer.Content;
using SimServer.Sim;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;

int failures = 0;
void Check(bool cond, string pass, string fail)
{
    Console.WriteLine(cond ? $"PASS: {pass}" : $"FAIL: {fail}");
    if (!cond)
        failures++;
}

string core = Path.Combine(AppContext.BaseDirectory, "content", "core");
const byte Outpost = 1,
    Scout = FlightModel.ClassScout,
    Bomber = FlightModel.ClassBomber;

// ---- a miner under fire ----
{
    var (sim, heard) = Boot(miners: true);
    Simulation.ShipSim? miner = null;
    for (int i = 0; i < 300 && miner is null; i++)
    {
        Step(sim, heard);
        miner = sim.Ships.FirstOrDefault(s => s.IsMiner && s.Team == 0);
    }
    var raider = Fly(sim, 2, 1, Scout);
    Step(sim, heard, 60);
    Check(!heard.Any(a => a.Alert.Kind == AlertKind.MinerAttacked), "a miner at work is no news", Last(heard));

    void Shoot(float seconds)
    {
        for (int i = 0; i < seconds * Simulation.TickHz; i++)
        {
            miner!.Health = 1000f;
            Place(miner, miner.SectorId, new Vec3(0f, 900f, 0f));
            Place(raider, miner.SectorId, new Vec3(0f, 900f, -150f));
            raider.Health = 1000f;
            raider.HeldInput = new ShipInputState { Firing = true };
            Step(sim, heard);
        }
        raider.HeldInput = default;
    }
    Shoot(5f);
    var hits = heard.Where(a => a.Alert.Kind == AlertKind.MinerAttacked).ToList();
    Check(
        hits.Count == 1
            && hits[0].Team == 0
            && hits[0].Alert.TargetKind == PilotOrderMessage.KindShip
            && hits[0].Alert.TargetId == miner!.ShipId
            && hits[0].Alert.Sector == miner.SectorId,
        "a miner under fire is told once, to its own side, with its place",
        $"{hits.Count} alerts"
    );
    Check(
        hits.Count == 1 && hits[0].Alert.About == AlertMessage.NoBase,
        "a miner builds nothing",
        $"about {hits[0].Alert.About}"
    );
    Check(hits.Count == 1 && hits[0].Chat && hits[0].Alert.Text.Contains("Miner"), "the chat says so too", Last(heard));

    // Parked far apart through the quiet spell.
    for (int i = 0; i < AlertWatch.QuietTicks + 30; i++)
    {
        Place(raider, raider.SectorId, new Vec3(0f, -900f, -900f));
        Step(sim, heard);
    }
    Shoot(5f);
    Check(
        heard.Count(a => a.Alert.Kind == AlertKind.MinerAttacked) == 2,
        "it is news again after 30 quiet seconds",
        $"{heard.Count(a => a.Alert.Kind == AlertKind.MinerAttacked)} alerts"
    );

    // Our own ship hitting it is no attack.
    heard.Clear();
    for (int i = 0; i < AlertWatch.QuietTicks + 30; i++)
        Step(sim, heard);
    raider.Team = 0;
    Shoot(5f);
    Check(!heard.Any(a => a.Alert.Kind == AlertKind.MinerAttacked), "a friendly's stray shots raise nothing", Last(heard));
}

// ---- a base under fire, and lost ----
{
    var (sim, heard) = Boot();
    int home = sim.World.Bases.FindIndex(b => b.Team == 1);
    var site = sim.World.Bases[home];
    sim.World.TeamStates[0].UnlockedClasses.Add(Bomber);
    sim.World.TeamStates[0].Credits = 100_000;
    var bomber = Fly(sim, 1, 0, Bomber);
    for (int i = 0; i < 40 * Simulation.TickHz && !heard.Any(a => a.Alert.Kind == AlertKind.BaseAttacked); i++)
    {
        Place(bomber, site.SectorId, site.Pos + new Vec3(0f, 0f, -sim.World.BaseReachOf(site.BaseTypeId) - 300f));
        bomber.HeldInput = new ShipInputState { Firing2 = true, LockTargetId = GameContent.BaseLockId(site.Id) };
        Step(sim, heard);
    }
    var hit = heard.Find(a => a.Alert.Kind == AlertKind.BaseAttacked);
    Check(
        hit.Team == 1
            && hit.Alert.TargetKind == PilotOrderMessage.KindBase
            && hit.Alert.TargetId == site.Id
            && hit.Alert.About == site.BaseTypeId,
        "a base under fire is told to its side, with its type",
        Last(heard)
    );
}
{
    var (sim, heard) = Boot();
    uint empty = EmptySector(sim);
    Step(sim, heard, 30);
    Check(!heard.Any(a => a.Alert.Kind == AlertKind.SectorSecured), "what a side starts with is no news", Last(heard));
    sim.World.CreateBase(1, Outpost, empty, new Vec3(0f, 0f, 0f));
    int outpost = sim.World.Bases.Count - 1;
    Step(sim, heard, 30);
    Check(
        heard.Count(a => a.Alert.Kind == AlertKind.SectorSecured && a.Team == 1 && a.Alert.Sector == empty) == 1,
        "the only side with a base in a sector has secured it",
        Last(heard)
    );
    sim.World.CreateBase(1, Outpost, empty, new Vec3(0f, 2500f, 0f));
    Step(sim, heard, 30);
    Take(sim, heard, outpost);
    Check(
        heard.Any(a => a.Alert.Kind == AlertKind.BaseLost && a.Team == 1)
            && !heard.Any(a => a.Alert.Kind == AlertKind.SectorLost),
        "losing one of two bases there is a base lost",
        Last(heard)
    );
    var lost = heard.Find(a => a.Alert.Kind == AlertKind.BaseLost).Alert;
    Check(lost.Captured && lost.About == Outpost, "it says what base, and that it was taken", $"about {lost.About}");
    Check(
        heard.Count(a =>
            a is { Team: 0, Chat: false, Alert: { Kind: AlertKind.EnemyBaseLost, Captured: true, About: Outpost } }
        ) == 1
            && !heard.Any(a => a.Team != 0 && a.Alert.Kind == AlertKind.EnemyBaseLost),
        "the taker hears of it once, and nobody else",
        Last(heard)
    );
    Take(sim, heard, sim.World.Bases.Count - 1);
    Check(
        heard.Count(a => a.Alert.Kind == AlertKind.SectorLost && a.Team == 1 && a.Alert.Sector == empty) == 1,
        "losing the last is a sector lost",
        Last(heard)
    );
    Step(sim, heard, 30);
    Check(
        heard.Count(a => a.Alert.Kind == AlertKind.SectorSecured && a.Team == 0 && a.Alert.Sector == empty) == 1,
        "and the sector is the taker's",
        Last(heard)
    );
}

// ---- a bomber on radar ----
{
    var (sim, heard) = Boot(fog: true);
    sim.World.TeamStates[1].UnlockedClasses.Add(Bomber);
    sim.World.TeamStates[1].Credits = 100_000;
    var watcher = Fly(sim, 1, 0, Scout);
    var bomber = Fly(sim, 2, 1, Bomber);
    uint theirs = bomber.SectorId,
        ours = watcher.SectorId;
    void Hold(uint sector, float seconds)
    {
        for (int i = 0; i < seconds * Simulation.TickHz; i++)
        {
            Place(watcher, ours, new Vec3(0f, 900f, 0f));
            Place(bomber, sector, new Vec3(0f, 900f, 600f));
            Step(sim, heard);
        }
    }
    bool Spotted(List<(byte Team, AlertMessage Alert, bool Chat)> all, int times) =>
        all.Count(a => a.Alert.Kind == AlertKind.ThreatSpotted && a.Team == 0) == times;

    Hold(theirs, 5f);
    Check(Spotted(heard, 0), "a bomber our radar can't see is not given away", Last(heard));
    Hold(ours, 5f);
    Check(
        Spotted(heard, 1)
            && heard.Last(a => a.Alert.Kind == AlertKind.ThreatSpotted).Alert is var spotted
            && spotted.TargetId == bomber.ShipId
            && spotted.About == (byte)AlertThreat.Bomber,
        "one it sees is told once, as a bomber",
        Last(heard)
    );
    Hold(theirs, 10f);
    Hold(ours, 5f);
    Check(Spotted(heard, 1), "slipping out and back is no news", Last(heard));
    Hold(theirs, 35f);
    Hold(ours, 5f);
    Check(Spotted(heard, 2), "coming back after 30 seconds is", Last(heard));
    Check(
        !heard.Any(a => a.Alert.Kind == AlertKind.ThreatSpotted && a.Team == 1),
        "a scout is no threat worth telling",
        Last(heard)
    );
}

Console.WriteLine(failures == 0 ? "All alert tests passed." : $"{failures} failure(s).");
return failures == 0 ? 0 : 1;

(Simulation, List<(byte Team, AlertMessage Alert, bool Chat)>) Boot(bool fog = false, bool miners = false)
{
    var c = ContentLoader.Load(Path.Combine(core, "core.manifest.yaml"), Path.Combine(core, "world.yaml"));
    string maps = Path.Combine(AppContext.BaseDirectory, "content", "maps");
    MapLoader.ApplyTo(MapLoader.Resolve(MapLoader.LoadAvailable(maps, null), "Brimstone Gambit"), c.World);
    if (!fog) // for Take. On radar it would make the scout a transport, which is a threat
        c.Ships.First(s => s.ClassId == Scout).Roles |= HullRoles.Capture;
    var sim = new Simulation(new World(7, c.World, c.Bases[0].MaxHealth, c.Start, c.Ships, c.Bases), c, rngSeed: 7)
    {
        PigsEnabled = false,
        MinersEnabled = miners,
        FogEnabled = fog,
        VisionSynchronous = fog,
        AttributesEnabled = false,
    };
    sim.StartMatch();
    return (sim, []);
}

void Step(Simulation sim, List<(byte Team, AlertMessage Alert, bool Chat)> heard, int ticks = 1)
{
    for (int i = 0; i < ticks; i++)
    {
        sim.Step();
        heard.AddRange(sim.Events.Alerts);
    }
}

Simulation.ShipSim Fly(Simulation sim, int client, byte team, byte cls)
{
    sim.EnqueueJoin(client, team, cls);
    sim.Step();
    return sim.Ships.First(s => s.OwnerClientId == client);
}

void Place(Simulation.ShipSim s, uint sector, Vec3 pos)
{
    s.SectorId = sector;
    s.State.Pos = pos;
    s.State.Vel = s.State.AngVel = default;
    s.State.Rot = Quat.Identity;
}

// Side 0 takes a station by docking at it with its shield down.
void Take(Simulation sim, List<(byte Team, AlertMessage Alert, bool Chat)> heard, int station)
{
    var s = Fly(sim, 1, 0, Scout);
    var b = sim.World.Bases[station];
    sim.World.BaseShield[station] = 0f;
    var door = sim.World.BaseDockFacesOf(b.BaseTypeId)[sim.World.BaseLargestDockFaceOf(b.BaseTypeId)];
    Place(s, b.SectorId, b.Pos + door.Center);
    s.State.Vel = door.Normal * 5f;
    Step(sim, heard);
}

uint EmptySector(Simulation sim) => sim.World.Sectors.First(s => !sim.World.Bases.Any(b => b.SectorId == s.Id)).Id;

string Last(List<(byte Team, AlertMessage Alert, bool Chat)> heard) =>
    $"heard: {string.Join(" | ", heard.TakeLast(6).Select(a => $"{a.Team}: {a.Alert.Text}"))}";
