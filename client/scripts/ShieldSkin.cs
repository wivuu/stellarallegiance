using System;
using System.Collections.Generic;
using Godot;

// The energy shield of one ship, visual only: a second skin over the hull's own meshes. Invisible until
// something strikes it: every hit sends ripples across the hull from the point of impact, and a shield that
// gives out burns away from the last hit outward. It rides on the ship's node, so it moves, turns and hides
// with the ship. Built at a ship's first hit and kept, asleep between fights.
//
// First person hides the hull, and with it the surface to draw on. The pilot sees the same ripples on a faint
// ellipsoid around the ship instead.
//
// ShipRenderer owns when a shield counts as broken (ShieldLatch); a hit on a ship without one is a HitFlash.
public partial class ShieldSkin : Node3D
{
    // The ellipsoid's radii per half extent of the hull's box, and the least any of them may be as a fraction
    // of the longest (a thin or flat hull still gets a rounded one).
    private const float Clearance = 1.45f;
    private const float MinAxis = 0.36f;

    // One "reach" is the length the ripples are measured in. It follows the ship's size only
    // within these limits, so a bolt on a capital ship ripples around the impact and not over the whole hull.
    private const float MinReach = 2f;
    private const float MaxReach = 7f;

    private const int MaxHits = 16; // as in RippleCode; the oldest gives way
    private const float HitLife = 1.1f;
    private const float BreakLife = 0.95f; // the last scrap has burnt away by then
    private const float HitLight = 0.8f;
    private const float BreakLight = 2.5f;

    // Shield cyan (#37E0FF), as in the HUD's SHLD arc.
    private static readonly Color Tint = new(0.216f, 0.878f, 1f);

    private static readonly SphereMesh Ellipsoid = new()
    {
        Radius = 1f,
        Height = 2f,
        RadialSegments = 48,
        Rings = 24,
    };
    private static readonly Shader RippleShader = new() { Code = RippleCode };
    private static readonly Shader BreakShader = new() { Code = BreakCode };

    // Cached: a string literal passed per frame is converted to a StringName on every call.
    private static readonly StringName HitsParam = "hits";
    private static readonly StringName HitCountParam = "hit_count";
    private static readonly StringName StrainParam = "strain";
    private static readonly StringName ClockParam = "clock";
    private static readonly StringName AgeParam = "age";
    private static readonly StringName ImpactParam = "impact";
    private static readonly StringName SeedParam = "seed";
    private static readonly StringName CockpitParam = "cockpit";

    internal static void WarmShaders() => _ = (RippleShader, BreakShader);

    private readonly Node3D _hull;
    private readonly MeshRaycaster _surface; // in this node's frame
    private readonly Vector3 _extents; // the ellipsoid's radii along the ship's own axes, in units
    private readonly float _reach;
    private readonly List<Vector4> _hits = new(); // impact point on the hull (ship axes, units) and its age
    private readonly Vector4[] _upload = new Vector4[MaxHits];
    private readonly List<MeshInstance3D> _skin = new();
    private readonly MeshInstance3D _ellipsoid;
    private readonly ShaderMaterial _rippleMat;
    private readonly ShaderMaterial _breakMat;
    private readonly OmniLight3D _light;
    private Vector3 _lastImpact;
    private float _breakAge = -1f; // under 0 = not breaking
    private float _clock;

    // `hull` is the visual hull, standing in the ship's own frame, and `box` its box there.
    public ShieldSkin(Node3D hull, Aabb box)
    {
        Name = "ShieldSkin";
        Position = box.GetCenter();
        _hull = hull;
        var toShip = new Transform3D(Basis.Identity, -Position);
        _surface = new MeshRaycaster(hull, toShip);
        Vector3 half = box.Size * 0.5f * Clearance;
        float longest = half[(int)half.MaxAxisIndex()];
        float least = Mathf.Max(longest * MinAxis, 0.5f);
        _extents = half.Max(new Vector3(least, least, least));
        _reach = Mathf.Clamp((_extents.X + _extents.Y + _extents.Z) / 3f, MinReach, MaxReach);
        _lastImpact = new Vector3(0f, 0f, box.Size.Z * 0.5f);

        _rippleMat = NewMaterial(RippleShader);
        _breakMat = NewMaterial(BreakShader);
        _breakMat.SetShaderParameter("span", box.Size[(int)box.Size.MaxAxisIndex()]);
        CoverMeshes(this, hull, toShip * hull.Transform, _skin);
        _ellipsoid = NewLayer(this, Ellipsoid, new Transform3D(Basis.FromScale(_extents), Vector3.Zero));
        _light = new OmniLight3D
        {
            LightColor = Tint,
            OmniRange = _reach * 4f,
            OmniAttenuation = 1.2f,
            ShadowEnabled = false,
            Visible = false,
        };
        AddChild(_light);
    }

