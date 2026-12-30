using System;
using System.Collections.Generic;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;

namespace StellarAllegiance.Ui;

// =====================================================================
//  LoadoutPreview.cs — HANGAR 3D SHIP VIEWER (SubViewport-in-UI)
//
//  A self-contained 3D viewer for the loadout screen: its own SubViewport WORLD (the
//  main scene's environment/lights don't reach it and its contents never leak into the
//  game view), the ship built by ShipModelLoader, and click-picking of its weapon hardpoints.
//
//  It fills the screen behind the docked screen's columns, and the ship stands in the hangar
//  (HangarRing). A hull too long for that room, or a build without its model, gets the plain view:
//  the ship in front of a holo backdrop, with the camera orbiting it.
//
//  Interaction contract (HardpointMarkerOverlay, over the gap where the ship is, passes the input on):
//    - left-drag turns the plate the ship stands on (plain view: orbits), wheel / pinch zooms;
//      idle for a moment -> slow auto-spin
//    - in the hangar, picking a mount brings the camera close; picking another ship takes it back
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

    // One pickable/markable mount on the current model. Assignable = a mount this screen edits or
    // claims (weapon slots in the hangar, turret stations always); the rest render as dim inert dots.
    public readonly record struct Mount(HardpointDef Hp, Vector3 LocalPos, bool Assignable)
    {
        public MountKey Key => new(Hp.Kind, Hp.Index);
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
    private const float RoomWidest = 21f / 9f; // on a wider screen the camera would see past the room's front edge
    private const float ZoomNotch = 0.2f; // of the way from the far view of the hangar to the near one
    private const float ZoomEase = 4.5f; // per second
    private const float RoomySize = 6f; // ships up to this length can be seen from right beside the plate
    private const float FadeSeconds = 0.2f; // between the hangar and the plain view
    private const float LightUpSeconds = 0.45f; // from dark, once the hangar is loaded
    private const float MaxLines = 1080f; // drawn no taller than this: a 4K screen would cost four times as much

    private SubViewport _viewport = null!;
    private Camera3D _cam = null!;
    private Node3D? _model;
    private (byte Class, bool TurretsOnly)? _shown;

    private HangarRing? _ring; // null until its model is loaded
    private (Node3D Ship, int Order)? _early; // picked before the hangar was there
    private Godot.Environment _roomAir = null!;
    private Node3D _plain = null!; // the plain view's lights and ship
    private Godot.Environment _plainAir = null!;
    private HoloBackdrop _plainBackdrop = null!;
    private bool _inRoom;
    private float _zoom; // 0 = the far view of the hangar, 1 = the near one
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

        Resized += FitDetail;
        HangarModel.Load(); // Hud has mostly asked for it before
        EnterView(room: HangarModel.Available);
        OpenRoom();
        PlaceCamera();
    }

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
            if (_inRoom && !HangarModel.Available)
            {
                EnterView(room: false); // it could not be loaded
                if (_early is { } waiting)
                    _plain.AddChild(waiting.Ship);
                _early = null;
            }
            return;
        }
        _ring = ring;
        _ring.Visible = _inRoom;
        _viewport.AddChild(_ring);
        if (_inRoom)
            FadeIn(LightUpSeconds);
        if (_early is not var (ship, order))
            return;
        _early = null;
        _ring.Show(ship, order);
    }

    // The hangar is drawn as sharp as the player's setting for the main view says, up to a limit.
    private void FitDetail()
    {
        float scale = _inRoom ? Mathf.Min(GetTree().Root.Scaling3DScale, MaxLines / Mathf.Max(Size.Y, MaxLines)) : 1f;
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

    // Switches between the hangar and the plain view.
    private void EnterView(bool room)
    {
        _inRoom = room;
        if (_ring != null)
            _ring.Visible = room;
        _plain.Visible = !room;
        _plainBackdrop.Visible = !room;
        _viewport.TransparentBg = !room;
        _cam.Environment = room ? _roomAir : _plainAir;
        FitDetail();
        FadeIn(FadeSeconds);
    }

    private void FadeIn(float seconds)
    {
        _fade?.Kill();
        Modulate = Colors.Transparent;
        if (_inRoom && _ring == null)
            return; // nothing to see yet: OpenRoom calls this again
        _fade = CreateTween();
        _fade.TweenProperty(this, "modulate", Colors.White, seconds);
    }

    // The sub-world needs its own lighting: cool ambient so the dark side stays
    // readable, a warm key from camera-left, and a cyan rim from behind for the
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

        var rim = new DirectionalLight3D { LightColor = DesignTokens.TeamAccentBase, LightEnergy = 0.5f };
        rim.RotationDegrees = new Vector3(20f, 200f, 0f);
        world.AddChild(rim);
    }

    // Swap the previewed hull. Builds the new one via the same loader the game uses (so the preview IS
    // the ship, hardpoints included). In the hangar it waits in the next bay and the camera turns there;
    // in the plain view it replaces the old one at the origin, framed off the class's silhouette length.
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
        float len =
            defs.TryGetShipDef(classId, out ShipClassDef def) && def.ModelLength > 0f
                ? def.ModelLength
                : ShipModelLoader.DefaultModelLength;
        _dist = len * 1.9f;
        _minDist = len * 0.9f;
        _maxDist = len * 5f;

        bool room = HangarModel.Available && len <= HangarRing.MaxShipLength;
        if (!_inRoom || _ring == null)
            old?.QueueFree(); // the ring frees its own ships
        _early = null;
        if (room != _inRoom)
        {
            if (_inRoom)
                _ring?.Clear();
            EnterView(room);
        }
        if (room)
        {
            int order = defs.BuildableShips().FindIndex(s => s.ClassId == classId);
            if (_ring != null)
                _ring.Show(_model, order);
            else
                _early = (_model, order);
            _zoomGoal = 0f;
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
            _mounts.Add(new Mount(hp, pos, assignable));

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
        if (_model is not { } model || !model.IsInsideTree() || (_inRoom && _ring is not { Turning: false }))
            return null;
        Vector3 at = model.GlobalTransform * m.LocalPos;
        return _cam.IsPositionBehind(at) ? null : _cam.UnprojectPosition(at);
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
                if (_dragging && _inRoom)
                {
                    _ring?.TurnPlates(mm.Relative.X * OrbitPerPixel);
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
            if (_idleTime >= IdleSpinDelay && !_inRoom)
            {
                _yawDeg += IdleSpinRate * (float)delta;
                PlaceCamera();
            }
            else if (_idleTime >= IdleSpinDelay && _selectedKey == null)
                _ring?.TurnPlates(IdleSpinRate * (float)delta);
        }
        OpenRoom();
        if (_inRoom && _ring != null)
        {
            float goal = _ring.Turning ? 0f : _zoomGoal;
            _zoom = Mathf.Lerp(_zoom, goal, 1f - Mathf.Exp(-ZoomEase * (float)delta));
            _ring.Advance((float)delta, _zoom);
            PlaceCamera();
        }

        // Hover = nearest assignable mount within a comfortable screen distance. 2D
        // proximity (not the ray) so the affordance is forgiving on small mounts.
        HoverKey = NearestAssignable(_mousePos, 20f);

        UpdateCloakPreview(delta);
    }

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

        Vector3 from = _cam.ProjectRayOrigin(p);
        Vector3 dir = _cam.ProjectRayNormal(p);
        var query = PhysicsRayQueryParameters3D.Create(from, from + dir * 200f);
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
        if (_inRoom)
        {
            if (_ring == null)
                return;
            float aspect = Size.Y > 0f ? Size.X / Size.Y : 1f;
            float narrow = Mathf.Min(1f, RoomWidest / aspect);
            _cam.Fov = Mathf.RadToDeg(2f * Mathf.Atan(Mathf.Tan(Mathf.DegToRad(RoomFov) / 2f) * narrow));
            _cam.Transform = _ring.Eye(_zoom);
            return;
        }
        _cam.Fov = Fov;
        // Orbit-sphere placement around the origin (the model), same math as SectorOverview.
        float yaw = Mathf.DegToRad(_yawDeg);
        float pitch = Mathf.DegToRad(_pitchDeg);
        var dir = new Vector3(Mathf.Cos(pitch) * Mathf.Sin(yaw), Mathf.Sin(pitch), Mathf.Cos(pitch) * Mathf.Cos(yaw));
        _cam.Position = dir * _dist;
        _cam.LookAt(Vector3.Zero, Vector3.Up);
    }
}
