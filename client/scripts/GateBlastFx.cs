using Godot;

// A gate with a resonator in it (GateBlastMessage), drawn at each of its mouths: a glow that throbs faster and faster
// until the blast. AlephRenderer parents it to the gate, so it shows and hides with it.
public partial class GateCharge : Node3D
{
    private const float Fuse = 15f; // seconds over which it builds up
    private const float Size = 34f; // glow radius when it goes off, u

    // Counted down here between the server's once-a-second updates.
    public float SecondsLeft;

    private MeshInstance3D _glow = null!;
    private OmniLight3D _light = null!;
    private float _beat;

    public override void _Ready()
    {
        _glow = GateGlow.Sphere(1f);
        _light = new OmniLight3D
        {
            LightColor = GateGlow.Tint,
            OmniRange = 220f,
            ShadowEnabled = false,
        };
        AddChild(_glow);
        AddChild(_light);
    }

    public override void _Process(double delta)
    {
        SecondsLeft -= (float)delta;
        if (SecondsLeft < -3f)
        {
            QueueFree(); // the blast never came: the match ended first
            return;
        }
        float built = 1f - Mathf.Clamp(SecondsLeft / Fuse, 0f, 1f);
        _beat += (float)delta * Mathf.Lerp(1f, 7f, built * built);
        float pulse = 0.5f + 0.5f * Mathf.Sin(_beat * Mathf.Tau);
        _glow.Scale = Vector3.One * Size * (0.35f + 0.65f * built) * (0.85f + 0.15f * pulse);
        GateGlow.SetPower(_glow, (0.4f + 1.6f * built) * (0.35f + 0.65f * pulse));
        _light.LightEnergy = (1f + 9f * built) * pulse;
    }
}

// The blast itself: a shell of light that sweeps out to the edge of the blast radius and is gone.
public partial class GateShock : Node3D
{
    private const float Life = 1.8f;

    private float _radius;
    private float _age;
    private MeshInstance3D _shell = null!;

    public static GateShock Create(float radius) => new() { Name = "GateShock", _radius = radius };

    public override void _Ready()
    {
        _shell = GateGlow.Sphere(1f);
        AddChild(_shell);
        _Process(0);
    }

    public override void _Process(double delta)
    {
        _age += (float)delta;
        float t = _age / Life;
        if (t >= 1f)
        {
            QueueFree();
            return;
        }
        float left = 1f - t;
        _shell.Scale = Vector3.One * Mathf.Max(1f, _radius * (1f - left * left));
        GateGlow.SetPower(_shell, 2.2f * left * left);
    }
}

// The shared look: a sphere of light, bright where it is seen edge on.
public static class GateGlow
{
    public static readonly Color Tint = new(0.6f, 0.8f, 1f);
    private static readonly StringName PowerParam = "power";
    private static readonly StringName TintParam = "tint";

    private static readonly SphereMesh Mesh = new()
    {
        Radius = 1f,
        Height = 2f,
        RadialSegments = 48,
        Rings = 24,
        Material = Glow(),
    };

    public static MeshInstance3D Sphere(float radius) =>
        new()
        {
            Mesh = Mesh,
            Scale = Vector3.One * radius,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };

    public static void SetPower(MeshInstance3D sphere, float power) => sphere.SetInstanceShaderParameter(PowerParam, power);

    private static ShaderMaterial Glow()
    {
        var material = new ShaderMaterial
        {
            Shader = new Shader
            {
                Code = """
                    shader_type spatial;
                    render_mode unshaded, blend_add, cull_disabled, depth_draw_never, shadows_disabled, fog_disabled;

                    uniform vec3 tint;
                    instance uniform float power = 1.0;

                    void fragment() {
                        float edge = 1.0 - abs(dot(normalize(NORMAL), normalize(VIEW)));
                        ALBEDO = tint * power * (0.06 + 0.94 * edge * edge * edge);
                    }
                    """,
            },
        };
        material.SetShaderParameter(TintParam, new Vector3(Tint.R, Tint.G, Tint.B));
        return material;
    }
}
