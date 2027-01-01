using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;

namespace StellarAllegiance.Ui;

// =====================================================================
//  ShipLoadout.cs — THE HANGAR
//
//  The screen of a docked pilot, and the one that opens by itself (OpenedForSpawn) while a match runs and they have no
//  ship. Launch is then the only way out. F4 in flight opens it to look around. Its pages:
//    Hangar    where to launch from (CommandSidebar), which ship (ShipCarousel), and Launch — ShipLoadout.Hangar.cs
//              and what that ship carries                                                  — ShipLoadout.Parts.cs
//    Build, Research   the InvestmentView, as in the panel over the flight view
//  On the first, the ship stands in the 3D hangar behind the controls. A pilot who took a turret on a teammate's ship
//  sees that ship and its crew instead (ShipLoadout.Crew.cs). This file has the frame: pages, bars, the picked ship and
//  whether it may launch.
//
//  What the pilot picks lives in LoadoutState and goes to the server with the launch (ShipController.RequestSpawn).
// =====================================================================
public partial class ShipLoadout : Control
{
    public static bool Active { get; private set; }

    // True when this hangar is the mandatory ship-select (Hud auto-open, no dismiss);
    // false for a browse-while-flying F4 open. The Hud promotes an open browse hangar
    // to for-spawn if the ship dies under it.
    public bool OpenedForSpawn;

    private DefRegistry _defs = null!;
    private ShipController _ship = null!;
    private WorldRenderer _world = null!;
    private GameNetClient _net = null!;

    // The shared process-wide loadout: the hangar edits it and RequestSpawn reads it, so the chosen
    // hold persists across open/close and rides MsgSpawn to the server.
    private readonly LoadoutState _state = LoadoutState.Shared;

    private enum Page
    {
        Hangar,
        Build,
        Research,
    }

    private const int SideWidth = (int)CommandSidebar.Width; // the columns beside the ship
    private const int ScreenEdge = 30;

    private Page _page;
    private SegmentedRow _tabs = null!;
    private VBoxContainer _rows = null!; // top bar, body, picked part, launch bar
    private HBoxContainer _body = null!;
    private CommandSidebar _sidebar = null!;
    private Control _tabContent = null!;
    private Control? _hangarContent; // built a frame after the screen opens (_Process)
    private Investments _investments = null!;
    private readonly InvestmentView?[] _investmentViews = new InvestmentView?[2]; // building, research

    private Label _credits = null!;
    private Label _own = null!;
    private Label _ownWord = null!;
    private CheckBox _keepPay = null!;
    private Label _ping = null!;
    private readonly StatReadout _costReadout = new();
    private readonly StatReadout _payloadReadout = new();
    private readonly StatReadout _fromReadout = new();
    private FlatButton _launch = null!;
    private FlatButton _ask = null!;
    private FlatButton _reset = null!;
    private FlatButton _back = null!;
    private Label _launchHint = null!;
    private Control _launchBar = null!;

    private byte? _classId;

    // A Launch was clicked and the spawn hasn't landed yet — the button holds
    // "Launching…" until the ship exists (Hud then closes us) or the gate refuses
    // (ShipController.SpawnHint names why; re-enabled for a retry).
    private bool _launchPending;

    // Signature of the friendly-base set the sidebar was last built from; the sidebar is only
    // re-pulled when it changes (rebuilding rows every frame would churn selection).
    private long _baseSig = long.MinValue;

    public void Init(DefRegistry defs, ShipController ship, WorldRenderer world, GameNetClient net)
    {
        _defs = defs;
        _ship = ship;
        _world = world;
        _net = net;
        _investments = new Investments(defs, world, net);
    }

    // The local pilot's team: the world's authoritative LocalTeam once known, else the net
    // handshake's MyTeam (set before the world ever confirms it). Used everywhere this screen
    // needs "my team" — spawn gates, tech-gated arsenal filtering, tier migration.
    private byte Team => _world.LocalTeam ?? _net.MyTeam;

