using Godot;

// What the sun does inside the camera: the glare that spreads from the disc, the thin rays of a star shot
// through an aperture, the lens reflections strung across the frame, and the exposure closing down so that
// stars and nebula fade while the sun is in view. Drawn as one full-screen additive pass in the 3D scene,
// before tonemapping and under the HUD.
//
// The glare measures how much of the disc is really visible from the depth buffer, so it shrinks and comes
// back as a rock, station or ship crosses the sun, exactly along its outline. Warp gates are not in that buffer:
// AlephView works out how much their throats hide. The exposure is worked out on
// the CPU (the sky needs it before the depth buffer exists) from the same rough spheres bolts are clipped by.
public partial class SunGlare : MeshInstance3D
{
    private static readonly StringName GatesClearParam = "gates_clear";
    private static readonly StringName PlanetsClearParam = "planets_clear";
    private static readonly StringName GlowAtParam = "glow_at";
    private static readonly StringName SunAtParam = "sun_at";
    private static readonly StringName ToSunParam = "to_sun";
    private static readonly StringName HalfViewParam = "half_view";
    private static readonly StringName DiscParam = "disc";
    private static readonly StringName OffscreenClearParam = "offscreen_clear";
    private static readonly StringName StrengthParam = "strength";

    // The project-wide shader value the sky dims by: 0 = no sun in view, 1 = staring into a strong one. A
    // global and not a uniform of the sky's, because changing one of those rebuilds the sky's reflection map.
    private static readonly StringName Dazzle = "sun_dazzle";

    // Seconds for the exposure to close down and to open up again. Eyes and cameras recover slower.
    private const float CloseSeconds = 0.35f;
    private const float OpenSeconds = 1.1f;

    // A sun of this energy dazzles fully; a weaker one less, but never under MinStrength.
    private const float FullEnergy = 4f;
    private const float MinStrength = 0.6f;

    // How far past the edge of the picture the sun still lights the lens, as a share of half its diagonal.
    private const float EdgeReach = 0.35f;

    // Angular radius of the disc in radians.
    public float DiscRadius { get; set; }

    // Share of the disc that gets past the throats of warp gates, as of the last Track.
    public float GatesClear { get; private set; } = 1f;

    // The same past the planets of the sky (Sun.PlanetsClear). They are not in the depth buffer either.
    public float PlanetsClear { get; set; } = 1f;

    // To the middle of the part of the disc that no planet covers.
    public Vector3 ClearDirection { get; set; } = Vector3.Up;

    private readonly ShaderMaterial _mat = new()
    {
        Shader = new Shader { Code = GlareShader },
        RenderPriority = 127,
    };
    private WorldRenderer? _world;
    private float _strength = 1f;
    private float _dazzle;

    // `world` is null in the effects test bench, where nothing but the depth buffer hides the sun.
    public void Init(WorldRenderer? world)
    {
        _world = world;
        Mesh = new QuadMesh { Size = new Vector2(2f, 2f) };
        MaterialOverride = _mat;
        CastShadow = ShadowCastingSetting.Off;
        ExtraCullMargin = 16384f; // the shader places it, so its real bounds mean nothing
    }

    public void SetLight(Color tint, float energy)
    {
        _strength = Mathf.Lerp(MinStrength, 1f, Mathf.Clamp(energy / FullEnergy, 0f, 1f));
        _mat.SetShaderParameter("tint", tint);
    }

    public void SetDust(DustVolumes.Sector? dust)
    {
        if (dust != null)
            dust.FeedTo(_mat);
        else
            _mat.SetShaderParameter("dust_extinction", 0f);
    }

    public override void _ExitTree() => RenderingServer.GlobalShaderParameterSet(Dazzle, 0f);

