using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;
using StellarAllegiance.Ui;

// Chase / cockpit camera. A Camera3D rigidly attached to the local ship each frame (ships fly
// along local +Z, so the third-person "behind" shot sits at local −Z and looks ahead). The camera
// runs a two-mode state machine:
//   • THIRD PERSON — the chase shot, dollied in/out along the framing with the scroll wheel.
//   • FIRST PERSON — the pilot's eye, parked at the hull's cockpit hardpoint.
// The two framings share EXACTLY the same basis (the ship's orientation, faced forward), so
// switching modes is a purely positional dolly between the chase offset and the cockpit offset —
// a brief eased blend, never a hard cut, so the pilot keeps their bearings. First person is the
// default (persisted per player), toggled with V, and reachable by zooming past the closest chase
// shot. When there is no local ship the camera parks at a wide overview of the sector.
//
// On top of that framing a pilot can look aside or behind while a key is held, and switch to one of
// Allegiance's outside cameras: the target close up, our last missile, a flyby shot of us and the target, a slow
// orbit of our own ship, or a chase shot that keeps facing the target.
public partial class CameraRig : Camera3D
{
    private static readonly Vector3 ChaseOffset = new Vector3(0f, 2.5f, -10f); // ship-local
    private static readonly Vector3 OverviewPos = new Vector3(600f, 750f, 1600f);

    // Fallback cockpit eye offset (ship-local) for a hull whose model carries no HP_Cockpit_0
    // marker — so first person never breaks on custom server content. Slightly above and ahead of
    // the origin, matching the authored scout eye point.
    private static readonly Vector3 CockpitFallback = new Vector3(0f, 0.5f, 1f);

    // A Camera3D looks down its local -Z, but the ship flies along +Z, so rotate the ship's basis
    // 180° about its OWN up to aim the camera along the ship's forward. Inheriting the ship's full
    // orientation (its up included) is the whole point: there is no world "up" in space, so
    // referencing one (as LookAt does) makes the view flip when you pitch toward vertical.
    private static readonly Basis FaceForward = new Basis(Vector3.Up, Mathf.Pi);

    // ChaseOffset suits hulls up to this long. A longer own hull scales the offset up in proportion, or a
    // capital ship's chase shot would start inside it.
    private const float ChaseFitLength = 10f;
    private float _chaseScale = 1f; // resolved per ship node; the death cam keeps the last one

    // Scroll-wheel zoom: multiply ChaseOffset to dolly the camera straight back along its current
    // framing. 1.0 is the tightest shot (the baseline offset above); the wheel only ever widens out
    // from there. Zooming IN past the tightest shot dives into first person instead (see HandleWheel).
    private const float MinZoom = 1f; // closest (default ChaseOffset)
    private const float MaxZoom = 24f; // widest pull-back
    private const float ZoomStep = 1.15f; // per wheel notch (matches SectorOverview feel)
    private float _zoom = MinZoom;

    // View-mode state. `_fpDesired` is the mode the player picked (persisted); `_blend` is the
    // animated position between chase (0) and cockpit (1). The two are decoupled so a mode change
    // mid-transition simply re-aims the blend toward the new target from wherever it currently sits.
    private const float TransitionSec = 0.3f; // edge-to-edge dolly time
    private bool _fpDesired;
    private float _blend; // 0 = third person, 1 = first person (linear param; eased when applied)

    // Launch cinematic: a fresh base spawn/respawn or pod-eject (flagged "Launched" on the ship node)
    // gets a brief external establishing shot parked ahead of the nose looking BACK at it, rigidly
    // tracking the ship, then eased into the player's chosen chase/cockpit framing — you watch the
    // ship punch out rather than blinking into your seat. A reconnect reclaim is NOT flagged.
    private const float LaunchCamHoldSec = 1.5f; // rigid external hold before the blend-out
    private const float LaunchAheadLengthMult = 4f; // camera ahead of the nose, in model lengths
    private const float LaunchRightWidthMult = 2f; // and off to the camera's right, in model widths
    private const float LaunchUpLengthMult = 0.5f; // mild vertical lift (art-tuning knob; ~ChaseOffset's ratio)
    private const float LaunchBlendOutSec = 0.6f; // softer/longer than the 0.3s mode-toggle dolly — a cinematic beat

    // Defensive fallbacks only — ShipModelLoader.Build always stashes the real extents. Length
    // reads ShipModelLoader.DefaultModelLength directly (single source, same CockpitFallback
    // philosophy: never break on odd content); width has no ShipModelLoader equivalent, so it
    // stays a local constant.
    private const float DefaultModelWidth = 3f;
    private float _launchCamT; // seconds remaining in the rigid hold; 0 = inactive
    private float _launchBlendT; // 0..1 progress of the blend-out into the normal framing
    private Transform3D? _launchFromPose; // frozen launch pose to blend FROM (null once blend done)
    private float _launchLen = ShipModelLoader.DefaultModelLength,
        _launchWidth = DefaultModelWidth;

    // True only once the dolly INTO first person has (nearly) finished — so the own hull stays
    // rendered while the camera moves in/out and hides only when actually in the cockpit. The
    // cross-system idiom (mirrors ZoomView.Active / SectorOverview.Active); false with no local ship.
    public static bool FirstPersonActive { get; private set; }

    // GUNNER first person (v42 crews slice 2): the wheel wound in past the tightest gun-cam shot (or
    // toggle_view while seated) puts the eye INSIDE the turret — on the mount, looking down the aim.
    // ShipRenderer hides the ridden hull while this is set (you can't see the deck from inside the
    // gun, and the hull would fill the view). Cleared the moment the seat is gone.
    public static bool TurretFirstPerson { get; private set; }

