using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;
using StellarAllegiance.Ui;

// Heads-up display. The Lobby overlay (a child created here) owns the pre/post-match
// UI; ship selection is the ShipLoadout hangar overlay, auto-opened whenever you're in
// an active match without a ship AFTER you've deployed once (first spawn, then respawn
// after docking or death — deploy intent is sticky for the match) and closed once the
// ship exists. While flying the Hud shows a speed + reconcile readout; F4 reopens the
// hangar read-only (LAUNCH gated to "IN FLIGHT").
public partial class Hud : CanvasLayer
{
    private ConnectionManager _cm = null!;
    private WorldRenderer _world = null!;
    private ShipController _ship = null!;
    private GameNetClient _net = null!;
    private DefRegistry _defs = null!;
    private Label _label = null!;
    private Label _credits = null!;
    private Label _warning = null!;

    // Standing alert, top-right: a collision model the SERVER fielded that this client cannot build
    // (CollisionModels.FieldedFaults). Polled by version — the ledger is written from a worker thread.
    private PanelContainer? _faultBacking;
    private AlertBox? _faultAlert;
    private int _faultVersion = -1;
    private Label _fps = null!;
    private int _fpsShown = -1; // FPS value the plain label last rendered (-1 = none, or the stats line owns it)
    private double _statLogAccum; // throttles the [render-stats] log line (see StressRender.ShowStats)
    private bool _measureEnabled; // one-shot: turn on the viewport's GPU/CPU render-time meters
    private Rid _viewportRid;

    // [perf-buckets] reporter state (see PerfBuckets): the last snapshot of the monotonic bucket
    // totals + the frame counter at that snapshot, so a report deltas both against the current
    // values. `_procMsAccum` sums proc_ms EVERY frame so `other`/`sum` compare against a WINDOW-
    // averaged proc — the TimeProcess monitor is an instantaneous last-frame value, while the
    // buckets are window averages, so mixing them would skew `other`. Only touched while Enabled.
    private long[]? _bucketPrev;
    private long[]? _bucketNow;
    private ulong _lastBucketFrames;
    private double _procMsAccum;

    // [predict-stats] windowing (see ReportPredictStats): the own-ship reconcile count + the global
    // live-contact tick count at the previous 2s report, so each report prints in-window deltas.
    // Only touched while InterpStats.Enabled.
    private int _lastReconcileCount;
    private int _lastLocalContacts;
    private int _lastResourceResyncs;

    // Edge-detect the consumable keys so an empty-slot press plays its "no rounds" blip once per
    // press (not every held frame), and a short cooldown so mashing one doesn't machine-gun it. One
    // slot per consumable, in EmptyBlip's call order: missile rack, chaff, mine, probe.
    private readonly bool[] _consumableHeld = new bool[4];
    private bool _fuelLoadingHeld; // rising edge of the fuel-pod auto-load (not a key — a sim event)
    private double _emptyClickCd;

    // Ammo/energy dry-fire + pack-load-start (equipment PR), and the own-ship cloak toggle edge.
    private readonly ResourceCues _resourceCues = new();
    private bool _cloakEngagedHeld;

    // The design-system gallery overlay (F9), instantiated on demand.
    private Control? _showcase;

    // The hangar / ship-loadout overlay (F4 or the HANGAR button), instantiated on demand.
    private ShipLoadout? _hangar;

    // The match scoreboard overlay (F5, and auto-opened post-match). Persistent, not instantiated on
    // demand like the two above — see Scoreboard's header.
    private Scoreboard? _scoreboard;
    private bool _boardDue; // the match ended and its post-match board has not opened yet

    // Previous-frame match phase, so the Active→Ended edge can auto-open the post-match board. The
    // Hud owns that edge because it owns the board; the Lobby comes up underneath at the same edge
    // (WorldRenderer.MatchOver), even if our hull is still a step away from the server's match-end sweep.
    private MatchPhase _prevPhase = MatchPhase.Lobby;

    // The floating chat overlay (created in _Ready). Kept as a field so OpenHangar can raise it
    // above the full-screen hangar, which is added as a later Hud child and would otherwise cover it.
    private Chat? _chat;

    // Deploy intent, raised by the Lobby's LAUNCH. The mandatory ship-select hangar only opens
    // once the pilot asks to deploy — until then the Lobby overlay owns the not-flying screen
    // (even mid-match), so a joiner can pick a team and read the roster first. Sticky through the
    // whole active match (NOT consumed on spawn): once you've committed to the fight, losing your
    // ship — by docking or dying — returns you to the hangar to re-launch, not the team picker.
    // Cleared only when the match ends (back to the post-match lobby). Static so the Lobby overlay
    // can read it (Lobby.cs) and yield the not-flying screen to the hangar once you've deployed —
    // matching the other static UI-state flags (ShipLoadout.Active, Chat.Capturing, ...). Hud is a
    // persistent Main.tscn node, so this has the same session lifetime the instance field had.
    public static bool DeployRequested { get; private set; }

    // Out of bounds: Allegiance looped its boundary alarm for as long as the ship stayed out
    // (outOfBoundsLoopSound), so it re-sounds every BoundsAlarmSec — the clip's length — while the
    // sector warning is up, from the first frame outside. 0 = sound on the next frame out.
    private const double BoundsAlarmSec = 2.2;
    private double _boundsAlarmCd;

    // The match-start horn and the payday chime, edge-detected off the phase and our team's balance.
    private readonly MatchCues _matchCues = new();

