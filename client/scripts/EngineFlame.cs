using System.Collections.Generic;
using Godot;

// The flames of one ship's engines (EngineGlow): at every nozzle an outer and an inner cone and a hot core, all in
// one mesh that ships of a kind share, drawn with one material that all ships share. What differs from ship to
// ship goes in as two instance parameters, and the shader works out the rest. (A mesh and a material of its own for
// every cone cost more than half as much as drawing the hulls.)
public partial class EngineFlame : MeshInstance3D
{
    private static readonly StringName DriveParam = "drive";
    private static readonly StringName TintParam = "tint";

    private const float OuterCone = 0f;
    private const float InnerCone = 1f;
    private const float Core = 2f;

    private static ShaderMaterial? _look;
    private static readonly Dictionary<string, ArrayMesh> _meshes = [];

    // A cylinder and a quad of size 1, read once at startup: the engine reads them back from the GPU, which would hold
    // up the frame in which the first ship of a kind appears.
    private static Shape _cone;
    private static Shape _quad;

    private readonly record struct Shape(Vector3[] Points, Vector2[] Uvs, int[] Index)
    {
        public static Shape Of(PrimitiveMesh mesh)
        {
            var arrays = mesh.GetMeshArrays();
            return new Shape(
                arrays[(int)Mesh.ArrayType.Vertex].AsVector3Array(),
                arrays[(int)Mesh.ArrayType.TexUV].AsVector2Array(),
                arrays[(int)Mesh.ArrayType.Index].AsInt32Array()
            );
        }
    }

    internal static ShaderMaterial WarmShaders()
    {
        if (_look != null)
            return _look;
        _look = new ShaderMaterial { Shader = new Shader { Code = Code } };
        _look.SetShaderParameter("dot", VfxTextures.RadialDot());
        _cone = Shape.Of(
            new CylinderMesh
            {
                TopRadius = 1f,
                BottomRadius = 1f,
                Height = 1f,
                RadialSegments = 12,
            }
        );
        _quad = Shape.Of(new QuadMesh { Size = Vector2.One });
        return _look;
    }

    // `radius` and `length` are those of a nozzle of scale 1.
    public static EngineFlame Create(Vector3[] nozzles, float[] scales, float radius, float length, Color tint)
    {
        var flame = new EngineFlame
        {
            Mesh = MeshFor(nozzles, scales, radius, length),
            MaterialOverride = WarmShaders(),
            CastShadow = ShadowCastingSetting.Off,
        };
        flame._tint = tint;
        flame.Fade();
        return flame;
    }

    private Color _tint;
    private float _transparency;

    // Godot does not apply Transparency (a cloak, or a ship fading in or out) to a shader of our own.
    private void Fade()
    {
        _transparency = Transparency;
        SetInstanceShaderParameter(TintParam, new Vector4(_tint.R, _tint.G, _tint.B, 1f - _transparency));
    }

    // `glow` is how much of the flame is lit; `flicker` a clock of its own for every ship.
    public void Burn(float throttle, float boost, float glow, float flicker)
    {
        SetInstanceShaderParameter(DriveParam, new Vector4(throttle, boost, glow, flicker));
        if (Transparency != _transparency)
            Fade();
    }

    private static ArrayMesh MeshFor(Vector3[] nozzles, float[] scales, float radius, float length)
    {
        string key = $"{radius} {length} {string.Join(' ', nozzles)} {string.Join(' ', scales)}";
        if (_meshes.TryGetValue(key, out var made))
            return made;

        var points = new List<Vector3>();
        var uvs = new List<Vector2>();
        var custom = new List<float>(); // the nozzle, and which part this is
        var index = new List<int>();
        var backward = new Basis(Vector3.Right, -Mathf.Pi / 2f); // the cones' wide end sits on the nozzle
        var box = new Aabb();
        for (int i = 0; i < nozzles.Length; i++)
        {
            float r = radius * scales[i],
                l = length * scales[i];
            Cone(nozzles[i], OuterCone, r * 0.22f, r, l);
            Cone(nozzles[i], InnerCone, r * 0.1f, r * 0.55f, l * 0.55f);
            Add(_quad, p => p * r * 2.2f, nozzles[i], Core);
            // The shader stretches the cones to 1.7 times their length at most.
            var here = new Aabb(
                nozzles[i] - new Vector3(r, r, l * 1.7f) * 1.2f,
                new Vector3(r * 2f, r * 2f, l * 1.7f + r) * 1.2f
            );
            box = i == 0 ? here : box.Merge(here);
        }

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = points.ToArray();
        arrays[(int)Mesh.ArrayType.TexUV] = uvs.ToArray();
        arrays[(int)Mesh.ArrayType.Custom0] = custom.ToArray();
        arrays[(int)Mesh.ArrayType.Index] = index.ToArray();
        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(
            Mesh.PrimitiveType.Triangles,
            arrays,
            flags: (Mesh.ArrayFormat)((long)Mesh.ArrayCustomFormat.RgbaFloat << (int)Mesh.ArrayFormat.FormatCustom0Shift)
        );
        mesh.CustomAabb = box;
        return _meshes[key] = mesh;

        // Its tail is cut off, not a point.
        void Cone(Vector3 nozzle, float part, float tail, float mouth, float long_) =>
            Add(
                _cone,
                p =>
                {
                    float wide = Mathf.Lerp(mouth, tail, p.Y + 0.5f);
                    return backward * new Vector3(p.X * wide, p.Y * long_, p.Z * wide) + new Vector3(0f, 0f, -long_ * 0.5f);
                },
                nozzle,
                part
            );

        void Add(in Shape shape, System.Func<Vector3, Vector3> place, Vector3 nozzle, float part)
        {
            int first = points.Count;
            foreach (var p in shape.Points)
            {
                points.Add(place(p));
                custom.AddRange([nozzle.X, nozzle.Y, nozzle.Z, part]);
            }
            uvs.AddRange(shape.Uvs);
            foreach (int i in shape.Index)
                index.Add(first + i);
        }
    }

