using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.HttpOverrides;
using SimServer;
using SimServer.Assets;
using SimServer.Backend;
using SimServer.Content;
using SimServer.Net;
using SimServer.Sim;
using SimServer.Update;
using StellarAllegiance.Shared;

// Maintenance flag: build + cache the convex-hull/hardpoint SimModel for every base, every ship and
// EVERY asteroid variant (not just the ones a given seed rolls), then exit. Whatever this leaves out
// is parsed and hulled on each fresh container's first boot, so it must stay complete. The hash-keyed
// cache makes it a no-op when nothing changed.
// Usage: SimServer --pregen-assets   (from source: dotnet run --project server -- --pregen-assets)
if (args.Contains("--pregen-assets"))
{
    int LoadAll(string folder, Quat pre = default)
    {
        int loaded = 0;
        if (SimAssets.AssetsDir is { } dir && Directory.Exists(Path.Combine(dir, folder)))
            foreach (string glb in Directory.GetFiles(Path.Combine(dir, folder), "*.glb"))
                if (SimAssets.TryLoad($"{folder}/{Path.GetFileName(glb)}", pre) is not null)
                    loaded++;
        return loaded;
    }
    int bases = LoadAll("bases", CollisionConfig.BaseModelRotation);
    int ships = LoadAll("ships");
    int rocks = 0;
    foreach (string name in AsteroidShapes.Variants)
        if (SimAssets.TryLoad($"asteroids/{name}.glb") is not null)
            rocks++;
    Console.WriteLine(
        $"[SimServer] pregen-assets: bases={bases}, ships={ships}, asteroid variants cached={rocks}/{AsteroidShapes.Variants.Length}"
    );
    return;
}

// Self-test for the server-side collision pipeline (ConvexHull/QuickHull queries + World GLB
// models). Usage: SimServer --selftest  → prints PASS/FAIL, exits non-zero on failure.
// (The tests/CollisionTest project is the same checks for CI; this flag runs them without a
// separate project restore.)
if (args.Contains("--selftest"))
    Environment.Exit(SelfTest.Run());

// Emit JSON schemas (draft 2020-12) for every YAML content root — the factions Core/Faction/Manifest
// plus the server-only WorldDef/MapDef — via System.Text.Json's JsonSchemaExporter (GetJsonSchemaAsNode).
// Kebab-case keys match CoreSerializer's YAML so the VS Code YAML extension validates the authored
// content. Usage: dotnet run --project server -- --gen-schemas [<outdir>]   (default outdir: schemas/)
if (args.Contains("--gen-schemas"))
{
    Environment.Exit(GenSchemas(args));
    return;
}

// Authoring-time tooling that REFLECTS over the content model, so it exists only in an untrimmed (JIT)
// build. SchemaTooling.IsSupported is a feature guard: the AOT compiler hard-wires it to false and
// drops the reflection branch, so the published server refuses the flag with a pointer to the source
// build instead of reflecting over trimmed types.
static int GenSchemas(string[] args)
{
    if (SchemaTooling.IsSupported)
    {
        int gi = Array.IndexOf(args, "--gen-schemas");
        string outDir = gi + 1 < args.Length && !args[gi + 1].StartsWith("--") ? args[gi + 1] : "schemas";
        Directory.CreateDirectory(outDir);

        (string file, Type type)[] roots =
        [
            ("allegiance-core.schema.json", typeof(Allegiance.Factions.Model.Core)),
            ("allegiance-faction.schema.json", typeof(Allegiance.Factions.Model.Faction)),
            ("allegiance-manifest.schema.json", typeof(Allegiance.Factions.Serialization.Manifest)),
            ("world.schema.json", typeof(WorldDef)),
            ("map.schema.json", typeof(MapDef)),
        ];
        foreach (var (file, type) in roots)
        {
            string path = Path.Combine(outDir, file);
            File.WriteAllText(path, Allegiance.Factions.Schema.YamlJsonSchema.Generate(type));
            Console.WriteLine($"[SimServer] gen-schemas: wrote {path}");
        }
        return 0;
    }

    Console.Error.WriteLine(
        "[SimServer] --gen-schemas is authoring-time tooling and is not part of the NativeAOT build. "
            + "Run it from source: dotnet run --project server -- --gen-schemas [<outdir>]"
    );
    return 2;
}

