// AiCommanderTest — guards the stand-in that runs a side with no pilots while PIGs are on
// (Simulation.AiCommander.cs). Boots the real Simulation on a real map (Kestrel Cross: the bare
// two-sector test world seeds no special rocks, so a Supremacy could never be built there) and plays
// whole stretches of a match with one human on team 0 and nobody on team 1.
//
// Scenarios:
//   1. Stays off: PIGs off, a pilot on the side, no roster hook, and before takeover-seconds.
//   2. Takeover and handover: announced once each way; a joining pilot stops it within a brain tick and
//      its drones lose their orders; a short absence doesn't hand it back.
//   3. A whole match with fog on: it grows (miners, Supremacy, research), never overdraws, never acts
//      on something its team hasn't discovered, only researches what helps drones, holds its bomber
//      until the attack time, and wins against a side that doesn't fight back.
//   4. Researched guns reach drones on a side WITH a pilot too; nothing researched = factory guns.
//   5. A drone's pod finds its way home across more than one gate (it holds the drone's slot).
//
// Pass --trace [--seed N] to print every AI decision with its match time instead of running the checks.

using System.Linq;
using Microsoft.Extensions.Logging;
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

bool trace = args.Contains("--trace");
string stockPath = Path.Combine(AppContext.BaseDirectory, "content", "core", "core.manifest.yaml");
string worldPath = Path.Combine(AppContext.BaseDirectory, "content", "core", "world.yaml");
var maps = MapLoader.LoadAvailable(Path.Combine(AppContext.BaseDirectory, "content", "maps"), null);
const byte Human = 0;
const byte Ai = 1;

// `piloted` is the roster the hub would answer from: which sides have a pilot. Mutate it to join/leave.
(Simulation sim, bool[] piloted) Boot(ulong seed, bool pigs = true, bool fog = true, Action<WorldConfig>? tune = null)
{
    var content = ContentLoader.Load(stockPath, worldPath);
    MapLoader.ApplyTo(MapLoader.Resolve(maps, "Kestrel Cross"), content.World);
    tune?.Invoke(content.World);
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

// A human who is present but does nothing: drones only run while somebody is connected.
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
    for (int i = 0; i < Ticks(1500) && sim.Phase == Simulation.PhaseActive; i++)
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
    const float attackAfter = 420;
    // Seed 7's map holds a Carbonaceous rock, which the Supremacy needs.
    var (sim, _) = Boot(7, tune: w => w.AiCommander.AttackAfterSeconds = attackAfter);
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
    Simulation.ShipSim? veteran = null;
    string blindOrder = "";
    float garrisonLow = float.MaxValue;
    for (int i = 0; i < Ticks(1500) && sim.Phase == Simulation.PhaseActive; i++)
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

        var drones = sim.Ships.Where(s => s.IsPig && !s.IsPod && s.Team == Ai).ToDictionary(s => s.ShipId);
        launchedWithoutEnemy |= drones.Count > 0 && now < 30;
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
            foreach (var s in sim.Ships)
                if (s == veteran || (s.IsPig && s.IsPod && s.Team == Ai))
                    s.Health = 0f;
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
    Check(built, "it finds a Carbonaceous rock and builds a Supremacy", "no Supremacy was built");
    Check(!overdrawn, "its credits never go negative", "credits went negative");
    Check(blindOrder.Length == 0, "it only acts on what its team has discovered", blindOrder);
    string[] pilotOnly =
    [
        "bomber",
        "minigun-2",
        "nanite-2",
        "mine-2",
        "chaff-2",
        "booster-2",
        "lt-booster-1",
        "ripcord-1",
        "ripcord-speed-1",
        "heavy-class",
    ];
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
        JoinIdleHuman(sim, client: 2, team: Ai);
        var bait = sim.Ships.First(s => s.OwnerClientId == 2);
        bait.SectorId = sim.World.Bases.First(b => b.Team == Human).SectorId; // scrambles team 0's squad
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

// ---- 5. Pods get home across two gates ----
{
    var (sim, _) = Boot(12345, fog: false);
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
