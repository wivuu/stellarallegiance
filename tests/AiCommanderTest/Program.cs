// AiCommanderTest — guards the stand-in that runs a side with no pilots while PIGs are on
// (Simulation.AiCommander.cs). Boots the real Simulation on a real map (Kestrel Cross: the bare
// two-sector test world seeds no special rocks, so a Supremacy could never be built there) and plays
// whole stretches of a match with one human on team 0 and nobody on team 1.
//
// Scenarios:
//   1. Stays off: PIGs off, a pilot on the side, no roster hook, and before takeover-seconds.
//   1b. A docked pilot is enough for both sides' drones and the AI commander; no pilots at all is not.
//   2. Takeover and handover: announced once each way; a joining pilot stops it within a brain tick and
//      its drones lose their orders; a short absence doesn't hand it back.
//   3. A whole match with fog on: a teleport receiver at home comes first, then an outpost in an empty
//      sector; it grows (miners, Supremacy, research), never overdraws, never acts
//      on something its team hasn't discovered, only researches what helps drones, launches them only
//      in hulls it has unlocked, has the Bomber in time for its first attack and not before, and wins
//      against a side that doesn't fight back.
//   4. Research reaches drones on a side WITH a pilot too: its guns, and the hulls it unlocks. Nothing
//      researched = factory guns, a Lt Interceptor for the fighters and no bomber.
//   5. A drone's pod finds its way home across more than one gate (it holds the drone's slot).
//   6. AiCommandersForAll: it runs sides with pilots too, at once, only while PIGs are on; their chat
//      hears about attacks, not every drone order; switching it off gives them their side back.
//   7. The hub with that switch: only the host may flip it, pilots can't command meanwhile, and the
//      roster shows who does.
//   8. How drones get about: scouts leave one probe per sector until they run out, a chase uses the
//      booster, and a drone called to defend a sector ripcords there when that is quicker.
//
// Pass --trace [--seed N] to print every AI decision with its match time instead of running the checks.

using System.Linq;
using Microsoft.Extensions.Logging;
using SimServer.Backend;
using SimServer.Content;
using SimServer.Net;
using SimServer.Sim;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;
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

bool trace = args.Contains("--trace");
string stockPath = Path.Combine(AppContext.BaseDirectory, "content", "core", "core.manifest.yaml");
string worldPath = Path.Combine(AppContext.BaseDirectory, "content", "core", "world.yaml");
var maps = MapLoader.LoadAvailable(Path.Combine(AppContext.BaseDirectory, "content", "maps"), null);
const byte Human = 0;
const byte Ai = 1;

// `piloted` is the roster the hub would answer from: which sides have a pilot. Mutate it to join/leave.
(Simulation sim, bool[] piloted) Boot(
    ulong seed,
    bool pigs = true,
    bool fog = true,
    Action<WorldConfig>? tune = null,
    bool garrisonReceives = false // ships can ripcord to a garrison, as if a receiver stood beside it
)
{
    var content = ContentLoader.Load(stockPath, worldPath);
    MapLoader.ApplyTo(MapLoader.Resolve(maps, "Kestrel Cross"), content.World);
    // The map only rolls for its special rocks: pin one of each class, so a Supremacy can always be built.
    foreach (var arm in content.World.Sectors.Where(s => s.SpecialSpawnChance is not null))
        (arm.SpecialSpawnChance, arm.SpecialCount) = (null, 3);
    tune?.Invoke(content.World);
    if (garrisonReceives)
        content.Bases[0].RipcordMult = 1f;
    var world = new World(seed, content.World, content.Bases[0].MaxHealth, content.Start, content.Ships, content.Bases);
    Simulation? self = null;
    var sim = self = new Simulation(
        world,
        content,
        new TraceLogger(() => trace && self is not null ? self.Tick : null),
        rngSeed: (int)seed
    );
    sim.PigsEnabled = pigs;
    sim.FogEnabled = fog;
    sim.VisionSynchronous = fog;
    bool[] piloted = [true, false];
    sim.TeamHasPilot = team => piloted[team];
    sim.StartMatch();
    return (sim, piloted);
}