    public override void _Ready()
    {
        // Boot straight into the design-system gallery for headless screenshot CI:
        //   godot --path client -- --ui-showcase
        if (System.Array.IndexOf(OS.GetCmdlineUserArgs(), "--ui-showcase") >= 0)
        {
            CallDeferred(nameof(LoadShowcaseScene));
            return;
        }

        _cm = GetNode<ConnectionManager>("../ConnectionManager");
        _world = GetNode<WorldRenderer>("../WorldRenderer");
        _ship = GetNode<ShipController>("../ShipController");
        _net = GetNode<GameNetClient>("../GameNetClient");
        _defs = GetNode<DefRegistry>("../DefRegistry");

        // Full-screen "jump" flash that masks the rock-field swap on an aleph warp (see WarpFlash).
        // Its own high CanvasLayer, driven by the local ship's sector change via WorldRenderer.Warped.
        var warpFlash = new WarpFlash { Name = "WarpFlash" };
        AddChild(warpFlash);
        // A ripcord also bends the view on both sides of the flash.
        var jumpWarp = new JumpWarp { Name = "JumpWarp" };
        AddChild(jumpWarp);
        jumpWarp.Init(_world.Ships.ViewedRipcord);
        _world.Warped += () => // raise + hold on warp
        {
            warpFlash.Play(atOnce: _world.WarpIsRipcord);
            if (_world.WarpIsRipcord)
                jumpWarp.Jump();
        };
        _world.WarpSettled += warpFlash.Release; // clear once the destination sector has loaded
        _world.WarpSettled += jumpWarp.Settle;

        // Enemy target markers (added first so the HUD text/menu draw on top of it).
        var markers = new TargetMarkers { Name = "TargetMarkers" };
        AddChild(markers);
        markers.Init(_world, GetNode<Camera3D>("../Camera3D"), _net, _defs);

        // Prograde velocity marker (direction of travel, not aim). Drawn under the text/menu.
        var velo = new VelocityIndicator { Name = "VelocityIndicator" };
        AddChild(velo);
        velo.Init(_world, GetNode<Camera3D>("../Camera3D"), _defs);

        // HULL + BOOST system ring: concentric arc gauges framing the aim reticle. Added here
        // so the top-left text/menu still draw over it. Reads the HUD subject's hull + boost ramp
        // (the own hull, or the one a crew gunner rides).
        var systemRing = new SystemRing { Name = "SystemRing" };
        AddChild(systemRing);
        systemRing.Init(_world, GetNode<Camera3D>("../Camera3D"), _defs, _net);

        // Always-on sector minimap, bottom-left.
        var minimap = new Minimap { Name = "Minimap" };
        AddChild(minimap);
        minimap.Init(_cm, _world);

        // Tab-target inspector, docked right of the minimap at its height: a zoomed 3D render of the
        // focused ship (turned as it faces our camera) + pilot, class, hull/shield, range/speed/closing.
        var targetPane = new TargetPane { Name = "TargetPane" };
        AddChild(targetPane);
        targetPane.Init(_world, GetNode<Camera3D>("../Camera3D"), _net, _defs);

        // Weapons readout, bottom-right (symmetric to the minimap): the local ship's armament —
        // primary gun cadence + launcher ammo/lock. Added here so the top-left text draws over it.
        var weapons = new WeaponsPanel { Name = "WeaponsPanel" };
        AddChild(weapons);
        weapons.Init(_world, _net, _defs);

        // Crew gunner strip, top-centre: shown only while riding a captain's turret station. The ONE
        // gunner-only piece of chrome — every other readout above is the pilot's, re-pointed at the
        // ridden hull and the seat's gun through HudSubject.
        var gunner = new GunnerStrip { Name = "GunnerStrip" };
        AddChild(gunner);
        gunner.Init(_world, _net, _defs);

        // Telescopic zoom scope (+/−): a circular PiP magnifier that replaces the centre gauges
        // while open. Added after the combat overlays so it draws above them, under the text/menu.
        var zoom = new ZoomView { Name = "ZoomView" };
        AddChild(zoom);
        zoom.Init(_world);

        // Transient first/third-person view-mode readout, flashed on a V toggle or wheel transition.
        var viewMode = new ViewModeIndicator { Name = "ViewModeIndicator" };
        AddChild(viewMode);
        viewMode.Init();

        // Live framerate, pinned to the very top-left corner. Always on (unlike the match-gated
        // readouts below), so it's useful on the menus/lobby too. Mono Data style, muted color.
        _fps = UiKit.MakeLabel("", UiKit.TextStyle.Data, DesignTokens.TextDim);
        _fps.Position = new Vector2(16, 12);
        AddChild(_fps);

        _label = UiKit.MakeLabel("", UiKit.TextStyle.Data);
        _label.Position = new Vector2(16, 38);
        AddChild(_label);

        // Team credits readout (Stage-2 economy), under the flight/controls line. Hidden until a
        // match is live. The Secondary token replaces the old inline gold.
        _credits = UiKit.MakeLabel("", UiKit.TextStyle.Data, DesignTokens.Secondary);
        _credits.Position = new Vector2(16, 64);
        _credits.Visible = false;
        AddChild(_credits);

        // Out-of-bounds warning (sector boundary): centered in the upper third, hidden
        // until the local ship strays past its sector radius and starts taking damage.
        _warning = UiKit.MakeLabel("", UiKit.TextStyle.Display, DesignTokens.Danger);
        _warning.Visible = false;
        _warning.HorizontalAlignment = HorizontalAlignment.Center;
        _warning.AnchorRight = 1f;
        _warning.OffsetTop = 90f;
        AddChild(_warning);

        // Collision-fault alert, top-right (the one free corner in flight): a standing AlertBox, Danger
        // tone, for as long as something in THIS match has no collision model. The ship rubber-bands
        // near such a body, and without this the only explanation is a line in a log file — which is
        // how a packaging defect came to be reported as server lag. Existing parts only; never clickable.
        // The AlertBox's own fill is a 10% wash, fine on a menu and unreadable over a sunlit sky — so it
        // sits on a PanelSolid backing (the token for "must stay readable over the live 3D scene").
        _faultBacking = new PanelContainer { Visible = false, MouseFilter = Control.MouseFilterEnum.Ignore };
        var backing = new StyleBoxFlat { BgColor = DesignTokens.PanelSolid, AntiAliasing = false };
        backing.SetCornerRadiusAll(0);
        _faultBacking.AddThemeStyleboxOverride("panel", backing);
        _faultBacking.SetAnchorsPreset(Control.LayoutPreset.TopRight);
        _faultBacking.GrowHorizontal = Control.GrowDirection.Begin;
        _faultBacking.OffsetLeft = -(FaultAlertWidth + 16f);
        _faultBacking.OffsetRight = -16f;
        _faultBacking.OffsetTop = 12f;
        _faultBacking.CustomMinimumSize = new Vector2(FaultAlertWidth, 0);
        _faultAlert = new AlertBox { MouseFilter = Control.MouseFilterEnum.Ignore };
        _faultBacking.AddChild(_faultAlert);
        AddChild(_faultBacking);

        // Lobby / pre-match / post-match overlay. Owns the team picker, ready-up, and
        // end screen. Only shows once actually connected (see Lobby._Process).
        var lobby = new Lobby { Name = "Lobby" };
        AddChild(lobby);
        lobby.Init(_cm, _world);

        // Chat overlay (added after the lobby so its log/input draw above the lobby
        // backdrop). Owns Enter-to-type, the team/all channel, and dev commands.
        _chat = new Chat { Name = "Chat" };
        AddChild(_chat);
        _chat.Init(_cm, _world);

        // Connecting modal on its own high CanvasLayer so it draws above the server
        // browser (ServerInputLayer, layer 100) — the browser stays visible underneath
        // while a join is in flight, and mid-game reconnects overlay the world.
        var connLayer = new CanvasLayer { Name = "ConnectLayer", Layer = 150 };
        AddChild(connLayer);
        var conn = new ConnectLinkModal { Name = "ConnectLinkModal" };
        connLayer.AddChild(conn);
        conn.Init(_cm, _ship);

        // Match scoreboard (F5 live / auto-opened post-match). Added LAST so it draws above the Lobby
        // and Chat, but still under the ConnectLayer (150) and ModalHost (200) canvas layers. It's
        // persistent and visibility-toggled, so its sort column and team filter survive a toggle.
        _scoreboard = new Scoreboard { Name = "Scoreboard" };
        AddChild(_scoreboard);
        _scoreboard.Init(_world, _net, _defs, _cm);

        CaptureLiveUiIfRequested();
    }

