using Godot;

// The shot that ends a match: the base that decided it (MatchDecidedMessage) blowing up, or in the hands of its
// captors, held on screen for a few seconds before the results board opens. Everybody gets it, wherever they
// were. WorldRenderer starts it and points the view at the base's sector, CameraRig takes its pose, and the
// lobby and the board wait for it (Active). It has to fit inside the server's own hold before the return
// to the lobby (world.yaml `ended-to-lobby-seconds`, stock 6).
public sealed class MatchFinale
{
    private const double HoldSeconds = 4.6; // the main blast comes at BaseDestruction.ChainSeconds (1.9)
    private const float DistancePerRadius = 2.7f;
    private const float GlideSeconds = 1.3f;
    private const float GlideFromRadii = 14f; // a camera within this many base radii glides over; else a cut
    private const float OrbitDegPerSec = 4f;

    // Cross-overlay flag, like SectorOverview.Active.
    public static bool Active { get; private set; }

    public uint Sector { get; private set; }

    private const double WaitSeconds = 0.3;

    private bool _waiting;
    private Vector3 _center;
    private float _radius;
    private double _age;
    private bool _sameSector;
    private Transform3D? _glideFrom;
    private Vector3? _side; // from the garrison toward the camera; picked on the first frame

    // The match ended, but the word of which base decided it is still on its way: keep the board closed a moment.
    public void Wait(uint sector)
    {
        Active = _waiting = true;
        Sector = sector;
        _age = 0;
    }

    // `sameSector` = the camera was already in the garrison's sector, so its place there means something.
    public void Start(Vector3 center, float radius, uint sector, bool sameSector)
    {
        Active = true;
        _waiting = false;
        Sector = sector;
        _center = center;
        _radius = radius;
        _sameSector = sameSector;
        _age = 0;
        _glideFrom = null;
        _side = null;
    }

    public void Stop() => Active = false;

    public void Tick(double delta)
    {
        _age += delta;
        if (_age >= (_waiting ? WaitSeconds : HoldSeconds))
            Stop();
    }

    // Where the camera goes this frame, given where it is now.
    public Transform3D CameraPose(Transform3D current)
    {
        if (_waiting)
            return current;
        if (_side is not { } side)
        {
            Vector3 away = current.Origin - _center;
            bool near = _sameSector && away.Length() < _radius * GlideFromRadii && away.Length() > 1f;
            if (near)
                _glideFrom = current;
            else
                // A sunlit side, a little off the sun's own line so the hull keeps some shadow.
                away = Sun.SkyDirection.Rotated(Vector3.Up, 0.7f);
            away.Y = 0f;
            side = away.LengthSquared() > 1e-4f ? away.Normalized() : Vector3.Back;
            side = (side + Vector3.Up * 0.3f).Normalized();
            _side = side;
        }

        Vector3 dir = side.Rotated(Vector3.Up, Mathf.DegToRad(OrbitDegPerSec) * (float)_age);
        Vector3 at = _center + dir * _radius * DistancePerRadius;
        var pose = new Transform3D(Basis.LookingAt(_center - at, Vector3.Up), at);
        if (_glideFrom is not { } from || _age >= GlideSeconds)
            return pose;
        return from.InterpolateWith(pose, Mathf.SmoothStep(0f, 1f, (float)_age / GlideSeconds));
    }
}
