using System;
using System.Collections.Generic;
using Godot;

// What a ripcord looks like from outside, client visual only.
//   RipcordCharge  rides on a counting-down ship: sparks peel off a hull that starts to glow, harder toward the
//                  end. It also stretches the ship out as it arrives.
//   RipcordWring   a stand-in for the leaving ship that bends: pinched at its middle and sucked into that point.
//   RipcordExit    the end of that, left behind once the ship is gone.
//   RipcordBurst   the flash and sparks at either end.
// ShipRenderer decides when; JumpWarp is what the pilot's screen does.

// The hull's shape on its way in, in the ship's own frame.
public static class RipcordPose
{
    public const float UnfoldSeconds = 0.18f;

    // t 0..1: the nose shoots out with the hull drawn long and thin behind it, then the tail snaps forward.
    public static Transform3D Unfold(float t, Aabb box)
    {
        float length = box.Size.Z;
        float nose = box.End.Z * Mathf.SmoothStep(0f, 0.3f, t) + length * 2.2f * Mathf.Sin(Mathf.Pi * Mathf.Sqrt(t));
        float tail = Mathf.Lerp(0f, box.Position.Z, Mathf.SmoothStep(0.45f, 1f, t));
        float along = Mathf.Max((nose - tail) / length, 0.02f);
        float across = Mathf.Lerp(0.05f, 1f, Mathf.SmoothStep(0.25f, 1f, t));
        Vector3 middle = box.GetCenter();
        return new Transform3D(
            Basis.FromScale(new Vector3(across, across, along)),
            new Vector3(middle.X * (1f - across), middle.Y * (1f - across), tail - box.Position.Z * along)
        );
    }
}

// Stands in for a ship's hull while it deforms: the same meshes and textures, moved vertex by vertex.
public partial class RipcordWring : Node3D
{
    private static readonly StringName WringParam = "wring";
    private static readonly StringName LevelParam = "level";
    private static readonly StringName StrengthParam = "strength";

    public const float WindSeconds = 0.4f; // it starts to pinch while still counting down
    public const float SnapSeconds = 0.15f; // and is gone this long after
    private const float Wound = 0.35f; // how far the winding alone takes it

    private readonly List<MeshInstance3D> _parts = [];
    private readonly MeshInstance3D _lens;

    // `hull` and `box` are in the ship's frame.
    public RipcordWring(Node3D hull, Aabb box)
    {
        Name = "Wring";
        Visible = false;
        RipcordLook.Warm();
        Vector3 middle = box.GetCenter();
        float reach = Mathf.Max(box.GetLongestAxisSize() * 0.5f, 0.01f);
        Cover(hull, hull.Transform);
        _lens = new MeshInstance3D
        {
            Mesh = RipcordLook.Lens,
            Position = middle,
            Scale = Vector3.One * reach * 1.8f,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };
        AddChild(_lens);

        void Cover(Node3D node, Transform3D pose)
        {
            if (node is MeshInstance3D { Mesh: { } mesh } source)
            {
                var part = ShieldSkin.NewLayer(this, mesh, pose);
                part.Transform = Transform3D.Identity; // the shader places it, from the pose NewLayer hands it
                part.Visible = true;
                part.CustomAabb = new Aabb(middle - Vector3.One * reach * 2f, Vector3.One * reach * 4f);
                part.SetInstanceShaderParameter("middle", new Vector4(middle.X, middle.Y, middle.Z, reach));
                for (int i = 0; i < mesh.GetSurfaceCount(); i++)
                    part.SetSurfaceOverrideMaterial(i, RipcordLook.Wrung(source.GetActiveMaterial(i)));
                _parts.Add(part);
            }
            foreach (Node child in node.GetChildren())
                if (child is Node3D { Visible: true } inner)
                    Cover(inner, pose * inner.Transform);
        }
    }

