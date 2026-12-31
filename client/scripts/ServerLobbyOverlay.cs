using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Lobby;
using StellarAllegiance.Ui;
// Godot ships its own HttpClient; the lobby uses the BCL one.
using HttpClient = System.Net.Http.HttpClient;

// Find a match: the first screen a player sees when the client is launched WITHOUT --host. This class
// owns what is behind it (the public lobby's live list over SSE, the pings, sign-in, update notices and
// the joining); MatchBrowser draws the games.
//
// Joining goes through Join (or the direct-connect dialog for a typed address). Either hands off to
// ConnectionManager, which opens the single native connection: public-lobby servers join over WebRTC
// (NAT-friendly, keyed by SessionId) unless they advertise a probed PublicEndpoint for a direct
// WebSocket join.
public partial class ServerLobbyOverlay : Control
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private static readonly TimeSpan PingEvery = TimeSpan.FromSeconds(15);

    // Wire DTOs mirroring public-lobby/Contracts.cs (additive fields are nullable so servers
    // that predate them keep rendering with graceful fallbacks).
    // PlayerId: the lobby Player behind a pilot who joined with a verified join token (null =
    // anonymous join on an Unverified listing).
    private sealed record RosterDto(string Name, int Team, bool Ready, bool Flying, Guid? PlayerId = null);

    // Verified: the listing's game server authenticated with the lobby (CONTEXT.md "Verified") —
    // joining it needs a join token and its results count; OperatorName replaces the old free-text
    // "hosted by" (it is the operator's lobby display name).
    private sealed record ServerDto(
        string SessionId,
        string Name,
        string? PublicEndpoint,
        int Players,
        int MaxPlayers,
        string? State,
        List<RosterDto>? Roster,
        bool Protected = false,
        bool Verified = false,
        Guid? GameServerId = null,
        string? OperatorName = null,
        ListingGame? Game = null
    );

    private ConnectionManager _cm = null!;

    // Harness: `--join-listing=<name>` (game flag, before `--`) auto-joins the first listing with
    // that exact name once the live list carries it — the headless path through the join-token
    // flow (plan WP4.3). One shot per launch.
    private readonly string? _autoJoinName = OS.GetCmdlineArgs()
        .Where(a => a.StartsWith("--join-listing=", StringComparison.Ordinal))
        .Select(a => a["--join-listing=".Length..])
        .FirstOrDefault();
    private bool _autoJoinFired;

    // Top bar. Signed in: the pilot's name, which opens the account page. Signed out: a callsign to type,
    // and the way to sign in.
    private Label _online = null!;
    private FlatButton _account = null!;
    private Control _callsign = null!;
    private LineEdit _name = null!;

    // The two screens of the menu, and which one shows.
    private MatchBrowser _browser = null!;
    private PilotsView _pilots = null!;
    private FlatButton _playTab = null!;
    private FlatButton _pilotsTab = null!;
    private bool _onPilots;
    private Control _authGate = null!;

    // "A newer build exists" nudge — hidden until the startup check (UpdateChecker) finds one.
    private RichTextLabel _updateBanner = null!;
    private UpdateChecker.UpdateInfo? _update;

    // The same nudge when the Game Launcher started us: an alert + "Update now", which quits with
    // LauncherContract.UpdateExitCode so the launcher installs the update and brings the player back.
    private HBoxContainer _updateRow = null!;
    private AlertBox _updateAlert = null!;

    // "This install cannot build its collision models" — a standing Danger alert above the list, so a
    // broken build says so BEFORE anyone joins a match with it (CollisionModels; polled by version
    // because the ledger is written from AssetPreloader's worker thread).
    private AlertBox _faultAlert = null!;
    private int _faultVersion = -1;

    // SSE state — managed from StartSse/StopSse; events are queued cross-thread, drained on main thread.
    private CancellationTokenSource? _sseCts;
    private readonly Dictionary<string, ServerDto> _serverMap = [];
    private readonly ConcurrentQueue<(string Event, string Data)> _sseQueue = [];
    private string? _sseError;
    private bool _listed; // the lobby has answered with its list
    private int _unauthorizedStreak;

    // Milliseconds by endpoint, measured while this screen shows (PingProbe).
    private readonly Dictionary<string, int> _pings = [];
    private readonly HashSet<string> _pinging = [];
    private double _sincePing;

    // The chart of each listing's map, kept while the lobby sends the same game: a ping or a new pilot must
    // not lay the chart out again.
    private readonly Dictionary<string, (ListingGame Game, ChartMap? Chart)> _charts = [];

    public void Init(ConnectionManager cm)
    {
        _cm = cm;

        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Stop;
        UiTheme.Apply(this);
        UiFonts.EnsureLoaded();
        AddChild(new MenuSky());

        var margin = new MarginContainer();
        margin.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        margin.AddThemeConstantOverride("margin_top", 24);
        margin.AddThemeConstantOverride("margin_bottom", 26);
        AddChild(margin);
        Resized += FitMargins;
        FitMargins();

        var col = new VBoxContainer();
        col.AddThemeConstantOverride("separation", 14);
        margin.AddChild(col);
        BuildTopBar(col);
        BuildNotices(col);
        col.AddChild(new Control { CustomMinimumSize = new Vector2(0, 6) });

        _browser = new MatchBrowser();
        _browser.Joined += id =>
        {
            if (_serverMap.TryGetValue(id, out var server))
                Join(server);
        };
        _browser.ConnectPressed += OpenDirectConnect;
        col.AddChild(_browser);
        _authGate = BuildAuthGate();
        col.AddChild(_authGate);
        _pilots = new PilotsView { Visible = false };
        _ = new PilotsLink(_pilots, _cm.LobbyBase);
        col.AddChild(_pilots);

        // Keep the header callsign field in sync when the settings dialog changes the saved
        // pilot name (unsubscribed in _ExitTree — UserPrefs.Changed is static).
        UserPrefs.Changed += OnPrefsChanged;

        // Anonymous mode shows a "sign in to find a match" gate instead of the live server list — the
        // list endpoints require a player bearer (plan §1.5); the direct-join control stays usable
        // either way. Re-evaluated whenever AuthSession's state changes (sign-in completes, sign-out,
        // etc.) — unsubscribed in _ExitTree (AuthSession.Instance is a session-lifetime singleton, so
        // this outlives any one overlay instance otherwise).
        if (AuthSession.Instance is { } auth)
            auth.StateChanged += RefreshAuthGate;
        RefreshAuthGate();

        // One-shot, fire-and-forget: ask GitHub whether a newer client release is out.
        _ = CheckUpdateAsync();

        void FitMargins()
        {
            int side = Mathf.RoundToInt(Mathf.Clamp(Size.X * 0.0333f, 20f, 64f));
            margin.AddThemeConstantOverride("margin_left", side);
            margin.AddThemeConstantOverride("margin_right", side);
        }
    }

    public override void _ExitTree()
    {
        UserPrefs.Changed -= OnPrefsChanged;
        if (AuthSession.Instance is { } auth)
            auth.StateChanged -= RefreshAuthGate;
        StopSse();
        base._ExitTree();
    }

    // Refresh the callsign field from prefs — skipped while the player is typing in it (and
    // benign when the change came from our own settings handler: same text, no signal re-fires,
    // since _name has no TextChanged wiring).
    private void OnPrefsChanged()
    {
        if (!_name.HasFocus() && _name.Text != UserPrefs.PilotName)
            _name.Text = UserPrefs.PilotName;
    }

    // The screen's keys, and Esc for the escape menu — only while this is the active screen (browsing, not
    // connecting) and no dialog is open. A key typed into a field never gets here.
    public override void _UnhandledKeyInput(InputEvent @event)
    {
        if (
            @event is not InputEventKey { Pressed: true } key
            || !Visible
            || _cm.State != ConnectionManager.ConnState.AwaitingAddress
            || ModalHost.AnyOpen(this)
        )
            return;

        bool arrow = key.Keycode is Key.Up or Key.Down;
        if (key.Echo && !arrow)
            return;
        if (key.Keycode == Key.Escape && _onPilots)
            ShowPilots(false);
        else if (key.Keycode == Key.Escape)
            EscapeMenu.Open(this, EscapeMenu.Context.Browser);
        else if (key.Keycode is Key.Q or Key.E)
            ShowPilots(key.Keycode == Key.E);
        else if (_onPilots)
        {
            if (!_pilots.HandleKey(key.Keycode))
                return;
        }
        else if (_browser.Visible)
        {
            if (!_browser.HandleKey(key.Keycode))
                return;
        }
        else if (key.Keycode == Key.C)
            OpenDirectConnect();
        else if (key.Keycode is Key.Enter or Key.KpEnter)
            SignInDialog.Open(this);
        else
            return;
        GetViewport().SetInputAsHandled();
    }

    // ---- Layout ------------------------------------------------------------

    private void BuildTopBar(VBoxContainer col)
    {
        var bar = new HBoxContainer { CustomMinimumSize = new Vector2(0, 44) };
        bar.AddThemeConstantOverride("separation", 4);
        col.AddChild(bar);

        bar.AddChild(UiKit.MakeLabel("Stellar Allegiance", UiKit.TextStyle.Name));
        bar.AddChild(new Control { CustomMinimumSize = new Vector2(22, 0) });
        bar.AddChild(new KeyHint("Q"));
        _playTab = AddTab("Play", () => ShowPilots(false));
        _pilotsTab = AddTab("Pilots", () => ShowPilots(true));
        bar.AddChild(new KeyHint("E"));
        _playTab.Selected = true;
        bar.AddChild(new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill });
        _online = UiKit.MakeLabel("", UiKit.TextStyle.Label);
        bar.AddChild(_online);
        bar.AddChild(new Control { CustomMinimumSize = new Vector2(14, 0) });

        _callsign = new HBoxContainer { SizeFlagsVertical = SizeFlags.ShrinkCenter };
        _callsign.AddThemeConstantOverride("separation", 10);
        _callsign.AddChild(UiKit.MakeLabel("Callsign", UiKit.TextStyle.Label));
        _name = new LineEdit
        {
            PlaceholderText = "Your callsign",
            Text = UserPrefs.PilotName,
            MaxLength = UserPrefs.MaxNameLength,
            CustomMinimumSize = new Vector2(180, 40),
        };
        _name.TextSubmitted += _ => _name.ReleaseFocus();
        _callsign.AddChild(_name);
        bar.AddChild(_callsign);

        // The last button's text ends at the edge of the screen's content; its fill hangs over.
        var hang = new MarginContainer { SizeFlagsVertical = SizeFlags.ShrinkCenter };
        hang.AddThemeConstantOverride("margin_right", -14);
        var buttons = new HBoxContainer();
        buttons.AddThemeConstantOverride("separation", 4);
        hang.AddChild(buttons);
        bar.AddChild(hang);

        // Account page (display name, linked logins, sign out).
        _account = AddButton("", () => AccountDialog.Open(this));
        _account.TooltipText = "Your account";
        AddButton("Settings", OpenSettings);

        FlatButton AddTab(string text, Action pressed)
        {
            var tab = UiKit.MakeButton(text, pressed);
            tab.TextSize = DesignTokens.NameSize;
            tab.FocusMode = FocusModeEnum.None;
            tab.SizeFlagsVertical = SizeFlags.ShrinkCenter;
            bar.AddChild(tab);
            return tab;
        }

        FlatButton AddButton(string text, Action pressed)
        {
            var button = UiKit.MakeButton(text, pressed);
            button.FocusMode = FocusModeEnum.None;
            buttons.AddChild(button);
            return button;
        }
    }

    private void ShowPilots(bool on)
    {
        if (on == _onPilots)
            return;
        _onPilots = on;
        _playTab.Selected = !on;
        _pilotsTab.Selected = on;
        RefreshAuthGate();
        if (on)
            _pilots.Open();
    }

    private void BuildNotices(VBoxContainer col)
    {
        // First under the header: a broken install outranks an update nudge (and usually shares its cure).
        _faultAlert = new AlertBox { Visible = false, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        col.AddChild(_faultAlert);

        _updateBanner = new RichTextLabel
        {
            BbcodeEnabled = true,
            FitContent = true,
            ScrollActive = false,
            Visible = false,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        _updateBanner.AddThemeFontSizeOverride("normal_font_size", DesignTokens.DataSize);
        _updateBanner.MetaClicked += meta => OS.ShellOpen(meta.AsString());
        col.AddChild(_updateBanner);

        _updateRow = new HBoxContainer { Visible = false };
        _updateRow.AddThemeConstantOverride("separation", 12);
        _updateAlert = new AlertBox { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _updateRow.AddChild(_updateAlert);
        var updateNow = UiKit.MakeButton(
            "Update now",
            () => _cm.QuitGracefully(LauncherContract.UpdateExitCode),
            ButtonVariant.Primary
        );
        updateNow.CustomMinimumSize = new Vector2(180, 44);
        updateNow.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        updateNow.FocusMode = FocusModeEnum.None;
        _updateRow.AddChild(updateNow);
        col.AddChild(_updateRow);
    }

    // What a signed-out player sees in place of the games.
    private VBoxContainer BuildAuthGate()
    {
        var gate = new VBoxContainer
        {
            Alignment = BoxContainer.AlignmentMode.Center,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter,
        };
        gate.AddThemeConstantOverride("separation", 10);
        Add(UiKit.MakeLabel("Sign in to find a match", UiKit.TextStyle.Display));
        Add(
            UiKit.MakeLabel(
                "The public games are for signed-in pilots. You can still join a server by its address.",
                UiKit.TextStyle.Body,
                DesignTokens.Text2
            )
        );
        gate.AddChild(new Control { CustomMinimumSize = new Vector2(0, 14) });

        var signIn = UiKit.MakeButton("Sign in", () => SignInDialog.Open(this), ButtonVariant.Primary);
        signIn.Keys = "Enter";
        signIn.TextSize = DesignTokens.TitleSize;
        signIn.CustomMinimumSize = new Vector2(260, 60);
        signIn.FocusMode = FocusModeEnum.None;
        signIn.SizeFlagsHorizontal = SizeFlags.ShrinkCenter;
        gate.AddChild(signIn);
        var connect = UiKit.MakeButton("Connect to…", OpenDirectConnect);
        connect.Keys = "C";
        connect.FocusMode = FocusModeEnum.None;
        connect.SizeFlagsHorizontal = SizeFlags.ShrinkCenter;
        gate.AddChild(connect);
        return gate;

        void Add(Label line)
        {
            line.HorizontalAlignment = HorizontalAlignment.Center;
            gate.AddChild(line);
        }
    }

    // Signed out, the list is never fetched (it needs a player bearer — plan §1.5) and the gate stands in its
    // place. Without an AuthSession at all (a bare harness) the list is tried anyway.
    private void RefreshAuthGate()
    {
        var auth = AuthSession.Instance;
        bool signedIn = auth is { IsSignedIn: true };
        bool browse = auth is null || signedIn;
        _authGate.Visible = !browse && !_onPilots;
        _browser.Visible = browse && !_onPilots;
        _pilots.Visible = _onPilots;
        _pilots.Me = signedIn ? auth!.DisplayName : "";
        _online.Visible = browse;
        _account.Visible = signedIn;
        _callsign.Visible = !signedIn;
        if (signedIn)
            _account.Text = auth!.DisplayName;
        else if (!_name.HasFocus())
            _name.Text = UserPrefs.PilotName;

        if (browse)
        {
            if (_sseCts is null)
                StartSse();
            RenderServers();
        }
        else
        {
            StopSse();
        }
    }

    // Sync the typed callsign into prefs first (SetPilotName clamps) so the dialog's pilot page shows
    // what's on screen.
    private void OpenSettings()
    {
        if (AuthSession.Instance is not { IsSignedIn: true })
            UserPrefs.SetPilotName(_name.Text);
        SettingsDialog.Open(this);
    }

    // ---- Every frame ---------------------------------------------------------

    public override void _Process(double delta)
    {
        ShowFaults();

        // Pings only while somebody looks at them: not during a match, or behind the connecting dialog.
        if (!_browser.IsVisibleInTree() || _cm.State != ConnectionManager.ConnState.AwaitingAddress)
            return;
        _sincePing += delta;
        if (_sincePing >= PingEvery.TotalSeconds)
            MeasurePings(onlyNew: false);
    }

    // The startup warm (AssetPreloader) builds every collision model in the background; whatever it
    // could not build lands in the CollisionModels ledger. One int compare per frame; Configure (which
    // rebuilds the box's style) only when the ledger actually moved.
    private void ShowFaults()
    {
        if (_faultVersion == CollisionModels.Version)
            return;
        _faultVersion = CollisionModels.Version;
        string summary = CollisionModels.Summary();
        _faultAlert.Visible = summary.Length > 0;
        if (summary.Length == 0)
            return;
        _faultAlert.Configure(
            "This install is missing collision data",
            $"{summary} Your ship will rubber-band near them: this client cannot predict the collisions the "
                + "server resolves. Update or reinstall the game.",
            StatusPill.Kind.Danger
        );
    }

    // ---- Ping ------------------------------------------------------------------

    private void MeasurePings(bool onlyNew)
    {
        if (!onlyNew)
            _sincePing = 0;
        foreach (var server in _serverMap.Values)
            if (
                server.PublicEndpoint is { Length: > 0 } endpoint
                && !(onlyNew && _pings.ContainsKey(endpoint))
                && _pinging.Add(endpoint)
            )
                _ = MeasureAsync(endpoint);

        async Task MeasureAsync(string endpoint)
        {
            int? ping = await PingProbe.MeasureAsync(endpoint, CancellationToken.None);
            // Back on the main thread; the screen may be gone by now.
            Callable
                .From(() =>
                {
                    if (!IsInstanceValid(this))
                        return;
                    _pinging.Remove(endpoint);
                    if (ping is int known)
                        _pings[endpoint] = known;
                    else
                        _pings.Remove(endpoint);
                    RenderServers();
                })
                .CallDeferred();
        }
    }

    // ---- Update check --------------------------------------------------------

    private async Task CheckUpdateAsync()
    {
        // The launcher already asked the release feed: reuse its answer instead of spending a second
        // GitHub API call on the same question. Only when it does not know (its check failed or never
        // finished) do we fall through and ask for ourselves, exactly as a launcher-less build does.
        if (LauncherHandoff.KnownUpdate is not null)
        {
            if (LauncherHandoff.KnownUpdateVersion is { } known)
            {
                _update = new UpdateChecker.UpdateInfo(
                    known,
                    $"https://github.com/wivuu/stellarallegiance/releases/tag/v{known}"
                );
                CallDeferred(nameof(ShowUpdateBanner));
            }
            return;
        }

        _update = await UpdateChecker.CheckAsync();
        if (_update is not null)
            CallDeferred(nameof(ShowUpdateBanner));
    }

    private void ShowUpdateBanner()
    {
        if (_update is null)
            return;

        // Under the launcher the nudge is an ACTION. This screen is the server browser, so the button can
        // never be pressed mid-match.
        if (LauncherHandoff.UnderLauncher)
        {
            _updateAlert.Configure(
                $"Version {_update.Version} is ready",
                "The launcher will install it and bring you straight back.",
                StatusPill.Kind.Ok
            );
            _updateRow.Visible = true;
            return;
        }

        // No launcher (zip build): notify only, and link to the download — also the one-time migration
        // path from the pre-launcher zips to the installer.
        _updateBanner.Text =
            $"[color=#{DesignTokens.Ok.ToHtml(false)}]Version {_update.Version} is out. "
            + $"[url={_update.Url}]Download it[/url][/color]";
        _updateBanner.Visible = true;
    }

    // ---- SSE subscription --------------------------------------------------

    private void StartSse()
    {
        _sseCts?.Cancel();
        _sseCts?.Dispose();
        _sseCts = new CancellationTokenSource();
        _ = SseLoopAsync(_sseCts.Token);
    }

    private void StopSse()
    {
        _sseCts?.Cancel();
        _sseCts?.Dispose();
        _sseCts = null;
    }

    // Connects to /servers/events and streams SSE events with exponential-backoff reconnect.
    private async Task SseLoopAsync(CancellationToken ct)
    {
        var backoff = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // The list endpoints need a player bearer (plan §1.5). No token = not signed in:
                // stop quietly; RefreshAuthGate restarts us when a session appears.
                var auth = AuthSession.Instance;
                string? bearer = auth is null ? null : await auth.GetAccessTokenAsync();
                if (bearer is null)
                    return;
                using var req = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"{_cm.LobbyBase}/servers/events?protocol={GameNetClient.ProtocolVersion}"
                );
                req.Headers.TryAddWithoutValidation("Accept", "text/event-stream");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);

                using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (resp.StatusCode == HttpStatusCode.Unauthorized)
                {
                    // Revoked / rotated elsewhere: drop the cached access token so the next attempt
                    // refreshes; a second 401 in a row means the session itself is dead.
                    auth!.InvalidateAccessToken();
                    if (++_unauthorizedStreak >= 2)
                    {
                        _unauthorizedStreak = 0;
                        _ = auth.SignOutAsync();
                        return;
                    }
                    throw new HttpRequestException("lobby session rejected (401)");
                }
                _unauthorizedStreak = 0;
                resp.EnsureSuccessStatusCode();

                using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var reader = new StreamReader(stream, Encoding.UTF8);

                _sseError = null;
                backoff = TimeSpan.FromSeconds(1); // successful connect resets backoff

                await ParseSseStreamAsync(reader, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception e)
            {
                // Say so in the list, keep the direct-connect control, and try again.
                Log.Warn($"[ServerLobbyOverlay] lobby SSE error: {e.Message}");
                _sseError = e.Message;
                _sseQueue.Enqueue(("error", ""));
                CallDeferred(nameof(DrainSseQueue));
            }

            try
            {
                await Task.Delay(backoff, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 30));
        }
    }

    // Reads lines from an open SSE stream and dispatches events to the main thread.
    private async Task ParseSseStreamAsync(StreamReader reader, CancellationToken ct)
    {
        string eventName = "";
        var dataLines = new StringBuilder();

        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync();
            if (line is null)
                return; // stream closed

            if (line.StartsWith(':'))
                continue; // SSE comment / keepalive

            if (line.StartsWith("event:"))
                eventName = line["event:".Length..].Trim();
            else if (line.StartsWith("data:"))
                dataLines.Append(line["data:".Length..].Trim());
            else if (line.Length == 0 && dataLines.Length > 0)
            {
                // Blank line = event boundary; dispatch to main thread.
                _sseQueue.Enqueue((eventName, dataLines.ToString()));
                CallDeferred(nameof(DrainSseQueue));
                eventName = "";
                dataLines.Clear();
            }
        }
    }

    // Runs on the Godot main thread (via CallDeferred). Drains the queue and re-renders if changed.
    private void DrainSseQueue()
    {
        bool changed = false;
        while (_sseQueue.TryDequeue(out var item))
        {
            changed |= ApplySseEvent(item.Event, item.Data);
        }
        if (changed)
            RenderServers();
    }

    // Applies one SSE event to _serverMap. Returns true when the list visibly changed.
    private bool ApplySseEvent(string eventName, string data)
    {
        if (eventName == "error")
            return true;
        try
        {
            switch (eventName)
            {
                case "snapshot":
                {
                    var list = JsonSerializer.Deserialize<List<ServerDto>>(data, JsonOpts) ?? new();
                    _serverMap.Clear();
                    _listed = true;
                    foreach (var s in list)
                        _serverMap[s.SessionId] = s;
                    return true;
                }
                case "registered":
                case "updated":
                {
                    var s = JsonSerializer.Deserialize<ServerDto>(data, JsonOpts);
                    if (s is not null)
                    {
                        _serverMap[s.SessionId] = s;
                        return true;
                    }
                    break;
                }
                case "removed":
                {
                    using var doc = JsonDocument.Parse(data);
                    if (doc.RootElement.TryGetProperty("sessionId", out var sid))
                        return _serverMap.Remove(sid.GetString() ?? "");
                    break;
                }
                case "release":
                {
                    // A Release Advert: the lobby (the one watcher of the release feed) says which game
                    // release is the latest - after the snapshot on every (re)connect, and again the
                    // moment a newer one lands. It arrives WHATEVER protocol we filter on, which matters
                    // most for a stale client: an empty list, and now the reason for it. Newer than this
                    // build = the same update row the startup check feeds (UPDATE NOW under the launcher,
                    // which checks its feed afresh on exit code 85; a download link otherwise).
                    using var doc = JsonDocument.Parse(data);
                    if (
                        doc.RootElement.TryGetProperty("version", out var v)
                        && UpdateChecker.FromAdvertised(v.GetString()) is { } advertised
                        && (_update is null || ReleaseVersion.IsNewer(_update.Version, advertised.Version))
                    )
                    {
                        _update = advertised;
                        ShowUpdateBanner(); // already on the main thread (DrainSseQueue)
                    }
                    break;
                }
            }
        }
        catch
        { /* malformed event — skip */
        }
        return false;
    }

    // ---- Render ------------------------------------------------------------

    private void RenderServers()
    {
        int online = _serverMap.Values.Sum(s => s.Players);
        _online.Text = $"{online} {(online == 1 ? "pilot" : "pilots")} online";
        _browser.SetEmptyText(
            _sseError is not null ? $"The lobby at {_cm.LobbyBase} can't be reached. Trying again…"
            : _listed ? "No games are up right now. Host one yourself, or look again later."
            : "Looking for games…"
        );
        foreach (string gone in _charts.Keys.Except(_serverMap.Keys).ToArray())
            _charts.Remove(gone);
        _browser.SetGames(_serverMap.Values.Select(ToGame));
        MeasurePings(onlyNew: true);

        if (
            _autoJoinName is not null
            && !_autoJoinFired
            && _serverMap.Values.FirstOrDefault(x => x.Name == _autoJoinName) is { } target
        )
        {
            _autoJoinFired = true;
            Log.Print($"[ServerLobbyOverlay] --join-listing: joining '{target.Name}' (verified={target.Verified})");
            Callable.From(() => Join(target)).CallDeferred();
        }
    }

    private BrowserGame ToGame(ServerDto s)
    {
        ChartMap? chart = null;
        if (s.Game is { } game)
        {
            chart =
                _charts.TryGetValue(s.SessionId, out var kept) && ReferenceEquals(kept.Game, game)
                    ? kept.Chart
                    : ChartMap.From(game);
            _charts[s.SessionId] = (game, chart);
        }
        return new BrowserGame(
            s.SessionId,
            s.Name,
            s.Players,
            s.MaxPlayers > 0 ? s.MaxPlayers : 32,
            s.State,
            s.Game,
            chart,
            s.PublicEndpoint is { Length: > 0 } endpoint && _pings.TryGetValue(endpoint, out int ping) ? ping : null,
            s.Protected,
            s.Verified,
            s.OperatorName,
            s.Roster?.Select(r => new BrowserPilot(
                    r.Name,
                    r.Team is >= 0 and < Wire.MaxTeams ? r.Team : -1,
                    r.Ready,
                    r.Flying
                ))
                .ToList()
                ?? []
        );
    }

    // ---- Joining -------------------------------------------------------------

    private void Join(ServerDto s)
    {
        CommitName();
        // A password-protected server prompts for the passphrase first; the modal seeds the secret and
        // then dials via the same transport branch below. Open servers dial straight through.
        if (s.Protected)
        {
            PasswordDialog.Open(this, s.Name, pw =>
            {
                _cm.SetJoinSecret(pw);
                JoinWithIdentity(s);
            });
            return;
        }
        JoinWithIdentity(s);
    }

    // Verified listing: fetch a single-use join token (POST /servers/{id}/join) and present it in
    // Hello; the server takes our name from it. Every redial mints another through the provider.
    // Unverified listing: anonymous join under the callsign, no provider, no token.
    private void JoinWithIdentity(ServerDto s)
    {
        if (!s.Verified)
        {
            _cm.JoinTokenProvider = null;
            _cm.SetJoinToken(null);
            Dial(s);
            return;
        }
        var auth = AuthSession.Instance;
        if (auth is null || !auth.IsSignedIn)
        {
            _browser.SetNotice("Sign in to join a verified server.", bad: true);
            SignInDialog.Open(this);
            return;
        }
        string listingId = s.SessionId;
        _cm.JoinTokenProvider = () => RequestJoinTokenAsync(listingId);
        _browser.SetNotice($"Asking to join {s.Name}…");
        _ = JoinVerifiedAsync(s);
    }

    private async Task JoinVerifiedAsync(ServerDto s)
    {
        string? token = null;
        string? error = null;
        try
        {
            token = await RequestJoinTokenAsync(s.SessionId);
            if (token is null)
                error = $"{s.Name} is gone. Pick another game.";
        }
        catch (Exception e)
        {
            error = $"Could not join {s.Name}: {e.Message}";
        }
        Callable
            .From(() =>
            {
                _browser.SetNotice(error ?? "", bad: true);
                if (error is not null)
                    return;
                _cm.SetJoinToken(token);
                Dial(s);
            })
            .CallDeferred();
    }

    // Null = the lobby has no Verified listing with that id any more (404); throws on other errors.
    private async Task<string?> RequestJoinTokenAsync(string listingId)
    {
        var auth = AuthSession.Instance ?? throw new InvalidOperationException("not signed in");
        string bearer = await auth.GetAccessTokenAsync() ?? throw new InvalidOperationException("not signed in");
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_cm.LobbyBase}/servers/{listingId}/join");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var resp = await Http.SendAsync(req);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            return null;
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            auth.InvalidateAccessToken();
            throw new InvalidOperationException("lobby session rejected — sign in again");
        }
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadFromJsonAsync<JoinTokenResponse>(JsonOpts);
        return body?.JoinToken ?? throw new InvalidOperationException("malformed join response");
    }

    // Direct WebSocket to an advertised endpoint, else WebRTC through the lobby. The lobby name is kept
    // for the connecting dialog.
    private void Dial(ServerDto s)
    {
        if (!string.IsNullOrEmpty(s.PublicEndpoint))
            _cm.ConnectTo(s.PublicEndpoint, s.Name);
        else
            _cm.ConnectToLobby(s.SessionId, s.Name);
    }

    private void OpenDirectConnect() => DirectConnectDialog.Open(this, (address, password) =>
        {
            CommitName();
            // The shared-secret password rides the next Hello frame (same slot SIM_SECRET seeds).
            _cm.SetJoinSecret(password);
            _cm.ConnectTo(address);
        });

    private void CommitName()
    {
        // Signed in: the account display name goes out in Hello (a Verified server ignores it and
        // takes the name from the join token; an Unverified one uses it as the callsign). The local
        // callsign pref is left alone so signing out restores it.
        if (AuthSession.Instance is { IsSignedIn: true } auth)
        {
            _cm.SetPilotName(UserPrefs.Clamp(auth.DisplayName));
            return;
        }
        string name = UserPrefs.Clamp(_name.Text);
        UserPrefs.SetPilotName(name);
        _cm.SetPilotName(name);
    }
}