    private ShaderMaterial NewMaterial(Shader shader)
    {
        var mat = new ShaderMaterial { Shader = shader };
        mat.SetShaderParameter("tint", Tint);
        mat.SetShaderParameter("reach", _reach);
        return mat;
    }

    // Give `owner` a hidden layer over every mesh of a hull whose top node stands at `pose` in the owner's frame.
    // Hidden meshes are the GLB's collision parts. HullDamage covers the hull the same way.
    internal static void CoverMeshes(Node3D owner, Node3D node, Transform3D pose, List<MeshInstance3D> layers)
    {
        if (node is MeshInstance3D { Visible: true, Mesh: { } mesh })
            layers.Add(NewLayer(owner, mesh, pose));
        foreach (Node child in node.GetChildren())
            if (child is Node3D part)
                CoverMeshes(owner, part, pose * part.Transform, layers);
    }

    internal static MeshInstance3D NewLayer(Node3D owner, Mesh mesh, Transform3D pose)
    {
        var layer = new MeshInstance3D
        {
            Mesh = mesh,
            Transform = pose,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false,
        };
        // The shaders measure in the ship's axes and units, whatever each mesh was authored in.
        for (int row = 0; row < 3; row++)
        {
            Vector3 r = pose.Basis.Transposed()[row];
            layer.SetInstanceShaderParameter($"to_ship_{"xyz"[row]}", new Vector4(r.X, r.Y, r.Z, pose.Origin[row]));
        }
        owner.AddChild(layer);
        return layer;
    }

    public override void _Ready() => SetProcess(_hits.Count > 0 || _breakAge >= 0f);

    // A shot passing through world point `at` along `direction` struck the shield, which is left with
    // `charge` (0..1) of its strength; a weak one crackles more.
    public void Hit(Vector3 at, Vector3 direction, float charge)
    {
        Transform3D toShip = GlobalTransform.AffineInverse();
        Vector3 along = (toShip.Basis * direction).Normalized();
        Vector3 impact = Impact(toShip * at, along);
        if (_hits.Count == MaxHits)
            _hits.RemoveAt(0);
        _hits.Add(new Vector4(impact.X, impact.Y, impact.Z, 0f));
        _lastImpact = impact;
        _light.Position = impact - along * (_reach * 0.3f);
        _rippleMat.SetShaderParameter(StrainParam, 1f - Mathf.Clamp(charge, 0f, 1f));
        _breakAge = -1f;
        SetProcess(true);
    }

    // The shield gave out: it burns away, starting from the last hit.
    public void Break()
    {
        _hits.Clear();
        _breakAge = 0f;
        _breakMat.SetShaderParameter(SeedParam, GD.Randf());
        SetProcess(true);
    }

    // Where a shot through `at` meets the hull. Bolts count as hits a little way off a small ship: one that
    // passes it by strikes the side it came past.
    private Vector3 Impact(Vector3 at, Vector3 along)
    {
        Vector3 far = along * (_extents.Length() * 2f);
        if (_surface.IntersectSegment(at - far, at + far, out Vector3 struck, out _))
            return struck;
        Vector3 beside = OnEllipsoid(at - along * _reach);
        return _surface.IntersectSegment(beside, -beside, out struck, out _) ? struck : beside / Clearance;
    }

    private Vector3 OnEllipsoid(Vector3 p)
    {
        Vector3 unit = p / _extents;
        return (unit.LengthSquared() > 1e-9f ? unit.Normalized() : Vector3.Back) * _extents;
    }