// Hand a team finished techs and the hulls they unlock, as if it had researched them.
void Grant(Simulation sim, byte team, params string[] techs)
{
    var ts = sim.World.TeamStates[team];
    ts.OwnedTechs.UnionWith(techs);
    foreach (var hull in sim.Content.Ships)
        if (
            hull.RequiredTechIdx.Length > 0
            && hull.RequiredTechIdx.All(t => ts.OwnedTechs.Contains(sim.Content.Techs[t].Id))
        )
            ts.UnlockedClasses.Add(hull.ClassId);
}

// A human who has launched but does nothing.
void JoinIdleHuman(Simulation sim, int client = 1, byte team = Human)
{
    sim.EnqueueJoin(client, team: team, cls: FlightModel.ClassScout);
    sim.Step();
}

int Ticks(float seconds) => (int)MathF.Round(seconds * Simulation.TickHz);

if (trace)
{
    ulong seed = args.SkipWhile(a => a != "--seed").Skip(1).Select(ulong.Parse).FirstOrDefault(12345UL);
    var (sim, _) = Boot(seed);
    JoinIdleHuman(sim);
    for (int i = 0; i < Ticks(3000) && sim.Phase == Simulation.PhaseActive; i++)
    {
        sim.Step();
        if (i % Ticks(60) != 0)
            continue;
        var ts = sim.World.TeamStates[Ai];
        var tv = sim.VisionFor(Ai)!;
        string bases = string.Join(
            " ",
            sim.World.Bases.Select((b, n) => $"t{b.Team}:type{b.BaseTypeId}@{b.SectorId}={sim.World.BaseHealth[n]:0}")
        );
        Console.WriteLine(
            $"  -- {i / Simulation.TickHz}s credits={ts.Credits} miners={sim.MinerCount(Ai)} drones={sim.Ships.Count(s => s.IsPig && !s.IsPod && s.Team == Ai)} "
                + $"sectors={tv.DiscoveredSectors.Count} rocks={tv.DiscoveredRocks.Count} techs={ts.OwnedTechs.Count()} attack={sim.AiAttacking(Ai)} | {bases}"
        );
    }
    Console.WriteLine($"  phase={sim.Phase} winner={sim.Winner} at {sim.Tick / Simulation.TickHz}s");
    return 0;
}

// ---- 1. Stays off ----
{
    bool RunsWithin(float seconds, bool pigs, bool aiSidePiloted, bool hook)
    {
        var (sim, piloted) = Boot(12345, pigs: pigs);
        piloted[Ai] = aiSidePiloted;
        if (!hook)
            sim.TeamHasPilot = null;
        JoinIdleHuman(sim);
        for (int i = 0; i < Ticks(seconds); i++)
        {
            sim.Step();
            if (sim.AiCommands(Ai) || sim.AiCommands(Human))
                return true;
        }
        return false;
    }

    Check(!RunsWithin(30, pigs: false, aiSidePiloted: false, hook: true), "PIGs off: no AI commander", "ran with PIGs off");
    Check(
        !RunsWithin(30, pigs: true, aiSidePiloted: true, hook: true),
        "both sides piloted: no AI commander",
        "ran a side with a pilot"
    );
    Check(
        !RunsWithin(30, pigs: true, aiSidePiloted: false, hook: false),
        "no roster hook: no AI commander",
        "ran without a roster"
    );
    Check(
        !RunsWithin(10, pigs: true, aiSidePiloted: false, hook: true),
        "an empty side is left alone for takeover-seconds",
        "took over too early"
    );
    Check(
        RunsWithin(20, pigs: true, aiSidePiloted: false, hook: true),
        "an empty side is taken over after takeover-seconds",
        "never took over"
    );
}

// ---- 1b. A pilot on a side is enough: nobody has to launch first ----
{
    (bool HumanDrones, bool AiDrones, bool AiInCommand) After30s(bool anyPilot)
    {
        var (sim, piloted) = Boot(12345);
        piloted[Human] = anyPilot;
        for (int i = 0; i < Ticks(30); i++)
            sim.Step();
        bool Drones(byte team) => sim.Ships.Any(s => s.IsPig && s.Team == team);
        return (Drones(Human), Drones(Ai), sim.AiCommands(Ai));
    }

    var docked = After30s(anyPilot: true);
    Check(docked.HumanDrones, "a docked pilot's squad launches before they do", "it waited for the pilot to launch");
    Check(
        docked.AiInCommand && docked.AiDrones,
        "the AI commander takes the empty side while the pilot is docked",
        $"{docked}"
    );
    var nobody = After30s(anyPilot: false);
    Check(
        nobody == (false, false, false),
        "nobody on a side: no drones and no AI commander",
        $"ran with no pilots: {nobody}"
    );
}

