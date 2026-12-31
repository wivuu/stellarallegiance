using Godot;

// A shot striking bare hull: a brief flash and a few sparks thrown off the surface. The glowing spot it leaves
// belongs to HullDamage. It is a child of the ship, so it stays on a moving hull, and frees itself.
public partial class HullHit : MeshInstance3D
{
    private static readonly StringName SeedParam = "seed";
    private static readonly StringName FlashParam = "flash";

    private static readonly StringName AgeParam = "age";

    private const float LifeSec = 0.35f;
    private const int SparkCount = 6;

    private static readonly Shader HitShader = new() { Code = Code };
    private static readonly ShaderMaterial Mat = new() { Shader = HitShader };
    private static readonly ArrayMesh Quads = BuildQuads();

    private float _age = -1f; // below 0 until it has been drawn once, so a slow frame can't swallow it

    internal static void WarmShaders() => _ = HitShader;

    // `at` and `outward` (the way the sparks fly) are in the ship's own space. `size` is the flash's radius in
    // units and `flash` its strength; 0 = sparks alone.
    public static void Spawn(Node3D ship, Vector3 at, Vector3 outward, float size, float flash = 1f)
    {
        var hit = new HullHit
        {
            Mesh = Quads,
            MaterialOverride = Mat,
            CastShadow = ShadowCastingSetting.Off,
            Transform = new Transform3D(ModelGeom.BasisFacingZ(outward.Normalized()).Scaled(Vector3.One * size), at),
        };
        hit.SetInstanceShaderParameter(SeedParam, GD.Randf());
        hit.SetInstanceShaderParameter(FlashParam, flash);
        ship.AddChild(hit);
    }

    public override void _Process(double delta)
    {
        _age = _age < 0f ? 0f : _age + (float)delta / LifeSec;
        if (_age >= 1f)
            QueueFree();
        else
            SetInstanceShaderParameter(AgeParam, _age);
    }

    // One quad per element, placed by the shader: UV2.x = 0 is the flash, the rest are sparks.
    private static ArrayMesh BuildQuads()
    {
        const int quads = SparkCount + 1;
        var points = new Vector3[quads * 4];
        var uv = new Vector2[quads * 4];
        var uv2 = new Vector2[quads * 4];
        var index = new int[quads * 6];
        for (int i = 0; i < points.Length; i++)
        {
            uv[i] = new Vector2(i % 2 * 2 - 1, i / 2 % 2 * 2 - 1);
            uv2[i] = new Vector2(i / 4, 0f);
        }
        for (int q = 0; q < quads; q++)
            new[] { 0, 2, 1, 1, 2, 3 }.CopyTo(index, q * 6);
        for (int i = 0; i < index.Length; i++)
            index[i] += i / 6 * 4;
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = points;
        arrays[(int)Mesh.ArrayType.TexUV] = uv;
        arrays[(int)Mesh.ArrayType.TexUV2] = uv2;
        arrays[(int)Mesh.ArrayType.Index] = index;
        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        mesh.CustomAabb = new Aabb(Vector3.One * -7f, Vector3.One * 14f);
        return mesh;
    }

    private const string Code = """
        shader_type spatial;
        render_mode unshaded, blend_add, cull_disabled, depth_draw_never, shadows_disabled, skip_vertex_transform;

        instance uniform float seed = 0.0;
        instance uniform float flash = 1.0;
        instance uniform float age = 0.0; // 0..1 over its life

        varying flat float spark; // 0 = the flash
        varying flat float light;
        varying flat float id_of_spark;

        float hash(float n) {
            return fract(sin(n * 12.9898 + seed * 78.233) * 43758.5453);
        }

        void vertex() {
            vec3 centre = (MODELVIEW_MATRIX * vec4(0.0, 0.0, 0.0, 1.0)).xyz;
            float size = length((MODELVIEW_MATRIX * vec4(0.0, 0.0, 1.0, 0.0)).xyz);
            float id = UV2.x;
            spark = min(id, 1.0);
            id_of_spark = id + 100.0; // some hits throw fewer than others
            if (id < 0.5) {
                // Lifted toward the camera, or the hull would cut it in half.
                vec3 lift = -normalize(centre) * min(size * 0.7, -centre.z * 0.5);
                VERTEX = centre + lift + vec3(UV, 0.0) * size * mix(0.5, 0.95, min(age * 4.0, 1.0));
                light = flash * exp(-age * 13.0) * smoothstep(2.0, 9.0, -centre.z);
            } else {
                float turn = hash(id) * 6.2831853;
                float lean = mix(0.15, 1.35, hash(id + 20.0)); // from the surface's normal, radians
                vec3 dir = vec3(cos(turn) * sin(lean), sin(turn) * sin(lean), cos(lean));
                float far = mix(0.8, 3.0, hash(id + 40.0) * hash(id + 60.0));
                float life = mix(0.45, 1.0, hash(id + 80.0));
                float t = age / life;
                // They slow down as they burn out, and their streaks shorten with them.
                float head = far * (1.0 - exp(-3.0 * t));
                float tail = far * (1.0 - exp(-3.0 * max(t - 0.16, 0.0)));
                vec3 a = (MODELVIEW_MATRIX * vec4(dir * tail, 1.0)).xyz;
                vec3 b = (MODELVIEW_MATRIX * vec4(dir * head, 1.0)).xyz;
                vec3 at = mix(a, b, UV.x * 0.5 + 0.5);
                vec3 side = cross(b - a, at);
                side /= max(length(side), 1e-5);
                // Never thinner than about a pixel, or they flicker in the distance.
                float width = clamp(size * 0.02, -at.z * 0.0009, -at.z * 0.004); // nor thick close up
                VERTEX = at + side * UV.y * width;
                light = step(t, 1.0) * (1.0 - t) * mix(0.3, 1.0, smoothstep(1.0, 8.0, -at.z));
            }
            NORMAL = vec3(0.0, 0.0, 1.0);
        }

        void fragment() {
            if (spark < 0.5) {
                float a = atan(UV.y, UV.x);
                float ragged = 0.8 + 0.12 * sin(a * 3.0 + seed * 40.0) + 0.08 * sin(a * 8.0 - seed * 90.0);
                float body = pow(max(0.0, 1.0 - length(UV) / ragged), 2.0);
                ALBEDO = mix(vec3(1.0, 0.45, 0.12), vec3(1.0, 0.92, 0.75), body) * body * 1.9 * light;
            } else {
                float along = UV.x * 0.5 + 0.5; // 1 at the head
                float body = (1.0 - UV.y * UV.y) * along * smoothstep(1.0, 0.9, along);
                ALBEDO = mix(vec3(1.0, 0.28, 0.04), vec3(1.0, 0.8, 0.45), along * light) * body * 2.8 * light * step(0.35, hash(id_of_spark));
            }
        }
        """;
}