    public override void _EnterTree()
    {
        Active = true;
        Input.MouseMode = Input.MouseModeEnum.Visible; // cursor UI; flight re-captures on click after close
        SfxManager.Instance?.PlayUi(SfxManager.SfxId.MenuOpen);
        SfxManager.Instance?.StartAmbient(); // the hangar owns the ambient hum bed
    }

    public override void _ExitTree()
    {
        Active = false;
        SfxManager.Instance?.PlayUi(SfxManager.SfxId.MenuClose);
        SfxManager.Instance?.StopAmbient();
        if (_net != null)
            _net.LobbyChanged -= OnLobbyChanged;
        // Closing the hangar retracts a crew advertisement — UNLESS we're closing because the captain
        // just LAUNCHED. The ship exists by then and the server has already bound the crew to it, so
        // retracting would dissolve a crew mid-flight.
        if (_intentAdvertised && _world != null && _world.Ships.LocalShip == null)
            SendHangarIntent(retract: true);
        DemoAfterLaunch();
        DemoAfterRideStart();
        TurretTestAfterRideStart();
    }

    public override void _Ready()
    {
        // AnchorsAndOffsets: plain SetAnchorsPreset adjusts offsets to KEEP the current
        // (zero) size — as a CanvasLayer child this control must claim the viewport rect.
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        UiFonts.EnsureLoaded();
        UiTheme.Apply(this);
        MouseFilter = MouseFilterEnum.Stop; // nothing leaks to the game view below

        foreach (string a in OS.GetCmdlineUserArgs())
        {
            if (a.StartsWith("--hangar-demo="))
                _demoDir = a["--hangar-demo=".Length..];
            // --crew-demo=captain:<dir> / --crew-demo=gunner:<dir> — the two-client crew harness.
            if (a.StartsWith("--crew-demo="))
                ParseCrewDemoArg(a["--crew-demo=".Length..]);
            // --turret-test=captain|gunner|auto — the turret feel rig (scripts/turret-test.ps1).
            // Debug builds only — see TurretController's env overrides.
            if (a.StartsWith("--turret-test=") && OS.IsDebugBuild())
                ParseTurretTestArg(a["--turret-test=".Length..]);
        }

        var bg = new ColorRect { Color = DesignTokens.Void };
        bg.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(bg);

        _rows = new VBoxContainer();
        _rows.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _rows.AddThemeConstantOverride("separation", 0);
        AddChild(_rows);
        _rows.AddChild(BuildTopBar());

        // Before the sidebar: its first pick of a base already writes to the launch bar.
        _launchBar = BuildLaunchBar();

        _body = new HBoxContainer { SizeFlagsVertical = SizeFlags.ExpandFill };
        _body.AddThemeConstantOverride("separation", 0);
        _rows.AddChild(_body);
        _tabContent = new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsVertical = SizeFlags.ExpandFill };
        _sidebar = new CommandSidebar();
        _sidebar.Init(_world, _net, _defs);
        _sidebar.BaseSelected += OnBaseSelected;
        _body.AddChild(_sidebar);
        _body.AddChild(_tabContent);
        _rows.AddChild(_launchBar);

        _sidebar.SeatJoinRequested += OnSeatJoin;
        _sidebar.SeatLeaveRequested += OnLeaveCrew;
        _net.LobbyChanged += OnLobbyChanged; // a callsign resolving must repaint the crew names