    // `seconds` since it began to wind; false once nothing is left of it.
    public bool Advance(float seconds, float glow)
    {
        float wind = Mathf.Clamp(seconds / WindSeconds, 0f, 1f);
        float snap = Mathf.Clamp((seconds - WindSeconds) / SnapSeconds, 0f, 1f);
        float amount = Wound * wind * wind + (1f - Wound) * snap;
        foreach (var part in _parts)
        {
            part.SetInstanceShaderParameter(WringParam, amount);
            part.SetInstanceShaderParameter(LevelParam, Mathf.Lerp(glow, glow * 0.65f, wind)); // or its bloom hides the shape
        }
        _lens.SetInstanceShaderParameter(StrengthParam, Mathf.SmoothStep(0f, 0.8f, amount));
        return snap < 1f;
    }
}

public partial class RipcordCharge : Node3D
{
    private static readonly StringName ClockParam = "clock";
    private static readonly StringName LevelParam = "level";
    private static readonly StringName PullParam = "pull";

    public const float WarningSeconds = 6f; // the build-up everyone can read as "about to go"
    private const float ImplodeSeconds = 0.5f;
    private const float StepSeconds = 0.2f; // of ShipRecord.RipcordLeft

    private readonly Node3D _model;
    private readonly Aabb _box;
    private readonly Node3D _skin = new() { Name = "Glow" };
    private readonly List<MeshInstance3D> _glow = [];
    private readonly RipcordWring _wring;
    private readonly MeshInstance3D _sparks;
    private readonly OmniLight3D _light;
    private readonly AudioStreamPlayer3D _hum;
    private byte _row;
    private float _level;
    private float _clock;
    private float _unfold = -1f;
    private bool _posed;

    // Wring the ship to nothing within the countdown, for the pilot and gunners whose view leaves with it.
    // Everyone else sees it wind up here and end in a RipcordExit.
    public bool FoldsItself;

    public bool Counting => _row > 0;

    // Seconds to the jump, from the 0.2 s steps on the wire and the clock in between.
    public float Left { get; private set; }

    // 0 until the last seconds, 1 at the jump.
    public float Urgency => Counting ? 1f - Mathf.Clamp(Left / WarningSeconds, 0f, 1f) : 0f;

    // `model` is the ship's visual container and `hull` the hull in it, both in the ship's frame like `box`.
    // By the ship it rides on. Every ship is asked on every row, and looking a node up by name makes garbage.
    private static readonly Dictionary<Node, RipcordCharge> _riding = [];

    public static RipcordCharge? On(Node3D ship) => _riding.GetValueOrDefault(ship);

    public override void _EnterTree() => _riding[GetParent()] = this;

    public override void _ExitTree() => _riding.Remove(GetParent());

    public RipcordCharge(Node3D model, Node3D hull, Aabb box)
    {
        Name = "RipcordCharge";
        _model = model;
        _box = box;
        RipcordLook.Warm();
        AddChild(_skin);
        ShieldSkin.CoverMeshes(_skin, hull, hull.Transform, _glow);
        foreach (var layer in _glow)
        {
            layer.MaterialOverride = RipcordLook.Glow;
            layer.Visible = true; // _skin hides them all
        }

        _wring = new RipcordWring(hull, box);
        AddChild(_wring);

        float length = box.Size.Z;
        _sparks = new MeshInstance3D
        {
            Mesh = RipcordLook.Shed,
            Position = box.GetCenter(),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            CustomAabb = new Aabb(Vector3.One * -length * 3f, Vector3.One * length * 6f),
        };
        AddChild(_sparks);
        _sparks.SetInstanceShaderParameter("seed", GD.Randf());
        _sparks.SetInstanceShaderParameter("extent", box.Size * 0.5f);
        _light = new OmniLight3D
        {
            LightColor = RipcordLook.Tint,
            OmniRange = length * 5f,
            OmniAttenuation = 1.3f,
            ShadowEnabled = false,
            Position = box.GetCenter(),
        };
        AddChild(_light);
        _hum = new AudioStreamPlayer3D
        {
            Bus = "SFX",
            UnitSize = 60f,
            MaxDistance = 2200f,
            Stream = SfxManager.Instance?.GetStream(SfxManager.SfxId.RipcordCharge),
        };
        AddChild(_hum);
        SetProcess(false);
        Show(0f);
    }

