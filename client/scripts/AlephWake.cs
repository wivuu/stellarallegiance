using System;
using Godot;
using StellarAllegiance.Shared;

// The blue motes a ship sheds as it closes on a warp gate: a stray one far out, a stream of them at the mouth.
// They lift off the hull at the ship's own speed, lose it, and are left hanging in space behind it.
//
// One pool for every ship in view, drawn in one go. A mote is written once, when it leaves the hull, and the
// shader flies it from there, so motes in the air cost the CPU nothing. AlephWakeRenderer picks the ships.
public partial class AlephWake : MultiMeshInstance3D
{
    // ---- Tuning ----
    public const float StartDistance = 100f; // units from the gate's centre, where the first ones come off
    private const float PeakDistance = 10f; // just short of where a ship jumps, where they come fastest
    private const float PeakRate = 300f; // motes per second there, for a ship of ReferenceLength
    private const float RateCurve = 1f; // how much of the climb is kept for the last stretch; 1 = even
    private const float MinClosing = 2f; // units per second toward the gate: none below this,
    private const float FullClosing = 25f; // and the full rate from here

    // The square root of a hull's length, against this one's, sets how big its motes are and how many are in the air.
    // On a long hull they also last longer, or they would be gone before the tail had passed them.
    private const float ReferenceLength = 5.5f;
    private const float MaxScale = 4f;

    private const float LifeMin = 0.6f; // seconds
    private const float LifeMax = 1.3f;
    private const float Size = 0.11f; // half width of the biggest, in units
    private const float Lift = 3.5f; // units per second away from the hull
    private const float CockpitLead = 24f; // units: how far ahead of the hull they may start, see Shed

    private const int Capacity = 4096; // a dozen fighters at the mouth need about 3500; past it the oldest go early

    private static readonly StringName NowParam = "now";
    private static readonly StringName CockpitParam = "cockpit";

    private static readonly ShaderMaterial Mat = new()
    {
        Shader = new Shader { Code = Code },
        RenderPriority = 1, // over the gate, whose throat would cover them
    };

    internal static void WarmShaders() => _ = Mat;

    // The sector's dust, which hides distant motes as it hides the gate.
    public static void SetDust(DustVolumes.Sector? dust)
    {
        if (dust != null)
            dust.FeedTo(Mat);
        else
            Mat.SetShaderParameter("dust_extinction", 0f);
    }

    // The solid a ship's motes leave from.
    public sealed class Body
    {
        private readonly ConvexHull.Plane[] _planes;
        private readonly Vector3 _reach;
        public readonly float Scale;
        public readonly float Lasting;

        public Body(ConvexHull hull)
        {
            _planes = hull.Planes;
            // Aiming by the hull's proportions spreads the motes over all of a long ship, not just its middle.
            _reach = new Vector3(Reach(Vector3.Right), Reach(Vector3.Up), Reach(Vector3.Back));
            Scale = Mathf.Min(Mathf.Sqrt(hull.LongestAxis / ReferenceLength), MaxScale);
            Lasting = Mathf.Sqrt(Scale);

            float Reach(Vector3 axis) => Mathf.Max(Exit(axis).Length(), Exit(-axis).Length());
        }

        public Vector3 RandomPoint()
        {
            float up = Random.Shared.NextSingle() * 2f - 1f;
            float turn = Random.Shared.NextSingle() * Mathf.Tau;
            float across = Mathf.Sqrt(1f - up * up);
            return Exit(new Vector3(across * Mathf.Cos(turn), across * Mathf.Sin(turn), up) * _reach);
        }

        // Where a ray from the ship's origin leaves the hull.
        private Vector3 Exit(Vector3 along)
        {
            float nearest = float.MaxValue;
            foreach (var plane in _planes)
            {
                float toward = plane.N.X * along.X + plane.N.Y * along.Y + plane.N.Z * along.Z;
                if (toward > 1e-6f)
                    nearest = Mathf.Min(nearest, plane.D / toward);
            }
            return nearest < float.MaxValue ? along * Mathf.Max(nearest, 0f) : Vector3.Zero;
        }
    }