    public override void _Process(double delta)
    {
        float dt = (float)delta;
        _clock += dt;
        for (int i = 0; i < _hits.Count; i++)
            _hits[i] += new Vector4(0f, 0f, 0f, dt);
        _hits.RemoveAll(h => h.W >= HitLife);
        if (_breakAge >= 0f && (_breakAge += dt) >= BreakLife)
            _breakAge = -1f;

        bool breaking = _breakAge >= 0f;
        bool cockpit = !_hull.IsVisibleInTree();
        Wear(
            breaking ? _breakMat
                : _hits.Count > 0 ? _rippleMat
                : null,
            cockpit
        );
        if (breaking)
        {
            _breakMat.SetShaderParameter(AgeParam, _breakAge);
            _breakMat.SetShaderParameter(ImpactParam, cockpit ? OnEllipsoid(_lastImpact) : _lastImpact);
        }
        else if (_hits.Count > 0)
        {
            for (int i = 0; i < _hits.Count; i++)
            {
                Vector4 h = _hits[i];
                Vector3 p = new(h.X, h.Y, h.Z);
                p = cockpit ? OnEllipsoid(p) : p;
                _upload[i] = new Vector4(p.X, p.Y, p.Z, h.W);
            }
            _rippleMat.SetShaderParameter(HitsParam, _upload);
            _rippleMat.SetShaderParameter(HitCountParam, _hits.Count);
            _rippleMat.SetShaderParameter(ClockParam, _clock);
        }

        float glow = 0f;
        if (breaking)
            glow = BreakLight * Mathf.Exp(-_breakAge * 9f);
        else if (_hits.Count > 0)
            glow = HitLight * Mathf.Exp(-_hits[^1].W * 11f);
        _light.LightEnergy = glow;
        _light.Visible = glow > 0.05f;
        SetProcess(breaking || _hits.Count > 0);
    }

    // Draw `mat` (null = nothing) on the hull, or around the pilot.
    private void Wear(ShaderMaterial? mat, bool cockpit)
    {
        mat?.SetShaderParameter(CockpitParam, cockpit ? 1f : 0f);
        _ellipsoid.MaterialOverride = mat;
        _ellipsoid.Visible = mat != null && cockpit;
        foreach (MeshInstance3D part in _skin)
        {
            part.MaterialOverride = mat;
            part.Visible = mat != null && !cockpit;
        }
    }

    private const string HeadCode =
        """
            shader_type spatial;
            render_mode unshaded, blend_add, cull_disabled, depth_draw_never, shadows_disabled, skip_vertex_transform;

            uniform vec3 tint : source_color;
            uniform float reach;
            uniform float cockpit = 0.0; // 1 = drawn around the pilot, who has to see through it

            """ + SkinVertexCode;

    // Every shader that draws on a layer needs this; it takes `skip_vertex_transform`.
    internal const string SkinVertexCode = """
        // The mesh's pose in the ship's frame, by rows.
        instance uniform vec4 to_ship_x;
        instance uniform vec4 to_ship_y;
        instance uniform vec4 to_ship_z;

        varying vec3 at; // this spot in the ship's axes, in units

        void vertex() {
            vec4 v = vec4(VERTEX, 1.0);
            at = vec3(dot(to_ship_x, v), dot(to_ship_y, v), dot(to_ship_z, v));
            NORMAL = normalize(MODELVIEW_NORMAL_MATRIX * NORMAL);
            // A touch nearer along the line of sight: in front of the hull it covers, with the same outline.
            VERTEX = (MODELVIEW_MATRIX * v).xyz * 0.9985;
        }
        """;

    internal const string NoiseCode = """

        float hash(vec3 p) {
            p = fract(p * 0.3183099 + 0.1);
            p *= 17.0;
            return fract(p.x * p.y * p.z * (p.x + p.y + p.z));
        }
        float vnoise(vec3 p) {
            vec3 i = floor(p);
            vec3 f = fract(p);
            f = f * f * (3.0 - 2.0 * f);
            return mix(mix(mix(hash(i), hash(i + vec3(1,0,0)), f.x),
                           mix(hash(i + vec3(0,1,0)), hash(i + vec3(1,1,0)), f.x), f.y),
                       mix(mix(hash(i + vec3(0,0,1)), hash(i + vec3(1,0,1)), f.x),
                           mix(hash(i + vec3(0,1,1)), hash(i + vec3(1,1,1)), f.x), f.y), f.z);
        }
        """;

