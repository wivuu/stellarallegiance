using System;
using Godot;

// A warp gate ("aleph"): a see-through whirlpool of glowing blue dust. Spiral streams run down a
// trumpet-bell funnel into one white star at the end of the throat, and fade to nothing toward the
// rim. Purely cosmetic: AlephRenderer sets the position and points the mouth (+Y) at the sector
// centre. The node origin is the mouth centre; the star sits at -Y.
//
// Three draws, all sharing one spiral coordinate frame (see ShapeCode):
//   funnel — one sheet whose light comes from a baked stream map × a tiling dust-grain map
//   motes  — small camera-facing specks drifting down the streams, slightly off the sheet
//   star   — a camera-facing glow at the throat
// The two maps are baked textures rather than shader noise so their mipmaps average the fine
// streams away with distance instead of shimmering.
public partial class AlephView : Node3D
{
    // Sector this gate warps to (from the network Aleph row). Kept here so the HUD marker
    // can label the gate with its destination sector name without a separate lookup table.
    public uint DestSectorId;

    // Radius within which the gate absorbs a passing weapon bolt (client visual only — the server
    // is authoritative on damage; see Simulation.FireBolt). It covers the BRIGHT part of the mouth;
    // the faint wisps beyond it are decoration, so this is deliberately not derived from OuterRadius.
    public const float BlockRadius = 16f;

    // Where the last wisps vanish. Every other length in the effect is a fraction of this.
    private const float OuterRadius = 40f;

    // Star position below the mouth, as a fraction of OuterRadius. Handed to the shaders as "depth".
    private const float Depth = 0.728f;

    private const float StarGlowRadius = 11f;

    private const int Rings = 56;
    private const int Segments = 128;
    private const int StreamCount = 70;
    private const int ThreadCount = 60; // thin strands between the main streams
    private const int HazeCount = 16; // broad soft bands that give the sheet body behind the streams
    private const int MoteCount = 1500;

    // Everything below is identical for every gate, so it is built ONCE and shared: AssetPreloader
    // calls WarmShaders at startup and the first streamed gate costs only three node inserts.
    private static ArrayMesh? _funnelMesh;
    private static ArrayMesh? _moteMesh;
    private static QuadMesh? _starMesh;

    internal static void WarmShaders()
    {
        if (_starMesh != null)
            return;

        // Fixed seed: every player sees the same gate.
        var rng = new Random(3);
        var streams = MakeStreams(rng);
        var bounds = new Aabb(
            new Vector3(-OuterRadius, -OuterRadius * (Depth + 0.05f), -OuterRadius),
            new Vector3(2f * OuterRadius, OuterRadius * (Depth + 0.2f), 2f * OuterRadius)
        );

        var funnelMat = MakeMaterial(FunnelShader);
        funnelMat.SetShaderParameter("stream_map", BakeStreamMap(streams, rng));
        funnelMat.SetShaderParameter("grain_map", BakeGrainMap(rng));
        _funnelMesh = BuildFunnelMesh();
        _funnelMesh.SurfaceSetMaterial(0, funnelMat);
        _funnelMesh.CustomAabb = bounds; // the vertices are placed by the shader

        _moteMesh = BuildMoteMesh(streams, rng);
        _moteMesh.SurfaceSetMaterial(0, MakeMaterial(MoteShader));
        _moteMesh.CustomAabb = bounds;

        _starMesh = new QuadMesh
        {
            Size = new Vector2(2f * StarGlowRadius, 2f * StarGlowRadius),
            Material = new ShaderMaterial { Shader = new Shader { Code = StarShader } },
            // The quad is turned to the camera in the shader, so bound every orientation of it.
            CustomAabb = new Aabb(Vector3.One * -1.5f * StarGlowRadius, Vector3.One * 3f * StarGlowRadius),
        };

        static ShaderMaterial MakeMaterial(string code)
        {
            var mat = new ShaderMaterial { Shader = new Shader { Code = code } };
            mat.SetShaderParameter("outer_radius", OuterRadius);
            mat.SetShaderParameter("depth", Depth);
            return mat;
        }
    }