    private void LoadShowcaseScene() => GetTree().ChangeSceneToFile("res://scenes/UiShowcase.tscn");

    // `--ui-shot=<path>` (without --ui-showcase) screenshots the live game UI after a short
    // settle and quits — used to verify the migrated screens render with the design system.
    // `--ui-open=scoreboard-live|scoreboard-post|target|target-base|target-rock|target-he3|settings` raises that
    // overlay just before the shot, the way the showcase's own --ui-open does for its modals: overlays
    // behind a hotkey can't otherwise be captured, and the scoreboard's two modes are the ones with no
    // other way in. The target-* forms Tab-focus the nearest ship / base / rock / He3 rock for the pane.
    // `--ui-open=settings` opens the settings dialog; with SA_DISPLAY_PREFS=1 the shot runs at the saved
    // UI scale (harness runs otherwise skip the display prefs — UserPrefs.ApplyDisplayPrefs).
    // `--ui-quit=graceful` leaves the way a PLAYER does — ConnectionManager.QuitGracefully (MsgBye, the
    // drain, then the quit) instead of the bare Quit() below. That is the only unattended way to run the
    // real exit path while connected, which is where the exit bugs have lived.
    private void CaptureLiveUiIfRequested()
    {
        string? outPath = null;
        string? openOverlay = null;
        bool gracefulQuit = false;
        double delay = 2.0; // default settle; --ui-shot-delay=<sec> waits longer (e.g. for an autofly spawn)
        foreach (string a in OS.GetCmdlineUserArgs())
        {
            if (a.StartsWith("--ui-shot="))
                outPath = a["--ui-shot=".Length..];
            else if (a.StartsWith("--ui-open="))
                openOverlay = a["--ui-open=".Length..];
            else if (a == "--ui-quit=graceful")
                gracefulQuit = true;
            else if (a.StartsWith("--ui-shot-delay="))
                double.TryParse(
                    a["--ui-shot-delay=".Length..],
                    System.Globalization.CultureInfo.InvariantCulture,
                    out delay
                );
        }
        if (outPath == null)
            return;
        var t = GetTree().CreateTimer(delay);
        t.Timeout += () =>
        {
            if (openOverlay == "scoreboard-live")
                _scoreboard?.Open(Scoreboard.Mode.Live);
            else if (openOverlay == "scoreboard-post")
                _scoreboard?.Open(Scoreboard.Mode.PostMatch);
            else if (openOverlay == "target")
                FocusNearestShipForShot();
            else if (openOverlay == "target-base")
                FocusNearestBaseForShot();
            else if (openOverlay is "target-rock" or "target-he3")
                FocusNearestRockForShot(he3Only: openOverlay == "target-he3");
            else if (openOverlay == "settings")
                SettingsDialog.Open(this); // over the live screen — with SA_DISPLAY_PREFS=1, at the saved UI scale
            // One more frame so the overlay lays out before the grab.
            var shot = GetTree().CreateTimer(0.2);
            shot.Timeout += () =>
            {
                GetViewport().GetTexture().GetImage().SavePng(outPath);
                GD.Print("UI_SHOT_SAVED:" + ProjectSettings.GlobalizePath(outPath));
                if (gracefulQuit)
                    _cm.QuitGracefully();
                else
                    GetTree().Quit();
            };
        };
    }

    // `--ui-open=target`: Tab-focus the nearest ship (an enemy if any is streamed, else a teammate) so
    // the TargetPane opens for the capture — the Tab cycle is a held-key input the harness can't press.
    private void FocusNearestShipForShot()
    {
        if (HudSubject.Resolve(_world, _defs) is not { } me)
            return;
        // EnemyShips()/FriendlyShips() share one scratch list — read each fully before the next call.
        RemoteShip? best = Nearest(_world.Ships.EnemyShips(), me.Origin) ?? Nearest(_world.Ships.FriendlyShips(), me.Origin);
        if (best != null)
            TargetMarkers.SetFocus(best.ShipId);

        static RemoteShip? Nearest(System.Collections.Generic.List<RemoteShip> ships, Vector3 from)
        {
            RemoteShip? pick = null;
            float bestD2 = float.MaxValue;
            foreach (var s in ships)
            {
                float d2 = s.GlobalPosition.DistanceSquaredTo(from);
                if (!s.IsPod && d2 < bestD2)
                {
                    pick = s;
                    bestD2 = d2;
                }
            }
            return pick;
        }
    }