    private const string RippleCode =
        HeadCode
        + NoiseCode
        + """

            uniform vec4 hits[16]; // impact point in units, age in seconds
            uniform int hit_count = 0;
            uniform float strain = 0.0; // 0 = full shield, 1 = about to go
            uniform float clock = 0.0;

            void fragment() {
                float facing = abs(dot(normalize(NORMAL), normalize(VIEW)));
                float rim = pow(1.0 - facing, 3.0);

                // Two noises a little apart wobble the rings and draw the arcs.
                vec3 q = at / reach;
                float n = vnoise(q * 5.0 + vec3(0.0, clock * 1.7, 0.0));
                float m = vnoise(q * 11.0 - vec3(clock * 2.3, 0.0, 0.0));
                float arc = pow(1.0 - abs(2.0 * (n * 0.65 + m * 0.35) - 1.0), 14.0);

                float ripple = 0.0;
                float core = 0.0;
                float charge = 0.0; // how strongly this spot is lit up at all
                for (int i = 0; i < hit_count; i++) {
                    float age = hits[i].w;
                    float d = distance(at, hits[i].xyz) / reach;
                    // The front races out, then slows; the rings behind it die away toward the impact.
                    float behind = 2.3 * (1.0 - exp(-2.9 * age)) - d + (n - 0.5) * 0.10;
                    float packet = behind < 0.0 ? exp(-behind * behind * 900.0) : exp(-behind * 2.6);
                    float ring = pow(0.5 + 0.5 * cos(behind * 30.0), 4.0);
                    float fade = exp(-3.6 * age) * smoothstep(1.1, 0.8, age);
                    ripple += packet * ring * fade * exp(-1.1 * d);
                    core += exp(-d * d * 90.0) * exp(-11.0 * age);
                    charge += (exp(-d * 2.4) + 0.5 * exp(-behind * behind * 40.0)) * exp(-5.0 * age);
                }
                // Under steady fire the hits pile up: level off, so the hull and the newest ripple stay readable.
                charge = 1.0 - exp(-charge);
                ripple = 1.0 - exp(-ripple * 1.1);
                float arcs = arc * charge * mix(0.1, 0.8, strain * strain);
                float haze = charge * (0.004 + 0.12 * rim);
                float light = ripple * mix(0.8, 1.6, rim) + arcs + haze + min(core, 1.0) * 0.8;

                light *= cockpit > 0.5 ? 0.055 : FRONT_FACING ? 0.5 : 0.0;
                ALBEDO = mix(tint, vec3(1.0), clamp(core + arcs * 0.35, 0.0, 0.85)) * light;
            }
            """;

    // The break: a hole opens at the last hit and eats its way across the hull, its ragged edge glowing.
    private const string BreakCode =
        HeadCode
        + NoiseCode
        + """

            uniform float age = 0.0;
            uniform float seed = 0.0;
            uniform vec3 impact;
            uniform float span; // the length of the ship, near enough

            void fragment() {
                float facing = abs(dot(normalize(NORMAL), normalize(VIEW)));
                float rim = pow(1.0 - facing, 3.0);
                vec3 q = at / reach + seed * 31.0;
                float n = vnoise(q * 3.0) * 0.6 + vnoise(q * 8.0) * 0.3 + vnoise(q * 17.0) * 0.1;
                float m = vnoise(q * 9.0 + vec3(0.0, age * 6.0, 0.0));
                float arc = pow(1.0 - abs(2.0 * (n * 0.6 + m * 0.4) - 1.0), 16.0);
                float d = distance(at, impact) / span;
                float edge = age * 1.25 - 0.12 - d - (n - 0.5) * 0.55; // over 0 = burnt away
                float left = 1.0 - step(0.0, edge);
                float burn = left * exp(edge * 52.0);
                float light = left * (0.004 + 0.07 * rim + 0.05 * arc) + 0.28 * burn;
                light *= 1.0 - smoothstep(0.75, 0.95, age);
                light *= cockpit > 0.5 ? 0.12 : FRONT_FACING ? 1.6 : 0.0;
                ALBEDO = mix(tint, vec3(1.0), burn * 0.6) * light;
            }
            """;
}