    public override void _Ready()
    {
        WarmShaders();
        var starPos = new Vector3(0, -OuterRadius * Depth, 0);
        AddLayer(_funnelMesh!, Vector3.Zero);
        AddLayer(_moteMesh!, Vector3.Zero);
        AddLayer(_starMesh!, starPos);

        // Blue spill from the star onto a ship passing close by.
        AddChild(
            new OmniLight3D
            {
                LightColor = new Color(0.35f, 0.7f, 1.0f),
                LightEnergy = 3.0f,
                OmniRange = StarGlowRadius,
                OmniAttenuation = 1.5f,
                Position = starPos,
                ShadowEnabled = false,
            }
        );

        void AddLayer(Mesh mesh, Vector3 position) =>
            AddChild(
                new MeshInstance3D
                {
                    Mesh = mesh,
                    Position = position,
                    CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                }
            );
    }

    // One dust stream: where it sits around the spiral, and how wide, bright and long it is.
    private readonly record struct Stream(float Arm, float Width, float Gain, float Length);

    private static Stream[] MakeStreams(Random rng)
    {
        var streams = new Stream[StreamCount];
        for (int i = 0; i < StreamCount; i++)
            streams[i] = new Stream(
                Arm: (i + 0.7f * (rng.NextSingle() - 0.5f)) / StreamCount * Mathf.Tau,
                Width: Mathf.Lerp(0.022f, 0.060f, rng.NextSingle()),
                Gain: 0.05f + 0.75f * Mathf.Pow(rng.NextSingle(), 2.0f),
                Length: 0.42f + 0.58f * Mathf.Pow(rng.NextSingle(), 1.3f)
            );
        return streams;
    }

    // Stream brightness by (angle around the spiral, s). Repeats across the angle, so there is no seam.
    // Stored RELATIVE to the fade of the longest stream, which the shader applies in floating point;
    // that keeps the dim outer wisps from banding in 8 bits.
    private static ImageTexture BakeStreamMap(Stream[] streams, Random rng)
    {
        const int width = 2048;
        const int height = 128;
        var sum = new float[width * height];

        foreach (var s in streams)
            Splat(s);
        for (int i = 0; i < ThreadCount; i++)
            Splat(
                new Stream(
                    Arm: rng.NextSingle() * Mathf.Tau,
                    Width: Mathf.Lerp(0.006f, 0.014f, rng.NextSingle()),
                    Gain: 0.25f * rng.NextSingle(),
                    Length: 0.42f + 0.58f * rng.NextSingle()
                )
            );

        for (int i = 0; i < HazeCount; i++)
            Splat(
                new Stream(
                    Arm: (i + rng.NextSingle()) / HazeCount * Mathf.Tau,
                    Width: Mathf.Lerp(0.10f, 0.24f, rng.NextSingle()),
                    Gain: Mathf.Lerp(0.08f, 0.32f, rng.NextSingle()),
                    Length: 0.7f + 0.3f * rng.NextSingle()
                )
            );

        var pixels = new byte[sum.Length];
        for (int i = 0; i < sum.Length; i++)
            pixels[i] = ToByte(sum[i] / 1.6f);
        return ToTexture(pixels, width, height);

        void Splat(Stream s)
        {
            int centre = (int)(s.Arm / Mathf.Tau * width);
            int reach = (int)(3.5f * s.Width / Mathf.Tau * width) + 1;
            for (int y = 0; y < height; y++)
            {
                float r = 0.022f + 0.978f * Mathf.Pow((y + 0.5f) / height, 1.85f);
                float fade = Mathf.Exp(Mathf.Pow(r / 0.4f, 1.15f) - Mathf.Pow(r / (0.4f * s.Length), 1.15f));
                for (int x = centre - reach; x <= centre + reach; x++)
                {
                    float d = ((x + 0.5f) / width * Mathf.Tau - s.Arm) / s.Width;
                    sum[y * width + Mathf.PosMod(x, width)] += s.Gain * fade * Mathf.Exp(-0.5f * d * d);
                }
            }
        }
    }