// Standalone sim server entry point: Kestrel hosts one WebSocket endpoint (/game); a
// dedicated thread runs the fixed-dt 30 Hz authoritative simulation with a wall-clock
// accumulator and fans out AOI snapshots after each step. The server is the SINGLE authority
// and also hosts the lobby (team/ready) — clients connect directly by ip:port, download all
// content from the server, and never talk to any database.
//   Usage: dotnet run [--port 8090] [--seed N] [--secret PW] [--autostart] [--ai-commanders] [--tick-stats] [--content manifest.yaml] [--world world.yaml]
// Listen port: PORT (PaaS like Railway inject it and route their HTTPS edge to it) wins, then
// SIM_PORT (compose/self-host), else the 8090 default. A --port flag below overrides all of these.
int port =
    int.TryParse(Environment.GetEnvironmentVariable("PORT"), out var pe) ? pe
    : int.TryParse(Environment.GetEnvironmentVariable("SIM_PORT"), out var sp) ? sp
    : 8090;

// World-layout seed sourcing. By DEFAULT the seed is rolled FRESH (cryptographically random) at boot
// and again for every match (see BuildWorldForMap), so each launch — and each match, even on the same
// map — reshuffles bases/asteroids/alephs and players must explore rather than memorize a layout.
// Pin it with SIM_SEED / --seed (flag wins over env, matching the SIM_MAP/--map convention) to
// reproduce an EXACT layout for tests / benchmarks / bug repro: a pinned seed is used everywhere
// (boot world, every match world) and the per-match reroll is suppressed. Every rolled seed is logged
// so any live layout can be reproduced later with --seed. SIM_SEED pins the WORLD only; the sim's
// own runtime RNG (PIG patrol waypoints, launch-exit pick, warp-exit jitter) has a separate knob,
// SIM_RNG_SEED, read in the Simulation ctor — unset there too means time-seeded, as in production.
static ulong RandomSeed()
{
    Span<byte> b = stackalloc byte[8];
    System.Security.Cryptography.RandomNumberGenerator.Fill(b);
    return BitConverter.ToUInt64(b);
}
ulong? pinnedSeed = ulong.TryParse(Environment.GetEnvironmentVariable("SIM_SEED"), out var envSeed) ? envSeed : null;

// Optional shared-secret password. Empty (default) = open server: any client may connect.
string secret = Environment.GetEnvironmentVariable("SIM_SECRET") ?? "";

// Skip the lobby ready-up gate and run a perpetual match (for bots / benchmarking / dev
// iteration). Off by default: a real game readies up in the lobby.
bool autoStart = (Environment.GetEnvironmentVariable("SIM_AUTOSTART") ?? "") is "1" or "true";

// Performance runs only (Sim/StressPlan.cs): fill the match with a scripted crowd, and time every tick.
string? stressSpec = Environment.GetEnvironmentVariable("SIM_STRESS");
bool tickStats = false;

// Let the AI command every team, also those with players on them (while PIGs are on). Off by default:
// it only runs teams without players. The host can switch it live with /aicommanders on|off.
bool aiCommanders = (Environment.GetEnvironmentVariable("SIM_AI_COMMANDERS") ?? "") is "1" or "true";

// Per-server content (Stage-1 content pipeline, canonical Allegiance.Factions format). Content is
// authored ENTIRELY in YAML — there is no compile-in content. By DEFAULT the server loads the bundle
// shipped next to the binary (content/core/core.manifest.yaml in the output folder, resolved
// relative to the assembly — never an absolute hardcoded path). --content/CONTENT_PATH overrides that
// LOCATION with a different complete bundle MANIFEST. The bundle must exist + load + validate (the
// YAML is the single source of truth, so there is no fallback); a missing/malformed/invalid bundle
// fails fast. Mirrors the --secret/SIM_SECRET pattern.
string defaultContentPath = Path.Combine(AppContext.BaseDirectory, "content", "core", "core.manifest.yaml");
string? contentOverride = Environment.GetEnvironmentVariable("CONTENT_PATH");

// WORLD/SIM tuning (separate from the faction/tech-tree bundle manifest): the standalone
// content/core/world.yaml next to the binary carries the world defaults (sector scale/radius,
// asteroid density, fog) + server-side ai/combat/mechanics/seeding tuning. SIM_WORLD / --world
// points at a replacement file; a missing/malformed world file fails fast at boot.
string defaultWorldPath = Path.Combine(AppContext.BaseDirectory, "content", "core", "world.yaml");
string? worldOverride = Environment.GetEnvironmentVariable("SIM_WORLD");