    // `--ui-open=target-base`: Tab-focus the nearest visible base (any team — at spawn that is usually
    // our own garrison, which shows the friendly DOCK row).
    private void FocusNearestBaseForShot()
    {
        if (HudSubject.Resolve(_world, _defs) is not { } me)
            return;
        ulong best = 0;
        float bestD2 = float.MaxValue;
        foreach (var (id, pos, _) in _world.Bases.AllVisible())
        {
            float d2 = pos.DistanceSquaredTo(me.Origin);
            if (d2 < bestD2)
            {
                best = id;
                bestD2 = d2;
            }
        }
        if (best != 0)
            TargetMarkers.SetFocus(GameContent.BaseLockId(best));
    }

    // `--ui-open=target-rock|target-he3`: Tab-focus the nearest in-view asteroid (only He3 ones for the
    // ore-bar variant).
    private void FocusNearestRockForShot(bool he3Only)
    {
        if (HudSubject.Resolve(_world, _defs) is not { } me)
            return;
        ulong best = 0;
        float bestD2 = float.MaxValue;
        foreach (var (id, node) in _world.Asteroids.InView())
        {
            if (he3Only && _world.Asteroids.GetAsteroid(id)?.RockClass != (byte)RockClass.Helium3)
                continue;
            float d2 = node.GlobalPosition.DistanceSquaredTo(me.Origin);
            if (d2 < bestD2)
            {
                best = id;
                bestD2 = d2;
            }
        }
        if (best != 0)
            TargetMarkers.SetFocus(GameContent.AsteroidFocusId(best));
    }

    // F9 toggles the design-system gallery as a live overlay, for eyeballing the shared
    // components against the real screens. The showcase self-themes, so it can hang
    // straight off this CanvasLayer.
    public override void _ShortcutInput(InputEvent @event)
    {
        if (@event is InputEventKey { Pressed: true, Echo: false, Keycode: Key.F9 })
        {
            if (_showcase != null && IsInstanceValid(_showcase))
            {
                _showcase.QueueFree();
                _showcase = null;
            }
            else
            {
                _showcase = new UiShowcase();
                AddChild(_showcase);
            }
            GetViewport().SetInputAsHandled();
        }

        // F4 toggles the hangar / loadout screen (same lifecycle as the showcase). Guarded
        // on _defs: in --ui-showcase boot the game nodes were never resolved.
        if (@event is InputEventKey { Pressed: true, Echo: false, Keycode: Key.F4 } && _defs != null)
        {
            ToggleHangar();
            GetViewport().SetInputAsHandled();
        }

        // F5 toggles the match scoreboard: the read-only live board while a match is running, the
        // result screen otherwise — so F5 back in the LOBBY reopens the finished match's board (the
        // ledger persists until the next StartMatch). Before the first match there's nothing to show,
        // so it stays inert. Guarded on the same overlays as F4, plus the hangar (it owns the screen).
        if (
            @event is InputEventKey { Pressed: true, Echo: false, Keycode: Key.F5 }
            && _defs != null
            && _scoreboard != null
            && !Chat.Capturing
            && !EscapeMenu.Active
            && !SettingsDialog.Active
            && !ShipLoadout.Active
        )
        {
            bool live = _world.Phase == MatchPhase.Active;
            if (Scoreboard.PostMatchActive)
                _scoreboard.Close(); // whatever is running by now
            else if (live || _world.MatchStats.Pilots.Count > 0)
                _scoreboard.Toggle(live ? Scoreboard.Mode.Live : Scoreboard.Mode.PostMatch);
            GetViewport().SetInputAsHandled();
        }
    }

    private void ToggleHangar()
    {
        if (_hangar != null && GodotObject.IsInstanceValid(_hangar))
        {
            if (_hangar.OpenedForSpawn)
                return; // the active ship-select can't be F4-dismissed — launch to leave
            CloseHangar();
        }
        else
        {
            OpenHangar(forSpawn: false);
        }
    }

    // Off the screen at once, but destroyed a little later: closing it for a launch falls in the frame that also
    // builds the ship, and its few hundred controls take a quarter of a frame to free.
    private void CloseHangar()
    {
        var hangar = _hangar!;
        _hangar = null;
        RemoveChild(hangar);
        GetTree().CreateTimer(0.5).Timeout += () =>
        {
            if (IsInstanceValid(hangar))
                hangar.QueueFree();
        };
    }

    private void OpenHangar(bool forSpawn)
    {
        _hangar = new ShipLoadout { OpenedForSpawn = forSpawn };
        _hangar.Init(_defs, _ship, _world, _net);
        AddChild(_hangar);
        // The hangar is a later Hud sibling than Chat, so it draws on top by default. Raise the
        // chat overlay back to the front so Enter-to-talk stays visible/usable over the hangar.
        _chat?.MoveToFront();
    }

    // The Lobby's LAUNCH expresses intent to deploy. While a match is Active this promotes the
    // pilot from the lobby overlay into the mandatory ship-select hangar; set pre-match (on ready)
    // it carries that intent through match-start so readying flows straight into the hangar.
    public void RequestDeploy(bool on = true) => DeployRequested = on;

    private const float FaultAlertWidth = 440f;

    // Re-text the collision-fault alert when the ledger moved (a fault in play appeared, or a world
    // rebuild cleared the set). Configure rebuilds the box's style, so never per frame.
    private void RefreshFaultAlert()
    {
        if (_faultAlert is null || _faultBacking is null || _faultVersion == CollisionModels.Version)
            return;
        _faultVersion = CollisionModels.Version;
        var fielded = CollisionModels.FieldedFaults;
        _faultBacking.Visible = fielded.Count > 0;
        if (fielded.Count == 0)
            return;
        string what =
            fielded.Count <= 3 ? string.Join(", ", fielded) : $"{fielded[0]}, {fielded[1]} and {fielded.Count - 2} more";
        _faultAlert.Configure(
            "⚠ COLLISION DATA MISSING",
            $"This install cannot collide with: {what}. Expect rubber-banding nearby — the server still resolves "
                + "the real shape. Update or reinstall the game.",
            StatusPill.Kind.Danger
        );
    }

