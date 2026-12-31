using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;

namespace StellarAllegiance.Ui;

// =====================================================================
//  LoadoutPreview.cs — Hangar 3D SHIP VIEWER (SubViewport-in-UI)
//
//  A self-contained 3D viewer for the loadout screen: its own SubViewport WORLD (the
//  main scene's environment/lights don't reach it and its contents never leak into the
//  game view), the ship built by ShipModelLoader, and click-picking of its weapon hardpoints.
//
//  It fills the screen behind the docked screen's columns, and shows the ship in one of three places:
//    - the hangar (HangarRing), at most stations
//    - out in the yard (ShipyardView), at a station that has one, and for hulls too long for the hangar
//    - the plain view, in front of a holo backdrop with the camera orbiting it, when neither can be had
//
//  Interaction contract (HardpointMarkerOverlay, over the gap where the ship is, passes the input on):
//    - left-drag turns the plate the ship stands on (yard: the camera's head; plain view: orbits),
//      wheel / pinch zooms; idle for a moment -> slow auto-spin
//    - picking a mount brings the camera close (yard: zooms in on it); picking another ship takes it back
//    - a left CLICK (negligible drag) raycasts into the sub-world against small
//      Area3D spheres placed on the HP_ markers and raises HardpointClicked
//
//  Physics note: space-state queries are deferred to _PhysicsProcess (querying from an
//  input callback can hit a locked space), which also gives freshly-added areas the one
//  physics frame they need to become queryable.
// =====================================================================
public partial class LoadoutPreview : SubViewportContainer
{
    // Identity of a mount on the current model. Weapon and Turret hardpoints BOTH index from 0, so
    // the index alone is ambiguous — every selection, hover, pick and click carries the kind too.
    public readonly record struct MountKey(HardpointKind Kind, byte Index);

    private enum Place
    {
        Nowhere,
        Hangar,
        Yard,
        Plain,
    }

    // One pickable/markable mount on the current model. Assignable = a mount this screen edits or
    // claims (weapon slots in the hangar, turret stations always); the rest render as dim inert dots.
    public readonly record struct Mount(HardpointDef Hp, Vector3 LocalPos, bool Assignable, string Tag)
    {
        public MountKey Key => new(Hp.Kind, Hp.Index);
    }

    // What the hangar calls a weapon mount: G1, G2 … for the guns and M1, M2 … for the missiles, each in the hull's order.
    public static string TagOf(IEnumerable<HardpointDef> hull, HardpointDef mount)
    {
        bool missiles = mount.Mount == WeaponMountKind.Missile;
        int before = hull.Where(IsSlot).TakeWhile(hp => hp.Index != mount.Index).Count(hp => IsMissiles(hp) == missiles);
        return $"{(missiles ? 'M' : 'G')}{before + 1}";

        static bool IsSlot(HardpointDef hp) => hp.Kind == HardpointKind.Weapon && hp.Mount != WeaponMountKind.NonMountable;
        static bool IsMissiles(HardpointDef hp) => hp.Mount == WeaponMountKind.Missile;
    }

    private const float Fov = 40f;
    private const float OrbitPerPixel = 0.35f; // deg/px, same feel as the F3 sector map
    private const float PitchMin = -80f;
    private const float PitchMax = 80f;
    private const float ZoomStep = 1.12f;
    private const float IdleSpinDelay = 2.5f; // s without a drag before auto-spin
    private const float IdleSpinRate = 8f; // deg/s
    private const float ClickSlop = 6f; // px of drag under which a release is a click
    private const float RoomFov = 37.3f;
    private const float RoomShipLine = 0.55f; // where the ship stands in the room's picture, as a part of its height
    private const float RoomWidest = 21f / 9f; // on a wider screen the camera would see past the room's front edge
    private const float ZoomNotch = 0.2f; // of the way from the far view of the hangar to the near one
    private const float ZoomEase = 4.5f; // per second
    private const float RoomySize = 6f; // ships up to this length can be seen from right beside the plate
    private const float YardPerPixel = 0.06f; // deg/px, of the yard camera's head
    private const float FadeSeconds = 0.2f; // between two places
    private const float LightUpSeconds = 0.45f; // from dark, once the hangar is loaded
    private const float MaxLines = 1080f; // drawn no taller than this: a 4K screen would cost four times as much