// MAP selection (separate from the faction/tech-tree content). Stock maps ship at
// content/maps/*.yaml next to the binary; SIM_MAPS_DIR / --maps-dir points at an additional folder
// (e.g. a Docker volume) whose map files extend/override the stock set. SIM_MAP / --map picks the
// active map BY NAME (default "Brimstone Gambit"); an unknown name fails fast at boot.
string stockMapsDir = Path.Combine(AppContext.BaseDirectory, "content", "maps");
string? extraMapsDir = Environment.GetEnvironmentVariable("SIM_MAPS_DIR");
string selectedMap = (Environment.GetEnvironmentVariable("SIM_MAP") ?? "").Trim() is { Length: > 0 } m
    ? m
    : MapLoader.DefaultMapName;
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--autostart")
        autoStart = true;
    if (args[i] == "--ai-commanders")
        aiCommanders = true;
    if (args[i] == "--tick-stats")
        tickStats = true;
    if (i >= args.Length - 1)
        continue;
    if (args[i] == "--port")
        port = int.Parse(args[i + 1]);
    if (args[i] == "--seed")
        pinnedSeed = ulong.Parse(args[i + 1]);
    if (args[i] == "--secret")
        secret = args[i + 1];
    if (args[i] == "--content")
        contentOverride = args[i + 1];
    if (args[i] == "--world")
        worldOverride = args[i + 1];
    if (args[i] == "--map")
        selectedMap = args[i + 1];
    if (args[i] == "--maps-dir")
        extraMapsDir = args[i + 1];
    if (args[i] == "--stress")
        stressSpec = args[i + 1];
}

// Resolve the boot seed now that flag + env are both known: pinned value if the operator supplied
// one, else a fresh random roll. This seed builds the boot world + the seed-agnostic MapCatalog
// previews; unpinned matches reroll their own seed at match start (BuildWorldForMap).
ulong seed = pinnedSeed ?? RandomSeed();

// ---- Host + logging ----
// Build the ASP.NET host early so the console logger (appsettings.json: timestamps + per-category
// levels, overridable at runtime via Logging__LogLevel__*) is live before content/map load and the
// sim objects. Building the host does NOT start Kestrel — only app.Run() (bottom) does — so this is
// safe to do up front. Runtime diagnostics now go through ILogger; the one-shot CLI subcommands
// above and the FATAL boot-abort messages below stay on Console (command results, not logging).
// Content root = the binary's directory, NOT the working directory: appsettings.json (log format +
// levels) ships beside the binary, and a packaged server is started from wherever its supervisor
// happens to be (the release image's entrypoint, systemd, an AppImage's AppRun never `cd`).
var builder = WebApplication.CreateBuilder(
    new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory }
);
builder.WebHost.ConfigureKestrel(k => k.ListenAnyIP(port));
var app = builder.Build();
var loggerFactory = app.Services.GetRequiredService<ILoggerFactory>();
var log = loggerFactory.CreateLogger("SimServer");

// ---- Auto-update (server/Update, docs/adr/0005) ----
// Is this a PACKAGED install (Velopack: on Linux, one AppImage)? Decided before anything else so the
// boot line below can say which release this is. A source build / plain publish is simply "no".
var updateLog = loggerFactory.CreateLogger("SimServer.Update");
var updateOptions = AutoUpdateOptions.Resolve(
    args,
    Environment.GetEnvironmentVariable,
    AutoUpdateOptions.DetectContainer(Environment.GetEnvironmentVariable, File.Exists),
    AutoUpdateOptions.DetectServiceManager(Environment.GetEnvironmentVariable),
    out var updateConfigProblems
);
foreach (var problem in updateConfigProblems)
    Log.UpdateConfigProblem(updateLog, problem);
var packagedInstall = VelopackBootstrap.TryStart(updateLog);
IServerUpdateBackend updateBackend =
    updateOptions.SimulatedVersion is { } simulatedRelease && packagedInstall is null
        ? new SimulatedUpdateBackend(simulatedRelease)
    : packagedInstall is not null ? new VelopackUpdateBackend(packagedInstall, updateOptions, updateLog)
    : new NullUpdateBackend("not a packaged install: a source build or a plain publish folder");