    // Close enough to dock before the hangar could load, plus some more to let go of it, so that a pilot who circles
    // at the edge doesn't load it over and over.
    private bool NearOwnBase()
    {
        const float Load = 400f;
        const float LetGo = 700f;
        return (_world.Ships.LocalShip ?? _world.Ships.RidingNode) is { } ship
            && _world.Bases.DistanceToOwn(ship.GlobalPosition, _world.LocalSector, _world.LocalTeam ?? _net.MyTeam)
                < (HangarModel.Held ? LetGo : Load);
    }

    public override void _Process(double delta)
    {
        RefreshFaultAlert();

        // Live framerate, always on (top-left corner). Engine.GetFramesPerSecond is a smoothed
        // per-second reading, so this stays legible without extra averaging. Under --render-stats the
        // draw-call / primitive counters ride alongside it — the FPS says frames dropped, these say
        // WHY (draw calls vs geometry), which is what the render stress A/B is measuring.
        ulong draws = 0,
            prims = 0;
        double gpuMs = 0,
            rcpuMs = 0,
            procMs = 0;
        bool showStats = StressRender.ShowStats;
        if (showStats)
        {
            // Enable the viewport's per-frame GPU + render-thread-CPU meters once. These are Godot's
            // own NATIVE (C++) timings — identical in Debug and Release — so they cut cleanly through
            // the "is it the managed build?" confound: gpu_ms high ⇒ GPU-bound; rcpu_ms high ⇒ native
            // draw-submission/cull bound (where fewer draw calls / a MultiMesh would help); proc_ms
            // high ⇒ main-thread _Process (C# + native node work), the only config-sensitive one.
            if (!_measureEnabled)
            {
                _viewportRid = GetViewport().GetViewportRid();
                RenderingServer.ViewportSetMeasureRenderTime(_viewportRid, true);
                _measureEnabled = true;
            }
            draws = RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.TotalDrawCallsInFrame);
            prims = RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.TotalPrimitivesInFrame);
            gpuMs = RenderingServer.ViewportGetMeasuredRenderTimeGpu(_viewportRid);
            rcpuMs = RenderingServer.ViewportGetMeasuredRenderTimeCpu(_viewportRid);
            procMs = Performance.GetMonitor(Performance.Monitor.TimeProcess) * 1000.0;
            _fpsShown = -1; // the plain label must repaint when the stats line turns off
            _fps.Text =
                $"FPS {Engine.GetFramesPerSecond()}  DRAW {draws}  GPU {gpuMs:F1}  RCPU {rcpuMs:F1}  PROC {procMs:F1}ms  fx={StressRender.Fx}";
            // Accumulate proc_ms EVERY frame so the [perf-buckets] report can average it over the same
            // window as the buckets (the monitor above is a per-frame instantaneous value).
            if (PerfBuckets.Enabled)
                _procMsAccum += procMs;
        }
        else
        {
            // The reading only changes about once a second: rebuild the label text when it does.
            int fps = (int)Engine.GetFramesPerSecond();
            if (fps != _fpsShown)
            {
                _fpsShown = fps;
                _fps.Text = $"FPS: {fps}";
            }
        }

        // Per-frame render-hitch tally for the [interp-stats] report (global, not per-tier).
        if (InterpStats.Enabled)
            InterpStats.NoteFrame(delta);

        // The 2s report cadence ticks whenever EITHER measurement family is live; each report line
        // then respects its OWN gate — [render-stats]/[perf-buckets] only under ShowStats/PerfBuckets,
        // [interp-stats]/[predict-stats] only under InterpStats.Enabled.
        if (showStats || InterpStats.Enabled)
        {
            _statLogAccum += delta;
            if (_statLogAccum >= 2.0)
            {
                _statLogAccum = 0.0;
                if (showStats)
                {
                    Log.Print(
                        $"[render-stats] fps={Engine.GetFramesPerSecond()} draws={draws} prims={prims} gpu_ms={gpuMs:F1} rcpu_ms={rcpuMs:F1} proc_ms={procMs:F1} fx={StressRender.Fx}"
                    );
                    ReportPerfBuckets();
                }
                if (InterpStats.Enabled)
                {
                    InterpStats.Report();
                    ReportPredictStats();
                }
            }
        }

        // Time only the non-report remainder into the Hud bucket — the render-stats/report block above
        // (its own RenderingServer queries + logging) isn't part of the per-frame HUD cost we attribute.
        var hudT0 = PerfBuckets.Now();

        var ship = _world.Ships.LocalShip;
        bool flying = ship != null;

        // The Lobby overlay owns the not-flying screen — pre-match, post-match, AND mid-match
        // until the pilot presses LAUNCH — so a joiner can see the teams and pick a side before
        // deploying. The spawn hangar opens only once deploy is requested (Hud.RequestDeploy).
        // MatchOver can latch a beat BEFORE the Ended snapshot (the reliable match-end ShipGone that
        // sweeps our hull away overtakes it): the match is already not live then, or the mandatory
        // spawn hangar would flash open over the post-match board.
        bool inMatch = _world.Phase == MatchPhase.Active && !WorldRenderer.MatchOver;
        // Deploy intent is sticky for the whole match — cleared only when it ends (back to the
        // post-match lobby). It persists across the lobby→active flip (a pre-match ready flows
        // straight into the ship-select at start) AND across losing a ship, so docking or dying
        // reopens the hangar instead of dumping the pilot on the team picker.
        if (_world.Phase == MatchPhase.Ended)
            DeployRequested = false;
        // …but intent is ALSO per-connection. Any state other than a live Connected session — a
        // voluntary LEAVE MATCH (→ address screen), a drop mid auto-reconnect, or a give-up-and-
        // rejoin — re-homes the pilot to the team lobby, where the server reset their lobby
        // membership to NoTeam (a rejoin is a fresh join, not a ship reclaim). Without clearing it,
        // the stale-true flag drops the rejoiner straight into the MANDATORY spawn hangar with no
        // team, where the server silently refuses MsgSpawn ("Pick a team before launching", a chat
        // line the hangar never observes) and the button hangs on "LAUNCHING…" forever. Clearing it
        // here re-homes them to the team picker to re-earn deploy intent. Harmless mid-match (stays
        // Connected while flying/dying) and on a reclaim reconnect (the reclaimed ship makes this
        // moot — you're flying, hangar and lobby both hidden).
        if (_cm.State != ConnectionManager.ConnState.Connected)
            DeployRequested = false;
        // The hangar IS the ship-select screen. While in an active match with no ship and deploy
        // requested (first spawn, respawn after dock/death): open it if it isn't up, and promote a
        // hangar the player had open manually — either way it becomes the mandatory select
        // (LAUNCH to leave). The death-cam guard holds the hangar back for the blast beat (dock has
        // no death-cam, so it opens immediately). Once the ship exists — or the match leaves Active
        // — the spawn hangar closes itself and the lobby overlay takes over.
        // A crew gunner riding the captain's hull is deliberately shipless: the spawn hangar must NOT
        // reclaim the screen while they're out there. The else-branch below then frees the hangar the
        // moment the captain launches, and this same rule re-opens it when the ride ends.
        // …and a hull of ours that is one snapshot away is NOT shipless either. A crew gunner promoted
        // to captain (their captain left) stops riding on the YouAre and only becomes "flying" when that
        // hull's snapshot lands a frame or two later — without this the mandatory spawn hangar would
        // flash open over the cockpit they are being handed. Both branches sit still through the gap:
        // whatever is on screen stays, and nothing new opens.
        bool shipInbound = _world.Ships.AwaitingLocalShip;
        bool hangarUp = _hangar != null && IsInstanceValid(_hangar);
        if (inMatch && !flying && !_world.Ships.Riding && DeployRequested && !_world.Ships.DeathCamActive && !shipInbound)
        {
            if (hangarUp)
                _hangar!.OpenedForSpawn = true;
            else if (_defs.BuildableShips().Count > 0)
                OpenHangar(forSpawn: true);
        }
        else if (hangarUp && _hangar!.OpenedForSpawn && !shipInbound)
        {
            CloseHangar();
        }

        // Out there nobody sees the hangar, and its textures are big. Asked for again on the way in to a base, or the
        // moment the ship is gone, so after a death it loads behind the death cam.
        if ((flying || _world.Ships.Riding || shipInbound) && _hangar == null && !NearOwnBase())
            HangarModel.Unload();
        else
            HangarModel.Load();

        // Match scoreboard lifecycle. The Active→Ended edge auto-opens the post-match board, once the
        // MatchFinale shot of the last garrison is over (F5 skips ahead to the board). The cursor
        // is usually still captured at that moment (the pilot was flying a beat ago, and the server only
        // sweeps the ships out on the step after the win); the board frees it itself. From the same edge
        // the finished match is out of play
        // (WorldRenderer.MatchOver): flight input is gated off and the Lobby comes up under the board,
        // which STAYS up until Esc / BACK TO LOBBY dismisses it — into the lobby, never back into
        // flight. The live board is dismissed whenever it loses its subject (the match stops being live).
        // Any board gives way to the mandatory spawn hangar, which is how a new match takes the screen;
        // one that rolled straight on from the last (WorldRenderer.RolledOver) opens no hangar and so
        // leaves the results up. Read after the hangar block so the hangar state is current.
        if (_scoreboard != null)
        {
            bool spawnHangar = _hangar != null && IsInstanceValid(_hangar) && _hangar.OpenedForSpawn;
            bool matchStarting = _world.Phase == MatchPhase.Active && _prevPhase != MatchPhase.Active;
            bool liveLostSubject = _scoreboard.CurrentMode == Scoreboard.Mode.Live && !inMatch;
            if (_world.Phase == MatchPhase.Ended && _prevPhase == MatchPhase.Active)
                _boardDue = true;
            if (matchStarting || Scoreboard.Active && _scoreboard.CurrentMode == Scoreboard.Mode.PostMatch)
                _boardDue = false; // too late for it, or F5 already brought it up
            bool backInFlight = _scoreboard.CurrentMode == Scoreboard.Mode.PostMatch && inMatch && flying;
            if (_boardDue && !MatchFinale.Active)
            {
                _boardDue = false;
                _scoreboard.Open(Scoreboard.Mode.PostMatch);
            }
            else if (Scoreboard.Active && (spawnHangar || liveLostSubject || backInFlight))
                _scoreboard.Close();
        }
        _prevPhase = _world.Phase;

        // Running team balance (server-authoritative; accrues on the paycheck cadence). Same team
        // source as the buy menu so the balance shown matches what gates the buttons.
        byte creditTeam = _world.LocalTeam ?? _net.MyTeam;
        _credits.Visible = inMatch;
        if (inMatch)
            _credits.Text = $"Credits: {_world.TeamState.Credits(creditTeam)}";

        // Match-start horn + payday chime. Unlike _prevPhase above, a phase only counts here once a
        // snapshot has reported it: ServerTick reads 0 after a Welcome rebuild (the server re-Welcomes
        // everyone AT match start) and before a fresh join's first snapshot, and Phase then holds a
        // placeholder Lobby that must not pass for the "before" of a Lobby→Active flip — else joining
        // or reconnecting into a live match would sound the start.
        if (_cm.State != ConnectionManager.ConnState.Connected)
            _matchCues.Forget();
        else if (_world.ServerTick > 0)
        {
            int? balance = inMatch && _world.TeamState.HasState(creditTeam) ? _world.TeamState.Credits(creditTeam) : null;
            var cue =
                _matchCues.Phase(_world.Phase == MatchPhase.Active)
                | _matchCues.Credits(Time.GetTicksMsec() / 1000.0, creditTeam, balance);
            if ((cue & MatchCues.Cue.MatchStart) != 0)
                SfxManager.Instance?.PlayUi(SfxManager.SfxId.MatchStart);
            if ((cue & MatchCues.Cue.Payday) != 0)
                SfxManager.Instance?.PlayUi(SfxManager.SfxId.Payday);
        }

        // Missile launcher presence gates the empty-rack blip below. The live ammo/lock readout now
        // lives in the bottom-right WeaponsPanel; MissileMount() returns null for hulls with no rack
        // — loadout-aware, so a rack emptied in the hangar doesn't blip either.
        WeaponDef? missileMount = flying && !ship!.IsPod ? _defs.MissileMount((byte)ship.Class, ship.LoadoutIds) : null;

        // Empty-rack click: a "no rounds" blip on the pressed edge of the secondary-fire keys when
        // the launcher is dry. Mirrors ShipController's Firing2 gate (F, or RMB while the cursor is
        // captured) and stays silent while chat/menus own the keyboard so typing F never blips.
        if (_emptyClickCd > 0)
            _emptyClickCd -= delta;
        bool inputFree = InputGate.FlightInputFree;
        bool firing2 =
            inputFree
            && (
                Input.IsActionPressed(InputNames.FireSecondary)
                || (Input.MouseMode == Input.MouseModeEnum.Captured && Input.IsMouseButtonPressed(MouseButton.Right))
            );
        // One rising-edge blip rule for every consumable key. `pressed` is this frame's key state,
        // `dry` says the press will be swallowed, and `slot` indexes the held-state shadow — the
        // dispensers (C chaff / B mine / G probe) differ from the rack only in those three, and an
        // empty or absent dispenser otherwise eats the press silently. The drop itself is
        // server-authoritative, so all of this is cosmetic feedback.
        bool dispensersLive = flying && !ship!.IsPod;
        void EmptyBlip(int slot, bool pressed, bool dry)
        {
            if (pressed && !_consumableHeld[slot] && dry && _emptyClickCd <= 0)
            {
                SfxManager.Instance?.PlayUi(SfxManager.SfxId.MissileEmpty);
                _emptyClickCd = 0.5;
            }
            _consumableHeld[slot] = pressed;
        }
        EmptyBlip(0, firing2, missileMount != null && _net.LocalMissileAmmo == 0);
        EmptyBlip(1, inputFree && Input.IsActionPressed(InputNames.DropChaff), dispensersLive && _net.LocalChaffAmmo == 0);
        EmptyBlip(2, inputFree && Input.IsActionPressed(InputNames.DropMine), dispensersLive && _net.LocalMineAmmo == 0);
        EmptyBlip(3, inputFree && Input.IsActionPressed(InputNames.DropProbe), dispensersLive && _net.LocalProbeAmmo == 0);

        // Fuel-pod auto-load: the tank runs dry mid-boost, a pod is committed, and the afterburner
        // stays dead for the pod's load time. SystemRing draws the sweep; this is the cue that the
        // reserve — not the engine — is what just died. Not a key press, so it edges on the predicted
        // loading flag, and it shares the blip cooldown so a prediction rollback can't stutter it.
        bool fuelLoading = flying && ship!.FuelLoading;
        if (fuelLoading && !_fuelLoadingHeld && _emptyClickCd <= 0)
        {
            SfxManager.Instance?.PlayUi(SfxManager.SfxId.ReloadStart);
            _emptyClickCd = 0.5;
        }
        _fuelLoadingHeld = fuelLoading;

        // Resource cues (equipment PR): the local pilot's own ammo/energy gate — dry fire (on press,
        // then a periodic reminder while the trigger stays held, both via the shared _emptyClickCd
        // cooldown above) and an ammo-pack committing to the loader. Own-hull PREDICTED state, so
        // gated on flying like the fuel pod's cue; a docked/dead ship reads no gate and no load.
        var resCue = _resourceCues.Observe(flying ? ship!.LastGateBlock : GateBlock.None, flying && ship!.AmmoLoading);
        if (resCue != ResourceCues.Cue.None && _emptyClickCd <= 0)
        {
            if ((resCue & ResourceCues.Cue.PackLoadStart) != 0)
                SfxManager.Instance?.PlayCockpit(SfxManager.SfxId.ReloadStart);
            else if ((resCue & ResourceCues.Cue.DryFireEnergy) != 0)
                SfxManager.Instance?.PlayUi(SfxManager.SfxId.MissileEmpty);
            else if ((resCue & ResourceCues.Cue.DryFireAmmo) != 0)
                SfxManager.Instance?.PlayUi(SfxManager.SfxId.OutOfAmmo);
            _emptyClickCd = 0.5;
        }

        // Own-ship cloak edges: the latch flip (ShipController.TickCloak), not the eased level a
        // remote viewer sees — the pilot pressed the key, so the cue is immediate and binary. A
        // remote ship's cloak edges are RemoteShip's own concern (the level leaving/reaching 0),
        // since nothing streams a latch bit for a hull that isn't ours to fly.
        bool cloakEngaged = flying && ship!.CloakEngaged;
        if (cloakEngaged != _cloakEngagedHeld)
            SfxManager.Instance?.PlayCockpit(cloakEngaged ? SfxManager.SfxId.CloakOn : SfxManager.SfxId.CloakOff);
        _cloakEngagedHeld = cloakEngaged;

        // Sector boundary: warn (and pulse) once the ship is past the radius, where the
        // server is eroding the hull. Distance is measured from the local sector center.
        float radius = _world.LocalSectorRadius;
        if (flying && radius > 0f)
        {
            float dist = (ship!.Position - _world.LocalSectorCenter).Length();
            if (dist > radius)
            {
                float over = dist - radius;
                _warning.Text = $"⚠  LEAVING SECTOR — HULL FAILING  ⚠\nreturn to bounds ({over:0} u out)";
                _warning.Visible = true;
            }
            else
            {
                _warning.Visible = false;
            }
        }
        else
        {
            _warning.Visible = false;
        }
        if (!_warning.Visible)
            _boundsAlarmCd = 0;
        else if ((_boundsAlarmCd -= delta) <= 0)
        {
            SfxManager.Instance?.PlayUi(SfxManager.SfxId.OutOfBounds);
            _boundsAlarmCd = BoundsAlarmSec;
        }
        // Top-left readout: the live flight stats while flying; nothing otherwise (the
        // hangar owns the pre-spawn screen, the lobby overlay everything outside a match).
        // Hidden in the F3 sector map — telemetry is ship-centric combat chrome, not a map aid.
        _label.Visible = !SectorOverview.Active;
        _label.Text = flying
            ? ship!.IsPod
                // Ejected: flying the escape pod. Just the resolve hint — hull/speed now read
                // off the HULL gauge and the velocity marker (the pod is unarmed, just fleeing).
                ? "⚠  EJECTED — reach a friendly base or get rescued"
                // HP + Speed are shown graphically (HULL gauge / velocity marker), so the text
                // line keeps only the network telemetry: ping and reconcile stats.
                : $"Ping: {_ship.PingMs, 3:0} ms (±{_ship.JitterMs:0})   Reconciles: {ship.ReconcileCount} (last err {ship.LastReconcileError:0.0}u)"
            : "";
        PerfBuckets.Add(PerfBuckets.Hud, hudT0);
    }

    // Print one [perf-buckets] line of per-frame bucket averages over the window since the last report
    // (see PerfBuckets). Buckets are monotonic tick totals, so we delta the current snapshot against the
    // previous one and divide by the frames elapsed (Engine.GetProcessFrames). world_other = world − col
    // − bolt (the collision + bolt-impact passes nested inside WorldRenderer._Process); other =
    // window-avg proc − Σ(printed C# buckets), the native/uninstrumented remainder; sum = Σ(printed C#
    // buckets) so a reader can eyeball sum vs proc. Called from the 2s [render-stats] block, Enabled only.
    private void ReportPerfBuckets()
    {
        if (!PerfBuckets.Enabled)
            return;
        int n = PerfBuckets.BucketCount;
        _bucketPrev ??= new long[n];
        _bucketNow ??= new long[n];
        PerfBuckets.Snapshot(_bucketNow);
        ulong nowFrames = Engine.GetProcessFrames();
        ulong dFrames = nowFrames - _lastBucketFrames;
        if (dFrames > 0)
        {
            double freq = PerfBuckets.Frequency;
            double MsPer(int b) => (_bucketNow[b] - _bucketPrev[b]) * 1000.0 / freq / dFrames;
            double mkProc = MsPer(PerfBuckets.MkProc);
            double mkDraw = MsPer(PerfBuckets.MkDraw);
            double rship = MsPer(PerfBuckets.RShip);
            double glow = MsPer(PerfBuckets.Glow);
            double trail = MsPer(PerfBuckets.Trail);
            double col = MsPer(PerfBuckets.Col);
            double colStat = MsPer(PerfBuckets.ColStatic);
            double colPair = MsPer(PerfBuckets.ColPair);
            double bolt = MsPer(PerfBuckets.Bolt);
            double beacon = MsPer(PerfBuckets.Beacon);
            double worldOther = MsPer(PerfBuckets.World) - col - bolt;
            double hud = MsPer(PerfBuckets.Hud);
            double sum = mkProc + mkDraw + rship + glow + trail + col + bolt + beacon + worldOther + hud;
            double procAvg = _procMsAccum / dFrames; // window-averaged, matching the buckets' window
            double other = procAvg - sum;
            Log.Print(
                $"[perf-buckets] frames={dFrames} ships={_world.Ships.Count} "
                    + $"mk_proc={mkProc:F1} mk_draw={mkDraw:F1} rship={rship:F1} glow={glow:F1} trail={trail:F1} "
                    + $"col={col:F1} col_stat={colStat:F1} col_pair={colPair:F1} bolt={bolt:F1} beacon={beacon:F1} world_other={worldOther:F1} hud={hud:F1} "
                    + $"other={other:F1} sum={sum:F1}"
            );
        }
        (_bucketPrev, _bucketNow) = (_bucketNow, _bucketPrev); // this snapshot becomes next window's baseline
        _lastBucketFrames = nowFrames;
        _procMsAccum = 0.0;
    }

    // Print the own-ship ram/prediction line on the same 2s cadence as [interp-stats] (see
    // InterpStats). reconciles = in-window server corrections (delta of the PredictionController's
    // monotonic ReconcileCount); rec_err_max = the largest position error any of those corrections
    // spanned this window (peak captured at the reconcile site, then zeroed); local_hits = in-window
    // count of LIVE prediction ticks that resolved a genuine ship-vs-ship contact (the ram-recipe
    // frequency signal). All counters reset across a respawn, so negative deltas clamp to 0.
    private void ReportPredictStats()
    {
        if (!InterpStats.Enabled)
            return;

        var ship = _world.Ships.LocalShip;
        int recNow = ship?.ReconcileCount ?? 0;
        int reconciles = recNow - _lastReconcileCount;
        if (reconciles < 0)
            reconciles = 0; // a respawn built a fresh PredictionController — counter restarted at 0
        _lastReconcileCount = recNow;

        int hitsNow = PredictionController.LocalContactTicks;
        int localHits = hitsNow - _lastLocalContacts;
        if (localHits < 0)
            localHits = 0;
        _lastLocalContacts = hitsNow;

        float recErrMax = PredictionController.WindowMaxReconcileErr;
        PredictionController.WindowMaxReconcileErr = 0f;

        // sep_at_hit (rendered separation at each in-window local_hit): p50/p95 over the window, feeding
        // the Phase-5 forward-rendering design note. sep_n = how many hits contributed.
        var (sepN, sepP50, sepP95) = InterpStats.DrainSepAtHit();

        // res_resync: in-window resource-mirror replays (equipment PR) — a gunner's turret spend, an
        // input the server applied a tick late, a salvaged pack, a research change. Monotonic counter
        // across every local ship, windowed the same way reconciles is above.
        int resNow = PredictionController.ResourceResyncs;
        int resResyncs = resNow - _lastResourceResyncs;
        if (resResyncs < 0)
            resResyncs = 0;
        _lastResourceResyncs = resNow;

        Log.Print(
            $"[predict-stats] reconciles={reconciles} rec_err_max={recErrMax:F1} local_hits={localHits} "
                + $"res_resync={resResyncs} sep_n={sepN} sep_at_hit_p50={sepP50:F1} sep_at_hit_p95={sepP95:F1}"
        );
    }
}