    public void Track(Camera3D cam, float delta)
    {
        // Into the camera's own frame: x right, y up, -z forward.
        Vector3 dir = Sun.SkyDirection * cam.GlobalBasis.Orthonormalized();
        Vector2 size = GetViewport().GetVisibleRect().Size;
        float tan = Mathf.Tan(Mathf.DegToRad(cam.Fov) * 0.5f);
        var half = new Vector2(tan * size.X / Mathf.Max(1f, size.Y), tan);

        float inView = 0f;
        float clear = 1f;
        if (dir.Z < -0.05f)
        {
            var at = new Vector2(dir.X, dir.Y) / -dir.Z;
            // 1 anywhere in the picture, easing to 0 a little way outside it.
            float outside = Mathf.Max(Mathf.Abs(at.X) - half.X, Mathf.Abs(at.Y) - half.Y);
            inView = 1f - Mathf.SmoothStep(-0.1f, EdgeReach, outside / half.Length());
            if (inView > 0f && _world != null)
                clear = _world.Bolts.SunVisibility(cam.GlobalPosition, Sun.SkyDirection);
            GatesClear = inView > 0f ? AlephView.LightPast(cam.GlobalPosition, Sun.SkyDirection, DiscRadius) : 1f;
            _mat.SetShaderParameter(GatesClearParam, GatesClear);
            _mat.SetShaderParameter(PlanetsClearParam, PlanetsClear);
            var glow = cam.GlobalBasis.Orthonormalized().Transposed() * ClearDirection;
            _mat.SetShaderParameter(GlowAtParam, new Vector2(glow.X, glow.Y) / -glow.Z);
            _mat.SetShaderParameter(SunAtParam, at);
            _mat.SetShaderParameter(ToSunParam, Sun.SkyDirection);
            _mat.SetShaderParameter(HalfViewParam, half);
            _mat.SetShaderParameter(DiscParam, DiscRadius);
            _mat.SetShaderParameter(OffscreenClearParam, clear);
            _mat.SetShaderParameter(StrengthParam, _strength * inView);
        }
        Visible = inView > 0f;

        float target = _strength * inView * clear * GatesClear * PlanetsClear;
        float seconds = target > _dazzle ? CloseSeconds : OpenSeconds;
        float next = Mathf.Lerp(target, _dazzle, Mathf.Exp(-delta / seconds));
        if (Mathf.Abs(next - target) < 0.002f)
            next = target;
        if (next == _dazzle)
            return;
        _dazzle = next;
        RenderingServer.GlobalShaderParameterSet(Dazzle, _dazzle);
    }