// ---- 2. Takeover and handover ----
{
    var (sim, piloted) = Boot(12345);
    JoinIdleHuman(sim);
    var changes = new List<(byte Team, bool InCommand)>();
    void StepFor(float seconds)
    {
        for (int i = 0; i < Ticks(seconds); i++)
        {
            sim.Step();
            changes.AddRange(sim.Events.AiCommandChanges);
        }
    }
    int AiOrders()
    {
        var mine = sim.Ships.Where(s => s.Team == Ai).Select(s => s.ShipId).ToHashSet();
        return sim.PigOrdersView().Count(o => mine.Contains(o.ShipId));
    }

    StepFor(60);
    Check(
        changes.SequenceEqual([(Ai, true)]),
        "the takeover is announced once, for the empty side",
        $"changes: {string.Join(", ", changes)}"
    );
    Check(AiOrders() > 0, "it gives its drones orders", "no drone has an order after a minute");

    piloted[Ai] = true;
    StepFor(0.2f); // one brain tick at 5 Hz
    Check(!sim.AiCommands(Ai), "a joining pilot takes command within a brain tick", "still in command after a pilot joined");
    Check(AiOrders() == 0, "the AI's drone orders are dropped at the handover", $"{AiOrders()} order(s) left behind");
    Check(
        changes.Count == 2 && changes[1] == (Ai, false),
        "the handover is announced",
        $"changes: {string.Join(", ", changes)}"
    );

    piloted[Ai] = false;
    StepFor(10);
    piloted[Ai] = true;
    StepFor(1);
    piloted[Ai] = false;
    StepFor(10);
    Check(!sim.AiCommands(Ai), "a short absence doesn't hand the side back to the AI", "took over during a short absence");
}