    private SubViewport _viewport = null!;
    private Camera3D _cam = null!;
    private float _halfHeight; // of the picture, one unit in front of the camera
    private Vector2 _shift; // of the picture, right and up, as parts of its height
    private Node3D? _model;
    private (byte Class, bool TurretsOnly)? _shown;

    private HangarRing? _ring; // null until its model is loaded
    private (Node3D Ship, int Order)? _early; // picked before the hangar was there
    private Godot.Environment _roomAir = null!;
    private Node3D _plain = null!; // the plain view's lights and ship
    private Godot.Environment _plainAir = null!;
    private HoloBackdrop _plainBackdrop = null!;
    private ShipyardView? _yard; // null until a ship is shown in one
    private DefRegistry? _defs;
    private WorldRenderer? _world;
    private (byte Type, uint Sector, byte Team) _base; // where the ship is
    private uint? _yardSky; // the sector whose sky the yard has
    private Place _place = Place.Nowhere;
    private float _zoom; // 0 = the far view of the hangar or yard, 1 = the near one
    private float _zoomGoal;
    private float _zoomMax = 1f;
    private Tween? _fade;

    private readonly List<Mount> _mounts = new();
    public IReadOnlyList<Mount> Mounts => _mounts;

    // Selected/hovered assignable mount, mirrored by the slot list / turret-station list.
    public MountKey? SelectedKey
    {
        get => _selectedKey;
        set
        {
            _selectedKey = value;
            if (value != null)
                _zoomGoal = _zoomMax;
        }
    }
    private MountKey? _selectedKey;
    public MountKey? HoverKey { get; private set; }

    public event Action<MountKey>? HardpointClicked;

    // The part of the screen that is left free for the ship.
    public Control? Gap;

    // Seen through an outside camera of the yard, and what to write on its picture.
    public bool InYard => _place == Place.Yard;
    public string CameraCaption => InYard ? _yard?.Caption ?? "" : "";

    // Crewing view: only the TURRET stations are pickable (a gunner never edits the captain's guns).
    private bool _turretsOnly;

    private float _yawDeg = 205f; // start on a 3/4 rear-quarter view
    private float _pitchDeg = 18f;
    private float _dist = 10f;
    private float _minDist = 4f,
        _maxDist = 30f;
    private float _idleTime;
    private bool _dragging;
    private Vector2 _dragStart;
    private Vector2 _mousePos;
    private Vector2? _pendingPick; // click awaiting the physics-frame raycast

    // Cloak preview (equipment PR): while the CLOAK row is selected with a part equipped, oscillate
    // the previewed hull's shimmer so the pilot can see roughly what it looks like before launching.
    // `_cloakPreviewMax` is the picked part's MaxCloaking (the fraction it would actually hide at full
    // cloak) — null stops the animation and returns the model to opaque.
    private const float CloakPreviewRateRad = 1.1f; // rad/s — a slow, readable breathe, not a strobe

    // The breathe is quantized to this level step and CloakFx re-applied only when the step changes —
    // ~15 walks of the model's meshes a second instead of one every frame, invisibly coarse.
    private const float CloakPreviewStep = 1f / 64f;
    private float? _cloakPreviewMax;
    private Color _cloakPreviewTint;
    private double _cloakPreviewT;
    private float _cloakPreviewApplied = -1f; // the level last applied to _model (-1 = none yet)