    // The countdown off the newest row, 0 = none.
    public void SetLeft(byte steps)
    {
        float most = steps * StepSeconds;
        // A fresh step has only just begun, so this is exact; a repeated one says no more than its range.
        Left = steps != _row ? most : Mathf.Clamp(Left, most - StepSeconds, most);
        _row = steps;
        if (steps == 0)
            return;
        SetProcess(true);
        if (_hum is { Playing: false, Stream: not null })
            _hum.Play();
    }

    // The ship has just come out: stretch it into shape while the last sparks fly off it.
    public void Arrive()
    {
        SetLeft(0);
        _hum.Stop();
        _level = 1f;
        _unfold = 0f;
        Pose(RipcordPose.Unfold(0f, _box));
        SetProcess(true);
    }

    public override void _Process(double delta)
    {
        float dt = (float)delta;
        Left = Mathf.Max(Left - dt, 0f);
        float target = Counting ? Mathf.Lerp(0.12f, 1f, Mathf.Pow(Urgency, 1.4f)) : 0f;
        _level = Mathf.MoveToward(
            _level,
            target,
            dt
                * (
                    Counting ? 1.5f
                    : _unfold >= 0f ? 0f
                    : 2f
                )
        );
        _clock += dt * Mathf.Lerp(0.5f, 1.6f, _level);

        if (_unfold >= 0f)
        {
            _unfold += dt / RipcordPose.UnfoldSeconds;
            Pose(_unfold < 1f ? RipcordPose.Unfold(_unfold, _box) : Transform3D.Identity);
            if (_unfold >= 1f)
                _unfold = -1f;
        }
        else if (_posed)
            Pose(Transform3D.Identity);
        float lead = RipcordWring.WindSeconds + (FoldsItself ? RipcordWring.SnapSeconds : 0f);
        bool wrung = Counting && Left < lead;
        if (wrung)
        {
            _wring.Advance(lead - Left, _level);
            Pose(Transform3D.Identity.Scaled(Vector3.One * 0.001f)); // out of sight, with all that rides on it
        }
        _wring.Visible = wrung && _model.Visible;

        Show(_level);
        if (Counting || _level > 0f || _posed)
            return;
        _hum.Stop();
        SetProcess(false);
    }

    private void Pose(Transform3D pose)
    {
        _posed = pose != Transform3D.Identity;
        _model.Transform = pose;
        _skin.Transform = pose;
    }

    private void Show(float level)
    {
        bool lit = level > 0.001f;
        _sparks.Visible = lit;
        _light.Visible = lit;
        _skin.Visible = lit && _model.Visible; // first person hides the hull, and its glow with it
        if (!lit)
            return;
        _sparks.SetInstanceShaderParameter(ClockParam, _clock);
        _sparks.SetInstanceShaderParameter(LevelParam, level);
        _sparks.SetInstanceShaderParameter(PullParam, Counting ? 1f - Mathf.Clamp(Left / ImplodeSeconds, 0f, 1f) : 0f);
        foreach (var layer in _glow)
            layer.SetInstanceShaderParameter(LevelParam, level);
        _light.LightEnergy = 5f * level * level;
        _hum.VolumeDb = Mathf.LinearToDb(Mathf.Clamp(level * 1.2f, 0.001f, 1f)) - 4f;
    }
}

// A ship leaving, as everyone but its crew sees it.
public partial class RipcordExit : Node3D
{
    private RipcordWring? _wring;
    private Vector3 _middle;
    private float _length;
    private float _age;

    public static RipcordExit Create(Node3D ship, Node3D hull, Aabb box)
    {
        var fx = new RipcordExit
        {
            Name = "RipcordExit",
            Basis = ship.GlobalBasis.Orthonormalized(),
            _wring = new RipcordWring(hull, box) { Visible = true },
            _middle = box.GetCenter(),
            _length = box.Size.Z,
        };
        fx.AddChild(fx._wring);
        fx.Wring();
        return fx;
    }