// ---- 3. A whole match, fog on ----
{
    const float attackAfter = 2000; // after Gat Gun 2: on Allegiance's income the Bomber alone takes this side some 18 minutes
    // Seed 2's map holds a Carbonaceous rock, which the Supremacy needs, and the match outlasts the research.
    var (sim, _) = Boot(2, tune: w => w.AiCommander.AttackAfterSeconds = attackAfter);
    JoinIdleHuman(sim);
    var ts = sim.World.TeamStates[Ai];
    var tv = sim.VisionFor(Ai)!;
    byte supremacy = (byte)sim.Content.StationCatalog.First(s => s.Id == "supremacy").BaseTypeId;
    uint gat2 = sim.Content.Weapons.First(w => w.Name == "PW Gat Gun 2").WeaponId;

    bool overdrawn = false,
        earlyBomber = false,
        launchedWithoutEnemy = false,
        built = false,
        factoryFirst = true,
        upgraded = false;
    int maxMiners = 0;
    Simulation.ShipSim? veteran = null,
        oldFighter = null;
    void ShootDown(Simulation.ShipSim? drone)
    {
        foreach (var s in sim.Ships)
            if (s == drone || (s.IsPig && s.IsPod && s.Team == Ai))
                s.Health = 0f;
    }
    string blindOrder = "";
    string lockedHull = "";
    var launched = new HashSet<ulong>();
    var fighterHulls = new List<byte>(); // in launch order
    float bomberReady = float.MaxValue;
    float firstAttack = float.MaxValue;
    float garrisonLow = float.MaxValue;
    var raised = new List<(byte Type, uint Sector, bool WasEmpty)>(); // its new bases, in order
    var known = sim.World.Bases.Select(b => b.Id).ToHashSet();
    for (int i = 0; i < Ticks(3000) && sim.Phase == Simulation.PhaseActive; i++)
    {
        // The human side's own drones would fight back; this scenario is about the AI side.
        foreach (var s in sim.Ships)
            if (s.IsPig && s.Team == Human)
                s.Health = 0f;
        sim.Step();
        float now = i / (float)Simulation.TickHz;

        overdrawn |= ts.Credits < 0;
        maxMiners = Math.Max(maxMiners, sim.MinerCount(Ai));
        garrisonLow = Math.Min(garrisonLow, sim.World.BaseHealth[sim.World.Bases.FindIndex(b => b.Team == Human)]);
        built |= sim.World.Bases.Any(b => b.Team == Ai && b.BaseTypeId == supremacy);
        foreach (var b in sim.World.Bases)
            if (known.Add(b.Id) && b.Team == Ai)
                raised.Add((b.BaseTypeId, b.SectorId, !sim.World.Bases.Any(o => o.Id != b.Id && o.SectorId == b.SectorId)));

        var drones = sim.Ships.Where(s => s.IsPig && !s.IsPod && s.Team == Ai).ToDictionary(s => s.ShipId);
        launchedWithoutEnemy |= drones.Count > 0 && now < 30;
        foreach (var s in drones.Values.Where(s => launched.Add(s.ShipId)))
        {
            if (!ts.UnlockedClasses.Contains(s.Class))
                lockedHull = $"class {s.Class} launched locked at {now:0}s";
            if (s.Class is FlightModel.ClassFighter or FlightModel.ClassLtInterceptor)
                fighterHulls.Add(s.Class);
        }
        if (ts.UnlockedClasses.Contains(FlightModel.ClassBomber))
            bomberReady = Math.Min(bomberReady, now);
        if (sim.AiAttacking(Ai))
            firstAttack = Math.Min(firstAttack, now);
        earlyBomber |=
            !sim.AiAttacking(Ai) && now < attackAfter && drones.Values.Any(s => s.Class == FlightModel.ClassBomber);
        bool ownsGat2 = ts.OwnedTechs.Contains("gat-2");
        factoryFirst &= ownsGat2 || drones.Values.All(s => s.MountWeaponIds is null || !s.MountWeaponIds.Contains(gat2));
        upgraded |= drones.Values.Any(s => s.MountWeaponIds is { } m && m.Contains(gat2));
        // Gear is picked at launch, so shoot down a scout (and its pod) once the gun is researched: the
        // drones already out there keep what they launched with.
        if (ownsGat2 && !upgraded)
        {
            veteran ??= drones.Values.FirstOrDefault(s => s.Class == FlightModel.ClassScout);
            ShootDown(veteran);
        }
        // Hulls are too: same for an interceptor once the Enh Fighter is unlocked.
        if (ts.UnlockedClasses.Contains(FlightModel.ClassFighter) && !fighterHulls.Contains(FlightModel.ClassFighter))
        {
            oldFighter ??= drones.Values.FirstOrDefault(s => s.Class == FlightModel.ClassLtInterceptor);
            ShootDown(oldFighter);
        }

        foreach (var o in sim.PigOrdersView())
            if (drones.ContainsKey(o.ShipId))
            {
                if (o.TargetBaseId != 0 && !tv.DiscoveredBases.Contains(o.TargetBaseId))
                    blindOrder = $"attack on undiscovered base {o.TargetBaseId} at {now:0}s";
                if (o.Kind == 3 && !tv.DiscoveredSectors.Contains(o.Sector)) // 3 = go to a point
                    blindOrder = $"move to unknown sector {o.Sector} at {now:0}s";
            }
        foreach (var c in sim.ConstructorSlotsView())
            if (c.Team == Ai && c.TargetRockId != 0 && !tv.DiscoveredRocks.Contains(c.TargetRockId))
                blindOrder = $"build on undiscovered rock {c.TargetRockId} at {now:0}s";
    }

    Check(launchedWithoutEnemy, "its squad launches with no enemy around", "no drone launched in the first 30s");
    Check(
        maxMiners == sim.Content.World.AiCommander.TargetMiners,
        $"it works up to {maxMiners} miners",
        $"peaked at {maxMiners} miners"
    );
    byte TypeOf(string station) => (byte)sim.Content.StationCatalog.First(s => s.Id == station).BaseTypeId;
    uint home = sim.World.Bases.First(b => b.Team == Ai).SectorId;
    Check(
        raised.Count >= 2
            && raised[0] == (TypeOf("teleport-receiver"), home, false)
            && raised[1].Type == TypeOf("outpost")
            && raised[1].WasEmpty,
        "it opens with a teleport receiver at home, then an outpost in an empty sector",
        $"raised: {string.Join(" ", raised)}"
    );
    Check(built, "it finds a Carbonaceous rock and builds a Supremacy", "no Supremacy was built");
    Check(!overdrawn, "its credits never go negative", "credits went negative");
    Check(blindOrder.Length == 0, "it only acts on what its team has discovered", blindOrder);
    string[] pilotOnly = ["nanite-2", "mine-2", "chaff-2", "lt-booster-1", "heavy-class"];
    string wasted = string.Join(", ", pilotOnly.Where(t => ts.OwnedTechs.Contains(t)));
    Check(
        ts.OwnedTechs.Contains("gat-2") && wasted.Length == 0,
        "it researches guns its drones fly, and nothing only pilots use",
        $"gat-2 {ts.OwnedTechs.Contains("gat-2")}, wasted on: {wasted}"
    );
    Check(
        factoryFirst && upgraded,
        "drones launched after Gat Gun 2 is researched fly it, and none before",
        $"before: {!factoryFirst}, after: {upgraded}"
    );
    Check(lockedHull.Length == 0, "its drones only launch in hulls it has unlocked", lockedHull);
    Check(
        fighterHulls.FirstOrDefault() == FlightModel.ClassLtInterceptor && fighterHulls.Contains(FlightModel.ClassFighter),
        "its fighters fly the Lt Interceptor, and the Enh Fighter once the Supremacy is up",
        $"fighter hulls in launch order: {string.Join(",", fighterHulls)}"
    );
    Check(
        bomberReady < attackAfter && firstAttack < attackAfter + 60,
        $"the Bomber is researched ({bomberReady:0}s) before its first attack ({firstAttack:0}s)",
        $"Bomber at {bomberReady:0}s, first attack at {firstAttack:0}s"
    );
    Check(!earlyBomber, "its bomber stays home until the attack time", "a bomber flew before the attack time");
    Check(
        garrisonLow <= 0 && sim.Winner == Ai,
        "its attack waves win against a side that doesn't fight back",
        $"garrison low {garrisonLow:0}, winner {sim.Winner}, phase {sim.Phase}"
    );
}

