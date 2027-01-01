using System.Buffers;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SimServer.Content;
using SimServer.Sim;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Lobby;
using StellarAllegiance.Shared.Net;

namespace SimServer.Net;

// Connection registry + snapshot fan-out. Socket receive tasks feed the sim's intake
// queues; the sim thread calls AfterStep() once per tick, which builds each client's
// AOI-filtered snapshot and posts it to that client's bounded outbound channel (slow
// clients drop old snapshots instead of stalling the tick — the unreliable-ish semantics
// the plan wants, approximated over TCP).
public sealed partial class ClientHub : ICommsHub
{
    private readonly Comms _comms; // chat, wings, quick calls, answers to orders, votes and money

    // The most sides a map may have: what per-team storage is sized for, and what tells a real side from the
    // NoTeam spectator above them. How many sides there are right now is SideCount.
    private const int TeamCount = World.MaxSupportedTeams;

    // The sides of the match being played, or in the lobby those of the map that is up next.
    private int SideCount =>
        _sim.Phase == Simulation.PhaseLobby
        && _mapCatalog.FirstOrDefault(m => m.Name == _selectedMap) is { TeamCount: > 0 } map
            ? map.TeamCount
            : _sim.World.TeamCount;

    // AOI is a distance LOD, not a fixed count: a same-sector ship streams at a cadence
    // chosen by its distance from the viewer — full rate (every tick) inside FullRateRadius,
    // every MidEveryTicks out to MidRateRadius, every CoarseEveryTicks beyond. A same-sector
    // ship that is MOVING (see the motion policy below) rides the MID cadence at ANY distance
    // regardless of the tiers, and — with the full-rate radius knob on — the FULL cadence out
    // to MovingFullRateRadius. EVERY other-sector ship also refreshes at the coarse rate so
    // radar/minimap awareness stays whole. Tiering by distance instead of ranking the nearest
    // N drops the per-client per-tick sort: we threshold rather than order. MaxRecords is only a
    // worst-case backstop for a furball packed inside R1 — that rare overflow is the one path
    // that still sorts. All tunable from the environment so the LOD can be swept without recompiling.
    private static readonly float FullRateRadius = EnvF("SIM_FULLRATE_RADIUS", 600f);
    private static readonly float MidRateRadius = EnvF("SIM_MIDRATE_RADIUS", 1500f);
    private static readonly int MidEveryTicks = Math.Max(1, EnvI("SIM_MID_EVERY", 4));
    private static readonly int CoarseEveryTicks = Math.Max(1, EnvI("SIM_COARSE_EVERY", (int)Simulation.TickHz / 2));
    private static readonly int MaxRecords = Math.Max(1, EnvI("SIM_MAX_RECORDS", 96));

    // Motion-based streaming policy (general — NOT a ship-kind special case). A same-sector ship
    // whose speed exceeds the moving threshold streams at least at the MID cadence regardless of
    // distance: a distant mover would otherwise refresh only on the ~500 ms coarse keepalive,
    // which reads as jerky station-keeping against the smoothly-predicted own ship — and the
    // watchable slow-mover motion (miners, drifting hulls, any ship under thrust) is exactly what
    // exposes it. Bang-bang trajectories in particular undersample badly below mid rate. Speed is
    // hysteretic (enter high, exit low) so a ship hovering at the boundary doesn't flap its
    // cadence tick-to-tick; the per-ship bit is computed once per tick in AfterStep and keyed by
    // ShipId (the ships list is index-unstable — despawns compact it). MovingFullRateRadius
    // additionally promotes movers inside that radius to the FULL cadence (0 = off); a promoted
    // mid->full mover costs ~+1.8 KB/s (79 B x 22.5 extra ticks/s). A handful of movers at mid (or
    // full) rate is negligible bandwidth; cross-sector movers stay coarse (radar blips).
    private static readonly float MovingEnterSpeed = EnvF("SIM_MOVING_SPEED_ENTER", 2.0f);
    private static readonly float MovingExitSpeed = EnvF("SIM_MOVING_SPEED_EXIT", 1.0f);
    private static readonly float MovingFullRateRadius = EnvF("SIM_MOVING_FULLRATE_RADIUS", 1500f);

    // AOI broad-phase grid cell (server/Net only — distinct from the sim's 160 u collision grid,
    // which is far too fine for these radii). Held >= FullRateRadius so a viewer's full-rate set
    // is always covered by its 3x3x3 (AoiCellRadius=1) cell neighborhood; AfterStep gathers
    // candidates from those cells instead of scanning every ship in the world.
    private static readonly float AoiGridCell = MathF.Max(FullRateRadius, EnvF("SIM_AOI_GRID_CELL", 600f));
    private static readonly int AoiCellRadius = (int)MathF.Ceiling(FullRateRadius / AoiGridCell);

    // Fan out per-client snapshots across cores once the connection count makes the fork/join
    // worth it; below this, the sequential loop avoids the overhead. Tunable for measurement.
    private static readonly int ParallelClientThreshold = Math.Max(1, EnvI("SIM_PARALLEL_THRESHOLD", 24));

    // Persistent snapshot worker threads pulling clients off a Channel (vs spinning up tasks per
    // tick). Default leaves a core for the sim thread + Kestrel. 0 = no pool (sim thread builds
    // every snapshot itself), for A/B against the threaded path.
    private static readonly int SnapshotWorkers = Math.Max(
        0,
        EnvI("SIM_SNAPSHOT_WORKERS", Math.Max(1, Environment.ProcessorCount - 1))
    );

    // Squared radii precomputed once (the LOD thresholds are constants) instead of per snapshot.
    private static readonly float FullRateRadiusSq = FullRateRadius * FullRateRadius;
    private static readonly float MidRateRadiusSq = MidRateRadius * MidRateRadius;

    // Squared motion thresholds. Enter/exit form the hysteresis band (a ship becomes "moving" only
    // above enter, and stays moving until it drops below exit). MovingFullRateRadiusSq <= 0 disables
    // the full-rate promotion, leaving only the mid-rate floor.
    private static readonly float MovingEnterSpeedSq = MovingEnterSpeed * MovingEnterSpeed;
    private static readonly float MovingExitSpeedSq = MovingExitSpeed * MovingExitSpeed;
    private static readonly float MovingFullRateRadiusSq = MovingFullRateRadius * MovingFullRateRadius;

    private static float EnvF(string k, float d) => float.TryParse(Environment.GetEnvironmentVariable(k), out var v) ? v : d;

    private static int EnvI(string k, int d) => int.TryParse(Environment.GetEnvironmentVariable(k), out var v) ? v : d;

    private static int CellOf(float v) => (int)MathF.Floor(v / AoiGridCell);

    // Upper bound on AnchorSector streams (Client.LastAnchor is sized by it; RegisterStreams asserts).
    private const int MaxAnchorStreams = 4;

    private sealed class Client
    {
        public int Id;
        public byte Team;

        // Receive side of this connection (the hub's receive loop reads/rejects/closes on it).
        // The write side lives in Out — see OutboundChannel.cs for the reliable/lossy tiers.
        public IClientTransport Transport = null!;
        public OutboundChannel Out = null!;
        public ulong ShipId;

        // For the roster: the ladder points its join token carried, and what its pings last said.
        public int? LadderPoints;
        public ushort PingMs;
        public bool Away;
        public ushort ShownPingMs; // the ping in the last roster that went out

        // The last AwarenessMessage sent, so only a change goes out (default = none yet: no ship has id 0).
        public AwarenessMessage Awareness;

        // Reconnect token, minted at Hello and handed to the client in its Welcome. A returning
        // client re-presents it to reclaim a ship the sim is still holding (held-orphans). Stored
        // as hex for the token<->orphan dictionary key.
        public string Token = "";

        // Set when the client sends MsgBye: a voluntary leave frees its ship immediately instead
        // of parking it for the reconnect grace window. A bare socket close (no Bye) is an
        // unexpected drop and DOES park the ship.
        public bool Leaving;

        // AOI anchor, cached each tick by AfterStep's sequential pre-pass (own ship pos/sector,
        // or the home-sector origin before a ship exists) so the parallel snapshot build reads
        // it without touching the sim's locked client→ship map.
        public Vec3 AnchorPos;
        public uint AnchorSector;

        // Per-client pick scratch, pre-sized past the typical coarse-tick fan-out so it doesn't
        // grow-and-realloc each tick. Reused every snapshot; never escapes the owning client.
        public List<(float Dist2, int Index)> Scratch = new(256);

        // Fog reveal cursors (F3): how far into this client's team reveal LOGS it has been streamed.
        // Seeded to the log lengths at Welcome-build time (atomically under DiscoverLock, so the Welcome
        // snapshot and the cursor can't gap/dup), then advanced as bounded MsgReveal slices are sent.
        // A team change / match reseed re-sends Welcome, which re-seeds these to the new team's logs.
        public int RevealBaseCur,
            RevealRockCur,
            RevealAlephCur,
            RevealSectorCur;

        // Per AnchorSector stream (ClientHub.Streams.cs, one slot each): the anchor sector its last
        // successfully-enqueued frame was built for. uint.MaxValue = never sent, so the first AfterStep
        // after Hello always sends; a divergence from AnchorSector (a warp) forces a fresh frame even on
        // a plain no-change tick — otherwise the new sector's set never streams in and the old sector's
        // never prunes. Advanced only on a successful enqueue (the reveal-cursor convention).
        public readonly uint[] LastAnchor = FreshAnchors();

        private static uint[] FreshAnchors()
        {
            var a = new uint[MaxAnchorStreams];
            Array.Fill(a, uint.MaxValue);
            return a;
        }
    }

    // Per-tick record scratch (sim thread only): every alive ship's quantized record is
    // serialized ONCE here, then each client's snapshot memcpys the slices its AOI picks —
    // instead of re-serializing the same ship up to ConnectionCount times. _recordOffset
    // maps ship-list index -> byte offset in _recordScratch (-1 = dead, not serialized).
    private byte[] _recordScratch = new byte[64 * Protocol.ShipRecordSize];
    private int[] _recordOffset = new int[64];

    // Per-tick missile record scratch (sim thread only), index-aligned to _sim.Missiles: every
    // in-flight missile's 35-byte record is serialized once here, then each client's MsgMissiles
    // frame memcpys the slices its AOI picks (mirrors _recordScratch for ships).
    private byte[] _missileScratch = new byte[16 * Protocol.MissileRecordSize];

    // AOI broad-phase, rebuilt by AfterStep on plain/mid ticks (coarse ticks full-scan, so they
    // skip it): sector -> cell -> ship-list indices. A viewer gathers same-sector candidates
    // from its cell neighborhood (full rate) or its whole sector (mid) instead of scanning all
    // ships. Cell lists are recycled through _cellPool so the rebuild allocates nothing steady
    // state. _shipIndexById maps ShipId -> ship-list index for O(1) own-ship anchor lookup.
    // Built on the sim thread before the (possibly parallel) fan-out, then only read.
    private readonly Dictionary<uint, Dictionary<(int, int, int), List<int>>> _aoiGrid = new();
    private readonly Stack<List<int>> _cellPool = new();
    private readonly Dictionary<ulong, int> _shipIndexById = new();

    // Per-ship motion classification for the motion-based streaming policy (computed once per tick
    // in AfterStep, then only read by the fan-out). _moving is index-aligned to the ships list for
    // O(1) lookup in the snapshot build; _movingIndices is the (small) set of moving ship indices
    // walked directly by the full-rate promotion (the plain-tick neighborhood gather only reaches
    // ~R1, so a promoted mover past it wouldn't otherwise be visited). _wasMoving is the persistent
    // hysteresis memory keyed by ShipId (survives tick-to-tick; the ships list index is not stable),
    // pruned of despawned ids on the [aoi-stats] cadence. _movingCount is this tick's total, logged.
    private readonly Dictionary<ulong, bool> _wasMoving = new();
    private bool[] _moving = System.Array.Empty<bool>();
    private readonly List<int> _movingIndices = new();
    private int _movingCount;

    // Snapshot worker pool. The sim thread publishes this tick's clients to _workQueue (a
    // lock-free MPMC channel); SnapshotWorkers persistent threads drain it in parallel, each
    // building one client's snapshot from the shared read-only state captured in the _dispatch*
    // fields. _fanoutPending counts items left this tick; the worker that drops it to 0 signals
    // _fanoutDone, which the sim thread blocks on so it never advances Step() (mutating ship
    // state these reads depend on) until every snapshot is built. The sim thread also drains
    // while waiting, so its core isn't idle. With SnapshotWorkers=0 the whole pool is skipped.
    private readonly Channel<Client>? _workQueue;
    private readonly ManualResetEventSlim _fanoutDone = new(false);
    private int _fanoutPending;
    private IReadOnlyList<Simulation.ShipSim> _dispatchShips = System.Array.Empty<Simulation.ShipSim>();
    private bool _dispatchMid,
        _dispatchCoarse;

    // Snapshot header values captured once per tick (identical for every client) so the workers
    // don't each re-read the sim. _aliveCount is how many ships SerializeRecords packed at the
    // front of _recordScratch — also the body of the shared coarse snapshot.
    private uint _dispatchTick;
    private byte _dispatchPhase,
        _dispatchWinner;
    private int _aliveCount;
    private readonly List<Client> _dispatchList = new(256);
    private readonly CancellationTokenSource _shutdownCts = new();

    private readonly Simulation _sim;

    // Pluggable backends (server/Backend/Backends.cs): connect-time auth, player directory,
    // matchmaker. SpacetimeDB used to own these; they're now in-process with swap-in seams.
    private readonly Backend.IAuthenticator _auth;
    private readonly Backend.IPlayerDirectory _players;
    private readonly Backend.IMatchmaker _matchmaker;
    private readonly ILogger _log;

    // The pre-match lobby (team/ready/name). The sim polls ShouldStartMatch to leave the lobby.
    private readonly Lobby _lobby = new();
    private readonly ConcurrentDictionary<int, Client> _clients = new();
    private int _nextClientId;

    // Backpressure counters shared by every client's OutboundChannel (see OutboundChannel.cs).
    private readonly OutboundStats _outStats = new();

    // Name + team of every pilot seen THIS MATCH, leavers included — the scoreboard's memo. The sim
    // ledger is keyed by client id and outlives a disconnect, but the disconnect path drops the
    // pilot from BOTH _lobby and _players, so by the time the end-of-match board is built the server
    // would otherwise have no name for them. Folded from the roster on every BroadcastLobby (which
    // runs from socket threads AND the sim thread — hence Concurrent), cleared at match start.
    private readonly ConcurrentDictionary<int, PilotIdentity> _pilotIdentity = new();

    // What the scoreboard and the match reporter remember about a pilot after they leave: the
    // name/team they played under and, for a join that carried a verified join token (WP2.2), the
    // public lobby's durable Player id. Anonymous joins have no id and can never be reported.
    public readonly record struct PilotIdentity(string Name, byte Team, Guid? PlayerId);

    public sealed record PilotRecord(int ClientId, string Name, byte Team, Guid? PlayerId, bool Connected);

    // Snapshot of every pilot seen this match (leavers included) with their live-connection flag —
    // the identity half of a match result (WP2.3 joins it with Simulation.MatchStats).
    public List<PilotRecord> PilotIdentitySnapshot()
    {
        var list = new List<PilotRecord>(_pilotIdentity.Count);
        foreach (var kv in _pilotIdentity)
            list.Add(new PilotRecord(kv.Key, kv.Value.Name, kv.Value.Team, kv.Value.PlayerId, _clients.ContainsKey(kv.Key)));
        list.Sort((a, b) => a.ClientId.CompareTo(b.ClientId));
        return list;
    }

    // The last MsgMatchStats frame, cached so a socket thread can hand a joining connection the
    // current board WITHOUT reading the sim's ledger (a plain Dictionary the sim thread mutates —
    // enumerating it off-thread is the classic torn-read/InvalidOperationException). The frame is
    // immutable once built and the reference read/write is atomic. _matchStatsResend then asks the
    // sim thread to rebuild next tick, so the joiner's own (zero) row appears on everyone's board.
    private volatile byte[]? _matchStatsFrame;
    private volatile bool _matchStatsResend;

    // Session-global lobby state, distinct from the per-player _lobby roster and streamed on the
    // tail of MsgLobbyState. Touched by socket receive threads; reference/int field reads & writes
    // are atomic in .NET, and races here are benign (last rename wins; host recomputed from a lobby
    // snapshot), so no dedicated lock. Defaults, overwritten as pilots rename their side.
    private readonly string[] _teamNames =
    [
        "Iron Coil",
        "Ash Syndicate",
        "Gilded Meridian",
        "Violet Choir",
        "Verdant League",
        "Rose Concord",
    ];

    private int _hostId = -1; // first pilot on the server; -1 when empty.
    private string _selectedMap; // the current/"next" map name (advertised only — see MsgSetMap)
    private readonly IReadOnlyList<MapCatalogEntry> _mapCatalog; // available maps, built once at boot

    // LOD effectiveness counters: total ship records streamed and how many snapshots carried
    // them, so the bench line can report avg records/snapshot — the LOD's real fan-out, which a
    // distance tiering makes vary with how clustered the world is. Bumped from the snapshot
    // build, which may run in parallel across clients, so writes go through Interlocked.
    private long _recordsSent;
    private long _snapshotCount;

    // Last phase the hub broadcast, so AfterStep emits a fresh LobbyState on every transition
    // (Lobby->Active->Ended->Lobby) without polling every tick.
    private byte _lastPhase = Simulation.PhaseLobby;

    public int ConnectionCount => _clients.Count;

    // Lobby-advertised liveness fields (reported in the heartbeat to the public lobby): how many
    // players are connected and whether we're waiting in the lobby, mid-match, or wrapping up.
    public int PlayerCount => _clients.Count;
    public string GameState =>
        _sim.Phase switch
        {
            Simulation.PhaseActive => "in-progress",
            Simulation.PhaseEnded => "ended",
            _ => "lobby",
        };