    private const string Code = """
        shader_type spatial;
        render_mode unshaded, blend_add, cull_disabled, shadows_disabled, skip_vertex_transform;

        uniform sampler2D dot : source_color, filter_linear_mipmap;
        instance uniform vec4 drive = vec4(0.0); // throttle, boost, how much of the glow is lit, the flicker's clock
        instance uniform vec4 tint = vec4(1.0); // sRGB, and how much of the ship is shown

        varying flat float part; // 0 the outer cone, 1 the inner one, 2 the core
        varying flat vec4 color;
        varying flat vec3 light;
        varying flat float shown;

        vec3 to_linear(vec3 c) {
            return mix(pow((c + 0.055) / 1.055, vec3(2.4)), c / 12.92, lessThan(c, vec3(0.04045)));
        }

        void vertex() {
            float throttle = drive.x;
            float boost = drive.y;
            float glow = drive.z;
            float t = drive.w;
            part = CUSTOM0.w;
            shown = tint.a;

            // A small flicker keeps the flame alive, deeper at low power. The turbulence breathes the cones' length and
            // width; they move out of step with each other, which is what looks like a jet instead of a rigid cone.
            float flick = 1.0 + (0.04 + 0.03 * (1.0 - throttle)) * sin(t);
            float wild = 0.08 + 0.2 * throttle;
            float outer = 0.6 * sin(t * 1.7) + 0.4 * sin(t * 3.1 + 1.3);
            float inner = 0.6 * sin(t * 2.3 + 2.1) + 0.4 * sin(t * 3.9);
            float width = mix(0.7, 1.0, throttle) * (1.0 + wild * 0.4 * sin(t * 2.5 + 0.7));
            // Short at first; only the afterburner really stretches it.
            float len = mix(0.3, 0.7, throttle) + boost * 0.55;

            vec3 plume = mix(tint.rgb, vec3(0.85, 0.92, 1.0), boost); // toward the afterburner's blue-white
            vec3 at = CUSTOM0.xyz;
            vec3 corner = VERTEX;
            if (part < 0.5) {
                at += VERTEX * vec3(width, width, len * (1.0 + wild * outer));
                color = vec4(to_linear(plume), mix(0.15, 0.45, throttle) * glow);
                light = to_linear(plume) * (1.4 + 4.6 * throttle + 2.5 * boost) * flick * glow;
            } else if (part < 1.5) {
                at += VERTEX * vec3(width * 0.9, width * 0.9, len * 0.8 * (1.0 + wild * 1.4 * inner));
                vec3 hot = to_linear(mix(plume, vec3(1.0), 0.5));
                color = vec4(hot, mix(0.25, 0.6, throttle) * glow);
                light = hot * (2.0 + 6.0 * throttle + 4.0 * boost) * flick * glow;
            } else {
                color = vec4(1.0, 1.0, 1.0, glow);
                light = (to_linear(mix(vec3(1.0), plume, 0.4 * (1.0 - boost))) + 1.0) * (1.0 + 5.0 * throttle + 3.0 * boost) * flick * glow;
            }
            VERTEX = (MODELVIEW_MATRIX * vec4(at, 1.0)).xyz;
            if (part > 1.5) // the core faces the camera
                VERTEX += corner * length(MODEL_MATRIX[0].xyz);
            NORMAL = vec3(0.0, 0.0, 1.0);
        }

        void fragment() {
            ALBEDO = color.rgb;
            EMISSION = light;
            ALPHA = color.a * shown;
            if (part > 1.5)
                ALPHA *= texture(dot, UV).a;
        }
        """;
}