    private readonly MultiMesh _motes = new()
    {
        Mesh = new QuadMesh { Size = Vector2.One * 2f }, // corners at ±1; the shader places them
        TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
        InstanceCount = Capacity,
        VisibleInstanceCount = 0,
        CustomAabb = new Aabb(Vector3.One * -1e5f, Vector3.One * 2e5f), // anywhere in the sector
    };
    private int _next;
    private float _now; // seconds; starts over whenever the last mote is gone, to stay precise
    private float _lastDies;

    public AlephWake()
    {
        Name = "AlephWake";
        Multimesh = _motes;
        MaterialOverride = Mat;
        CastShadow = ShadowCastingSetting.Off;
        Visible = false;
    }

    // Motes per second off a ship of ReferenceLength, `distance` from the gate and closing on it this fast.
    public static float Rate(float distance, float closing)
    {
        float near = Mathf.Clamp((StartDistance - distance) / (StartDistance - PeakDistance), 0f, 1f);
        return PeakRate * Mathf.Pow(near, RateCurve) * Mathf.SmoothStep(MinClosing, FullClosing, closing);
    }

    // One frame's worth of motes off one ship. `ship` is where it was a frame ago: ships move after this.
    // `cockpit`: seen from inside it. Off the hull they would be behind the pilot at once, so they start further
    // ahead and stream past.
    public void Shed(in Transform3D ship, Body body, Vector3 velocity, float rate, float dt, bool cockpit)
    {
        // The leftover fraction is left to chance: no count to keep per ship, and an uneven stream looks better.
        int count = (int)(rate * body.Scale / body.Lasting * Mathf.Min(dt, 0.1f) + Random.Shared.NextSingle());
        for (int i = 0; i < count; i++)
        {
            Vector3 on = ship.Basis * body.RandomPoint();
            Vector3 lift = on.Normalized() * Lift * body.Scale * Random.Shared.NextSingle();
            if (cockpit)
                on += velocity.Normalized() * CockpitLead * Random.Shared.NextSingle();
            // Spread over the frame, or they would come off in rings.
            float age = dt * Random.Shared.NextSingle();
            Add(ship.Origin + on + velocity * (dt - age), velocity, lift, body.Scale, body.Lasting, age);
        }
    }

    // A mote leaving `at` with the ship's velocity, and `lift` of its own.
    internal void Add(Vector3 at, Vector3 velocity, Vector3 lift, float scale = 1f, float lasting = 1f, float age = 0f)
    {
        float life = lasting * Mathf.Lerp(LifeMin, LifeMax, Random.Shared.NextSingle());
        float small = Random.Shared.NextSingle(); // mostly fine ones
        float size = Size * scale * Mathf.Lerp(0.35f, 1f, small * small);
        // Not a real transform: the columns carry what the shader needs to fly the mote.
        var made = new Vector3(_now - age, life, size);
        _motes.SetInstanceTransform(_next, new Transform3D(new Basis(velocity, lift, made), at));
        _lastDies = Mathf.Max(_lastDies, _now + life);
        _next = (_next + 1) % Capacity;
        if (_motes.VisibleInstanceCount < Capacity)
            _motes.VisibleInstanceCount = _next == 0 ? Capacity : Mathf.Max(_next, _motes.VisibleInstanceCount);
        Visible = true;
    }

    // Drop every mote in the air: the view has gone to another sector, which has the same coordinates.
    public void Clear()
    {
        _motes.VisibleInstanceCount = 0;
        _next = 0;
        _now = _lastDies = 0f;
        Visible = false;
    }