    // Per-player roster (name/team/ready/ship) advertised to the public lobby's server browser.
    public List<LobbyEntry> RosterSnapshot() => _lobby.Snapshot(id => _sim.ShipIdOf(id), _players.PlayerIdOf);

    // True when RosterSnapshot would be empty, without building it (no list, no closures).
    public bool RosterEmpty => _lobby.IsEmpty;

    // The game this server is on, for its listing: the running match's map (the host may already have
    // picked the next one), or in the lobby the picked one. The registrar asks every 2 s, so the answer is
    // rebuilt only when something in it changed; the SAME object back means nothing did.
    public ListingGame AdvertisedGame()
    {
        bool playing = _sim.Phase != Simulation.PhaseLobby;
        string map = playing && _sim.MatchMapName.Length > 0 ? _sim.MatchMapName : _selectedMap;
        string[] teams = _teamNames[..SideCount];
        var key = (
            map,
            playing ? _sim.MatchStartedAt : (DateTimeOffset?)null,
            _sim.PigsEnabled,
            string.Join('\u001f', teams)
        );
        if (_listingGame is { } known && _listingGameKey == key)
            return known;

        var entry = _mapCatalog.FirstOrDefault(m => m.Name == map);
        _listingGameKey = key;
        return _listingGame = LobbyStatus.BuildGame(
            map,
            entry,
            key.Item2,
            new ListingRules(
                entry?.Mode,
                _sim.Content.Start.StartingCredits,
                _sim.Content.World.FogOfWar,
                Drones: _sim.PigsEnabled
            ),
            teams
        );
    }

    private ListingGame? _listingGame;
    private (string Map, DateTimeOffset? StartedAt, bool Drones, string Teams) _listingGameKey;

    // This server's relationship to the public lobby (WP2.1: device-code auth, Verified listing,
    // join-token verifier) — NoLobbyIdentity.Instance when unlisted. LobbyRegistrar.FromEnv builds
    // the real one; Program.cs assigns it here right after construction. WP2.2 (Hello join tokens)
    // and WP2.3 (match reporting) code against this seam instead of reaching into LobbyRegistrar.
    public ILobbyIdentity LobbyIdentity { get; set; } = NoLobbyIdentity.Instance;

    // Avg ship records per snapshot since the last call (0 if none), then resets. Read on the
    // sim thread between ticks; the snapshot build (parallel) only adds, so Exchange is enough.
    public double TakeAvgRecordsPerSnapshot()
    {
        long snaps = Interlocked.Exchange(ref _snapshotCount, 0);
        long recs = Interlocked.Exchange(ref _recordsSent, 0);
        return snaps == 0 ? 0.0 : (double)recs / snaps;
    }

    public ClientHub(
        Simulation sim,
        Backend.IAuthenticator auth,
        Backend.IPlayerDirectory players,
        Backend.IMatchmaker matchmaker,
        string selectedMap,
        IReadOnlyList<MapCatalogEntry> mapCatalog,
        ILogger? log = null,
        TimeProvider? time = null
    )
    {
        _sim = sim;
        _auth = auth;
        _players = players;
        _matchmaker = matchmaker;
        _selectedMap = selectedMap;
        _mapCatalog = mapCatalog;
        _log = log ?? NullLogger.Instance;
        // Order directives name player attack-targets by pilot; the directory is concurrent, so
        // the sim thread may read it directly.
        _sim.PlayerNameOf = players.NameOf;
        // A side with no pilots is the AI commander's to run (while PIGs are on). The sim asks outside
        // its queue lock, so this never nests against RosterSnapshot's lobby-then-sim order.
        _sim.TeamHasPilot = team => _lobby.CommanderOf(team) >= 0;
        _comms = new Comms(this, _lobby, _sim, time);
        RegisterStreams();

        if (SnapshotWorkers > 0)
        {
            // Single writer (sim thread), many readers (the workers). Sync continuations let a
            // worker resume inline when the sim thread writes, shaving wake-up latency.
            _workQueue = Channel.CreateUnbounded<Client>(
                new UnboundedChannelOptions
                {
                    SingleWriter = true,
                    SingleReader = false,
                    AllowSynchronousContinuations = true,
                }
            );
            for (int i = 0; i < SnapshotWorkers; i++)
                new Thread(SnapshotWorkerLoop) { IsBackground = true, Name = $"SnapWorker{i}" }.Start();
            Log.SnapshotWorkerPool(_log, SnapshotWorkers);
        }
    }

    // A persistent snapshot worker: park on the channel, then drain every queued client,
    // building its snapshot from the per-tick _dispatch* state and counting it down. Runs until
    // process shutdown cancels the token.
    private void SnapshotWorkerLoop()
    {
        var reader = _workQueue!.Reader;
        var ct = _shutdownCts.Token;
        try
        {
            while (reader.WaitToReadAsync(ct).AsTask().GetAwaiter().GetResult())
            while (reader.TryRead(out var client))
                BuildAndCountDown(client);
        }
        catch (OperationCanceledException)
        { /* shutting down */
        }
    }

    // Build one client's snapshot and, if it was the last outstanding item this tick, release
    // the sim thread. Shared by the workers and the sim thread's own drain-while-waiting loop.
    private void BuildAndCountDown(Client client)
    {
        client.Out.SendLossy(BuildSnapshotFor(client, _dispatchShips, _dispatchMid, _dispatchCoarse));
        if (Interlocked.Decrement(ref _fanoutPending) == 0)
            _fanoutDone.Set();
    }

    // Wired to Simulation.ShouldStartMatch — polled on the sim thread each step while in the
    // lobby. Reads thread-safe lobby state, so no sim mutation happens off the sim thread.
    //
    // Ready pilots don't pull the others in without a warning: while somebody on a side isn't ready, the match counts
    // down first. Taking back the last ready stops the count.
    public bool ShouldStartMatch()
    {
        var pilots = _lobby.Snapshot();
        bool wanted = _matchmaker.ShouldStart(pilots);
        if (wanted && (_matchmaker.AutoStart || pilots.All(p => p.Ready || p.Team >= TeamCount)))
        {
            _startsAtTick = null;
            return true;
        }
        if (wanted != _startsAtTick.HasValue)
        {
            _startsAtTick = wanted ? _sim.Tick + StartDelayTicks : null;
            BroadcastLobby();
        }
        if (_startsAtTick is not uint at || _sim.Tick < at)
            return false;
        _startsAtTick = null;
        return true;
    }

    // Sim thread writes, BroadcastLobby reads it from socket threads too: a torn read only shows a wrong second once.
    private uint? _startsAtTick;
    private const uint StartDelayTicks = 5 * (uint)FlightModel.TickRate;

    // Wired to Simulation.OnReturnToLobby — the sim cleared the match, so reset ready flags and
    // push the fresh roster.
    public void OnReturnToLobby()
    {
        _lobby.ClearReady();
        ClearMissingSides();
        BroadcastLobby();
    }

    // The next map may have fewer sides than the last one: pilots of a side that is gone pick again.
    private void ClearMissingSides()
    {
        int sides = SideCount;
        foreach (var client in _clients.Values)
        {
            byte team = _lobby.TeamOf(client.Id);
            if (team == Protocol.NoTeam || team < sides)
                continue;
            ChangeTeam(client, Protocol.NoTeam);
            SystemTo(client, $"{_selectedMap} has no place for {_teamNames[team]}. Pick another side.");
        }
    }

    // Wired to Simulation.OnMatchResultCleared — the emptied-out server just wiped the last match's
    // result (sim thread). Its pilots leave the name/team memo too, and the cached board is rebuilt:
    // SendWelcome hands that cache to every joiner, so left stale it would still show the next pilot
    // in the rows of a match they never played (issue #110).
    public void OnMatchResultCleared()
    {
        _pilotIdentity.Clear();
        BroadcastMatchStats();
    }

    // The lobby-selected map name — read by Simulation.BuildMatchWorld (via Program's closure) at
    // match start to build the arena from the map the host picked.
    public string SelectedMap => _selectedMap;

    // Wired to Simulation.OnMatchStart — the sim just swapped in the selected map's world at match
    // start. Re-Welcome every connected client so they rebuild their
    // arena to the new geometry (same world-rebuild path a reconnect Welcome uses). Runs on the
    // sim thread inside StartMatch, before AfterStep streams the first Active snapshot.
    public void OnMatchStart()
    {
        // The sim just wiped its ledger (Simulation.ResetMatchStats), so the name/team memo starts
        // over too — last match's leavers must not haunt the new board.
        _pilotIdentity.Clear();
        // Rebuild the cached board BEFORE the re-Welcome below, which re-seeds each client from it:
        // the cache still holds the FINISHED match's rows, and the new match must open on a clean
        // one. Sim thread (inside StartMatch), so reading the ledger here is safe.
        BroadcastMatchStats();
        foreach (var c in _clients.Values)
            SendWelcome(c);
    }

    // Build + fan out the current lobby roster (HasShip overlaid from the live sim).
    private void BroadcastLobby()
    {
        // ONE roster snapshot: folded into the scoreboard's name/team memo and then written to the
        // frame, so the memo can never disagree with the roster the clients were just sent.
        var roster = _lobby.Snapshot(id => _sim.ShipIdOf(id), _players.PlayerIdOf);
        for (int i = 0; i < roster.Count; i++)
        {
            var e = roster[i];
            _pilotIdentity[e.Id] = new PilotIdentity(e.Name, e.Team, e.PlayerId);
            if (!_clients.TryGetValue(e.Id, out var pilot))
                continue;
            pilot.ShownPingMs = pilot.PingMs;
            roster[i] = e with { PingMs = pilot.PingMs, Away = pilot.Away, LadderPoints = pilot.LadderPoints };
        }
        var teams = new (string Name, int Commander)[SideCount];
        for (byte t = 0; t < teams.Length; t++)
            teams[t] = (_teamNames[t], CommanderOf(t));
        bool playing = _sim.Phase != Simulation.PhaseLobby;
        var match = new Protocol.LobbyMatch(
            playing ? _sim.MatchMapName : "",
            playing ? (int)(DateTimeOffset.UtcNow - _sim.MatchStartedAt).TotalSeconds : -1,
            _startsAtTick is uint at && !playing
                ? (byte)Math.Clamp(((int)(at - _sim.Tick) + FlightModel.TickRate - 1) / FlightModel.TickRate, 0, 60)
                : LobbyStateMessage.NotStarting,
            new RulesRecord
            {
                StartingCredits = _sim.Content.Start.StartingCredits,
                ConquestPercent = (byte)_sim.ConquestPercent,
                Fog = _sim.FogEnabled,
                Drones = _sim.PigsEnabled,
                AiCommanders = _sim.AiCommandsEverySide,
            }
        );
        var frame = Protocol.BuildLobbyState(_sim.Phase, _sim.Winner, roster, teams, _hostId, _selectedMap, match);
        foreach (var c in _clients.Values)
            c.Out.SendReliable(OutFrame.Whole(frame));
    }

    // Build + fan out the match scoreboard. Rows are the sim's ledger joined with the name/team
    // memo, PLUS a zero row for every pilot who has been seen this match but hasn't scored yet — the
    // board should list everyone in the game from the first frame, not fill in as people trade
    // shots. Sorted by client id so the client's table has a stable identity to diff against.
    // Reliable: a scoreboard sent on change only must not be the frame that gets dropped.
    //
    // SIM THREAD ONLY — it reads the sim's ledger directly. A socket thread that wants the board
    // sends the cached _matchStatsFrame and raises _matchStatsResend instead.
    private void BroadcastMatchStats()
    {
        var stats = _sim.MatchStats;
        var rows = new List<Protocol.StatsEntry>(stats.Count + _pilotIdentity.Count);

        Protocol.StatsEntry Row(int cid, Simulation.PilotStats? st)
        {
            // A pilot who left is gone from the roster AND the player table, so their identity comes
            // from the memo; a client id with no memo entry at all can only be a ship whose owner
            // never made it onto a roster broadcast, so it gets a placeholder rather than a blank.
            var id = _pilotIdentity.TryGetValue(cid, out var known)
                ? known
                : new PilotIdentity($"Pilot{cid}", Protocol.NoTeam, null);
            return new Protocol.StatsEntry(
                cid,
                id.Name,
                id.Team,
                _clients.ContainsKey(cid),
                st?.Kills ?? 0,
                st?.Deaths ?? 0,
                st?.Ejects ?? 0,
                st?.Points ?? 0
            );
        }

        foreach (var kv in stats)
            rows.Add(Row(kv.Key, kv.Value));
        foreach (var kv in _pilotIdentity)
            if (!stats.ContainsKey(kv.Key))
                rows.Add(Row(kv.Key, null));
        rows.Sort((a, b) => a.Id.CompareTo(b.Id));

        var teams = new (byte Team, int Garrisons, int Outposts, int Captures)[_sim.World.TeamCount];
        for (byte t = 0; t < teams.Length; t++)
            teams[t] = (t, _sim.GarrisonsDestroyed(t), _sim.OutpostsDestroyed(t), _sim.BasesCaptured(t));
        var frame = Protocol.BuildMatchStats(rows, teams);
        _matchStatsFrame = frame;
        foreach (var c in _clients.Values)
            c.Out.SendReliable(OutFrame.Whole(frame));
    }

    // Build + send this client's Welcome for its CURRENT team, seeding its fog reveal cursors to the
    // team's reveal-log lengths ATOMICALLY with the Welcome's discovered-set snapshot (both under
    // DiscoverLock) so no reveal is dropped or duplicated across the join/rebuild window (F1/F3). Fog
    // off, or fog on with no team vision (NoTeam): empty/full per BuildWelcome, cursors reset to 0.
    // Safe on or off the sim thread (a join's receive task calls it; so do the team-change / match-
    // transition / reclaim hooks on the sim thread) — it only reads world statics + the lock-guarded
    // vision. The client fully rebuilds its world on any Welcome after the first (ApplyWelcome.Reset),
    // so re-sending mid-session re-syncs it to the current team's remembered map.
    private void SendWelcome(Client client)
    {
        bool fog = _sim.FogEnabled;
        var vision = fog ? _sim.VisionFor(client.Team) : null;
        byte[] frame;
        if (fog && vision is not null)
        {
            lock (vision.DiscoverLock)
            {
                client.RevealBaseCur = vision.RevealLogBases.Count;
                client.RevealRockCur = vision.RevealLogRocks.Count;
                client.RevealAlephCur = vision.RevealLogAlephs.Count;
                client.RevealSectorCur = vision.RevealLogSectors.Count;
                frame = Protocol.BuildWelcome(
                    client.Id,
                    client.Team,
                    _sim.World,
                    _sim.Tick,
                    Convert.FromHexString(client.Token),
                    fog,
                    vision
                );
            }
        }
        else
        {
            client.RevealBaseCur = client.RevealRockCur = client.RevealAlephCur = client.RevealSectorCur = 0;
            frame = Protocol.BuildWelcome(
                client.Id,
                client.Team,
                _sim.World,
                _sim.Tick,
                Convert.FromHexString(client.Token),
                fog,
                vision
            );
        }
        client.Out.SendReliable(OutFrame.Whole(frame));
        // A Welcome REBUILDS the client's world (ApplyWelcome -> WorldRenderer.Reset), and that
        // wipes its scoreboard ledger — so re-seeding the board is part of what a Welcome means.
        // Every re-Welcome site (join, team change, reclaim, match start, the fog re-sync on a phase
        // flip) would otherwise blank the board, and in the lobby NOTHING re-sends it: the ledger
        // only broadcasts on change, and a finished match's ledger never changes again. The cached
        // frame is immutable and the reference read is atomic, so this is safe off the sim thread;
        // callers that just mutated the ledger rebuild the cache (BroadcastMatchStats) FIRST.
        if (_matchStatsFrame is { } statsFrame)
            client.Out.SendReliable(OutFrame.Whole(statsFrame));
    }

    public async Task HandleConnection(IClientTransport transport, CancellationToken ct)
    {
        var client = new Client
        {
            Id = Interlocked.Increment(ref _nextClientId),
            Transport = transport,
            Out = new OutboundChannel(transport, _outStats),
        };

        var sendTask = client.Out.SendLoop(ct);
        try
        {
            await ReceiveLoop(client, ct);
        }
        catch (OperationCanceledException)
        { /* server shutting down */
        }
        catch (WebSocketException)
        { /* client vanished without a close handshake — normal */
        }
        finally
        {
            _clients.TryRemove(client.Id, out _);
            // Voluntary leave (MsgBye) or a client with no live ship frees immediately. An
            // unexpected drop of a flying client parks the ship for the grace window so the
            // player can reconnect and reclaim it; the orphan is keyed by this connection's token.
            bool cleanLeave = client.Leaving || _sim.ShipIdOf(client.Id) == 0;
            if (cleanLeave)
                _sim.EnqueueLeave(client.Id);
            else
                _sim.EnqueueDetach(client.Id, client.Token);
            Log.ClientDisconnected(
                _log,
                client.Id,
                client.Leaving,
                cleanLeave ? "clean leave" : "holding ship for reconnect grace"
            );
            byte side = _lobby.TeamOf(client.Id);
            _lobby.Remove(client.Id);
            _comms.Gone(client.Id, side);
            // Host left → transfer to the earliest remaining pilot (lowest id), or -1 if the server
            // emptied.
            if (_hostId == client.Id)
                _hostId = _lobby.Snapshot().Select(e => e.Id).DefaultIfEmpty(-1).Min();
            _players.OnDisconnect(client.Id);
            client.Out.Complete();
            BroadcastLobby(); // roster shrank (and possibly host/selected-map changed)
            // The leaver's scoreboard row stays (the ledger outlives them) but its connected bit must
            // drop so it renders as LEFT — a disconnect moves no counter, so nothing else would
            // trigger the on-change broadcast. _clients no longer holds them (TryRemove above), so the
            // sim-thread rebuild on the next AfterStep computes the flag correctly.
            _matchStatsResend = true;
            try
            {
                await sendTask;
            }
            catch
            { /* socket torn down */
            }
        }
    }