    private bool Wring() => _wring!.Advance(RipcordWring.WindSeconds + _age, 1f);

    public override void _Process(double delta)
    {
        if (_wring == null)
        {
            if (GetChildCount() == 0)
                QueueFree(); // the burst is over
            return;
        }
        _age += (float)delta;
        if (Wring())
            return;
        _wring.Free();
        _wring = null;
        var burst = RipcordBurst.Create(_length * 0.22f, bay: false, sparks: false); // a glint where the point closes
        burst.Position = _middle;
        AddChild(burst);
    }
}

// The flash at either end: a white pop, a spray of sparks and a light on whatever is near.
public partial class RipcordBurst : Node3D
{
    private static readonly StringName AgeParam = "age";

    private const float Life = 1.3f;
    private float _age;
    private float _glare; // how long the light lingers
    private OmniLight3D _light = null!;
    private MeshInstance3D _layer = null!;

    // `length` is the ship's. `bay` = thrown out of a station: light that fills the dish or the bay and lingers.
    public static RipcordBurst Create(float length, bool bay, bool sparks = true)
    {
        RipcordLook.Warm();
        length = Mathf.Clamp(length, 0.5f, 80f);
        var fx = new RipcordBurst { Name = "RipcordBurst", _glare = bay ? 0.32f : 0.09f };
        fx._layer = new MeshInstance3D
        {
            Mesh = RipcordLook.Burst,
            Scale = Vector3.One * (bay ? length * 1.7f : length),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };
        fx.AddChild(fx._layer);
        fx._layer.SetInstanceShaderParameter("seed", GD.Randf());
        fx._layer.SetInstanceShaderParameter("sparks", sparks ? 1f : 0f);
        fx._light = new OmniLight3D
        {
            LightColor = RipcordLook.Tint.Lerp(Colors.White, 0.5f),
            OmniRange = bay ? Mathf.Max(length * 6f, 110f) : length * 9f,
            OmniAttenuation = bay ? 0.8f : 1.2f,
            LightSpecular = 0.12f, // a polished dish would throw back a second flash
            ShadowEnabled = false,
        };
        fx.AddChild(fx._light);
        fx.Advance(0f);
        return fx;
    }

    public override void _Process(double delta)
    {
        Advance((float)delta);
        if (_age >= Life)
            QueueFree();
    }

    private void Advance(float dt)
    {
        _age += dt;
        _layer.SetInstanceShaderParameter(AgeParam, _age);
        _light.LightEnergy = 16f * Mathf.Exp(-_age / _glare);
        _light.Visible = _light.LightEnergy > 0.05f;
    }
}

// The shared meshes, materials and shaders.
public static class RipcordLook
{
    // The gates' cyan, so a jump of any kind reads as the same thing.
    public static readonly Color Tint = new(0.3f, 0.82f, 1f);

    private const int ShedCount = 260;
    private const int BurstCount = 190; // sparks, after the flash

    public static ArrayMesh Shed { get; private set; } = null!;
    public static ArrayMesh Burst { get; private set; } = null!;
    public static ArrayMesh Lens { get; private set; } = null!;
    public static ShaderMaterial Glow { get; private set; } = null!;
    private static readonly Shader WringShader = new() { Code = WringCode };

    internal static void Warm()
    {
        if (Glow != null)
            return;
        Shed = Quads(ShedCount, ShedShader);
        Burst = Quads(BurstCount + 1, BurstShader);
        Lens = Quads(1, LensShader);
        Lens.SurfaceGetMaterial(0).RenderPriority = -1; // it redraws what is behind it, so the sparks come after
        Glow = new ShaderMaterial { Shader = new Shader { Code = GlowShader } };
        Glow.SetShaderParameter("tint", Tint);
    }

