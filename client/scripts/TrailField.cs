using System;
using System.Collections.Generic;
using Godot;

// The ribbons behind every ship in view (TeamTrail), drawn in one go: an instance for each stretch between two samples,
// which the shader turns to the camera. (A mesh per ship, filled point by point from C#, took a twelfth of the frame in
// a fight of a hundred ships.)
public partial class TrailField : MultiMeshInstance3D
{
    private const int FloatsPerStretch = 20; // a 3x4 transform, row by row, a colour and four floats of our own
    private const float HeadFadeFrac = 0.18f; // ribbon ramps in over this fraction of life so the head isn't hard-edged

    // Billboarded edge-on: side = tangent x view, so the strip always faces the camera and reads as a thin streak from any
    // angle. It fades and narrows with age. The tail dissolves to nothing, and the HEAD ramps in over its first stretch so
    // the ribbon emerges as a soft gradient near the ship rather than a hard-edged bar.
    private const string ShaderCode = """
        shader_type spatial;
        render_mode unshaded, blend_mix, cull_disabled, shadows_disabled, skip_vertex_transform;

        uniform float head_fade;

        void vertex() {
            // Not a real transform: the columns are the way the ship flew at both ends, then both ends.
            bool older = UV.y > 0.5;
            vec3 along = older ? MODEL_MATRIX[1].xyz : MODEL_MATRIX[0].xyz;
            vec3 at = older ? MODEL_MATRIX[3].xyz : MODEL_MATRIX[2].xyz;
            float age = older ? INSTANCE_CUSTOM.y : INSTANCE_CUSTOM.x;
            vec3 side = cross(along, CAMERA_POSITION_WORLD - at);
            side = dot(side, side) > 1e-6 ? normalize(side) : vec3(0.0, 1.0, 0.0);
            float tail = clamp(1.0 - age, 0.0, 1.0);
            float head = smoothstep(0.0, head_fade, age);
            float half_width = INSTANCE_CUSTOM.z * 0.5 * tail * mix(0.45, 1.0, head);
            VERTEX = (VIEW_MATRIX * vec4(at + side * UV.x * half_width, 1.0)).xyz;
            COLOR.a *= 0.45 * tail * head;
        }

        void fragment() {
            ALBEDO = COLOR.rgb;
            ALPHA = COLOR.a;
        }
        """;

    private static ArrayMesh _strip = null!;

    // One for each world that has trails in it: the game's, and those of the small views.
    private static readonly Dictionary<ulong, TrailField> _fields = [];

    private readonly MultiMesh _mesh;
    private ulong _world;
    private float[] _stretches = new float[1024 * FloatsPerStretch];
    private int _count;

    // The field of the world this node is in, made the first time.
    public static TrailField For(Node3D node)
    {
        ulong world = node.GetWorld3D().GetInstanceId();
        if (!_fields.TryGetValue(world, out var field))
            node.GetViewport().AddChild(field = new TrailField());
        return field;
    }

    private TrailField()
    {
        WarmShaders();
        Name = "Trails";
        ProcessPriority = 1000; // after the ships have added theirs
        Multimesh = _mesh = new MultiMesh
        {
            Mesh = _strip,
            TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseColors = true,
            UseCustomData = true,
            VisibleInstanceCount = 0,
            CustomAabb = new Aabb(Vector3.One * -1e5f, Vector3.One * 2e5f), // anywhere in the sector
        };
        CastShadow = ShadowCastingSetting.Off;
        // They have one place in the drawing order: behind everything but the missiles' smoke.
        SortingOffset = -9e4f;
    }

    internal static void WarmShaders()
    {
        if (_strip != null)
            return;
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = new Vector3[4]; // the shader places them
        // x = which side of the path, y = 0 at the newer end
        arrays[(int)Mesh.ArrayType.TexUV] = new Vector2[] { new(1f, 0f), new(-1f, 0f), new(1f, 1f), new(-1f, 1f) };
        _strip = new ArrayMesh();
        _strip.AddSurfaceFromArrays(Mesh.PrimitiveType.TriangleStrip, arrays);
        var look = new ShaderMaterial { Shader = new Shader { Code = ShaderCode } };
        look.SetShaderParameter("head_fade", HeadFadeFrac);
        _strip.SurfaceSetMaterial(0, look);
    }

    // Show a stretch this frame, from its newer end `a` to its older end `b`. Ages run from 0 to 1 over a trail's life.
    public void Put(
        Vector3 a,
        Vector3 b,
        Vector3 alongA,
        Vector3 alongB,
        float ageA,
        float ageB,
        in Color color,
        float width
    )
    {
        int at = _count++ * FloatsPerStretch;
        if (at == _stretches.Length)
            Array.Resize(ref _stretches, _stretches.Length * 2);
        var to = _stretches.AsSpan(at, FloatsPerStretch);
        (to[0], to[1], to[2], to[3]) = (alongA.X, alongB.X, a.X, b.X);
        (to[4], to[5], to[6], to[7]) = (alongA.Y, alongB.Y, a.Y, b.Y);
        (to[8], to[9], to[10], to[11]) = (alongA.Z, alongB.Z, a.Z, b.Z);
        (to[12], to[13], to[14], to[15]) = (color.R, color.G, color.B, color.A);
        (to[16], to[17], to[18], to[19]) = (ageA, ageB, width, 0f);
    }

    public override void _Process(double delta)
    {
        if (_count == 0 && !Visible)
            return;
        Visible = _count > 0;
        int room = _stretches.Length / FloatsPerStretch;
        if (_mesh.InstanceCount != room)
            _mesh.InstanceCount = room;
        _mesh.VisibleInstanceCount = _count;
        RenderingServer.MultimeshSetBuffer(_mesh.GetRid(), _stretches);
        _count = 0;
    }

    public override void _EnterTree() => _fields[_world = GetWorld3D().GetInstanceId()] = this;

    public override void _ExitTree() => _fields.Remove(_world);
}