    private async Task ReceiveLoop(Client client, CancellationToken ct)
    {
        var buffer = new byte[2048];
        while (!ct.IsCancellationRequested)
        {
            int count = await client.Transport.ReceiveAsync(buffer, ct);
            if (count < 0)
                return; // transport closed
            if (count < 1)
                continue; // empty frame

            // After a MsgBye nothing else this connection says counts: the client is tearing itself
            // down, and a real client keeps talking for a beat between the Bye and the socket close
            // (its world reset pops the spawn hangar, whose teardown retracts the crew advertisement
            // — live finding 2026-09-13: that retract dissolved a crew before the leave drained, so
            // there was nobody left to promote to captain). The leave itself is handled in `finally`.
            if (client.Leaving)
                continue;

            // One whole frame per receive. Each case parses it with the shared generated codec
            // (shared/Net/Messages.cs) — the same layout the client compiles. A truncated or malformed
            // frame fails TryParse and is ignored, exactly the "not a protocol error" treatment the old
            // per-case length guards gave.
            switch (buffer[0])
            {
                case Protocol.MsgHello:
                {
                    if (!HelloMessage.TryParse(buffer.AsSpan(0, count), out var hello))
                        break;
                    // Every Hello field is optional (an older client sends a shorter frame). An oversized
                    // join token can never be valid, so it reads as absent and the listing's rule below
                    // decides what "no token" means for THIS server.
                    string joinToken =
                        System.Text.Encoding.UTF8.GetByteCount(hello.JoinToken) <= HelloMessage.MaxJoinTokenBytes
                            ? hello.JoinToken
                            : "";

                    // Tell the client WHY before closing. The WS close frame also carries the reason,
                    // but a WebRTC DataChannel close does not — this app-level frame is the only signal
                    // that survives both transports, so the client can re-prompt for the password /
                    // sign in instead of showing a generic "link dropped".
                    async Task RejectAndClose(byte code, string reason)
                    {
                        try
                        {
                            await client.Transport.SendAsync(new RejectMessage { Code = code }.ToBytes(), ct);
                            // Let the frame actually transmit before we tear the channel down: the WebRTC
                            // transport's CloseAsync does an immediate pc.close() that would abort the
                            // SCTP association out from under the just-queued chunk. Cheap on this rare
                            // (rejected-join) path; harmless for WS.
                            await Task.Delay(150, CancellationToken.None);
                        }
                        catch
                        { /* best-effort — closing anyway */
                        }
                        await client.Transport.CloseAsync(reason, ct);
                    }

                    // Restarting onto a new release (ClientHub.Update.cs): the door is closed for the few
                    // seconds that takes. Checked first - nothing else about this join matters - and
                    // again, atomically, at registration below.
                    if (IsDraining)
                    {
                        Log.RejectedJoinDraining(_log, client.Id);
                        await RejectAndClose(RejectMessage.CodeUpdating, RejectMessage.ReasonUpdating);
                        return;
                    }

                    if (!_auth.Authenticate(hello.Secret))
                    {
                        Log.RejectedJoinBadSecret(_log, client.Id);
                        await RejectAndClose(RejectMessage.CodeBadSecret, RejectMessage.ReasonBadSecret);
                        return;
                    }

                    // Identity (plan §3.2): while this server holds a Verified listing, EVERY joiner
                    // must present a join token minted by the public lobby for THIS listing; the
                    // token's (sub, name) become the pilot's identity and the typed name is ignored.
                    // Unlisted / unverified servers keep today's anonymous join (harnesses unchanged).
                    string name = hello.Name;
                    Guid? playerId = null;
                    var identity = LobbyIdentity;
                    if (identity.IsVerified && identity.ListingId is { } listingId && identity.Verifier is { } verifier)
                    {
                        if (joinToken.Length == 0)
                        {
                            Log.RejectedJoinNoToken(_log, client.Id);
                            await RejectAndClose(RejectMessage.CodeJoinToken, RejectMessage.ReasonJoinTokenRequired);
                            return;
                        }
                        var verdict = await verifier.VerifyAsync(joinToken, listingId, ct);
                        if (verdict is not JoinTokenIdentity pilot)
                        {
                            Log.RejectedJoinBadToken(
                                _log,
                                client.Id,
                                verdict is JoinTokenFailure why ? why.ToString() : "invalid"
                            );
                            await RejectAndClose(RejectMessage.CodeJoinToken, RejectMessage.ReasonJoinTokenRejected);
                            return;
                        }
                        name = pilot.DisplayName;
                        playerId = pilot.PlayerId;
                        client.LadderPoints = pilot.LadderPoints;
                        Log.JoinedWithPlayerId(_log, client.Id, playerId.Value, name);
                    }

                    // Mint this connection's reconnect token before sending Welcome. Each Welcome
                    // rotates the token; the sim keys held orphans by it.
                    client.Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

                    // Registration is atomic against the update drain: the token check above was
                    // AWAITED, and the server may have found itself empty and closed the door meanwhile.
                    if (!TryAdmit(client, name, playerId))
                    {
                        Log.RejectedJoinDraining(_log, client.Id);
                        await RejectAndClose(RejectMessage.CodeUpdating, RejectMessage.ReasonUpdating);
                        return;
                    }
                    client.Team = _lobby.TeamOf(client.Id);
                    // First pilot on the server becomes host (only they may change the map). Ids are
                    // monotonic, so "unset -> this id" makes the earliest joiner host until they leave.
                    if (_hostId < 0)
                        _hostId = client.Id;

                    // The client downloads everything from the server: world statics, the content defs,
                    // then the lobby roster. Fog on: only the joining team's discovered statics, with
                    // this client's reveal cursors seeded atomically (SendWelcome). A NoTeam joiner sees
                    // NOTHING under fog until it picks a side (then the MsgSetTeam hook re-Welcomes it).
                    // Fog off: byte-identical full-world Welcome as before.
                    SendWelcome(client);
                    client.Out.SendReliable(OutFrame.Whole(Protocol.BuildDefs(_sim.Content)));
                    // The available-maps catalog is static for the server's lifetime — send it once,
                    // right after Defs, so the lobby's sector pane + map picker have data to render.
                    client.Out.SendReliable(OutFrame.Whole(Protocol.BuildMapList(_mapCatalog)));
                    BroadcastLobby();
                    // A standing Server Notice ("this server wants to restart for an update") reaches a
                    // late joiner too, once the lobby it is shown in has its state.
                    SendStandingNotice(client);
                    // SendWelcome above already handed this joiner the cached board (mid-match it has
                    // to work the moment they're in; in the lobby the previous match's board is still
                    // readable). Ask the SIM thread to rebuild next tick so the joiner's own zero row
                    // reaches everyone — BroadcastLobby just folded them into the name/team memo.
                    _matchStatsResend = true;

                    // Reconnect: hand back a ship the sim is still holding for the presented token.
                    // Enqueued AFTER _clients registration so the resulting ShipIdOf flip in
                    // AfterStep has a registered client to re-issue MsgYouAre to.
                    if (hello.ReconnectToken.Length > 0)
                        _sim.EnqueueReclaim(client.Id, hello.ReconnectToken);
                    break;
                }
                case Protocol.MsgSpawn:
                {
                    // Spawn the chosen class — honored only while a match is live. The team comes from
                    // the lobby (authoritative), not the client. Every tail of the frame is optional
                    // (SpawnMessage): a bare frame carries no cargo (hull default), no mount overrides
                    // (authored loadout) and no equipment picks (the hull's DefaultEquipment); a torn
                    // tail parses as absent, not as an error.
                    // launchBaseId 0 = server default base; the sim validates friendly+alive+
                    // launch-capable+station-class (TryResolveLaunchSite) and REJECTS pre-charge a
                    // pick that can't serve the hull (wrong class / exitless); only an unrestricted
                    // hull with a stale/dead pick falls back silently.
                    if (!SpawnMessage.TryParse(buffer.AsSpan(0, count), out var spawn))
                        break;
                    byte cls = spawn.ShipClass;
                    // Def-driven class gate (was a hardcoded `cls > 2 -> scout` clamp): unknown
                    // hulls, the pod, and miner drones are dropped to scout; the lock/cost gate
                    // (TryReserveSpawn) still decides whether the spawn actually happens.
                    if (!_sim.IsPlayerSpawnableClass(cls))
                        cls = 0;
                    // The sim distinguishes a NULL mount list from an EMPTY one (ResolveLoadout), and
                    // the hub has always handed it a non-null array — keep that contract.
                    var cargo = new (uint cargoId, byte count)[spawn.Cargo.Length];
                    for (int i = 0; i < cargo.Length; i++)
                        cargo[i] = (spawn.Cargo[i].CargoId, spawn.Cargo[i].Count);
                    var mounts = new (byte hpIndex, uint weaponId)[spawn.Mounts.Length];
                    for (int i = 0; i < mounts.Length; i++)
                        mounts[i] = (spawn.Mounts[i].HpIndex, spawn.Mounts[i].WeaponId);
                    // Equipment picks: overridden slots only (0xFFFF = launch with the slot empty);
                    // ResolveLoadout validates slot, part, hull and tech at spawn time.
                    var equipment = new (byte slot, ushort equipmentId)[spawn.Equipment.Length];
                    for (int i = 0; i < equipment.Length; i++)
                        equipment[i] = (spawn.Equipment[i].Slot, spawn.Equipment[i].EquipmentId);
                    var spares = new (byte kind, uint itemId, byte count)[spawn.Spares.Length];
                    for (int i = 0; i < spares.Length; i++)
                        spares[i] = (spawn.Spares[i].Kind, spawn.Spares[i].ItemId, spawn.Spares[i].Count);
                    if (_sim.IsActive)
                    {
                        byte team = _lobby.TeamOf(client.Id);
                        // Can't deploy without a side — a NOAT pilot must pick one first.
                        if (team >= TeamCount)
                        {
                            SystemTo(client, "Pick a team before launching.");
                            break;
                        }
                        if (_sim.IsOut(team))
                        {
                            SystemTo(client, $"{_teamNames[team]} is out of the match.");
                            break;
                        }
                        client.Team = team;
                        _sim.EnqueueJoin(client.Id, team, cls, cargo, spawn.LaunchBaseId, mounts, equipment, spares);
                    }
                    break;
                }
                case Protocol.MsgSetTeam:
                {
                    if (!SetTeamMessage.TryParse(buffer.AsSpan(0, count), out var setTeam))
                        break;
                    ChangeTeam(client, setTeam.Team);
                    break;
                }
                case Protocol.MsgMakeCommander:
                {
                    if (!MakeCommanderMessage.TryParse(buffer.AsSpan(0, count), out var promote))
                        break;
                    if (_lobby.TeamOf(promote.ClientId) is var side && side < TeamCount)
                        HandOverCommand(client, side, promote.ClientId);
                    break;
                }
                case Protocol.MsgRemovePilot:
                {
                    if (!RemovePilotMessage.TryParse(buffer.AsSpan(0, count), out var remove))
                        break;
                    RemoveFromTeam(client, remove.ClientId);
                    break;
                }
                case Protocol.MsgSetReady:
                {
                    if (!SetReadyMessage.TryParse(buffer.AsSpan(0, count), out var setReady))
                        break;
                    _lobby.SetReady(client.Id, setReady.Ready);
                    BroadcastLobby();
                    break;
                }
                case Protocol.MsgSetTeamName:
                {
                    // Rename a team. Server-authoritative gate: a real side, renamed only by
                    // that side's LEADER — the earliest-joined pilot on it (the roster's top row).
                    // Capped to Wire.TeamNameMaxLength, like the client's field.
                    if (!SetTeamNameMessage.TryParse(buffer.AsSpan(0, count), out var rename))
                        break;
                    byte team = rename.Team;
                    if (team < TeamCount && _lobby.LeaderOf(team) == client.Id)
                    {
                        string name = rename.Name.Trim();
                        if (name.Length > Wire.TeamNameMaxLength)
                            name = name[..Wire.TeamNameMaxLength];
                        if (name.Length > 0)
                        {
                            _teamNames[team] = name;
                            BroadcastLobby(); // new name reaches every client
                        }
                    }
                    break;
                }
                case Protocol.MsgSetMap:
                {
                    // Host-only (enforced here, not just client-side). Cheap path: advertise the chosen
                    // map as the selected/"next" map and rebroadcast; we do NOT rebuild the live World
                    // mid-lobby (that needs a World regen + re-Welcome of every client — the arena is
                    // built once at boot).
                    if (!SetMapMessage.TryParse(buffer.AsSpan(0, count), out var setMap))
                        break;
                    if (client.Id == _hostId)
                    {
                        string want = setMap.MapName.Trim();
                        var match = _mapCatalog.FirstOrDefault(m =>
                            string.Equals(m.Name, want, StringComparison.OrdinalIgnoreCase)
                        );
                        if (match != null)
                        {
                            _selectedMap = match.Name;
                            // Mid-match the sides are still those of the map being played.
                            if (_sim.Phase == Simulation.PhaseLobby)
                                ClearMissingSides();
                            BroadcastLobby();
                        }
                    }
                    break;
                }
                case Protocol.MsgBye:
                {
                    // Voluntary leave: mark intent so the finally block frees the ship now instead
                    // of parking it for the reconnect grace window. The client closes the socket
                    // right after, which lands us in finally.
                    client.Leaving = true;
                    break;
                }
                case Protocol.MsgChat:
                {
                    if (!ChatMessage.TryParse(buffer.AsSpan(0, count), out var chat))
                        break;
                    string text = chat.Text;
                    if (text.StartsWith('/'))
                    {
                        HandleCommand(client, text);
                        break;
                    }
                    _comms.Chat(client.Id, chat);
                    break;
                }
                case Protocol.MsgQuickCall:
                {
                    if (QuickCallMessage.TryParse(buffer.AsSpan(0, count), out var call))
                        _comms.Call(client.Id, call);
                    break;
                }
                case Protocol.MsgOrderReply:
                {
                    if (OrderReplyMessage.TryParse(buffer.AsSpan(0, count), out var reply))
                        _comms.Answer(client.Id, reply);
                    break;
                }
                case Protocol.MsgVote:
                {
                    if (VoteMessage.TryParse(buffer.AsSpan(0, count), out var vote))
                        _comms.Vote(client.Id, vote);
                    break;
                }
                case Protocol.MsgSetWing:
                {
                    if (SetWingMessage.TryParse(buffer.AsSpan(0, count), out var wing))
                        _comms.SetWing(client.Id, wing.ClientId, wing.Wing);
                    break;
                }
                case Protocol.MsgPay:
                {
                    if (PayMessage.TryParse(buffer.AsSpan(0, count), out var pay))
                        _comms.Pay(client.Id, pay);
                    break;
                }
                case Protocol.MsgInput:
                {
                    if (!InputMessage.TryParse(buffer.AsSpan(0, count), out var input))
                        break;
                    _sim.EnqueueInput(client.Id, input.Tick, input.ToInput());
                    break;
                }
                case Protocol.MsgSetAutopilot:
                {
                    // Player autopilot engage/disengage. One-shot command (like MsgSetMap): decode + queue;
                    // the sim thread validates ship ownership and applies it.
                    if (!SetAutopilotMessage.TryParse(buffer.AsSpan(0, count), out var ap))
                        break;
                    _sim.EnqueueSetAutopilot(client.Id, ap.Mode, ap.Kind, ap.Id, ap.Sector, ap.Pos);
                    break;
                }
                case Protocol.MsgLoadoutAction:
                {
                    if (LoadoutActionMessage.TryParse(buffer.AsSpan(0, count), out var action))
                        _sim.EnqueueLoadoutAction(client.Id, action);
                    break;
                }
                case Protocol.MsgShieldSwitch:
                {
                    if (ShieldSwitchMessage.TryParse(buffer.AsSpan(0, count), out var shield))
                        _sim.EnqueueShieldSwitch(client.Id, shield.Down);
                    break;
                }
                case Protocol.MsgRipcord:
                {
                    // Start / retarget / cancel a ripcord countdown. One-shot like MsgSetAutopilot: the sim
                    // thread owns every rule and answers a refusal with a pilot notice.
                    if (!RipcordMessage.TryParse(buffer.AsSpan(0, count), out var rip))
                        break;
                    _sim.EnqueueRipcord(client.Id, rip.Mode, rip.Sector);
                    break;
                }
                case Protocol.MsgHangarIntent:
                {
                    // A docked captain advertises (ClassId 0xFF retracts) the hull teammates may
                    // crew, with the FULL per-station gun pick list. One-shot command like
                    // MsgSetAutopilot: decode + queue; the sim thread owns every rule.
                    if (!HangarIntentMessage.TryParse(buffer.AsSpan(0, count), out var intent))
                        break;
                    byte intentTeam = _lobby.TeamOf(client.Id);
                    if (intentTeam >= TeamCount)
                    {
                        SystemTo(client, "Pick a team before crewing.");
                        break;
                    }
                    client.Team = intentTeam;
                    var picks = new (byte hpIndex, uint weaponId)[intent.Turrets.Length];
                    for (int i = 0; i < picks.Length; i++)
                        picks[i] = (intent.Turrets[i].HpIndex, intent.Turrets[i].WeaponId);
                    _sim.EnqueueHangarIntent(client.Id, intentTeam, intent.ClassId, picks);
                    break;
                }
                case Protocol.MsgCrewSeat:
                {
                    // Claim (Mode 1) or give up (Mode 0) a turret station on a teammate's docked
                    // ship. Same team gate as MsgSpawn — a NOAT pilot has no roster to join.
                    if (!CrewSeatMessage.TryParse(buffer.AsSpan(0, count), out var seat))
                        break;
                    byte seatTeam = _lobby.TeamOf(client.Id);
                    if (seatTeam >= TeamCount)
                    {
                        SystemTo(client, "Pick a team before crewing.");
                        break;
                    }
                    client.Team = seatTeam;
                    _sim.EnqueueCrewSeat(client.Id, seatTeam, seat.Mode, seat.CaptainId, seat.SeatIndex);
                    break;
                }
                case Protocol.MsgTurretInput:
                {
                    // A riding gunner's held aim + fire flag, at input rate. Decode + queue only:
                    // the sim thread owns every rule (is this client still seated, has the captain
                    // launched, is the aim inside the station's arc). Same team gate as MsgCrewSeat,
                    // silent — this is a stream, not a command, so a stale frame just drops.
                    if (!TurretInputMessage.TryParse(buffer.AsSpan(0, count), out var ti))
                        break;
                    byte turretTeam = _lobby.TeamOf(client.Id);
                    if (turretTeam >= TeamCount)
                        break;
                    client.Team = turretTeam;
                    _sim.EnqueueTurretInput(client.Id, ti.Tick, new Vec3(ti.AimX, ti.AimY, ti.AimZ), ti.Flags);
                    break;
                }
                case Protocol.MsgOrder:
                {
                    // Command a friendly ship (F3 map right-click). Routed by subject: a human
                    // teammate's ship becomes an advisory chat directive; an AI vessel is
                    // commander-gated here and validated/executed on the sim thread.
                    if (!OrderMessage.TryParse(buffer.AsSpan(0, count), out var order))
                        break;
                    HandleOrder(client, order);
                    break;
                }
                case Protocol.MsgResearch:
                {
                    // Commander research order. Commander-gated HERE (the commander-buy pattern);
                    // validated + applied on the sim thread (Simulation.Research). Results come back as
                    // system chat + the next MsgResearchState frame.
                    if (!ResearchMessage.TryParse(buffer.AsSpan(0, count), out var research))
                        break;
                    if (CommanderOrWarn(client) is byte cmdTeam)
                        _sim.EnqueueResearchOp(client.Id, cmdTeam, research.Op, research.BaseId, research.DevIndex);
                    break;
                }
                case Protocol.MsgBuildConstructor:
                {
                    // Commander buys a constructor bound to a station type. Commander-gated HERE (the
                    // commander-buy pattern); validated + applied on the sim thread. Results come back as
                    // team-scoped Events.ConstructorNotices chat.
                    if (!BuildConstructorMessage.TryParse(buffer.AsSpan(0, count), out var build))
                        break;
                    if (CommanderOrWarn(client) is byte cmdTeam)
                        _sim.EnqueueConstructorBuy(cmdTeam, build.StationTypeId, build.LaunchBaseId);
                    break;
                }
                case Protocol.MsgConstructorCancel:
                {
                    // Commander cancels a still-producing constructor. Commander-gated HERE; refund
                    // applied on the sim thread.
                    if (!ConstructorCancelMessage.TryParse(buffer.AsSpan(0, count), out var cancel))
                        break;
                    if (CommanderOrWarn(client) is byte cancTeam)
                        _sim.EnqueueConstructorCancel(cancTeam, cancel.ConstructorId);
                    break;
                }
                case Protocol.MsgBuyMiner:
                {
                    // Commander buys a mining drone at the docked garrison (so the miner joins THAT
                    // garrison's build pipeline; 0 = default garrison). Commander-gated HERE;
                    // cap/cost/phase/queue/kill-switch validated on the sim thread (TryBuyMiner).
                    // Results come back as team-scoped Events.MinerNotices chat.
                    if (!BuyMinerMessage.TryParse(buffer.AsSpan(0, count), out var buy))
                        break;
                    if (CommanderOrWarn(client) is byte minerTeam)
                        _sim.EnqueueMinerBuy(minerTeam, buy.LaunchBaseId);
                    break;
                }
                case Protocol.MsgBuyDrone:
                {
                    // Commander buys a layer or carrier drone; the rest is checked on the sim thread (TryBuyDrone).
                    if (!BuyDroneMessage.TryParse(buffer.AsSpan(0, count), out var buy))
                        break;
                    if (CommanderOrWarn(client) is byte droneTeam)
                        _sim.EnqueueDroneBuy(droneTeam, buy.DroneIndex, buy.LaunchBaseId);
                    break;
                }
                case Protocol.MsgPing:
                {
                    // Bounce the nonce straight back through the outbound channel — the same
                    // queue snapshots use, so the measured RTT reflects real send-side latency.
                    if (!PingMessage.TryParse(buffer.AsSpan(0, count), out var ping))
                        break;
                    client.Out.SendLossy(OutFrame.Whole(Protocol.BuildPong(ping.Nonce)));
                    NotePing(client, ping);
                    break;
                }
            }
        }
    }

