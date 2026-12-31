using Godot;
using StellarAllegiance.Net;

// Drives the per-sector VISUAL environment the server streams alongside each sector static: the
// directional sun, the DUST and the god rays. It's a sibling of the WorldEnvironment /
// DirectionalLight3D / Sun / Starscape nodes and is invoked from WorldRenderer.ApplySectorEnv whenever
// the local (or F3-viewed) sector changes. Nebula overrides are owned by Starscape; this node owns the
// sun + dust so those concerns stay out of the sky shader.
//
// The dust is a ray-marched volume: DustVolumes bakes the streamed clouds of every known sector ahead of
// time, DustEffect draws the one on screen, DustShadowMap keeps the sun off the dust behind rocks and
// stations. Godot's own volumetric fog stays off: an earlier attempt with it tinted every ship instead of
// drawing clouds.
//
// God rays are a SCREEN-SPACE crepuscular pass (see GodRayShaderCode) on a CanvasLayer below the HUD:
// it smears the bright sun (and sunlit dust) into light shafts and only amplifies already-bright pixels,
// so it never flat-tints geometry the way the volumetric fog did. Driven by `sun.god-rays`.
//
// A null env (or an omitted sub-block) restores that concern to the stock Main.tscn default: the
// static authored sun, no dust, no god rays — so a map with no `environment:` renders exactly as before.
public partial class SectorEnvironment : Node3D
{
    private static readonly StringName PresentParam = "present";
    private static readonly StringName SunPosParam = "sun_pos";
    private static readonly StringName AspectParam = "aspect";

    private DirectionalLight3D _light = null!;
    private WorldEnvironment _worldEnv = null!;
    private Sun? _sun;
    private DustField? _motes;
    private Starscape? _starscape; // the sky shader must re-aim whenever ApplySun moves the light

    // Captured from Main.tscn at boot so a sector with no sun override restores the authored look.
    private Transform3D _defaultLightXform;
    private Color _defaultLightColor;
    private float _defaultLightEnergy;
    private float _defaultLightSpecular; // Main.tscn keeps this well under 1: metal hulls blow out to white otherwise
    private float _defaultAmbientEnergy; // WorldEnvironment ambient-light energy at boot (sun.ambient restores to this)

    private float _defaultGlowIntensity; // WorldEnvironment glow intensity at boot (sun.bloom multiplies this)

    private int _currentSector = -1;
    private bool _appliedEnv; // did the last apply for _currentSector carry a real (non-null) env?

    private readonly DustVolumes _dust = new();
    private DustEffect? _dustEffect; // null when this renderer cannot draw dust
    private readonly DustShadowMap _shadowMap = new();
    private DustVolumes.Sector? _dustShown;

    // Rocks tumble slowly, so their shadows are redrawn a few times a second.
    private const float ShadowSeconds = 0.2f;
    private float _shadowAge;
    private bool _shadowsShown;

    // Whether anything can cast a shadow here: that takes a sun, and dust for the shadow to fall through.
    // WorldRenderer only looks for occluders while it is true.
    public bool CastsSectorShadows => _dustShown is { Env.HasSun: true };

    // The rocks and stations near the camera, each with its outline points in its own frame
    // (EnvironmentRenderer.GatherShadowOccluders).
    private System.Collections.Generic.IReadOnlyList<(Node3D Node, Vector3[] LocalVerts)> _occluders = System.Array.Empty<(
        Node3D,
        Vector3[]
    )>();

    // God rays: a screen-space crepuscular-ray post pass on a CanvasLayer BELOW the HUD (layer -1) that
    // smears the bright sun (and sunlit dust) into light shafts. It only amplifies already-bright pixels,
    // so it never tints dark geometry (unlike the volumetric-fog attempt). Driven by `sun.god-rays`.
    private CanvasLayer _godRayLayer = null!;
    private ShaderMaterial _godRayMat = null!;
    private float _godRaysStrength;
    private bool _godRaysOn;

