using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using SIPSorcery.Net;
using StellarAllegiance.Shared.Lobby;

namespace SimServer.Net;

// Publishes this game server to the public lobby so clients can discover and join it. Opt-in BY
// NAME: only registers when SIM_PUBLIC_NAME (3-50 chars) is set; with no name the server stays
// private (direct ws://host:8090 only) and this whole subsystem is dormant.
//
// Also implements ILobbyIdentity (plan .PLAN/LobbyRankingService.md §4 WP2.1): the seam WP2.2
// (Hello join tokens) and WP2.3 (match reporting) code against. Before it can register at all it
// must hold a Game Server credential (public-lobby/CONTEXT.md "Game Server") — either resumed from
// SIM_AUTH_FILE or minted via the device-code flow (LobbyAuthSession) — so the server runs UNLISTED
// while unauthenticated/mid-approval. Once verified, POST /servers carries `Authorization: Bearer
// <access token>`, binding the listing to that Game Server's Operator (a Verified listing).
//
// After registration the server opens a WebSocket to /servers/ws. While that WS is open the lobby
// considers it alive (no periodic heartbeats needed). State updates (player count, game state) are
// pushed over the WS only when values actually change; a ping is sent every ~25 s as a keepalive
// within the 30 s registry TTL. WebRTC offers from clients are pushed back down the same channel
// (no long-polling /pending). On a WS drop the server RESUMES the same session (the lobby holds a
// dropped listing for a grace), so a blip keeps the listing id and needs no token refresh; only
// when the lobby no longer knows the session (it restarted, or the grace ran out) does the server
// register afresh. Every drop is logged with how long the link lived and why it ended.
//
// Env:
//   PUBLIC_LOBBY          public-lobby base — host:port or https://domain
//                         (default https://stellarlobby.wivuu.com). This is
//                         ALSO the join token issuer (WP2.2/JoinTokenVerifier) — it must equal the
//                         lobby's own LOBBY_PUBLIC_URL or offline token verification will reject
//                         every token on a wrong-issuer mismatch.
//   SIM_PUBLIC_NAME       3-50 char public name; gates registration. Also the device-code
//                         approval page's server label (`client:"sim-server", serverName`).
//   SIM_AUTH_FILE         path to the persisted Game Server credential (lobbyBase, gameServerId,
//                         serverName, refreshToken); default beside the sim-cache dir (see
//                         SimAssets.CacheDir / LobbyCredentialStore.ResolveDefaultPath). Deleted
//                         and re-minted if its lobbyBase doesn't match PUBLIC_LOBBY, or the lobby
//                         refuses the refresh (invalid_grant).
//   SIM_MAX_PLAYERS       capacity advertised in the lobby browser (default 32)
//   SIM_PUBLIC_PORT       public-facing port to advertise/probe (default = the listen port; set
//                         when a port-forward maps a different external port)
//   SIM_PUBLIC_ENDPOINT   optional address we assert as reachable — host:port (behind container NAT
//                         / a proxy) or a scheme'd https://domain (a PaaS HTTPS edge); the lobby
//                         probes it and advertises it only if it answers /health. Defaults to
//                         https://$RAILWAY_PUBLIC_DOMAIN on Railway.
public sealed class LobbyRegistrar : ILobbyIdentity
{
    public const string DefaultLobby = "https://stellarlobby.wivuu.com";

    // When we assert a public endpoint but the lobby can't reach it yet (PaaS domain propagation),
    // re-register on a faster cadence to re-probe until it flips to DIRECT — capped.
    static readonly TimeSpan DirectRetryEvery = TimeSpan.FromSeconds(15);
    const int MaxDirectRetries = 8;