    // Tiling dust: many faint grains and a few bright ones. The shader divides by GRAIN_MEAN.
    private static ImageTexture BakeGrainMap(Random rng)
    {
        const int size = 1024;
        const int grains = 60000;
        const float mean = 0.16f; // GRAIN_MEAN in the funnel shader
        var sum = new float[size * size];
        for (int i = 0; i < grains; i++)
        {
            float cx = rng.NextSingle() * size;
            float cy = rng.NextSingle() * size;
            float radius = Mathf.Lerp(0.7f, 1.3f, rng.NextSingle());
            float gain = 0.15f + Mathf.Pow(rng.NextSingle(), 5f);
            for (int y = (int)cy - 3; y <= (int)cy + 3; y++)
            for (int x = (int)cx - 3; x <= (int)cx + 3; x++)
            {
                float d2 = (x + 0.5f - cx) * (x + 0.5f - cx) + (y + 0.5f - cy) * (y + 0.5f - cy);
                sum[Mathf.PosMod(y, size) * size + Mathf.PosMod(x, size)] +=
                    gain * Mathf.Exp(-0.5f * d2 / (radius * radius));
            }
        }

        double total = 0;
        foreach (float v in sum)
            total += v;
        float scale = mean / (float)(total / sum.Length);
        var pixels = new byte[sum.Length];
        for (int i = 0; i < sum.Length; i++)
            pixels[i] = ToByte(sum[i] * scale);
        return ToTexture(pixels, size, size);
    }

    private static byte ToByte(float v) => (byte)(Mathf.Clamp(v, 0f, 1f) * 255f + 0.5f);

    private static ImageTexture ToTexture(byte[] pixels, int width, int height)
    {
        var image = Image.CreateFromData(width, height, false, Image.Format.R8, pixels);
        image.GenerateMipmaps();
        return ImageTexture.CreateFromImage(image);
    }

    // A (Segments × Rings) grid carrying only UV = (turn, s); the shader owns the shape. The first and
    // last columns are the same place at turn 0 and 1, which keeps the texture lookup continuous there.
    private static ArrayMesh BuildFunnelMesh()
    {
        const int stride = Segments + 1;
        var uvs = new Vector2[(Rings + 1) * stride];
        var indices = new int[Rings * Segments * 6];
        for (int ring = 0; ring <= Rings; ring++)
        for (int seg = 0; seg <= Segments; seg++)
            uvs[ring * stride + seg] = new Vector2(seg / (float)Segments, ring / (float)Rings);

        int n = 0;
        for (int ring = 0; ring < Rings; ring++)
        for (int seg = 0; seg < Segments; seg++)
        {
            int a = ring * stride + seg;
            indices[n++] = a;
            indices[n++] = a + stride;
            indices[n++] = a + 1;
            indices[n++] = a + 1;
            indices[n++] = a + stride;
            indices[n++] = a + stride + 1;
        }
        return BuildMesh(new Vector3[uvs.Length], uvs, null, indices);
    }

    // One quad per mote. VERTEX = (angle around the spiral, start point along it, offset from the
    // sheet), UV = quad corner, COLOR = (size, brightness, stream length).
    private static ArrayMesh BuildMoteMesh(Stream[] streams, Random rng)
    {
        var verts = new Vector3[MoteCount * 4];
        var uvs = new Vector2[MoteCount * 4];
        var colors = new Color[MoteCount * 4];
        var indices = new int[MoteCount * 6];
        for (int i = 0; i < MoteCount; i++)
        {
            var s = streams[rng.Next(streams.Length)];
            var seed = new Vector3(
                s.Arm + 2f * s.Width * (rng.NextSingle() + rng.NextSingle() - 1f),
                rng.NextSingle(),
                rng.NextSingle() + rng.NextSingle() - 1f
            );
            // Mostly pinpricks, with a few that read as stars caught in the flow.
            var color = new Color(Mathf.Pow(rng.NextSingle(), 6f), 0.3f + 0.7f * rng.NextSingle(), s.Length);
            for (int c = 0; c < 4; c++)
            {
                verts[i * 4 + c] = seed;
                uvs[i * 4 + c] = new Vector2(c is 1 or 2 ? 1f : -1f, c >= 2 ? 1f : -1f);
                colors[i * 4 + c] = color;
            }
            ReadOnlySpan<int> quad = [0, 1, 2, 0, 2, 3];
            for (int k = 0; k < 6; k++)
                indices[i * 6 + k] = i * 4 + quad[k];
        }
        return BuildMesh(verts, uvs, colors, indices);
    }

