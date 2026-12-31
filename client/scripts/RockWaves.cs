using Godot;

// A rock's surface rippling like water around the spots where mining lasers cut it. While it does, the rock wears
// a copy of its own material that also moves the surface, so the waves have its colours, light and shadows. The
// waves swell when a cut starts and settle after it ends; then the rock gets its plain material back.
public partial class RockWaves : Node
{
    private static readonly StringName CutAtParam = "cut_at";
    private static readonly StringName CutOutwardParam = "cut_outward";
    private static readonly StringName TimeParam = "time";

    private const int MostCuts = 4; // the shader's array size: miners on one rock
    private const float FadeFrom = 90f; // units from the camera; further out the waves are too small to see
    private const float FadeTo = 150f;
    private const float SwellSec = 0.5f;

    private struct Cut
    {
        public ulong Miner; // 0 = free
        public Vector3 At; // in the rock's own space, like Outward
        public Vector3 Outward;
        public float Strength; // 0..1, eased toward Wanted
        public float Wanted;
    }

    private static readonly Shader WaveShader = new() { Code = Code };

    private readonly Cut[] _cuts = new Cut[MostCuts];
    private readonly Vector4[] _at = new Vector4[MostCuts];
    private readonly Vector4[] _outward = new Vector4[MostCuts];
    private readonly ShaderMaterial _mat = new() { Shader = WaveShader };
    private MeshInstance3D _rock = null!;
    private float _time;

    internal static void WarmShaders() => _ = WaveShader;

    // A rock's own material, whatever it wears right now.
    internal static StandardMaterial3D? SkinOf(MeshInstance3D? rock) =>
        (rock?.GetSurfaceOverrideMaterial(0) ?? rock?.Mesh?.SurfaceGetMaterial(0)) as StandardMaterial3D;

    // How strongly its molten parts shine; 0 for a rock without any.
    internal static float GlowOf(StandardMaterial3D skin) =>
        skin.EmissionEnabled && skin.EmissionTexture != null ? skin.EmissionEnergyMultiplier : 0f;

    // Call every frame while `miner` cuts `rock` there (in world space).
    public static void Strike(MeshInstance3D rock, ulong miner, Vector3 at, Vector3 outward, Vector3 camera)
    {
        float shown = 1f - Mathf.SmoothStep(FadeFrom, FadeTo, camera.DistanceTo(at));
        var waves = rock.GetNodeOrNull<RockWaves>(nameof(RockWaves));
        if (waves == null)
        {
            if (shown <= 0f || SkinOf(rock) is not { } skin)
                return;
            waves = new RockWaves { Name = nameof(RockWaves), _rock = rock };
            waves._mat.SetShaderParameter("tint", skin.AlbedoColor);
            waves._mat.SetShaderParameter("albedo_tex", skin.AlbedoTexture);
            waves._mat.SetShaderParameter("normal_tex", skin.NormalTexture);
            waves._mat.SetShaderParameter("orm_tex", skin.RoughnessTexture);
            waves._mat.SetShaderParameter("glow_tex", skin.EmissionTexture);
            waves._mat.SetShaderParameter("glow_energy", GlowOf(skin));
            rock.AddChild(waves);
        }
        waves.Hold(miner, rock.ToLocal(at), (rock.GlobalBasis.Inverse() * outward).Normalized(), shown);
    }

    private void Hold(ulong miner, Vector3 at, Vector3 outward, float shown)
    {
        int slot = System.Array.FindIndex(_cuts, c => c.Miner == miner);
        if (slot < 0)
        {
            slot = System.Array.FindIndex(_cuts, c => c.Miner == 0);
            if (slot < 0)
                return;
            _cuts[slot] = new Cut
            {
                Miner = miner,
                At = at,
                Outward = outward,
            };
        }
        ref var cut = ref _cuts[slot];
        // The beam's end jumps over bumps as the rock turns; the waves follow it smoothly.
        float ease = 1f - Mathf.Exp(-8f * (float)GetProcessDeltaTime());
        cut.At = cut.At.Lerp(at, ease);
        cut.Outward = cut.Outward.Lerp(outward, ease).Normalized();
        cut.Wanted = shown;
    }