    // A hull surface's own look, on the shader that can bend it.
    internal static ShaderMaterial Wrung(Material? source)
    {
        var mat = new ShaderMaterial { Shader = WringShader };
        mat.SetShaderParameter("tint", Tint);
        if (source is not BaseMaterial3D look)
            return mat;
        mat.SetShaderParameter("albedo", look.AlbedoColor);
        mat.SetShaderParameter("metallic", look.Metallic);
        mat.SetShaderParameter("roughness", look.Roughness);
        if (look.AlbedoTexture is { } color)
            mat.SetShaderParameter("albedo_tex", color);
        if (look.MetallicTexture is { } metal)
            mat.SetShaderParameter("metal_tex", metal);
        if (look.NormalEnabled && look.NormalTexture is { } bumps)
            mat.SetShaderParameter("normal_tex", bumps);
        if (look.EmissionEnabled)
            mat.SetShaderParameter("shine", look.Emission * look.EmissionEnergyMultiplier);
        return mat;
    }

    // One mesh of camera-facing strips; UV2.x numbers them and the shader places them. UV.x across (-1..1), UV.y along.
    private static ArrayMesh Quads(int count, string shader)
    {
        var pos = new Vector3[count * 4];
        var uv = new Vector2[count * 4];
        var id = new Vector2[count * 4];
        var index = new int[count * 6];
        for (int i = 0; i < count; i++)
        {
            for (int c = 0; c < 4; c++)
            {
                uv[i * 4 + c] = new Vector2((c & 1) == 0 ? -1f : 1f, c >> 1);
                id[i * 4 + c] = new Vector2(i, 0f);
            }
            int[] corners = [0, 1, 2, 1, 3, 2];
            for (int c = 0; c < 6; c++)
                index[i * 6 + c] = i * 4 + corners[c];
        }
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = pos;
        arrays[(int)Mesh.ArrayType.TexUV] = uv;
        arrays[(int)Mesh.ArrayType.TexUV2] = id;
        arrays[(int)Mesh.ArrayType.Index] = index;
        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        var material = new ShaderMaterial { Shader = new Shader { Code = shader } };
        material.SetShaderParameter("tint", Tint);
        mesh.SurfaceSetMaterial(0, material);
        mesh.CustomAabb = new Aabb(Vector3.One * -5f, Vector3.One * 10f);
        return mesh;
    }

    private const string HeadCode = """
        shader_type spatial;
        render_mode unshaded, blend_add, depth_draw_never, cull_disabled, shadows_disabled, skip_vertex_transform;
        uniform vec3 tint : source_color;
        """;

    private const string RandomCode = """
        instance uniform float seed = 0.0;
        vec4 rnd(float id, uint salt) {
            uvec4 v = uvec4(uint(id), uint(seed * 16777215.0), salt, 7u) * 1664525u + 1013904223u;
            v.x += v.y * v.w; v.y += v.z * v.x; v.z += v.x * v.y; v.w += v.y * v.z;
            v ^= v >> 16u;
            v.x += v.y * v.w; v.y += v.z * v.x; v.z += v.x * v.y; v.w += v.y * v.z;
            return vec4(v >> 8u) / 16777215.0;
        }
        vec3 on_sphere(vec2 r) {
            float y = 2.0 * r.x - 1.0;
            float a = 6.2831853 * r.y;
            return vec3(sqrt(1.0 - y * y) * vec2(cos(a), sin(a)), y).xzy;
        }
        """;

