using Godot;
using StellarAllegiance.Ui;

// A prograde velocity marker: a small circle on the HUD sitting where the subject's velocity
// vector points — i.e. the direction it is actually TRAVELING, independent of where the guns are
// AIMING (the aim reticle in TargetMarkers shows aim). The ship has true 6DOF flight, so
// strafing/drifting makes travel diverge from aim; this gives the player a cue for "where am I
// actually going."
//
// A crew GUNNER gets it too, off the hull they RIDE (v42 crews slice 2c): they can't steer it, but
// knowing which way the captain is actually carrying them is exactly how a gunner leads a shot. The
// forward-hemisphere gate is measured against the FIRING LINE in both seats — the pilot's nose, the
// gunner's turret aim — so "behind me" always means behind where I am looking.
//
// A dim pale ring with a center dot and two faint dots trailing back toward the ship, plainer than the aim reticle,
// which has spokes. The speed itself stands under the crosshair (SystemRing).
//
// Only shown while moving forward: when traveling backwards the prograde point falls behind
// the camera (and the forward-hemisphere gate hides it explicitly), and below a small speed
// it's hidden so it doesn't jitter when nearly stationary. The screen position is smoothed
// frame-to-frame so the marker glides rather than snapping with per-frame velocity noise.
// Pure overlay — reads render transforms + the camera and draws, never touching authoritative
// state. Wired up by the Hud.
public partial class VelocityIndicator : Control
{
    private const float MinSpeed = 2f; // hide below this (u/s) to avoid jitter at rest
    private const float MarkerRange = 500f; // project this far along velocity (vanishing point of heading)
    private const float Radius = 13f; // marker ring radius (px) — design's ~26px diameter
    private const float SmoothRate = 12f; // exponential smoothing rate (higher = snappier)

    private static readonly Color RingColor = new(DesignTokens.HudText, 0.5f);
    private static readonly Color DotColor = new(DesignTokens.HudText, 0.8f);

    private WorldRenderer _world = null!;
    private Camera3D _camera = null!;
    private DefRegistry _defs = null!; // HudSubject resolves the seat's gun/reach through it

    // Mirror TargetMarkers: project through the F3 overview camera while it's active, else the
    // flight chase camera. Resolved per-access so it follows the toggle live.
    private Camera3D Cam => SectorOverview.ActiveCamera ?? _camera;

    private Vector2 _smoothed; // smoothed screen position the marker is drawn at
    private bool _visible; // whether the marker should draw this frame
    private Vector2 _trailDir; // unit screen vector ship->marker; the trail streams back along it
    private bool _hasTrail; // whether the ship centre projected in front (so a trail can draw)

    // Wired up by the Hud (which already resolves these siblings).
    public void Init(WorldRenderer world, Camera3D camera, DefRegistry defs)
    {
        _world = world;
        _camera = camera;
        _defs = defs;
        SetAnchorsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore; // never eat clicks meant for the game
    }

    public override void _Process(double delta)
    {
        // Hidden while the telescopic scope or F3 map owns the centre HUD, or the view is off the nose.
        Visible = !ZoomView.Active && !SectorOverview.Active && !CameraRig.LookingAway;
        if (!Visible)
            return;
        bool wasVisible = _visible;
        _visible = TryGetTarget(out Vector2 target);
        if (_visible)
        {
            // Snap on (re)appearance so it doesn't glide in from a stale position; otherwise
            // ease toward the target with frame-rate-independent exponential smoothing.
            _smoothed = wasVisible ? _smoothed.Lerp(target, 1f - Mathf.Exp(-SmoothRate * (float)delta)) : target;
        }
        QueueRedraw();
    }

    // The screen point of the prograde marker, or false if it shouldn't be shown. Also caches
    // the screen-space trail direction (ship centre -> marker).
    private bool TryGetTarget(out Vector2 screen)
    {
        screen = default;
        _hasTrail = false;
        if (HudSubject.Resolve(_world, _defs) is not { } local)
            return false;

        Vector3 vel = local.Velocity;
        if (vel.Length() < MinSpeed)
            return false;

        Vector3 dir = vel.Normalized();
        // Forward-hemisphere gate: only show when traveling forward of the firing line (strafing-
        // while-advancing still shows; pure reverse is hidden, matching the "backwards = not
        // visible" rule).
        if (dir.Dot(local.Fwd) <= 0f)
            return false;

        Vector3 pt = local.Origin + dir * MarkerRange;
        Camera3D cam = Cam;
        if (cam.IsPositionBehind(pt))
            return false;

        screen = cam.UnprojectPosition(pt);

        // Trail direction: project the ship centre and point from it toward the marker, so the
        // trail dots stream back along the actual on-screen travel path. Skipped (no trail)
        // when the ship centre is behind the camera.
        if (!cam.IsPositionBehind(local.Origin))
        {
            Vector2 shipScreen = cam.UnprojectPosition(local.Origin);
            Vector2 d = screen - shipScreen;
            if (d.LengthSquared() > 1e-4f)
            {
                _trailDir = d.Normalized();
                _hasTrail = true;
            }
        }
        return true;
    }

    public override void _Draw()
    {
        if (!_visible)
            return;

        // Velocity-trail dots streaming back toward the ship (faintest furthest out), so the
        // marker reads as "where I'm heading" with a sense of motion. Drawn under the marker.
        if (_hasTrail)
        {
            DrawCircle(_smoothed - _trailDir * 7f, 1f, new Color(DesignTokens.HudText, 0.4f));
            DrawCircle(_smoothed - _trailDir * 14f, 1f, new Color(DesignTokens.HudText, 0.25f));
        }

        DrawArc(_smoothed, Radius, 0f, Mathf.Tau, 24, RingColor, 1.5f, true);
        DrawCircle(_smoothed, 1.5f, DotColor);
    }
}