    private const string GlareShader =
        """
            shader_type spatial;
            render_mode unshaded, blend_add, depth_test_disabled, depth_draw_never, cull_disabled, shadows_disabled, fog_disabled;

            """
        + DustShaders.Extinction
        + """

            uniform vec3 to_sun = vec3(0.0, 1.0, 0.0);
            uniform sampler2D depth_tex : hint_depth_texture, filter_nearest, repeat_disable;
            uniform vec3 tint : source_color = vec3(1.0, 0.8, 0.5);
            // The picture as a plane one unit in front of the camera: positions on it are tangents of angles.
            uniform vec2 sun_at;
            uniform vec2 glow_at;                 // the middle of the part of it that no planet covers
            uniform vec2 half_view = vec2(1.0);
            uniform float disc = 0.01;            // angular radius of the sun
            uniform float strength = 1.0;
            uniform float gates_clear = 1.0;      // share of it that gets past the warp gates
            uniform float planets_clear = 1.0;    // and past the planets
            uniform float offscreen_clear = 1.0;  // used when no part of the disc is in the picture

            varying flat float v_clear;

            void vertex() {
            	POSITION = vec4(VERTEX.xy, 1.0, 1.0);
            	// Share of the disc that nothing covers: 48 points on a spiral, evenly spread over its area.
            	float seen = 0.0, total = 0.0;
            	for (int i = 0; i < 48; i++) {
            		float a = float(i) * 2.39996;
            		vec2 p = sun_at + vec2(cos(a), sin(a)) * sqrt((float(i) + 0.5) / 48.0) * disc;
            		vec2 uv = vec2(p.x, -p.y) / half_view * 0.5 + 0.5;
            		if (any(lessThan(uv, vec2(0.0))) || any(greaterThan(uv, vec2(1.0)))) continue;
            		total += 1.0;
            		seen += step(textureLod(depth_tex, uv, 0.0).r, 0.0); // reversed depth: 0 = nothing drawn
            	}
            	v_clear = total > 0.0 ? seen / total : offscreen_clear;
            	v_clear *= gates_clear * planets_clear * through_dust(CAMERA_POSITION_WORLD, to_sun);
            }

            // Light spread along one line through the sun: thin, brightest near the disc.
            float ray(vec2 v, float angle, float width, float reach) {
            	vec2 d = vec2(cos(angle), sin(angle));
            	float along = abs(dot(v, d)), across = abs(d.x * v.y - d.y * v.x);
            	return exp(-across / width) * exp(-along / reach);
            }

            // An image of the aperture: a soft six-sided disc, a little brighter at the rim.
            float iris(vec2 v, float r) {
            	vec2 a = abs(v);
            	float d = mix(max(a.x * 0.866 + a.y * 0.5, a.y), length(v), 0.45) / r;
            	return (1.0 - smoothstep(0.90, 1.04, d)) * (0.45 + 0.55 * d * d);
            }
            // The same, with the colours split the way a lens edge does.
            vec3 ghost(vec2 p, float along, float r, vec3 colour) {
            	vec2 v = p + sun_at * along;
            	return colour * vec3(iris(v, r * 0.96), iris(v, r), iris(v, r * 1.05));
            }

            void fragment() {
            	vec2 p = (SCREEN_UV * 2.0 - 1.0) * vec2(half_view.x, -half_view.y);
            	vec2 v = p - glow_at;
            	float t = length(v);
            	float s2 = disc * disc;

            	// Glare: falls with the square of the distance, white-hot near the disc and its own colour beyond. What a planet
            	// leaves of the disc is as hot as the whole, only smaller.
            	float left = max(planets_clear, 0.01);
            	float near = 1.6 * s2 / (t * t + s2 * 0.8 * left);
            	float wide = 0.020 * exp(-t * 2.2);
            	vec3 c = mix(tint, vec3(1.0), clamp(near * left * 0.9 - 0.1, 0.0, 0.85)) * near + tint * wide;

            	// Aperture rays: six long ones, and a crown of fine ones that ends close to the disc.
            	float rays = 0.0;
            	for (int i = 0; i < 3; i++) // no two the same length: a real aperture is never quite even
            		rays += ray(v, 0.26 + float(i) * 1.0472, 0.0014 + 0.07 * disc, disc * (3.6 + 1.1 * float(i)));
            	float a = atan(v.y, v.x);
            	float crown = pow(0.5 + 0.5 * sin(a * 23.0 + 1.7 * sin(a * 7.0)), 6.0) + 0.7 * pow(0.5 + 0.5 * sin(a * 41.0 + 2.3 * sin(a * 5.0)), 8.0);
            	c += mix(tint, vec3(1.0), 0.25) * (rays * 0.42 + crown * 0.22 * exp(-t / (disc * 2.6)));

            	// Reflections between the lens elements, on the line from the sun through the middle.
            	vec3 g = ghost(p, 0.35, 0.050, vec3(0.9, 0.55, 0.25)) * 0.9
            		+ ghost(p, 0.62, 0.028, vec3(0.35, 0.8, 0.55)) * 1.3
            		+ ghost(p, 1.05, 0.105, vec3(0.30, 0.42, 0.9)) * 0.55
            		+ ghost(p, 1.45, 0.060, vec3(0.7, 0.35, 0.75)) * 0.7
            		+ ghost(p, -0.45, 0.036, vec3(0.45, 0.65, 0.9)) * 0.8;
            	// They crowd into the disc when it is centred, where a real lens shows none.
            	c += g * mix(tint, vec3(1.0), 0.5) * 0.018 * smoothstep(0.04, 0.35, length(sun_at));

            	// Less than one step of the final picture, so the slow falloff does not show bands.
            	float dither = fract(52.9829189 * fract(dot(FRAGCOORD.xy, vec2(0.06711056, 0.00583715)))) - 0.5;
            	c *= strength * v_clear;
            	ALBEDO = max(c + c * dither * 0.12, vec3(0.0));
            }
            """;
}