    public override void _Process(double delta)
    {
        _time += (float)delta;
        bool any = false;
        for (int i = 0; i < MostCuts; i++)
        {
            ref var cut = ref _cuts[i];
            cut.Strength = Mathf.MoveToward(cut.Strength, cut.Wanted, (float)delta / SwellSec);
            if (cut.Strength <= 0f && cut.Wanted <= 0f)
                cut.Miner = 0;
            any |= cut.Miner != 0;
            cut.Wanted = 0f; // until the next Strike
            _at[i] = new Vector4(cut.At.X, cut.At.Y, cut.At.Z, cut.Strength);
            _outward[i] = new Vector4(cut.Outward.X, cut.Outward.Y, cut.Outward.Z, 0f);
        }
        _mat.SetShaderParameter(CutAtParam, _at);
        _mat.SetShaderParameter(CutOutwardParam, _outward);
        _mat.SetShaderParameter(TimeParam, _time);
        _rock.MaterialOverride = any ? _mat : null;
        if (!any)
        {
            Name = "Settled"; // a cut that starts this very frame makes a new one
            QueueFree();
        }
    }

    // Without waves this must look exactly like the rocks' imported StandardMaterial3D.
    private const string Code = """
        shader_type spatial;
        render_mode blend_mix, depth_draw_opaque, cull_back, diffuse_burley, specular_schlick_ggx;

        const float REACH = 6.0;   // how far the waves run, in units
        const float HEIGHT = 0.22; // of the waves next to the cut, in units, give or take 45%
        const float LENGTH = 1.3;  // from crest to crest
        const float SPEED = 7.0;   // units per second
        const float UNEVEN = 0.16; // how far the rings bend, in units
        const float K = 6.2831853 / LENGTH;

        uniform vec4 tint : source_color = vec4(1.0);
        uniform sampler2D albedo_tex : source_color, filter_linear_mipmap, repeat_disable;
        uniform sampler2D normal_tex : hint_roughness_normal, filter_linear_mipmap, repeat_disable;
        uniform sampler2D orm_tex : hint_default_white, filter_linear_mipmap, repeat_disable;
        uniform sampler2D glow_tex : source_color, hint_default_black, filter_linear_mipmap, repeat_disable;
        uniform float glow_energy = 0.0;
        uniform vec4 cut_at[4];      // in the rock's own space; .w is the strength
        uniform vec4 cut_outward[4];
        uniform float time;
        varying vec3 at; // on the still surface

        float height_at(float far) {
            float left = max(1.0 - far / REACH, 0.0);
            return HEIGHT * left * smoothstep(0.0, 0.5, left);
        }

        // How far out the surface stands, `off` units from a cut. The rings bend, bunch up and
        // vary in height from place to place, so they don't look drawn with a compass.
        float wave(vec3 off) {
            float far = length(off);
            float bend = sin(dot(off, vec3(1.1, 0.7, -0.9)) + 0.9 * time) + sin(dot(off, vec3(-0.8, 1.3, 1.0)) - 1.3 * time);
            float swell = sin(dot(off, vec3(0.9, -1.2, 0.6)) + 1.7 * time);
            float phase = K * (far + UNEVEN * bend * smoothstep(0.0, 1.5, far) - SPEED * time);
            return height_at(far) * (1.0 + 0.45 * swell) * cos(phase);
        }

        void vertex() {
            at = VERTEX;
            float units = length(MODEL_MATRIX[0].xyz);
            for (int i = 0; i < 4; i++) {
                vec3 off = (at - cut_at[i].xyz) * units;
                if (cut_at[i].w > 0.0 && length(off) < REACH)
                    VERTEX += cut_outward[i].xyz * cut_at[i].w * wave(off) / units;
            }
        }

        void fragment() {
            float units = length(MODEL_MATRIX[0].xyz);
            vec3 slope = vec3(0.0);
            float soft = 0.0;
            for (int i = 0; i < 4; i++) {
                vec3 off = (at - cut_at[i].xyz) * units;
                float far = length(off);
                if (cut_at[i].w <= 0.0 || far >= REACH)
                    continue;
                soft = max(soft, cut_at[i].w * height_at(far) / HEIGHT);
                const vec2 STEP = vec2(0.03, 0.0);
                float here = wave(off);
                slope += cut_at[i].w / STEP.x
                    * (vec3(wave(off + STEP.xyy), wave(off + STEP.yxy), wave(off + STEP.yyx)) - here);
            }
            slope = (VIEW_MATRIX * MODEL_MATRIX * vec4(slope / units, 0.0)).xyz;
            NORMAL = normalize(NORMAL - (slope - NORMAL * dot(slope, NORMAL)));

            vec3 orm = texture(orm_tex, UV).rgb;
            ALBEDO = texture(albedo_tex, UV).rgb * tint.rgb;
            NORMAL_MAP = texture(normal_tex, UV).rgb;
            NORMAL_MAP_DEPTH = mix(1.0, 0.3, soft); // less grain where it flows, or the waves get lost in it
            AO = orm.r;
            ROUGHNESS = orm.g;
            METALLIC = orm.b;
            EMISSION = texture(glow_tex, UV).rgb * glow_energy;
        }
        """;
}