    public override void _Ready()
    {
        _light = GetNode<DirectionalLight3D>("../DirectionalLight3D");
        _worldEnv = GetNode<WorldEnvironment>("../WorldEnvironment");
        _sun = GetNodeOrNull<Sun>("../Sun");
        _motes = GetNodeOrNull<DustField>("../DustField");
        _starscape = GetNodeOrNull<Starscape>("../Starscape");

        _defaultLightXform = _light.Transform;
        _defaultLightColor = _light.LightColor;
        _defaultLightEnergy = _light.LightEnergy;
        _defaultLightSpecular = _light.LightSpecular;

        // This driver never uses volumetric fog. Ensure it's off even if a scene or prior build left it
        // enabled, so nothing can wall/tint the sector.
        var e = _worldEnv.Environment;
        if (e != null)
        {
            e.VolumetricFogEnabled = false;
            _defaultAmbientEnergy = e.AmbientLightEnergy; // restore point for a sector with no ambient override
            _defaultGlowIntensity = e.GlowIntensity;
            ContactShading.Follow(this, e);
        }

        if (_dust.Available && _worldEnv.Compositor is null)
        {
            var effect = new DustEffect(_dust);
            if (effect.Works)
            {
                _dustEffect = effect;
                _worldEnv.Compositor = new Compositor { CompositorEffects = [effect] };
            }
        }

        _godRayMat = new ShaderMaterial { Shader = new Shader { Code = GodRayShaderCode } };
        _godRayMat.SetShaderParameter("intensity", 0.9f);
        var rayRect = new ColorRect { Material = _godRayMat, Color = Colors.White };
        rayRect.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        rayRect.MouseFilter = Control.MouseFilterEnum.Ignore;
        _godRayLayer = new CanvasLayer
        {
            Name = "GodRays",
            Layer = -1,
            Visible = false,
        };
        _godRayLayer.AddChild(rayRect);
        AddChild(_godRayLayer);
    }

    // Whether Apply would do nothing. Re-apply when the sector changes OR when a previous same-sector call had NO
    // env and now one arrived. The fog-gated pre-team Welcome can call us with a null env for the home sector
    // before the real sector+env lands; a plain sector-id no-op would then permanently skip the env.
    public bool Shows(uint sector, SectorEnv? env) => _currentSector == (int)sector && (_appliedEnv || env == null);

    // Apply (or restore) the environment for `sector`. Env is static per sector, so this is a no-op
    // until the player actually moves to (or overviews) a different sector.
    public void Apply(
        uint sector,
        SectorEnv? env,
        System.Collections.Generic.IReadOnlyList<(Node3D Node, Vector3[] LocalVerts)>? occluders = null
    )
    {
        if (Shows(sector, env))
            return;
        _currentSector = (int)sector;
        _appliedEnv = env != null;
        _occluders = occluders ?? System.Array.Empty<(Node3D, Vector3[])>();

        ulong t0 = Time.GetTicksUsec();
        ApplySun(env);
        ulong t1 = Time.GetTicksUsec();
        ShowDust(sector, env);
        ulong t2 = Time.GetTicksUsec();
        DrawShadows();
        ulong t3 = Time.GetTicksUsec();
        ApplyGodRays(env);
        ulong t4 = Time.GetTicksUsec();
        if (t4 - t0 > 2000)
            Log.Print(
                $"[perf] SectorEnvironment.Apply {sector}: sun {(t1 - t0) / 1000.0:0.0}ms dust {(t2 - t1) / 1000.0:0.0}ms "
                    + $"shadows {(t3 - t2) / 1000.0:0.0}ms rays {(t4 - t3) / 1000.0:0.0}ms"
            );
    }

    // As the camera moves, other rocks come near enough to cast a shadow worth drawing.
    public void UpdateOccluders(System.Collections.Generic.IReadOnlyList<(Node3D Node, Vector3[] LocalVerts)> occluders)
    {
        _occluders = occluders;
        DrawShadows();
    }

    // Forget everything on a world teardown (WorldRenderer.Reset): the sectors stream in again, and the
    // rocks that cast shadows are about to be freed.
    public void Invalidate()
    {
        _currentSector = -1;
        _appliedEnv = false;
        _occluders = System.Array.Empty<(Node3D, Vector3[])>();
        HideDust();
        _dust.Clear();
    }

    public override void _ExitTree()
    {
        HideDust();
        _worldEnv.Compositor = null;
        _dustEffect?.Release();
        _dustEffect = null;
        _dust.Free();
    }

    private void ApplyGodRays(SectorEnv? env)
    {
        _godRaysStrength = env is { HasSun: true } ? env.GodRays : 0f;
        _godRaysOn = _godRaysStrength > 0.01f;
        _godRayLayer.Visible = _godRaysOn;
        if (_godRaysOn)
        {
            var c = _light.LightColor;
            _godRayMat.SetShaderParameter("ray_color", new Vector3(c.R, c.G, c.B));
            _godRayMat.SetShaderParameter(PresentParam, 0f);
        }
    }

