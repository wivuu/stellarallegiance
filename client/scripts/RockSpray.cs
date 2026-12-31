using System;
using System.Collections.Generic;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;

// Rock being broken: chips and a haze of dust flying off one spot on an asteroid, for as long as something
// cuts (MiningBeam) or grinds (ConstructionRenderer) there. The chips are broken out of that very asteroid's
// own model and wear its textures and tint, so they always match the rock they come from.
public partial class RockSpray : Node3D
{
    // Lengths in units, times in seconds.
    public readonly record struct Flow(
        int Chips,
        float Life,
        float SpeedMin,
        float SpeedMax,
        float Drag,
        float ChipRadius, // of the biggest
        float Footprint, // how wide a spot the chips leave from
        int Puffs,
        float PuffRadius
    );

    // A laser cutting: a few small splinters. A drone grinding its way in: a wide spray of rubble.
    public static readonly Flow Cutting = new(34, 1.5f, 3f, 15f, 5f, 0.42f, 0.25f, 26, 0.34f);
    public static readonly Flow Grinding = new(64, 1.8f, 4f, 16f, 5f, 0.7f, 2.2f, 34, 0.9f);

    private readonly Flow _flow;
    private GpuParticles3D _chips = null!;
    private GpuParticles3D? _dust;
    private (string Variant, Color Tint)? _dressed;
    private bool _stopping;
    private double _stopAge;

    public RockSpray()
        : this(Cutting) { } // Godot needs one

    public RockSpray(Flow flow) => _flow = flow;

    public override void _Ready()
    {
        EngineGlow.WarmShaders(); // the dust
        float reach = _flow.SpeedMax * _flow.Life + _flow.Footprint;
        _chips = new GpuParticles3D
        {
            Amount = _flow.Chips,
            Lifetime = _flow.Life,
            Randomness = 0.4f,
            LocalCoords = false, // chips keep their course when the spot moves
            ProcessMaterial = new ParticleProcessMaterial
            {
                EmissionShape = ParticleProcessMaterial.EmissionShapeEnum.Sphere,
                EmissionSphereRadius = _flow.Footprint,
                Direction = Vector3.Up, // +Y is the way out of the rock, see Aim
                Spread = 70f,
                InitialVelocityMin = _flow.SpeedMin,
                InitialVelocityMax = _flow.SpeedMax,
                Gravity = Vector3.Zero,
                DampingMin = _flow.Drag * 0.6f,
                DampingMax = _flow.Drag,
                AngleMin = 0f, // the shader tumbles the chip by this angle about an axis of its own
                AngleMax = 360f,
                AngularVelocityMin = -420f,
                AngularVelocityMax = 420f,
                ScaleMin = _flow.ChipRadius * 0.6f,
                ScaleMax = _flow.ChipRadius,
            },
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            VisibilityAabb = new Aabb(Vector3.One * -reach, Vector3.One * 2f * reach),
            Emitting = false,
        };
        AddChild(_chips);
    }

    // Break pieces off `rock` at a point of its surface, `outward` being the way out of it there.
    public void Aim(Asteroid row, MeshInstance3D? rock, Vector3 at, Vector3 outward)
    {
        if (_stopping)
            return;
        Dress(row, rock);
        var turn =
            outward.Dot(Vector3.Up) < -0.9999f
                ? new Quaternion(Vector3.Right, Mathf.Pi)
                : new Quaternion(Vector3.Up, outward);
        GlobalTransform = new Transform3D(new Basis(turn), at);
        Emit(true);
    }

    // No more chips for now; those in flight fly on.
    public void Pause() => Emit(false);

    // The same for good: frees itself once the last chip and the last of the dust are gone.
    public void Stop()
    {
        _stopping = true;
        Emit(false);
    }

    private void Emit(bool on)
    {
        // A rock without a model has nothing to break chips from.
        _chips.Emitting = on && _chips.DrawPass1 != null;
        if (_dust != null)
            _dust.Emitting = on;
    }

    public override void _Process(double delta)
    {
        EngineGlow.LightSmoke();
        if (_stopping && (_stopAge += delta) > _flow.Life + 0.1)
            QueueFree();
    }

    private void Dress(Asteroid row, MeshInstance3D? rock)
    {
        var skin = RockWaves.SkinOf(rock);
        var wanted = (row.Variant, skin?.AlbedoColor ?? Colors.White);
        if (_dressed == wanted)
            return;
        _dressed = wanted;
        _chips.DrawPass1 = ChipsOf(row.Variant);
        _chips.MaterialOverride = skin != null ? SkinOf(row.Variant, skin) : null;

        _dust?.QueueFree();
        float r = _flow.PuffRadius;
        _dust = EngineGlow.NewSmoke(
            [new Vector4(0f, 0f, 0f, r)],
            1,
            new EngineGlow.SmokeFlow(_flow.Puffs, _flow.Life, Speed: 7f * r, Spread: 5f, Swirl: 3f, Billowing: 0.8f),
            DustColour((RockClass)row.RockClass),
            EngineGlow.RockDustLook
        );
        _dust.RotationDegrees = new Vector3(90f, 0f, 0f); // it blows toward -Z
        AddChild(_dust);
    }