string? serverVersion = ServerBuildInfo.Resolve(
    (updateBackend as VelopackUpdateBackend)?.CurrentVersion,
    ServerBuildInfo.AssemblyVersion(),
    Environment.GetEnvironmentVariable("SIM_BUILD_VERSION")
);

// The static asset/content helpers have no instance to inject into — hand them the boot logger now,
// before ContentLoader.Load (which merges GLB hardpoints and loads sim models) runs below.
SimAssets.Logger = loggerFactory.CreateLogger("SimServer.Assets");
HardpointGeometryMerge.Logger = loggerFactory.CreateLogger("SimServer.Content");
ContentLoader.Logger = loggerFactory.CreateLogger("SimServer.Content");

// Resolve content BEFORE the sim: load the YAML bundle, then validate. The client has no
// compile-time fallback, so a malformed/incomplete def set must fail HERE (clear error, refuse to
// start) rather than surfacing mid-match as a server KeyNotFound or a client desync.
bool explicitContent = !string.IsNullOrWhiteSpace(contentOverride);
string contentPath = explicitContent ? contentOverride! : defaultContentPath;
bool explicitWorld = !string.IsNullOrWhiteSpace(worldOverride);
string worldPath = explicitWorld ? worldOverride! : defaultWorldPath;
ContentSet content;
try
{
    content = ContentLoader.Load(contentPath, worldPath);
}
catch (Exception ex)
{
    Console.Error.WriteLine(
        $"[SimServer] FATAL: failed to load content '{contentPath}' / world '{worldPath}': {ex.Message}"
    );
    return;
}
var contentErrors = ContentValidator.Validate(
    content.Ships,
    content.Weapons,
    content.Bases,
    content.CargoItems,
    content.Techs,
    content.Developments,
    content.StationCatalog,
    content.Equipment,
    content.Drones
);
if (contentErrors.Count > 0)
{
    Console.Error.WriteLine($"[SimServer] FATAL: content validation failed ({contentErrors.Count} error(s)):");
    foreach (var e in contentErrors)
        Console.Error.WriteLine($"  - {e}");
    return;
}
Log.ContentLoaded(log, contentPath, explicitContent ? " (overrides default location)." : " (default).");
Log.WorldLoaded(log, worldPath, explicitWorld ? " (overrides default location)." : " (default).");

// Auth posture: with no secret the server is OPEN (anyone may join) — fine for LAN / dev /
// benchmarking, but set --secret/SIM_SECRET before exposing it to untrusted networks.
if (secret.Length == 0)
    Log.OpenServer(log);
else
    Log.AuthEnabled(log);
if (autoStart)
    Log.AutostartOn(log);

// Pluggable backends (server/Backend) — in-process defaults today, swap-in seams later.
IAuthenticator auth = secret.Length == 0 ? new OpenAuthenticator() : new SharedSecretAuthenticator(secret);
IPlayerDirectory players = new InMemoryPlayerDirectory();
IMatchmaker matchmaker = new ReadyUpMatchmaker(autoStart);

// Match reporting (plan §1.3): private servers only log; a lobby-published server gets the spooling
// LobbyMatchReporter below, once its registrar (= lobby identity) exists. The sim loop captures
// `results` by reference, so the swap happens before the loop thread starts.
IMatchResultSink results = new LoggingMatchResultSink(loggerFactory.CreateLogger<LoggingMatchResultSink>());
LobbyMatchReporter? matchReporter = null;

// The Listing the CURRENT match started under (null = unlisted at start → never reported).
string? matchListingId = null;

// MAP: load the available maps (stock + operator-supplied), resolve the selected one by name, and
// overlay its sector layout onto the world config. Fail fast (like content) on a bad/nameless map
// file or an unknown selection so the operator gets a clear boot error instead of a wrong arena.
MapDef selectedMapDef;
IReadOnlyList<MapCatalogEntry> mapCatalog;
IReadOnlyDictionary<string, MapDef> maps;

