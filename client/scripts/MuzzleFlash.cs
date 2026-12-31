using System.Collections.Generic;
using Godot;
using StellarAllegiance.Shared;

// The burst at a gun when it fires: a ragged flare and a short jet along the shot, both plain light. It has no
// settings of its own: colors, brightness and size all come from the bolt that leaves the gun. It is a child of
// the ship, so it stays on the gun however fast the ship flies. Burnt out it stays there, hidden, for the ship's next
// shot: a big fight fires hundreds a second.
public partial class MuzzleFlash : MeshInstance3D
{
    private static readonly StringName TintParam = "tint";
    private static readonly StringName CoreTintParam = "core_tint";
    private static readonly StringName GlowParam = "glow";
    private static readonly StringName SeedParam = "seed";
    private static readonly StringName AgeParam = "age";

    private const float LifeSec = 0.08f;
    private const float SizePerBolt = 1.6f; // flare radius, in bolt radii (glow included)

    private static readonly Shader FlashShader = new() { Code = Code };
    private static readonly ShaderMaterial Mat = new() { Shader = FlashShader };
    private static readonly ArrayMesh Quads = BuildQuads();

    private static readonly Dictionary<Node, Stack<MuzzleFlash>> _spent = []; // by ship

    private float _age = -1f; // below 0 until it has been drawn once, so a slow frame can't swallow it

    internal static void WarmShaders() => _ = FlashShader;

    // `at` and `dir` are in the ship's own space.
    public static void Spawn(Node3D ship, Vector3 at, Vector3 dir, in BoltLookDef look)
    {
        // Rings have their glow around the tube, everything else around the whole body.
        float bolt =
            look.Shape == BoltShape.Rings ? look.Radius * (1f + look.Thickness * look.Halo) : look.Radius * look.Halo;
        bool again = _spent.TryGetValue(ship, out var spent) && spent.Count > 0;
        var flash = again
            ? spent!.Pop()
            : new MuzzleFlash
            {
                Mesh = Quads,
                MaterialOverride = Mat,
                CastShadow = ShadowCastingSetting.Off,
            };
        flash.Transform = new Transform3D(
            ModelGeom.BasisFacingZ(dir.Normalized()).Scaled(Vector3.One * bolt * SizePerBolt),
            at
        );
        flash.SetInstanceShaderParameter(TintParam, BoltModels.ColorOf(look.Color));
        flash.SetInstanceShaderParameter(CoreTintParam, BoltModels.ColorOf(look.CoreColor));
        flash.SetInstanceShaderParameter(GlowParam, look.Glow);
        flash.SetInstanceShaderParameter(SeedParam, GD.Randf());
        if (!again)
        {
            ship.AddChild(flash);
            return;
        }
        flash._age = -1f;
        flash.SetInstanceShaderParameter(AgeParam, 0f);
        flash.Visible = true;
        flash.SetProcess(true);
    }

    // The ship is going, or leaving the tree.
    public override void _ExitTree() => _spent.Remove(GetParent());

    public override void _Process(double delta)
    {
        _age = _age < 0f ? 0f : _age + (float)delta / LifeSec;
        if (_age >= 1f)
            Rest();
        else
            SetInstanceShaderParameter(AgeParam, _age);
    }

    private void Rest()
    {
        Visible = false;
        SetProcess(false);
        var ship = GetParent();
        if (!_spent.TryGetValue(ship, out var spent))
            _spent[ship] = spent = [];
        spent.Push(this);
    }

    // Two quads the shader places: the flare (UV2.x = 0) faces the camera, the jet (1) turns around the shot.
    private static ArrayMesh BuildQuads()
    {
        var points = new Vector3[8];
        var uv = new Vector2[8];
        var uv2 = new Vector2[8];
        for (int i = 0; i < 8; i++)
        {
            uv[i] = new Vector2(i % 2 * 2 - 1, i / 2 % 2 * 2 - 1);
            uv2[i] = new Vector2(i / 4, 0f);
            points[i] = new Vector3(uv[i].X, uv[i].Y, i / 4 * 3f); // only for culling
        }
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = points;
        arrays[(int)Mesh.ArrayType.TexUV] = uv;
        arrays[(int)Mesh.ArrayType.TexUV2] = uv2;
        arrays[(int)Mesh.ArrayType.Index] = new[] { 0, 2, 1, 1, 2, 3, 4, 6, 5, 5, 6, 7 };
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
        instance uniform float seed = 0.0;
        instance uniform float age = 0.0; // 0..1 over its life

        const float JET = 2.6; // length of the jet, in flare radii

        void vertex() {
            vec3 centre = (MODELVIEW_MATRIX * vec4(0.0, 0.0, 0.0, 1.0)).xyz;
            vec3 along = (MODELVIEW_MATRIX * vec4(0.0, 0.0, 1.0, 0.0)).xyz;
            float size = length(along);
            if (UV2.x < 0.5) {
                VERTEX = centre + vec3(UV, 0.0) * size * mix(0.7, 1.15, age);
            } else {
                vec3 side = cross(along / size, normalize(centre));
                side /= max(length(side), 0.001);
                float reach = JET * mix(0.6, 1.0, age) * (0.8 + 0.4 * seed);
                VERTEX = centre + along * (UV.x * 0.5 + 0.5) * reach + side * UV.y * size * 0.4;
            }
            NORMAL = vec3(0.0, 0.0, 1.0);
        }

        void fragment() {
            float fade = (1.0 - age) * (1.0 - age);
            // Seen from the cockpit or a turret seat it burns right beside the camera: don't blind the shooter.
            fade *= mix(0.04, 1.0, smoothstep(2.0, 10.0, -VERTEX.z));
            float heat;
            float body;
            if (UV2.x < 0.5) {
                // Uneven tongues of light instead of a round disc, different for every shot.
                float a = atan(UV.y, UV.x);
                float ragged = 0.82 + 0.1 * sin(a * 3.0 + seed * 40.0) + 0.08 * sin(a * 7.0 - seed * 90.0);
                float r = length(UV);
                body = pow(max(0.0, 1.0 - r / ragged), 2.0);
                heat = pow(max(0.0, 1.0 - r * 1.6), 4.0);
            } else {
                float z = UV.x * 0.5 + 0.5;
                float width = mix(0.35, 1.0, sqrt(z)) * (1.0 - z * z);
                float across = max(0.0, 1.0 - abs(UV.y) / max(width, 0.001));
                body = across * across * (1.0 - z) * 0.9;
                heat = pow(across, 5.0) * pow(1.0 - z, 3.0) * 0.6;
            }
            ALBEDO = (tint.rgb * body * 1.1 + core_tint.rgb * heat * 1.6) * glow * fade;
        }
        """;
}
