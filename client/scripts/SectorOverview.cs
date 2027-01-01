using System.Linq;
using Godot;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;
using StellarAllegiance.Ui;

// F3 sector overview: an orbiting tactical-map camera around the local sector.
//
// All sector entities (ships, bases, asteroids, alephs) are already real 3D
// nodes under WorldRenderer, made Visible only for the local sector, so a second
// camera pointed at the sector renders the whole thing for free — this script
// owns nothing but the camera, a reference grid on the Y=0 plane, the order bar and
// the orbit/pan/zoom state. While the overview is open `Active` is true, and the
// flight pollers (ShipController, TargetMarkers) go neutral / hide so the keys
// are free and the ship coasts. F3 toggles it.
//
// Controls are like a 3D model viewer: drag (or arrow keys) to orbit, shift-drag
// (or right/middle drag) to pan, wheel / +/- to zoom. On an Apple trackpad,
// pinch zooms and a two-finger drag orbits (shift to pan) — those arrive as
// magnify / pan gestures, not wheel events. Created as a node in Main.tscn,
// sibling of Camera3D / WorldRenderer.
public partial class SectorOverview : Node3D
{
    public static bool Active { get; private set; }

    // The overview camera while the map is open, else null. Lets the HUD's TargetMarkers
    // reproject its entity indicators through THIS camera instead of hiding — so the same
    // brackets / class glyphs / edge arrows appear over the map in F3.
    public static Camera3D? ActiveCamera => Active ? _instance?._cam : null;
    private static SectorOverview? _instance;

    // The map's SELECTED entities (commander orders, proto 34) — FocusedId encoding (raw ship id /
    // BaseLockId / AsteroidFocusId), empty = none. Deliberately SEPARATE from TargetMarkers.FocusedId:
    // focus is "what my own ship targets", selection is "which ship(s) I'm commanding". Left-click
    // selects any one entity (click-away deselects); left-DRAG rubber-bands every friendly ship in
    // the box; shift-click toggles a friendly ship in/out of the set. With friendly non-local
    // ships selected, a right-click sends each a MsgOrder instead of engaging our own autopilot.
    // Multi-entries are always commandable friendly ships — a base/rock/enemy can only ever be a
    // lone informational entry. Cleared on Close and pruned per frame as entities leave the viewed
    // sector / despawn.
    private static readonly System.Collections.Generic.List<ulong> _selection = new();

    // Cross-node seams for the cursor-free flight command mode, read by ShipController: whether the
    // in-cockpit command gestures are live (so it defers cursor recapture to us), the current group
    // size (so Esc can "back out one level" by clearing it), and a way to drop the group.
    public static bool FlightCommandActive => _instance?.FlightCommandContext ?? false;
    public static int SelectionCount => _selection.Count;

    public static void ClearFlightSelection()
    {
        _selection.Clear();
        if (_instance != null)
        {
            _instance._selMarker.Visible = false;
            _instance._selBox.Visible = false;
        }
    }

    private const float Fov = 50f; // perspective FOV (deg); perspective avoids the

    // sky-shader pinch an ortho camera causes
    private const float DefaultYawDeg = 25f;
    private const float DefaultPitchDeg = 30f; // start oblique (3/4 view), not flat top-down
    private const float PitchMin = -85f;
    private const float PitchMax = 85f;
    private const float OrbitPerPixel = 0.35f; // mouse-drag orbit sensitivity (deg/px)
    private const float KeyOrbitPerSec = 90f; // arrow-key orbit speed (deg/s)
    private const float GesturePanScale = 1f; // trackpad shift + two-finger pan (screen px per gesture unit)
    private const float GestureOrbitScale = 0.4f; // trackpad two-finger orbit (drag px per gesture unit)

    private const float GridCell = 200f; // grid line spacing (world units)
    private const float MinDist = 40f; // closest dolly (fully zoomed in)
    private const float ZoomStep = 1.12f; // wheel / +- multiplicative zoom

    // Pale, so that only what is on the map has a color.
    private static readonly Color GridColor = new(0.745f, 0.83f, 0.92f);
    private const float StemAlpha = 0.45f; // of the altitude stems, in the color of the ship's or station's side
    private const float StemFootTick = 6f; // half-length of the cross drawn where a stem meets the plane

    private WorldRenderer _world = null!;
    private Camera3D _chaseCam = null!;
    private Camera3D _cam = null!;
    private MeshInstance3D _grid = null!;
    private MeshInstance3D _stems = null!; // altitude lines, entity -> grid plane
    private ImmediateMesh _stemMesh = null!; // rebuilt each frame from live entity positions
    private readonly System.Collections.Generic.List<(Vector3 Pos, int Team)> _stemPoints = new();
    private CanvasLayer _hudLayer = null!;
    private Control _screen = null!; // everything that stands around the map
    private Label _sectorName = null!; // the viewed sector's
    private OrderBar _bar = null!;
    private MapReadout _readout = null!;
    private MapWords _words = null!;
    private Vector2 _mouse;
    private double _untilWords; // seconds to the next look at what the mouse is on
    private Minimap? _minimap; // resolved lazily; clicking its nodes retargets the view
    private ShipController? _shipController; // resolved lazily; F3 right-click engages autopilot through it
    private GameNetClient? _net; // resolved lazily; F3 right-click orders a selected friendly ship through it
    private Control _selMarker = null!; // corner-bracket markers over the selected entities (gold = commandable)
    private readonly System.Collections.Generic.List<(Vector2 pos, Color col)> _selMarkerDraws = new();

    // Ordered goto destinations (subject raw ship id → sector + sector-local point), recorded when
    // a point order is SENT so the map can show where a selected unit was told to go (gold diamond
    // + leader line, drawn only while the subject is selected and its destination sector is the one
    // being viewed). Entries are superseded by entity-target orders and dismissed on arrival; the
    // sim side of the order isn't echoed back, so this is client-side bookkeeping of intent.
    private readonly System.Collections.Generic.Dictionary<ulong, (uint Sector, Vector3 Pos)> _orderedPoints = new();
    private readonly System.Collections.Generic.List<(
        Vector2 ship,
        Vector2 point,
        bool line,
        bool glyph
    )> _orderMarkerDraws = new();

    // A CONSTRUCTOR or MINER subject → the rock id it was ordered to (build a base on / mine).
    // Recorded when a rock order is SENT (client-side intent, like _orderedPoints, and mutually
    // exclusive with it), and drawn as a yellow "Build" (constructor) or "Mine" (miner) waypoint
    // pointing from the drone to that rock while it's selected. Dropped once the order is fulfilled —
    // construction begins (IsRockUnderConstruction) or the miner's beam lands on the ordered rock
    // (IsMinerHarvesting) — or the subject/rock is gone.
    private readonly System.Collections.Generic.Dictionary<ulong, ulong> _orderedRocks = new();
    private readonly System.Collections.Generic.List<(
        Vector2 ship,
        Vector2 rock,
        bool shipOn,
        bool rockBehind,
        bool build
    )> _rockMarkerDraws = new();

    private Control _selBox = null!; // rubber-band selection rectangle while left-dragging
    private Vector2 _boxEnd; // current cursor corner of the box (anchor = _leftPressPos)

    // Click-vs-drag: a press that releases within this many pixels of where it went down (and wasn't
    // a minimap click) is a CLICK — pick a target / drop a waypoint — rather than an orbit/pan drag.
    private const float ClickMovePx = 5f;
    private const float PickRadiusPx = 24f; // max screen distance from the click to an entity to pick it
    private Vector2 _leftPressPos,
        _rightPressPos;
    private bool _leftMinimap; // the left press landed on the minimap → no target pick on release
    private bool _leftDown,
        _rightDown; // pressed on the map itself, not on a panel over it
    private bool _leftShift; // shift held at the left press (flight: box-add / toggle vs replace)

    private Vector3 _target; // orbit focus point
    private float _yawDeg,
        _pitchDeg;
    private float _dist; // zoom (camera distance from target)
    private float _gridRadius = -1f; // sector radius the grid mesh was last built for
    private bool _f3Held;
    private bool _orbitDrag,
        _panDrag;
    private bool _boxSelecting, // left button is down without shift — a box select may start
        _boxDragging; // the cursor moved past ClickMovePx: the box is live and drawn