// ---- 4. Researched guns on a side with a pilot ----
{
    uint[]? GunsAfter(string? tech)
    {
        var (sim, piloted) = Boot(12345, fog: false);
        piloted[Ai] = true;
        if (tech is not null)
            sim.World.TeamStates[Human].OwnedTechs.Add(tech);
        JoinIdleHuman(sim);
        for (int i = 0; i < 400; i++)
        {
            sim.Step();
            if (sim.Ships.FirstOrDefault(s => s.IsPig && s.Team == Human) is { } drone)
                return drone.MountWeaponIds;
        }
        throw new Exception("no team-0 drone launched");
    }

    Check(
        GunsAfter(null) is null,
        "nothing researched: drones fly the factory loadout",
        "a drone launched with changed guns"
    );
    var guns = GunsAfter("gat-2");
    Check(
        guns is { } g && g.Contains(1u),
        "a pilot's research reaches the side's drones",
        $"guns after gat-2: {(guns is null ? "factory" : string.Join(",", guns))}"
    );
}

// ---- 4b. Hulls on a side with a pilot ----
{
    // The hulls team 0's squad launches in, after granting it `techs`.
    HashSet<byte> HullsAfter(params string[] techs)
    {
        var (sim, piloted) = Boot(12345, fog: false);
        piloted[Ai] = true;
        Grant(sim, Human, techs);
        JoinIdleHuman(sim);
        var hulls = new HashSet<byte>();
        for (int i = 0; i < 600; i++)
        {
            sim.Step();
            // Nobody is near its base: a pilot's side doesn't wait for an enemy either.
            foreach (var s in sim.Ships)
                if (s.IsPig && s.Team == Ai)
                    s.Health = 0f;
            hulls.UnionWith(sim.Ships.Where(s => s.IsPig && !s.IsPod && s.Team == Human).Select(s => s.Class));
        }
        return hulls;
    }

    var stock = HullsAfter();
    Check(
        stock.SetEquals([FlightModel.ClassScout, FlightModel.ClassLtInterceptor]),
        "a pilot's side launches with no enemy around; nothing researched: scouts and Lt Interceptors, no bomber",
        $"launched classes {string.Join(",", stock)}"
    );
    var unlocked = HullsAfter("supremacy-1", "bomber");
    Check(
        unlocked.SetEquals([FlightModel.ClassScout, FlightModel.ClassFighter, FlightModel.ClassBomber]),
        "with both unlocked: scouts, Enh Fighters and the bomber",
        $"launched classes {string.Join(",", unlocked)}"
    );
}