    public override void _Ready()
    {
        Stretch = true;
        StretchShrink = 1;
        MouseFilter = MouseFilterEnum.Ignore;
        _plainBackdrop = new HoloBackdrop { ShowBehindParent = true, Visible = false };
        _plainBackdrop.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(_plainBackdrop);

        // Own world: nothing from the live game scene renders here.
        // Explicit World3D (not just OwnWorld3D): the property is the reliable handle for
        // DirectSpaceState raycasts — the flag's auto-created world isn't reachable from C#.
        _viewport = new SubViewport
        {
            OwnWorld3D = true,
            World3D = new World3D(),
            RenderTargetUpdateMode = SubViewport.UpdateMode.WhenParentVisible,
            Msaa3D = GetTree().Root.Msaa3D, // another setting would compile every pipeline again
            // For the lamp of each bay; a sub-viewport has none by default.
            PositionalShadowAtlasSize = 2048,
            PositionalShadowAtlasQuad0 = Viewport.PositionalShadowAtlasQuadrantSubdiv.Subdiv1,
            PositionalShadowAtlasQuad1 = Viewport.PositionalShadowAtlasQuadrantSubdiv.Subdiv1,
            GuiDisableInput = true,
        };
        AddChild(_viewport);

        _cam = new Camera3D { Near = 0.1f, Far = 200f };
        _viewport.AddChild(_cam);

        _plain = new Node3D();
        AddLights(_plain);
        _viewport.AddChild(_plain);
        _plainAir = Ambient();

        _roomAir = RoomAir();
        ContactShading.Follow(this, _roomAir);

        Resized += FitDetail;
        HangarModel.Load(); // Hud has mostly asked for it before
        Enter(HangarModel.Available ? Place.Hangar : Place.Plain);
        OpenRoom();
        PlaceCamera();
    }

    // For the yard: what the stations look like, and the sky of the sector they are in.
    public void Init(DefRegistry defs, WorldRenderer world)
    {
        _defs = defs;
        _world = world;
    }

    // The station the ship is at. Its type says where the ship is seen: in the hangar or out in the yard.
    public void SetBase(byte baseType, uint sector, byte team)
    {
        if (_base == (baseType, sector, team))
            return;
        bool wasYard = InYard;
        _base = (baseType, sector, team);
        if (
            _shown is not var (classId, turretsOnly)
            || _defs == null
            || (!wasYard && YardFor(LengthOf(_defs, classId)) == null)
        )
            return;
        // The same ship again, in its new place.
        var selected = _selectedKey;
        _shown = null;
        ShowShip(_defs, classId, turretsOnly);
        SelectedKey = selected;
    }

    // The station type whose yard a ship is shown in, or null for the hangar.
    private byte? YardFor(float length)
    {
        if (_defs == null || _world == null)
            return null;
        if (ShipyardView.Exists(_defs.GetBaseDef(_base.Type)))
            return _base.Type;
        if (length > HangarRing.MaxShipLength)
            foreach (var def in _defs.AllBaseDefs())
                if (ShipyardView.Exists(def))
                    return def.BaseTypeId;
        return null;
    }

    private static float LengthOf(DefRegistry defs, byte classId) =>
        ShipModelLoader.TargetLength(defs, (ShipClass)classId, false);

    public override void _ExitTree()
    {
        _early?.Ship.QueueFree(); // not in the tree yet, so not freed with it
        // Or what the metal reflects stays in graphics memory until the garbage collector comes by.
        _roomAir.Sky.Dispose();
        _roomAir.Dispose();
    }

    // Sets up the hangar once its model is there. Until then its view is dark.
    private void OpenRoom()
    {
        if (_ring != null || HangarRing.Create() is not { } ring)
        {
            if (_place == Place.Hangar && !HangarModel.Available)
            {
                Enter(Place.Plain); // it could not be loaded
                if (_early is { } waiting)
                    _plain.AddChild(waiting.Ship);
                _early = null;
            }
            return;
        }
        _ring = ring;
        _ring.Visible = _place == Place.Hangar;
        _viewport.AddChild(_ring);
        if (_place == Place.Hangar)
            FadeIn(LightUpSeconds);
        if (_early is not var (ship, order))
            return;
        _early = null;
        _ring.Show(ship, order);
    }

    // The hangar and the yard are drawn as sharp as the player's setting for the main view says, up to a limit.
    private void FitDetail()
    {
        float scale =
            _place != Place.Plain ? Mathf.Min(GetTree().Root.Scaling3DScale, MaxLines / Mathf.Max(Size.Y, MaxLines)) : 1f;
        _viewport.Scaling3DMode = scale < 1f ? Viewport.Scaling3DModeEnum.Fsr : Viewport.Scaling3DModeEnum.Bilinear;
        _viewport.Scaling3DScale = scale;
    }