    // The camera is not looking along the nose (a held look, or an outside camera), so everything drawn around
    // the aim point is hidden.
    public static bool LookingAway { get; private set; }

    // The held looks: how far the view is turned from the nose, positive to the left. Look back with a side held
    // looks over that shoulder, as Allegiance's diagonal keys do.
    private const float LookSec = 0.15f; // to turn all the way round
    private float _lookYaw;

    // The outside cameras. Each is a toggle, and one that loses its subject holds its last shot for a moment, so
    // you see what became of it. Then the target cameras end; the missile camera shows the normal view until the
    // next missile.
    private enum OutsideCamera
    {
        None,
        Target,
        Missile,
        Flyby,
        Orbit,
        Track,
    }

    private const float OutsideHoldSec = 1f;
    private const float OutsideBlendSec = 0.35f;
    private const float MissileBack = 6f; // behind the missile, and above it
    private const float MissileUp = 1.2f;
    private const float FlybyRise = 0.25f; // how far above the side-on shot, as a slope
    private const float FlybyMargin = 1.25f;
    private static readonly Vector3 OrbitAxis = new Vector3(0.35f, 0.2f, 0.5f).Normalized(); // in the view: it rolls too
    private const float OrbitRate = 0.64f; // rad/s

    private OutsideCamera _outside; // what the player chose
    private (OutsideCamera Camera, ulong Subject) _shot; // what is on screen, None = the normal framing
    private Transform3D _outsidePose; // its last pose
    private float _outsideHold; // seconds the last pose may still be held
    private Vector3 _outsideUp = Vector3.Up; // carried along so the shot never rolls
    private Basis _orbit; // which way the orbit camera faces
    private Transform3D _shotFrom; // where the camera was when the shot changed, eased away from
    private float _shotBlend = 1f;

    // Cockpit eye offset, resolved from the hull's HP_Cockpit_0 marker and cached per ship node
    // instance (a respawn/pod-eject makes a new node, invalidating the cache naturally).
    private Node? _ship;
    private Vector3 _cockpitOffset = CockpitFallback;

    // Afterburner rumble: a subtle high-frequency rattle layered onto the framing while the burn is
    // lit, scaled by the ship's afterburner ramp (AbPower 0..1) so it fades in/out with the burn
    // rather than snapping. FIRST PERSON ONLY — you feel the shudder at the pilot's eye point, not on
    // the detached chase cam — so the amplitude scales with the FP blend and is zero in third person.
    // `_shakeTime` free-runs only while shaking so the layered sines stay smooth (no phase jump).
    private const float ShakePosAmp = 0.11f; // metres of positional jitter at full burn
    private const float ShakeRotAmp = 0.006f; // radians of angular shudder at full burn
    private float _shakeTime;

    private WorldRenderer _world = null!;
    private GameNetClient? _net; // which missile is our last one

    public override void _Ready()
    {
        _world = GetNode<WorldRenderer>("../WorldRenderer");
        _net = GetNodeOrNull<GameNetClient>("../GameNetClient");
        Far = 6000f;

        // Track this listener's own velocity so positional loops (the asteroid hum) pitch-bend into a
        // near-miss woosh as the ship streaks past. The emitter side sets the matching flag; both are
        // required for Godot to compute the doppler shift.
        DopplerTracking = DopplerTrackingEnum.IdleStep;

        // Default = first person, restoring the last mode the player toggled to.
        _fpDesired = UserPrefs.FirstPersonView;
        _blend = _fpDesired ? 1f : 0f;

        foreach (string a in OS.GetCmdlineUserArgs())
            if (a.StartsWith("--view-demo="))
                _demoDir = a["--view-demo=".Length..];
            // Seconds before the first step, for a run that needs drones to have arrived.
            else if (a.StartsWith("--view-demo-delay="))
                _demoWait = a["--view-demo-delay=".Length..].ToFloat();
    }