    // Sparks peeling off the hull and trailing aft in a loose swirl; `pull` drags them all back in.
    private const string ShedShader =
        HeadCode
        + RandomCode
        + ExplosionLayers.RibbonCode
        + """
            instance uniform vec3 extent = vec3(1.0); // half the hull's box
            instance uniform float clock = 0.0;
            instance uniform float level = 0.0;
            instance uniform float pull = 0.0;
            varying float light;

            vec3 path(vec4 r, vec4 q, float t) {
                vec3 dir = on_sphere(r.xy);
                vec3 p = dir * extent;
                float size = length(extent);
                p += normalize(dir / extent) * size * mix(0.08, 0.35, r.z) * sqrt(t);
                p.z -= size * mix(0.5, 2.4, q.x) * t * t;
                float a = (q.y - 0.2) * 2.4 * t;
                p.xy = mat2(vec2(cos(a), sin(a)), vec2(-sin(a), cos(a))) * p.xy;
                return p;
            }

            void vertex() {
                vec4 q = rnd(UV2.x, 21u);
                float turn = clock * mix(0.7, 1.5, q.z) + q.w;
                vec4 r = rnd(UV2.x + 512.0 * floor(turn), 22u);
                float t = fract(turn);
                float in_ = smoothstep(q.x * 0.6, 1.0, pull);
                vec3 head = path(r, q, t) * (1.0 - in_);
                vec3 tail = path(r, q, max(t - mix(0.03, 0.08, level), 0.0)) * (1.0 - in_ * 0.8);
                vec3 a = (MODELVIEW_MATRIX * vec4(head, 1.0)).xyz;
                vec3 b = (MODELVIEW_MATRIX * vec4(tail, 1.0)).xyz;
                float width = length(extent) * mix(0.005, 0.016, pow(r.w, 3.0));
                width = min(width, -a.z * 0.0035); // a streak, not a slab, close to the pilot's eye
                vec4 placed = ribbon(mix(a, b, UV.y), a - b, UV.x, width, PROJECTION_MATRIX[1][1], VIEWPORT_SIZE.y);
                VERTEX = placed.xyz;
                light = placed.w * smoothstep(0.0, 0.08, t) * pow(1.0 - t * (1.0 - in_), 1.5) * mix(0.7, 2.6, level) * (1.0 - 0.95 * in_);
                light *= smoothstep(0.15, 0.6, -a.z); // not in the pilot's eye
                if (q.y * 0.97 > level * 1.1 || a.z > -0.1 || b.z > -0.1)
                    VERTEX = vec3(0.0, 0.0, 1e6);
            }
            void fragment() {
                float core = (1.0 - abs(UV.x)) * (1.0 - UV.y) * smoothstep(0.0, 0.12, UV.y) * 1.3;
                ALBEDO = mix(tint, vec3(1.0), core * 0.7) * core * light;
            }
            """;