    // In-game slash commands (text starting with '/'). Consumed here, never relayed as chat.
    // /pigs toggles AI drone spawns, /aicommanders who commands the teams. (Miner buying moved from /buyminer to the MsgBuyMiner Build-tab
    // button — commander-gated, results come back as team-scoped Events.MinerNotices chat.)
    private void HandleCommand(Client client, string text)
    {
        var parts = text[1..].Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
        string verb = parts.Length > 0 ? parts[0].ToLowerInvariant() : "";
        string arg = parts.Length > 1 ? parts[1].Trim() : "";

        switch (verb)
        {
            case "pigs":
            {
                string sw = arg.ToLowerInvariant();
                if (sw != "on" && sw != "off")
                {
                    SystemTo(client, "Usage: /pigs on|off");
                    break;
                }
                bool on = sw == "on";
                _sim.PigsEnabled = on;
                SystemAll(client, $"AI drones turned {(on ? "ON" : "OFF")} by {_players.NameOf(client.Id)}");
                if (_sim.AiCommandersForAll)
                    BroadcastLobby(); // without drones there is no AI commander: command changes hands
                break;
            }
            case "aicommanders":
            {
                // Hand every side to the AI commander, or back to its pilots. Host only: it takes command
                // away from both sides' commanders.
                string sw = arg.ToLowerInvariant();
                if (sw != "on" && sw != "off")
                {
                    SystemTo(client, "Usage: /aicommanders on|off");
                    break;
                }
                if (client.Id != _hostId)
                {
                    SystemTo(client, "Only the host can change who commands the teams.");
                    break;
                }
                bool on = sw == "on";
                _sim.AiCommandersForAll = on;
                SystemAll(
                    client,
                    $"AI commanders for every team turned {(on ? "ON" : "OFF")} by {_players.NameOf(client.Id)}."
                        + (on && !_sim.PigsEnabled ? " They start once AI drones are on (/pigs on)." : "")
                );
                BroadcastLobby(); // CMDR badge + IsCommander flip everywhere
                break;
            }
            case "conquest":
            {
                // Host sets the share of major stations that wins the match, or turns that win off.
                bool off = arg.Equals("off", StringComparison.OrdinalIgnoreCase);
                if (!off && (!int.TryParse(arg.TrimEnd('%'), out int share) || share is <= 50 or > 100))
                {
                    SystemTo(client, "Usage: /conquest 51..100|off (the share of all major stations that wins)");
                    break;
                }
                if (client.Id != _hostId)
                {
                    SystemTo(client, "Only the host can change how the match is won.");
                    break;
                }
                _sim.ConquestPercent = off ? 0 : int.Parse(arg.TrimEnd('%'));
                SystemAll(
                    client,
                    off
                        ? $"Conquest turned OFF by {_players.NameOf(client.Id)}."
                        : $"Conquest: hold {_sim.ConquestPercent}% of all major stations to win (set by {_players.NameOf(client.Id)})."
                );
                break;
            }
            case "buildconstructor":
            case "build":
            {
                // Commander buys a constructor bound to a station type (commander-gated chat seam;
                // the Build tab sends MsgBuildConstructor directly). /build <station-id> (e.g. outpost);
                // bare /build lists the buildable stations. Order it to a rock via F3 after it launches.
                if (CommanderOrWarn(client) is byte team)
                {
                    // Constructor-buildable runtime stations only: exclude the garrison (0) and the
                    // upgrade tiers (runtime base-type-id but no build-on-rock-class — reached via research).
                    var runtime = _sim.Content.StationCatalog.Where(s => s.BaseTypeId >= 1 && s.BuildRockClass != 255);
                    var drones = _sim.Content.Drones;
                    if (arg.Length == 0)
                    {
                        SystemTo(
                            client,
                            "Buildable: " + string.Join(", ", runtime.Select(s => s.Id).Concat(drones.Select(d => d.Id)))
                        );
                        break;
                    }
                    int drone = drones.ToList().FindIndex(d => string.Equals(d.Id, arg, StringComparison.OrdinalIgnoreCase));
                    if (drone >= 0)
                    {
                        _sim.EnqueueDroneBuy(team, (byte)drone, 0);
                        break;
                    }
                    var match = runtime.FirstOrDefault(s => string.Equals(s.Id, arg, StringComparison.OrdinalIgnoreCase));
                    if (match is null)
                        SystemTo(client, $"No buildable station '{arg}'.");
                    else
                        _sim.EnqueueConstructorBuy(team, (byte)match.BaseTypeId, 0);
                }
                break;
            }
            case "constructors":
            {
                int n = _sim.ConstructorCount(client.Team);
                SystemTo(client, $"Active constructors on your team: {n}.");
                break;
            }
            case "research":
            {
                // Commander research by development id (a commander-gated chat seam; the
                // Research tab UI sends MsgResearch directly). Bare /research lists the catalog.
                // The order targets the team's FIRST alive base — base-specific starts come from
                // the UI, where the sidebar picks the base.
                if (arg.Length == 0)
                {
                    var names = _sim.Content.Developments.Select(d => d.Id);
                    SystemTo(
                        client,
                        _sim.Content.Developments.Count == 0
                            ? "No developments in this server's catalog."
                            : $"Usage: /research <id>. Catalog: {string.Join(", ", names)}"
                    );
                    break;
                }
                if (CommanderOrWarn(client) is not byte rTeam)
                    break;
                int devIdx = -1;
                for (int i = 0; i < _sim.Content.Developments.Count; i++)
                    if (string.Equals(_sim.Content.Developments[i].Id, arg, StringComparison.OrdinalIgnoreCase))
                    {
                        devIdx = i;
                        break;
                    }
                if (devIdx < 0)
                {
                    SystemTo(client, $"Unknown development '{arg}' — /research lists the catalog.");
                    break;
                }
                ulong baseId = 0;
                var world = _sim.World;
                for (int i = 0; i < world.Bases.Count; i++)
                    if (world.Bases[i].Team == rTeam && world.BaseHealth[i] > 0f)
                    {
                        baseId = world.Bases[i].Id;
                        break;
                    }
                if (baseId == 0)
                {
                    SystemTo(client, "Your team has no base to research at.");
                    break;
                }
                _sim.EnqueueResearchOp(client.Id, rTeam, Simulation.ResearchOpStart, baseId, (ushort)devIdx);
                break;
            }
            case "commander":
            {
                if (TeamOrWarn(client) is not byte team)
                    break;
                if (_sim.AiCommandsEverySide)
                {
                    SystemTo(client, AiCommandsText);
                    break;
                }
                if (arg.Length == 0)
                {
                    int cur = CommanderOf(team);
                    SystemTo(client, cur >= 0 ? $"Team commander: {_players.NameOf(cur)}." : "Your team has no commander.");
                    break;
                }
                if (ResolveTeammate(team, arg, out string errT) is not int targetId)
                {
                    SystemTo(client, errT);
                    break;
                }
                HandOverCommand(client, team, targetId);
                break;
            }
            case "wing":
                _comms.WingCommand(client.Id, arg);
                break;
            case "mutiny":
                _comms.Vote(client.Id, new VoteMessage { Op = VoteMessage.ProposeMutiny });
                break;
            case "resign":
                _comms.Vote(client.Id, new VoteMessage { Op = VoteMessage.ProposeResign });
                break;
            default:
                break; // unknown command: silently ignored
        }
    }

    private const string AiCommandsText = "The AI commands every team. The host can change that with /aicommanders off.";

    // From the pilot in command of the side, or from the host: who else would sort it out when a commander drops and the
    // wrong pilot is next in line?
    private void HandOverCommand(Client from, byte team, int targetId)
    {
        if (_sim.AiCommandsEverySide)
        {
            SystemTo(from, AiCommandsText);
            return;
        }
        if (from.Id != CommanderOf(team) && from.Id != _hostId)
        {
            SystemTo(from, "Only the current commander (or the host) can hand off command.");
            return;
        }
        if (!_lobby.SetCommander(team, targetId))
            return;
        BroadcastLobby(); // the commander's mark + IsCommander flip everywhere
        SystemToTeam(team, $"{_players.NameOf(targetId)} now commands the team (handed off by {_players.NameOf(from.Id)}).");
    }

    // Take a pilot off their side: the side's commander or the host, and never out of a ship. They stay on the server and
    // may pick a side again.
    private void RemoveFromTeam(Client from, int targetId)
    {
        byte team = _lobby.TeamOf(targetId);
        if (team >= TeamCount || targetId == from.Id || !_clients.TryGetValue(targetId, out var target))
            return;
        if (from.Id != CommanderOf(team) && from.Id != _hostId)
        {
            SystemTo(from, "Only the commander (or the host) can take a pilot off the team.");
            return;
        }
        string name = _players.NameOf(targetId);
        if (_sim.ShipIdOf(targetId) != 0)
        {
            SystemTo(from, $"{name} is flying. Wait until they have docked.");
            return;
        }
        ChangeTeam(target, Protocol.NoTeam);
        SystemTo(target, $"{_players.NameOf(from.Id)} took you off {_teamNames[team]}.");
        SystemToTeam(team, $"{_players.NameOf(from.Id)} took {name} off the team.");
    }

    private void ChangeTeam(Client client, byte team)
    {
        if (team != Protocol.NoTeam && team >= SideCount)
            return;
        if (_sim.IsActive && _sim.IsOut(team))
        {
            SystemTo(client, $"{_teamNames[team]} is out of the match.");
            return;
        }
        _lobby.SetTeam(client.Id, team);
        // Keep the connection's team in sync with the lobby so chat scope (and any
        // later spawn) reflect the pick immediately, not just at deploy time.
        byte prevTeam = client.Team;
        client.Team = _lobby.TeamOf(client.Id);
        _comms.SideChanged(client.Id, prevTeam, client.Team);
        // A crew is per-team state: switching sides dissolves the hull this pilot
        // advertised and frees any turret station they were holding.
        if (client.Team != prevTeam)
            _sim.EnqueueCrewClear(client.Id);
        // Fog on: the discovered map is per-team, so a team change must re-sync this client
        // to the new team's remembered world — re-send a fresh Welcome (the client rebuilds
        // its world on it) with the new team's vision + re-seeded reveal cursors (F1). This
        // is also what finally streams a real world to a NoTeam joiner (whose join Welcome
        // was empty under fog). Fog off: the world is team-agnostic, no re-Welcome needed.
        if (_sim.FogEnabled && client.Team != prevTeam)
            SendWelcome(client);
        BroadcastLobby();
    }

    // A ping carries the pilot's round trip and whether they are away. The roster goes out again for a changed away or a
    // ping that moved enough to read differently, and AfterStep holds that to once every two seconds.
    private void NotePing(Client client, in PingMessage ping)
    {
        client.PingMs = ping.RoundTripMs;
        int moved = Math.Abs(ping.RoundTripMs - client.ShownPingMs);
        if (client.Away != ping.Away || moved > Math.Max(10, client.ShownPingMs / 5))
            _rosterStale = true;
        client.Away = ping.Away;
    }

    private volatile bool _rosterStale;
    private const uint RosterRefreshTicks = 2 * (uint)FlightModel.TickRate;

    // The sender's team for a team-scoped command, or null (+ a usage hint) for a NOAT spectator.
    private byte? TeamOrWarn(Client client)
    {
        byte team = _lobby.TeamOf(client.Id);
        if (team < TeamCount)
            return team;
        SystemTo(client, "Pick a team first.");
        return null;
    }

    // The pilot in command of a side, or -1: nobody is on it, or the AI commands every side. Everything
    // that asks who may command goes through here; the lobby only knows who would.
    private int CommanderOf(byte team) => _sim.AiCommandsEverySide ? -1 : _lobby.CommanderOf(team);

    // The sender's team when they are its COMMANDER, or null + a warn naming who is. Gates the
    // AI-authority seams (MsgBuyMiner, MsgOrder with an AI subject).
    private byte? CommanderOrWarn(Client client)
    {
        if (TeamOrWarn(client) is not byte team)
            return null;
        int cmdr = CommanderOf(team);
        if (cmdr == client.Id)
            return team;
        SystemTo(
            client,
            cmdr >= 0
                ? $"Only the commander can direct AI vessels — ask {_players.NameOf(cmdr)}."
                : "The AI commander runs your team. You can't give its orders."
        );
        return null;
    }

    // Resolve a /commander argument to a TEAMMATE's client id: exact (case-insensitive) pilot name,
    // else a unique name prefix. Mirrors ResolveSector's contract (null + error text on miss).
    private int? ResolveTeammate(byte team, string arg, out string error)
    {
        int? hit = null;
        bool ambiguous = false;
        var names = new List<string>();
        foreach (var e in _lobby.Snapshot())
        {
            if (e.Team != team)
                continue;
            names.Add(e.Name);
            if (string.Equals(e.Name, arg, StringComparison.OrdinalIgnoreCase))
            {
                error = "";
                return e.Id; // exact name wins outright
            }
            if (e.Name.StartsWith(arg, StringComparison.OrdinalIgnoreCase))
            {
                if (hit is null)
                    hit = e.Id;
                else
                    ambiguous = true;
            }
        }
        if (ambiguous)
        {
            error = $"'{arg}' matches several teammates: {string.Join(", ", names)}";
            return null;
        }
        if (hit is int id)
        {
            error = "";
            return id;
        }
        error = $"No teammate named '{arg}'. Teammates: {string.Join(", ", names)}";
        return null;
    }