// ---- 5. Pods get home across two gates ----
{
    var (sim, _) = Boot(12345, fog: false);
    sim.ConstructorsEnabled = false; // one flying past would pick the pod up
    JoinIdleHuman(sim);
    Simulation.ShipSim? drone = null;
    for (int i = 0; i < Ticks(40) && drone is null; i++)
    {
        sim.Step();
        drone = sim.Ships.FirstOrDefault(s => s.IsPig && s.Team == Ai);
    }
    uint home = sim.World.Bases.First(b => b.Team == Ai).SectorId;
    uint far = sim.World.Bases.First(b => b.Team == Human).SectorId;
    drone!.SectorId = far;
    drone.State.Pos = new Vec3(0f, 0f, 0f);
    drone.Health = 0f;
    sim.Step();
    ulong pod = sim.Ships.FirstOrDefault(s => s.IsPig && s.IsPod && s.Team == Ai)?.ShipId ?? 0;
    bool arrived = false;
    for (int i = 0; i < Ticks(400) && !arrived; i++)
    {
        // Nobody else gets to shoot it or pick it up.
        foreach (var s in sim.Ships)
            if (s.IsPig && s.ShipId != pod)
                s.Health = 0f;
        sim.Step();
        arrived = sim.Ships.FirstOrDefault(s => s.ShipId == pod)?.SectorId == home;
    }
    Check(
        sim.World.SectorHops(far, home) == 2,
        "the pod starts two gates from home",
        $"{sim.World.SectorHops(far, home)} gate(s)"
    );
    Check(pod != 0 && arrived, "a drone's pod flies home across two gates", $"pod {pod} never reached its home sector");
}

// ---- 6. Every side, also those with pilots ----
{
    var (off, offPiloted) = Boot(12345, pigs: false);
    offPiloted[Ai] = true;
    off.AiCommandersForAll = true;
    JoinIdleHuman(off);
    bool ranWithoutPigs = false;
    for (int i = 0; i < Ticks(5); i++)
    {
        off.Step();
        ranWithoutPigs |= off.AiCommands(Human) || off.AiCommands(Ai);
    }
    Check(!ranWithoutPigs, "every side, PIGs off: no AI commander", "ran with PIGs off");

    // Fog off, so it knows the enemy base from the start and the first wave only waits for the clock.
    const float attackAfter = 60;
    var (sim, piloted) = Boot(12345, fog: false, tune: w => w.AiCommander.AttackAfterSeconds = attackAfter);
    piloted[Ai] = true;
    sim.AiCommandersForAll = true;
    foreach (byte team in new[] { Human, Ai })
        Grant(sim, team, "bomber"); // no wave without it, and researching it takes longer than this
    JoinIdleHuman(sim);
    int minersBefore = sim.MinerCount(Human);
    var told = new List<(byte Team, string Issuer, string Text)>();
    int waves = 0,
        mostOrders = 0;
    bool[] attacking = [false, false];
    void StepFor(float seconds)
    {
        for (int i = 0; i < Ticks(seconds); i++)
        {
            sim.Step();
            told.AddRange(sim.Events.OrderDirectives);
            mostOrders = Math.Max(mostOrders, sim.PigOrdersView().Count);
            foreach (byte team in new[] { Human, Ai })
            {
                waves += sim.AiAttacking(team) != attacking[team] ? 1 : 0;
                attacking[team] = sim.AiAttacking(team);
            }
        }
    }

    StepFor(0.2f); // one brain tick at 5 Hz
    Check(
        sim.AiCommands(Human) && sim.AiCommands(Ai),
        "every side: it takes the sides with pilots at once",
        $"after a brain tick: {sim.AiCommands(Human)}, {sim.AiCommands(Ai)}"
    );
    StepFor(attackAfter - 5);
    Check(
        mostOrders > 0 && told.Count == 0,
        "the pilots' chat doesn't get its drone orders",
        $"{mostOrders} order(s) at most, chat: {string.Join(" | ", told.Take(3))}"
    );
    StepFor(60);
    Check(
        sim.MinerCount(Human) > minersBefore,
        "it runs the economy of a side with a pilot",
        $"{sim.MinerCount(Human)} miner(s), {minersBefore} at the start"
    );
    Check(
        waves > 0 && told.Count == waves && told.All(d => d.Issuer == Simulation.AiCommanderName),
        "the pilots hear when an attack starts or ends",
        $"{waves} start(s) and end(s), chat: {string.Join(" | ", told)}"
    );

    sim.AiCommandersForAll = false;
    StepFor(0.2f);
    Check(
        !sim.AiCommands(Human) && !sim.AiCommands(Ai) && sim.PigOrdersView().Count == 0,
        "switched off: sides with pilots get command back, without its orders",
        $"{sim.AiCommands(Human)}, {sim.AiCommands(Ai)}, {sim.PigOrdersView().Count} order(s) left"
    );
}