// Pristine (pre-ApplyTo) world config, kept so a runtime map switch can clone + re-apply a different
// map's overrides onto a clean base (ApplyTo mutates sectors/scale/radius in place).
WorldConfig pristineWorldCfg = MapCatalog.Clone(content.World);
try
{
    maps = MapLoader.LoadAvailable(stockMapsDir, extraMapsDir);
    selectedMapDef = MapLoader.Resolve(maps, selectedMap);
    // Build the client-facing map catalog from the PRISTINE world config, before ApplyTo mutates
    // content.World for the live arena (Build clones per map, so this doesn't disturb it).
    mapCatalog = MapCatalog.Build(maps, content.World, seed, content.Bases[0].MaxHealth, content.Start, content.Ships);
    MapLoader.ApplyTo(selectedMapDef, content.World);
    Log.MapLoaded(
        log,
        selectedMapDef.Name!,
        selectedMapDef.Sectors.Count,
        string.IsNullOrWhiteSpace(extraMapsDir) ? "." : $"; extra maps dir '{extraMapsDir}'."
    );
}
catch (Exception ex)
{
    Console.Error.WriteLine($"[SimServer] FATAL: failed to load map '{selectedMap}': {ex.Message}");
    return;
}
string mapName = selectedMapDef.Name!.Trim();

// Base health (the win-condition hull) comes from the content's base def — the validator guarantees
// at least one base, so [0] is safe — so a YAML-tuned base max-health is the server's authority too.
var world = new World(
    seed,
    content.World,
    content.Bases[0].MaxHealth,
    content.Start,
    content.Ships,
    content.Bases,
    loggerFactory.CreateLogger<World>()
);
var sim = new Simulation(world, content, loggerFactory.CreateLogger<Simulation>())
{
    AiCommandersForAll = aiCommanders,
    Stress = StressPlan.Parse(stressSpec),
};
if (aiCommanders)
    Log.AiCommandersOn(log, sim.PigsEnabled ? "" : " PIGs are off: it starts once they are on (SIM_PIGS=1 or /pigs on).");
var hub = new ClientHub(sim, auth, players, matchmaker, mapName, mapCatalog, loggerFactory.CreateLogger<ClientHub>());

// Lobby integration: the sim polls the matchmaker to leave the lobby, and tells the hub when
// it returns to the lobby so ready flags reset. Both run on the sim thread.
sim.ShouldStartMatch = hub.ShouldStartMatch;
sim.OnReturnToLobby = hub.OnReturnToLobby;

// Map switch: build the arena from the lobby-selected map at match start (not the boot default).
// Clone the pristine config, overlay the picked map, and construct a fresh World — same recipe as
// MapCatalog.Build. Runs on the sim thread inside StartMatch; the hub then re-Welcomes every client.
World? BuildWorldForMap(string name)
{
    if (!maps.TryGetValue(name, out var def))
        return null;
    var cfg = MapCatalog.Clone(pristineWorldCfg);
    MapLoader.ApplyTo(def, cfg);
    // Reroll the layout for each match unless the operator pinned a seed: a fresh random seed
    // reshuffles bases/asteroids/alephs at every match start (even restarting the same map), so
    // players must re-scout. A pinned seed reuses the boot seed for an exact repro. Log the rolled
    // seed so any live layout can be reproduced later with --seed.
    ulong matchSeed = pinnedSeed ?? RandomSeed();
    Log.MatchWorldSeed(log, name, matchSeed);
    return new World(
        matchSeed,
        cfg,
        content.Bases[0].MaxHealth,
        content.Start,
        content.Ships,
        content.Bases,
        loggerFactory.CreateLogger<World>()
    );
}
sim.BuildMatchWorld = () =>
{
    sim.MatchMapName = hub.SelectedMap; // frozen into the match report
    return BuildWorldForMap(hub.SelectedMap);
};

// One result shape for every ending (win-condition / reset / shutdown): the sim's ledger joined
// with the hub's pilot memo, attributed to the Listing the match started under.
MatchResultInfo BuildMatchResult(string endReason) =>
    MatchReportBuilder.Build(
        sim.MatchId,
        sim.MatchMapName,
        sim.MatchStartedAt,
        DateTimeOffset.UtcNow,
        sim.Winner,
        endReason,
        sim.MatchStats,
        sim.World.TeamCount,
        sim.GarrisonsDestroyed,
        sim.OutpostsDestroyed,
        hub.PilotIdentitySnapshot(),
        matchListingId
    );
sim.OnMatchStart = hub.OnMatchStart;
sim.OnMatchResultCleared = hub.OnMatchResultCleared;