    // MsgOrder routing. Human subject → advisory chat directive (gold scope-2 when the issuer is
    // the commander, plain team chat otherwise) — the pilot keeps control, nothing reaches the
    // sim. AI subject → commander-only, enqueued for sim-thread validation; accept/reject answers
    // come back through Events.OrderNotices / Events.OrderDirectives in AfterStep.
    private void HandleOrder(Client client, in OrderMessage order)
    {
        ulong subject = order.SubjectShipId;
        byte targetKind = order.TargetKind;
        ulong targetId = order.TargetId;
        uint sector = order.Sector;
        var pos = order.Pos;
        if (subject == 0 || TeamOrWarn(client) is not byte team)
            return;

        foreach (var e in _lobby.Snapshot(id => _sim.ShipIdOf(id)))
        {
            if (!e.HasShip || e.ShipId != subject)
                continue;
            if (e.Team != team || e.Id == client.Id)
                return; // enemy pilots aren't commandable; self-orders are the autopilot's job
            var (verb, text) = DescribeOrder(team, (OrderVerb)order.Verb, targetKind, targetId, sector);
            bool gold = CommanderOf(team) == client.Id;
            var frame = Protocol.BuildChatRelay(
                gold ? ChatScope.Order : ChatScope.Team,
                team,
                _players.NameOf(client.Id),
                $"{e.Name}: {text}"
            );
            foreach (var c in _clients.Values)
                if (_lobby.TeamOf(c.Id) == team)
                    c.Out.SendReliable(OutFrame.Whole(frame));
            if (_clients.TryGetValue(e.Id, out var pilot))
            {
                (sector, pos) = PlaceOfOrderTarget(team, targetKind, targetId, sector, pos);
                ushort id = _comms.Order(client.Id, e.Id, text, cancels: targetKind == PilotOrderMessage.KindClear);
                pilot.Out.SendReliable(
                    OutFrame.Whole(
                        Protocol.BuildPilotOrder(
                            targetKind,
                            targetId,
                            sector,
                            pos,
                            text,
                            verb,
                            id,
                            _players.NameOf(client.Id)
                        )
                    )
                );
            }
            return;
        }

        if (CommanderOrWarn(client) is not byte cmdTeam)
            return;
        _sim.EnqueueCommandOrder(
            client.Id,
            _players.NameOf(client.Id),
            cmdTeam,
            subject,
            targetKind,
            targetId,
            sector,
            pos,
            (OrderVerb)order.Verb
        );
    }

    // Where the target of an order to a human pilot is: that of the base or rock it names, if their team has found
    // it, else the place the order came with. Same data as DescribeOrderTarget, for the same reason.
    private (uint Sector, Vec3 Pos) PlaceOfOrderTarget(byte team, byte targetKind, ulong targetId, uint sector, Vec3 pos)
    {
        if (_sim.FogEnabled)
        {
            if (_sim.VisionFor(team) is not { } vision)
                return (sector, pos);
            lock (vision.DiscoverLock)
                if (!(targetKind == 1 ? vision.DiscoveredBases : vision.DiscoveredRocks).Contains(targetId))
                    return (sector, pos);
        }
        if (targetKind == 1)
            foreach (var b in _sim.World.Bases)
                if (b.Id == targetId)
                    return (b.SectorId, b.Pos);
        if (targetKind == 2)
            foreach (var r in _sim.World.Asteroids)
                if (r.Id == targetId)
                    return (r.SectorId, r.Pos);
        return (sector, pos);
    }

    // What an order to a HUMAN pilot says, composed from connection-layer data only: the roster names player targets,
    // and World statics (immutable after worldgen) name bases/rocks/sectors. An AI target ship can't be safely
    // inspected off the sim thread, so there the sender's verb is taken at its word.
    private (OrderVerb Verb, string Text) DescribeOrder(
        byte team,
        OrderVerb asked,
        byte targetKind,
        ulong targetId,
        uint sector
    )
    {
        var world = _sim.World;
        string Say(OrderVerb verb, string what, string there) =>
            verb switch
            {
                OrderVerb.Attack => $"attack {what}",
                OrderVerb.Capture => $"capture {what}",
                OrderVerb.Defend => $"defend {what}",
                OrderVerb.PickUp => $"pick up {what}",
                OrderVerb.Repair => $"repair {what}",
                OrderVerb.Join => $"join {what}",
                _ => $"go to {there}",
            };
        switch (targetKind)
        {
            case PilotOrderMessage.KindShip:
            {
                foreach (var e in _lobby.Snapshot(id => _sim.ShipIdOf(id)))
                    if (e.HasShip && e.ShipId == targetId)
                    {
                        bool pod = asked == OrderVerb.PickUp;
                        var verb = OrderVerbs.Resolve(asked, targetKind, e.Team == team, pod);
                        return (verb, Say(verb, e.Name, e.Name));
                    }
                var with = asked is OrderVerb.Auto or OrderVerb.Capture || !Enum.IsDefined(asked) ? OrderVerb.Attack : asked;
                return (with, Say(with, "the marked ship", "the marked ship"));
            }
            case PilotOrderMessage.KindBase:
            {
                foreach (var b in world.Bases)
                    if (b.Id == targetId && (b.Team == team || _sim.TeamKnowsBase(team, targetId)))
                    {
                        var verb = OrderVerbs.Resolve(asked, targetKind, b.Team == team, pod: false);
                        string place = $"the {world.SectorName(b.SectorId)} base";
                        return (verb, Say(verb, place, place));
                    }
                return (OrderVerb.Attack, "attack the marked base");
            }
            case PilotOrderMessage.KindRock: // linear scan; World.RockById's lazy cache is sim-thread-only
            {
                string place = "the marked asteroid";
                foreach (var r in world.Asteroids)
                    if (r.Id == targetId && _sim.TeamKnowsRock(team, targetId))
                        place = $"the asteroid in {world.SectorName(r.SectorId)}";
                var verb = OrderVerbs.Resolve(asked, targetKind, friendly: false, pod: false);
                return (verb, Say(verb, place, place));
            }
            case PilotOrderMessage.KindPoint or PilotOrderMessage.KindSector:
            {
                var verb = OrderVerbs.Resolve(asked, targetKind, friendly: false, pod: false);
                return (verb, Say(verb, world.SectorName(sector), world.SectorName(sector)));
            }
            case PilotOrderMessage.KindClear:
                return (OrderVerb.Auto, "disregard previous orders");
            default:
                return (OrderVerb.GoTo, "follow the marked order");
        }
    }

    // ---- what Comms asks of this class ----

    int ICommsHub.SideCount => SideCount;

    int ICommsHub.CommanderOf(byte team) => CommanderOf(team);

    string ICommsHub.PilotName(int clientId) => _players.NameOf(clientId);

    void ICommsHub.Send(int clientId, byte[] frame)
    {
        if (_clients.TryGetValue(clientId, out var c))
            c.Out.SendReliable(OutFrame.Whole(frame));
    }

    void ICommsHub.Tell(int clientId, string text)
    {
        if (_clients.TryGetValue(clientId, out var c))
            SystemTo(c, text);
    }

    void ICommsHub.TellTeam(byte team, string text) => SystemToTeam(team, text);

    void ICommsHub.RosterChanged() => BroadcastLobby();

    // System chat lines reuse the normal chat-relay wire type; "★" is the sender name.
    private void SystemTo(Client client, string text) =>
        client.Out.SendReliable(OutFrame.Whole(Protocol.BuildChatRelay(0, _lobby.TeamOf(client.Id), "★", text)));

    private void SystemAll(Client origin, string text) => SystemAll(_lobby.TeamOf(origin.Id), text);

    private void SystemAll(byte team, string text)
    {
        var frame = Protocol.BuildChatRelay(0, team, "★", text);
        foreach (var c in _clients.Values)
            c.Out.SendReliable(OutFrame.Whole(frame));
    }

    // System line to every client currently on `team` (miner notices).
    private void SystemToTeam(byte team, string text)
    {
        byte[] BuildFrame() => Protocol.BuildChatRelay(0, team, "★", text);
        SendToTeam(team, BuildFrame);
    }

    // Lazily build one frame for `team` (via the caller's local-function builder), then RELIABLE-send
    // it to every client currently on that team — the build runs at most once, only if the team has
    // at least one client, and is skipped entirely for an empty team.
    private void SendToTeam(byte team, Func<byte[]> buildFrame)
    {
        byte[]? frame = null;
        foreach (var c in _clients.Values)
            if (_lobby.TeamOf(c.Id) == team)
            {
                frame ??= buildFrame();
                c.Out.SendReliable(OutFrame.Whole(frame));
            }
    }

    // AOI/bandwidth telemetry: the LOD's real fan-out (ship records + snapshots streamed per second),
    // this tick's moving-ship count (the motion policy's promotion pressure), and lossy frames dropped
    // since the last report (backpressure). Reported on the same ~5 s cadence as the queue-pressure
    // line; the first call just seeds the baselines. Piggybacks the prune of despawned motion memory.
    private long _lastRecordsLogged;
    private long _lastSnapshotsLogged;
    private long _lastAoiLossyLogged;
    private uint _lastAoiLogTick;
    private uint _nextAoiLogTick;

    private void LogAoiStats(uint tick)
    {
        if (tick < _nextAoiLogTick)
            return;
        PruneMotionMemory();
        long records = Interlocked.Read(ref _recordsSent);
        long snaps = Interlocked.Read(ref _snapshotCount);
        long lossy = _outStats.LossyDropped;
        if (_nextAoiLogTick != 0) // skip the seed call (no window yet)
        {
            float secs = (tick - _lastAoiLogTick) / (float)Simulation.TickHz;
            if (secs > 0f)
                Log.AoiStats(
                    _log,
                    (long)((records - _lastRecordsLogged) / secs),
                    (long)((snaps - _lastSnapshotsLogged) / secs),
                    _movingCount,
                    lossy - _lastAoiLossyLogged
                );
        }
        _lastRecordsLogged = records;
        _lastSnapshotsLogged = snaps;
        _lastAoiLossyLogged = lossy;
        _lastAoiLogTick = tick;
        _nextAoiLogTick = tick + 5 * Simulation.TickHz; // ~5 s between reports
    }

    // Called by the SIM THREAD after every Step(): death events + per-client snapshots.
    public void AfterStep()
    {
        uint tick = _sim.Tick;
        var ships = _sim.Ships;

        // Surface queue pressure (dropped lossy frames / parked reliable frames) at most every ~5 s.
        _outStats.LogQueuePressure(_log, tick);

        // Push a fresh lobby roster on every phase transition (Lobby->Active->Ended->Lobby) so
        // clients flip their UI between lobby and match in lockstep with the authority.
        HandlePhaseTransition();
        if (_rosterStale && tick % RosterRefreshTicks == 0)
        {
            _rosterStale = false;
            BroadcastLobby();
        }

        // Scoreboard. Prune the name/team memo of any client id the sim just retired to a reconnect
        // BEFORE building a frame, so a reclaimed pilot never shows up twice (once live, once as a
        // ghost row flagged LEFT). Then broadcast only if the ledger actually moved this step.
        foreach (var (oldCid, _) in _sim.Events.Reclaims)
            _pilotIdentity.TryRemove(oldCid, out _);
        if (_sim.Events.StatsChanged || _matchStatsResend)
        {
            _matchStatsResend = false;
            BroadcastMatchStats();
        }

        // System-chat / directive notices accumulated by the sim during Step (miner, constructor,
        // research, commander-order), drained in the same order they were emitted.
        DrainStepNotices();
        _comms.Step();

        SerializeRecords(ships);

        bool coarse = tick % (uint)CoarseEveryTicks == 0;
        bool mid = tick % (uint)MidEveryTicks == 0;
        // Coarse ticks full-scan every ship (all sectors), so they don't need the grid; plain
        // and mid ticks gather from it. The id->index map is always rebuilt for anchor lookup.
        RebuildAoiIndex(ships, buildGrid: !coarse);

        // Classify each ship moving/not for the motion-based streaming policy (see the knob block
        // near the top). Once per tick, shared read-only by the per-client snapshot build below.
        ComputeMotionBits(ships);

        // AOI/bandwidth telemetry (records/s, snapshots/s, moving count, lossy drops) on the same
        // ~5 s cadence — and prune despawned ships from the motion memory while _shipIndexById is fresh.
        LogAoiStats(tick);

        // Capture this tick's snapshot header once (identical for all clients).
        _dispatchTick = tick;
        _dispatchPhase = _sim.Phase;
        _dispatchWinner = _sim.Winner;

        // Build every broadcast/per-team frame this tick might send, once, before any client send.
        var frames = PrepareBroadcastFrames(coarse);

        // Sequential pre-pass: resolve each client's controlled ship (ShipIdOf takes the sim's
        // queue lock — keep it off the parallel path), emit YouAre/Gone/Bases, cache the AOI
        // anchor, and snapshot the client set into _dispatchList (a stable, exactly-counted
        // roster the fan-out hands to the workers). After this, the snapshot build reads only
        // shared, immutable-for-the-tick state.
        _dispatchList.Clear();
        // A spawn/death/respawn is processed by the sim a tick or more AFTER MsgSpawn enqueued it,
        // so the controlled-ship id only becomes known here. Whenever one flips, the lobby roster's
        // ShipId is stale, so re-broadcast it once after the pass — that roster is how every client
        // maps a snapshot ship back to its pilot for the in-world nameplate (and the HasShip flag).
        bool rosterDirty = false;
        foreach (var kv in _clients)
        {
            var client = kv.Value;
            if (SendPerClientFrames(client, ships, tick, coarse, frames))
                rosterDirty = true;
            _dispatchList.Add(client);
        }

        // Publish the corrected roster (ShipId now known for any ship that just spawned/changed).
        if (rosterDirty)
            BroadcastLobby();

        FanOutSnapshots(ships, mid, coarse);
    }

    // Per-tick holder for the ONE-SHOT event frames PrepareBroadcastFrames builds (deaths, gone-events,
    // chaff pops, lost contacts, rock deltas) plus the missile list. The cadence-driven low-rate frames
    // (bases, team state, loadouts, research, constructors, contacts, probes, minefields, salvage, ...)
    // are the LowRateStream registry in ClientHub.Streams.cs and build themselves per scope key.
    private sealed class TickEvents
    {
        public bool Fog;
        public byte[][]? GoneFrames;
        public byte[][]? MissileGoneFrames;
        public IReadOnlyList<Simulation.MissileSim> Missiles = System.Array.Empty<Simulation.MissileSim>();
        public byte[][]? ChaffFrames;
        public Dictionary<byte, HashSet<int>>? ChaffVisByTeam;
        public byte[][]? RipcordFxFrames;
        public Dictionary<byte, HashSet<int>>? RipcordFxVisByTeam;
        public byte[][]? MineGoneFrames;
        public byte[][]? GateBlastFrames;
        public List<byte[]>? ProbeGoneFrames;
        public List<byte[]>? SalvageGoneFrames;

        // Crew turrets: this tick's changed ships, each with its MANNED records built ONCE (the
        // per-client pass only picks which of them are in view). Null when nothing changed.
        public List<(Simulation.ShipSim ship, TurretRecord[] rows)>? TurretUpdates;
        public Dictionary<byte, List<byte[]>>? LostByTeam;
        public bool SendRocks;
        public List<ulong>? ChangedRockList;
        public List<byte[]>? RockBroadcast;
        public Dictionary<byte, List<byte[]>>? RockFramesByTeam;
    }

    // Push a fresh lobby roster on every phase transition (Lobby->Active->Ended->Lobby) so clients
    // flip their UI between lobby and match in lockstep with the authority.
    private void HandlePhaseTransition()
    {
        if (_sim.Phase != _lastPhase)
        {
            _lastPhase = _sim.Phase;
            BroadcastLobby();
            // The board is what the client auto-opens at Active->Ended, so it must be current at the
            // transition itself — Events.StatsChanged may well be false on the tick the phase flips.
            BroadcastMatchStats();
            // Fog: a match reseed (StartMatch -> Active, ReturnToLobby -> Lobby both run ResetVision,
            // which clears every team's discovered set + reveal log back to its own bases) leaves each
            // client's rendered world stale. Pre-fog nothing re-syncs the world across a recycle (the
            // statics are identical), but under fog the remembered map changed, so re-send every client
            // a fresh Welcome for its team — the client rebuilds its world and its reveal cursors reset
            // to the fresh logs (F1). Not on the ->Ended transition (no reseed there).
            if (_sim.FogEnabled && (_sim.Phase == Simulation.PhaseActive || _sim.Phase == Simulation.PhaseLobby))
                foreach (var c in _clients.Values)
                    SendWelcome(c);
        }
    }