    private static ArrayMesh BuildMesh(Vector3[] verts, Vector2[] uvs, Color[]? colors, int[] indices)
    {
        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = verts;
        arrays[(int)Mesh.ArrayType.TexUV] = uvs;
        if (colors != null)
            arrays[(int)Mesh.ArrayType.Color] = colors;
        arrays[(int)Mesh.ArrayType.Index] = indices;
        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }

    // The funnel's shape, motion and colour, shared by the funnel and the motes.
    //
    //   s     0 at the star .. 1 at the outer rim
    //   r     radius as a fraction of outer_radius
    //   q     ln(r + 0.012): equal steps of q are equal steps along a stream
    //   arm   which stream a point is on: angle + SPIRAL * q
    //
    // The spiral turns with its outer tips trailing, like water round a drain, while the dust drifts
    // inward along q; the drift adds to the turn, so grains circle faster than the streams. Godot's TIME wraps every 3600 s, so each rate is a whole
    // number of cycles per wrap; anything else would make every gate jump once an hour.
    private const string ShapeCode = """
        uniform float outer_radius;
        uniform float depth;

        const float SPIRAL = 2.3;
        const float Q_MIN = -3.3814; // q at the star
        const float Q_MAX = 0.0119;  // q at the rim
        const float SPIN = 150.0 / 3600.0;   // turns per second
        const float DRIFT = 56.0 / 3600.0;   // full star-to-rim lengths per second

        float radius_at(float s) { return 0.022 + 0.978 * pow(s, 1.85); }

        // angle is in radians, measured the way the concept art's guide.py does (hence -sin on Z).
        vec3 funnel_point(float angle, float s) {
            float r = radius_at(s);
            float t = TIME * TAU / 3600.0;
            // Half the height drawn in guide.py: at full height the moving rim heaves instead of drifting.
            float wave = 0.045 * sin(2.0 * angle + 1.0 + 100.0 * t) + 0.025 * sin(3.0 * angle - 140.0 * t);
            float y = -depth * pow(max(1.0 - s, 0.0), 1.35) + 0.66 * r * wave;
            return outer_radius * vec3(r * cos(angle), y, -r * sin(angle));
        }

        // Dust per unit of sheet area at the longest stream's fade (1.8 at the star, 0 at the rim).
        float dust_density(float s) {
            float r = radius_at(s);
            float slope = length(vec2(1.81 * pow(s, 0.85), 1.35 * depth * pow(max(1.0 - s, 0.0), 0.35)));
            float fade = exp(-pow(r / 0.4, 1.15)) * (1.0 - r) * (1.0 - r);
            return pow(s, 0.25) * pow(r, -0.38) * fade / slope;
        }

        // Cyan at the star, then azure, sapphire and dim indigo.
        vec3 dust_color(float r) {
            vec3 c = mix(vec3(0.07, 0.50, 1.0), vec3(0.05, 0.32, 1.0), smoothstep(0.02, 0.16, r));
            c = mix(c, vec3(0.06, 0.25, 0.90), smoothstep(0.12, 0.45, r));
            return mix(c, vec3(0.06, 0.13, 0.65), smoothstep(0.4, 0.95, r));
        }
        """;