    public override void _Ready()
    {
        _instance = this;
        UiFonts.EnsureLoaded(); // CMD waypoint tag draws with the mono font directly, not via a Theme
        _world = GetNode<WorldRenderer>("../WorldRenderer");
        _chaseCam = GetNode<Camera3D>("../Camera3D");

        _cam = new Camera3D
        {
            Name = "OverviewCamera",
            Projection = Camera3D.ProjectionType.Perspective,
            Fov = Fov,
            Near = 1f,
            Far = 24000f,
            Current = false,
        };
        AddChild(_cam);

        _grid = new MeshInstance3D { Name = "SectorGrid", Visible = false };
        AddChild(_grid);

        // Yellow vertical stems from every entity down to the grid plane, so the map reads
        // the height each ship/base sits off the Y=0 plane (an orbiting view alone hides it).
        _stemMesh = new ImmediateMesh();
        _stems = new MeshInstance3D
        {
            Name = "AltitudeStems",
            Mesh = _stemMesh,
            Visible = false,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            MaterialOverride = new StandardMaterial3D
            {
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                VertexColorUseAsAlbedo = true,
                Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            },
        };
        AddChild(_stems);

        _hudLayer = new CanvasLayer { Name = "OverviewHud", Layer = 2 };
        AddChild(_hudLayer);

        BuildScreen();

        // The marks: a passive full-rect overlay whose Draw callback paints them at the reprojected
        // screen positions (no custom Control class — the Draw signal keeps this file free of extra
        // Godot script types).
        _selMarker = new Control
        {
            Name = "SelectionMarker",
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _selMarker.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        _selMarker.Draw += DrawSelectionMarker;
        _hudLayer.AddChild(_selMarker);

        // Rubber-band box: same passive-overlay pattern; visible only while a left-drag is live.
        _selBox = new Control
        {
            Name = "SelectionBox",
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _selBox.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        _selBox.Draw += DrawSelectionBox;
        _hudLayer.AddChild(_selBox);
    }

    // The map's name, the panels at the left edge and the order bar. Where they go: HudLayout has the corners.
    private void BuildScreen()
    {
        var defs = GetNode<DefRegistry>("../DefRegistry");
        _net = GetNode<GameNetClient>("../GameNetClient");
        _words = new MapWords(_world, _net, defs);

        _screen = new Control { Visible = false, MouseFilter = Control.MouseFilterEnum.Ignore };
        _screen.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        UiTheme.Apply(_screen);
        _hudLayer.AddChild(_screen);

        var name = new VBoxContainer
        {
            AnchorLeft = 1f,
            AnchorRight = 1f,
            GrowHorizontal = Control.GrowDirection.Begin,
            OffsetRight = -HudLayout.Side,
            OffsetTop = HudLayout.Top - 8f,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        name.AddThemeConstantOverride("separation", 0);
        _sectorName = UiKit.MakeLabel("", UiKit.TextStyle.Title);
        foreach (var label in new[] { UiKit.MakeLabel("Command map", UiKit.TextStyle.Caption), _sectorName })
        {
            label.HorizontalAlignment = HorizontalAlignment.Right;
            name.AddChild(label);
        }
        _screen.AddChild(name);

        _readout = new MapReadout { Position = new Vector2(HudLayout.Side, HudLayout.Top + HudLayout.TopTextHeight + 40f) };
        _screen.AddChild(_readout);

        _bar = new OrderBar
        {
            AnchorLeft = 0.5f,
            AnchorRight = 0.5f,
            AnchorTop = 1f,
            AnchorBottom = 1f,
            OffsetBottom = -36f, // above the arrows at the edge
            OffsetTop = -36f,
            GrowHorizontal = Control.GrowDirection.Both,
            GrowVertical = Control.GrowDirection.Begin,
        };
        _bar.Picked += PickShips;
        _bar.VerbPicked += PickVerb;
        _bar.Released += ReleaseShips;
        PickVerb(OrderVerb.Auto);
        _screen.AddChild(_bar);
    }

    private OrderVerb _verb; // for the next order only

    // ... for a place or a sector.
    private OrderVerb PlaceVerb => OrderVerbs.Resolve(_verb, PilotOrderMessage.KindPoint, friendly: false, pod: false);

    private void PickVerb(OrderVerb verb)
    {
        _verb = verb;
        _bar.SetVerb(verb);
        _untilWords = 0;
    }

    // The verb for an order about this entity: the one picked, if it makes sense there. The server can't tell a
    // teammate's AI ship from an enemy when it words an order to a pilot, so it is settled here.
    private OrderVerb VerbFor(ulong encoded)
    {
        if (GameContent.IsAsteroidFocus(encoded))
            return OrderVerbs.Resolve(_verb, PilotOrderMessage.KindRock, friendly: false, pod: false);
        if (GameContent.IsBaseLock(encoded))
            return OrderVerbs.Resolve(
                _verb,
                PilotOrderMessage.KindBase,
                _world.Bases.Info(GameContent.BaseIdOf(encoded)) is { } b && b.Team == _net!.MyTeam,
                pod: false
            );
        var mate = _world.Ships.FriendlyShipById(encoded);
        bool pod = mate?.IsPod
            ?? _world.Ships.Nodes.TryGetValue(encoded, out var node) && node is RemoteShip { IsPod: true };
        bool ours = mate is not null || encoded == _world.Ships.LocalShip?.ShipId;
        return OrderVerbs.Resolve(_verb, PilotOrderMessage.KindShip, ours, pod);
    }

    private void PickShips(OrderBar.Pick pick)
    {
        _selection.Clear();
        if (pick == OrderBar.Pick.Me && _world.Ships.LocalShip is { } own)
            _selection.Add(own.ShipId);
        else if (pick is OrderBar.Pick.Sector or OrderBar.Pick.Team)
            foreach (var ship in pick == OrderBar.Pick.Team ? _world.Ships.Teammates() : _world.Ships.FriendlyShips())
                if (!ship.IsPod)
                    _selection.Add(ship.ShipId);
        _untilWords = 0;
    }

    // An AI ship goes back to its own judgment, a pilot is told to disregard the order.
    private void ReleaseShips()
    {
        foreach (ulong subject in CommandableSelection())
            SendAndSupersede(subject, targetKind: 255, targetId: 0, sector: 0, pos: Vector3.Zero);
        _bar.ShowSent("", "Orders cancelled");
    }

    // What the panels and the bar say. A few times a second: looking what the mouse is on goes through every rock.
    private void UpdateWords(double delta)
    {
        _untilWords -= delta;
        if (_untilWords > 0)
            return;
        _untilWords = 0.1;

        MapReadout.Panel? ship = _words.OurShip(),
            target = _words.OurTarget();
        _readout.SetPanels([.. new[] { ship, target }.OfType<MapReadout.Panel>()]);
        _readout.Visible = !SidePanel.CoversLeft;

        var own = _world.Ships.LocalShip;
        var subjects = CommandableSelection();
        _bar.SetShips(
            own != null,
            _world.Ships.FriendlyShips().Count(s => !s.IsPod),
            _world.Ships.Teammates().Count(s => !s.IsPod),
            _selection.Count > 0,
            subjects.Count > 0
        );
        if (subjects.Count == 0 && own == null)
        {
            _bar.SetOrder("", "Click a ship to pick who gets the next order", refused: false);
            return;
        }
        MapAim aim = _bar.Covers(_mouse) || SidePanel.HasMouse ? default : AimAt(_cam, _mouse);
        var (who, what, refused) = OrderAt(subjects, aim);
        _bar.SetOrder(
            who,
            what.Length == 0 ? "Right-click where to go or what to go for"
                : refused ? what
                : $"Right-click: {what}",
            refused
        );
    }

    private (string Who, string What, bool Refused) OrderAt(
        System.Collections.Generic.List<ulong> subjects,
        in MapAim aim
    ) =>
        _words.Order(
            subjects,
            _world.Ships.LocalShip is { } own && _selection.Contains(own.ShipId),
            aim,
            aim.Entity != 0 ? VerbFor(aim.Entity) : PlaceVerb,
            aim.Sector is { } sector && Pilot?.CanRipcordTo(sector) == true
        );

    private ShipController? Pilot => _shipController ??= GetNodeOrNull<ShipController>("../ShipController");

    // What a right-click at `point` is about. A ship that is picked itself is only a place: with the picked ones close
    // together on a shared waypoint, the next click there would otherwise mean one of them.
    private MapAim AimAt(Camera3D cam, Vector2 point)
    {
        if (Minimap?.TryClickSector(point, out uint sector) == true)
            return new(Sector: sector);
        if (TryPickEntity(cam, point, out ulong id) && id != _world.Ships.LocalShip?.ShipId && !_selection.Contains(id))
            return new(Entity: id);
        if (GateAt(cam, point) != null)
            return new(Gate: true, Place: true);
        return new(Place: TryGridPoint(cam, point, out _));
    }

    private Minimap? Minimap => _minimap ??= GetNodeOrNull<Minimap>("../Hud/Minimap");

    private void DrawSelectionMarker()
    {
        const float half = 13f; // around the icon, clear of the name under it
        foreach (var (c, col) in _selMarkerDraws)
            UiDraw.Frame(
                _selMarker,
                new Rect2((c - new Vector2(half, half)).Round(), new Vector2(half, half) * 2f),
                new Color(col, 0.85f)
            );

        // Where they were told to go: the same hollow diamond as our own waypoint
        // (TargetMarkers.DrawWaypoint) in amber, and a dashed line from the ship, so that several
        // orders read as "who goes where".
        const float r = 10.4f; // like TargetMarkers' waypoint: IconSize (9) * 1.15
        Color amber = DesignTokens.Warn;
        foreach (var (ship, point, line, glyph) in _orderMarkerDraws)
        {
            if (line)
                Leader(ship, point);
            // Own-ship waypoint entries draw the leader line only: their destination is already
            // marked by the pale waypoint diamond (TargetMarkers.DrawWaypoint).
            if (!glyph)
                continue;
            UiDraw.HollowDiamondMarker(_selMarker, point, r, amber, "Order", UiFonts.Regular, HudDraw.TagSize);
        }

        // The rocks selected constructors and miners are sent to: a diamond + "Build"/"Mine" tag
        // over the rock when it's on screen, or an edge arrow pointing the way when it's off-screen /
        // behind — the same on-screen/edge treatment the flight-HUD nav waypoint uses. A faint leader
        // line ties it back to the drone whenever the drone is itself drawable.
        Vector2 vp = _selMarker.Size;
        var rockOnScreen = new Rect2(Vector2.Zero, vp).Grow(-RockEdgeMargin);
        foreach (var (ship, rock, shipOn, rockBehind, build) in _rockMarkerDraws)
        {
            if (!rockBehind && rockOnScreen.HasPoint(rock))
            {
                if (shipOn)
                    Leader(ship, rock);
                string mtag = build ? "Build" : "Mine";
                UiDraw.HollowDiamondMarker(_selMarker, rock, r, amber, mtag, UiFonts.Regular, HudDraw.TagSize);
            }
            else
            {
                (Vector2 edge, Vector2 dir) = UiDraw.ClampToEdge(rock, vp, RockEdgeMargin);
                if (shipOn)
                    Leader(ship, edge);
                UiDraw.DrawEdgeArrow(_selMarker, edge, dir, RockArrowSize, amber);
            }
        }

        void Leader(Vector2 from, Vector2 to) => _selMarker.DrawDashedLine(from, to, new Color(amber, 0.45f), 1f, 6f);
    }

    private const float RockEdgeMargin = RockArrowSize; // of the off-screen rock-order arrow: its tip touches the viewport edge
    private const float RockArrowSize = 10f; // off-screen rock-order-arrow half-extent (px)

    private void DrawSelectionBox()
    {
        var rect = new Rect2(_leftPressPos, _boxEnd - _leftPressPos).Abs();
        _selBox.DrawRect(rect, new Color(DesignTokens.TextHi, 0.05f));
        UiDraw.Frame(_selBox, rect, new Color(DesignTokens.TextHi, 0.6f));
    }

    private void UpdateSectorNameLabel() => _sectorName.Text = _world.SectorName(_world.ViewSector);

    public override void _Process(double delta)
    {
        // Escape menu owns input while it's stacked over the map: freeze the F3 toggle and all
        // orbit/zoom so the map just sits behind the menu until it's dismissed.
        if (EscapeMenu.Active)
            return;

        // Polled, and by its edge.
        bool f3 = !InputGate.Typing(this) && !SettingsDialog.Active && Input.IsActionPressed(InputNames.ScreenMap);
        if (MatchFinale.Active)
        {
            if (Active)
                Close(); // the last garrison is blowing up on the main camera
        }
        else if (f3 && !_f3Held)
            Toggle();
        _f3Held = f3;

        if (!Active)
        {
            // Cursor-free flight (Esc released the cursor): the same selection machinery runs, but
            // reprojected through the flight CHASE camera so box-selected units get their
            // frames on the HUD. When the cursor is re-captured / a modal takes over, hide the
            // markers (the transient group is collapsed on re-capture — see RecaptureFromFlight).
            if (FlightCommandContext)
                UpdateSelectionMarker(_chaseCam);
            else
            {
                _boxSelecting = _boxDragging = false;
                _selMarker.Visible = false;
                _selBox.Visible = false;
            }
            return;
        }

        // View sector changed (warp, or a minimap click): rebuild the grid to its size.
        float radius = _world.ViewSectorRadius;
        if (radius > 0f && !Mathf.IsEqualApprox(radius, _gridRadius))
        {
            BuildGrid(radius);
            UpdateSectorNameLabel();
        }

        HandleKeys(delta);
        PlaceCamera();
        UpdateGridLod();
        RebuildStems();
        UpdateSelectionMarker(_cam);
        UpdateWords(delta);
    }

    // Revalidate the selection each frame and reproject a frame around each entity. Bright =
    // a friendly ship, ours included (a right-click commands teammates, or engages our own
    // autopilot); dim = anything else (informational selection). Friendly SHIPS stay
    // selected while the commander views OTHER
    // sectors (that's how cross-sector orders are issued: select, view a sector, right-click) —
    // they just don't draw until their sector is on screen. Only genuinely-despawned ships and
    // out-of-view informational entities (bases/rocks/enemies) are pruned.
    private void UpdateSelectionMarker(Camera3D cam)
    {
        // Dismiss commander goto markers on arrival: once the unit reaches its mark (the shared
        // waypoint arrive band) the marker's job is done (miners then swing off to a rock, pigs
        // hold — the stale diamond would otherwise linger forever). Only measurable while the
        // destination sector is the one being viewed, which is also the only time it draws.
        if (_orderedPoints.Count > 0)
            foreach (var s in _world.Ships.FriendlyShips())
                if (
                    _orderedPoints.TryGetValue(s.ShipId, out var d)
                    && d.Sector == _world.ViewSector
                    && TargetMarkers.ReachedWaypoint(s.GlobalPosition, d.Pos)
                )
                    _orderedPoints.Remove(s.ShipId);

        _selMarkerDraws.Clear();
        _orderMarkerDraws.Clear();
        _rockMarkerDraws.Clear();
        Vector2 vp = GetViewport().GetVisibleRect().Size;
        ulong ownId = _world.Ships.LocalShip?.ShipId ?? 0;
        for (int i = _selection.Count - 1; i >= 0; i--)
        {
            ulong id = _selection[i];
            bool inView = TryResolveEntity(id, out Vector3 pos, out bool commandable);
            bool liveShip = IsLiveShip(id);
            if (!inView && !liveShip)
            {
                _selection.RemoveAt(i); // despawned ship / out-of-view informational entity
                continue;
            }
            bool shipDrawable = inView && !cam.IsPositionBehind(pos);
            // Ordered destination for this unit (pigs AND miners): drawn while it's selected and
            // its destination sector is the one on screen — INDEPENDENT of where the unit itself
            // currently is (a cross-sector order shows its mark before the unit gets there).
            // Points are sector-local == render coords (sectors are origin-centered).
            if (
                _orderedPoints.TryGetValue(id, out var dest)
                && dest.Sector == _world.ViewSector
                && !cam.IsPositionBehind(dest.Pos)
            )
                _orderMarkerDraws.Add(
                    (
                        shipDrawable ? cam.UnprojectPosition(pos) : Vector2.Zero,
                        cam.UnprojectPosition(dest.Pos),
                        shipDrawable,
                        true
                    )
                );
            // Own ship: its F3 waypoint is the analog of a commander goto — draw the SAME
            // leader line to it (the pale waypoint diamond already marks the endpoint, so no glyph).
            else if (
                id == ownId
                && ownId != 0
                && shipDrawable
                && TargetMarkers.Waypoint is (true, var wSector, var wPos)
                && wSector == _world.ViewSector
                && !cam.IsPositionBehind(wPos)
            )
                _orderMarkerDraws.Add((cam.UnprojectPosition(pos), cam.UnprojectPosition(wPos), true, false));
            // Rock-order waypoint: a selected CONSTRUCTOR (ordered to build on a rock) or MINER
            // (ordered to mine one) gets a yellow diamond (or an edge arrow, when the rock is
            // off-screen/behind) pointing the way, plus a leader line from the drone. Dropped once
            // the order is fulfilled — construction begins, or the miner's beam lands on the ordered
            // rock — or the subject stops being a constructor/miner. Anchored on the rock, so it
            // draws even while the drone itself is off-screen.
            if (_orderedRocks.TryGetValue(id, out ulong orderedRockId))
            {
                var subject = _world.Ships.FriendlyShipById(id);
                bool build = subject is { IsConstructor: true };
                bool fulfilled = build
                    ? _world.IsRockUnderConstruction(orderedRockId)
                    : _world.Mining.IsMinerHarvesting(id, orderedRockId);
                if (fulfilled || subject is not ({ IsConstructor: true } or { IsMiner: true }))
                    _orderedRocks.Remove(id);
                else if (TryResolveRock(orderedRockId, out Vector3 rockPos))
                {
                    bool rockBehind = cam.IsPositionBehind(rockPos);
                    Vector2 rsp = cam.UnprojectPosition(rockPos);
                    if (rockBehind)
                        rsp = vp - rsp; // flip a behind-camera point to the opposite side for edge-clamping
                    _rockMarkerDraws.Add(
                        (shipDrawable ? cam.UnprojectPosition(pos) : Vector2.Zero, rsp, shipDrawable, rockBehind, build)
                    );
                }
            }
            if (!shipDrawable)
                continue; // still selected, just not drawable this frame
            _selMarkerDraws.Add((cam.UnprojectPosition(pos), commandable ? DesignTokens.TextHi : DesignTokens.Text2));
        }
        _selMarker.Visible = _selMarkerDraws.Count > 0 || _orderMarkerDraws.Count > 0 || _rockMarkerDraws.Count > 0;
        if (_selMarker.Visible)
            _selMarker.QueueRedraw();
    }

    // Replace the whole selection with one entity (0 = clear) — the plain-click path.
    private static void SelectOnly(ulong encoded)
    {
        _selection.Clear();
        if (encoded != 0)
            _selection.Add(encoded);
    }

    // Shift-click: toggle a commandable ship in/out of the set. Adding displaces any
    // non-commandable lone entry (base/rock/enemy) so the set stays orderable.
    private void ToggleSelect(ulong encoded)
    {
        if (_selection.Remove(encoded))
            return;
        _selection.RemoveAll(id => !IsLiveShip(id));
        _selection.Add(encoded);
    }

    // Prune dead ids, then return the commandable subset in click order — the order subjects.
    // World-wide, NOT view-filtered: units stay commandable while the commander views another
    // sector (select in one sector, click a different sector, order there).
    private System.Collections.Generic.List<ulong> CommandableSelection()
    {
        var subjects = new System.Collections.Generic.List<ulong>();
        for (int i = _selection.Count - 1; i >= 0; i--)
        {
            if (IsLiveCommandable(_selection[i]))
                subjects.Add(_selection[i]);
            else if (!IsLiveShip(_selection[i]) && !TryResolveEntity(_selection[i], out _, out _))
                _selection.RemoveAt(i); // neither a live ship nor a view-resolvable entity — gone
        }
        subjects.Reverse();
        return subjects;
    }

    // A live friendly SHIP anywhere in the world (not view-filtered) — the cross-sector order
    // SUBJECT test. Base/rock flag bits are never ships; the local ship is naturally excluded
    // (you command your own ship via autopilot, never a MsgOrder), so it never joins the fan-out.
    private bool IsLiveCommandable(ulong encoded) =>
        !GameContent.IsBaseLock(encoded)
        && !GameContent.IsAsteroidFocus(encoded)
        && _world.Ships.FriendlyShipById(encoded) != null;

    // A selection-surviving friendly ship: an order subject OR our own ship. Broader than
    // IsLiveCommandable — the own ship is kept in a mixed selection and across sector views (so it
    // reads as part of the group), but stays OUT of the order fan-out via IsLiveCommandable above.
    private bool IsLiveShip(ulong encoded) =>
        IsLiveCommandable(encoded) || (_world.Ships.LocalShip is { } ls && ls.ShipId == encoded);

    // The local (own) ship as an F3-selectable entity: id + world position, but only while its
    // sector is the one on screen. Every sector is origin-centered, so projecting the own ship
    // against a different sector's grid would misplace it — the same gate FriendlyShips applies via
    // node visibility. The own ship is a PredictionController, absent from FriendlyShips/-ById, so
    // the commander selection paths must fold it in explicitly.
    private bool TryLocalShip(out ulong id, out Vector3 pos)
    {
        id = 0;
        pos = default;
        if (_world.Ships.LocalShip is not { } local || _world.ViewSector != _world.LocalSector)
            return false;
        id = local.ShipId;
        pos = local.GlobalPosition;
        return true;
    }

    // Resolve an encoded id to its live world position via the same sector-filtered accessors the
    // pick uses. `commandable` = a friendly ship that is not our own (an order subject).
    private bool TryResolveEntity(ulong encoded, out Vector3 pos, out bool commandable)
    {
        pos = default;
        commandable = false;
        if (GameContent.IsBaseLock(encoded))
        {
            ulong baseId = GameContent.BaseIdOf(encoded);
            foreach (var (id, p, _) in _world.Bases.AllVisible())
                if (id == baseId)
                {
                    pos = p;
                    return true;
                }
            return false;
        }
        if (GameContent.IsAsteroidFocus(encoded))
        {
            ulong rockId = GameContent.AsteroidIdOf(encoded);
            foreach (var (id, node) in _world.Asteroids.InView())
                if (id == rockId)
                {
                    pos = node.GlobalPosition;
                    return true;
                }
            return false;
        }
        foreach (var s in _world.Ships.FriendlyShips())
            if (s.ShipId == encoded)
            {
                pos = s.GlobalPosition;
                commandable = true; // FriendlyShips never contains the local ship
                return true;
            }
        // The own ship (a PredictionController) resolves here — gold bracket like a friendly, but
        // NOT an order subject (IsLiveCommandable stays false for it; right-click falls to autopilot).
        if (TryLocalShip(out ulong localId, out Vector3 localPos) && localId == encoded)
        {
            pos = localPos;
            commandable = true;
            return true;
        }
        foreach (var s in _world.Ships.EnemyShips())
            if (s.ShipId == encoded)
            {
                pos = s.GlobalPosition;
                return true;
            }
        return false;
    }

    // Resolve a raw rock id to its world position via the same view-filtered accessor the pick uses
    // (sectors are origin-centered, so this is only valid — and only returns true — while the rock's
    // sector is the one on screen). Used to place the yellow rock-order waypoint.
    private bool TryResolveRock(ulong rockId, out Vector3 pos)
    {
        foreach (var (id, node) in _world.Asteroids.InView())
            if (id == rockId)
            {
                pos = node.GlobalPosition;
                return true;
            }
        pos = default;
        return false;
    }

    // Rebuild the altitude stems from the live entity positions. One vertical line
    // per ship/base from its world position to its foot on the grid plane (Y = sector
    // center Y), plus a small cross at the foot so the base point reads where it meets the
    // plane. Matches the set of entities the HUD indicators mark (ships + bases); asteroids
    // are deliberately excluded — there can be thousands and they'd bury the map.
    private void RebuildStems()
    {
        _stemPoints.Clear();
        if (TryLocalShip(out _, out var localPos))
            _stemPoints.Add((localPos, _world.Ships.LocalShip!.Team));
        foreach (var s in _world.Ships.FriendlyShips())
            _stemPoints.Add((s.GlobalPosition, s.Team));
        foreach (var s in _world.Ships.EnemyShips())
            _stemPoints.Add((s.GlobalPosition, s.Team));
        foreach (var (pos, team, _, _) in _world.Bases.Visible())
            _stemPoints.Add((pos, team));

        // ClearSurfaces then SurfaceEnd with zero verts logs an error, so bail when empty.
        _stemMesh.ClearSurfaces();
        if (_stemPoints.Count == 0)
            return;

        float planeY = _world.ViewSectorCenter.Y;
        _stemMesh.SurfaceBegin(Mesh.PrimitiveType.Lines);
        foreach (var (p, team) in _stemPoints)
        {
            var color = new Color(DesignTokens.Faction(team), StemAlpha);
            var foot = new Vector3(p.X, planeY, p.Z);
            StemLine(p, foot, color);
            StemLine(foot + new Vector3(-StemFootTick, 0f, 0f), foot + new Vector3(StemFootTick, 0f, 0f), color);
            StemLine(foot + new Vector3(0f, 0f, -StemFootTick), foot + new Vector3(0f, 0f, StemFootTick), color);
        }
        _stemMesh.SurfaceEnd();
    }

    private void StemLine(Vector3 a, Vector3 b, Color color)
    {
        _stemMesh.SurfaceSetColor(color);
        _stemMesh.SurfaceAddVertex(a);
        _stemMesh.SurfaceSetColor(color);
        _stemMesh.SurfaceAddVertex(b);
    }

    // Feed the grid shader the world-units-per-pixel for the CURRENT ZOOM (measured at
    // the focus plane from the camera distance), so the sub-grid LOD is a pure function
    // of zoom — uniform across the plane, not per-fragment / camera-distance based.
    private void UpdateGridLod()
    {
        if (_grid.MaterialOverride is not ShaderMaterial mat)
            return;
        float viewH = Mathf.Max(GetViewport().GetVisibleRect().Size.Y, 1f);
        float pw = 2f * _dist * Mathf.Tan(Mathf.DegToRad(Fov) * 0.5f) / viewH;
        mat.SetShaderParameter("lod_pw", pw);
    }

    private void Toggle()
    {
        if (Active)
            Close();
        else
            Open();
    }

    // Open the sector map from outside the F3 poll (e.g. the docked shell's Map button). No-op if
    // it's already up or there's no sector data yet — same guards as the F3 toggle / Open().
    public static void RequestOpen()
    {
        if (!Active)
            _instance?.Open();
    }

    private void Open()
    {
        float radius = _world.LocalSectorRadius;
        if (radius <= 0f)
            return; // no sector data yet — nothing to show

        BuildGrid(radius);
        // Start viewing the local sector. Launched → frame the player, zoomed in close so they can spin
        // around their own ship. Pre-launch / spectating (no own ship) → zoom-to-FIT the whole sector
        // exactly like SwitchView's non-local branch, so a big home sector doesn't open zoomed-in (a
        // fixed 700 on a large sector makes panning feel sluggish, since a drag covers little ground).
        _world.SetViewSector(null);
        if (_world.Ships.LocalShip is { } ship)
        {
            _target = ship.GlobalPosition;
            _dist = Mathf.Min(700f, radius);
        }
        else
        {
            _target = _world.ViewSectorCenter;
            _dist = Mathf.Clamp(radius * 1.5f, MinDist, radius * 3f);
        }
        _yawDeg = DefaultYawDeg;
        _pitchDeg = DefaultPitchDeg;

        Active = true;
        _grid.Visible = true;
        _stems.Visible = true;
        _screen.Visible = true;
        _untilWords = 0;
        _cam.Current = true;
        Input.MouseMode = Input.MouseModeEnum.Visible; // free the cursor for dragging
        PlaceCamera();
        UpdateSectorNameLabel();
    }

    private void Close()
    {
        Active = false;
        PickVerb(OrderVerb.Auto); // orders from the cockpit have no bar to show another
        _selection.Clear();
        _selMarker.Visible = false;
        _selBox.Visible = false;
        _grid.Visible = false;
        _stems.Visible = false;
        _screen.Visible = false;
        _orbitDrag = _panDrag = _boxSelecting = _boxDragging = _leftDown = _rightDown = false;
        _world.SetViewSector(null); // restore the local-sector view for normal flight
        _chaseCam.Current = true;
        // Recapture for mouse-look if we're back to flying; ShipController otherwise
        // leaves the cursor free for the spawn menu.
        if (_world.Ships.LocalShip != null)
            Input.MouseMode = Input.MouseModeEnum.Captured;
    }

    // Place the perspective camera on an orbit sphere around the target. Distance
    // drives zoom (dolly in/out).
    private void PlaceCamera()
    {
        float yaw = Mathf.DegToRad(_yawDeg);
        float pitch = Mathf.DegToRad(_pitchDeg);
        var dir = new Vector3(Mathf.Cos(pitch) * Mathf.Sin(yaw), Mathf.Sin(pitch), Mathf.Cos(pitch) * Mathf.Cos(yaw));
        _cam.GlobalPosition = _target + dir * _dist;
        _cam.LookAt(_target, Vector3.Up);
    }

    private void HandleKeys(double delta)
    {
        float d = KeyOrbitPerSec * (float)delta;
        if (Input.IsPhysicalKeyPressed(Key.Left))
            _yawDeg -= d;
        if (Input.IsPhysicalKeyPressed(Key.Right))
            _yawDeg += d;
        if (Input.IsPhysicalKeyPressed(Key.Up))
            _pitchDeg += d;
        if (Input.IsPhysicalKeyPressed(Key.Down))
            _pitchDeg -= d;
        _pitchDeg = Mathf.Clamp(_pitchDeg, PitchMin, PitchMax);

        if (Input.IsPhysicalKeyPressed(Key.Equal) || Input.IsPhysicalKeyPressed(Key.KpAdd))
            Zoom(1f / Mathf.Pow(ZoomStep, (float)delta * 8f));
        if (Input.IsPhysicalKeyPressed(Key.Minus) || Input.IsPhysicalKeyPressed(Key.KpSubtract))
            Zoom(Mathf.Pow(ZoomStep, (float)delta * 8f));
    }

    // Mouse + trackpad. Use _Input (not _UnhandledInput) so HUD Controls can't eat
    // the wheel/gesture events before they reach us.
    public override void _Input(InputEvent @event)
    {
        if (EscapeMenu.Active)
            return;
        if (@event is InputEventMouse mouse)
            _mouse = mouse.Position;
        if (
            (SidePanel.HasMouse || _bar.Covers(_mouse))
            && @event is InputEventMouseButton { Pressed: true } or InputEventGesture
        )
            return;
        if (SidePanel.Shown && @event is InputEventKey { Keycode: Key.Escape })
            return; // closes the panel

        // Not in the F3 map: with the cursor freed (Esc, but no escape menu) the same select/command
        // gestures run in the cockpit — left-drag box-select, shift-click toggle, right-click order —
        // projected through the flight chase camera. A plain left-click re-locks the cursor. See
        // HandleFlightInput. While the cursor is captured (normal mouse-look) none of this fires.
        if (!Active)
        {
            if (FlightCommandContext)
                HandleFlightInput(@event);
            return;
        }

        switch (@event)
        {
            // Esc from the map: exit F3 (same as toggling F3 off), dropping back to flight / the
            // docked shell. Cancel any live drag first so a stale box/orbit gesture can't resume,
            // then close. (The escape menu is still reachable with Esc once the map is closed.)
            case InputEventKey { Keycode: Key.Escape, Pressed: true, Echo: false }:
                _orbitDrag = _panDrag = _boxSelecting = _boxDragging = false;
                _selBox.Visible = false;
                Close();
                GetViewport().SetInputAsHandled();
                break;

            case InputEventMouseButton mb:
                switch (mb.ButtonIndex)
                {
                    case MouseButton.WheelUp:
                        if (mb.Pressed)
                            ZoomAt(1f / ZoomStep, mb.Position);
                        break;
                    case MouseButton.WheelDown:
                        if (mb.Pressed)
                            ZoomAt(ZoomStep, mb.Position);
                        break;
                    case MouseButton.Left:
                        if (mb.Pressed)
                        {
                            _leftDown = true;
                            _leftPressPos = mb.Position;
                            // A click on the minimap retargets the view sector instead of orbiting /
                            // picking; flag it so the release doesn't also pick a target.
                            _leftMinimap = TryMinimapClick(mb.Position);
                            // Shift+drag pans; a plain drag arms the rubber-band box (drawn only
                            // once the cursor moves past ClickMovePx so a click never flashes it).
                            // Orbit lives on right-drag.
                            _panDrag = !_leftMinimap && mb.ShiftPressed;
                            _boxSelecting = !_leftMinimap && !mb.ShiftPressed;
                            _boxEnd = mb.Position;
                        }
                        else if (_leftDown)
                        {
                            _leftDown = _panDrag = false;
                            bool wasBox = _boxDragging;
                            _boxSelecting = _boxDragging = false;
                            _selBox.Visible = false;
                            if (wasBox)
                                // Drag past the click threshold = box select the friendlies inside.
                                FinalizeBoxSelect(_cam, _leftPressPos, mb.Position);
                            // Release close to the press (and not a minimap click) = a click:
                            // select a target / drop a waypoint (LEFT = no engage); with shift,
                            // toggle a ship in/out of the multi-selection.
                            else if (!_leftMinimap && (mb.Position - _leftPressPos).Length() < ClickMovePx)
                                HandleMapClick(_cam, mb.Position, engage: false, additive: mb.ShiftPressed);
                        }
                        break;
                    case MouseButton.Middle:
                        _panDrag = mb.Pressed;
                        break;
                    case MouseButton.Right:
                        _orbitDrag = mb.Pressed;
                        if (mb.Pressed)
                            _rightPressPos = mb.Position;
                        else if (_rightDown && (mb.Position - _rightPressPos).Length() < ClickMovePx)
                        {
                            // RIGHT click (not an orbit drag): same resolution as left, then engage.
                            SaySent(mb.Position);
                            HandleMapClick(_cam, mb.Position, engage: true);
                        }
                        _rightDown = mb.Pressed;
                        break;
                }
                break;

            case InputEventMouseMotion motion:
                if (_panDrag)
                    Pan(motion.Relative);
                else if (_orbitDrag)
                    Orbit(motion.Relative);
                else if (_boxSelecting)
                {
                    _boxEnd = motion.Position;
                    if (!_boxDragging && (_boxEnd - _leftPressPos).Length() >= ClickMovePx)
                    {
                        _boxDragging = true;
                        _selBox.Visible = true;
                    }
                    if (_boxDragging)
                        _selBox.QueueRedraw();
                }
                break;

            // Apple trackpad: pinch to zoom.
            case InputEventMagnifyGesture mag:
                ZoomAt(1f / mag.Factor, mag.Position);
                break;

            // Apple trackpad: two-finger drag orbits (shift to pan). The gesture carries no finger
            // count and macOS keeps three-finger swipes for itself, so a modifier tells the two apart.
            case InputEventPanGesture pan:
                if (Input.IsKeyPressed(Key.Shift))
                    Pan(-pan.Delta * GesturePanScale);
                else
                    Orbit(pan.Delta * GestureOrbitScale);
                break;
        }
    }

    // The order a right-click there is about to give, in the bar. An order the ships would refuse stays a warning.
    private void SaySent(Vector2 point)
    {
        var subjects = CommandableSelection();
        if (subjects.Count == 0 && _world.Ships.LocalShip == null)
            return;
        var (who, what, refused) = OrderAt(subjects, AimAt(_cam, point));
        if (!refused && what.Length > 0)
            _bar.ShowSent(who, char.ToUpperInvariant(what[0]) + what[1..]);
    }

    // If the point falls on a minimap sector node, switch the overview to that sector.
    private bool TryMinimapClick(Vector2 point)
    {
        if (Minimap?.TryClickSector(point, out uint sector) == true)
        {
            SwitchView(sector);
            return true;
        }
        return false;
    }

    // Retarget the overview to a sector. Frames the local ship when it's our own sector,
    // otherwise frames the whole sector (the orbit angle is kept).
    private void SwitchView(uint sector)
    {
        _world.SetViewSector(sector);
        float r = _world.ViewSectorRadius;
        if (r <= 0f)
            return;
        BuildGrid(r);
        UpdateSectorNameLabel();
        if (sector == _world.LocalSector && _world.Ships.LocalShip != null)
        {
            _target = _world.Ships.LocalShip.GlobalPosition;
            _dist = Mathf.Min(700f, r);
        }
        else
        {
            _target = _world.ViewSectorCenter;
            _dist = Mathf.Clamp(r * 1.5f, MinDist, r * 3f);
        }
    }

    // Resolve a map click in the VIEWED sector. Minimap keeps precedence: a LEFT click on a
    // minimap sector retargets the view (same as a left press); a RIGHT click on one orders units
    // to that sector — the selected command group if any, otherwise our own ship (autopilot + idle).
    //
    // LEFT click: SELECT whatever was hit (any entity — friendly, enemy, base, rock; an entity
    // hit also sets the Tab focus); a miss just DESELECTS — left click never drops waypoints
    // (waypoints live on right-click, which engages our own autopilot at them). With SHIFT
    // (additive), toggle a friendly ship in/out of the multi-selection instead — never touching
    // focus, and a miss keeps the set intact.
    //
    // RIGHT click: with friendly ships SELECTED, command them — send each teammate a MsgOrder
    // naming whatever was right-clicked (the server infers attack vs go-to). A click that lands on a
    // ship already in the selection is a MOVE to that spot, not a target. The OWN ship rides in the
    // same selection but is steered by autopilot rather than a MsgOrder, so it's sent to the same
    // target in parallel (ApplyOwnShipRightClick) — a mixed "me + teammates" order moves everyone
    // together. With nothing (or only our own ship) selected this reduces to the legacy
    // focus/waypoint + engage-own-autopilot path.
    private void HandleMapClick(Camera3D cam, Vector2 point, bool engage, bool additive = false)
    {
        ulong ownId = _world.Ships.LocalShip?.ShipId ?? 0;

        // Minimap precedence (covers the right-click path; left already gated on press).
        // LEFT click on a sector node views it; RIGHT click sends units there — see IssueSectorOrder
        // for the teammate SECTOR order / own-ship autopilot split.
        if (Minimap?.TryClickSector(point, out uint mapSector) == true)
        {
            if (engage && IssueSectorOrder(mapSector, ownId))
                return;
            // A LEFT (non-engage) minimap click, or a RIGHT click while not launched and nothing
            // selected, only retargets the F3 view; in cursor-free flight the map isn't open, so a
            // left-click there does nothing (orders go through the engage path above).
            if (Active)
                SwitchView(mapSector);
            return;
        }

        bool picked = TryPickEntity(cam, point, out ulong encoded);

        // A right-click that lands on a ship already in the selection (our own or a selected
        // teammate) is a MOVE, not a target — it redirects the group to that spot. Without this,
        // ships clustering on a shared waypoint make the next right-click land on one of their hulls
        // inside the pick radius, which would otherwise read as "retarget onto that unit". Left-click
        // selection still uses the raw pick, so ships stay box-/shift-selectable.
        bool pickedTarget = picked && encoded != ownId && !_selection.Contains(encoded);

        if (!engage)
        {
            if (additive)
            {
                if (picked && TryResolveEntity(encoded, out _, out bool c) && c)
                    ToggleSelect(encoded);
                return;
            }
            // Click-away deselects; so does re-clicking the sole selected entity (in-place toggle
            // off). Clicking one ship of a multi-selection narrows to it first, then deselects.
            bool toggleOff = picked && _selection.Count == 1 && _selection[0] == encoded;
            SelectOnly(picked && !toggleOff ? encoded : 0);
            if (picked)
            {
                TargetMarkers.SetFocus(encoded);
                TargetMarkers.ClearWaypoint(); // a picked target supersedes any dropped waypoint
            }
            return;
        }

        // RIGHT click while commanding selected friendly ships: never touches focus/own autopilot.
        // One MsgOrder frame per subject — the wire carries a single subject, so a group order is
        // a client-side fan-out; the server validates and applies each independently.
        var subjects = CommandableSelection();
        if (subjects.Count > 0)
        {
            // Fan the same click out to our own ship (autopilot, not a MsgOrder) when it rides along
            // — but only once the group order actually dispatched (IssueEntityOrder returns false,
            // skipping this too, when GameNetClient couldn't be resolved).
            if (IssueEntityOrder(cam, point, subjects, pickedTarget, encoded) && ownId != 0 && _selection.Contains(ownId))
                ApplyOwnShipRightClick(cam, pickedTarget, encoded, point);
            return;
        }

        // Nothing (or only our own ship) selected: the legacy focus/waypoint + engage-own-autopilot.
        ApplyOwnShipRightClick(cam, pickedTarget, encoded, point);
    }

    // Right-click on a minimap sector node: teammates get a SECTOR order (targetKind 4) — combat
    // drones go through the aleph and hold just inside (never a run at the sector center), miners
    // prospect-patrol the sector until helium-3 turns up. No CMD waypoint marker is recorded — the
    // stop point is decided server-side (wherever the unit enters), so any client-drawn diamond
    // would lie. Our own ship gets the autopilot analog (OrderOwnShipToSector): a cross-sector nav
    // waypoint that multi-hops the gates there and warps through, then idles on arrival. That's also
    // the path taken with NOTHING selected — the common "send me over there" case — so a right-click
    // on a sector commands the ship rather than just changing the view (handled by the caller).
    // Returns true when the click was fully handled (caller should return without falling through to
    // SwitchView); false when nothing was selected/launched and the caller should fall through.
    private bool IssueSectorOrder(uint mapSector, ulong ownId)
    {
        bool ownSelected = ownId != 0 && _selection.Contains(ownId);
        var group = CommandableSelection();
        if (group.Count > 0 || ownSelected)
        {
            _net ??= GetNodeOrNull<GameNetClient>("../GameNetClient");
            if (_net != null)
                foreach (ulong subject in group)
                    SendAndSupersede(
                        subject,
                        targetKind: 4,
                        targetId: 0,
                        sector: mapSector,
                        pos: Vector3.Zero,
                        verb: PlaceVerb
                    );
            PickVerb(OrderVerb.Auto);
            if (ownSelected)
                OrderOwnShipToSector(mapSector);
            return true;
        }
        // Nothing selected but LAUNCHED: a right-click sends our OWN ship to autopilot to that
        // sector and idle on arrival (OrderOwnShipToSector's kind-3 cross-sector waypoint at the
        // sector centre). It deliberately does NOT retarget the F3 view — viewing a sector is the
        // LEFT-click gesture (TryMinimapClick on press). Pre-launch / spectating (no own ship) falls
        // through to SwitchView so the map is still explorable by right-click.
        if (ownId != 0)
        {
            OrderOwnShipToSector(mapSector);
            return true;
        }
        return false;
    }

    // RIGHT click while commanding selected friendly ships (a picked entity target, or an empty-grid
    // move point) — never touches focus/own autopilot, that's the caller's job via
    // ApplyOwnShipRightClick. Returns false (no orders sent) when GameNetClient couldn't be resolved,
    // so the caller can skip fanning the click out to our own ship too, matching prior behavior.
    private bool IssueEntityOrder(
        Camera3D cam,
        Vector2 point,
        System.Collections.Generic.List<ulong> subjects,
        bool pickedTarget,
        ulong encoded
    )
    {
        _net ??= GetNodeOrNull<GameNetClient>("../GameNetClient");
        if (_net is null)
            return false;
        if (pickedTarget)
        {
            // Strip the entity-kind flags into the wire's (kind, raw id) pair — same contract
            // as SetAutopilot (the server disambiguates by kind, never by flag bits).
            (byte kind, ulong id) =
                GameContent.IsBaseLock(encoded) ? ((byte)1, GameContent.BaseIdOf(encoded))
                : GameContent.IsAsteroidFocus(encoded) ? ((byte)2, GameContent.AsteroidIdOf(encoded))
                : ((byte)0, encoded);
            var verb = VerbFor(encoded);
            foreach (ulong subject in subjects)
            {
                // A rock order on a constructor ("build here") or miner ("mine here"): remember the
                // rock so a yellow Build/Mine waypoint points the way while it's selected. Any other
                // entity target (or other subject type) clears the rock intent.
                ulong? rock =
                    kind == 2 && _world.Ships.FriendlyShipById(subject) is { IsConstructor: true } or { IsMiner: true }
                        ? id
                        : null;
                SendAndSupersede(subject, kind, id, sector: 0, pos: Vector3.Zero, newRock: rock, verb: verb);
            }
        }
        else
        {
            // A layer ordered onto a gate closes or guards it (the server picks the spot), so it is sent the gate's
            // own position; anyone else goes to the point on the grid.
            Vector3? grid = TryGridPoint(cam, point, out Vector3 world) ? world : null;
            Vector3? gate = GateAt(cam, point);
            foreach (ulong subject in subjects)
                if ((IsLayer(subject) ? gate ?? grid : grid) is { } to)
                    SendAndSupersede(
                        subject,
                        targetKind: 3,
                        targetId: 0,
                        sector: _world.ViewSector,
                        pos: to,
                        newPoint: (_world.ViewSector, to),
                        verb: PlaceVerb
                    );
        }
        PickVerb(OrderVerb.Auto);
        return true;
    }

    // One of our drones that lays a minefield or a tower?
    private bool IsLayer(ulong shipId) =>
        _world.TeamState.DroneIndexForShip(shipId) is byte drone
        && GetNodeOrNull<DefRegistry>("../DefRegistry")?.GetDrone(drone)?.Product == BuildProduct.Layer;

    // The gate under the cursor, if there is one.
    private Vector3? GateAt(Camera3D cam, Vector2 point)
    {
        Vector3? best = null;
        float bestSq = PickRadiusPx * PickRadiusPx;
        foreach (var (pos, _, _) in _world.Alephs.Visible())
        {
            if (cam.IsPositionBehind(pos))
                continue;
            float sq = (cam.UnprojectPosition(pos) - point).LengthSquared();
            if (sq < bestSq)
                (best, bestSq) = (pos, sq);
        }
        return best;
    }

    // Send one MsgOrder frame to `subject` and update its client-side ordered-point/rock intent
    // bookkeeping to match: any prior point/rock intent is superseded (cleared) unless the caller
    // supplies a replacement via `newPoint`/`newRock`. Centralizes the "SendOrder + intent cleanup"
    // repeated by all three HandleMapClick fan-out loops (sector, entity, point) so the emitted
    // MsgOrder sequence and intent bookkeeping stay in one place.
    private void SendAndSupersede(
        ulong subject,
        byte targetKind,
        ulong targetId,
        uint sector,
        Vector3 pos,
        (uint Sector, Vector3 Pos)? newPoint = null,
        ulong? newRock = null,
        OrderVerb verb = OrderVerb.Auto
    )
    {
        _net!.SendOrder(subject, targetKind, targetId, sector, pos, verb);
        if (newPoint is { } point)
            _orderedPoints[subject] = point;
        else
            _orderedPoints.Remove(subject);
        if (newRock is { } rock)
            _orderedRocks[subject] = rock;
        else
            _orderedRocks.Remove(subject);
    }

    // Apply the local-ship half of a right-click to our OWN ship — it's never a MsgOrder subject,
    // we steer it with autopilot. Mirrors the legacy right-click: an entity becomes the focus, an
    // empty-grid point becomes a waypoint, then autopilot engages toward it. EngageAutopilot is a
    // no-op until we're actually launched, so this is safe to call pre-launch too.
    private void ApplyOwnShipRightClick(Camera3D cam, bool picked, ulong encoded, Vector2 point)
    {
        _shipController ??= GetNodeOrNull<ShipController>("../ShipController");
        if (picked)
        {
            TargetMarkers.SetFocus(encoded);
            TargetMarkers.ClearWaypoint();
        }
        else if (TryGridPoint(cam, point, out Vector3 world))
        {
            TargetMarkers.SetWaypoint(_world.ViewSector, world);
            TargetMarkers.SetFocus(0);
        }
        else
        {
            return; // click missed both an entity and the grid plane — nothing to do
        }
        _shipController?.EngageAutopilot(); // no-op unless launched
    }

    // Send our OWN ship to a sector (the minimap right-click) — the autopilot analog of the
    // teammate kind-4 sector order. Implemented as a cross-sector waypoint at the target
    // sector's centre: every sector is origin-centred, so the sector-local destination is
    // Vector3.Zero. The existing kind-3 waypoint autopilot multi-hops gate-by-gate to that sector
    // (Simulation.AutopilotStep.CrossSector → RoutesFor) and TryWarp carries the transit,
    // then it arrives at the centre and disengages — no new autopilot/protocol kind required.
    //
    // A sector with a ripcord receiver the ship can jump to is ripcorded to instead.
    private void OrderOwnShipToSector(uint sector)
    {
        _shipController ??= GetNodeOrNull<ShipController>("../ShipController");
        if (_shipController?.CanRipcordTo(sector) == true)
        {
            _shipController.RequestRipcord(RipcordMessage.ModeSector, sector);
            return;
        }
        TargetMarkers.SetWaypoint(sector, Vector3.Zero);
        TargetMarkers.SetFocus(0);
        _shipController?.EngageAutopilot(); // no-op unless launched
    }

    // Whether a flight right-click should command our own ship: launched, the cursor freed via Esc
    // (but no escape menu — that's guarded at the call site), and no other overlay owning the cursor.
    // The F3 map (!Active) and EscapeMenu are excluded by the _Input call site.
    private bool FlightCommandContext =>
        // Riding a teammate's turret counts as being in flight: the gunner watches the same sector from
        // the same chase camera, so the cursor-free select/command gestures work for them too.
        (_world.Ships.LocalShip != null || _world.Ships.Riding)
        && Input.MouseMode == Input.MouseModeEnum.Visible
        && !Chat.Capturing
        && !ShipLoadout.Active
        && !SettingsDialog.Active
        && !ZoomView.Active;

    // In-cockpit right-click order (cursor freed, not in F3): send our OWN ship to whatever's under
    // the cursor — a minimap sector node (cross-sector nav) or a picked 3D entity (fly-to). Projects
    // the flight CHASE camera, not the overview cam. Empty-space clicks are ignored (no waypoint
    // drop in flight); own ship is excluded as a target so we never autopilot toward ourselves.
    private void HandleFlightRightClick(Vector2 point)
    {
        ulong ownId = _world.Ships.LocalShip?.ShipId ?? 0;
        bool ownSelected = ownId != 0 && _selection.Contains(ownId);

        // With a command GROUP selected (box / shift-click), a right-click issues the full commander
        // order — minimap sector, entity target, or a move to an empty grid point — fanning out to the
        // teammates and folding our own ship in, exactly like the F3 map. Reuses HandleMapClick.
        if (CommandableSelection().Count > 0 || ownSelected)
        {
            HandleMapClick(_chaseCam, point, engage: true);
            return;
        }

        // No group: a single own-ship order. A minimap sector node or a picked entity engages
        // autopilot; empty-space clicks are ignored (no waypoint drop in flight, per the design).
        _minimap ??= GetNodeOrNull<Minimap>("../Hud/Minimap");
        if (_minimap != null && _minimap.TryClickSector(point, out uint sector))
        {
            OrderOwnShipToSector(sector); // NOT SwitchView — flight orders, doesn't retarget an F3 view
            return;
        }
        if (TryPickEntity(_chaseCam, point, out ulong encoded) && encoded != ownId)
            ApplyOwnShipRightClick(_chaseCam, picked: true, encoded, point); // focus + engage autopilot
    }

    // The cursor-free flight mouse gestures (called only while FlightCommandContext). Mirrors the F3
    // map's left/right handling minus orbit/pan/zoom, projecting the flight chase camera:
    //   • left-drag  → box-select friendlies (shift = add to the set)
    //   • shift-click → toggle one friendly in/out of the group
    //   • plain click → re-lock the cursor for mouse-look (collapses the transient group)
    //   • right-click → order the group / own ship (HandleFlightRightClick)
    private void HandleFlightInput(InputEvent @event)
    {
        switch (@event)
        {
            case InputEventMouseButton { ButtonIndex: MouseButton.Left } mb:
                if (mb.Pressed)
                {
                    _leftPressPos = mb.Position;
                    _boxEnd = mb.Position;
                    _leftShift = mb.ShiftPressed;
                    // A left interaction over the minimap panel is a no-op in flight (the minimap only
                    // takes right-click orders here) — don't box-select or recapture through it.
                    _leftMinimap = MinimapHit(mb.Position);
                    _boxSelecting = !_leftMinimap;
                }
                else
                {
                    bool wasBox = _boxDragging;
                    _boxSelecting = _boxDragging = false;
                    _selBox.Visible = false;
                    if (wasBox)
                        FinalizeBoxSelect(_chaseCam, _leftPressPos, mb.Position, additive: _leftShift);
                    else if (_leftMinimap)
                    {
                        /* left-click on the minimap in flight: nothing */
                    }
                    else if (_leftShift)
                        HandleMapClick(_chaseCam, mb.Position, engage: false, additive: true);
                    else
                        RecaptureFromFlight();
                }
                break;

            case InputEventMouseButton { ButtonIndex: MouseButton.Right, Pressed: true } rmb:
                HandleFlightRightClick(rmb.Position);
                GetViewport().SetInputAsHandled();
                break;

            case InputEventMouseMotion motion when _boxSelecting:
                _boxEnd = motion.Position;
                if (!_boxDragging && (_boxEnd - _leftPressPos).Length() >= ClickMovePx)
                {
                    _boxDragging = true;
                    _selBox.Visible = true;
                }
                if (_boxDragging)
                    _selBox.QueueRedraw();
                break;
        }
    }

    // Plain-click re-lock: hand the cursor back to ShipController for mouse-look and collapse the
    // transient command group. The single combat target (TargetMarkers.FocusedId) is independent of
    // _selection, so it "remains as target" (or none) — exactly the requested collapse behaviour.
    private void RecaptureFromFlight()
    {
        _shipController ??= GetNodeOrNull<ShipController>("../ShipController");
        _shipController?.RecaptureCursor();
        _selection.Clear();
        _selMarker.Visible = false;
        _selBox.Visible = false;
    }

    // Whether a screen point falls on a minimap sector node (used to keep left gestures off it).
    private bool MinimapHit(Vector2 point) => Minimap?.TryClickSector(point, out _) == true;

    // Box select: replace the selection with every friendly ship (INCLUDING our own) whose screen
    // position falls inside the drag rectangle (empty box = clear, matching click-away). The own
    // ship rides along as part of the group but is never an order subject (see IsLiveCommandable).
    // `additive` (shift-drag) keeps the existing set and adds to it instead of replacing. Projects
    // whichever camera is driving the current mode (overview in F3, chase in cursor-free flight).
    private void FinalizeBoxSelect(Camera3D cam, Vector2 a, Vector2 b, bool additive = false)
    {
        var rect = new Rect2(a, b - a).Abs();
        if (!additive)
            _selection.Clear();
        foreach (var s in _world.Ships.FriendlyShips())
        {
            if (cam.IsPositionBehind(s.GlobalPosition))
                continue;
            if (rect.HasPoint(cam.UnprojectPosition(s.GlobalPosition)) && !_selection.Contains(s.ShipId))
                _selection.Add(s.ShipId);
        }
        if (
            TryLocalShip(out ulong localId, out Vector3 localPos)
            && !cam.IsPositionBehind(localPos)
            && rect.HasPoint(cam.UnprojectPosition(localPos))
            && !_selection.Contains(localId)
        )
            _selection.Add(localId);
    }

    // Nearest of {friendly ships (order subjects — commander selection), enemy ships, bases (ANY
    // team — a friendly base is a valid dock destination), asteroids} in the viewed sector, by
    // screen distance from the click, within PickRadiusPx and in front of the camera. Returns the
    // FocusedId-encoded id (raw ship / BaseLockId / AsteroidFocusId).
    private bool TryPickEntity(Camera3D cam, Vector2 point, out ulong encoded)
    {
        // Normalised pick: each candidate is a hit when the click lands inside its screen threshold
        // (score < 1), and the smallest score wins so a dead-centre hit beats a glancing one. Point
        // targets (ships/bases) use the flat PickRadiusPx. Asteroids instead scale the threshold to
        // their on-screen disc (AsteroidPickRadiusPx) so a click anywhere on a large or nearby rock's
        // visible surface still resolves to the rock — rather than missing the fixed 24px centre test
        // and falling through to the grid plane, which plants the waypoint on empty space behind it.
        float bestScore = 1f;
        ulong best = 0;

        void Consider(Vector3 worldPos, ulong id, float thresholdPx)
        {
            if (cam.IsPositionBehind(worldPos))
                return;
            float d2 = (cam.UnprojectPosition(worldPos) - point).LengthSquared();
            float score = d2 / (thresholdPx * thresholdPx);
            if (score < bestScore)
            {
                bestScore = score;
                best = id;
            }
        }

        foreach (var e in _world.Ships.FriendlyShips())
            Consider(e.GlobalPosition, e.ShipId, PickRadiusPx);
        if (TryLocalShip(out ulong localId, out Vector3 localPos))
            Consider(localPos, localId, PickRadiusPx);
        foreach (var e in _world.Ships.EnemyShips())
            Consider(e.GlobalPosition, e.ShipId, PickRadiusPx);
        foreach (var (id, pos, _) in _world.Bases.AllVisible())
            Consider(pos, GameContent.BaseLockId(id), PickRadiusPx);
        foreach (var (id, node) in _world.Asteroids.InView())
            Consider(
                node.GlobalPosition,
                GameContent.AsteroidFocusId(id),
                AsteroidPickRadiusPx(cam, node.GlobalPosition, id)
            );

        encoded = best;
        return encoded != 0;
    }

    // Screen-space pick radius (px) for an asteroid: the on-screen radius of its visible disc, floored
    // at PickRadiusPx so tiny/distant rocks stay clickable. Projects a point on the rock's surface
    // (offset along the camera's right axis, which maps to the disc radius regardless of view angle)
    // and measures its pixel distance from the projected centre. CurrentRadius is the live mined size;
    // the server already folds the special-rock oversize into it, so it matches the rendered node.
    private float AsteroidPickRadiusPx(Camera3D cam, Vector3 center, ulong id)
    {
        float worldRadius = 0f;
        if (_world.Asteroids.GetAsteroid(id) is { } row)
            worldRadius = row.CurrentRadius > 0f ? row.CurrentRadius : row.Radius;
        if (worldRadius <= 0f || cam.IsPositionBehind(center))
            return PickRadiusPx;
        Vector3 right = cam.GlobalTransform.Basis.X.Normalized();
        Vector2 cScreen = cam.UnprojectPosition(center);
        Vector2 eScreen = cam.UnprojectPosition(center + right * worldRadius);
        return Mathf.Max(PickRadiusPx, (eScreen - cScreen).Length());
    }

    // Intersect the camera ray through the click point with the sector's grid plane (Y = sector
    // center Y, where the reference grid and altitude stems sit) → the waypoint world position.
    // Returns false if the ray runs parallel to the plane or would hit it behind the camera.
    private bool TryGridPoint(Camera3D cam, Vector2 point, out Vector3 world)
    {
        world = Vector3.Zero;
        Vector3 origin = cam.ProjectRayOrigin(point);
        Vector3 dir = cam.ProjectRayNormal(point);
        if (Mathf.Abs(dir.Y) < 1e-5f)
            return false;
        float planeY = _world.ViewSectorCenter.Y;
        float t = (planeY - origin.Y) / dir.Y;
        if (t < 0f)
            return false;
        world = origin + dir * t;
        return true;
    }

    private void Orbit(Vector2 deltaPx)
    {
        _yawDeg -= deltaPx.X * OrbitPerPixel;
        _pitchDeg = Mathf.Clamp(_pitchDeg + deltaPx.Y * OrbitPerPixel, PitchMin, PitchMax);
    }

    // Pan the orbit target across the camera's screen plane (grab-the-map feel).
    private void Pan(Vector2 deltaPx)
    {
        float viewH = Mathf.Max(GetViewport().GetVisibleRect().Size.Y, 1f);
        // World units per screen pixel at the focus plane under perspective.
        float wpp = 2f * _dist * Mathf.Tan(Mathf.DegToRad(Fov) * 0.5f) / viewH;
        Basis b = _cam.GlobalTransform.Basis;
        _target += -b.X * (deltaPx.X * wpp) + b.Y * (deltaPx.Y * wpp);
    }

    private void Zoom(float factor)
    {
        float max = Mathf.Max(_gridRadius, 1f) * 3f;
        _dist = Mathf.Clamp(_dist * factor, MinDist, max);
    }

    // Zoom toward/away from whatever the cursor is over (grid-plane point under the pointer),
    // so scrolling in walks the view to that spot instead of the current orbit focus. Scaling
    // BOTH the camera distance and the target about the anchor keeps the anchor pinned to the
    // same pixel; because the anchor scaling uses the clamped effective factor, scrolling back
    // out retraces the same path. Falls back to a plain dolly when the ray misses the plane
    // (grazing angle) — otherwise the anchor would fly off to infinity.
    private void ZoomAt(float factor, Vector2 screenPos)
    {
        float before = _dist;
        Zoom(factor);
        float eff = before > 0f ? _dist / before : 1f;
        if (Mathf.IsEqualApprox(eff, 1f) || !TryGridPoint(_cam, screenPos, out Vector3 anchor))
            return;
        _target = anchor + (_target - anchor) * eff;
    }

    // Reference grid on the Y=0 plane. A single quad spanning the sector,
    // shaded so the fragment shader can (a) clip to the circular sector boundary
    // with discard, and (b) fade finer sub-grids in/out by zoom via screen-space
    // derivatives — both impossible with static line geometry.
    private void BuildGrid(float radius)
    {
        _gridRadius = radius;
        Vector3 c = _world.ViewSectorCenter;
        float s = radius * 2.1f; // a touch larger than the circle so the boundary ring fits

        _grid.Mesh = new PlaneMesh { Size = new Vector2(s, s) }; // lies in XZ, normal +Y
        _grid.Position = c;

        if (_grid.MaterialOverride is not ShaderMaterial mat)
        {
            mat = new ShaderMaterial { Shader = new Shader { Code = GridShader } };
            _grid.MaterialOverride = mat;
        }
        mat.SetShaderParameter("center", new Vector2(c.X, c.Z));
        mat.SetShaderParameter("radius", radius);
        mat.SetShaderParameter("cell_fine", GridCell * 0.2f);
        mat.SetShaderParameter("cell_mid", GridCell);
        mat.SetShaderParameter("cell_coarse", GridCell * 5f);
        mat.SetShaderParameter("grid_color", GridColor);
    }

    // Ground-plane grid shader. Lines are kept ~1px via fwidth (so they don't
    // thicken when zoomed in); the mid/fine sub-grids fade in only once their cells
    // span enough screen pixels; everything is clipped to the sector circle, with a
    // boundary ring at the rim and brighter center axes.
    private const string GridShader =
        @"
shader_type spatial;
render_mode unshaded, cull_disabled, depth_draw_never;

uniform vec2 center = vec2(0.0);
uniform float radius = 1000.0;
uniform float cell_fine = 40.0;
uniform float cell_mid = 200.0;
uniform float cell_coarse = 1000.0;
uniform vec4 grid_color : source_color = vec4(0.745, 0.83, 0.92, 1.0);
// World units per screen pixel for the current zoom (set from camera distance,
// not per-fragment), so the sub-grid LOD depends only on zoom — uniform across
// the whole plane, no fading toward the far side of the sector.
uniform float lod_pw = 1.0;

varying vec3 wp;

void vertex() {
	wp = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
}

// Antialiased grid-line coverage for a given cell size: 1 on a line, 0 between,
// width held to ~1px by the screen-space derivative.
float grid_line(vec2 p, float cell) {
	vec2 c = p / cell;
	vec2 w = max(fwidth(c), vec2(1e-6));
	vec2 g = abs(fract(c - 0.5) - 0.5) / w;
	return 1.0 - clamp(min(g.x, g.y), 0.0, 1.0);
}

void fragment() {
	vec2 p = wp.xz - center;
	float pw = max(max(fwidth(wp.x), fwidth(wp.z)), 1e-6);
	float d = length(p);
	float dd = max(fwidth(d), 1e-6);

	if (d > radius + dd * 2.0) discard;   // circular clip

	// Sub-grid LOD: a level appears once its cell covers enough screen pixels at the
	// current ZOOM (lod_pw is set from camera distance, uniform across the plane) —
	// so it never depends on how far a fragment is from the camera.
	float mid_fade = smoothstep(10.0, 35.0, cell_mid / lod_pw);
	float fine_fade = smoothstep(10.0, 35.0, cell_fine / lod_pw);

	float gc = grid_line(p, cell_coarse) * 0.20;
	float gm = grid_line(p, cell_mid) * 0.075 * mid_fade;
	float gf = grid_line(p, cell_fine) * 0.03 * fine_fade;
	float grid = max(gc, max(gm, gf));

	// Center axes (lines through x=0 and z=0), 1px in screen space.
	vec2 ap = abs(p) / pw;
	float axis = 1.0 - clamp(min(ap.x, ap.y), 0.0, 1.0);

	float inside = 1.0 - smoothstep(radius - dd, radius + dd, d);
	float alpha = max(grid, axis * 0.32) * inside;

	// Boundary ring, 1px in screen space, kept full across the rim (not clipped like the grid).
	float ring = 1.0 - clamp(abs(d - radius) / dd, 0.0, 1.0);
	alpha = max(alpha, ring * 0.55);

	// Marks along the inside of the rim every 10 degrees, longer ones every 30.
	float deg = degrees(atan(p.x, -p.y));
	float to10 = abs(fract(deg / 10.0 - 0.5) - 0.5) * 10.0;
	float to30 = abs(fract(deg / 30.0 - 0.5) - 0.5) * 30.0;
	float reach = radius * (to30 < 2.0 ? 0.03 : 0.015);
	float mark = 1.0 - clamp(radians(to10) * d / pw, 0.0, 1.0);
	alpha = max(alpha, mark * step(radius - reach, d) * inside * 0.55);

	ALBEDO = grid_color.rgb;
	ALPHA = alpha;
}
";
}