    // Drain this step's accumulated notices (miner, constructor, research, commander-order),
    // in the same order AfterStep always has, so multiple notices in one tick reach clients in a
    // stable order.
    private void DrainStepNotices()
    {
        // Mining notices ("Miner purchased", "offloaded ore: +N", ...): team-scoped system chat,
        // accumulated by the sim during Step and cleared at the top of the next one.
        foreach (var (team, msg) in _sim.Events.MinerNotices)
            SystemToTeam(team, msg);

        // Constructor / base-building notices (same team-scoped contract).
        foreach (var (team, msg) in _sim.Events.ConstructorNotices)
            SystemToTeam(team, msg);

        // Research notices (same accumulate-in-Step contract): team-wide announcements
        // (started/complete/cancelled) + issuer-only rejections.
        foreach (var (team, msg) in _sim.Events.ResearchTeamNotices)
            SystemToTeam(team, msg);
        foreach (var (cid, msg) in _sim.Events.ResearchNotices)
            if (_clients.TryGetValue(cid, out var rc))
                SystemTo(rc, msg);

        // Wreck-salvage feedback (v39, same accumulate-in-Step contract): PER-PILOT system lines —
        // "Salvaged: …" / "Stowed: …" on a pickup, "Can't carry …" once per (ship, item) when a
        // full hull makes an item ricochet. Nobody but the collector needs to hear about it.
        foreach (var (cid, msg) in _sim.Events.PilotNotices)
            if (_clients.TryGetValue(cid, out var pc))
                SystemTo(pc, msg);
        foreach (var (cid, carrierId) in _sim.Events.CarrierLandings)
            if (_clients.TryGetValue(cid, out var lc))
                lc.Out.SendReliable(OutFrame.Whole(Protocol.BuildCarrierLanding(carrierId)));

        // Commander-order feedback (same accumulate-in-Step contract): issuer-only rejections/acks
        // as system lines, and team-wide GOLD directives (MsgChatRelay scope 2) once the sim has
        // validated an order — so a fog-rejected order never announces to the team.
        foreach (var (cid, msg) in _sim.Events.OrderNotices)
            if (_clients.TryGetValue(cid, out var oc))
                SystemTo(oc, msg);
        foreach (var (team, issuer, msg) in _sim.Events.OrderDirectives)
        {
            byte[] BuildDirectiveFrame() => Protocol.BuildChatRelay(2, team, issuer, msg);
            SendToTeam(team, BuildDirectiveFrame);
        }

        // A station changing sides: everyone hears it, whoever saw it happen.
        foreach (var (id, from, to, by) in _sim.Events.BasesCaptured)
            if (_sim.World.BaseById(id) is World.BaseSite site)
            {
                string who = by >= 0 ? _players.NameOf(by) : _teamNames[to];
                string what = _sim.BaseTypeName(site.BaseTypeId);
                SystemAll(to, $"{who} captured {_teamNames[from]}'s {what} in {_sim.World.SectorName(site.SectorId)}.");
            }

        foreach (var kill in _sim.Events.Kills)
        {
            var frame = OutFrame.Whole(kill.ToBytes());
            foreach (var c in _clients.Values)
                c.Out.SendReliable(frame);
        }

        // Ahead of this tick's snapshots, whose Ended phase opens the results.
        if (_sim.Events.MatchDecided is var (decider, destroyed, conquest, resigned))
        {
            var decided = OutFrame.Whole(
                new MatchDecidedMessage
                {
                    BaseId = decider,
                    Destroyed = destroyed,
                    Conquest = conquest,
                    Resigned = resigned,
                }.ToBytes()
            );
            foreach (var c in _clients.Values)
                c.Out.SendReliable(decided);
        }

        // The last one ends the match, and the result says so.
        if (_sim.IsActive)
            foreach (var (team, gaveUp) in _sim.Events.SidesOut)
                SystemAll(team, $"{_teamNames[team]} {(gaveUp ? "resigned" : "is out: it has no main base left")}.");

        // The AI commander taking or handing back a side: everyone hears it (the other side now has a
        // real opponent, or a human one).
        foreach (var (team, inCommand) in _sim.Events.AiCommandChanges)
            SystemAll(team, $"AI commander {(inCommand ? "is now running" : "has handed over")} {_teamNames[team]}.");
    }

    // Build every one-shot event frame this tick might send, ONCE, before any client is touched, and
    // open the tick for the low-rate streams (their per-key caches reset here). Per-team frame lists
    // are built eagerly where the event is tied to this exact tick (chaff visibility, lost contacts).
    private TickEvents PrepareBroadcastFrames(bool coarse)
    {
        BeginStreamTick(coarse);

        byte[][]? goneFrames = null;
        if (_sim.Events.Deaths.Count > 0)
        {
            goneFrames = new byte[_sim.Events.Deaths.Count][];
            for (int i = 0; i < _sim.Events.Deaths.Count; i++)
            {
                var (id, reason) = _sim.Events.Deaths[i];
                goneFrames[i] = Protocol.BuildShipGone(id, reason);
            }
        }

        // Missile detonation / expiry FX — broadcast to every client (cheap, rare), next to the
        // ship-death drain. Missile in-flight records are AOI-filtered per client below instead.
        byte[][]? missileGoneFrames = null;
        if (_sim.Events.MissileGone.Count > 0)
        {
            missileGoneFrames = new byte[_sim.Events.MissileGone.Count][];
            for (int i = 0; i < _sim.Events.MissileGone.Count; i++)
            {
                var g = _sim.Events.MissileGone[i];
                missileGoneFrames[i] = Protocol.BuildMissileGone(g.id, g.reason, g.sector, g.pos);
            }
        }

        // Serialize every live missile's record once (index-aligned to _sim.Missiles); each client
        // memcpys the ones its AOI picks. Skipped entirely when no missiles are in flight.
        var missiles = _sim.Missiles;
        SerializeMissiles(missiles);

        // Chaff spawns + mine pops — broadcast to every client (cheap, rare), like missile-gones.
        byte[][]? chaffFrames = null;
        if (_sim.Events.ChaffSpawned.Count > 0)
        {
            chaffFrames = new byte[_sim.Events.ChaffSpawned.Count][];
            for (int i = 0; i < _sim.Events.ChaffSpawned.Count; i++)
                chaffFrames[i] = Protocol.BuildChaff(_sim.Events.ChaffSpawned[i]);
        }
        // Ripcord flashes: one frame per end of each jump, gated per team below exactly like chaff.
        byte[][]? ripcordFxFrames = null;
        if (_sim.Events.RipcordFx.Count > 0)
        {
            ripcordFxFrames = new byte[_sim.Events.RipcordFx.Count][];
            for (int i = 0; i < _sim.Events.RipcordFx.Count; i++)
            {
                var r = _sim.Events.RipcordFx[i];
                ripcordFxFrames[i] = Protocol.BuildRipcordFx(r.shipId, r.team, r.sector, r.pos, r.phase);
            }
        }
        byte[][]? mineGoneFrames = null;
        if (_sim.Events.MineGone.Count > 0)
        {
            mineGoneFrames = new byte[_sim.Events.MineGone.Count][];
            for (int i = 0; i < _sim.Events.MineGone.Count; i++)
            {
                var g = _sim.Events.MineGone[i];
                mineGoneFrames[i] = Protocol.BuildMineGone(g.fieldId, g.mineIndex, g.reason, g.sector, g.pos);
            }
        }

        // Recon probes (WP5): a probe is a destructible, enemy-visible object, so gone events are
        // BROADCAST to every client (the owner AND the destroyer both want the outcome — reason 2
        // plays an explosion). A client that never had the probe no-ops the unknown id.
        List<byte[]>? probeGoneFrames = null;
        if (_sim.Events.ProbeGone.Count > 0)
        {
            probeGoneFrames = new(_sim.Events.ProbeGone.Count);
            foreach (var g in _sim.Events.ProbeGone)
                probeGoneFrames.Add(Protocol.BuildProbeGone(g.id, g.reason, g.sector, g.pos));
        }

        // Wreck salvage (v39): one reliable gone frame per item that left the world this step.
        // BROADCAST like a probe-gone (an unknown id no-ops client-side) — reason 2 is the only
        // authority for the pickup FX/toast, which MsgSalvage's reconcile-by-omission can't express.
        List<byte[]>? salvageGoneFrames = null;
        if (_sim.Events.SalvageGone.Count > 0)
        {
            salvageGoneFrames = new(_sim.Events.SalvageGone.Count);
            foreach (var g in _sim.Events.SalvageGone)
                salvageGoneFrames.Add(Protocol.BuildSalvageGone(g.id, g.reason, g.sector, g.pos, g.byShipId));
        }

        // Crew turrets (v42): build each changed ship's MANNED records ONCE per tick — the
        // per-client pass below only decides which ships are in view, never re-serializes them.
        // A ship whose last gunner just left produces no records; its seat going back to rest is
        // the roster frame's job (MsgCrew), so it is dropped here rather than sent as an empty set.
        List<(Simulation.ShipSim ship, TurretRecord[] rows)>? turretUpdates = null;
        foreach (var ts in _sim.Events.TurretUpdates)
        {
            var rows = Frames.Turrets(_sim, ts);
            if (rows.Length > 0)
                (turretUpdates ??= new()).Add((ts, rows));
        }

        bool fog = _sim.FogEnabled;

        // Lost contacts (fog): a ship that left a team's streamed union this vision apply → a reason-2
        // quiet-fade ShipGone to THAT team's clients only (real deaths stay in goneFrames, broadcast).
        // Grouped by team here so the per-client loop just replays its team's list.
        Dictionary<byte, List<byte[]>>? lostByTeam = null;
        if (fog && _sim.Events.LostContacts.Count > 0)
        {
            lostByTeam = new();
            foreach (var (lt, sid) in _sim.Events.LostContacts)
            {
                if (!lostByTeam.TryGetValue(lt, out var lst))
                    lostByTeam[lt] = lst = new();
                lst.Add(Protocol.BuildShipGone(sid, 2));
            }
        }

        // Fog point-visibility for chaff pops (F10): a per-(team, chaff-index) precompute, eager — a
        // chaff pop is a one-shot event tied to this exact tick, not a per-client anchor query.
        Dictionary<byte, HashSet<int>>? chaffVisByTeam = null;
        if (fog && _sim.Events.ChaffSpawned.Count > 0)
        {
            var cs = _sim.Events.ChaffSpawned;
            chaffVisByTeam = new();
            for (byte t = 0; t < _sim.World.TeamCount; t++)
            {
                HashSet<int>? vis = null;
                for (int i = 0; i < cs.Count; i++)
                    if (cs[i].Team != t && _sim.IsPointVisibleToTeam(t, cs[i].SectorId, cs[i].Pos))
                        (vis ??= new()).Add(i);
                if (vis != null)
                    chaffVisByTeam[t] = vis;
            }
        }

        // The same precompute for ripcord flashes. The two ends of a jump are judged separately, so seeing a
        // ship leave never gives away where it went.
        Dictionary<byte, HashSet<int>>? ripcordFxVisByTeam = null;
        if (fog && _sim.Events.RipcordFx.Count > 0)
        {
            var rs = _sim.Events.RipcordFx;
            ripcordFxVisByTeam = new();
            for (byte t = 0; t < _sim.World.TeamCount; t++)
            {
                HashSet<int>? vis = null;
                for (int i = 0; i < rs.Count; i++)
                    if (rs[i].team != t && _sim.IsPointVisibleToTeam(t, rs[i].sector, rs[i].pos))
                        (vis ??= new()).Add(i);
                if (vis != null)
                    ripcordFxVisByTeam[t] = vis;
            }
        }

        // Live rock shrink (mining): the rocks whose ore/radius changed this step (World.RocksChangedThisStep,
        // cleared at the TOP of the next Step — read here, after Step). ON-CHANGE ONLY, no coarse keepalive:
        // the Welcome + MsgReveal static records already carry each rock's CURRENT radius/orePct, so a fresh
        // join, a first fog-discovery, and a reconnect re-Welcome are never stale — there is nothing to
        // self-heal between deltas. Fog off: one shared frame set broadcast to all. Fog on: per-team, only
        // rocks that team has DISCOVERED (Protocol.BuildRockUpdatesFor) — an enemy mining an unscouted rock
        // must not leak its shrink; the rock arrives (with current size) via MsgReveal later.
        var changedRocks = _sim.World.RocksChangedThisStep;
        bool sendRocks = changedRocks.Count > 0;
        List<ulong>? changedRockList = sendRocks ? new List<ulong>(changedRocks) : null;
        List<byte[]>? rockBroadcast = (sendRocks && !fog) ? Protocol.BuildRockUpdates(_sim.World, changedRockList!) : null;
        Dictionary<byte, List<byte[]>>? rockFramesByTeam = (sendRocks && fog) ? new() : null;

        return new TickEvents
        {
            Fog = fog,
            GoneFrames = goneFrames,
            MissileGoneFrames = missileGoneFrames,
            Missiles = missiles,
            ChaffFrames = chaffFrames,
            ChaffVisByTeam = chaffVisByTeam,
            RipcordFxFrames = ripcordFxFrames,
            RipcordFxVisByTeam = ripcordFxVisByTeam,
            MineGoneFrames = mineGoneFrames,
            GateBlastFrames =
                _sim.Events.GateBlasts.Count == 0
                    ? null
                    : _sim
                        .Events.GateBlasts.Select(b => Protocol.BuildGateBlast(b.sector, b.pos, b.radius, b.secondsLeft))
                        .ToArray(),
            ProbeGoneFrames = probeGoneFrames,
            SalvageGoneFrames = salvageGoneFrames,
            TurretUpdates = turretUpdates,
            LostByTeam = lostByTeam,
            SendRocks = sendRocks,
            ChangedRockList = changedRockList,
            RockBroadcast = rockBroadcast,
            RockFramesByTeam = rockFramesByTeam,
        };
    }

    // Tell a client who just hit its ship, and how that ship stands with the enemy (AwarenessMessage) when that
    // changed.
    private void SendAwareness(Client client, Simulation.ShipSim ship, uint tick)
    {
        if (ship.HurtBy is { } hurtBy)
            foreach (ulong attacker in hurtBy.HitsAt(tick))
                client.Out.SendReliable(OutFrame.Whole(Protocol.BuildHitBy(attacker)));
        var (worst, next) = ship.HurtBy?.Worst(tick) ?? default;
        var now = new AwarenessMessage
        {
            ShipId = ship.ShipId,
            Flags = _sim.OnEnemyRadar(ship) ? AwarenessMessage.FlagSeen : (byte)0,
            Signature = ship.RadarSignature,
            WorstAttacker = worst,
            NextAttacker = next,
            LastMissile = ship.LastMissileId,
        };
        if (now.Equals(client.Awareness))
            return;
        client.Awareness = now;
        client.Out.SendReliable(OutFrame.Whole(now.ToBytes()));
    }