// Behind the hosting layer's TLS-terminating proxy (wss:// -> ws://:8090): honour the
// X-Forwarded-* headers so the request scheme/remote IP reflect the real client. Clear the
// default loopback-only trust so the headers are accepted from the proxy (compose network /
// host ingress); tighten to known proxy IPs if the sim server is ever directly reachable.
var fwd = new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
};
fwd.KnownIPNetworks.Clear();
fwd.KnownProxies.Clear();
app.UseForwardedHeaders(fwd);
app.UseWebSockets();

// Lightweight reachability/health probe target: the public lobby GETs this to decide whether we
// are directly joinable (a reachable port -> advertise direct WebSocket; else clients use WebRTC).
// Also doubles as a container/systemd healthcheck. Not part of the game protocol.
app.MapGet("/health", () => Results.Text("wivuu-sim"));

// Which release this server is, as plain text ("unknown" for an unstamped source build). Its own
// route on purpose: /health must stay the fixed token the lobby's reachability probe matches.
app.MapGet("/version", () => Results.Text(serverVersion ?? "unknown"));
app.Map("/game", async context =>
{
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = 400;
        return;
    }
    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    await hub.HandleConnection(new WebSocketTransport(socket), context.RequestAborted);
});

// ---- Sim loop: fixed 1/30 s steps, wall-clock accumulator, bench stats ----
var cts = new CancellationTokenSource();

// Empty-server idle reset: once the last client disconnects, give a short grace window (for
// quick reconnects / page refreshes), then tear the match down to a clean idle lobby. The
// server then sits idle — no ships, no PIGs, matchmaker waiting — until players rejoin and
// ready up. Wall-clock so it's independent of how many ticks the (now empty) sim runs.
const double EmptyResetMs = 5_000; // end + reset within 5 s of the server going empty
double? emptySinceMs = null;

// Dormant = nobody connected and that idle lobby reached: no tick has to be on time, so after a tick the
// loop sleeps until a client registers, still stepping once per nap to run whatever the sim polls. A few
// naps in, once boot or the last match is over, it hands the garbage they left back to the OS. After that
// a gen0 a minute recycles what idling itself allocates (timers, the lobby socket): left alone, that keeps
// touching fresh memory until the gen0 budget runs out, which took a hosted server 65 MB and more of billed
// memory on Railway, about 4 MB an hour.
// The gen0s don't reach everything idling leaves behind, though: a listed server idle for two weeks on
// 0.0.19 still grew about 0.9 MB an hour (65 to 367 MB) until a match's full collection took it back to
// 123 MB. So the full collection also repeats every SIM_DORMANT_GC_MINUTES (default 60, 0 = only once per
// dormant stretch) and logs what it found. Blocking costs nothing here: nobody is connected.
const int DormantNapMs = 1_000;
const int DormantCollectAfterNaps = 5;
const int DormantGen0EveryNaps = 60;
int dormantGcMinutes = int.TryParse(Environment.GetEnvironmentVariable("SIM_DORMANT_GC_MINUTES"), out var gcMinutes)
    ? Math.Clamp(gcMinutes, 0, 7 * 24 * 60)
    : 60;
int dormantFullEveryNaps = dormantGcMinutes * 60_000 / DormantNapMs;
WaitHandle[] dormantWakers = [hub.ClientArrived, cts.Token.WaitHandle];
int dormantNaps = 0;

// The dormant full collection (once per dormant stretch, then every SIM_DORMANT_GC_MINUTES), logged with
// what it found. The generation sizes the previous collection left (normally the minute gen0) say where
// the build-up sits: gen1/gen2 garbage the gen0s promoted, or memory the GC freed but kept committed. The
// working set is roughly what the host bills.
void CollectDormantFull()
{
    var lastGc = GC.GetGCMemoryInfo();
    long heapBefore = GC.GetTotalMemory(forceFullCollection: false);
    long workingSetBefore = Environment.WorkingSet;
    long started = Stopwatch.GetTimestamp();
    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    var after = GC.GetGCMemoryInfo();
    Log.DormantFullCollection(
        log,
        Mb(heapBefore),
        Mb(GC.GetTotalMemory(forceFullCollection: false)),
        Mb(lastGc.GenerationInfo[1].SizeAfterBytes),
        Mb(lastGc.GenerationInfo[2].SizeAfterBytes),
        Mb(lastGc.GenerationInfo[3].SizeAfterBytes),
        Mb(lastGc.TotalCommittedBytes),
        Mb(after.TotalCommittedBytes),
        Mb(workingSetBefore),
        Mb(Environment.WorkingSet),
        ms,
        GC.CollectionCount(1),
        GC.CollectionCount(2)
    );

    static double Mb(long bytes) => Math.Round(bytes / 1048576.0, 1);
}