    // Keep the god-ray shaft anchored on the sun's on-screen position and fade it out as the sun leaves
    // the view (behind camera → off). Only runs while god rays are enabled for the current sector.
    public override void _Process(double delta)
    {
        _dust.Tick();
        if (_dustEffect != null)
            _dustEffect.CoverCopy = AlephView.AnyOnScreen;
        _shadowAge += (float)delta;
        if (_shadowAge >= ShadowSeconds)
            DrawShadows();
        if (_shadowMap.TakeFinished() && _dustEffect != null && _dustShown != null)
        {
            _dustEffect.SetShadows(_shadowMap);
            if (!_shadowsShown)
                _dust.UpdateLook(_dustShown, _shadowMap);
            _shadowsShown = true;
        }

        if (!_godRaysOn)
            return;
        var vp = GetViewport();
        var cam = vp.GetCamera3D();
        if (cam == null)
        {
            _godRayMat.SetShaderParameter(PresentParam, 0f);
            return;
        }

        Vector3 toSun = _light.GlobalTransform.Basis.Z.Normalized();
        float facing = (-cam.GlobalTransform.Basis.Z).Dot(toSun); // 1 = looking straight at the sun
        if (facing <= 0.02f)
        {
            _godRayMat.SetShaderParameter(PresentParam, 0f);
            return;
        }

        Vector2 screen = cam.UnprojectPosition(cam.GlobalPosition + toSun * 4000f);
        Vector2 size = vp.GetVisibleRect().Size;
        _godRayMat.SetShaderParameter(SunPosParam, size.X > 0f ? screen / size : new Vector2(0.5f, 0.5f));
        // Aspect corrects the sun-proximity mask to a true circle in screen space (UVs are 0..1 on both
        // axes, so a raw UV distance is stretched); the mask restricts the ray SOURCE to the sun disc/halo
        // so bright engine glow elsewhere on screen doesn't seed its own shafts.
        _godRayMat.SetShaderParameter(AspectParam, size.Y > 0f ? size.X / size.Y : 1.777f);
        _godRayMat.SetShaderParameter(
            PresentParam,
            Mathf.Clamp(facing, 0f, 1f) * _godRaysStrength * (_sun?.PlanetsClear ?? 1f)
        );
    }

    private void ApplySun(SectorEnv? env)
    {
        if (env is { HasSun: true })
        {
            var dir = new Vector3(env.SunDirX, env.SunDirY, env.SunDirZ);
            if (dir.LengthSquared() > 1e-6f)
            {
                dir = dir.Normalized();
                // A DirectionalLight3D emits along local -Z; Sun.cs reads +Z (basis.Z) as the sky
                // direction. Orient so +Z points AT the sun (dir). Guard the near-vertical up-vector.
                var up = Mathf.Abs(dir.Dot(Vector3.Up)) > 0.95f ? Vector3.Forward : Vector3.Up;
                _light.LookAt(_light.GlobalPosition - dir, up);
            }
            _light.LightColor = env.HasSunColor
                ? new Color(env.SunColorR, env.SunColorG, env.SunColorB)
                : _defaultLightColor;
            _light.LightEnergy = env.SunEnergy >= 0f ? env.SunEnergy : _defaultLightEnergy;
            _light.LightSpecular = env.SunSpecular >= 0f ? env.SunSpecular : _defaultLightSpecular;
            ApplyAmbient(env.SunAmbient >= 0f ? env.SunAmbient : _defaultAmbientEnergy);
            ApplyBloom(env.Bloom);
            _sun?.SetDiscSize(env.SunSize >= 0f ? env.SunSize : Sun.DefaultSize);
        }
        else
        {
            _light.Transform = _defaultLightXform;
            _light.LightColor = _defaultLightColor;
            _light.LightEnergy = _defaultLightEnergy;
            _light.LightSpecular = _defaultLightSpecular;
            ApplyAmbient(_defaultAmbientEnergy);
            ApplyBloom(1f);
            _sun?.SetDiscSize(Sun.DefaultSize);
        }

        _sun?.SetPlanets(env?.Planets ?? []);
        // Keep the visible disc and its glare aligned with the light, and re-aim the sky shader, which fades
        // the stars most near the sun and leaves its haze in reflections, at the same spot.
        _sun?.RefreshFromLight();
        _starscape?.RefreshSun();
    }

    // Set the sector's ambient (fill) light energy on the WorldEnvironment — the flat base illumination
    // every surface gets regardless of the directional sun, so a sector can read brighter/darker overall. The
    // sector's planets add to it where the map wants that.
    private void ApplyAmbient(float energy)
    {
        var e = _worldEnv.Environment;
        if (e != null)
            e.AmbientLightEnergy = energy + (_starscape?.PlanetAmbient ?? 0f);
    }