// ---- 7. The hub: who may switch it, and who commands meanwhile ----
{
    var (sim, _) = Boot(12345, pigs: false);
    var hub = new ClientHub(
        sim,
        new OpenAuthenticator(),
        new InMemoryPlayerDirectory(),
        new ReadyUpMatchmaker(autoStart: false),
        "Test Arena",
        []
    );
    using var link = new CancellationTokenSource();
    FakeHubTransport Join(string name, byte team)
    {
        var t = new FakeHubTransport();
        _ = hub.HandleConnection(t, link.Token);
        t.Feed(HubFrames.Hello(name));
        t.WaitFor(LobbyStateMessage.MsgId);
        t.Feed(HubFrames.SetTeam(team));
        Until(() => Commanders(t)[team] >= 0);
        return t;
    }
    bool Until(Func<bool> condition)
    {
        for (int i = 0; i < 500 && !condition(); i++)
            Thread.Sleep(10);
        return condition();
    }
    int[] Commanders(FakeHubTransport t) =>
        [.. LobbyStateMessage.Parse(t.SentOf(LobbyStateMessage.MsgId).Last()).Teams.Select(x => x.Commander)];
    bool Heard(FakeHubTransport t, string text) =>
        Until(() => t.SentOf(ChatRelayMessage.MsgId).Any(f => ChatRelayMessage.Parse(f).Text.Contains(text)));
    void Say(FakeHubTransport t, string text) => t.Feed(new ChatMessage { Scope = 0, Text = text }.ToBytes());

    var host = Join("ace", Human);
    var guest = Join("bo", Ai);
    Until(() => Commanders(host).All(c => c >= 0));
    int[] pilots = Commanders(host);

    Say(guest, "/aicommanders on");
    Check(
        Heard(guest, "Only the host") && !sim.AiCommandersForAll,
        "a pilot who isn't the host can't give the teams to the AI",
        $"switched by a guest: {sim.AiCommandersForAll}"
    );
    int rosters = guest.SentOf(LobbyStateMessage.MsgId).Count;
    Say(host, "/aicommanders on");
    Check(
        Heard(guest, "turned ON by ace")
            && guest.WaitFor(LobbyStateMessage.MsgId, rosters + 1) is not null // the roster sent after the switch
            && sim.AiCommandersForAll
            && Commanders(guest).SequenceEqual(pilots),
        "the host can, and with PIGs off the pilots stay in command",
        $"on: {sim.AiCommandersForAll}, commanders: {string.Join(",", Commanders(guest))}"
    );
    Say(host, "/pigs on");
    Check(
        Until(() => Commanders(guest).All(c => c == -1)),
        "with PIGs on, no pilot commands",
        $"commanders: {string.Join(",", Commanders(guest))}"
    );
    host.Feed(new BuyMinerMessage().ToBytes());
    Check(
        Heard(host, "The AI commander runs your team"),
        "a pilot's purchase is refused, with the reason",
        "no refusal in the chat"
    );
    Say(host, "/commander bo");
    Check(Heard(host, "The AI commands every team"), "command can't be handed off meanwhile", "no answer to /commander");
    Say(host, "/aicommanders off");
    Check(
        Until(() => Commanders(guest).SequenceEqual(pilots)),
        "switched off: the same pilots command again",
        $"commanders: {string.Join(",", Commanders(guest))}, before: {string.Join(",", pilots)}"
    );
    link.Cancel();
}