    // Resuming a dropped WS: one jittered attempt per step, well inside the lobby's 30 s resume grace
    // (public-lobby LOBBY_SERVER_RESUME_GRACE_SECONDS); running out of steps means register afresh.
    static readonly TimeSpan[] ResumeBackoff =
    [
        TimeSpan.FromSeconds(0.5),
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8),
    ];

    // A link that lived at least this long dropped for an outside reason; a shorter one is flapping.
    static readonly TimeSpan StableLink = TimeSpan.FromSeconds(30);
    static readonly TimeSpan WsKeepAliveInterval = TimeSpan.FromSeconds(15);
    static readonly TimeSpan WsKeepAliveTimeout = TimeSpan.FromSeconds(20);
    static readonly TimeSpan WsHandshakeTimeout = TimeSpan.FromSeconds(10);
    static readonly TimeSpan RegisterRetry = TimeSpan.FromSeconds(5);

    private readonly ClientHub _hub;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly string _shareBase; // http://host:port
    private readonly string _name;
    private readonly int _port; // public-facing port the lobby probes/advertises
    private readonly string? _publicEndpoint;
    private readonly int _maxPlayers; // capacity advertised to the lobby browser
    private readonly bool _protected; // true when a shared-secret password gates joins
    private readonly ILoggerFactory _loggerFactory; // kept to build the WebRtcListener's logger lazily
    private readonly ILogger _log;
    private readonly LobbyAuthSession _authSession; // device-code/refresh state machine (ILobbyIdentity)

    private string? _sessionId;
    private string? _secret; // per-session capability minted by the lobby at registration
    private string? _listingId; // ILobbyIdentity.ListingId — this listing's session id while live
    private JoinTokenVerifier? _verifier; // ILobbyIdentity.Verifier — built once, refreshed per registration
    private bool _needsReauth; // set on a 401 whose refresh also failed — RunAsync restarts the auth flow
    private bool _refused; // set on a 403 — the lobby is turning us away on purpose, not failing

    /// <summary>How long to wait between retries once the lobby has refused us outright.</summary>
    private static readonly TimeSpan RefusedRetry = TimeSpan.FromMinutes(2);

    /// <summary>First line of a refusal body, trimmed — enough for the operator to see why.</summary>
    private static string Summarise(string body)
    {
        var text = body.Trim();
        if (text.Length > 200)
            text = text[..200];
        return text.Length == 0 ? "no reason given" : text;
    }

    private CancellationTokenSource? _listenerCts;
    private bool _gotDirect; // last registration came back DIRECT
    private int _directRetries; // re-register attempts spent waiting for our endpoint to go live
    private Channel<PendingOfferDto>? _offerChannel; // written by WS receive, read by WebRtcListener

    private LobbyRegistrar(
        ClientHub hub,
        string shareBase,
        string name,
        int port,
        string? publicEndpoint,
        int maxPlayers,
        bool @protected,
        ILoggerFactory loggerFactory,
        string authFilePath
    )
    {
        _hub = hub;
        _shareBase = shareBase;
        _name = name;
        _port = port;
        _publicEndpoint = publicEndpoint;
        _maxPlayers = maxPlayers;
        _protected = @protected;
        _loggerFactory = loggerFactory;
        _log = loggerFactory.CreateLogger<LobbyRegistrar>();
        _authSession = new LobbyAuthSession(new LobbyAuthClient(_http, _shareBase), _name, _shareBase, authFilePath, _log);
    }

    // ---- ILobbyIdentity ----------------------------------------------------
    public bool IsVerified => _authSession.GameServerId is not null;
    public Guid? GameServerId => _authSession.GameServerId;
    public string? ListingId => _listingId;
    public string? LobbyBase => _shareBase;
    public JoinTokenVerifier? Verifier => _verifier;

    public ValueTask<string?> GetAccessTokenAsync(bool forceRefresh, CancellationToken ct) =>
        _authSession.GetAccessTokenAsync(forceRefresh, ct);

    // Builds a registrar from the environment, or returns null when no public name is set
    // (the server stays private). Logs the decision either way.
    public static LobbyRegistrar? FromEnv(ClientHub hub, int listenPort, bool @protected, ILoggerFactory loggerFactory)
    {
        var log = loggerFactory.CreateLogger<LobbyRegistrar>();
        var name = (Environment.GetEnvironmentVariable("SIM_PUBLIC_NAME") ?? "").Trim();
        if (name.Length == 0)
            return null; // private: not published to any lobby
        if (name.Length is < 3 or > 50)
        {
            Log.PublicNameInvalid(log, name.Length);
            return null;
        }

        var lobby = (Environment.GetEnvironmentVariable("PUBLIC_LOBBY") ?? "").Trim();
        if (lobby.Length == 0)
            lobby = DefaultLobby;
        var shareBase = lobby.StartsWith("http") ? lobby.TrimEnd('/') : $"http://{lobby}";
        var endpoint = (Environment.GetEnvironmentVariable("SIM_PUBLIC_ENDPOINT") ?? "").Trim();

        // On a PaaS that fronts us with an HTTPS edge (Railway sets RAILWAY_PUBLIC_DOMAIN), our
        // reachable address is wss://<domain> on 443 — assert it so the lobby probes/advertises that.
        if (endpoint.Length == 0)
        {
            var railway = (Environment.GetEnvironmentVariable("RAILWAY_PUBLIC_DOMAIN") ?? "").Trim();
            if (railway.Length > 0)
                endpoint = $"https://{railway}";
        }

        var port =
            int.TryParse(Environment.GetEnvironmentVariable("SIM_PUBLIC_PORT"), out var pp) && pp is > 0 and <= 65535
                ? pp
                : listenPort;

        var maxPlayers = int.TryParse(Environment.GetEnvironmentVariable("SIM_MAX_PLAYERS"), out var mp) && mp > 0 ? mp : 32;

        var authFilePath = LobbyCredentialStore.ResolveDefaultPath();

        Log.LobbyPublishing(log, name, shareBase, port, maxPlayers);
        return new LobbyRegistrar(
            hub,
            shareBase,
            name,
            port,
            endpoint.Length == 0 ? null : endpoint,
            maxPlayers,
            @protected,
            loggerFactory,
            authFilePath
        );
    }

    public void Start(CancellationToken ct) => _ = Task.Run(() => RunAsync(ct), ct);

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            if (!await AuthenticateOrStayUnlisted(ct))
                return; // access_denied (stay unlisted forever) or shutting down mid-approval

            while (!ct.IsCancellationRequested)
            {
                if (!await RegisterAndListen(ct))
                {
                    if (_needsReauth)
                    {
                        _needsReauth = false;
                        if (!await AuthenticateOrStayUnlisted(ct))
                            return;
                        continue;
                    }

                    // Registration failed (lobby unreachable?); wait before retrying. A deliberate
                    // refusal waits far longer — it will still pick itself up when a ban is lifted.
                    if (!await SleepAsync(_refused ? RefusedRetry : Jitter(RegisterRetry), ct))
                        break;
                    continue;
                }

                // Self-heal the first-boot race: if we asserted a public endpoint but the lobby
                // couldn't reach it yet (PaaS domain propagation), re-register after the retry
                // interval to re-probe. Open the WS during this window so offers can still flow.
                bool retrying = _publicEndpoint is not null && !_gotDirect && _directRetries < MaxDirectRetries;
                if (retrying)
                {
                    _directRetries++;
                    Log.EndpointNotReachable(_log, _directRetries, MaxDirectRetries);
                    using var retryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    retryCts.CancelAfter(DirectRetryEvery);
                    await RunWsAsync(_sessionId!, retryCts.Token); // opens WS for the retry window
                    if (ct.IsCancellationRequested)
                        break;
                    await Deregister();
                    continue;
                }

                // Normal: hold the listing, resuming its WS through drops, until the lobby no longer
                // knows it (or stays unreachable) — only then register afresh.
                await HoldListingAsync(_sessionId!, ct);
                if (ct.IsCancellationRequested)
                    break;
                await Deregister();
            }
        }
        catch (OperationCanceledException)
        { /* shutting down */
        }
        finally
        {
            await Deregister();
        }
    }

    // Runs the boot/re-auth state machine. True once verified; false means "give up for this
    // process lifetime" (access_denied) or "we're shutting down" — RunAsync returns either way.
    private async Task<bool> AuthenticateOrStayUnlisted(CancellationToken ct)
    {
        var result = await _authSession.AuthenticateAsync(ct);
        return result == LobbyAuthSession.BootResult.Approved;
    }

    private async Task<bool> RegisterAndListen(CancellationToken ct)
    {
        var accessToken = await GetAccessTokenAsync(forceRefresh: false, ct);
        if (accessToken is null)
        {
            // Shouldn't normally happen right after a successful auth, but the refresh token
            // could be revoked between boot and now — surface it as a re-auth need.
            _needsReauth = true;
            return false;
        }

        try
        {
            using var resp = await PostRegisterAsync(accessToken, ct);
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                var refreshed = await GetAccessTokenAsync(forceRefresh: true, ct);
                if (refreshed is null)
                {
                    Log.LobbyAuthReauthRequired(_log, "401 on register and the refresh failed");
                    _needsReauth = true;
                    return false;
                }
                using var retryResp = await PostRegisterAsync(refreshed, ct);
                return await HandleRegisterResponseAsync(retryResp, ct);
            }
            return await HandleRegisterResponseAsync(resp, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            Log.LobbyRegisterError(_log, e.Message);
            return false;
        }
    }

    Task<HttpResponseMessage> PostRegisterAsync(string accessToken, CancellationToken ct)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"{_shareBase}/servers")
        {
            Content = JsonContent.Create(
                new RegisterRequestDto(
                    _name,
                    _port,
                    _publicEndpoint,
                    _hub.PlayerCount,
                    _maxPlayers,
                    _hub.GameState,
                    (int)Protocol.Version,
                    LobbyStatus.BuildRoster(_hub.RosterSnapshot()),
                    _protected,
                    _hub.AdvertisedGame()
                ),
                LobbyHttpJson.Default.RegisterRequestDto
            ),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return _http.SendAsync(req, ct);
    }

    private async Task<bool> HandleRegisterResponseAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if (!resp.IsSuccessStatusCode)
        {
            // A 403 is the lobby refusing this server on purpose (banned server, banned operator, no
            // operator) rather than a transient failure, and refreshing the token cannot help. Log
            // the reason it gave and slow the retry right down, instead of re-registering every 5 s
            // for the life of the process.
            _refused = resp.StatusCode == HttpStatusCode.Forbidden;
            if (_refused)
            {
                var body = await resp.Content.ReadAsStringAsync(ct);
                Log.LobbyRegisterRefused(_log, Summarise(body));
            }
            else
            {
                Log.LobbyRegisterFailed(_log, (int)resp.StatusCode);
            }
            return false;
        }
        _refused = false;

        var resultDto = await resp.Content.ReadFromJsonAsync(LobbyHttpJson.Default.RegisterResponseDto, ct);
        var entry = resultDto?.Server;
        if (entry is null || string.IsNullOrEmpty(entry.SessionId) || string.IsNullOrEmpty(resultDto!.Secret))
        {
            Log.LobbyRegisterNoSession(_log);
            return false;
        }

        _sessionId = entry.SessionId;
        _secret = resultDto.Secret; // echoed on WS auth + graceful DELETE to prove ownership
        _listingId = entry.SessionId; // ILobbyIdentity.ListingId — the join token `aud` (WP2.2)
        _gotDirect = !string.IsNullOrEmpty(entry.PublicEndpoint);

        await RefreshVerifierAsync(ct);

        if (!_gotDirect)
        {
            // NAT mode: create the offer channel and start WebRtcListener once — both are
            // reused across re-registrations so the listener never needs to restart.
            if (_offerChannel is null)
            {
                _offerChannel = Channel.CreateUnbounded<PendingOfferDto>(
                    new UnboundedChannelOptions { SingleReader = true }
                );
                var ice = ToIceServers(entry.IceServers);
                _listenerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                new WebRtcListener(
                    _hub,
                    _shareBase,
                    _offerChannel.Reader,
                    ice,
                    _loggerFactory.CreateLogger<WebRtcListener>()
                ).Start(_listenerCts.Token);
                Log.LobbyRegisteredWebRtc(_log, _sessionId, ice.Count);
            }
            else
            {
                Log.LobbyReRegisteredWebRtc(_log, _sessionId);
            }
        }
        else
        {
            Log.LobbyRegisteredDirect(_log, _sessionId, entry.PublicEndpoint!);
        }
        return true;
    }

    // JWKS fetch for offline join-token verification (WP2.2). Built once (issuer = the lobby base
    // we dial, which must equal the lobby's own LOBBY_PUBLIC_URL) and re-fetched after every
    // successful registration so a key rotation is picked up promptly; a failure here just means
    // the first join after a rotation retries the fetch on an unknown `kid` (JoinTokenVerifier
    // already does that internally), so it's logged rather than treated as a registration failure.
    private async Task RefreshVerifierAsync(CancellationToken ct)
    {
        _verifier ??= new JoinTokenVerifier(
            _shareBase,
            JoinTokenVerifier.HttpJwksFetcher(_http, _shareBase),
            log: _loggerFactory.CreateLogger<JoinTokenVerifier>()
        );
        try
        {
            await _verifier.RefreshAsync(ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            Log.LobbyVerifierRefreshFailed(_log, e.Message);
        }
    }

    // Holds the listing's control channel: runs the WS, and on a drop resumes the SAME session
    // (the lobby keeps a dropped listing for a grace, public-lobby "server resume grace"), so a
    // network blip costs no token refresh, no new listing id (join tokens are minted for it) and
    // no churn in the server browser. Returns — so the caller registers afresh — once the lobby
    // no longer knows the session (it restarted, or the grace ran out) or stays unreachable for
    // every resume attempt.
    private async Task HoldListingAsync(string sessionId, CancellationToken ct)
    {
        int failures = 0;
        while (!ct.IsCancellationRequested)
        {
            var ended = await RunWsAsync(sessionId, ct);
            OnLinkLost?.Invoke();
            if (ct.IsCancellationRequested)
                return;
            switch (ended.Kind)
            {
                case WsEnd.Rejected:
                    Log.WsResumeRejected(_log, sessionId, ended.Reason);
                    return;
                case WsEnd.Dropped:
                    Log.WsDropped(_log, Describe(ended.Lifetime), ended.Reason, sessionId);
                    // A link that drops straight after connecting counts against the resume budget,
                    // so a flapping path still ends in a fresh registration instead of a spin.
                    failures = ended.Lifetime >= StableLink ? 0 : failures + 1;
                    break;
                default:
                    Log.WsError(_log, ended.Reason);
                    failures++;
                    break;
            }
            if (failures >= ResumeBackoff.Length)
            {
                Log.WsResumeGaveUp(_log, sessionId, failures, ended.Reason);
                return;
            }
            if (!await SleepAsync(Jitter(ResumeBackoff[failures]), ct))
                return;
        }
    }

    enum WsEnd
    {
        Rejected, // the lobby refused the session (unknown, or its grace ran out): register afresh
        Failed, // never got as far as "ok": connect / handshake error or timeout
        Dropped, // was connected, then the link ended
    }

    readonly record struct WsEnded(WsEnd Kind, string Reason, TimeSpan Lifetime);

    // Opens a WS to the lobby, authenticates, then runs send/receive loops concurrently until the
    // socket drops or ct fires. Says how and why it ended (never throws, bar ct).
    private async Task<WsEnded> RunWsAsync(string sessionId, CancellationToken ct)
    {
        try
        {
            using var ws = new ClientWebSocket();
            // Protocol-level ping/pong with a deadline: a path that died silently (a NAT or proxy
            // forgetting the flow) is noticed in under a minute, not after TCP's ~15 min of retries.
            ws.Options.KeepAliveInterval = WsKeepAliveInterval;
            ws.Options.KeepAliveTimeout = WsKeepAliveTimeout;

            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                handshake.CancelAfter(WsHandshakeTimeout);
                try
                {
                    await ws.ConnectAsync(ToWsUri(_shareBase), handshake.Token);

                    // Auth handshake — carries the per-session secret so the lobby can verify ownership.
                    var authBytes = JsonSerializer.SerializeToUtf8Bytes(
                        new WsAuthMsg("auth", sessionId, _secret),
                        LobbyWsJson.Default.WsAuthMsg
                    );
                    await ws.SendAsync(new ArraySegment<byte>(authBytes), WebSocketMessageType.Text, true, handshake.Token);

                    var buf = new byte[512];
                    var r = await ws.ReceiveAsync(buf, handshake.Token);
                    if (r.MessageType == WebSocketMessageType.Close)
                        return new(WsEnd.Rejected, CloseReason(ws, "lobby closed the socket"), TimeSpan.Zero);
                    var reply = JsonSerializer.Deserialize(buf.AsSpan(0, r.Count), LobbyWsJson.Default.WsReplyDto);
                    if (reply?.Type != "ok")
                    {
                        Log.WsAuthRejected(_log, reply?.Message);
                        return new(WsEnd.Rejected, reply?.Message ?? "no ok", TimeSpan.Zero);
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return new(WsEnd.Failed, $"no answer within {WsHandshakeTimeout.TotalSeconds:0} s", TimeSpan.Zero);
                }
            }
            Log.WsConnected(_log, sessionId);
            var connectedAt = Stopwatch.GetTimestamp();

            using var pair = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var sendTask = WsSendLoop(ws, pair.Token);
            var recvTask = WsRecvLoop(ws, pair.Token);
            var first = await Task.WhenAny(sendTask, recvTask);
            pair.Cancel();
            await Task.WhenAll(sendTask, recvTask);
            var reason = await first ?? await recvTask ?? await sendTask ?? "closed";
            return new(WsEnd.Dropped, reason, Stopwatch.GetElapsedTime(connectedAt));
        }
        catch (OperationCanceledException)
        {
            return new(WsEnd.Failed, "cancelled", TimeSpan.Zero); // ct fired: shutdown or retry interval
        }
        catch (Exception e)
        {
            return new(WsEnd.Failed, Describe(e), TimeSpan.Zero);
        }
    }

    // Sends state updates when values change, plus a periodic ping to keep LastSeen fresh. Returns
    // why it stopped, or null when it was cancelled (the other loop ended first, or shutdown).
    // The roster an idle server advertises; shared and never mutated (only serialized).
    static readonly List<LobbyStatus.RosterDto> NoRoster = [];

    private async Task<string?> WsSendLoop(ClientWebSocket ws, CancellationToken ct)
    {
        const int CheckMs = 2_000;
        const int PingAfterTicks = 12; // 12 × 2 s = 24 s, within the 30 s TTL

        int lastPlayers = -1;
        string? lastState = null;
        string? lastRosterSig = null; // null so the first update always carries the roster
        ListingGame? lastGame = null; // ditto, for the map and rules
        int ticks = 0;
        // One timer for the life of the socket: its ticks are allocation-free, where a Task.Delay per
        // wake allocated a Task and a timer every 2 s for as long as the server stayed listed.
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(CheckMs));

        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                int players = _hub.PlayerCount;
                string state = _hub.GameState;
                // Idle (nobody in the lobby) is most of a hosted server's life: skip the snapshot, the
                // LINQ sort and the signature string, which are exactly an empty roster and "".
                List<LobbyStatus.RosterDto> roster;
                string rosterSig;
                if (_hub.RosterEmpty)
                {
                    roster = NoRoster;
                    rosterSig = "";
                }
                else
                {
                    roster = LobbyStatus.BuildRoster(_hub.RosterSnapshot());
                    rosterSig = LobbyStatus.RosterSignature(roster);
                }

                var game = _hub.AdvertisedGame();
                bool newGame = !ReferenceEquals(game, lastGame);

                if (players != lastPlayers || state != lastState || rosterSig != lastRosterSig || newGame)
                {
                    var payload = JsonSerializer.SerializeToUtf8Bytes(
                        new WsUpdateMsg("update", players, _maxPlayers, state, roster, newGame ? game : null),
                        LobbyWsJson.Default.WsUpdateMsg
                    );
                    await ws.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, true, ct);
                    lastPlayers = players;
                    lastState = state;
                    lastRosterSig = rosterSig;
                    lastGame = game;
                    ticks = 0;
                }
                else if (++ticks >= PingAfterTicks)
                {
                    var ping = JsonSerializer.SerializeToUtf8Bytes(new WsPingMsg("ping"), LobbyWsJson.Default.WsPingMsg);
                    await ws.SendAsync(new ArraySegment<byte>(ping), WebSocketMessageType.Text, true, ct);
                    ticks = 0;
                }

                await timer.WaitForNextTickAsync(ct);
            }
            return ct.IsCancellationRequested ? null : $"socket {ws.State}";
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception e)
        {
            return $"send failed: {Describe(e)}";
        }
    }

    // Raised (on the registrar's task) when the lobby says which game release is the latest - right
    // after every (re)connect, and again whenever that rises. The lobby is the one watcher of the release
    // feed; for this server the advert is only a doorbell (server/Update/ServerUpdateCoordinator.cs).
    // A lobby redeploy drops every socket and usually ships WITH a release, so "we just reconnected" is
    // exactly the moment there may be an update.
    public Action<string>? OnReleaseAdvertised { get; set; }

    // Raised whenever the control channel ends (dropped, refused, never connected): adverts heard on it
    // no longer mean the lobby is watching the release feed for this server.
    public Action? OnLinkLost { get; set; }

    // Receives messages from the lobby: WebRTC offer pushes and Release Adverts. Unknown types are
    // ignored, so a newer lobby can grow the channel without breaking this server. Returns why it
    // stopped, or null when it was cancelled.
    private async Task<string?> WsRecvLoop(ClientWebSocket ws, CancellationToken ct)
    {
        var buf = new byte[64 * 1024]; // SDP offers can be large
        try
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var result = await ws.ReceiveAsync(buf, ct);
                if (result.MessageType == WebSocketMessageType.Close)
                    return CloseReason(ws, "lobby closed the socket");

                var msg = JsonSerializer.Deserialize(buf.AsSpan(0, result.Count), LobbyWsJson.Default.WsOfferMsg);
                if (msg?.Type == "offer" && _offerChannel is not null)
                    _offerChannel.Writer.TryWrite(new PendingOfferDto(msg.Ticket!, msg.SdpOffer!));
                else if (msg?.Type == "release" && msg.Version is { Length: > 0 } version)
                    OnReleaseAdvertised?.Invoke(version);
            }
            return ct.IsCancellationRequested ? null : $"socket {ws.State}";
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception e)
        {
            return $"receive failed: {Describe(e)}";
        }
    }

    static string CloseReason(WebSocket ws, string who) =>
        ws.CloseStatus is { } status
            ? $"{who}: {status}{(string.IsNullOrEmpty(ws.CloseStatusDescription) ? "" : $" '{ws.CloseStatusDescription}'")}"
            : who;

    // The exception chain in one line: a WebSocketException's own message is often generic, the
    // socket error underneath ("Connection reset by peer", "keep-alive timeout") is the useful part.
    static string Describe(Exception e)
    {
        var text = e is WebSocketException we ? $"{we.WebSocketErrorCode}: {e.Message}" : $"{e.GetType().Name}: {e.Message}";
        return e.InnerException is { } inner ? $"{text} <- {inner.Message}" : text;
    }

    static string Describe(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}h{t.Minutes:00}m"
        : t.TotalMinutes >= 1 ? $"{t.Minutes}m{t.Seconds:00}s"
        : $"{t.TotalSeconds:0.0}s";

    // Scales a delay into [50 %, 100 %] so servers that lost the lobby together don't retry in lockstep.
    static TimeSpan Jitter(TimeSpan span) => span * (0.5 + Random.Shared.NextDouble() * 0.5);

    static async Task<bool> SleepAsync(TimeSpan span, CancellationToken ct)
    {
        try
        {
            await Task.Delay(span, ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task Deregister()
    {
        _listingId = null; // clears whether or not we actually had a listing to drop
        if (_sessionId is null)
            return;
        var sid = _sessionId;
        var secret = _secret;
        _sessionId = null; // null before the HTTP call to prevent double-deregister
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            // Prove ownership with the per-session secret so a scraped sessionId can't delete us.
            using var req = new HttpRequestMessage(HttpMethod.Delete, $"{_shareBase}/servers/{sid}");
            if (!string.IsNullOrEmpty(secret))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            await _http.SendAsync(req, cts.Token);
            Log.LobbyDeregistered(_log, sid);
        }
        catch
        { /* best effort on shutdown */
        }
    }

    private static List<RTCIceServer> ToIceServers(IReadOnlyList<IceServerDto>? dtos)
    {
        var list = new List<RTCIceServer>();
        if (dtos is null)
            return list;
        foreach (var d in dtos)
        {
            if (d.Urls is null || d.Urls.Length == 0)
                continue;
            list.Add(
                new RTCIceServer
                {
                    urls = string.Join(',', d.Urls),
                    username = d.Username,
                    credential = d.Credential,
                }
            );
        }
        return list;
    }

    static Uri ToWsUri(string httpBase)
    {
        var url = httpBase.TrimEnd('/');
        if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            url = "wss://" + url[8..];
        else if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            url = "ws://" + url[7..];
        else
            url = "ws://" + url;
        return new Uri(url + "/servers/ws");
    }

    // The JSON shapes of /servers and /servers/ws live in ServerJson.cs, next to the source-generated
    // contexts that (de)serialize them.
}