    // Scale the sector's bloom relative to the authored Main.tscn glow intensity (1 = unchanged).
    private void ApplyBloom(float scale)
    {
        var e = _worldEnv.Environment;
        if (e != null)
            e.GlowIntensity = _defaultGlowIntensity * scale;
    }

    // ---- Dust ------------------------------------------------------------------------------------

    // A sector row arrived: bake its dust in the background, so that a gate only has to switch to it.
    public void PrewarmDust(uint sector, SectorEnv? env)
    {
        if (_dustEffect != null)
            _dust.Want(sector, env);
    }

    private void ShowDust(uint sector, SectorEnv? env)
    {
        if (_dustEffect is null)
            return;
        _dustShown = _dust.Show(sector, env);
        if (_dustShown is not { } dust)
        {
            HideDust();
            return;
        }
        if (CastsSectorShadows)
            _shadowMap.Aim(dust.ToSun, dust.BoxMin, dust.BoxSize);
        _dust.UpdateLook(dust, null); // no shadows until this sector's first map is drawn
        _shadowsShown = false;
        _dustEffect.Sector = dust;
        _dustEffect.Enabled = true;
        _sun?.SetDust(dust);
        AlephView.SetDust(dust);
        AlephWake.SetDust(dust);
        BuildSphere.SetDust(dust);
        _motes?.SetDust(dust);
    }

    private void HideDust()
    {
        _dustShown = null;
        if (_dustEffect != null)
            (_dustEffect.Enabled, _dustEffect.Sector) = (false, null);
        _sun?.SetDust(null);
        AlephView.SetDust(null);
        AlephWake.SetDust(null);
        BuildSphere.SetDust(null);
        _motes?.SetDust(null);
    }

    private void DrawShadows()
    {
        _shadowAge = 0f;
        if (CastsSectorShadows)
            _shadowMap.Draw(_occluders);
    }

    // Screen-space crepuscular ""god rays"": march from each pixel toward the sun's screen position,
    // accumulating only the BRIGHT pixels along the way (the sun disc + sunlit dust) with distance decay,
    // and add the result. Dark geometry contributes nothing, so it never flat-tints the scene.
    //
    // The ray SOURCE is masked to a disc/halo around the sun (sun_pos + sun_mask_*): a sampled bright pixel
    // only seeds shafts if it sits near the sun on screen, so engine glow (or any other bright emitter)
    // elsewhere in the frame no longer casts its own crepuscular shafts — only the sun does.
    private const string GodRayShaderCode =
        @"
shader_type canvas_item;

uniform sampler2D screen_tex : hint_screen_texture, filter_linear;
uniform vec2 sun_pos = vec2(0.5, 0.5);
uniform float intensity = 0.9;
uniform vec3 ray_color : source_color = vec3(1.0, 0.9, 0.7);
uniform float present = 0.0;
uniform float aspect = 1.777;      // viewport w/h, so the sun mask is a true circle in screen space
uniform float sun_mask_core = 0.16; // UV radius (screen-height units) of full-strength ray source
uniform float sun_mask_edge = 0.42; // UV radius at which the sun's ray source has faded to nothing

const int SAMPLES = 48;
const float DENSITY = 0.9;
const float DECAY = 0.96;

void fragment() {
	vec2 uv = SCREEN_UV;
	vec3 base = texture(screen_tex, uv).rgb;
	vec3 rays = vec3(0.0);
	if (present > 0.001) {
		vec2 delta = (uv - sun_pos) * (DENSITY / float(SAMPLES));
		// Samples outside the mask around the sun add nothing: begin where the walk enters it.
		float away = length((uv - sun_pos) * vec2(aspect, 1.0));
		int first = max(0, int(floor((1.0 - sun_mask_edge / max(away, 0.001)) / DENSITY * float(SAMPLES))) - 1);
		vec2 s = uv - delta * float(first);
		float illum = pow(DECAY, float(first));
		for (int i = first; i < SAMPLES; i++) {
			s -= delta;
			vec3 smp = texture(screen_tex, s).rgb;
			float lum = max(smp.r, max(smp.g, smp.b));
			// Distance from THIS sample to the sun on screen (aspect-corrected → circular). Only bright
			// pixels within the sun's disc/halo seed shafts; a bright engine plume off to the side is masked.
			vec2 d = (s - sun_pos) * vec2(aspect, 1.0);
			float sun_mask = 1.0 - smoothstep(sun_mask_core, sun_mask_edge, length(d));
			rays += smp * smoothstep(0.55, 1.1, lum) * illum * sun_mask; // bright AND near the sun shafts
			illum *= DECAY;
		}
		rays = rays / float(SAMPLES) * intensity * present;
	}
	COLOR = vec4(base + rays * ray_color, 1.0);
}
";
}