    // `wring` 0..1: the hull pinches to a point at its middle, a funnel either side of it, and both halves pour
    // down their funnel into that point, turning faster the nearer they come. In half ship lengths about `middle`.
    private const string WringCode = """
        shader_type spatial;
        render_mode cull_disabled;
        uniform vec3 tint : source_color;
        uniform vec4 albedo : source_color = vec4(1.0);
        uniform float metallic = 0.0;
        uniform float roughness = 1.0;
        uniform vec4 shine : source_color = vec4(0.0);
        uniform sampler2D albedo_tex : source_color, hint_default_white, filter_linear_mipmap_anisotropic;
        uniform sampler2D metal_tex : hint_default_white, filter_linear_mipmap; // roughness G, metal B
        uniform sampler2D normal_tex : hint_normal, filter_linear_mipmap_anisotropic;
        instance uniform vec4 to_ship_x;
        instance uniform vec4 to_ship_y;
        instance uniform vec4 to_ship_z;
        instance uniform vec4 middle; // w = half the ship's length
        instance uniform float wring = 0.0;
        instance uniform float level = 0.0;
        varying float heat;

        vec2 turned(vec2 v, float a) { return vec2(v.x * cos(a) - v.y * sin(a), v.x * sin(a) + v.y * cos(a)); }

        vec3 deform(vec3 q) {
            float grip = smoothstep(0.0, 0.5, wring);
            float flow = 1.02 * pow(clamp((wring - 0.3) / 0.7, 0.0, 1.0), 1.5);
            float d = max(abs(q.z) - flow, 0.0); // how far this slice still is from the point
            float funnel = mix(1.0, smoothstep(0.0, 1.15, d + 0.05), grip) * (1.0 - 0.55 * flow);
            float side = q.z / (abs(q.z) + 0.15);
            float angle = side * wring * (1.5 + 1.3 / (d + 0.3));
            return vec3(turned(q.xy, angle) * funnel, sign(q.z) * d * (1.0 + 0.6 * flow)); // drawn out as it falls
        }

        void vertex() {
            vec4 v = vec4(VERTEX, 1.0);
            mat3 turn = transpose(mat3(to_ship_x.xyz, to_ship_y.xyz, to_ship_z.xyz));
            vec3 q = (vec3(dot(to_ship_x, v), dot(to_ship_y, v), dot(to_ship_z, v)) - middle.xyz) / middle.w;
            vec3 n = normalize(turn * NORMAL);
            vec3 t = normalize(turn * TANGENT);
            vec3 at = deform(q);
            // The bent surface's own directions, so the light follows the twist.
            vec3 along = (deform(q + t * 0.01) - at) * 100.0;
            vec3 beside = (deform(q + cross(n, t) * 0.01) - at) * 100.0;
            vec3 face = cross(along, beside);
            VERTEX = middle.xyz + at * middle.w;
            heat = exp(-5.0 * length(at)) * smoothstep(0.1, 0.6, wring);
            if (dot(face, face) > 1e-8) {
                NORMAL = normalize(face);
                TANGENT = normalize(along);
                BINORMAL = normalize(cross(NORMAL, TANGENT)) * sign(dot(cross(n, t), turn * BINORMAL));
            }
        }

        void fragment() {
            vec4 metal = texture(metal_tex, UV);
            ALBEDO = albedo.rgb * texture(albedo_tex, UV).rgb;
            METALLIC = metallic * metal.b;
            ROUGHNESS = roughness * metal.g;
            NORMAL_MAP = texture(normal_tex, UV).rgb;
            float rim = pow(1.0 - abs(dot(normalize(NORMAL), normalize(VIEW))), 2.5);
            EMISSION = shine.rgb + mix(tint, vec3(1.0), clamp(level * level * 0.6, 0.0, 1.0)) * ((rim * 1.6 + 0.35 * level) * level + heat * 3.0);
        }
        """;

    // Space drawn in toward the point: everything behind the disc, hull included, pulled to its middle.
    private const string LensShader = """
        shader_type spatial;
        render_mode unshaded, depth_draw_never, cull_disabled, shadows_disabled, skip_vertex_transform;
        uniform vec3 tint : source_color;
        uniform sampler2D screen : hint_screen_texture, repeat_disable, filter_linear;
        instance uniform float strength = 0.0;
        varying flat vec2 point;

        void vertex() {
            float scale = length(MODEL_MATRIX[0].xyz);
            UV = vec2(UV.x, UV.y * 2.0 - 1.0);
            vec3 center = (MODELVIEW_MATRIX * vec4(0.0, 0.0, 0.0, 1.0)).xyz;
            VERTEX = center + vec3(UV, 0.0) * scale;
            VERTEX *= max(1.0 - scale / max(length(center), 0.01), 0.2); // clear of the hull, the same size on screen
            vec4 clip = PROJECTION_MATRIX * vec4(center, 1.0);
            point = clip.xy / clip.w * 0.5 + 0.5;
        }
        void fragment() {
            float r = max(length(UV), 0.001);
            if (r >= 1.0)
                discard;
            float pull = strength * smoothstep(1.0, 0.5, r);
            vec2 from = point + (SCREEN_UV - point) * pow(r, -0.35 * pull);
            ALBEDO = textureLod(screen, from, 0.0).rgb + tint * strength * exp(-r * 45.0) * 1.5;
        }
        """;

