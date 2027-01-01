using System;
using Godot;

// Client-only VFX: the shell of blue-green energy a base takes shape in. ConstructionRenderer creates one per
// build once the drone starts sinking into its rock, and grows it out of the rock's middle until it has
// swallowed the rock and is as big as the base will be.
//
// It is ONE sphere. Its shader looks through the surface at two deeper layers, so the veins of light have
// depth. Where the shell cuts through the rock it burns a bright seam. At first only veins, seam and rim show
// (SetCover makes it solid, which hides the drone and the vanishing rock); at the end it burns away in
// patches (BeginFade) and leaves the finished base.
public partial class BuildSphere : MeshInstance3D
{
    private static readonly StringName AgeParam = "age";
    private static readonly StringName CoverParam = "cover";
    private static readonly StringName SeamParam = "seam";
    private static readonly StringName FadeParam = "fade";

    private const float FadeSeconds = 1.8f;

    // One shader and one material for every sphere, warmed by AssetPreloader: compiling on the first build
    // would drop frames.
    private static readonly ShaderMaterial Mat = new()
    {
        Shader = new Shader { Code = Code },
        RenderPriority = 1, // over the fading rock, which has the same centre
    };
    private static readonly SphereMesh Ball = new()
    {
        Radius = 1f,
        Height = 2f,
        RadialSegments = 96,
        Rings = 48,
    };

    internal static void WarmShaders() => _ = Mat;

    // The sector's dust, which hides a distant sphere as it hides the rocks.
    public static void SetDust(DustVolumes.Sector? dust)
    {
        if (dust != null)
            dust.FeedTo(Mat);
        else
            Mat.SetShaderParameter("dust_extinction", 0f);
    }

    private float _radius; // in units, eased toward _target
    private float _target;
    private float _cover; // 0 = see-through, 1 = solid; eased toward _coverTarget
    private float _coverTarget;
    private float _seam = 1f;
    private float _seamTarget = 1f;
    private bool _fading;
    private float _fade; // 0 = whole, 1 = gone
    private float _age;
    private WorldLoop _hum = null!;

    public override void _Ready()
    {
        Name = "BuildSphere";
        Mesh = Ball;
        MaterialOverride = Mat;
        CastShadow = ShadowCastingSetting.Off;
        Scale = Vector3.One * 0.001f;
        AddChild(_hum = WorldLoop.Of(SfxManager.SfxId.ConstructionLoop, near: 300f));
    }

    // The radius to grow to, in units. Eased, so it doesn't jump between updates from the server.
    public void SetEnvelop(float worldRadius) => _target = MathF.Max(0.001f, worldRadius);

    // How solid it is: 1 fully hides what is inside.
    public void SetCover(float cover) => _coverTarget = Mathf.Clamp(cover, 0f, 1f);

    // How bright the seam burns, 0 to 1. A rock that starts to vanish no longer has one, so take it down first.
    public void SetSeam(float seam) => _seamTarget = Mathf.Clamp(seam, 0f, 1f);

    // The base stands: burn away and free itself.
    public void BeginFade()
    {
        _fading = true;
        _hum.End();
        _seamTarget = 1f; // now it is the base that sticks through the shell
    }

    public bool IsFading => _fading;

    public override void _Process(double delta)
    {
        float dt = (float)delta;
        _age += dt;
        float step = Mathf.Min(1f, dt * 3f);
        _radius = Mathf.Lerp(_radius, _target, step);
        _cover = Mathf.Lerp(_cover, _coverTarget, step);
        _seam = Mathf.Lerp(_seam, _seamTarget, step);
        if (_fading && (_fade += dt / FadeSeconds) >= 1f)
        {
            QueueFree();
            return;
        }
        Scale = Vector3.One * Mathf.Max(_radius, 0.001f);
        SetInstanceShaderParameter(AgeParam, _age);
        SetInstanceShaderParameter(CoverParam, _cover);
        SetInstanceShaderParameter(SeamParam, _seam);
        SetInstanceShaderParameter(FadeParam, _fade);
    }