    private const string FunnelShader =
        "shader_type spatial;\n"
        + "render_mode unshaded, cull_disabled, blend_premul_alpha, depth_draw_never, shadows_disabled;\n"
        + ShapeCode
        + """

            uniform sampler2D stream_map : repeat_enable, filter_linear_mipmap_anisotropic;
            uniform sampler2D grain_map : repeat_enable, filter_linear_mipmap_anisotropic;

            const float GRAIN_MEAN = 0.16;

            varying vec3 view_normal;

            void vertex() {
                float angle = UV.x * TAU;
                float s = UV.y;
                vec3 p = funnel_point(angle, s);
                vec3 along = funnel_point(angle, min(s + 0.01, 1.0)) - funnel_point(angle, max(s - 0.01, 0.0));
                vec3 around = funnel_point(angle + 0.02, s) - funnel_point(angle - 0.02, s);
                VERTEX = p;
                view_normal = (MODELVIEW_MATRIX * vec4(cross(along, around), 0.0)).xyz;
            }

            void fragment() {
                float s = UV.y;
                float r = radius_at(s);
                float q = log(r + 0.012);

                float arm = UV.x + SPIRAL * q / TAU - fract(TIME * SPIN);
                float streams = 1.6 * texture(stream_map, vec2(arm, s)).r;

                // Grains ride the streams: moving in by DRIFT also carries them around the spiral.
                float fall = TIME * 30.0 / 3600.0; // DRIFT in turns, rounded so 3 * SPIRAL * 30 is whole
                vec2 g = vec2(UV.x - TIME * SPIN - SPIRAL * fall, q / TAU + fall);
                float grain = texture(grain_map, g * 3.0).r / GRAIN_MEAN;

                // A sheet of dust seen edge-on is deeper, so the throat walls brighten at the silhouette.
                // The last few degrees fade out, which hides the polygon edge.
                float facing = abs(dot(normalize(view_normal), normalize(VIEW)));
                float path = smoothstep(0.0, 0.12, facing) / sqrt(facing * facing + 0.03);

                // The roll-off applies to the sheet BEFORE the streams, so the gaps stay dark down the throat.
                float light = 1.0 - exp(-1.25 * pow(dust_density(s) * path, 0.65));
                light *= streams * mix(0.6, 1.0, grain);
                light *= smoothstep(1.0, 10.0, -VERTEX.z); // thin out right in front of the camera

                ALBEDO = dust_color(r) * light * 1.25;
                ALPHA = clamp(0.45 * light, 0.0, 0.65); // slight cover, so it still reads on a bright sky
            }
            """;

    private const string MoteShader =
        "shader_type spatial;\n"
        + "render_mode unshaded, cull_disabled, blend_add, depth_draw_never, shadows_disabled;\n"
        + ShapeCode
        + """

            varying vec3 glow;

            void vertex() {
                float along = fract(VERTEX.y - TIME * DRIFT); // 1 at the rim, 0 at the star
                float q = mix(Q_MIN, Q_MAX, along);
                float r = clamp(exp(q) - 0.012, 0.0221, 1.0);
                float s = pow((r - 0.022) / 0.978, 1.0 / 1.85);
                vec3 p = funnel_point(VERTEX.x - SPIRAL * q + TIME * SPIN * TAU, s);
                p.y += VERTEX.z * outer_radius * (0.006 + 0.05 * r);

                vec4 centre = MODELVIEW_MATRIX * vec4(p, 1.0);
                // Never thinner than about a pixel: a far mote gets dimmer, not smaller, so it cannot flicker.
                float size = mix(0.07, 0.24, COLOR.r) * (0.35 + 0.65 * smoothstep(0.0, 0.3, r));
                float pixel = max(-centre.z, 0.01) * 2.0 / (abs(PROJECTION_MATRIX[1][1]) * VIEWPORT_SIZE.y);
                float drawn = max(size, 1.3 * pixel);
                centre.xy += UV * drawn;

                float fade = exp(-pow(r / (0.55 * COLOR.b), 1.15)) * (1.0 - r);
                fade *= smoothstep(0.0, 0.08, along) * smoothstep(1.0, 8.0, -centre.z);
                float kept = size / drawn;
                glow = mix(dust_color(r), vec3(0.45, 0.75, 1.0), 0.6) * (COLOR.g * fade * kept * kept * 7.0);

                POSITION = PROJECTION_MATRIX * centre;
            }

            void fragment() {
                float d2 = dot(UV, UV);
                ALBEDO = glow * max(exp(-3.5 * d2) - 0.03, 0.0);
            }
            """;

    private const string StarShader = """
        shader_type spatial;
        render_mode unshaded, cull_disabled, blend_add, depth_draw_never, shadows_disabled;

        void vertex() {
            // Face the camera.
            MODELVIEW_MATRIX = VIEW_MATRIX * mat4(
                INV_VIEW_MATRIX[0], INV_VIEW_MATRIX[1], INV_VIEW_MATRIX[2], MODEL_MATRIX[3]);
        }

        void fragment() {
            float d = length(UV * 2.0 - 1.0);
            float edge = clamp(1.0 - d, 0.0, 1.0);
            float core = exp(-pow(d / 0.075, 2.0));
            float halo = exp(-d / 0.16) * edge * edge;
            float breathe = 1.0 + 0.06 * sin(TIME * TAU * 720.0 / 3600.0);
            ALBEDO = (vec3(1.1, 1.5, 2.0) * core + vec3(0.03, 0.25, 1.0) * halo) * breathe;
        }
        """;
}