var simThread = new Thread(() =>
{
    double dtMs = 1000.0 / Simulation.TickHz;
    var clock = Stopwatch.StartNew();
    double next = clock.Elapsed.TotalMilliseconds;
    var ticks = tickStats || sim.Stress is not null ? new TickStats(log) : null;

    while (!cts.IsCancellationRequested)
    {
        double now = clock.Elapsed.TotalMilliseconds;
        if (now < next)
        {
            Thread.Sleep(now + 1 < next ? 1 : 0);
            continue;
        }
        next += dtMs;
        if (now - next > 500)
            next = now; // fell far behind (debugger etc.): re-anchor

        double t0 = clock.Elapsed.TotalMilliseconds;
        sim.Step();
        double stepped = clock.Elapsed.TotalMilliseconds;
        hub.AfterStep();
        ticks?.Add(t0, stepped, clock.Elapsed.TotalMilliseconds, dtMs, sim.Ships.Count, hub.ConnectionCount);
        // Recycle the match once the server has been empty for the grace window: end whatever
        // was running and reset to a clean idle lobby. IsIdle makes this fire once per empty
        // spell (not every tick); reconnecting before the window elapses cancels the reset.
        bool recycled = false;
        bool empty = hub.ConnectionCount == 0;
        if (empty)
        {
            emptySinceMs ??= now;
            if (now - emptySinceMs.Value >= EmptyResetMs && !sim.IsIdle)
            {
                sim.ResetMatch();
                recycled = true;
            }
        }
        else
        {
            emptySinceMs = null;
        }
        // Match reporting — checked AFTER the reset above so a JustReset raised by ResetMatch is
        // seen this iteration (Step clears the one-step flags at its next start).
        if (sim.JustStarted)
        {
            matchListingId = hub.LobbyIdentity.ListingId;
            results.OnMatchStarted(new MatchStartInfo(sim.MatchId, sim.MatchMapName, sim.MatchStartedAt, matchListingId));
        }
        if (sim.JustEnded)
            results.ReportResult(BuildMatchResult(StellarAllegiance.Shared.Lobby.MatchEndReason.WinCondition)); // one-shot
        if (sim.JustReset)
            results.ReportResult(BuildMatchResult(StellarAllegiance.Shared.Lobby.MatchEndReason.Reset));
        // The recycle's second half, AFTER the reports above have read the ledger: nobody is left to
        // read the post-match board, so wipe the result and the next pilot to join starts at zero
        // rather than inside a match they never played (issue #110).
        if (recycled)
            sim.ClearMatchResult();

        if (empty && sim.IsIdle)
        {
            ++dormantNaps;
            if (
                dormantNaps == DormantCollectAfterNaps
                || dormantFullEveryNaps > 0
                    && dormantNaps > DormantCollectAfterNaps
                    && (dormantNaps - DormantCollectAfterNaps) % dormantFullEveryNaps == 0
            )
                CollectDormantFull();
            else if (dormantNaps % DormantGen0EveryNaps == 0)
                GC.Collect(0, GCCollectionMode.Forced, blocking: true);
            WaitHandle.WaitAny(dormantWakers, DormantNapMs);
            next = clock.Elapsed.TotalMilliseconds; // no catch-up ticks for the time spent asleep
        }
        else
        {
            dormantNaps = 0;
        }
    }
})
{
    IsBackground = true,
    Name = "SimLoop",
    Priority = ThreadPriority.AboveNormal,
};

// Opt-in public-lobby publishing: when SIM_PUBLIC_NAME is set, register with the PUBLIC_LOBBY
// (public lobby) and heartbeat. The lobby probes our port back to decide our mode — direct WebSocket
// if reachable, else WebRTC joins relayed through the lobby. No name = private (direct ws:// only).
// Start only once the HTTP server is actually listening (ApplicationStarted) so the probe reaches
// us; shares the server-lifetime token so it deregisters and stops on shutdown.
var registrar = LobbyRegistrar.FromEnv(hub, port, secret.Length > 0, loggerFactory);
hub.LobbyIdentity = (ILobbyIdentity?)registrar ?? NoLobbyIdentity.Instance;
if (registrar is not null)
{
    app.Lifetime.ApplicationStarted.Register(() => registrar.Start(cts.Token));
    // Results go to the public lobby through a disk spool (SIM_REPORT_SPOOL, default beside
    // sim-cache/) so an outage or crash never loses one; unlisted matches are only logged.
    matchReporter = new LobbyMatchReporter(
        new HttpClient { Timeout = TimeSpan.FromSeconds(15) },
        LobbyMatchReporter.ResolveDefaultSpoolDir(),
        loggerFactory.CreateLogger<LobbyMatchReporter>()
    )
    {
        Identity = registrar,
    };
    results = matchReporter;
}
simThread.Start();