    public override void _Input(InputEvent @event)
    {
        // Same inputFree idiom the rest of the client gates keys on (ZoomView), plus a live local
        // ship: no view-mode changes while a full-screen overlay owns the screen (F3 overview reads
        // the wheel itself; chat/menus capture keys).
        bool inputFree = InputGate.FlightInputFree;
        // A crew gunner riding the captain's hull has no ship of their own but IS "in flight": the wheel
        // still dollies their chase shot (see HandleWheel's riding branch).
        bool riding = _world.Ships.Riding;
        if (!inputFree || (_world.Ships.LocalShip == null && !riding))
            return;

        // toggle_view flips modes WITHOUT touching _zoom, so toggling round-trips to the prior
        // framing. Rebindable via the InputMap (InputBindings), so it accepts a key or a pad button.
        if (@event.IsActionPressed(InputNames.ToggleView))
        {
            if (riding)
            {
                // A seated gunner toggles between the gun cam and the inside-the-turret view; an
                // unseated rider has no cockpit to sit in (left unhandled so nothing is starved).
                if (!TurretController.Active)
                    return;
                SetTurretFirstPerson(!TurretFirstPerson);
                GetViewport().SetInputAsHandled();
                return;
            }
            if (_outside != OutsideCamera.None)
                SetOutside(OutsideCamera.None); // back to the framing we left
            else
                SetDesiredMode(!_fpDesired);
            GetViewport().SetInputAsHandled();
            return;
        }

        var camera =
            @event.IsActionPressed(InputNames.ViewTarget) ? OutsideCamera.Target
            : @event.IsActionPressed(InputNames.ViewMissile) ? OutsideCamera.Missile
            : @event.IsActionPressed(InputNames.ViewFlyby) ? OutsideCamera.Flyby
            : @event.IsActionPressed(InputNames.ViewOrbit) ? OutsideCamera.Orbit
            : @event.IsActionPressed(InputNames.ViewTrack) ? OutsideCamera.Track
            : OutsideCamera.None;
        if (camera != OutsideCamera.None && !riding && InputGate.DigitsFree)
        {
            SetOutside(camera == _outside ? OutsideCamera.None : camera);
            GetViewport().SetInputAsHandled();
            return;
        }

        // A pilot whose wheel is the throttle zooms no more; toggle_view still switches the view.
        if (!riding && (@event.IsActionPressed(InputNames.ThrottleUp) || @event.IsActionPressed(InputNames.ThrottleDown)))
            return;
        if (_outside != OutsideCamera.None)
            return; // the wheel frames our own hull

        switch (@event)
        {
            case InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.WheelDown }:
                HandleWheel(down: true, riding);
                break;
            case InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.WheelUp }:
                HandleWheel(down: false, riding);
                break;
        }
    }

    // WheelDown narrows the shot; WheelUp widens it. The two ends of the zoom range hand off to the
    // view mode: winding IN past the closest chase shot dives into the cockpit, winding OUT of the
    // cockpit pulls back to the tightest chase framing.
    private void HandleWheel(bool down, bool riding)
    {
        // Riding a teammate's turret station: the wheel dollies the gun cam, and — exactly like the
        // pilot's cockpit hand-off — one more notch in from the tightest shot sits the gunner INSIDE
        // the turret, one notch out climbs back to the tightest gun cam. An unseated rider (no
        // station resolved) just dollies the chase shot.
        if (riding)
        {
            bool seated = TurretController.Active;
            if (down)
            {
                if (TurretFirstPerson)
                    return;
                if (seated && _zoom <= MinZoom + 1e-4f)
                    SetTurretFirstPerson(true);
                else
                    _zoom = Mathf.Max(MinZoom, _zoom / ZoomStep);
            }
            else if (TurretFirstPerson)
            {
                SetTurretFirstPerson(false);
                _zoom = MinZoom;
            }
            else
                _zoom = Mathf.Min(MaxZoom, _zoom * ZoomStep);
            return;
        }
        if (down) // narrower
        {
            if (_fpDesired)
                return; // already in the cockpit — WheelDown has nowhere closer to go
            if (_zoom <= MinZoom + 1e-4f)
                SetDesiredMode(true); // at the closest chase shot, one more notch dives to first person
            else
                _zoom = Mathf.Max(MinZoom, _zoom / ZoomStep);
        }
        else // wider
        {
            if (_fpDesired)
            {
                SetDesiredMode(false);
                _zoom = MinZoom; // pull back out of the cockpit to the tightest chase framing
            }
            else
                _zoom = Mathf.Min(MaxZoom, _zoom * ZoomStep);
        }
    }

    // Move the GUNNER between the gun cam and the inside-the-turret view. The mode itself isn't
    // persisted (a seat is transient, unlike the pilot's chosen framing), but it is
    // told the same way as the pilot's toggle.
    // Edge-guarded: the "seat is gone" reset below clears the flag without a word.
    private static void SetTurretFirstPerson(bool fp)
    {
        if (TurretFirstPerson == fp)
            return;
        TurretFirstPerson = fp;
        FlashView(FramingLabel(fp));
    }

    private static string FramingLabel(bool fp) => fp ? "cockpit" : "chase";

    private static void FlashView(string label) => HudAlerts.Say($"View: {label}");

    private void SetOutside(OutsideCamera camera)
    {
        if (NeedsTarget(camera) && FocusedThing() is null)
        {
            HudAlerts.Say("No target to look at", DesignTokens.Warn);
            return;
        }
        if (_outside == OutsideCamera.None)
            _outsideUp = GlobalTransform.Basis.Y;
        if (camera == OutsideCamera.Orbit)
            _orbit = GlobalTransform.Basis.Orthonormalized();
        _outside = camera;
        _outsideHold = 0f;
        FlashView(
            camera switch
            {
                OutsideCamera.Target => "target",
                OutsideCamera.Missile => "missile",
                OutsideCamera.Flyby => "flyby",
                OutsideCamera.Orbit => "orbit",
                OutsideCamera.Track => "tracking",
                _ => FramingLabel(_fpDesired),
            }
        );
    }

    private static bool NeedsTarget(OutsideCamera camera) =>
        camera is OutsideCamera.Target or OutsideCamera.Flyby or OutsideCamera.Track;

    // Back to the normal framing at once: the ship we were flying is gone, or a new one is here.
    private void DropOutside()
    {
        _outside = OutsideCamera.None;
        _shot = default;
        _shotBlend = 1f;
        _lookYaw = 0f;
        LookingAway = false;
        DopplerTracking = DopplerTrackingEnum.IdleStep;
    }

    // Change (and persist) the view mode. The blend animates toward it from its current value, so a
    // change mid-transition just reverses the dolly. A no-op if the mode is unchanged.
    private void SetDesiredMode(bool fp)
    {
        if (_fpDesired == fp)
            return;
        _fpDesired = fp;
        UserPrefs.SetFirstPersonView(fp);
        FlashView(FramingLabel(fp));
    }

    public override void _Process(double delta)
    {
        // The match just ended: every view gives way to the last garrison blowing up. In the frame or two
        // when our hull is already swept but the Ended snapshot is not here yet, hold still for it.
        bool endInbound = WorldRenderer.MatchOver && _world.Phase == MatchPhase.Active;
        if (MatchFinale.Active || endInbound)
        {
            FirstPersonActive = false;
            TurretFirstPerson = false;
            DropOutside();
            if (MatchFinale.Active)
                GlobalTransform = _world.Finale.CameraPose(GlobalTransform);
            return;
        }

        var ship = _world.Ships.LocalShip;
        if (ship != null || !_world.Ships.Riding)
            TurretFirstPerson = false; // the seat is gone (own launch / ride ended): back to a normal view
        if (ship == null)
        {
            FirstPersonActive = false; // no ship ⇒ never "in the cockpit" (hull-hide seam reads this)
            DropOutside();
            // RIDE-ALONG (v41 crews): seated on a teammate's turret station — chase THEIR hull with the
            // normal third-person framing, scaled by the ridden model's length so a 75 u capital keeps
            // the camera well outside its own geometry (the baseline offset frames a 4.5 u fighter). The
            // node's pose is already MatchClock-interpolated by RemoteShip, so this borrows that
            // timeline rather than starting one. Checked BEFORE the death-cam: taking a seat supersedes
            // any lingering hold.
            if (_world.Ships.RidingNode is { } ridden)
            {
                _ship = null; // our own next spawn must re-resolve its cockpit against a fresh node
                float len = ResolveModelExtents(ridden).Length;
                float scale = Mathf.Max(1f, len / ShipModelLoader.DefaultModelLength);
                Transform3D rt = ridden.GlobalTransform;
                // GUN CAM (v42 crews slice 2): once the gunner actually holds a station, the view stops
                // being a chase of someone else's hull and becomes the turret's own — parked just above
                // and behind the mount, looking straight down the aim, so the reticle at screen centre
                // IS where the bolts go. The slice-1 chase stays as the fallback for a rider with no
                // resolved station (a one-frame race, or a seat whose def hasn't streamed yet).
                if (TurretController.Active)
                {
                    GlobalTransform = GunCamPose(rt, scale);
                    return;
                }
                TurretFirstPerson = false; // no station resolved ⇒ nothing to sit inside
                GlobalTransform = new Transform3D(
                    rt.Basis * FaceForward,
                    rt.Origin + rt.Basis * (ChaseOffset * scale * _zoom)
                );
                return;
            }
            // Just died: hold the last chase framing on the death point for a beat so the player
            // sees their own blast up close (see WorldRenderer death-cam) before the view pulls back
            // to the wide overview. The death cam always frames the wreck from OUTSIDE (third person).
            if (_world.Ships.DeathCamActive)
            {
                Transform3D d = _world.Ships.DeathCamShipTransform;
                GlobalTransform = new Transform3D(
                    d.Basis * FaceForward,
                    d.Origin + d.Basis * (ChaseOffset * _chaseScale * _zoom)
                );
                return;
            }
            // A hull of ours is one snapshot away (a crew gunner promoted to captain of the hull they
            // were riding, or any spawn between the YouAre and its first row): hold the framing we
            // already have rather than snapping out to the battlefield overview for a frame or two.
            // The ship's own arrival re-frames us — and skips the launch cinematic, so the promoted
            // gunner's view simply becomes the pilot's from where the gun cam left it.
            if (_world.Ships.AwaitingLocalShip)
                return;
            GlobalPosition = OverviewPos;
            LookAt(Vector3.Zero, Vector3.Up);
            return;
        }

        if (StressCam.Enabled && StressCam.Pose(_world, delta, out var stressPose))
        {
            GlobalTransform = stressPose;
            return;
        }

        // A fresh ship node (spawn / respawn / pod-eject): re-resolve its cockpit eye point and snap
        // straight to the preferred mode with no dolly — you spawn already framed, you don't watch a
        // transition play out on birth.
        if (!ReferenceEquals(ship, _ship))
        {
            _ship = ship;
            DropOutside();
            _cockpitOffset = ResolveCockpit(ship);
            _chaseScale = Mathf.Max(1f, ResolveModelExtents(ship).Length / ChaseFitLength);
            _blend = _fpDesired ? 1f : 0f; // seeds the blend-out target = the player's chosen framing
            _launchBlendT = 0f;
            _launchFromPose = null;
            // A launch/eject plays the cinematic; anything else (reconnect reclaim) spawns already framed.
            if (ship.HasMeta("Launched"))
            {
                (_launchLen, _launchWidth) = ResolveModelExtents(ship);
                _launchCamT = LaunchCamHoldSec;
            }
            else
                _launchCamT = 0f;
        }

        // Advance the blend toward the desired mode over ~TransitionSec, edge to edge.
        float target = _fpDesired ? 1f : 0f;
        if (_blend != target)
        {
            float step = (float)delta / TransitionSec;
            _blend = _blend < target ? Mathf.Min(target, _blend + step) : Mathf.Max(target, _blend - step);
        }
        bool launchActive = _launchCamT > 0f || _launchFromPose.HasValue;

        // Rigidly attach to the ship's (smoothly interpolated) transform so the camera moves AND
        // rotates at EXACTLY the ship's rate — no smoothing lag, no world-up reference. Both framings
        // share the basis, so the transition is a pure ship-local positional lerp (smoothstep-eased)
        // between the chase offset and the cockpit offset; the ship's attitude stays locked the whole
        // time. CameraRig processes after the ship's node in tree order, so this reads the transform
        // the ship rendered this frame.
        float e = _blend * _blend * (3f - 2f * _blend); // smoothstep ease
        Vector3 offset = (ChaseOffset * _chaseScale * _zoom).Lerp(_cockpitOffset, e);
        Transform3D t = ship.GlobalTransform;
        Basis basis = t.Basis * FaceForward;

        // Afterburner rumble (first person only). Fade the rattle in with the burn ramp AND the FP
        // blend (e), so third person (e≈0) stays rock-steady and the shudder grows as you dolly into
        // the cockpit. Layered incommensurate sines give a smooth, non-repeating jitter per axis —
        // jitters the ship-local framing offset for translation and tacks a faint roll/pitch onto the
        // shared basis for a felt "shudder".
        float amp = ship.AbPower * e;
        if (amp > 0.001f)
        {
            _shakeTime += (float)delta;
            float f1 = _shakeTime * 37f,
                f2 = _shakeTime * 53f,
                f3 = _shakeTime * 71f;
            offset +=
                new Vector3(
                    Mathf.Sin(f1) + 0.5f * Mathf.Sin(f2 * 1.7f),
                    Mathf.Sin(f2 + 1.3f) + 0.5f * Mathf.Sin(f3 * 1.3f),
                    Mathf.Sin(f3 + 2.1f) + 0.5f * Mathf.Sin(f1 * 1.9f)
                ) * (ShakePosAmp * amp / 1.5f);
            float pitch = Mathf.Sin(f1 * 1.1f + 1.9f) * ShakeRotAmp * amp;
            float roll = Mathf.Sin(f2 * 0.9f + 0.7f) * ShakeRotAmp * amp;
            basis = basis * new Basis(Vector3.Right, pitch) * new Basis(Vector3.Forward, roll);
        }

        _lookYaw = launchActive ? 0f : Mathf.MoveToward(_lookYaw, HeldLook(), (float)delta * Mathf.Pi / LookSec);
        if (_lookYaw != 0f)
            basis *= new Basis(Vector3.Up, _lookYaw);
        Transform3D normalPose = new Transform3D(basis, t.Origin + t.Basis * offset);

        // Launch cinematic overrides the normal framing: an external shot rigidly ahead of the nose for
        // the hold, then an eased release INTO normalPose (never a hard cut). Inactive ⇒ pose = normalPose.
        Transform3D pose = normalPose;
        if (_launchCamT > 0f)
        {
            _launchCamT -= (float)delta;
            Transform3D launchPose = ComputeLaunchPose(t, _launchLen, _launchWidth);
            if (_launchCamT > 0f)
                pose = launchPose; // still holding rigidly ahead of the nose
            else
            {
                _launchFromPose = launchPose; // hold just expired — freeze it; the release begins below this frame
                _launchBlendT = 0f;
            }
        }
        if (_launchFromPose is { } from)
        {
            _launchBlendT = Mathf.Min(1f, _launchBlendT + (float)delta / LaunchBlendOutSec);
            float be = _launchBlendT * _launchBlendT * (3f - 2f * _launchBlendT); // smoothstep — same ease as the mode dolly
            pose = from.InterpolateWith(normalPose, be);
            if (_launchBlendT >= 1f)
                _launchFromPose = null;
        }

        GlobalTransform = launchActive ? pose : WithOutside(pose, t, (float)delta);

        // Hide the own hull only once we're (essentially) all the way into the cockpit, so it stays
        // rendered throughout the dolly both directions — but NEVER during the launch cinematic, whose
        // whole point is an external shot of the hull (and _blend snaps to 1 instantly for an FP player).
        // It goes by the shot on screen, not the camera chosen: the missile camera shows the cockpit until there is a
        // missile to follow.
        FirstPersonActive = !launchActive && _blend >= 0.98f && _shot.Camera == OutsideCamera.None && _shotBlend >= 1f;

        if (_demoDir != null)
            RunDemo(delta);
    }

    // The look the held keys ask for, as a turn from the nose.
    private float HeldLook()
    {
        if (_outside != OutsideCamera.None || !InputGate.FlightInputFree || !InputGate.DigitsFree)
            return 0f;
        int side =
            (Input.IsActionPressed(InputNames.LookLeft) ? 1 : 0) - (Input.IsActionPressed(InputNames.LookRight) ? 1 : 0);
        if (!Input.IsActionPressed(InputNames.LookBack))
            return side * Mathf.Pi / 2f;
        return side != 0 ? side * Mathf.Pi * 0.75f
            : _lookYaw < 0f ? -Mathf.Pi
            : Mathf.Pi;
    }

    // The outside camera's shot when there is one, eased into from wherever the camera was; else `normal`.
    private Transform3D WithOutside(Transform3D normal, Transform3D ship, float delta)
    {
        var shot = _shot;
        _shot = default;
        _outsideHold -= delta;
        if (OutsideShot(ship, delta) is { } live)
        {
            _shot = (_outside, live.Subject);
            _outsidePose = live.Pose;
            _outsideHold = _outside == OutsideCamera.Track ? 0f : OutsideHoldSec; // our own ship would fly out of it
        }
        else if (_outside != OutsideCamera.None && _outsideHold > 0f)
            _shot = shot;
        else if (NeedsTarget(_outside))
        {
            _outside = OutsideCamera.None;
            FlashView(FramingLabel(_fpDesired));
        }

        if (_shot != shot)
        {
            _shotFrom = GlobalTransform;
            _shotBlend = 0f;
        }
        bool outside = _shot.Camera != OutsideCamera.None;
        LookingAway = outside || _shotBlend < 1f || Mathf.Abs(_lookYaw) > 0.02f;

        // The camera jumps far faster than anything flies, which would bend every engine around it.
        var doppler = outside || _shotBlend < 1f ? DopplerTrackingEnum.Disabled : DopplerTrackingEnum.IdleStep;
        if (DopplerTracking != doppler)
            DopplerTracking = doppler;

        Transform3D pose = outside ? _outsidePose : normal;
        if (_shotBlend >= 1f)
            return pose;
        _shotBlend = Mathf.Min(1f, _shotBlend + delta / OutsideBlendSec);
        return _shotFrom.InterpolateWith(pose, Mathf.SmoothStep(0f, 1f, _shotBlend));
    }

    // The chosen camera's shot of what is there now, or null when its subject is not in sight.
    private (Transform3D Pose, ulong Subject)? OutsideShot(Transform3D ship, float delta)
    {
        Vector3 me = ship.Origin;
        float ownReach = _outside is OutsideCamera.Orbit or OutsideCamera.Track
            ? 5f + 2.5f * ResolveModelExtents(_world.Ships.LocalShip!).Length
            : 0f;
        switch (_outside)
        {
            // Close up, from our side of it.
            case OutsideCamera.Target when FocusedThing() is { } target:
            {
                Vector3 dir = Toward(me, target.Pos);
                Vector3 eye = target.Pos - dir * (5f + 2f * target.Radius);
                return (new Transform3D(Basis.LookingAt(dir, UpAcross(dir)), eye), TargetMarkers.FocusedId);
            }
            // Side-on to the line between us, far enough back for both.
            case OutsideCamera.Flyby when FocusedThing() is { } target:
            {
                Vector3 line = Toward(me, target.Pos);
                Vector3 up = UpAcross(line);
                Vector3 back = (line.Cross(up) + up * FlybyRise).Normalized();
                Vector2 view = GetViewport().GetVisibleRect().Size;
                float tan = Mathf.Tan(Mathf.DegToRad(Fov) * 0.5f);
                float wide = tan * Mathf.Max(0.5f, view.X / Mathf.Max(1f, view.Y));
                float half = me.DistanceTo(target.Pos) * 0.5f + target.Radius;
                float distance = FlybyMargin * Mathf.Max(half / wide, target.Radius / tan) + target.Radius;
                Vector3 eye = (me + target.Pos) * 0.5f + back * distance;
                return (new Transform3D(Basis.LookingAt(-back, up), eye), TargetMarkers.FocusedId);
            }
            // Over the missile's shoulder at what it is after; one that is after nothing looks back at us.
            case OutsideCamera.Missile
                when _net?.Awareness.LastMissile is > 0 and var id
                    && _world.Missiles.Nodes.TryGetValue(id, out var missile)
                    && missile.Visible:
            {
                Vector3 at = missile.GlobalPosition;
                Vector3 aim =
                    _net.MissileRows.TryGetValue(id, out var row)
                    && row.TargetShipId != 0
                    && _world.Ships.Nodes.TryGetValue(row.TargetShipId, out var prey)
                        ? prey.GlobalPosition
                        : me;
                Vector3 dir = Toward(at, aim);
                Vector3 up = UpAcross(dir);
                return (new Transform3D(Basis.LookingAt(dir, up), at - dir * MissileBack + up * MissileUp), id);
            }
            // Turning slowly around our own ship.
            case OutsideCamera.Orbit:
                _orbit = (_orbit * new Basis(OrbitAxis, OrbitRate * delta)).Orthonormalized();
                return (new Transform3D(_orbit, me + _orbit.Z * ownReach), 0);
            // Behind and above our own ship, facing the target wherever our nose points.
            case OutsideCamera.Track when FocusedThing() is { } target:
            {
                Vector3 dir = Toward(me, target.Pos);
                Vector3 up = UpAcross(dir);
                return (
                    new Transform3D(Basis.LookingAt(dir, up), me + (up * 0.25f - dir) * ownReach),
                    TargetMarkers.FocusedId
                );
            }
        }
        return null;

        Vector3 Toward(Vector3 from, Vector3 to) =>
            from.DistanceSquaredTo(to) > 0.01f ? (to - from).Normalized() : ship.Basis.Z.Normalized();
    }

    // The carried up, turned just enough to be square to `dir`.
    private Vector3 UpAcross(Vector3 dir)
    {
        Vector3 up = _outsideUp - dir * _outsideUp.Dot(dir);
        if (up.LengthSquared() < 1e-4f)
            up = dir.Cross(Mathf.Abs(dir.X) < 0.9f ? Vector3.Right : Vector3.Up);
        return _outsideUp = up.Normalized();
    }

    // Where the focused ship, base or rock is, and how big.
    private (Vector3 Pos, float Radius)? FocusedThing()
    {
        ulong focus = TargetMarkers.FocusedId;
        if (GameContent.IsBaseLock(focus))
        {
            ulong id = GameContent.BaseIdOf(focus);
            return _world.Bases.Info(id) is { } b ? (b.Node.GlobalPosition, _world.Bases.RadiusOf(id)) : null;
        }
        if (GameContent.IsAsteroidFocus(focus))
        {
            ulong id = GameContent.AsteroidIdOf(focus);
            return _world.Asteroids.Nodes.TryGetValue(id, out var node) && _world.Asteroids.GetAsteroid(id) is { } rock
                ? (node.GlobalPosition, rock.CurrentRadius > 0f ? rock.CurrentRadius : rock.Radius)
                : null;
        }
        return focus != 0 && _world.Ships.Nodes.TryGetValue(focus, out var ship)
            ? (ship.GlobalPosition, ResolveModelExtents(ship).Length * 0.5f)
            : null;
    }

    // Marker-first cockpit lookup: convert the hull's HP_Cockpit_0 node into ship-local space (so it
    // honors both the def-seeded marker AND any future GLB-authored override, and survives hull
    // scaling). Falls back to CockpitFallback when the model carries no cockpit node.
    private static Vector3 ResolveCockpit(Node3D ship)
    {
        var shipModel = ship.GetNodeOrNull<Node3D>("ShipModel");
        if (shipModel?.FindChild("HP_Cockpit_0", recursive: true, owned: false) is Node3D cockpit)
            return ship.GlobalTransform.AffineInverse() * cockpit.GlobalTransform.Origin;
        return CockpitFallback;
    }

    // Gun-cam framing knobs (multiplied by the hull's size scale and the wheel dolly), in the
    // GUNNER'S OWN look frame: lifted along their up and pulled back along their aim, so the shot is
    // framed exactly the way the chase shot frames a pilot's hull — the eye sits over the shoulder of
    // the gun and the framing never changes character as the gun sweeps.
    private const float GunCamUp = 0.6f;
    private const float GunCamBack = 2.5f;
    private const float GunCamClear = 0.3f; // the eye's floor above the mount, along the zenith

    // Inside the turret: the eye sits just up the zenith from the mount point — enough to clear the
    // mount's own base ring, never so far the gun reads as "hovering".
    private const float GunInsideUp = 0.2f;

    // The turret's eye: over the gunner's own mount, looking where THEY look with THEIR up — a free
    // look, and since the look IS the gun's aim the reticle sits dead centre in it.
    // The whole look basis arrives ship-local from TurretController (that is what the wire speaks),
    // so it is rotated into world space through the ridden hull's live pose — the camera then
    // inherits the captain's manoeuvres for free, exactly as a seat welded to the hull would. No
    // zenith-projected up and no horizon-only pull-back: both were reference frames outside the
    // gunner's own, and both are what made the view spin as the aim neared the mount's pole.
    private Transform3D GunCamPose(Transform3D ship, float scale)
    {
        Basis look = ship.Basis * TurretController.CamBasis; // Z = the look (= the aim), Y = the gunner's up
        Vector3 aim = look.Z.Normalized();
        Vector3 up = look.Y.Normalized();
        Vector3 zenith = (ship.Basis * TurretController.Zenith).Normalized();
        Vector3 mount = ship.Origin + ship.Basis * TurretController.Station;

        // A Camera3D looks down its own −Z, so the basis is built with +Z opposite the look — the same
        // reason the chase shot multiplies the ship basis by FaceForward. X = Y × Z keeps it
        // right-handed (a mirrored basis would flip the whole view left-to-right).
        // The eye sits off the firing line, so it toes in on the aim point: the reticle stays dead centre
        // wherever the eye is.
        Transform3D Framed(Vector3 eye)
        {
            Vector3 back = (eye - (mount + aim * TurretController.AimRange)).Normalized();
            Vector3 right = up.Cross(back).Normalized();
            return new Transform3D(new Basis(right, back.Cross(right), back), eye);
        }

        // Framed on the GUN, not the hull it is bolted to: a capital's turret is small against its hull.
        scale *= TurretController.Seat?.Hp.TurretSize ?? 1f;

        if (TurretFirstPerson)
            return Framed(mount + zenith * (GunInsideUp * scale));

        // Never BELOW the mount's own deck: looking up, the pull-back runs into the captain's hull. Move
        // the eye IN toward the gun as the look climbs, so the shots still leave from right under it, and
        // lift along the zenith only for what is left (past the pole). This is the ONE place the zenith
        // still has a say — as a floor on the eye, not as the view's up.
        float dolly = scale * _zoom;
        float clear = GunCamClear * scale;
        float rise = GunCamUp * dolly * up.Dot(zenith);
        float climb = aim.Dot(zenith);
        float pull = GunCamBack * dolly;
        if (rise - pull * climb < clear && climb > 0f)
            pull = Mathf.Clamp((rise - clear) / climb, 0f, pull);
        Vector3 eye = mount + up * (GunCamUp * dolly) - aim * pull;
        float lift = clear - (eye - mount).Dot(zenith);
        if (lift > 0f)
            eye += zenith * lift;
        return Framed(eye);
    }

    // Model length/width for the launch-cam framing, off the "ShipModel" child's meta (stashed by
    // ShipModelLoader.Build). Mirrors ResolveCockpit's node lookup; falls back to sane defaults when
    // the meta is absent or degenerate (odd server content), so the cinematic never frames to zero.
    private static (float Length, float Width) ResolveModelExtents(Node3D ship)
    {
        var shipModel = ship.GetNodeOrNull<Node3D>("ShipModel");
        float len = shipModel?.GetMeta("ModelLength", 0f).AsSingle() ?? 0f;
        float wid = shipModel?.GetMeta("ModelWidth", 0f).AsSingle() ?? 0f;
        return (len > 0.01f ? len : ShipModelLoader.DefaultModelLength, wid > 0.01f ? wid : DefaultModelWidth);
    }

    // The rigid launch-cam pose from the ship's transform `t`: parked ahead of the nose (+Z) and off to
    // the camera's right, looking BACK at the nose. Uses the ship's OWN up (no world up in space) and
    // deliberately skips FaceForward — the cam faces opposite the ship, so LookingAt(dir, shipUp) with
    // `dir` pointing from the cam back toward the nose is already the correct facing.
    private static Transform3D ComputeLaunchPose(Transform3D t, float len, float width)
    {
        Vector3 offset = new Vector3(width * LaunchRightWidthMult, len * LaunchUpLengthMult, len * LaunchAheadLengthMult);
        Vector3 camPos = t.Origin + t.Basis * offset;
        Vector3 nose = t.Origin + t.Basis * new Vector3(0f, 0f, len * 0.5f);
        Vector3 dir = (nose - camPos).Normalized();
        Basis basis = Basis.LookingAt(dir, t.Basis.Y);
        return new Transform3D(basis, camPos);
    }

    // ---- --view-demo=<dir>: scripted self-drive for screenshot verification --------
    // Synthesizes real key + wheel events through Input.ParseInputEvent (the normal input
    // pipeline — the same _Input handler a player reaches), snapshotting after each step INCLUDING a
    // couple of mid-transition frames that prove the animated dolly keeps the hull on screen while
    // moving. Then the held looks, the target keys, the outside cameras and the label modes. Pair with --autofly (needs a
    // live local ship); quits when done.

    private string? _demoDir;
    private int _demoStep;
    private double _demoWait = 2.0; // let the autofly spawn + first snapshots settle

    private void RunDemo(double delta)
    {
        _demoWait -= delta;
        if (_demoWait > 0)
            return;
        _demoWait = 0.8;
        switch (_demoStep++)
        {
            case 0:
                Snap("01-fp-default");
                break; // spawns in first person (default)
            case 1:
                Tap(Key.V);
                break; // FP -> 3P
            case 2:
                Snap("02-third");
                break;
            case 3:
                Tap(Key.V);
                _demoWait = 0.15;
                break; // 3P -> FP; short wait to catch the dolly
            case 4:
                Snap("03-fp-mid-transition");
                break; // hull still visible mid-blend
            case 5:
                Snap("04-fp");
                break; // settled first person
            case 6:
                Wheel(MouseButton.WheelUp);
                break; // FP -> 3P (zoom snaps to MinZoom)
            case 7:
                Snap("05-wheel-out-third");
                break;
            case 8:
                Wheel(MouseButton.WheelDown);
                _demoWait = 0.15;
                break; // at MinZoom -> auto FP
            case 9:
                Snap("06-wheel-in-fp-mid");
                break; // mid dolly again
            case 10:
                Snap("07-wheel-in-fp");
                Hold(Key.Key8, true);
                break;
            case 11:
                Snap("08-look-left");
                Hold(Key.Key9, true);
                break;
            case 12:
                Snap("09-look-back-over-left");
                Hold(Key.Key8, false);
                break;
            case 13:
                Snap("10-look-back");
                Hold(Key.Key9, false);
                break;
            case 14:
                Snap("11-ahead-again");
                Tap(Key.B); // friendly base
                break;
            case 15:
                Snap("12-friendly-base");
                Tap(Key.End);
                break;
            case 16:
                Snap("13-target-camera-base");
                Tap(Key.F); // enemy ship
                break;
            case 17:
                Snap("14-target-camera-enemy");
                Tap(Key.F8);
                break;
            case 18:
                Snap("15-flyby-enemy");
                Tap(Key.F7);
                _demoWait = 3; // time to lock and launch, for a run that shoots missiles
                break;
            case 19:
                Snap("16-missile-camera");
                Tap(Key.V); // back to the framing we left
                break;
            case 20:
                Snap("17-normal-again");
                Tap(Key.Key5); // whoever hurts us most
                break;
            case 21:
                Snap("18-attacker");
                Tap(Key.Key7); // our order's target
                break;
            case 22:
                Snap("19-order");
                Tap(Key.Key2);
                break;
            case 23:
                Snap("20-cleared");
                Tap(Key.Period); // labels, from their default
                break;
            case 24:
                Snap("21-labels-target");
                Tap(Key.Period);
                break;
            case 25:
                Snap("22-labels-none");
                Tap(Key.Period);
                break;
            case 26:
                Snap("23-labels-all");
                Tap(Key.Period);
                Tap(Key.F10);
                _demoWait = 2;
                break;
            case 27:
                Snap("24-orbit");
                Tap(Key.Key5);
                break;
            case 28:
                Tap(Key.F12);
                break;
            case 29:
                Snap("25-tracking");
                Tap(Key.V);
                break;
            case 30:
                Snap("26-attacker");
                Tap(Key.U); // an enemy base, wherever it is
                break;
            case 31:
                Snap("27-enemy-base");
                Hold(Key.Key9, true); // back, where the gate is
                break;
            case 32:
                Snap("28-nav-gate");
                Hold(Key.Key9, false);
                Hold(Key.F3, true);
                break;
            case 33:
                Hold(Key.F3, false);
                Snap("29-map");
                Tap(Key.Period);
                Tap(Key.Delete);
                break;
            case 34:
                Snap("30-map-next-labels-order-dropped");
                GetTree().Quit();
                break;
        }
    }

    private static void Tap(Key k)
    {
        Hold(k, true);
        Hold(k, false);
    }

    private static void Hold(Key k, bool down) =>
        Input.ParseInputEvent(
            new InputEventKey
            {
                Keycode = k,
                PhysicalKeycode = k,
                Pressed = down,
            }
        );

    private static void Wheel(MouseButton b)
    {
        Input.ParseInputEvent(new InputEventMouseButton { ButtonIndex = b, Pressed = true });
        Input.ParseInputEvent(new InputEventMouseButton { ButtonIndex = b, Pressed = false });
    }

    private void Snap(string name)
    {
        GetViewport().GetTexture().GetImage().SavePng($"{_demoDir}/{name}.png");
        GD.Print($"VIEW_DEMO_SHOT:{name}");
    }
}