    private const string Code =
        """
            shader_type spatial;
            render_mode unshaded, blend_premul_alpha, cull_back, depth_draw_never, shadows_disabled;

            instance uniform float age = 0.0; // seconds
            instance uniform float cover = 0.0;
            instance uniform float seam = 1.0;
            instance uniform float fade = 0.0;
            uniform sampler2D depth_tex : hint_depth_texture, filter_nearest, repeat_disable;

            varying vec3 at;       // on the unit sphere
            varying flat vec3 eye; // the camera, in the same space
            varying float clear;   // the share of its light that gets through the sector's dust
            """
        + "\n"
        + DustShaders.Extinction
        + """

            float hash(vec3 p) {
                p = fract(p * 0.1031);
                p += dot(p, p.zyx + 31.32);
                return fract((p.x + p.y) * p.z);
            }
            float noise(vec3 p) {
                p += 64.0;
                vec3 i = floor(p), f = fract(p);
                f = f * f * (3.0 - 2.0 * f);
                return mix(
                    mix(mix(hash(i), hash(i + vec3(1, 0, 0)), f.x), mix(hash(i + vec3(0, 1, 0)), hash(i + vec3(1, 1, 0)), f.x), f.y),
                    mix(mix(hash(i + vec3(0, 0, 1)), hash(i + vec3(1, 0, 1)), f.x), mix(hash(i + vec3(0, 1, 1)), hash(i + vec3(1, 1, 1)), f.x), f.y),
                    f.z);
            }
            vec3 turn(vec3 p, float a) {
                return vec3(cos(a) * p.x + sin(a) * p.z, p.y, cos(a) * p.z - sin(a) * p.x);
            }

            // Veins of light on a layer: .x is how bright, .y a soft cloud between them.
            vec2 veins(vec3 p, float scale, float t) {
                vec3 q = p * scale;
                vec3 bend = vec3(noise(q * 0.8 + t * 0.21), noise(q * 0.8 + 17.0 - t * 0.17), noise(q * 0.8 + 41.0));
                q += (bend - 0.5) * 2.6;
                float wide = noise(q + t * 0.13);
                float fine = noise(q * 2.3 - t * 0.2);
                float line = 1.0 - abs(2.0 * mix(wide, fine, 0.3) - 1.0);
                float strength = smoothstep(0.35, 0.75, noise(p * 2.1 - t * 0.35)); // they come and go
                return vec2(pow(line, 14.0) * (0.25 + strength), wide * 0.65 + fine * 0.35);
            }

            void vertex() {
                at = VERTEX;
                eye = (inverse(MODEL_MATRIX) * vec4(CAMERA_POSITION_WORLD, 1.0)).xyz;
                clear = through_dust_to(CAMERA_POSITION_WORLD, (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz);
            }

            void fragment() {
                vec3 p = normalize(at);
                vec3 ray = normalize(p - eye);
                float facing = clamp(-dot(p, ray), 0.0, 1.0);

                // The surface, and two layers seen through it.
                vec2 top = veins(turn(p, age * 0.05), 3.1, age);
                float glow = top.x;
                float cloud = top.y * 0.4;
                for (int i = 0; i < 2; i++) {
                    float r = i == 0 ? 0.86 : 0.66;
                    float inside = facing * facing - 1.0 + r * r;
                    if (inside <= 0.0)
                        continue;
                    vec3 deep = (p + ray * (facing - sqrt(inside))) / r;
                    vec2 v = veins(turn(deep, age * (i == 0 ? -0.09 : 0.14)), i == 0 ? 2.6 : 2.0, age + 20.0 * float(i + 1));
                    float edge = smoothstep(0.0, 0.12, inside);
                    glow += v.x * edge * (i == 0 ? 0.45 : 0.25);
                    cloud += v.y * edge * 0.3;
                }

                // A thin hoop of light runs from pole to pole, laying down the shell.
                float height = dot(p, normalize(vec3(0.25, 1.0, 0.15)));
                float sweep = height - (fract(age * 0.16) * 2.6 - 1.3);
                float hoop = exp(-abs(sweep) * 70.0) + 0.22 * exp(-max(sweep, 0.0) * 9.0) * step(0.0, sweep);
                hoop *= 0.35 + 0.9 * top.y;

                // Where something solid sticks through the shell.
                float depth = texture(depth_tex, SCREEN_UV).x;
                vec4 behind = INV_PROJECTION_MATRIX * vec4(SCREEN_UV * 2.0 - 1.0, depth, 1.0);
                float gap = (VERTEX.z - behind.z / behind.w) / length(MODEL_MATRIX[0].xyz);
                float burn = exp(-max(gap, 0.0) * 42.0) + 0.3 * exp(-max(gap, 0.0) * 9.0);
                burn *= seam * (0.55 + 0.9 * noise(p * 14.0 + age * 1.3));

                float rim = pow(1.0 - facing, 3.0);
                vec3 light = vec3(0.001, 0.012, 0.014) + vec3(0.004, 0.075, 0.07) * cloud * cloud * 1.6;
                light *= 0.35 + 0.65 * facing;
                light += mix(vec3(0.03, 0.75, 0.52), vec3(0.55, 1.5, 1.2), clamp(glow * glow, 0.0, 1.0)) * glow * 0.9;
                light += vec3(0.06, 0.85, 0.66) * (rim * 0.7 + hoop * 0.8);
                light += vec3(0.35, 1.7, 1.25) * burn;

                float solid = max(cover, clamp(glow * 0.6 + rim * 0.5 + hoop * 0.4 + burn, 0.0, 1.0) * 0.9);
                light *= mix(0.55, 1.0, cover);

                // Burns away in patches, each with a hot edge.
                if (fade > 0.0) {
                    float patches = noise(p * 3.0 + 7.0) * 0.65 + noise(p * 9.0) * 0.35;
                    float left = patches - mix(0.1, 0.95, fade);
                    light = light * smoothstep(0.0, 0.03, left) + vec3(0.35, 1.7, 1.25) * exp(-abs(left) * 70.0) * smoothstep(0.0, 0.08, fade) * (1.0 - fade);
                    solid *= smoothstep(0.0, 0.03, left);
                }
                ALBEDO = light * clear;
                ALPHA = clamp(solid, 0.0, 1.0) * clear;
            }
            """;
}