    // The hangar's own light comes from its lamps (HangarRing); this is what bounces around in it.
    private static Godot.Environment RoomAir() =>
        new()
        {
            BackgroundMode = Godot.Environment.BGMode.Color,
            BackgroundColor = Colors.Black,
            AmbientLightSource = Godot.Environment.AmbientSource.Color,
            AmbientLightColor = new Color(0.75f, 0.8f, 0.85f),
            AmbientLightEnergy = 0.75f,
            // For the bare metal, which shows little but what it reflects. Never seen itself.
            ReflectedLightSource = Godot.Environment.ReflectionSource.Sky,
            Sky = new Sky
            {
                RadianceSize = Sky.RadianceSizeEnum.Size128,
                SkyMaterial = new ProceduralSkyMaterial
                {
                    SkyTopColor = new Color(0.32f, 0.33f, 0.34f),
                    SkyHorizonColor = new Color(0.08f, 0.09f, 0.1f),
                    GroundHorizonColor = new Color(0.08f, 0.09f, 0.1f),
                    GroundBottomColor = new Color(0.14f, 0.14f, 0.14f),
                    SunAngleMax = 0f,
                },
            },
            TonemapMode = Godot.Environment.ToneMapper.Aces,
            TonemapExposure = 1.25f,
            TonemapWhite = 6f,
            SsaoEnabled = true,
            SsaoRadius = 1.2f,
            SsaoIntensity = 2.5f,
            GlowEnabled = true,
            GlowIntensity = 0.15f,
        };

    private void Enter(Place place)
    {
        _place = place;
        if (_ring != null)
            _ring.Visible = place == Place.Hangar;
        if (_yard != null)
            _yard.Visible = place == Place.Yard;
        _plain.Visible = _plainBackdrop.Visible = _viewport.TransparentBg = place == Place.Plain;
        _cam.Environment =
            place == Place.Hangar ? _roomAir
            : place == Place.Yard ? _yard!.Air
            : _plainAir;
        _cam.Far = place == Place.Yard ? 800f : 200f;
        Material = place == Place.Yard ? _yard!.Picture : null;
        _zoom = _zoomGoal = 0f;
        FitDetail();
        FadeIn(FadeSeconds);
    }

    // The yard of a station type, if it isn't the one already here.
    private bool OpenYard(byte baseType)
    {
        if (_yard?.BaseType == baseType)
            return true;
        if (ShipyardView.Create(_defs!, baseType, _base.Team) is not { } yard)
            return false;
        if (_yard != null)
        {
            _yard.QueueFree();
            _place = Place.Nowhere; // the new one still has to be entered
        }
        _yard = yard;
        _yardSky = null;
        _viewport.AddChild(yard);
        return true;
    }

    private void FadeIn(float seconds)
    {
        _fade?.Kill();
        Modulate = Colors.Transparent;
        if (_place == Place.Hangar && _ring == null)
            return; // nothing to see yet: OpenRoom calls this again
        _fade = CreateTween();
        _fade.TweenProperty(this, "modulate", Colors.White, seconds);
    }

    // The sub-world needs its own lighting: cool ambient so the dark side stays
    // readable, a warm key from camera-left, and an accent rim from behind for the
    // hologram-bay read. PartPicture uses the same.
    internal static Godot.Environment Ambient() =>
        new()
        {
            AmbientLightSource = Godot.Environment.AmbientSource.Color,
            AmbientLightColor = new Color(0.35f, 0.45f, 0.55f),
            AmbientLightEnergy = 0.9f,
        };

    internal static void AddLights(Node world)
    {
        var key = new DirectionalLight3D { LightColor = new Color(1f, 0.92f, 0.8f), LightEnergy = 1.2f };
        key.RotationDegrees = new Vector3(-35f, 40f, 0f);
        world.AddChild(key);

        var rim = new DirectionalLight3D { LightColor = DesignTokens.Accent, LightEnergy = 0.5f };
        rim.RotationDegrees = new Vector3(20f, 200f, 0f);
        world.AddChild(rim);
    }