// ---- Auto-update: the coordinator decides WHEN, the hub closes the door, the backend swaps ----
// The restart itself is the ordinary graceful shutdown (the lobby listing drops, the report spool
// drains) with one difference: the exit code says "the new build is in place, start me again".
void RestartForUpdate(int exitCode)
{
    Environment.ExitCode = exitCode;
    app.Lifetime.StopApplication();
}
var updateCoordinator = new ServerUpdateCoordinator(
    updateOptions,
    updateBackend,
    hub,
    // Nothing is installed under SIM_UPDATE_SIMULATE, so nothing is remembered across runs either.
    updateBackend is SimulatedUpdateBackend
        ? new InMemoryUpdateAttemptStore()
        : new UpdateAttemptStore(UpdateAttemptStore.ResolveDefaultPath()),
    // A dev build does not know its version (so it never compares, never warns) - except under
    // SIM_UPDATE_SIMULATE, whose whole point is to be "behind" the pretend release.
    serverVersion ?? (updateBackend is SimulatedUpdateBackend ? ServerBuildInfo.DevSentinel : null),
    TimeProvider.System,
    updateLog,
    RestartForUpdate,
    args
);

// The public lobby is the one watcher of the release feed: it tells this server which release is the
// latest on every (re)connect and whenever that rises, and while that link is up this server never asks
// the feed itself. An unlisted server, or one whose link is down, falls back to the coordinator's slow
// safety-net tick.
if (registrar is not null)
{
    registrar.OnReleaseAdvertised = updateCoordinator.OnLobbyAdvert;
    registrar.OnLinkLost = updateCoordinator.OnLobbyLinkLost;
}
app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(() => updateCoordinator.RunAsync(cts.Token)));

Log.ServerListening(log, port, seed, world.Asteroids.Count);
app.Run();
cts.Cancel();

// Mid-match shutdown: the sim thread stops on the token; report a non-counting "shutdown" ending
// for the live match and give the spool a moment to deliver (anything left is re-sent next boot).
simThread.Join(TimeSpan.FromSeconds(2));
if (sim.Phase == Simulation.PhaseActive && matchListingId is not null)
    results.ReportResult(BuildMatchResult(StellarAllegiance.Shared.Lobby.MatchEndReason.Shutdown));
if (matchReporter is not null)
{
    matchReporter.DrainAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
    matchReporter.DisposeAsync().AsTask().GetAwaiter().GetResult();
}

// Feature switch for reflection-only tooling (--gen-schemas). NOT RuntimeFeature.IsDynamicCodeSupported:
// with PublishAot in the csproj the SDK writes that switch as false into the JIT build's runtimeconfig
// too (dev runs deliberately mimic the AOT feature set), so it cannot tell `dotnet run` from the native
// binary. This one is given the value `false` only inside the native link (SimServer.csproj, target
// ConfigureNativeLink): the AOT compiler then folds the getter to false and drops the guarded branch;
// everywhere else the switch is unset and the tooling is available.
static class SchemaTooling
{
    // IL4000: the analyzer cannot see the csproj, so it cannot prove "false whenever trimmed". The
    // compiler can: if the switch were ever missing from the link, the guarded call would fail the
    // publish with IL2026/IL3050 rather than ship.
#pragma warning disable IL4000
    [FeatureSwitchDefinition("SimServer.SchemaTooling.IsSupported")]
    [FeatureGuard(typeof(RequiresUnreferencedCodeAttribute))]
    [FeatureGuard(typeof(RequiresDynamicCodeAttribute))]
    public static bool IsSupported =>
        AppContext.TryGetSwitch("SimServer.SchemaTooling.IsSupported", out bool enabled) ? enabled : true;
#pragma warning restore IL4000
}
