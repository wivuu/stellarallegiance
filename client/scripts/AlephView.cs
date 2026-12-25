using System;
using System.Collections.Generic;
using Godot;
using StellarAllegiance.Shared;

// A warp gate ("aleph"): a see-through whirlpool of glowing dust, blue or brown (AlephStyle, set per
// sector by the map). Faint spiral streams run down a trumpet-bell funnel into one white star at the
// end of the throat, and dissolve into wisps toward the rim. The dust falls along the streams like
// water into a drain: it drifts at the rim and whips round the throat. Purely cosmetic: AlephRenderer
// sets the position and points the mouth (+Y) at the sector centre. The node origin is the mouth
// centre; the star sits at -Y.
//
// Five draws, all sharing one spiral coordinate frame (see ShapeCode):
//   lens   — a flat disc across the mouth that redraws what is behind it, twisted and pinched
//   funnel — one sheet whose light comes from a baked stream map × tiling wisp and dust-grain maps
//   veil   — the same sheet again, only mist, floating a little above the funnel
//   motes  — small camera-facing specks drifting down the streams, slightly off the sheet
//   star   — a camera-facing glow at the throat
// The maps are baked textures rather than shader noise so their mipmaps average the fine
// streams away with distance instead of shimmering.
public partial class AlephView : Node3D
{
    // Sector this gate warps to (from the network Aleph row). Kept here so the HUD marker
    // can label the gate with its destination sector name without a separate lookup table.
    public uint DestSectorId;

    // The star at the end of the throat, in world space.
    public Vector3 StarPosition => ToGlobal(new Vector3(0, -OuterRadius * Depth, 0));

    // Colours of this gate. Set before the node enters the tree.
    public AlephStyle Style;

    // Radius within which the gate absorbs a passing weapon bolt (client visual only — the server
    // is authoritative on damage; see Simulation.FireBolt). It covers the BRIGHT part of the mouth;
    // the faint wisps beyond it are decoration, so this is deliberately not derived from OuterRadius.
    public const float BlockRadius = 16f;

    // Where the last wisps vanish. Every other length in the effect is a fraction of this.
    private const float OuterRadius = AlephShape.OuterRadius;

    // The horn runs from the star, Depth behind the node origin, to the rim, Lift in front of it (both
    // fractions of OuterRadius). A ship warps about 20 units short of the origin, so without the lift it
    // would only ever see a dish ahead; with it, the pilot is inside the walls before the warp.
    private const float Depth = AlephShape.Depth;
    private const float Lift = AlephShape.Lift;

    private const float StarGlowRadius = 12.1f;

    private const int Rings = 56;
    private const int Segments = 128;
    private const int StreamCount = 70;
    private const int ThreadCount = 60; // thin strands between the main streams
    private const int HazeCount = 16; // broad soft bands that give the sheet body behind the streams
    private const int MoteCount = 3500;

    // The colours of one AlephStyle, linear rgb. Throat..Rim colour the dust from the throat outward.
    private readonly record struct Palette(
        Vector3 Throat,
        Vector3 Inner,
        Vector3 Middle,
        Vector3 Rim,
        Vector3 Mote,
        Vector3 StarCore,
        Vector3 StarHalo,
        Color Light
    );

    private static Palette PaletteOf(AlephStyle style) =>
        style switch
        {
            // Dull amber at the star, then rust, dark sienna and near-black umber.
            AlephStyle.Brown => new(
                Throat: new(0.30f, 0.115f, 0.032f),
                Inner: new(0.22f, 0.074f, 0.019f),
                Middle: new(0.15f, 0.05f, 0.016f),
                Rim: new(0.09f, 0.032f, 0.013f),
                Mote: new(0.36f, 0.22f, 0.11f),
                StarCore: new(1.5f, 0.95f, 0.5f),
                StarHalo: new(0.34f, 0.10f, 0.02f),
                Light: new(0.6f, 0.33f, 0.15f)
            ),
            // Cyan at the star, then azure, sapphire and dim indigo.
            _ => new(
                Throat: new(0.07f, 0.50f, 1.0f),
                Inner: new(0.05f, 0.32f, 1.0f),
                Middle: new(0.06f, 0.25f, 0.90f),
                Rim: new(0.06f, 0.13f, 0.65f),
                Mote: new(0.45f, 0.75f, 1.0f),
                StarCore: new(1.1f, 1.5f, 2.0f),
                StarHalo: new(0.03f, 0.25f, 1.0f),
                Light: new(0.35f, 0.7f, 1.0f)
            ),
        };