// ---- 8. Probes, boosters and ripcords ----
{
    var (sim, _) = Boot(12345);
    JoinIdleHuman(sim);
    uint home = sim.World.Bases.First(b => b.Team == Ai).SectorId;
    var dropped = new Dictionary<ulong, uint>(); // probe -> sector
    bool doubled = false;
    var left = new Dictionary<ulong, int>(); // scout -> probes aboard
    bool ranOut = false;
    for (int i = 0; i < Ticks(400); i++)
    {
        foreach (var s in sim.Ships)
            if (s.IsPig && s.Team == Human)
                s.Health = 0f;
        sim.Step();
        var mine = sim.Probes.Where(p => p.Team == Ai).ToList();
        foreach (var p in mine)
            dropped[p.ProbeId] = p.SectorId;
        doubled |= mine.GroupBy(p => p.SectorId).Any(g => g.Count() > 1);
        foreach (var s in sim.Ships.Where(s => s.IsPig && !s.IsPod && s.Team == Ai && s.Class == FlightModel.ClassScout))
        {
            ranOut |= s.ProbeAmmo == 0 && left.GetValueOrDefault(s.ShipId) > 0;
            left[s.ShipId] = s.ProbeAmmo;
        }
    }
    Check(
        dropped.Values.Distinct().Count() >= 3 && ranOut,
        $"drone scouts leave probes in {dropped.Values.Distinct().Count()} sectors, until they run out",
        $"sectors: {string.Join(",", dropped.Values)}, a scout ran out: {ranOut}"
    );
    Check(!doubled, "never two in one sector", "a sector got a second probe");
    Check(!dropped.ContainsValue(home), "none in the home sector", "a probe at home");
}
{
    // One AI drone of `cls`, everyone else shot down each tick, and an enemy pilot held still in its home sector.
    (bool Boosted, bool Reached, bool Jumped, bool Home) Defend(byte cls, bool abroad, bool receiver)
    {
        var (sim, _) = Boot(12345, fog: false, garrisonReceives: receiver);
        JoinIdleHuman(sim);
        var pilot = sim.Ships.First(s => s.OwnerClientId == 1);
        var garrison = sim.World.Bases.First(b => b.Team == Ai);
        Simulation.ShipSim? drone = null;
        for (int i = 0; i < Ticks(40) && !(drone is not null && sim.AiCommands(Ai)); i++)
        {
            sim.Step();
            drone = sim.Ships.FirstOrDefault(s => s.IsPig && !s.IsPod && s.Team == Ai && s.Class == cls);
        }
        var post = garrison.Pos + new Vec3(0f, 1500f, 0f);
        if (abroad)
            drone!.SectorId = sim.World.Bases.First(b => b.Team == Human).SectorId;
        drone!.State.Pos = abroad ? new Vec3(0f, 2500f, 0f) : post + new Vec3(0f, 1500f, 0f);
        bool boosted = false,
            reached = false,
            jumped = false;
        for (int i = 0; i < Ticks(20); i++)
        {
            foreach (var s in sim.Ships)
                if (s.IsPig && s != drone)
                    s.Health = 0f;
            pilot.SectorId = garrison.SectorId;
            pilot.State.Pos = post;
            pilot.State.Vel = default;
            pilot.Health = 1000f;
            sim.Step();
            boosted |= drone.State.AbPower > 0.5f;
            reached |= drone.SectorId == pilot.SectorId && (drone.State.Pos - post).Length() < 250f;
            jumped |= sim.Events.RipcordFx.Any(f => f.Item1 == drone.ShipId && f.Item3 == garrison.SectorId);
        }
        return (boosted, reached, jumped, drone.SectorId == garrison.SectorId);
    }

    var chase = Defend(FlightModel.ClassLtInterceptor, abroad: false, receiver: false);
    Check(chase.Boosted && chase.Reached, "a Lt Interceptor boosts to reach an enemy", $"{chase}");
    var scout = Defend(FlightModel.ClassScout, abroad: true, receiver: true);
    Check(scout.Jumped && scout.Home, "a scout abroad ripcords home to defend it", $"{scout}");
    var walk = Defend(FlightModel.ClassScout, abroad: true, receiver: false);
    Check(!walk.Jumped && !walk.Home, "without a receiver it has to fly", $"{walk}");
    var interceptor = Defend(FlightModel.ClassLtInterceptor, abroad: true, receiver: true);
    Check(!interceptor.Jumped, "a Lt Interceptor can't ripcord", $"{interceptor}");
}

Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILURE(S)");
return failures == 0 ? 0 : 1;

sealed class TraceLogger(Func<uint?> now) : ILogger
{
    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel level) => now() is not null;

    public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> format)
    {
        if (now() is uint tick)
            Console.WriteLine($"  [{tick / (float)Simulation.TickHz, 7:0.0}s] {format(state, ex)}");
    }
}