    // `cockpit`: the camera is inside a ship, so motes near it must leave the crosshair clear.
    public void Advance(float dt, bool cockpit)
    {
        if (!Visible)
            return;
        _now += dt;
        if (_now >= _lastDies)
        {
            Clear();
            return;
        }
        Mat.SetShaderParameter(NowParam, _now);
        Mat.SetShaderParameter(CockpitParam, cockpit ? 1f : 0f);
    }

    private const string Code =
        """
            shader_type spatial;
            render_mode unshaded, blend_add, depth_draw_never, cull_disabled, shadows_disabled, fog_disabled, skip_vertex_transform;

            """
        + DustShaders.Extinction
        + """

            uniform float now = 0.0;
            uniform float cockpit = 0.0;

            const float DRAG = 4.5; // how quickly a mote loses the ship's speed, per second

            varying flat vec3 glow;

            void vertex() {
                vec3 thrown = MODEL_MATRIX[0].xyz;
                vec3 lift = MODEL_MATRIX[1].xyz;
                float t = now - MODEL_MATRIX[2].x;
                float age = t / MODEL_MATRIX[2].y;
                float size = MODEL_MATRIX[2].z;
                float kept = exp(-DRAG * t);
                vec3 at = MODEL_MATRIX[3].xyz + thrown * (1.0 - kept) / DRAG + lift * t;
                vec3 centre = (VIEW_MATRIX * vec4(at, 1.0)).xyz;
                float away = max(-centre.z, 0.01);

                // Round on the hull, drawn out along the way as the ship pulls ahead of it.
                float speed = length(thrown);
                vec3 way = mat3(VIEW_MATRIX) * (thrown / max(speed, 0.001));
                vec3 stretch = way * size * 7.0 * smoothstep(0.0, 0.35, t) * min(speed / 120.0, 1.0);
                vec2 seen = stretch.xy - centre.xy * stretch.z / min(centre.z, -0.01);
                vec2 along = length(seen) > 1e-4 ? normalize(seen) : vec2(1.0, 0.0);
                vec2 side = vec2(-along.y, along.x);

                // Never thinner than about a pixel: a far mote gets dimmer, not smaller, so it cannot flicker.
                float pixel = away * 2.0 / (abs(PROJECTION_MATRIX[1][1]) * VIEWPORT_SIZE.y);
                float drawn = max(size * (1.0 - 0.5 * age), 1.2 * pixel);
                float dim = min(size / drawn, 1.0);
                drawn = min(drawn, away * mix(0.03, 0.008, cockpit)); // nor a blob close up

                float light = smoothstep(0.0, 0.05, t) * (1.0 - age) * (1.0 - age) * mix(1.0, dim, 0.75);
                // Nothing swells across the screen. The pilot's own pass close by, and must not be lost altogether.
                light *= mix(smoothstep(1.5, 12.0, away), smoothstep(0.5, 2.5, away), cockpit);
                float off_axis = length(centre.xy) / away;
                light *= mix(1.0, smoothstep(0.10, 0.32, off_axis), cockpit * (1.0 - smoothstep(60.0, 120.0, away)));
                light *= through_dust_to(CAMERA_POSITION_WORLD, at);
                // Pale off the hull, then a deep blue.
                glow = mix(vec3(0.02, 0.17, 1.0), vec3(0.10, 0.45, 1.0), exp(-t * 6.0)) * light * 3.0;

                VERTEX = centre + stretch * VERTEX.x + vec3(along * VERTEX.x + side * VERTEX.y, 0.0) * drawn;
                NORMAL = vec3(0.0, 0.0, 1.0);
                if (age >= 1.0 || t < 0.0 || centre.z > -0.5 || light < 0.002)
                    VERTEX = vec3(0.0, 0.0, 1e6); // nothing to see: behind the camera
            }

            void fragment() {
                vec2 p = UV * 2.0 - 1.0;
                float d2 = dot(p, p);
                ALBEDO = glow * max(exp(-4.5 * d2) - 0.011, 0.0) + vec3(0.25, 0.5, 1.0) * glow.b * 0.35 * exp(-16.0 * d2);
            }
            """;
}
