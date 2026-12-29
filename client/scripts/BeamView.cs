using Godot;
using StellarAllegiance.Shared;

// One beam shot: a straight line of light from the gun to whatever it hit. It is there in full at once, stays
// exactly where it was fired and fades out over the look's after-image, then frees itself.
public partial class BeamView : MeshInstance3D
{
    private static readonly StringName AgeParam = "age";

    private static readonly Shader BeamShader = new() { Code = Code };
    private static readonly ShaderMaterial Mat = new() { Shader = BeamShader };
    private static readonly ArrayMesh Strip = BuildStrip();

    private float _lifeSec;
    private float _age = -1f; // below 0 until it has been drawn once, so a slow frame can't swallow it

    internal static void WarmShaders() => _ = BeamShader;

    // Past the gun's full range it dissipates as its damage drops (WeaponRules.BeamPower), to nothing at the end.
    public static BeamView New(Vector3 from, Vector3 dir, float length, WeaponDef weapon)
    {
        var look = weapon.Look;
        var beam = new BeamView
        {
            Name = "Beam",
            Mesh = Strip,
            MaterialOverride = Mat,
            CastShadow = ShadowCastingSetting.Off,
            ExtraCullMargin = look.Radius * look.Halo + 4f, // the shader gives the strip its width
            Transform = new Transform3D(ModelGeom.BasisFacingZ(dir) * Basis.FromScale(new Vector3(1f, 1f, length)), from),
            _lifeSec = Mathf.Max(look.AfterImage, 0.03f),
        };
        beam.SetInstanceShaderParameter("tint", BoltModels.ColorOf(look.Color));
        beam.SetInstanceShaderParameter("core_tint", BoltModels.ColorOf(look.CoreColor));
        beam.SetInstanceShaderParameter("glow", look.Glow);
        beam.SetInstanceShaderParameter("radius", look.Radius);
        beam.SetInstanceShaderParameter("halo", look.Halo);
        beam.SetInstanceShaderParameter("full_range", weapon.BeamFullRange);
        beam.SetInstanceShaderParameter("range", weapon.BeamRange);
        return beam;
    }

    public override void _Process(double delta)
    {
        _age = _age < 0f ? 0f : _age + (float)delta / _lifeSec;
        if (_age >= 1f)
            QueueFree();
        else
            SetInstanceShaderParameter(AgeParam, _age);
    }

    // A strip from z = 0 to 1; UV is (along, side).
    private static ArrayMesh BuildStrip()
    {
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = new Vector3[]
        {
            new(0f, 0f, 0f),
            new(0f, 0f, 1f),
            new(0f, 0f, 0f),
            new(0f, 0f, 1f),
        };
        arrays[(int)Mesh.ArrayType.TexUV] = new Vector2[] { new(0f, -1f), new(1f, -1f), new(0f, 1f), new(1f, 1f) };
        arrays[(int)Mesh.ArrayType.Index] = new[] { 0, 2, 1, 1, 2, 3 };
        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }

    private const string Code = """
        shader_type spatial;
        render_mode unshaded, blend_add, cull_disabled, depth_draw_never, shadows_disabled, skip_vertex_transform;

        instance uniform vec4 tint : source_color = vec4(1.0);
        instance uniform vec4 core_tint : source_color = vec4(1.0);
        instance uniform float glow = 1.0;
        instance uniform float radius = 0.3;
        instance uniform float halo = 4.0;
        instance uniform float full_range = 1.0;
        instance uniform float range = 1.0;
        instance uniform float age = 0.0; // 0..1 over the after-image

        const float MIN_PIXELS = 1.5; // half of the thinnest it is drawn, however far away

        varying float dim;
        varying float len; // of the beam, in glow radii
        varying float far; // units from the gun

        void vertex() {
            vec3 at = (MODELVIEW_MATRIX * vec4(VERTEX, 1.0)).xyz;
            vec3 along = normalize((MODELVIEW_MATRIX * vec4(0.0, 0.0, 1.0, 0.0)).xyz);
            vec3 side = cross(along, at); // the same direction all along the line, so the strip stays flat
            side /= max(length(side), 0.0001);
            float need = MIN_PIXELS * 2.0 * max(-at.z, 0.01) / (abs(PROJECTION_MATRIX[1][1]) * VIEWPORT_SIZE.y);
            float size = max(radius * halo, need);
            dim = sqrt(radius * halo / size);
            len = length(MODEL_MATRIX[2].xyz) / size;
            far = UV.x * length(MODEL_MATRIX[2].xyz);
            VERTEX = at + side * UV.y * size;
            NORMAL = vec3(0.0, 0.0, 1.0);
        }

        void fragment() {
            float left = 1.0 - age;
            float power = clamp((range - far) / max(range - full_range, 0.001), 0.0, 1.0);
            float off = abs(UV.y);
            // The hot middle narrows and goes first; the glow lingers as the after-image.
            // Never thinner than a pixel, or it would break up into dashes: take off light instead.
            float thin = max(left * mix(0.6, 1.0, power), 0.05);
            float wide = max(thin, fwidth(UV.y) * halo * 1.5);
            float core = (1.0 - smoothstep(0.3, 1.0, off * halo / wide)) * thin / wide;
            float body = pow(max(0.0, 1.0 - off), 3.0);
            vec3 light = core_tint.rgb * core * 1.8 * left * left * power + tint.rgb * body * 0.8 * pow(left, 1.6);
            light *= power;
            // Round off the glow at both ends, or it would be cut off square.
            float end = min(UV.x, 1.0 - UV.x) * len;
            light *= smoothstep(0.0, 1.0, end + (1.0 - off) * 0.6);
            light *= mix(0.05, 1.0, smoothstep(1.0, 8.0, -VERTEX.z)); // don't blind a shooter sitting at the gun
            ALBEDO = light * glow * dim;
        }
        """;
}