    // The materials that differ between styles; they share their shaders and textures.
    private sealed record Skin(Material Funnel, Material Veil, Material Motes, Material Star, Color Light);

    private static Skin[] _skins = [];

    // Everything below is identical for every gate, so it is built ONCE and shared: AssetPreloader
    // calls WarmShaders at startup and the first streamed gate costs only a few node inserts.
    private static PlaneMesh? _lensMesh;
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
            new Vector3(2f * OuterRadius, OuterRadius * (Depth + Lift + 0.25f), 2f * OuterRadius)
        );

        var lensMat = MakeMaterial(LensShader);
        // Before every other transparent surface: the screen copy it reads holds only solid things and
        // the sky, so glows and bolts behind the gate go on top afterwards, unbent.
        lensMat.RenderPriority = -1;
        _lensMesh = new PlaneMesh { Size = Vector2.One * 2f * OuterRadius, Material = lensMat };

        var funnelMat = MakeMaterial(FunnelShader);
        funnelMat.SetShaderParameter("stream_map", BakeStreamMap(streams, rng));
        funnelMat.SetShaderParameter("grain_map", BakeGrainMap(rng));
        funnelMat.SetShaderParameter("wisp_map", BakeWispMap(rng));
        _funnelMesh = BuildFunnelMesh();
        _funnelMesh.CustomAabb = bounds; // the vertices are placed by the shader

        _moteMesh = BuildMoteMesh(streams, rng);
        _moteMesh.CustomAabb = bounds;
        var moteMat = MakeMaterial(MoteShader);
        var starMat = new ShaderMaterial { Shader = new Shader { Code = StarShader } };

        _starMesh = new QuadMesh
        {
            Size = new Vector2(2f * StarGlowRadius, 2f * StarGlowRadius),
            // The quad is turned to the camera in the shader, so bound every orientation of it.
            CustomAabb = new Aabb(Vector3.One * -1.5f * StarGlowRadius, Vector3.One * 3f * StarGlowRadius),
        };

        _skins = Array.ConvertAll(Enum.GetValues<AlephStyle>(), style => MakeSkin(PaletteOf(style)));

        Skin MakeSkin(Palette p)
        {
            var funnel = Tinted(funnelMat, p);
            var veil = Tinted(funnelMat, p);
            veil.SetShaderParameter("veil", 1f);
            return new Skin(funnel, veil, Tinted(moteMat, p), Tinted(starMat, p), p.Light);
        }

        static ShaderMaterial Tinted(ShaderMaterial source, Palette p)
        {
            var mat = (ShaderMaterial)source.Duplicate();
            mat.SetShaderParameter("throat_color", p.Throat);
            mat.SetShaderParameter("inner_color", p.Inner);
            mat.SetShaderParameter("middle_color", p.Middle);
            mat.SetShaderParameter("rim_color", p.Rim);
            mat.SetShaderParameter("mote_color", p.Mote);
            mat.SetShaderParameter("core_color", p.StarCore);
            mat.SetShaderParameter("halo_color", p.StarHalo);
            return mat;
        }

        static ShaderMaterial MakeMaterial(string code)
        {
            var mat = new ShaderMaterial { Shader = new Shader { Code = code } };
            mat.SetShaderParameter("outer_radius", OuterRadius);
            mat.SetShaderParameter("depth", Depth);
            mat.SetShaderParameter("lift", Lift);
            return mat;
        }
    }

    // The dust of the sector on screen, null for none. Every gate shown stands in it.
    public static void SetDust(DustVolumes.Sector? dust)
    {
        if (dust == null && _starMesh == null)
            return;
        WarmShaders();
        Feed((ShaderMaterial)_lensMesh!.Material);
        foreach (var skin in _skins)
        foreach (var mat in new[] { skin.Funnel, skin.Veil, skin.Motes, skin.Star })
            Feed((ShaderMaterial)mat);

        void Feed(ShaderMaterial mat)
        {
            if (dust != null)
                dust.FeedTo(mat);
            else
                mat.SetShaderParameter("dust_extinction", 0f);
        }
    }

    public override void _Ready()
    {
        WarmShaders();
        var starPos = new Vector3(0, -OuterRadius * Depth, 0);
        // A style this client does not know (a newer server) falls back to blue.
        var skin = _skins[(int)Style < _skins.Length ? (int)Style : 0];
        AddLayer(_lensMesh!, null, Vector3.Zero);
        AddLayer(_funnelMesh!, skin.Funnel, Vector3.Zero);
        AddLayer(_funnelMesh!, skin.Veil, Vector3.Zero);
        AddLayer(_moteMesh!, skin.Motes, Vector3.Zero);
        AddLayer(_starMesh!, skin.Star, starPos);

        // For AnyOnScreen and LightPast.
        var watch = new VisibleOnScreenNotifier3D { Aabb = _funnelMesh!.CustomAabb };
        watch.ScreenEntered += () => _onScreen.Add(this);
        watch.ScreenExited += () => _onScreen.Remove(this);
        AddChild(watch);

        // Coloured spill from the star onto a ship passing close by.
        AddChild(
            new OmniLight3D
            {
                LightColor = skin.Light,
                LightEnergy = 3.0f,
                OmniRange = StarGlowRadius,
                OmniAttenuation = 1.5f,
                Position = starPos,
                ShadowEnabled = false,
            }
        );

        void AddLayer(Mesh mesh, Material? material, Vector3 position) =>
            AddChild(
                new MeshInstance3D
                {
                    Mesh = mesh,
                    MaterialOverride = material,
                    Position = position,
                    CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                }
            );
    }

    // Whether any camera sees a gate.
    public static bool AnyOnScreen => _onScreen.Count > 0;
    private static readonly HashSet<AlephView> _onScreen = [];

    public override void _ExitTree() => _onScreen.Remove(this);

    // How much of a far-off light, a disc of this angular radius, comes past the solid throats of the gates on
    // screen. The depth buffer does not know them, so SunGlare has to ask.
    public static float LightPast(Vector3 eye, Vector3 dir, float disc)
    {
        const int rays = 12; // spread evenly over the disc, so that it is not cut off all at once
        if (_onScreen.Count == 0)
            return 1f;
        Vector3 side = dir.Cross(Mathf.Abs(dir.Y) > 0.9f ? Vector3.Right : Vector3.Up).Normalized();
        Vector3 up = side.Cross(dir);
        float past = 1f;
        foreach (var gate in _onScreen)
        {
            Vector3 to = gate.GlobalPosition - eye;
            float reach = OuterRadius * Depth + 4f;
            float ahead = Mathf.Max(0f, to.Dot(dir));
            if ((to - dir * ahead).Length() > reach + ahead * disc)
                continue;
            var local = gate.GlobalBasis.Orthonormalized().Transposed();
            float sum = 0f;
            for (int i = 0; i < rays; i++)
            {
                var (sin, cos) = Mathf.SinCos(i * 2.39996f);
                Vector3 ray = dir + (side * cos + up * sin) * (disc * Mathf.Sqrt((i + 0.5f) / rays));
                sum += PastThroat(local * -to, local * ray);
            }
            past *= sum / rays;
        }
        return past;
    }

    // The same for one ray in the gate's own frame, through the ring-shaped pieces of its wall.
    private static float PastThroat(Vector3 from, Vector3 ray)
    {
        var wall = AlephShape.WallPoints;
        float past = 1f;
        for (int i = 1; i < wall.Length; i++)
        {
            // "wall" in the funnel shader, halfway along this piece.
            float r = 0.022f + 0.978f * Mathf.Pow((i - 0.5f) / AlephShape.WallSteps, 1.85f);
            float cover = 0.95f * (1f - Mathf.SmoothStep(0.2f, 0.5f, r));
            if (cover <= 0f)
                break;
            var (ar, ah) = wall[i - 1];
            var (br, bh) = wall[i];
            // A cone: radius = k + m * height. Put the ray in and solve for the distance along it.
            float m = (br - ar) / (bh - ah);
            float k0 = ar + (from.Y - ah) * m;
            float k1 = ray.Y * m;
            float a = ray.X * ray.X + ray.Z * ray.Z - k1 * k1;
            float b = from.X * ray.X + from.Z * ray.Z - k0 * k1;
            float c = from.X * from.X + from.Z * from.Z - k0 * k0;
            float root = b * b - a * c;
            if (root < 0f || Mathf.Abs(a) < 1e-9f)
                continue;
            root = Mathf.Sqrt(root);
            foreach (float t in (ReadOnlySpan<float>)[(-b - root) / a, (-b + root) / a])
            {
                float height = from.Y + ray.Y * t;
                if (t > 0f && height >= ah && height < bh)
                    past *= 1f - cover;
            }
        }
        return past;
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

    // Tiling smoke: five octaves of smooth value noise, stretched to use the whole 0..1 range.
    private static ImageTexture BakeWispMap(Random rng)
    {
        const int size = 256;
        var sum = new float[size * size];
        float gain = 1f;
        for (int cells = 4; cells <= 64; cells *= 2, gain *= 0.55f)
        {
            var lattice = new float[cells * cells];
            for (int i = 0; i < lattice.Length; i++)
                lattice[i] = rng.NextSingle();
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float fx = (float)x * cells / size;
                float fy = (float)y * cells / size;
                int x0 = (int)fx;
                int y0 = (int)fy;
                int x1 = (x0 + 1) % cells;
                int y1 = (y0 + 1) % cells;
                float tx = Mathf.SmoothStep(0f, 1f, fx - x0);
                float ty = Mathf.SmoothStep(0f, 1f, fy - y0);
                float top = Mathf.Lerp(lattice[y0 * cells + x0], lattice[y0 * cells + x1], tx);
                float bottom = Mathf.Lerp(lattice[y1 * cells + x0], lattice[y1 * cells + x1], tx);
                sum[y * size + x] += gain * Mathf.Lerp(top, bottom, ty);
            }
        }

        float min = float.MaxValue;
        float max = float.MinValue;
        foreach (float v in sum)
        {
            min = Mathf.Min(min, v);
            max = Mathf.Max(max, v);
        }
        var pixels = new byte[sum.Length];
        for (int i = 0; i < sum.Length; i++)
            pixels[i] = ToByte((sum[i] - min) / (max - min));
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
    //   flow  how far along its stream a point is, measured in falling time (see flow_at)
    //
    // The spiral itself barely turns. The motion is dust falling ALONG the streams, and it speeds up
    // on the way in: flow goes with radius^1.5, so the turn rate goes with radius^-1.5, as in an orbit
    // (one turn takes about 50 s at the rim, 13 s a third of the way out, 1 s deep in the throat).
    // A pattern drawn in (arm, flow) and slid along flow moves exactly that way and never winds up,
    // however long it runs.
    // Godot's TIME wraps every 3600 s, so each rate is a whole number of cycles per wrap, and patterns
    // use whole multiples of arm and flow; anything else would make every gate jump once an hour.
    private const string ShapeCode = """
        uniform float outer_radius;
        uniform float depth;
        uniform float lift;

        const float SPIRAL = 2.3;
        const float FLOW_MIN = 0.00627; // (r + 0.012)^1.5 at the star
        const float FLOW_MAX = 1.01805; // and at the rim
        const float SPIN = 30.0 / 3600.0;  // turns of the whole spiral per second
        const float FALL = 170.0 / 3600.0; // rim-to-star falls per second

        // radius_at, wall_radius and funnel_point are repeated in AlephShape, where a ship touches the wall.
        float radius_at(float s) { return 0.022 + 0.978 * pow(s, 1.85); }

        // The radius actually drawn. r alone runs to a point, which seen from the front is just a flat
        // spiral; holding the throat open makes it a tube whose far end is small because it is far.
        float wall_radius(float s) {
            float r = radius_at(s);
            float bore = mix(0.05, 0.21, smoothstep(0.0, 0.5, s));
            return sqrt(r * r + bore * bore);
        }

        // 0 at the star .. 1 at the rim, in equal steps of falling time.
        float flow_at(float r) { return (pow(r + 0.012, 1.5) - FLOW_MIN) / (FLOW_MAX - FLOW_MIN); }
        float radius_of_flow(float flow) {
            return clamp(pow(mix(FLOW_MIN, FLOW_MAX, flow), 2.0 / 3.0) - 0.012, 0.0221, 1.0);
        }

        // angle is in radians, measured the way the concept art's guide.py does (hence -sin on Z).
        vec3 funnel_point(float angle, float s) {
            float r = radius_at(s);
            float t = TIME * TAU / 3600.0;
            // A third of the height drawn in guide.py: at full height the moving rim heaves instead of drifting.
            float wave = 0.045 * sin(2.0 * angle + 1.0 + 100.0 * t) + 0.025 * sin(3.0 * angle - 140.0 * t);
            float y = lift * s - depth * pow(max(1.0 - s, 0.0), 1.7) + 0.45 * r * wave;
            float wide = wall_radius(s);
            return outer_radius * vec3(wide * cos(angle), y, -wide * sin(angle));
        }

        // Dust per unit of sheet area at the longest stream's fade (1.8 at the star, 0 at the rim). Spread as
        // if the horn were a shallow dish: by its true slope the long throat would be too thin to see.
        float dust_density(float s) {
            float r = radius_at(s);
            float slope = length(vec2(1.81 * pow(s, 0.85), 0.64 * pow(max(1.0 - s, 0.0), 0.35)));
            float fade = exp(-pow(r / 0.24, 0.95)) * (1.0 - r) * (1.0 - r); // thin early, then a long faint tail
            return pow(s, 0.25) * pow(r, -0.38) * fade / slope;
        }

        // See PaletteOf.
        uniform vec3 throat_color;
        uniform vec3 inner_color;
        uniform vec3 middle_color;
        uniform vec3 rim_color;

        vec3 dust_color(float r) {
            vec3 c = mix(throat_color, inner_color, smoothstep(0.02, 0.16, r));
            c = mix(c, middle_color, smoothstep(0.12, 0.45, r));
            return mix(c, rim_color, smoothstep(0.4, 0.95, r));
        }
        """;

    // Each point of the disc shows what lies behind ANOTHER point of the disc: turned round the axis and
    // pushed outward, more so toward the throat and not at all at the rim, so there is no visible edge.
    private const string LensShader =
        "shader_type spatial;\n"
        + "render_mode unshaded, cull_disabled, blend_premul_alpha, depth_draw_never, shadows_disabled, fog_disabled;\n"
        + DustShaders.Extinction
        + ShapeCode
        + """

            uniform sampler2D screen_tex : hint_screen_texture, filter_linear, repeat_disable;
            uniform sampler2D depth_tex : hint_depth_texture, filter_nearest, repeat_disable;

            const float TWIST = 1.7; // radians at the axis
            const float PINCH = 0.5; // extra reach at the axis, as a fraction of the radius

            varying vec2 disc; // place on the disc, 1 = the rim
            varying flat float v_clear;

            void vertex() {
                disc = VERTEX.xz / outer_radius;
                v_clear = through_dust_to(CAMERA_POSITION_WORLD, MODEL_MATRIX[3].xyz);
            }

            // Where on screen the light arriving at this point of the disc comes from.
            vec2 bent_uv(mat4 to_clip, float bend, vec2 straight) {
                float a = TWIST * bend;
                vec2 from = mat2(vec2(cos(a), sin(a)), vec2(-sin(a), cos(a))) * disc * (1.0 + PINCH * bend);
                vec4 clip = to_clip * vec4(from.x * outer_radius, 0.0, from.y * outer_radius, 1.0);
                if (clip.w < 0.1)
                    return straight;
                vec2 uv = clip.xy / clip.w * 0.5 + 0.5;
                // Nothing is known beyond the edge of the screen, so ease back to the straight view there.
                vec2 inset = min(uv, 1.0 - uv);
                return mix(straight, uv, smoothstep(0.0, 0.08, min(inset.x, inset.y)));
            }

            void fragment() {
                float r = length(disc);
                if (r >= 1.0)
                    discard;
                float bend = (1.0 - r) * (1.0 - r);
                // Ripples running down the drain with the dust.
                bend *= 1.0 + 0.14 * sin(TAU * 4.0 * (flow_at(r) + fract(TIME * FALL)));
                bend *= smoothstep(1.0, 12.0, -VERTEX.z); // no jump as the camera passes through
                bend *= v_clear; // the dust in front of the gate is in the picture too, and stays put

                mat4 to_clip = PROJECTION_MATRIX * VIEW_MATRIX * MODEL_MATRIX;
                vec2 uv = bent_uv(to_clip, bend, SCREEN_UV);
                // A ship in FRONT of the gate must not smear into it (depth is reversed: larger is nearer).
                // Every pixel of the 4x4 around it counts: a fin or an antenna can be one pixel wide, and the
                // outline has soft pixels.
                vec2 px = 1.0 / VIEWPORT_SIZE;
                vec4 near4 = max(
                    max(textureGather(depth_tex, uv + px), textureGather(depth_tex, uv - px)),
                    max(textureGather(depth_tex, uv + vec2(px.x, -px.y)), textureGather(depth_tex, uv + vec2(-px.x, px.y))));
                if (max(max(near4.x, near4.y), max(near4.z, near4.w)) > FRAGCOORD.z)
                    uv = SCREEN_UV;

                // Red bends a little less than blue, which leaves a faint coloured fringe.
                vec2 fringe = (uv - SCREEN_UV) * 0.012;
                vec3 bent = vec3(
                    textureLod(screen_tex, uv - fringe, 0.0).r,
                    textureLod(screen_tex, uv, 0.0).g,
                    textureLod(screen_tex, uv + fringe, 0.0).b);

                // Swap the straight view for the bent one rather than painting over it, which would lose the
                // anti-aliased outlines the copy does not have. Cover only as much as the bent view is
                // darker, then add what is still missing. The copy holds the sector's dust (DustEffect).
                vec3 straight = textureLod(screen_tex, SCREEN_UV, 0.0).rgb;
                vec3 darker = max(straight - bent, 0.0) / max(straight, vec3(0.003));
                float cover = max(darker.r, max(darker.g, darker.b));
                ALBEDO = max(bent - straight * (1.0 - cover), 0.0);
                ALPHA = cover;
            }
            """;

    private const string FunnelShader =
        "shader_type spatial;\n"
        + "render_mode unshaded, cull_disabled, blend_premul_alpha, depth_draw_never, shadows_disabled;\n"
        + DustShaders.Extinction
        + ShapeCode
        + """

            uniform sampler2D stream_map : repeat_enable, filter_linear_mipmap_anisotropic;
            uniform sampler2D grain_map : repeat_enable, filter_linear_mipmap_anisotropic;
            uniform sampler2D wisp_map : repeat_enable, filter_linear_mipmap_anisotropic;

            // 0 = the sheet itself, 1 = a thin mist floating above it. The two slide over each other as
            // the camera moves, which gives the gate depth.
            uniform float veil = 0.0;

            const float GRAIN_MEAN = 0.16;

            varying vec3 view_normal;
            varying float v_clear;

            void vertex() {
                float angle = UV.x * TAU;
                float s = UV.y;
                vec3 p = funnel_point(angle, s);
                vec3 along = funnel_point(angle, min(s + 0.01, 1.0)) - funnel_point(angle, max(s - 0.01, 0.0));
                vec3 around = funnel_point(angle + 0.02, s) - funnel_point(angle - 0.02, s);
                p.y += veil * outer_radius * 0.11 * smoothstep(0.0, 0.5, s);
                VERTEX = p;
                v_clear = through_dust_to(CAMERA_POSITION_WORLD, (MODEL_MATRIX * vec4(p, 1.0)).xyz);
                view_normal = (MODELVIEW_MATRIX * vec4(cross(along, around), 0.0)).xyz;
            }

            void fragment() {
                float s = UV.y;
                float r = radius_at(s);
                float q = log(r + 0.012);

                float arm = UV.x + SPIRAL * q / TAU - fract(TIME * SPIN) + 0.31 * veil;
                float flow = flow_at(r) + fract(TIME * FALL);

                // Smoke riding the streams: big billows, and finer shreds inside them.
                float billow = texture(wisp_map, vec2(arm * 2.0, flow * 2.0)).r;
                float shred = texture(wisp_map, vec2(arm * 7.0 + 0.37, flow * 3.0)).r;
                float wisp = smoothstep(0.15, 0.95, 0.7 * billow + 0.3 * shred);

                // The billows push the streams sideways, and a blurred copy turns their edges to mist.
                vec2 at = vec2(arm + 0.035 * (billow - 0.5), s);
                float mist = texture(stream_map, at, 5.0).r;
                float streams = 1.6 * mix(texture(stream_map, at).r, mist, mix(0.65, 1.0, veil));
                streams *= mix(0.2, 1.75, wisp);

                float grain = texture(grain_map, vec2(arm * 3.0, flow * 3.0)).r / GRAIN_MEAN;

                // A sheet of dust seen edge-on is deeper, so the throat walls brighten at the silhouette.
                // The last few degrees fade out, which hides the polygon edge.
                float facing = abs(dot(normalize(view_normal), normalize(VIEW)));
                float path = smoothstep(0.0, 0.12, facing) / sqrt(facing * facing + 0.03);

                // The roll-off applies to the sheet BEFORE the streams, so the gaps stay dark down the throat.
                float light = 1.0 - exp(-1.25 * pow(dust_density(s) * path, 0.65));
                light *= streams * mix(mix(0.7, 1.0, grain), 1.0, veil);
                light *= mix(1.0, smoothstep(0.0, 0.8, wisp), smoothstep(0.1, 0.45, r)); // the rim frays
                light *= mix(0.85, 0.45 * wisp * smoothstep(0.05, 0.3, r), veil);
                light *= smoothstep(1.0, 10.0, -VERTEX.z); // thin out right in front of the camera

                light *= mix(1.0, 0.22, smoothstep(0.03, 0.5, r)); // ever more see-through toward the rim

                // Depth: the lip is lit and the tube beyond it falls into the dark, with hoops of light
                // running down it, so the star reads as the far end of a tunnel.
                float inside = 1.0 - smoothstep(0.3, 0.62, s);
                float hoop = 0.5 + 0.5 * sin(TAU * (s * 11.0 + 0.6 * billow + fract(TIME * 0.5)));
                light *= mix(1.0, mix(0.12, 0.6, s / 0.62) * mix(0.35, 1.5, hoop * hoop), inside);
                light *= 1.0 + 0.9 * smoothstep(0.38, 0.55, s) * (1.0 - smoothstep(0.55, 0.85, s));

                ALBEDO = dust_color(r) * light * 1.25 * v_clear;
                // Slight cover, so it still reads on a bright sky, and solid walls down the throat: seeing stars
                // through them is what makes a tunnel look like a painted disc.
                float wall = 0.95 * (1.0 - smoothstep(0.2, 0.5, r)) * smoothstep(1.0, 10.0, -VERTEX.z);
                ALPHA = max(clamp(0.25 * light, 0.0, 0.4) * (1.0 - smoothstep(0.1, 0.5, r)), wall * (1.0 - veil)) * v_clear;
            }
            """;

    private const string MoteShader =
        "shader_type spatial;\n"
        + "render_mode unshaded, cull_disabled, blend_add, depth_draw_never, shadows_disabled;\n"
        + DustShaders.Extinction
        + ShapeCode
        + """

            uniform vec3 mote_color;

            varying vec3 glow;

            void vertex() {
                float along = fract(VERTEX.y - TIME * FALL); // 1 at the rim, 0 at the star
                float r = radius_of_flow(along);
                float q = log(r + 0.012);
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
                fade *= smoothstep(0.0, 0.02, along) * smoothstep(1.0, 8.0, -centre.z);
                float kept = size / drawn;
                glow = mix(dust_color(r), mote_color, 0.6) * (COLOR.g * fade * kept * kept * 7.0);
                glow *= through_dust_to(CAMERA_POSITION_WORLD, (MODEL_MATRIX * vec4(p, 1.0)).xyz);

                POSITION = PROJECTION_MATRIX * centre;
            }

            void fragment() {
                float d2 = dot(UV, UV);
                ALBEDO = glow * max(exp(-3.5 * d2) - 0.03, 0.0);
            }
            """;

    private const string StarShader =
        "shader_type spatial;\n"
        + "render_mode unshaded, cull_disabled, blend_add, depth_draw_never, shadows_disabled;\n"
        + DustShaders.Extinction
        + """

            uniform vec3 core_color;
            uniform vec3 halo_color;
            varying flat float v_clear;

            void vertex() {
                // Face the camera.
                MODELVIEW_MATRIX = VIEW_MATRIX * mat4(
                    INV_VIEW_MATRIX[0], INV_VIEW_MATRIX[1], INV_VIEW_MATRIX[2], MODEL_MATRIX[3]);
                v_clear = through_dust_to(CAMERA_POSITION_WORLD, MODEL_MATRIX[3].xyz);
            }

            void fragment() {
                float d = length(UV * 2.0 - 1.0);
                float edge = clamp(1.0 - d, 0.0, 1.0);
                float core = exp(-pow(d / 0.075, 2.0));
                float halo = exp(-d / 0.16) * edge * edge;
                float breathe = 1.0 + 0.06 * sin(TIME * TAU * 720.0 / 3600.0);
                ALBEDO = (core_color * core + halo_color * halo) * breathe * v_clear;
            }
            """;
}