    // One client's slice of AfterStep's pre-pass: resolve its controlled ship / anchor / team (the
    // ShipIdOf call needs the sim's queue lock, so this whole pass stays sequential/off the parallel
    // snapshot path), then send this tick's frames in the fixed order below. Returns true if this
    // client's roster-visible state (ShipId or Team) changed this tick, so AfterStep can re-broadcast
    // the lobby roster once after the whole pass.
    //
    // ORDER (load-bearing): 1. parked reliable frames, YouAre; 2. death gone-frames; 3. the EARLY
    // low-rate streams (bases … contacts); 4. fog reveal slice + lost contacts; 5. the one-shot
    // gone-events (missile/chaff/mine/probe/salvage) — RELIABLE FX authority that must land BEFORE
    // 6. the LATE set streams (probes/minefields/salvage) that would otherwise silently prune the
    // same ids; 7. rock deltas; 8. this client's missiles. The snapshot itself is fanned out after
    // every client's pre-pass (FanOutSnapshots).
    private bool SendPerClientFrames(
        Client client,
        IReadOnlyList<Simulation.ShipSim> ships,
        uint tick,
        bool coarse,
        TickEvents ev
    )
    {
        bool fog = ev.Fog;
        bool rosterDirty = false;

        // The client's controlled ship changes over a match (combat -> escape pod ->
        // respawn), so re-issue YouAre whenever it flips. A 0 id = dead/awaiting respawn
        // (no ship to claim); the AOI then anchors on the home-sector origin.
        // Parked reliable frames from earlier full-queue ticks go out before anything new.
        client.Out.FlushReliable();

        ulong sid = _sim.ShipIdOf(client.Id);
        if (sid != client.ShipId)
        {
            client.ShipId = sid;
            rosterDirty = true;
            // RELIABLE: this is the only time the flip is ever announced — losing it strands
            // the client on a ship it doesn't know is its own (stuck "LAUNCHING…" hangar).
            if (sid != 0)
                client.Out.SendReliable(OutFrame.Whole(Protocol.BuildYouAre(sid)));
        }

        // A shipless pilot who is manning a teammate's turret rides that captain's ship (0 otherwise).
        ulong riding = sid != 0 ? 0UL : _sim.RidingShipIdOf(client.Id);

        if (sid != 0 && _shipIndexById.TryGetValue(sid, out int si))
        {
            client.AnchorPos = ships[si].State.Pos;
            client.AnchorSector = ships[si].SectorId;

            // Reconnect reclaim rebinds a held ship to this fresh connection on the sim thread, but
            // the hub-side team (and the lobby record) were reset to NoTeam at this connection's
            // Hello. Restore them from the reclaimed ship's authoritative team so its OWN records
            // stream (Hidden()/coarse both team-gate on client.Team) and its fog vision is correct
            // (F2). Sync the lobby exactly as MsgSetTeam does, then — since the reclaim resolved
            // AFTER the join Welcome (which under fog carried NoTeam's empty world) — re-send a fog
            // Welcome for the restored team (F1's team-change hook). A normal spawn already matches,
            // so only a reclaim trips this.
            byte shipTeam = ships[si].Team;
            if (shipTeam != client.Team && shipTeam < TeamCount)
            {
                byte picked = client.Team;
                client.Team = shipTeam;
                _lobby.SetTeam(client.Id, shipTeam);
                // Somebody who picks another side in flight stays on this one, and so must their wallet.
                _comms.SideChanged(client.Id, picked, shipTeam);
                rosterDirty = true;
                if (fog)
                    SendWelcome(client);
            }
        }
        else if (riding != 0 && _shipIndexById.TryGetValue(riding, out int ri))
        {
            // Riding gunner: no ship of their own (YouAre and client.ShipId stay untouched — they
            // must never think they are flying), but the AOI anchors on the CAPTAIN's ship, so the
            // ship they are strapped to and everything around it streams at full rate, and the
            // anchor-scoped sets (minefields/salvage) follow the captain through a warp.
            client.AnchorPos = ships[ri].State.Pos;
            client.AnchorSector = ships[ri].SectorId;
        }
        else
        {
            client.AnchorPos = default;
            // No live ship (spectator/dead): anchor on the client's team garrison sector if it has
            // one, else the map's default sector. (No hardcoded "home" — home = your garrison.)
            uint anchor = _sim.World.DefaultSector;
            foreach (var b in _sim.World.Bases)
                if (b.Team == client.Team)
                {
                    anchor = b.SectorId;
                    break;
                }
            client.AnchorSector = anchor;
        }

        ulong aboard = sid != 0 ? sid : riding;
        if (aboard != 0 && _shipIndexById.TryGetValue(aboard, out int ai))
            SendAwareness(client, ships[ai], tick);

        // RELIABLE: a ShipGone is sent exactly once, and the client never removes ships by
        // omission — a lost one leaves a ghost hull (and a stuck "IN FLIGHT" hangar when it
        // was the client's own dock/despawn).
        if (ev.GoneFrames is not null)
            foreach (var f in ev.GoneFrames)
                client.Out.SendReliable(OutFrame.Whole(f));

        // Bases, team state, loadouts, research, miner targets, constructor builds/state, the fog-off
        // base reveal, rock despawns, fog contacts — each on its declared scope/tier/cadence.
        SendStreams(_earlyStreams, client, coarse);

        if (fog)
        {
            var vision = _sim.VisionFor(client.Team); // null for a NoTeam spectator

            // MsgReveal (per-team, PER-CLIENT cursor): stream the bounded slice of the reveal log
            // this client is still behind on (F3). Lossless-by-cursor: the log is never drained, so
            // a dropped frame is simply resent next tick, and a late joiner streams the whole match's
            // discoveries in bounded slices. The cursor advances ONLY on a successful enqueue.
            if (vision is not null)
            {
                var rf = Protocol.BuildRevealSlice(
                    _sim.World,
                    vision,
                    client.RevealBaseCur,
                    client.RevealRockCur,
                    client.RevealAlephCur,
                    client.RevealSectorCur,
                    out int nb,
                    out int nr,
                    out int na,
                    out int ns
                );
                if (rf is not null && client.Out.TryWrite(OutFrame.Whole(rf)))
                {
                    client.RevealBaseCur = nb;
                    client.RevealRockCur = nr;
                    client.RevealAlephCur = na;
                    client.RevealSectorCur = ns;
                }
            }

            // Lost-contact quiet fades to this team only. RELIABLE: a reason-2 ShipGone is the
            // only removal path for a faded contact's mesh (no omission reconcile client-side).
            if (ev.LostByTeam is not null && ev.LostByTeam.TryGetValue(client.Team, out var lostFrames))
                foreach (var f in lostFrames)
                    client.Out.SendReliable(OutFrame.Whole(f));
        }

        // RELIABLE: gone-events are one-shot removal/FX authority (a lost MissileGone leaves a
        // ghost missile — in-flight streams stop, and the client only removes on the event).
        if (ev.MissileGoneFrames is not null)
            foreach (var f in ev.MissileGoneFrames)
                client.Out.SendReliable(OutFrame.Whole(f));

        // Chaff spawns: broadcast when fog off. When fog on, an ENEMY team receives a pop only if
        // its pop point is visible to that team at the spawn instant (own-team chaff always shown).
        if (ev.ChaffFrames is not null)
            for (int ci = 0; ci < ev.ChaffFrames.Length; ci++)
            {
                if (fog)
                {
                    var c = _sim.Events.ChaffSpawned[ci];
                    // Enemy pops only when visible to this team at the spawn instant — using the
                    // per-(team, chaff-index) precompute above (F10), not a per-client recompute.
                    if (
                        c.Team != client.Team
                        && !(
                            ev.ChaffVisByTeam is not null
                            && ev.ChaffVisByTeam.TryGetValue(client.Team, out var cv)
                            && cv.Contains(ci)
                        )
                    )
                        continue;
                }
                client.Out.SendLossy(OutFrame.Whole(ev.ChaffFrames[ci]));
            }

        // Ripcord flashes: a team always gets its own, and an enemy's only at the end it can see.
        if (ev.RipcordFxFrames is not null)
            for (int ri = 0; ri < ev.RipcordFxFrames.Length; ri++)
                if (
                    !fog
                    || _sim.Events.RipcordFx[ri].team == client.Team
                    || (
                        ev.RipcordFxVisByTeam is not null
                        && ev.RipcordFxVisByTeam.TryGetValue(client.Team, out var rv)
                        && rv.Contains(ri)
                    )
                )
                    client.Out.SendLossy(OutFrame.Whole(ev.RipcordFxFrames[ri]));

        if (ev.MineGoneFrames is not null)
            foreach (var f in ev.MineGoneFrames)
                client.Out.SendReliable(OutFrame.Whole(f));

        if (ev.GateBlastFrames is not null)
            foreach (var f in ev.GateBlastFrames)
                client.Out.SendReliable(OutFrame.Whole(f));

        // Recon probes: gone events broadcast to everyone (unknown ids no-op client-side).
        // RELIABLE: MsgProbes has no reconcile-by-omission — ProbeGone is the ONLY removal.
        if (ev.ProbeGoneFrames is not null)
            foreach (var f in ev.ProbeGoneFrames)
                client.Out.SendReliable(OutFrame.Whole(f));

        // Wreck salvage removals (v39): broadcast to everyone, RELIABLE. A reason-2 gone is the only
        // thing that tells a client an item was COLLECTED rather than expired — MsgSalvage prunes by
        // omission and cannot express the difference — and it carries the collector id the owner's
        // pickup banner keys on. An id this client never had is a harmless no-op.
        if (ev.SalvageGoneFrames is not null)
            foreach (var f in ev.SalvageGoneFrames)
                client.Out.SendReliable(OutFrame.Whole(f));

        // Probes (per team), minefields + salvage (per anchor sector, cursor-gated) — AFTER the
        // gone-events above, so a removal's FX lands before the set frame that prunes the same id.
        SendStreams(_lateStreams, client, coarse);

        // Live rock shrink (mining). Fog off: the shared broadcast frames. Fog on: this team's
        // discovered-only frames, built once per team (lazily) — a NoTeam spectator's null vision
        // yields no frames. Frames are non-pooled byte[], safe to hand to multiple clients.
        if (ev.SendRocks)
        {
            // RELIABLE: rock deltas are on-change only (no keepalive) — a lost one stays stale
            // until the NEXT harvest tick on that rock, which may never come.
            if (!fog)
            {
                foreach (var f in ev.RockBroadcast!)
                    client.Out.SendReliable(OutFrame.Whole(f));
            }
            else
            {
                if (!ev.RockFramesByTeam!.TryGetValue(client.Team, out var rkf))
                    ev.RockFramesByTeam[client.Team] = rkf = Protocol.BuildRockUpdatesFor(
                        _sim.World,
                        _sim.VisionFor(client.Team),
                        ev.ChangedRockList!
                    );
                foreach (var f in rkf)
                    client.Out.SendReliable(OutFrame.Whole(f));
            }
        }

        // In-flight missiles this client can see: same-sector within full-rate radius of its
        // anchor, OR homing on its own ship (incoming warning at any range). Built from the
        // shared record scratch. Cheap sequential build (rare, low count) off the parallel path.
        // NOT fog-filtered by design (accepted leak): a target needs its incoming-missile warning
        // even from an unseen attacker (RWR counterplay). See the plan's Fog-interactions note.
        if (ev.Missiles.Count > 0)
        {
            byte[]? missileFrame = BuildMissilesFor(client, ev.Missiles, tick);
            if (missileFrame is not null)
                client.Out.SendLossy(OutFrame.Whole(missileFrame));
        }

        // Crew turrets this client can see: the same AOI rule as the missiles above (its anchor
        // sector, within full-rate range), plus the ship it is RIDING at any range — a gunner's own
        // seat is in the frame too (the client ignores it; it predicts its own aim and bolts).
        // LOSSY: a dropped frame is superseded by the next change, and the aim is continuous.
        if (ev.TurretUpdates is not null)
        {
            byte[]? turretFrame = BuildTurretsFor(client, riding, ev.TurretUpdates, tick);
            if (turretFrame is not null)
                client.Out.SendLossy(OutFrame.Whole(turretFrame));
        }

        // Armed probes' shots around the client's anchor.
        if (
            _sim.Events.ProbeShots.Count > 0
            && Frames.ProbeShots(_sim, client.AnchorSector, client.AnchorPos, FullRateRadiusSq) is { } probeShots
        )
            client.Out.SendLossy(OutFrame.Whole(probeShots.ToBytes()));

        return rosterDirty;
    }

    // Snapshot fan-out stage: the shared/team-filtered coarse-tick fast path, and otherwise the
    // (possibly parallel) per-client snapshot build. Reads _dispatchList as populated by AfterStep's
    // per-client pre-pass loop.
    private void FanOutSnapshots(IReadOnlyList<Simulation.ShipSim> ships, bool mid, bool coarse)
    {
        int n = _dispatchList.Count;

        // Shared coarse snapshot: on a coarse tick where every alive ship fits under MaxRecords,
        // no client prunes, so every client's snapshot body is the identical all-ships set that
        // SerializeRecords already packed at the front of _recordScratch. Build it ONCE and
        // broadcast (like the bases frame) instead of re-scanning all ships per client. Falls
        // through to the per-client path only when the cap forces nearest-N pruning (a furball).
        if (coarse && _aliveCount <= MaxRecords && n > 0)
        {
            if (!_sim.FogEnabled)
            {
                var shared = OutFrame.Whole(BuildSharedCoarseSnapshot());
                for (int i = 0; i < n; i++)
                    _dispatchList[i].Out.SendLossy(shared);
                _recordsSent += (long)_aliveCount * n; // sim thread only here, no interlock needed
                _snapshotCount += n;
                return;
            }

            // Fog on: the single shared buffer would leak every ship to everyone (risk #1). Build one
            // team-filtered coarse buffer per team present this tick (lazily), and hand each client the
            // buffer for its team. Clients on the same team share one buffer (non-pooled, so the send
            // loop won't return it). Built on the sim thread — TeamVision reads are quiescent here.
            var byTeam = new Dictionary<byte, (byte[] buf, int recs)>();
            for (int i = 0; i < n; i++)
            {
                var c = _dispatchList[i];
                if (!byTeam.TryGetValue(c.Team, out var entry))
                    byTeam[c.Team] = entry = BuildCoarseSnapshotForTeam(c.Team, ships);
                c.Out.SendLossy(OutFrame.Whole(entry.buf));
                _recordsSent += entry.recs;
                _snapshotCount += 1;
            }
            return;
        }

        // Snapshot fan-out. Each client's snapshot reads only shared read-only state (the
        // serialized records, the AOI grid, ship rows) and writes its own bounded channel, so
        // the builds are independent. With a worker pool and enough clients, publish the roster
        // to the pool and help drain it; otherwise build sequentially on the sim thread.
        if (_workQueue is not null && n >= ParallelClientThreshold)
        {
            // Capture this tick's shared inputs for the workers, arm the barrier, then publish.
            // _fanoutPending is set to the full count BEFORE any item is queued, so a worker that
            // drains fast can't prematurely hit zero. The sim thread then drains alongside the
            // workers (its core would otherwise just block) and finally waits for stragglers.
            _dispatchShips = ships;
            _dispatchMid = mid;
            _dispatchCoarse = coarse;
            _fanoutDone.Reset();
            Volatile.Write(ref _fanoutPending, n);
            var writer = _workQueue.Writer;
            for (int i = 0; i < n; i++)
                writer.TryWrite(_dispatchList[i]);

            while (_workQueue.Reader.TryRead(out var client))
                BuildAndCountDown(client);
            _fanoutDone.Wait();
        }
        else
        {
            for (int i = 0; i < n; i++)
                _dispatchList[i].Out.SendLossy(BuildSnapshotFor(_dispatchList[i], ships, mid, coarse));
        }
    }

    // Rebuild the per-tick AOI acceleration structures on the sim thread. _shipIndexById always
    // (cheap, needed for anchors); the sector→cell→indices grid only when buildGrid (plain/mid
    // ticks). Cell lists are returned to _cellPool and reused so steady state allocates nothing.
    private void RebuildAoiIndex(IReadOnlyList<Simulation.ShipSim> ships, bool buildGrid)
    {
        _shipIndexById.Clear();
        if (buildGrid)
            foreach (var sectorGrid in _aoiGrid.Values)
            {
                foreach (var cell in sectorGrid.Values)
                {
                    cell.Clear();
                    _cellPool.Push(cell);
                }
                sectorGrid.Clear();
            }

        for (int i = 0; i < ships.Count; i++)
        {
            var s = ships[i];
            if (!s.Alive)
                continue;
            _shipIndexById[s.ShipId] = i;
            if (!buildGrid)
                continue;

            if (!_aoiGrid.TryGetValue(s.SectorId, out var grid))
                _aoiGrid[s.SectorId] = grid = new Dictionary<(int, int, int), List<int>>();
            var key = (CellOf(s.State.Pos.X), CellOf(s.State.Pos.Y), CellOf(s.State.Pos.Z));
            if (!grid.TryGetValue(key, out var cell))
                grid[key] = cell = _cellPool.Count > 0 ? _cellPool.Pop() : new List<int>();
            cell.Add(i);
        }
    }

    // Classify every alive ship as moving/not for this tick (sim thread, before the fan-out).
    // moving = speedSq > (wasMoving ? exit : enter) — hysteretic so a ship idling near the
    // threshold doesn't flap its streaming cadence. Keyed by ShipId so the bit survives across
    // ticks even as the ships list compacts on despawn. Index-aligned _moving + the small
    // _movingIndices set are consumed read-only by BuildSnapshotFor.
    private void ComputeMotionBits(IReadOnlyList<Simulation.ShipSim> ships)
    {
        int n = ships.Count;
        if (_moving.Length < n)
            _moving = new bool[Math.Max(n, _moving.Length * 2)];
        _movingIndices.Clear();
        int moving = 0;
        for (int i = 0; i < n; i++)
        {
            var s = ships[i];
            if (!s.Alive)
            {
                _moving[i] = false;
                continue;
            }
            float speedSq = s.State.Vel.LengthSquared();
            bool was = _wasMoving.TryGetValue(s.ShipId, out var w) && w;
            bool now = speedSq > (was ? MovingExitSpeedSq : MovingEnterSpeedSq);
            _wasMoving[s.ShipId] = now;
            _moving[i] = now;
            if (now)
            {
                _movingIndices.Add(i);
                moving++;
            }
        }
        _movingCount = moving;
    }

    // Drop hysteresis memory for despawned ships (called on the ~5 s [aoi-stats] cadence, not
    // per tick — a stale entry is never READ, since ComputeMotionBits only looks up currently
    // alive ships and ShipIds are never reused; this only bounds the dictionary's size). Prunes
    // against _shipIndexById, which RebuildAoiIndex refreshes to exactly the alive set each tick.
    private void PruneMotionMemory()
    {
        if (_wasMoving.Count <= _shipIndexById.Count)
            return;
        _motionPrune.Clear();
        foreach (var id in _wasMoving.Keys)
            if (!_shipIndexById.ContainsKey(id))
                _motionPrune.Add(id);
        foreach (var id in _motionPrune)
            _wasMoving.Remove(id);
    }

    private readonly List<ulong> _motionPrune = new();

    // Serialize each alive ship's record once into _recordScratch (sim thread, no clients
    // touch these arrays); fills _recordOffset[i] with the byte offset for ship index i.
    private void SerializeRecords(IReadOnlyList<Simulation.ShipSim> ships)
    {
        int n = ships.Count;
        if (_recordOffset.Length < n)
            _recordOffset = new int[Math.Max(n, _recordOffset.Length * 2)];
        int need = n * Protocol.ShipRecordSize;
        if (_recordScratch.Length < need)
            _recordScratch = new byte[Math.Max(need, _recordScratch.Length * 2)];

        int slot = 0;
        for (int i = 0; i < n; i++)
        {
            if (!ships[i].Alive)
            {
                _recordOffset[i] = -1;
                continue;
            }
            int off = slot * Protocol.ShipRecordSize;
            Protocol.WriteShip(_recordScratch.AsSpan(off, Protocol.ShipRecordSize), ships[i]);
            _recordOffset[i] = off;
            slot++;
        }
        _aliveCount = slot; // alive records occupy _recordScratch[0 .. slot*ShipRecordSize)
    }

    // Serialize each live missile's record once into _missileScratch (index-aligned to the missile
    // list). Grows the scratch as needed. No-op when there are no missiles.
    private void SerializeMissiles(IReadOnlyList<Simulation.MissileSim> missiles)
    {
        int n = missiles.Count;
        if (n == 0)
            return;
        int need = n * Protocol.MissileRecordSize;
        if (_missileScratch.Length < need)
            _missileScratch = new byte[Math.Max(need, _missileScratch.Length * 2)];
        for (int i = 0; i < n; i++)
            Protocol.WriteMissile(
                _missileScratch.AsSpan(i * Protocol.MissileRecordSize, Protocol.MissileRecordSize),
                missiles[i]
            );
    }

    // Build one client's MsgMissiles frame from the shared scratch, or null if none are in view.
    // Header: MsgMissiles(1) + tick(4) + count(1), then count x MissileRecordSize record slices.
    private byte[]? BuildMissilesFor(Client client, IReadOnlyList<Simulation.MissileSim> missiles, uint tick)
    {
        Vec3 myPos = client.AnchorPos;
        uint mySector = client.AnchorSector;
        ulong myShip = client.ShipId;

        // First pass: which missile indices this client can see.
        Span<int> picks = missiles.Count <= 128 ? stackalloc int[missiles.Count] : new int[missiles.Count];
        int count = 0;
        for (int i = 0; i < missiles.Count; i++)
        {
            var m = missiles[i];
            bool inView =
                (m.SectorId == mySector && (m.Pos - myPos).LengthSquared() <= FullRateRadiusSq)
                || (myShip != 0 && m.TargetShipId == myShip);
            if (inView)
                picks[count++] = i;
        }
        if (count == 0)
            return null;

        byte[] buf = new byte[1 + 4 + 1 + count * Protocol.MissileRecordSize];
        buf[0] = Protocol.MsgMissiles;
        BitConverter.TryWriteBytes(buf.AsSpan(1), tick);
        buf[5] = (byte)count;
        int dst = 6;
        for (int i = 0; i < count; i++)
        {
            Buffer.BlockCopy(_missileScratch, picks[i] * Protocol.MissileRecordSize, buf, dst, Protocol.MissileRecordSize);
            dst += Protocol.MissileRecordSize;
        }
        return buf;
    }

