using Godot;
using StellarAllegiance.Shared;

// Another ship going into a warp gate, as everyone else sees it. Nothing happens on the approach; the ship
// leaves the sector between two frames, a copy of it flies on until it meets the gate, and there it is snatched into the
// throat: the front goes first, so the hull is drawn out long, then the back snaps in after it.
// Purely cosmetic: the ship's own node is untouched.
public partial class AlephSwallow : Node3D
{
    // The snatch, start to finish.
    private const float Seconds = 0.1f;

    // How far short of the mouth's plane the hull's nose is when it starts, on a course into the mouth; a ship
    // on any other course starts at the wall. The copy covers the way there as the ship was flying, for
    // CoastSeconds at most (a ship that drifted in would hang about otherwise).
    private const float StartDistance = 4f;
    private const float CoastSeconds = 1f;

    // Other ships are drawn a little in the past, so one can warp while still shown this far out.
    private const float LagSeconds = 0.35f;

    // The furthest from a gate's position a ship going through it may be shown.
    public const float EntryRange = 180f;

    private Vector3 _from;
    private Vector3 _velocity;
    private Vector3 _gate;
    private Vector3 _mouth; // unit vector out of the gate's mouth
    private bool _intoMouth; // on course into the mouth, rather than for the wall
    private Vector3 _star;
    private Aabb _bounds;
    private Node3D? _glow;
    private float _coasted;
    private bool _snatched;
    private Vector3 _axis; // toward the star, unit length
    private float _depth; // from the ship to the star
    private float _hullFront; // the hull's two ends along the axis, from the ship's origin
    private float _hullBack;
    private float _speed;
    private Basis _hullBasis;
    private float _age;

    // Is a ship here about to go through `gate`: headed into the mouth, or for the funnel's wall?
    public static bool Entering(AlephView gate, Vector3 pos, Vector3 velocity)
    {
        Vector3 offset = pos - gate.GlobalPosition;
        Vector3 mouth = gate.GlobalBasis.Y.Normalized();
        if (offset.Length() < 85f && HeadedForMouth(offset, velocity, mouth, out _))
            return true;
        const int steps = 8;
        for (int i = 0; i <= steps; i++)
            if (TouchesWall(offset + velocity * (LagSeconds * i / steps), mouth))
                return true;
        return false;
    }

    // Does this course go through the mouth's plane, inside the funnel, and in how many seconds?
    private static bool HeadedForMouth(Vector3 offset, Vector3 velocity, Vector3 mouth, out float seconds)
    {
        float closing = -velocity.Dot(mouth);
        seconds = Mathf.Abs(closing) < 1f ? -1f : offset.Dot(mouth) / closing;
        return seconds > 0f && (offset + velocity * seconds).Length() < AlephShape.MouthRadius;
    }

    private static bool TouchesWall(Vector3 offset, Vector3 mouth) =>
        AlephShape.TouchesWall(
            new Vec3(offset.X, offset.Y, offset.Z),
            new Vec3(mouth.X, mouth.Y, mouth.Z),
            CollisionConfig.ShipRadius
        );

    // A copy of `hull` and its engine `glow` (both in the ship's own frame), ready to be spawned at the
    // ship's position in place of the ship. `bounds` is the hull's box in that same frame.
    public static AlephSwallow Create(Node3D ship, Node3D hull, Node3D? glow, Aabb bounds, Vector3 velocity, AlephView gate)
    {
        var fx = new AlephSwallow
        {
            Name = "AlephSwallow",
            _from = ship.GlobalPosition,
            _velocity = velocity,
            _gate = gate.GlobalPosition,
            _mouth = gate.GlobalBasis.Y.Normalized(),
            _intoMouth = HeadedForMouth(
                ship.GlobalPosition - gate.GlobalPosition,
                velocity,
                gate.GlobalBasis.Y.Normalized(),
                out _
            ),
            _star = gate.StarPosition,
            _bounds = bounds,
            _hullBasis = ship.GlobalBasis.Orthonormalized(),
            // Without scripts: the exhaust stays as it last was.
            _glow = glow?.Duplicate(0) as Node3D,
        };
        fx.AddChild(hull.Duplicate(0));
        if (fx._glow is { } lit)
            fx.AddChild(lit);
        fx.Position = fx._from;
        fx.Basis = fx._hullBasis;
        return fx;
    }

    public override void _Process(double delta)
    {
        if (!_snatched)
        {
            float speed = _velocity.Length();
            float left = 0f;
            if (speed >= 1f && HeadedForMouth(_from - _gate, _velocity, _mouth, out float seconds))
                left = seconds * speed - Ends(_velocity / speed).Front - StartDistance;
            // Not zero: far from the origin the last step can be too small to move it, and it would hang there.
            bool arrived = _intoMouth ? left <= 0.05f : _coasted >= LagSeconds || TouchesWall(_from - _gate, _mouth);
            if (!arrived && speed >= 1f && _coasted < CoastSeconds)
            {
                float step = _intoMouth ? Mathf.Min((float)delta, left / speed) : (float)delta;
                _coasted += (float)delta;
                _from += _velocity * step;
                Position = _from;
                return;
            }
            Snatch();
        }
        _age += (float)delta;
        if (_age >= Seconds)
        {
            QueueFree();
            return;
        }
        Pose();
    }

    private void Snatch()
    {
        _snatched = true;
        _glow?.QueueFree(); // its billboards would swell with the stretch
        Vector3 inward = _star - _from;
        _axis = inward.Normalized();
        _depth = inward.Length();
        _speed = Mathf.Max(0f, _velocity.Dot(_axis));
        // Measured, not assumed centred: anchored anywhere but its true rear, the hull would also grow backwards.
        (_hullBack, _hullFront) = Ends(_axis);
        _hullFront = Mathf.Max(_hullFront, _hullBack + 0.5f);
    }

    // Where the hull's box begins and ends along a direction, from the ship's origin.
    private (float Back, float Front) Ends(Vector3 direction)
    {
        float back = float.MaxValue;
        float front = float.MinValue;
        for (int i = 0; i < 8; i++)
        {
            float along = (_hullBasis * _bounds.GetEndpoint(i)).Dot(direction);
            back = Mathf.Min(back, along);
            front = Mathf.Max(front, along);
        }
        return (back, front);
    }

    private void Pose()
    {
        float t = _age / Seconds;
        // Where the two ends of the hull are along the line to the star. The front is away at once and
        // arrives early; the back flies on at the ship's own speed, never backwards, then follows in a rush.
        float front = Mathf.Lerp(_hullFront, _depth, Mathf.SmoothStep(0f, 0.65f, t));
        float back = Mathf.Lerp(_hullBack + _speed * _age, _depth, Mathf.SmoothStep(0.4f, 1f, t));
        float along = Mathf.Max((front - back) / (_hullFront - _hullBack), 0.02f);
        float across = Mathf.Lerp(1f, 0.05f, Mathf.SmoothStep(0f, 0.8f, t));

        Position = _from + _axis * (back - _hullBack * along);
        Basis = Stretch(_axis, along, across) * _hullBasis;
    }

    // Scales by `along` in the direction of `axis` (a unit vector) and by `across` at right angles to it.
    private static Basis Stretch(Vector3 axis, float along, float across)
    {
        float extra = along - across;
        return new Basis(
            Vector3.Right * across + axis * (axis.X * extra),
            Vector3.Up * across + axis * (axis.Y * extra),
            Vector3.Back * across + axis * (axis.Z * extra)
        );
    }
}