    // Swap the previewed hull. Builds the new one via the same loader the game uses (so the preview IS
    // the ship, hardpoints included). In the hangar it waits in the next bay and the camera turns there; in
    // the yard the picture cuts to another camera; in the plain view it replaces the old one at the origin,
    // framed off the class's silhouette length.
    // `turretsOnly` is the CREWING view: the hull belongs to a teammate, so its weapon mounts render
    // as inert dots and only the crew-served stations stay pickable.
    public void ShowShip(DefRegistry defs, byte classId, bool turretsOnly = false)
    {
        SelectedKey = null;
        if (_shown == (classId, turretsOnly) && _model != null)
            return;
        _shown = (classId, turretsOnly);
        _mounts.Clear();
        _turretsOnly = turretsOnly;
        HoverKey = null;

        // Fallback material only matters when a GLB is missing (placeholder silhouette).
        var mat = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.55f, 0.65f, 0.75f),
            Metallic = 0.4f,
            Roughness = 0.5f,
        };
        var old = _model;
        _model = ShipModelLoader.Build(defs, (ShipClass)classId, isPod: false, mat);
        _cloakPreviewApplied = -1f; // a fresh model: the next preview frame applies whatever level

        // Frame the orbit camera off the hull's authored silhouette length (the same
        // ShipClassDef.ModelLength the model loader normalizes the GLB to); DefaultModelLength
        // guards a hull that authored none.
        float len = LengthOf(defs, classId);
        _dist = len * 1.9f;
        _minDist = len * 0.9f;
        _maxDist = len * 5f;

        var place =
            YardFor(len) is { } baseType && OpenYard(baseType) ? Place.Yard
            : HangarModel.Available && len <= HangarRing.MaxShipLength ? Place.Hangar
            : Place.Plain;
        if (_place == Place.Plain || _early != null)
            old?.QueueFree(); // the ring and the yard free their own ships
        _early = null;
        if (place != _place)
        {
            if (_place == Place.Hangar)
                _ring?.Clear();
            if (_place == Place.Yard)
                _yard?.Clear();
            Enter(place);
        }
        int order = defs.BuildableShips().FindIndex(s => s.ClassId == classId);
        _zoomGoal = 0f;
        _zoomMax = 1f;
        if (place == Place.Yard)
        {
            if (_yardSky != _base.Sector)
                _yard!.SetSky(
                    _world!.BackdropOf(_base.Sector, ShipyardView.ToSun, ShipyardView.ToCloud, ShipyardView.ToPlanet)
                );
            _yardSky = _base.Sector;
            _yard!.Show(_model, len, order);
        }
        else if (place == Place.Hangar)
        {
            if (_ring != null)
                _ring.Show(_model, order);
            else
                _early = (_model, order);
            _zoomMax = Mathf.Clamp(1f - (len - RoomySize) * 0.17f, 0.35f, 1f);
        }
        else
            _plain.AddChild(_model);
        _idleTime = IdleSpinDelay; // fresh hull greets you already slowly spinning
        PlaceCamera();

        BuildHardpointMounts(defs, classId);
    }

    // Record every hardpoint on the class and hang a pickable Area3D sphere on each
    // WEAPON mount. Areas parent under the model, so they move with it and a hull swap frees them.
    private void BuildHardpointMounts(DefRegistry defs, byte classId)
    {
        List<HardpointDef>? hardpoints = defs.GetHardpoints(classId);
        if (hardpoints == null || _model == null)
            return;

        float pickRadius = MathF.Max(0.35f, _dist * 0.045f);
        foreach (HardpointDef hp in hardpoints)
        {
            // The loader guarantees a marker per def hardpoint (def-seeded or GLB-authored);
            // fall back to the def offset if an authored GLB hid it somewhere unexpected.
            // A NonMountable weapon mount isn't a loadout slot (an unauthored mesh HP_Weapon node),
            // and a NonMountable turret isn't a crew station (an unauthored mesh HP_Turret node):
            // skip both entirely so no marker, dot, or pick area renders — they're HIDDEN here.
            if (
                (hp.Kind == HardpointKind.Weapon || hp.Kind == HardpointKind.Turret)
                && hp.Mount == WeaponMountKind.NonMountable
            )
                continue;
            Node3D? marker = _model.GetNodeOrNull<Node3D>($"HP_{hp.Kind}_{hp.Index}");
            Vector3 pos = marker?.Position ?? new Vector3(hp.OffX, hp.OffY, hp.OffZ);
            bool assignable = (hp.Kind == HardpointKind.Weapon && !_turretsOnly) || hp.Kind == HardpointKind.Turret;
            _mounts.Add(new Mount(hp, pos, assignable, hp.Kind == HardpointKind.Weapon ? TagOf(hardpoints, hp) : ""));

            if (!assignable)
                continue;
            var area = new Area3D { Position = pos };
            area.SetMeta("hp_kind", (int)hp.Kind);
            area.SetMeta("hp_index", hp.Index);
            area.AddChild(new CollisionShape3D { Shape = new SphereShape3D { Radius = pickRadius } });
            _model.AddChild(area);
        }
    }

    // Start/stop the oscillating cloak preview (see the fields above). `tint` is the pilot's own
    // faction colour (CloakFx never tints cyan — chrome is not team identity).
    public void SetCloakPreview(float? maxLevel, Color tint = default)
    {
        _cloakPreviewMax = maxLevel;
        _cloakPreviewTint = tint;
        _cloakPreviewApplied = -1f; // a new part / tint re-applies on the next frame
    }

    // Screen-space position of a mount in THIS control's local coords (1:1 with viewport
    // coords under Stretch). Null when the point is behind the camera, or the ship not there yet.
    public Vector2? MountScreenPos(in Mount m)
    {
        if (
            _model is not { } model
            || !model.IsInsideTree()
            || (_place == Place.Hangar && _ring is not { Turning: false })
            || (_place == Place.Yard && _yard is not { Live: true })
        )
            return null;
        Vector3 at = model.GlobalTransform * m.LocalPos;
        if (_cam.IsPositionBehind(at))
            return null;
        Vector2 seen = _cam.UnprojectPosition(at);
        return InYard ? _yard!.ToScreen(seen, Size) : seen;
    }

    // Input over the part of the screen where the ship is, in this control's local coords.
    public void HandleInput(InputEvent @event)
    {
        switch (@event)
        {
            case InputEventMouseButton { ButtonIndex: MouseButton.Left } mb:
                if (mb.Pressed)
                {
                    _dragging = true;
                    _dragStart = mb.Position;
                }
                else
                {
                    if (_dragging && (mb.Position - _dragStart).Length() <= ClickSlop)
                        _pendingPick = mb.Position; // resolved next physics frame
                    _dragging = false;
                }
                break;

            case InputEventMouseButton { ButtonIndex: MouseButton.WheelUp, Pressed: true }:
                Zoom(ZoomStep, ZoomNotch);
                break;

            case InputEventMouseButton { ButtonIndex: MouseButton.WheelDown, Pressed: true }:
                Zoom(1f / ZoomStep, -ZoomNotch);
                break;

            case InputEventMagnifyGesture mg:
                Zoom(mg.Factor, mg.Factor - 1f);
                break;

            case InputEventMouseMotion mm:
                _mousePos = mm.Position;
                if (_dragging && _place == Place.Hangar)
                {
                    _ring?.TurnPlates(mm.Relative.X * OrbitPerPixel);
                    _idleTime = 0f;
                }
                else if (_dragging && _place == Place.Yard)
                {
                    _yard?.TurnHead(-mm.Relative * YardPerPixel * (1f - 0.6f * _zoom));
                    _idleTime = 0f;
                }
                else if (_dragging)
                {
                    _yawDeg -= mm.Relative.X * OrbitPerPixel;
                    _pitchDeg = Mathf.Clamp(_pitchDeg + mm.Relative.Y * OrbitPerPixel, PitchMin, PitchMax);
                    _idleTime = 0f;
                    PlaceCamera();
                }
                break;
        }
    }

    private void Zoom(float orbitFactor, float roomStep)
    {
        _dist = Mathf.Clamp(_dist / orbitFactor, _minDist, _maxDist);
        _zoomGoal = Mathf.Clamp(_zoomGoal + roomStep, 0f, _zoomMax);
        PlaceCamera();
    }

    public override void _Process(double delta)
    {
        // Slow turntable once the user lets go. Not while working on a mount up close.
        if (!_dragging)
        {
            _idleTime += (float)delta;
            if (_idleTime >= IdleSpinDelay && _place == Place.Plain)
            {
                _yawDeg += IdleSpinRate * (float)delta;
                PlaceCamera();
            }
            else if (_idleTime >= IdleSpinDelay && _selectedKey == null)
            {
                _ring?.TurnPlates(IdleSpinRate * (float)delta);
                _yard?.RestHead((float)delta);
            }
        }
        OpenRoom();
        if (_place == Place.Hangar && _ring != null)
        {
            Glide(_ring.Turning ? 0f : _zoomGoal, (float)delta);
            _ring.Advance((float)delta, _zoom);
            PlaceCamera();
        }
        else if (_place == Place.Yard && _yard != null)
        {
            if (_yard.Live)
                Glide(_zoomGoal, (float)delta);
            if (_yard.Advance((float)delta, Aspect))
                _zoom = 0f; // another camera
            PlaceCamera();
        }

        // Hover = nearest assignable mount within a comfortable screen distance. 2D
        // proximity (not the ray) so the affordance is forgiving on small mounts.
        HoverKey = NearestAssignable(_mousePos, 20f);

        UpdateCloakPreview(delta);
    }

    private void Glide(float goal, float seconds) => _zoom = Mathf.Lerp(_zoom, goal, 1f - Mathf.Exp(-ZoomEase * seconds));

    private float Aspect => Size.Y > 0f ? Size.X / Size.Y : 1f;

    // Drive the cloak-preview shimmer: a slow sine breathing between fully visible and the picked
    // part's own MaxCloaking, so the pilot sees the SAME shimmer their chase cam would show in flight
    // (CloakFx.Apply, capped at the own-ship transparency) rather than a made-up preview effect.
    // Applies only when the quantized level moves, and returns the model to opaque exactly once when
    // stopped.
    private void UpdateCloakPreview(double delta)
    {
        if (_model is not { } model || !model.IsInsideTree())
            return;
        if (_cloakPreviewMax is not float max)
        {
            if (_cloakPreviewT != 0)
            {
                _cloakPreviewT = 0;
                _cloakPreviewApplied = -1f;
                CloakFx.Apply(_model, 0f, CloakFx.OwnMaxTransparency, _cloakPreviewTint);
            }
            return;
        }
        _cloakPreviewT += delta;
        float level = max * (0.5f + 0.5f * Mathf.Sin((float)_cloakPreviewT * CloakPreviewRateRad));
        level = Mathf.Round(level / CloakPreviewStep) * CloakPreviewStep;
        if (level == _cloakPreviewApplied)
            return;
        _cloakPreviewApplied = level;
        CloakFx.Apply(_model, level, CloakFx.OwnMaxTransparency, _cloakPreviewTint);
    }

    public override void _PhysicsProcess(double delta)
    {
        if (_pendingPick is not Vector2 p)
            return;
        _pendingPick = null;

        Vector3 from = _cam.GlobalPosition;
        Vector3 dir = RayThrough(InYard ? _yard!.ToPicture(p, Size) : p);
        var query = PhysicsRayQueryParameters3D.Create(from, from + dir * _cam.Far);
        query.CollideWithAreas = true;
        query.CollideWithBodies = false;
        Godot.Collections.Dictionary hit = _viewport.World3D.DirectSpaceState.IntersectRay(query);

        MountKey? picked = null;
        if (hit.Count > 0 && hit["collider"].As<GodotObject>() is Area3D area && area.HasMeta("hp_index"))
            picked = new MountKey((HardpointKind)(int)area.GetMeta("hp_kind"), (byte)(int)area.GetMeta("hp_index"));
        // The ray misses when the click lands near-but-off a small sphere; the overlay's
        // 2D proximity doubles as the fallback so the dot and the hitbox always agree.
        picked ??= NearestAssignable(p, 14f);

        if (picked is MountKey key)
        {
            _idleTime = 0f;
            HardpointClicked?.Invoke(key);
        }
    }

    private MountKey? NearestAssignable(Vector2 screenPos, float maxDistPx)
    {
        MountKey? best = null;
        float bestD = maxDistPx;
        foreach (Mount m in _mounts)
        {
            if (!m.Assignable)
                continue;
            if (MountScreenPos(m) is not Vector2 sp)
                continue;
            float d = (sp - screenPos).Length();
            if (d < bestD)
            {
                bestD = d;
                best = m.Key;
            }
        }
        return best;
    }

    private void PlaceCamera()
    {
        if (_place == Place.Yard)
        {
            Vector3? focus = null;
            if (_yard!.Live && _model is { } model)
                foreach (var m in _mounts)
                    if (m.Key == _selectedKey)
                        focus = model.GlobalTransform * m.LocalPos;
            var all = new Rect2(Vector2.Zero, Size);
            var gap = Gap is { } free ? new Rect2(free.GlobalPosition - GlobalPosition, free.Size) : all;
            float fov;
            (fov, _cam.Transform) = _yard.Look(_zoom, focus, all, gap);
            SetLens(fov, Vector2.Zero);
            return;
        }
        if (_place == Place.Hangar)
        {
            if (_ring == null)
                return;
            Vector2 shift = ShiftToGap(RoomShipLine);
            float seen = Aspect + 2f * Mathf.Abs(shift.X) / Mathf.Max(1f, Size.Y); // moved aside, it shows more of one side
            float narrow = Mathf.Min(1f, RoomWidest / seen);
            SetLens(Mathf.RadToDeg(2f * Mathf.Atan(Mathf.Tan(Mathf.DegToRad(RoomFov) / 2f) * narrow)), shift);
            _cam.Transform = _ring.Eye(_zoom);
            return;
        }
        SetLens(Fov, ShiftToGap(0.5f));
        // Orbit-sphere placement around the origin (the model), same math as SectorOverview.
        float yaw = Mathf.DegToRad(_yawDeg);
        float pitch = Mathf.DegToRad(_pitchDeg);
        var dir = new Vector3(Mathf.Cos(pitch) * Mathf.Sin(yaw), Mathf.Sin(pitch), Mathf.Cos(pitch) * Mathf.Cos(yaw));
        _cam.Position = dir * _dist;
        _cam.LookAt(Vector3.Zero, Vector3.Up);
    }

    // How far to move the picture right and up (px) so that the ship, which stands in the middle of its width and at `line`
    // of its height, comes to the middle of the gap.
    private Vector2 ShiftToGap(float line)
    {
        if (Gap is not { } gap || Size.Y <= 0f)
            return Vector2.Zero;
        Vector2 middle = gap.GlobalPosition - GlobalPosition + gap.Size * 0.5f;
        return new Vector2(middle.X - Size.X * 0.5f, Size.Y * line - middle.Y);
    }

    // A camera whose lens is moved the other way moves the picture without turning the room.
    private void SetLens(float fovDeg, Vector2 shiftPx)
    {
        _halfHeight = Mathf.Tan(Mathf.DegToRad(fovDeg) / 2f);
        _shift = Size.Y > 0f ? shiftPx / Size.Y : Vector2.Zero;
        float height = 2f * _cam.Near * _halfHeight;
        _cam.SetFrustum(height, -_shift * height, _cam.Near, _cam.Far);
    }

    // The way into the picture at a point of it. (Godot's own ProjectRayNormal leaves out where the lens is.)
    private Vector3 RayThrough(Vector2 at)
    {
        float x = ((at.X / Size.X * 2f - 1f) * Aspect - 2f * _shift.X) * _halfHeight;
        float y = (1f - (at.Y / Size.Y + _shift.Y) * 2f) * _halfHeight;
        return (_cam.GlobalBasis * new Vector3(x, y, -1f)).Normalized();
    }
}