    // Build one client's MsgTurrets frame from this tick's pre-built per-ship records, or null when
    // none of the changed ships are in view. `riding` is the ship a shipless gunner is strapped to
    // (0 otherwise) — it always sees its own ride's turrets, however far the anchor pass placed it.
    // The record count is a u8 on the wire, so the frame is capped at 255 records (a ship that loses
    // the race simply streams on the next tick one of its turrets changes).
    private byte[]? BuildTurretsFor(
        Client client,
        ulong riding,
        List<(Simulation.ShipSim ship, TurretRecord[] rows)> updates,
        uint tick
    )
    {
        Vec3 myPos = client.AnchorPos;
        uint mySector = client.AnchorSector;
        // Fog of war: the same enemy-ship gate the snapshot build applies (radar OR eyeball set, own
        // team always passes). Unlike the missile stream this is NOT an accepted leak — a fogged
        // crewed ship's id + aim every tick would be a wallhack for a modified client.
        bool fog = _sim.FogEnabled;
        byte myTeam = client.Team;
        Simulation.TeamVision? vision = fog ? _sim.VisionFor(myTeam) : null;
        List<TurretRecord>? rows = null;
        foreach (var (ship, recs) in updates)
        {
            if (
                fog
                && ship.Team != myTeam
                && (
                    vision == null
                    || (!vision.VisibleEnemyShips.Contains(ship.ShipId) && !vision.EyeballShips.Contains(ship.ShipId))
                )
            )
                continue;
            bool inView =
                (ship.SectorId == mySector && (ship.State.Pos - myPos).LengthSquared() <= FullRateRadiusSq)
                || (riding != 0 && riding == ship.ShipId);
            if (!inView)
                continue;
            rows ??= new();
            if (rows.Count + recs.Length > 255)
                break;
            rows.AddRange(recs);
        }
        return rows is null || rows.Count == 0 ? null : Protocol.BuildTurrets(tick, rows.ToArray());
    }

    // Build the MsgMinefields frame for one anchor sector: [13][u16 anchorSector][u8 count] + count x
    // 41-B records (v35). Always returns a frame (an empty one when the sector has no fields) so a
    // removal propagates; the u16 header names the sector even for an empty frame so the client can
    // prune stale rows on an anchor change. Fog on: own-team fields always stream; an enemy field
    // streams only while its anchor (center) point is visible to `team` — hidden minefields are the
    // feature (collisions stay server-side). `enemyVisible` (fog on) is the precomputed set of enemy
    // field ids visible to `team` this tick (F10) — reused for both the count and write passes.
    private byte[] BuildMinefieldsFor(uint sector, byte team, HashSet<ulong>? enemyVisible)
    {
        var fields = _sim.Minefields;
        bool fog = _sim.FogEnabled;
        bool Visible(Simulation.MineFieldSim f) =>
            !fog || f.Team == team || (enemyVisible is not null && enemyVisible.Contains(f.FieldId));

        int cnt = 0;
        for (int i = 0; i < fields.Count; i++)
            if (fields[i].SectorId == sector && Visible(fields[i]))
                cnt++;
        byte[] buf = new byte[4 + cnt * Protocol.MinefieldRecordSize];
        buf[0] = Protocol.MsgMinefields;
        BitConverter.TryWriteBytes(buf.AsSpan(1), (ushort)sector);
        buf[3] = (byte)Math.Min(cnt, 255);
        int dst = 4;
        for (int i = 0; i < fields.Count; i++)
            if (fields[i].SectorId == sector && Visible(fields[i]))
            {
                Protocol.WriteMinefield(buf.AsSpan(dst, Protocol.MinefieldRecordSize), fields[i]);
                dst += Protocol.MinefieldRecordSize;
            }
        return buf;
    }

    // Build the MsgSalvage frame for one anchor sector: [30][u16 anchorSector][u8 count] + count x
    // 29-B records (v39). BuildMinefieldsFor's contract exactly — always a frame (an empty one when
    // the sector holds nothing) so a removal propagates, and the u16 header names the sector even at
    // count 0 so the client can prune stale rows on an anchor change. `visible` is the precomputed
    // set of item ids this team can see (SalvageVisFor); null = fog off, everything streams.
    private byte[] BuildSalvageFor(uint sector, byte team, HashSet<ulong>? visible)
    {
        var items = _sim.Salvage;

        // Local function (not a Func<> variable): a direct call in both passes, no delegate alloc.
        bool Visible(Simulation.SalvageSim it) => visible is null || visible.Contains(it.Id);

        int cnt = 0;
        for (int i = 0; i < items.Count; i++)
            if (items[i].SectorId == sector && Visible(items[i]))
                cnt++;
        cnt = Math.Min(cnt, 255); // the sector cap keeps this well under 255; clamp anyway (u8 count)
        byte[] buf = new byte[4 + cnt * Protocol.SalvageRecordSize];
        buf[0] = Protocol.MsgSalvage;
        BitConverter.TryWriteBytes(buf.AsSpan(1), (ushort)sector);
        buf[3] = (byte)cnt;
        int dst = 4;
        int written = 0;
        for (int i = 0; i < items.Count && written < cnt; i++)
            if (items[i].SectorId == sector && Visible(items[i]))
            {
                Protocol.WriteSalvage(buf.AsSpan(dst, Protocol.SalvageRecordSize), items[i], _sim.Tick);
                dst += Protocol.SalvageRecordSize;
                written++;
            }
        return buf;
    }

    // Build the per-team MsgProbes frame: [18][u8 count] + count x 30-B records. The frame is the
    // team's COMPLETE visible probe set (all sectors — a probe is a strategic team asset, not anchor-
    // sector scoped like a minefield), so the client reconciles by omission (ApplyProbes drops any
    // probe absent from the frame). A team sees: its OWN probes always, PLUS enemy probes it can
    // currently radar-detect (fog on, VisibleEnemyProbes) or ALL probes (fog off — a destructible
    // object must be visible to be countered, symmetric for both teams).
    private byte[] BuildProbesFor(byte team)
    {
        var probes = _sim.Probes;
        bool fog = _sim.FogEnabled;
        var vision = fog ? _sim.VisionFor(team) : null;

        bool ShouldSend(Simulation.ProbeSim p) =>
            p.Team == team || (!fog) || (vision is not null && vision.VisibleEnemyProbes.Contains(p.ProbeId));

        int cnt = 0;
        for (int i = 0; i < probes.Count; i++)
            if (ShouldSend(probes[i]))
                cnt++;
        cnt = Math.Min(cnt, 255);
        byte[] buf = new byte[2 + cnt * Protocol.ProbeRecordSize];
        buf[0] = Protocol.MsgProbes;
        buf[1] = (byte)cnt;
        int dst = 2;
        int written = 0;
        uint tick = _sim.Tick;
        for (int i = 0; i < probes.Count && written < cnt; i++)
        {
            if (!ShouldSend(probes[i]))
                continue;
            Protocol.WriteProbe(buf.AsSpan(dst, Protocol.ProbeRecordSize), probes[i], tick, _sim.RipcordCapacity(probes[i]));
            dst += Protocol.ProbeRecordSize;
            written++;
        }
        return buf;
    }

    // Snapshot header: MsgSnapshot(1) + tick(4) + phase(1) + winner(1) + count(2) — the shared SnapshotMessage layout.
    private const int SnapshotHeader = SnapshotMessage.HeaderSize;

    // The all-ships snapshot shared by every client on an unpruned coarse tick. The body is
    // exactly the contiguous alive-record block SerializeRecords packed, so this is one header
    // write + one BlockCopy regardless of client count. Plain (not pooled) array: many clients
    // hold the reference, so the send loop must not return it — GC reclaims it.
    private byte[] BuildSharedCoarseSnapshot()
    {
        int count = _aliveCount;
        int len = SnapshotHeader + count * Protocol.ShipRecordSize;
        byte[] buf = new byte[len];
        buf[0] = Protocol.MsgSnapshot;
        BitConverter.TryWriteBytes(buf.AsSpan(1), _dispatchTick);
        buf[5] = _dispatchPhase;
        buf[6] = _dispatchWinner;
        BitConverter.TryWriteBytes(buf.AsSpan(7), (ushort)count);
        Buffer.BlockCopy(_recordScratch, 0, buf, SnapshotHeader, count * Protocol.ShipRecordSize);
        return buf;
    }

    // Fog-on variant of the shared coarse snapshot: one buffer for a whole team, carrying every own
    // ship plus only the enemy ships that team currently streams (radar ∪ eyeball). Copies from the
    // already-serialized _recordScratch by ship-list index. Sim-thread only (quiescent TeamVision).
    private (byte[] buf, int recs) BuildCoarseSnapshotForTeam(byte team, IReadOnlyList<Simulation.ShipSim> ships)
    {
        var vision = _sim.VisionFor(team);
        bool Streamed(Simulation.ShipSim s) =>
            s.Team == team
            || (vision != null && (vision.VisibleEnemyShips.Contains(s.ShipId) || vision.EyeballShips.Contains(s.ShipId)));

        int count = 0;
        for (int i = 0; i < ships.Count; i++)
            if (ships[i].Alive && Streamed(ships[i]))
                count++;

        int len = SnapshotHeader + count * Protocol.ShipRecordSize;
        byte[] buf = new byte[len];
        buf[0] = Protocol.MsgSnapshot;
        BitConverter.TryWriteBytes(buf.AsSpan(1), _dispatchTick);
        buf[5] = _dispatchPhase;
        buf[6] = _dispatchWinner;
        BitConverter.TryWriteBytes(buf.AsSpan(7), (ushort)count);
        int dst = SnapshotHeader;
        for (int i = 0; i < ships.Count; i++)
        {
            if (!ships[i].Alive || !Streamed(ships[i]))
                continue;
            Buffer.BlockCopy(_recordScratch, _recordOffset[i], buf, dst, Protocol.ShipRecordSize);
            dst += Protocol.ShipRecordSize;
        }
        return (buf, count);
    }

    private OutFrame BuildSnapshotFor(Client client, IReadOnlyList<Simulation.ShipSim> ships, bool midTick, bool coarseTick)
    {
        // AOI anchor was cached by AfterStep's pre-pass (own ship, or home-sector origin).
        Vec3 myPos = client.AnchorPos;
        uint mySector = client.AnchorSector;
        float r1sq = FullRateRadiusSq;
        float r2sq = MidRateRadiusSq;

        // Fog of war: an enemy record is streamed only when this client's team has it in its radar OR
        // eyeball set (own-team always passes). The TeamVision sets are swapped whole at the vision
        // apply boundary on the sim thread; the fan-out runs after Step() with the sim thread parked,
        // so reading them here is a quiescent read (no lock). Fetched once per snapshot build.
        bool fog = _sim.FogEnabled;
        byte myTeam = client.Team;
        Simulation.TeamVision? vision = fog ? _sim.VisionFor(myTeam) : null;
        bool Hidden(Simulation.ShipSim s) =>
            fog
            && s.Team != myTeam
            && (vision == null || (!vision.VisibleEnemyShips.Contains(s.ShipId) && !vision.EyeballShips.Contains(s.ShipId)));

        // A radar-visible enemy is streamed LIVE every tick — regardless of AOI distance or sector —
        // so a remote team sensor (a deployed probe, a distant scout, a base) reads as a continuous
        // feed rather than a coarse-cadence blip. Without this, an enemy the team can see ONLY through
        // a far-off probe refreshes solely on the coarse keepalive (~500 ms) unless a friendly ship
        // happens to be nearby. The distance tiers below skip these ids so they aren't double-added.
        // Eyeball-tier contacts stay distance-gated (they're a proximity glimpse near a friendly ship);
        // fog off ⇒ vision == null ⇒ this whole path is inert, so the LOD is byte-identical to pre-fog.
        bool RadarSeen(Simulation.ShipSim s) =>
            vision != null && s.Team != myTeam && vision.VisibleEnemyShips.Contains(s.ShipId);

        var picks = client.Scratch;
        picks.Clear();
        if (vision != null)
            foreach (var id in vision.VisibleEnemyShips)
                if (_shipIndexById.TryGetValue(id, out int ri) && ships[ri].Alive)
                {
                    var s = ships[ri];
                    // Real distance when co-sector (so a MaxRecords furball overflow still ranks these
                    // sensibly against nearby ships); MaxValue cross-sector — kept at full rate on a
                    // normal tick, dropped first only if that rare overflow backstop ever fires.
                    float d2 = s.SectorId == mySector ? (s.State.Pos - myPos).LengthSquared() : float.MaxValue;
                    picks.Add((d2, ri));
                }
        if (coarseTick)
        {
            // Coarse keepalive: every ship, all sectors (far same-sector + other-sector contacts)
            // — radar/minimap completeness, so this tier genuinely needs the full scan.
            for (int i = 0; i < ships.Count; i++)
            {
                var s = ships[i];
                if (!s.Alive)
                    continue;
                if (Hidden(s))
                    continue;
                if (RadarSeen(s))
                    continue; // already added at full rate above
                if (s.SectorId == mySector)
                    picks.Add(((s.State.Pos - myPos).LengthSquared(), i));
                else
                    picks.Add((float.MaxValue, i));
            }
        }
        else if (midTick)
        {
            // Mid shell: same-sector ships within R2. Iterate only this sector's grid cells, so
            // other sectors' ships are skipped entirely (no full-world scan).
            if (_aoiGrid.TryGetValue(mySector, out var grid))
                foreach (var cell in grid.Values)
                foreach (int i in cell)
                {
                    if (Hidden(ships[i]))
                        continue;
                    if (RadarSeen(ships[i]))
                        continue; // streamed live above, distance-independent
                    float d2 = (ships[i].State.Pos - myPos).LengthSquared();
                    // Distance gate OR the motion floor: a MOVING same-sector ship rides the mid
                    // cadence at any distance (see the motion policy near the top). This loop only
                    // walks the viewer's sector grid, so sector scope is implicit.
                    if (d2 <= r2sq || _moving[i])
                        picks.Add((d2, i));
                }
        }
        else
        {
            // Full-rate only (the common tick): same-sector ships within R1, gathered from the
            // viewer's 3x3x3 cell neighborhood (AoiCellRadius). Cell >= R1 guarantees coverage.
            if (_aoiGrid.TryGetValue(mySector, out var grid))
            {
                int cx = CellOf(myPos.X),
                    cy = CellOf(myPos.Y),
                    cz = CellOf(myPos.Z),
                    r = AoiCellRadius;
                for (int gx = cx - r; gx <= cx + r; gx++)
                for (int gy = cy - r; gy <= cy + r; gy++)
                for (int gz = cz - r; gz <= cz + r; gz++)
                    if (grid.TryGetValue((gx, gy, gz), out var cell))
                        foreach (int i in cell)
                        {
                            if (Hidden(ships[i]))
                                continue;
                            if (RadarSeen(ships[i]))
                                continue; // streamed live above, distance-independent
                            float d2 = (ships[i].State.Pos - myPos).LengthSquared();
                            if (d2 <= r1sq)
                                picks.Add((d2, i));
                        }
            }

            // Motion full-rate promotion (SIM_MOVING_FULLRATE_RADIUS): a same-sector MOVING ship
            // inside movingFullSq streams every tick, not just mid. The neighborhood gather above
            // only reaches ~R1, so a mover past it wouldn't be visited on a plain tick — walk the
            // small moving set directly instead. d2 > r1sq skips movers the neighborhood already
            // added (dedup, since it covers exactly the same-sector d2<=R1 set); Hidden/RadarSeen
            // mirror the branch filters (a radar-seen enemy was already streamed live above).
            if (MovingFullRateRadiusSq > 0f)
            {
                float mfsq = MovingFullRateRadiusSq;
                foreach (int i in _movingIndices)
                {
                    var s = ships[i];
                    if (s.SectorId != mySector)
                        continue;
                    if (Hidden(s) || RadarSeen(s))
                        continue;
                    float d2 = (s.State.Pos - myPos).LengthSquared();
                    if (d2 > r1sq && d2 <= mfsq)
                        picks.Add((d2, i));
                }
            }
        }

        // Backstop only: if a furball packs more than MaxRecords ships into the streamed set,
        // keep the nearest and drop the rest to bound bandwidth. This is the ONLY path that
        // sorts, and it fires solely on overflow — the common case skips ranking entirely.
        if (picks.Count > MaxRecords)
        {
            picks.Sort(static (a, b) => a.Dist2.CompareTo(b.Dist2));
            picks.RemoveRange(MaxRecords, picks.Count - MaxRecords);
        }
        int count = picks.Count;

        int len = SnapshotHeader + count * Protocol.ShipRecordSize;
        byte[] buf = ArrayPool<byte>.Shared.Rent(len);
        buf[0] = Protocol.MsgSnapshot;
        BitConverter.TryWriteBytes(buf.AsSpan(1), _dispatchTick);
        buf[5] = _dispatchPhase;
        buf[6] = _dispatchWinner;
        BitConverter.TryWriteBytes(buf.AsSpan(7), (ushort)count);

        int dst = SnapshotHeader;
        for (int i = 0; i < count; i++)
        {
            // Records were serialized once in SerializeRecords; AOI only picks alive ships,
            // which all hold a valid offset, so this is a straight memcpy of the slice.
            Buffer.BlockCopy(_recordScratch, _recordOffset[picks[i].Index], buf, dst, Protocol.ShipRecordSize);
            dst += Protocol.ShipRecordSize;
        }
        Interlocked.Add(ref _recordsSent, count);
        Interlocked.Increment(ref _snapshotCount);
        return new OutFrame(buf, len, true);
    }
}