    private const string GlowShader =
        HeadCode
        + "instance uniform float level = 0.0;\n"
        + ShieldSkin.SkinVertexCode
        + ShieldSkin.NoiseCode
        + """
            void fragment() {
                float rim = pow(1.0 - abs(dot(normalize(NORMAL), normalize(VIEW))), 2.5);
                float n = vnoise(at * 1.3 + vec3(0.0, TIME * 1.1, TIME * 2.6));
                float vein = pow(1.0 - abs(2.0 * n - 1.0), 8.0);
                float light = rim * mix(0.5, 1.6, level) + vein * 0.8 * level + 0.14 * level * level;
                ALBEDO = mix(tint, vec3(1.0), clamp(level * level * 0.6, 0.0, 1.0)) * light * level;
            }
            """;

    // Element 0 is the flash, the rest are sparks. Lengths are in ship lengths.
    private const string BurstShader =
        HeadCode
        + RandomCode
        + ExplosionLayers.RibbonCode
        + """
            instance uniform float age = 0.0;
            instance uniform float sparks = 1.0;
            varying flat int kind;
            varying float light;

            float travel(float speed, float t) { return 0.05 + speed * (1.0 - exp(-3.0 * max(t, 0.0))) / 3.0; }

            void vertex() {
                float scale = length(MODEL_MATRIX[0].xyz);
                kind = min(int(UV2.x), 1);
                light = 1.0;
                if (kind == 0) {
                    float t = age / 0.24;
                    UV = vec2(UV.x, UV.y * 2.0 - 1.0);
                    float size = sparks < 0.5 ? 1.0 - t : mix(0.55, 1.15, sqrt(t)); // without sparks it closes
                    vec3 middle = (MODELVIEW_MATRIX * vec4(0.0, 0.0, 0.0, 1.0)).xyz;
                    VERTEX = middle + vec3(UV, 0.0) * size * scale;
                    // Toward the camera at the same size on screen, clear of the hull.
                    VERTEX *= max(1.0 - 0.6 * scale / max(length(VERTEX), 0.01), 0.2);
                    light = pow(max(1.0 - t, 0.0), 1.4);
                    light *= smoothstep(1.0, 2.4, length(middle) / scale); // the crew's camera flies through it
                    if (t >= 1.0)
                        VERTEX = vec3(0.0, 0.0, 1e6);
                } else {
                    vec4 r = rnd(UV2.x, 31u);
                    vec4 q = rnd(UV2.x, 32u);
                    float life = mix(0.25, 1.2, q.x * q.x);
                    float t = age / life;
                    vec3 dir = on_sphere(r.xy);
                    float speed = mix(1.0, 7.5, r.z * r.z);
                    vec3 a = (MODELVIEW_MATRIX * vec4(dir * travel(speed, age), 1.0)).xyz;
                    vec3 b = (MODELVIEW_MATRIX * vec4(dir * travel(speed, age - 0.05), 1.0)).xyz;
                    vec4 placed = ribbon(mix(a, b, UV.y), a - b, UV.x, min(scale * mix(0.004, 0.012, q.y), max(-a.z, 0.0) * 0.004), PROJECTION_MATRIX[1][1], VIEWPORT_SIZE.y);
                    VERTEX = placed.xyz;
                    light = placed.w * max(1.0 - t, 0.0) * 2.2;
                    if (sparks < 0.5 || t >= 1.0 || a.z > -0.1 || b.z > -0.1)
                        VERTEX = vec3(0.0, 0.0, 1e6);
                }
            }
            void fragment() {
                float r = length(UV);
                if (kind == 0) {
                    float a = atan(UV.y, UV.x);
                    float ray = 0.75 + 0.25 * sin(a * 5.0 + seed * 40.0) * sin(a * 3.0 - seed * 17.0);
                    float body = smoothstep(1.0, 0.0, r / ray);
                    ALBEDO = mix(tint, vec3(1.0), body) * pow(body, 2.2) * 5.0 * light;
                } else {
                    float core = (1.0 - abs(UV.x)) * (1.0 - UV.y);
                    ALBEDO = mix(tint, vec3(1.0), core) * core * light;
                }
            }
            """;
}