        _tabs.Select((int)Page.Hangar);
    }

    // ---- top bar -------------------------------------------------------------

    private static MarginContainer Bar(int top, int bottom)
    {
        var bar = new MarginContainer();
        bar.AddThemeConstantOverride("margin_left", ScreenEdge - 14); // a button's own side, so that its text stands at the edge
        bar.AddThemeConstantOverride("margin_right", ScreenEdge);
        bar.AddThemeConstantOverride("margin_top", top);
        bar.AddThemeConstantOverride("margin_bottom", bottom);
        return bar;
    }

    private Control BuildTopBar()
    {
        var bar = Bar(14, 8);
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 4);
        bar.AddChild(row);

        // Not a page: the hangar steps aside while the map is up (_Process).
        var map = UiKit.MakeButton("Map", SectorOverview.RequestOpen);
        map.Keys = InputBindings.KeyOf("screen_map");
        map.TextSize = DesignTokens.NameSize;
        map.FocusMode = FocusModeEnum.None;
        row.AddChild(map);

        _tabs = UiKit.MakeSegmented(Enum.GetNames<Page>(), 0, page => ShowPage((Page)page));
        foreach (FlatButton tab in _tabs.Buttons)
        {
            tab.TextSize = DesignTokens.NameSize;
            tab.FocusMode = FocusModeEnum.None;
        }
        row.AddChild(_tabs);
        row.AddChild(new Control { CustomMinimumSize = new Vector2(6, 0) });
        row.AddChild(new KeyHint("Q", "E") { SizeFlagsVertical = SizeFlags.ShrinkCenter });

        row.AddChild(new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill });
        _credits = UiKit.MakeLabel("", UiKit.TextStyle.Title);
        _ping = UiKit.MakeLabel("", UiKit.TextStyle.Label);
        row.AddChild(_ping);
        row.AddChild(new Control { CustomMinimumSize = new Vector2(20, 0) });
        // Our own credits pay for the ship before the team's do.
        _keepPay = UiKit.MakeCheckbox("Keep my pay", false, on => _net.SetDonates(!on));
        _keepPay.FocusMode = FocusModeEnum.None;
        row.AddChild(_keepPay);
        row.AddChild(new Control { CustomMinimumSize = new Vector2(12, 0) });
        _own = UiKit.MakeLabel("", UiKit.TextStyle.Title);
        row.AddChild(_own);
        _ownWord = UiKit.MakeLabel("yours", UiKit.TextStyle.Label);
        row.AddChild(_ownWord);
        row.AddChild(new Control { CustomMinimumSize = new Vector2(12, 0) });
        row.AddChild(_credits);
        row.AddChild(UiKit.MakeLabel("credits of the team", UiKit.TextStyle.Label));
        return bar;
    }

    // ---- pages ---------------------------------------------------------------

    private void ShowPage(Page page)
    {
        _page = page;
        ApplyPage();
        for (int i = 0; i < _investmentViews.Length; i++)
        {
            bool shown = page == Page.Build + i;
            if (shown && _investmentViews[i] == null)
            {
                bool research = i == 1;
                var view = new InvestmentView(() => _investments.Read(!research, research), narrow: false);
                view.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect, margin: 28);
                _tabContent.AddChild(view);
                _investmentViews[i] = view;
            }
            if (_investmentViews[i] is { } v)
                v.Visible = shown;
        }
        if (page == Page.Research)
            _investmentViews[1]!.Show(_investments.TabOf(_sidebar.SelectedBaseType));
    }

    // The next or the previous page, around the end.
    private void TurnPage(int step)
    {
        int count = _tabs.Buttons.Count;
        _tabs.Select(((int)_page + step + count) % count);
    }

    // The key of the Investment panel, which has its own page here. Again: back to the ships.
    public void ToggleBuild() => _tabs.Select((int)(_page == Page.Build ? Page.Hangar : Page.Build));

    // What of the screen belongs to the page, and to a captain or a gunner.
    private void ApplyPage()
    {
        bool room = _page == Page.Hangar;
        bool loadout = room && !_crewMode; // a gunner's ship is somebody else's
        _launchBar.Visible = room;
        _launchRow.Visible = !_crewMode;
        _crewLaunchRow.Visible = _crewMode;
        _reset.Visible = loadout;
        if (_hangarContent == null)
            return;

        _hangarContent.Visible = _preview.Visible = _previewShade.Visible = room;
        _carousel.Visible = _weaponsColumn.Visible = _equipColumn.Visible = _partStrip.Visible = _statsBox.Visible = loadout;
        _crewColumn.Visible = _roleLabel.Visible = _nameLabel.Visible = _crewMode; // the carousel names our own ship
        _markers.DisplayMode = _crewMode ? HardpointMarkerOverlay.Mode.Crewing : HardpointMarkerOverlay.Mode.Loadout;
        if (!loadout)
            _preview.SelectedKey = null;
        RefreshCloakPreview();
    }

    // ---- bottom: launch bar --------------------------------------------------

    private Control BuildLaunchBar()
    {
        var bar = Bar(10, 18);
        bar.AddThemeConstantOverride("margin_left", ScreenEdge);
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 34);
        _launchRow = row;
        bar.AddChild(row);
        bar.AddChild(BuildCrewLaunchRow()); // in its place for a gunner

        _fromReadout.Set("—", "From");
        row.AddChild(_fromReadout);
        row.AddChild(_costReadout);
        row.AddChild(_payloadReadout);
        row.AddChild(new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill });

        // Why the server refused the launch.
        _launchHint = UiKit.MakeLabel("", UiKit.TextStyle.Body, DesignTokens.Warn);
        _launchHint.Visible = false;
        row.AddChild(_launchHint);

        var buttons = new HBoxContainer { SizeFlagsVertical = SizeFlags.ShrinkCenter };
        buttons.AddThemeConstantOverride("separation", 6);
        row.AddChild(buttons);
        _reset = UiKit.MakeButton("Factory loadout", OnReset);
        _back = UiKit.MakeButton("Back to the ship", Close);
        _back.Keys = "Esc";
        _ask = UiKit.MakeButton("", OnAsk);
        _launch = UiKit.MakeButton("Launch", OnLaunch, ButtonVariant.Primary);
        _launch.CustomMinimumSize = new Vector2(190, 52);
        _launch.TextSize = DesignTokens.TitleSize;
        foreach (FlatButton b in new[] { _reset, _back, _ask, _launch })
        {
            b.FocusMode = FocusModeEnum.None;
            buttons.AddChild(b);
        }
        return bar;
    }

    // As the ship comes from the factory. That also gives the turrets their first guns back, which the gunners in them see.
    private void OnReset()
    {
        if (_classId is not byte classId || !_defs.TryGetShipDef(classId, out ShipClassDef def))
            return;
        _state.ResetClass(classId, def);
        RefreshLoadoutViews();
        SendHangarIntent();
    }

    // Launch = the spawn request. The screen stays open showing "Launching…" until the
    // ship actually exists (the Hud closes a spawn hangar then) or the gate refuses.
    // The local weapon/cargo assignments and the launch-base pick all ride the request
    // (ShipController.RequestSpawn ships CargoFor, WeaponOverridesFor, and
    // LoadoutState.Shared.SelectedBaseId on MsgSpawn) — the server validates and spawns
    // with the accepted loadout.
    private void OnLaunch()
    {
        if (_classId is not byte classId)
            return;
        _launchPending = true;
        _ship.RequestSpawn((ShipClass)classId);
    }

    // What a launch with this ship costs the pilot and the team: the hull, and the missiles and probes aboard with a price.
    private int LaunchCost(byte classId) => _defs.LaunchCost(Team, classId, _world.TeamState);

    private int Missing(byte classId) => _world.TeamState.Missing(Team, LaunchCost(classId));

    private void OnAsk()
    {
        if (_classId is byte classId && Missing(classId) is > 0 and var missing)
            _net.AskForShip(classId, missing);
    }

    private void Close() => QueueFree();

    // ---- launch-base selection (sidebar) -------------------------------------

    private void OnBaseSelected(ulong baseId)
    {
        _state.SelectedBaseId = baseId; // rides MsgSpawn as the launch base (Phase B)
        UpdateBaseReadouts();
        _preview?.SetBase(_sidebar.SelectedBaseType, _sidebar.SelectedSector, Team);
        _investments.PickedBase = baseId;
        _investmentViews[1]?.Show(_investments.TabOf(_sidebar.SelectedBaseType));
    }

    private void UpdateBaseReadouts()
    {
        string title = _sidebar.SelectedTitle;
        if (string.IsNullOrEmpty(title))
        {
            _fromReadout.Set("—", "From");
            return;
        }
        _fromReadout.Set(title, "From");
    }

    public override void _UnhandledKeyInput(InputEvent @event)
    {
        if (@event is not InputEventKey { Pressed: true, Echo: false } key)
            return;

        // A game menu / settings overlay stacks above and owns Esc while it's up (its own
        // handler closes it) — don't also dismiss/re-open underneath it.
        if (EscapeMenu.Active || SettingsDialog.Active)
            return;

        if (key.Keycode == Key.Escape)
        {
            // Browse-while-flying hangar: Esc dismisses it back to flight. The mandatory
            // spawn-select ("base") has no dismiss — Launch is the only way out — so there
            // Esc opens the game menu instead, keeping Settings / Leave match / Quit reachable
            // without a ship. The cursor is already free here (UI mode), so there's no
            // two-step release like flight — Esc opens the menu directly.
            if (OpenedForSpawn)
                EscapeMenu.Open(this, EscapeMenu.Context.Lobby);
            else
                Close();
            GetViewport().SetInputAsHandled();
            return;
        }

        if (key.Keycode is Key.Q or Key.E)
        {
            TurnPage(key.Keycode == Key.E ? 1 : -1);
            GetViewport().SetInputAsHandled();
            return;
        }

        if (key.Keycode is Key.Left or Key.Right && _page == Page.Hangar && !_crewMode)
        {
            StepShip(key.Keycode == Key.Right ? 1 : -1);
            GetViewport().SetInputAsHandled();
            return;
        }

        // 1 to 9 pick a ship, by its place among the ones shown. A gunner has no ship to pick.
        int slot = (int)(key.Keycode - Key.Key1);
        if (_crewMode || slot is < 0 or > 8 || _shipTiles.Where(s => s.Tile.Visible).ElementAtOrDefault(slot).Tile is null)
            return;
        SelectShip(_shipTiles.Where(s => s.Tile.Visible).ElementAt(slot).ClassId);
        GetViewport().SetInputAsHandled();
    }

    // ---- selection + refresh -----------------------------------------------------

    public override void _Process(double delta)
    {
        // Let the pilot peek at the F3 sector map from the hangar: this overlay is opaque and
        // would otherwise occlude the map. Hiding it (rather than closing) keeps `Active` true so
        // flight input stays neutralized and the Hud won't recreate this instance; F3-close flips
        // it back. See SectorOverview.
        Visible = !SectorOverview.Active;

        if (_defs == null)
            return;

        // Opening is spread over three frames, or it drops some: the screen around the tab (_Ready), the tab here,
        // and its ships below.
        if (_hangarContent == null)
        {
            _hangarContent = BuildHangarContent();
            _tabContent.AddChild(_hangarContent);
            ApplyPage();
            return;
        }

        if (_crewDemoRole != CrewDemoRole.None)
            RunCrewDemo(delta);
        else if (_demoDir != null)
            RunDemo(delta);

        // The list of ships, once the streamed defs land or change.
        List<ShipClassDef> ships = _defs.BuildableShips();
        if (ships.Count != _builtShipCount && ships.Count > 0)
        {
            _builtShipCount = ships.Count;
            BuildShipTiles(ships);
            // Prefer an in-session pick, then the last-flown hull, else the first buildable. Loadouts
            // themselves aren't restored — SelectShip → SeedDefaults opens each hull on its authored
            // default (loadouts are per-match; see LoadoutState).
            SelectShip(_classId ?? DefaultShipClassId(ships));
        }

        // Research can add a kind of supplies.
        if (VisibleCargo().Count != _builtCargoCount)
            RefreshLoadoutViews();

        // Live telemetry + spawn gating.
        byte team = Team;
        _credits.Text = Investments.Credits(_world.TeamState.Credits(team));
        var purse = _world.TeamState.Purse;
        _own.Text = Investments.Credits(purse.Balance);
        _own.Visible = _ownWord.Visible = purse.Balance > 0 || !purse.Donates;
        _keepPay.Visible = purse.MayKeep;
        _keepPay.SetPressedNoSignal(!purse.Donates);
        _ping.Text = $"{_ship.PingMs:0} ms";
        RefreshLaunchGate(team);
        RefreshShipTiles(team);
        RefreshTeamBoosts(team);

        // Re-pull the CommandSidebar only when the friendly-base set actually changed.
        long sig = ComputeBaseSig(team);
        if (sig != _baseSig)
        {
            _baseSig = sig;
            _sidebar.Refresh();
            RefreshBaseLaunchHints(); // fresh rows — re-dress them for the selected hull
        }
        UpdateBaseReadouts();

        // Crew roster: CrewStore.Version only moves on a real structural change, so this repaints the
        // Crewed ships list / station column / crewing view exactly when the seats actually changed
        // (or a callsign resolved — _crewDirty, raised by the lobby-roster event).
        if (_world.Crew.Version != _crewSig || _crewDirty)
            RefreshCrewViews();
    }

    // The research the page was written with: more of it changes the numbers and what there is to choose from.
    private int _shownResearch;

    private void RefreshTeamBoosts(byte team)
    {
        int now = _world.TeamState.ResearchSignature(team);
        if (now == _shownResearch)
            return;
        _shownResearch = now;
        RefreshLoadoutViews();
    }

    // Cheap order-independent signature of this team's known bases (id + alive) so the sidebar
    // rebuilds only on a real change (new/lost base, destroyed flip), not every frame.
    private long ComputeBaseSig(byte team)
    {
        long sig = team + 1L;
        foreach (var (id, _, bteam, alive, _) in _world.Bases.Known())
            if (bteam == team)
                sig ^= unchecked((long)(id * 1000003UL) + (alive ? 1L : 2L));
        return sig;
    }

    private void RefreshLaunchGate(byte team)
    {
        if (_classId is not byte classId || !_defs.TryGetShipDef(classId, out ShipClassDef def))
            return;
        bool flying = _world.Ships.LocalShip != null;
        // A gunner's bar has a launch button of its own, under the same rules.
        FlatButton launch = _crewMode ? _crewLaunch : _launch;
        string? hint = _ship.SpawnHint;
        if (flying || hint != null)
            _launchPending = false; // landed, or refused (the hint names why) — let the pilot retry
        bool overCap = _payloadOverCap;
        // Launch-base gates (2026-07-21 launch-station-classes): the SELECTED base must be able to
        // launch this hull (station class) and must have a launch bay at all (authored exits).
        // Both mirror the server's TryResolveLaunchSite, which rejects such picks pre-charge.
        byte selBaseType = _sidebar.SelectedBaseType;
        bool haveBase = _sidebar.SelectedBaseId != 0;
        bool wrongBase = haveBase && !_defs.HullMayLaunchFrom(classId, selBaseType);
        bool noBay = haveBase && !_defs.BaseLaunchCapable(selBaseType);
        var gate = _world.TeamState.CheckSpawnGate(team, classId, wrongBase);
        int missing = Missing(classId);
        launch.Disabled =
            overCap || flying || _launchPending || noBay || missing > 0 || gate != TeamStateStore.SpawnGate.Allow;
        launch.Text =
            _launchPending ? "Launching…"
            : gate == TeamStateStore.SpawnGate.Locked ? "Locked"
            : gate == TeamStateStore.SpawnGate.WrongBase ? _defs.LaunchMaskLabel(classId)
            : noBay ? "No launch bay"
            : overCap ? "Over capacity"
            : missing > 0 ? $"{Investments.Credits(missing)} credits short"
            : _crewMode ? $"Launch my {def.Name}"
            : "Launch";
        launch.Visible = !flying && !_world.Ships.Riding; // a ride in flight is left alone
        _costReadout.Warn(missing > 0 ? $"{Investments.Credits(missing)} short" : "");
        int asked = _net.AskedForShip;
        _ask.Visible = !flying && missing > 0 && (asked > 0 || _world.TeamState.Purse.MostOfAMate >= missing);
        _ask.Disabled = asked > 0;
        _ask.Text = asked > 0 ? $"Asked for {Investments.Credits(asked)}" : $"Ask for {Investments.Credits(missing)}";
        _back.Visible = !OpenedForSpawn;
        _launchHint.Visible = hint != null;
        if (hint != null)
            _launchHint.Text = hint;
    }

    // Per-base launch hints for the sidebar: why the SELECTED hull can't launch from a given base
    // ("No launch bay" beats the class mismatch — it blocks every hull). Recomputed on hull select
    // + roster refresh; rows without an entry render normally.
    private void RefreshBaseLaunchHints()
    {
        if (_classId is not byte classId)
            return;
        byte team = Team;
        Dictionary<ulong, string>? hints = null;
        foreach (var (id, _, bteam, _, typeId) in _world.Bases.Known())
        {
            if (bteam != team)
                continue;
            string? hint =
                !_defs.BaseLaunchCapable(typeId) ? "No launch bay"
                : !_defs.HullMayLaunchFrom(classId, typeId) ? _defs.LaunchMaskLabel(classId)
                : null;
            if (hint != null)
                (hints ??= new Dictionary<ulong, string>())[id] = hint;
        }
        _sidebar.SetRowHints(hints);
    }

    // The ship to open on: the one the pilot last docked with (UserPrefs.LastShip) or its best model, if it can fly from here
    // (a fresh match can lock it), otherwise the first in the list.
    private byte DefaultShipClassId(List<ShipClassDef> ships)
    {
        byte team = Team;
        int last = UserPrefs.LastShip;
        if (last >= 0)
            last = _defs.BestHullOf(team, (byte)last, _world.TeamState);
        foreach (ShipClassDef s in ships)
            if (s.ClassId == last && Listed(s.ClassId))
                return s.ClassId;
        foreach (ShipClassDef s in ships)
            if (Listed(s.ClassId))
                return s.ClassId;
        return ships[0].ClassId;
    }

    private void SelectShip(byte classId)
    {
        if (!_defs.TryGetShipDef(classId, out ShipClassDef def))
            return;
        _classId = classId;
        _picked = null;
        _state.SeedDefaults(classId, def); // the hull's own hold, the first time it is shown
        foreach ((byte id, ShipTile tile) in _shipTiles)
            tile.Selected = id == classId;
        _carousel.ShowSelected();

        // A gunner looks at their captain's ship, whatever happens to their own choice below.
        if (!_crewMode)
        {
            _descLabel.Text = FlavorOf(classId).Description;
            _preview.SelectedKey = null;
            _preview.ShowShip(_defs, classId);
        }
        RefreshLoadoutViews();
        RefreshBaseLaunchHints();
        SendHangarIntent(); // advertise (or clear) this hull's crew stations to the team
    }

    // The ship before or after the picked one in the carousel, around the end.
    private void StepShip(int step)
    {
        List<byte> shown = _shipTiles.Where(s => s.Tile.Visible).Select(s => s.ClassId).ToList();
        int at = shown.FindIndex(id => id == _classId);
        if (at >= 0)
            SelectShip(shown[(at + step + shown.Count) % shown.Count]);
    }

    private (string Role, string Description) FlavorOf(byte classId) =>
        _defs.TryGetShipDef(classId, out ShipClassDef d)
            ? (
                d.Role.Length > 0 ? char.ToUpperInvariant(d.Role[0]) + d.Role[1..].ToLowerInvariant() : "Hull",
                d.Description.Length > 0 ? d.Description : "Uncatalogued hull."
            )
            : ("Hull", "Uncatalogued hull.");
}