    // The fines settled on each kind of rock: "dust" in tools/asteroid-gen/shapefield.py, linear.
    private static Color DustColour(RockClass kind) =>
        (
            kind switch
            {
                RockClass.Carbonaceous => new Color(0.050f, 0.066f, 0.100f),
                RockClass.Silicon => new Color(0.225f, 0.275f, 0.190f),
                RockClass.Uranium => new Color(0.250f, 0.086f, 0.018f),
                RockClass.Helium3 => new Color(0.170f, 0.300f, 0.345f),
                _ => new Color(0.098f, 0.080f, 0.062f),
            }
        ).LinearToSrgb();

    // ---- The chips, built once per asteroid model ------------------------------------------------

    private const int Shapes = 5; // different chips in one mesh; the shader shows each particle one of them
    private const int MostTriangles = 100; // of one chip

    private static readonly Dictionary<string, ArrayMesh?> _meshes = new();
    private static readonly Dictionary<(string, Color), ShaderMaterial> _skins = new();
    private static Shader? _shader;

    // AssetPreloader calls this for every variant: it reads the model back from the GPU.
    internal static void Warm(string variant)
    {
        _shader ??= new Shader { Code = ChipShader };
        ChipsOf(variant);
    }

    private static ShaderMaterial SkinOf(string variant, StandardMaterial3D skin)
    {
        if (_skins.TryGetValue((variant, skin.AlbedoColor), out var mat))
            return mat;
        mat = new ShaderMaterial { Shader = _shader ??= new Shader { Code = ChipShader } };
        mat.SetShaderParameter("tint", skin.AlbedoColor);
        mat.SetShaderParameter("albedo_tex", skin.AlbedoTexture);
        mat.SetShaderParameter("normal_tex", skin.NormalTexture);
        mat.SetShaderParameter("orm_tex", skin.RoughnessTexture);
        mat.SetShaderParameter("glow_tex", skin.EmissionTexture);
        mat.SetShaderParameter("glow_energy", RockWaves.GlowOf(skin));
        return _skins[(variant, skin.AlbedoColor)] = mat;
    }

    private static ArrayMesh? ChipsOf(string variant)
    {
        if (_meshes.TryGetValue(variant, out var known))
            return known;
        ArrayMesh? chips = null;
        if (!string.IsNullOrEmpty(variant) && AsteroidRenderer.AsteroidMesh(variant).Mesh is { } rock)
            chips = Break(rock, variant);
        return _meshes[variant] = chips;
    }

    // Chips are the whole rock at its coarsest useful detail with a few sides broken off: that keeps its
    // facets and its colours, and leaves flat fresh faces no whole asteroid has.
    private static ArrayMesh Break(Mesh rock, string variant)
    {
        var arrays = rock.SurfaceGetArrays(0);
        var pos = arrays[(int)Mesh.ArrayType.Vertex].AsVector3Array();
        var uv = arrays[(int)Mesh.ArrayType.TexUV].AsVector2Array();
        int[] index = CoarseIndex(rock) ?? arrays[(int)Mesh.ArrayType.Index].AsInt32Array();

        var rng = new RandomNumberGenerator { Seed = variant.Hash() }; // the same chips for everyone
        var tool = new SurfaceTool();
        tool.Begin(Mesh.PrimitiveType.Triangles);
        for (int shape = 0; shape < Shapes; shape++)
        {
            var cuts = new Plane[4];
            for (int i = 0; i < cuts.Length; i++)
            {
                var away = new Vector3(rng.Randfn(), rng.Randfn(), rng.Randfn()).Normalized();
                cuts[i] = new Plane(away, rng.RandfRange(0.25f, 0.6f));
            }
            Chip(tool, shape, pos, uv, index, cuts);
        }
        tool.GenerateTangents();
        return tool.Commit();
    }

