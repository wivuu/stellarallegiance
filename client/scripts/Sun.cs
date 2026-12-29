using Godot;

// The visible sun: a small, very bright disc parked in the sky where the DirectionalLight3D shines from.
// It follows the ACTIVE camera's position (chase or the F3 overview) at a fixed distance, so it holds its
// place in the sky like a body at infinity. The light it scatters inside the lens is SunGlare's job, and
// the stars fading while it is in view is the sky shader's (the `sun_dazzle` global). Colour and direction
// come from the light, so a sector's streamed sun and the disc always agree.
public partial class Sun : MeshInstance3D
{
    private static readonly StringName EnergyParam = "energy";

    // Beyond any sector geometry but inside the camera's far plane.
    public const float Distance = 4500f;

    // `sun.size` when a map leaves it out. The authored size spans the disc AND the glow that hugs it;
    // the disc itself is DiscFraction of that.
    public const float DefaultSize = 900f;
    private const float DiscFraction = 0.1f;

    // World-space unit vector toward the sun. Zero until _Ready.
    public static Vector3 SkyDirection { get; private set; }

    // How far the disc sits above white. High enough to clip to a white-hot core and feed the bloom.
    private const float DiscEnergy = 16f;

    private DirectionalLight3D _light = null!;
    private readonly ShaderMaterial _mat = new() { Shader = new Shader { Code = DiscShader } };
    private readonly QuadMesh _quad = new();
    private SunGlare _glare = null!;

    public override void _Ready()
    {
        _light = GetNode<DirectionalLight3D>("../DirectionalLight3D");
        Mesh = _quad;
        MaterialOverride = _mat;
        CastShadow = ShadowCastingSetting.Off;
        _glare = new SunGlare { Name = "Glare" };
        AddChild(_glare);
        _glare.Init(GetNodeOrNull<WorldRenderer>("../WorldRenderer"));
        SetDiscSize(DefaultSize);
        RefreshFromLight();
    }

    // The streamed per-sector `sun.size`, in world units at Distance.
    public void SetDiscSize(float size)
    {
        if (size <= 0f)
            return;
        float disc = size * DiscFraction;
        _quad.Size = new Vector2(disc, disc);
        _glare.DiscRadius = disc * 0.5f / Distance;
    }

    // The dust between the camera and the sky, null for none.
    public void SetDust(DustVolumes.Sector? dust)
    {
        _glare.SetDust(dust);
        if (dust != null)
            dust.FeedTo(_mat);
        else
            _mat.SetShaderParameter("dust_extinction", 0f);
    }

    // Re-read direction, colour and strength after SectorEnvironment turned the light for a sector.
    public void RefreshFromLight()
    {
        SkyDirection = _light.GlobalTransform.Basis.Z.Normalized(); // the light shines along -Z
        var tint = TintFor(_light.LightColor);
        _mat.SetShaderParameter("tint", tint);
        _glare.SetLight(tint, _light.LightEnergy);
    }

    // The light's hue at full brightness, deepened so that it survives being blown out by the glare.
    private static Color TintFor(Color light)
    {
        float peak = Mathf.Max(1e-4f, Mathf.Max(light.R, Mathf.Max(light.G, light.B)));
        return new Color(Mathf.Pow(light.R / peak, 2f), Mathf.Pow(light.G / peak, 2f), Mathf.Pow(light.B / peak, 2f));
    }

    // The haze the sun leaves in what hulls reflect (Starscape's sun_glow_color): the same hue, softened.
    public static Color EmissionColorFor(Color light) => Colors.White.Lerp(TintFor(light), 0.6f);

    public override void _Process(double delta)
    {
        if (GetViewport().GetCamera3D() is not { } cam)
            return;
        GlobalPosition = cam.GlobalPosition + SkyDirection * Distance;
        _glare.Track(cam, (float)delta);
        // A gate's wall lets a twentieth through, and a twentieth of the disc is still white.
        _mat.SetShaderParameter(EnergyParam, DiscEnergy * _glare.GatesClear);
    }

    // Limb darkening: a real star is dimmer and redder toward its edge.
    private const string DiscShader =
        """
            shader_type spatial;
            render_mode unshaded, blend_add, depth_draw_never, cull_disabled, shadows_disabled, fog_disabled;

            """
        + DustShaders.Extinction
        + """

            varying flat float v_clear;
            uniform vec3 tint : source_color = vec3(1.0, 0.9, 0.7);
            uniform float energy = 16.0;
            void vertex() {
            	MODELVIEW_MATRIX = VIEW_MATRIX * mat4(INV_VIEW_MATRIX[0], INV_VIEW_MATRIX[1], INV_VIEW_MATRIX[2], MODEL_MATRIX[3]);
            	v_clear = through_dust(CAMERA_POSITION_WORLD, normalize(MODEL_MATRIX[3].xyz - CAMERA_POSITION_WORLD));
            }
            void fragment() {
            	float r = length(UV * 2.0 - 1.0);
            	float edge = 1.0 - smoothstep(1.0 - 2.0 * fwidth(r), 1.0, r);
            	float mu = sqrt(max(1.0 - r * r, 0.0));
            	ALBEDO = mix(tint, vec3(1.0), 0.35 + 0.5 * mu) * (0.35 + 0.65 * mu) * energy * edge * v_clear;
            }
            """;
}