    private static void Chip(SurfaceTool tool, int shape, Vector3[] pos, Vector2[] uv, int[] index, Plane[] cuts)
    {
        float radius = 0f;
        foreach (int i in index)
            radius = Mathf.Max(radius, pos[i].Length());
        var at = new Vector3[index.Length];
        var box = new Aabb();
        for (int n = 0; n < index.Length; n++)
        {
            Vector3 p = pos[index[n]] / radius;
            foreach (var cut in cuts)
                p -= cut.Normal * Mathf.Max(0f, cut.DistanceTo(p));
            at[n] = p;
            box = n == 0 ? new Aabb(p, Vector3.Zero) : box.Expand(p);
        }
        float size = box.GetLongestAxisSize() * 0.5f;
        for (int n = 0; n < at.Length; n += 3)
        {
            // Godot's front faces run clockwise.
            Vector3 normal = (at[n + 2] - at[n]).Cross(at[n + 1] - at[n]);
            if (normal.LengthSquared() < 1e-10f)
                continue; // a cut pressed it flat
            normal = normal.Normalized();
            bool fresh = Array.Exists(cuts, cut => cut.Normal.Dot(normal) > 0.99f);
            for (int k = 0; k < 3; k++)
            {
                tool.SetNormal(normal);
                tool.SetUV(uv[index[n + k]]);
                tool.SetUV2(new Vector2(shape, fresh ? 1f : 0f));
                tool.AddVertex((at[n + k] - box.GetCenter()) / size);
            }
        }
    }

    // The most detailed of the import's own simplified versions that is small enough for a chip.
    private static int[]? CoarseIndex(Mesh rock)
    {
        var surface = RenderingServer.MeshGetSurface(rock.GetRid(), 0);
        if (!surface.TryGetValue("lods", out var lods))
            return null;
        bool wide = surface["vertex_count"].AsInt32() > 65535;
        int[]? best = null;
        foreach (var lod in lods.AsGodotArray())
        {
            byte[] raw = lod.AsGodotDictionary()["index_data"].AsByteArray();
            var index = new int[raw.Length / (wide ? 4 : 2)];
            if (index.Length > MostTriangles * 3 || index.Length <= (best?.Length ?? 0))
                continue;
            for (int i = 0; i < index.Length; i++)
                index[i] = wide ? BitConverter.ToInt32(raw, i * 4) : BitConverter.ToUInt16(raw, i * 2);
            best = index;
        }
        return best;
    }

    private const string ChipShader = """
        shader_type spatial;
        render_mode shadows_disabled;

        const float SHAPES = 5.0;
        uniform vec4 tint : source_color = vec4(1.0);
        uniform sampler2D albedo_tex : source_color, filter_linear_mipmap;
        uniform sampler2D normal_tex : hint_normal, filter_linear_mipmap;
        uniform sampler2D orm_tex : filter_linear_mipmap;
        uniform sampler2D glow_tex : source_color, hint_default_black, filter_linear_mipmap;
        uniform float glow_energy = 0.0;
        varying float fresh;

        vec3 spin(vec3 v, vec3 axis, float c, float s) {
            return v * c + cross(axis, v) * s + axis * dot(axis, v) * (1.0 - c);
        }

        void vertex() {
            uvec3 h = uvec3(uint(INSTANCE_ID)) * uvec3(1597334677u, 3812015801u, 2798796415u);
            h = (h ^ (h >> 15u)) * 2246822519u;
            h ^= h >> 13u;
            vec3 r = vec3(h >> 8u) / 16777216.0;

            // Mostly small ones. They shrink away at the end instead of popping.
            float life = INSTANCE_CUSTOM.y;
            float size = mix(0.3, 1.0, r.x * r.x) * smoothstep(0.0, 0.04, life) * (1.0 - smoothstep(0.65, 1.0, life));
            if (UV2.x != floor(r.y * SHAPES))
                size = 0.0;
            float y = 2.0 * r.z - 1.0;
            float a = 6.2831853 * fract(r.x * 37.0 + r.y * 11.0);
            vec3 axis = vec3(sqrt(1.0 - y * y) * cos(a), y, sqrt(1.0 - y * y) * sin(a));
            float c = cos(INSTANCE_CUSTOM.x);
            float s = sin(INSTANCE_CUSTOM.x);
            VERTEX = spin(VERTEX * size, axis, c, s);
            NORMAL = spin(NORMAL, axis, c, s);
            TANGENT = spin(TANGENT, axis, c, s);
            BINORMAL = spin(BINORMAL, axis, c, s);
            fresh = UV2.y;
        }

        void fragment() {
            vec3 orm = texture(orm_tex, UV).rgb;
            // Broken faces have had no time to gather dust.
            ALBEDO = min(texture(albedo_tex, UV).rgb * tint.rgb * mix(1.0, 1.5, fresh), vec3(1.0));
            NORMAL_MAP = texture(normal_tex, UV).rgb;
            ROUGHNESS = orm.g;
            METALLIC = orm.b;
            EMISSION = texture(glow_tex, UV).rgb * glow_energy;
        }
        """;
}
