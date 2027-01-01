using System.Numerics;
using System.Text.Json;
using static StellarAllegiance.Asteroids.RockMath;

namespace StellarAllegiance.Asteroids;

/// <summary>An RGBA8 image, packed little-endian.</summary>
public sealed record Map(int Width, int Height, uint[] Pixels)
{
    public Map(int width, int height)
        : this(width, height, new uint[width * height]) { }
}

/// <summary>
/// Bakes a rock's texture atlases: a tangent-space normal map (+Y up), and at half its size albedo (sRGB), ORM
/// (occlusion, roughness, metalness) and, for rocks with lava, glow (sRGB). The normal map is encoded against the
/// normals and tangents of one particular mesh, so always pass the mesh that will wear it.
///
/// Colour follows shape: dust settles on gentle slopes and in hollows, mineral shows on worn edges, fresh craters,
/// veins and crystals. The noise that only colours the rock is smooth enough to sample once per colour texel.
/// </summary>
public sealed class RockTextures
{
    const int Block = 32,
        Azimuths = 8,
        TiltRing = 4;
    static readonly float[] Rings = [0.006f, 0.014f, 0.03f, 0.065f, 0.14f, 0.28f];

    readonly RockField _field;
    readonly CubeSphere _fine,
        _coarse;
    readonly RockMesh _mesh;
    readonly int _meshEdge;

    // material
    readonly Vector4 _rock,
        _dust,
        _mineral,
        _rough;
    readonly float _metal,
        _exposed;

    // fine faces
    readonly float[] _r;

    // coarse faces
    readonly Coarse[] _small;
    readonly Vector4[] _smallNormal;
    readonly float[] _smallR;

    struct Coarse
    {
        public Vector4 Body;
        public float Dust,
            Fresh,
            Crack,
            Boulder,
            Crystal,
            Heat;
    }

    public Map Normal { get; }
    public Map Albedo { get; }
    public Map Orm { get; }
    public Map? Glow { get; }

    /// <param name="faceSize">Normal map texels along a face edge, a multiple of 128.</param>
    public RockTextures(JsonElement rock, RockMesh mesh, int faceSize = 1024)
    {
        if (faceSize <= 0 || faceSize % 128 != 0)
            throw new ArgumentException("must be a multiple of 128", nameof(faceSize));
        _field = new RockField(rock);
        _mesh = mesh;
        _meshEdge = (int)Math.Round(Math.Sqrt(mesh.Normals.Length / 6.0));
        int half = faceSize / 2;
        (_fine, _coarse) = (new CubeSphere(faceSize), new CubeSphere(half));

        var c = rock.GetProperty("colour");
        (_rock, _dust, _mineral, _rough) = (c.Vector("rock"), c.Vector("dust"), c.Vector("mineral"), c.Vector("rough"));
        (_metal, _exposed) = (c.Float("metal"), c.Float("exposed"));

        _r = new float[6 * faceSize * faceSize];
        _small = new Coarse[6 * half * half];
        _smallNormal = new Vector4[_small.Length];
        _smallR = new float[_small.Length];
        Normal = new Map(3 * faceSize, 2 * faceSize);
        Albedo = new Map(3 * half, 2 * half);
        Orm = new Map(3 * half, 2 * half);
        Glow = _field.HasLava ? new Map(3 * half, 2 * half) : null;
    }

    /// <summary>Does the work, on every core unless <paramref name="limits"/> says otherwise.</summary>
    /// <param name="step">Runs each part, to time it.</param>
    public void Bake(Action<string, Action>? step = null, ParallelOptions? limits = null)
    {
        step ??= (_, part) => part();
        limits ??= new ParallelOptions();
        int size = _fine.Size,
            tiles = size / Block,
            half = _coarse.Size;
        step("shape", () =>
            Parallel.For(0, 6 * tiles * tiles, limits, i =>
                ShapeTile(i / (tiles * tiles), i / tiles % tiles * Block, i % tiles * Block)
            )
        );
        step("normals", () => Parallel.For(0, 6 * tiles, limits, i => NormalRows(i / tiles, i % tiles * Block)));
        step("colour", () => Parallel.For(0, 6 * half, limits, i => SurfaceRow(i / half, i % half)));
    }

    static int Atlas(int face, int row, int col, int size) => (face / 3 * size + row) * 3 * size + face % 3 * size + col;

    void ShapeTile(int face, int top, int left)
    {
        int size = _fine.Size,
            half = _coarse.Size;
        var centre = _fine.Texel(face, top + Block / 2, left + Block / 2);
        float reach = 1;
        foreach (var (y, x) in (ReadOnlySpan<(int, int)>)[(0, 0), (0, Block - 1), (Block - 1, 0), (Block - 1, Block - 1)])
            reach = MathF.Min(reach, Vector4.Dot(centre, _fine.Texel(face, top + y, left + x)));
        int[] craters = _field.CratersNear(centre, MathF.Acos(reach) + 0.002f);

        for (int row = top; row < top + Block; row++)
        {
            for (int col = left; col < left + Block; col++)
            {
                var s = _field.Evaluate(_fine.Texel(face, row, col), craters);
                _r[(face * size + row) * size + col] = s.R;
                int i = (face * half + row / 2) * half + col / 2;
                ref var small = ref _small[i];
                _smallR[i] += s.R / 4;
                small.Body += s.Body / 4;
                small.Dust += s.Dust / 4;
                small.Fresh += s.Fresh / 4;
                small.Crack += s.Crack / 4;
                small.Boulder += s.Boulder / 4;
                small.Crystal += s.Crystal / 4;
                small.Heat += s.Heat / 4;
            }
        }
    }

    /// <summary>Surface normals of some rows, encoded against the mesh's own normals and tangents.</summary>
    void NormalRows(int face, int top)
    {
        int size = _fine.Size,
            half = _coarse.Size,
            first = Math.Max(top - 1, 0),
            last = Math.Min(top + Block, size - 1);
        var pos = new Vector4[(last - first + 1) * size];
        for (int row = first; row <= last; row++)
        for (int col = 0; col < size; col++)
            pos[(row - first) * size + col] = _fine.Texel(face, row, col) * _r[(face * size + row) * size + col];

        var steps = _fine.MeshSteps(_meshEdge - 1);
        for (int row = top; row < top + Block; row++)
        {
            int up = (Math.Max(row - 1, 0) - first) * size,
                here = (row - first) * size,
                below = (Math.Min(row + 1, size - 1) - first) * size;
            for (int col = 0; col < size; col++)
            {
                var n = Normalize(
                    Cross(
                        pos[below + col] - pos[up + col],
                        pos[here + Math.Min(col + 1, size - 1)] - pos[here + Math.Max(col - 1, 0)]
                    )
                );
                _smallNormal[(face * half + row / 2) * half + col / 2] += n;

                var axisN = Normalize(OnMesh(_mesh.Normals, face, steps[row], steps[col]));
                var axisT = OnMesh(_mesh.Tangents, face, steps[row], steps[col]);
                axisT = Normalize(axisT - Vector4.Dot(axisT, axisN) * axisN);
                var t = Normalize(
                    new Vector4(
                        Vector4.Dot(n, axisT),
                        Vector4.Dot(n, Cross(axisN, axisT)),
                        MathF.Max(Vector4.Dot(n, axisN), 0.05f),
                        0
                    )
                );
                Normal.Pixels[Atlas(face, row, col, size)] = Pack(t * 0.5f + new Vector4(0.5f));
            }
        }
    }

    Vector4 OnMesh(Vector4[] values, int face, (int V, float W) row, (int V, float W) col)
    {
        int i = (face * _meshEdge + row.V) * _meshEdge + col.V;
        return Vector4.Lerp(
            Vector4.Lerp(values[i], values[i + 1], col.W),
            Vector4.Lerp(values[i + _meshEdge], values[i + _meshEdge + 1], col.W),
            row.W
        );
    }

    void SurfaceRow(int face, int row)
    {
        int size = _coarse.Size;
        for (int col = 0; col < size; col++)
        {
            int i = (face * size + row) * size + col;
            ref readonly var f = ref _small[i];
            var (ao, curve, slope) = Shape(face, row, col, _smallR[i], Normalize(_smallNormal[i]));
            var (tone, speckle, vein) = _field.Colour(f.Body);
            float edge = Clamp01(curve),
                hollow = Clamp01(-curve);

            // Dust slides off steep faces and boulders and collects in hollows.
            float dust = Clamp01(
                f.Dust * Smooth(0.45f, 0.12f, slope) * (1 - 0.75f * f.Boulder) + 0.5f * hollow * (1 - f.Crystal)
            );
            float mineral =
                vein * Smooth(-0.15f, 0.25f, tone) + 0.75f * edge + 0.45f * f.Fresh + 0.25f * Smooth(0.1f, 0.5f, tone);
            mineral = Clamp01(_exposed * mineral) * (1 - 0.65f * dust);
            mineral = MathF.Max(mineral, f.Crystal * Clamp01(0.45f + 0.35f * tone));

            var c = _rock * (1 + 0.32f * tone + 0.22f * speckle);
            c = Vector4.Lerp(c, _mineral, mineral);
            c = Vector4.Lerp(c, _dust * (1 + 0.15f * tone + 0.08f * speckle), 0.85f * dust);
            c *= (1 + 0.22f * curve) * (1 - 0.45f * f.Crack) * (0.72f + 0.28f * ao);

            float rough = _rough.X + (_rough.Z - _rough.X) * mineral;
            rough = Math.Clamp(rough + (_rough.Y - rough) * dust + 0.07f * speckle, 0.08f, 1);

            int at = Atlas(face, row, col, size);
            Albedo.Pixels[at] = PackSrgb(c);
            Orm.Pixels[at] = Pack(new Vector4(ao, rough, _metal * mineral, 1));
            if (Glow is not null)
                Glow.Pixels[at] = PackSrgb(GlowTone(f.Heat));
        }
    }

    /// <summary>Ambient occlusion, curvature (+ edge / - hollow) and slope, from rings of nearby surface points.</summary>
    (float Ao, float Curve, float Slope) Shape(int face, int row, int col, float r, Vector4 normal)
    {
        var u = _coarse.Texel(face, row, col);
        var pos = u * r;
        var side = Normalize(Cross(u, MathF.Abs(u.Y) < 0.9f ? new Vector4(0, 1, 0, 0) : new Vector4(1, 0, 0, 0)));
        var up = Cross(u, side);
        float shade = 0,
            bendNear = 0,
            bendFar = 0;
        var tilt = Vector4.Zero;
        for (int a = 0; a < Azimuths; a++)
        {
            var way = Ways[a].X * side + Ways[a].Y * up;
            float horizon = 0;
            for (int k = 0; k < Rings.Length; k++)
            {
                float ring = Rings[k];
                var v = Normalize(u + ring * way);
                float there = _smallR[_coarse.Locate(v)];
                var step = v * there - pos;
                float rise = Vector4.Dot(step, normal) / step.Length();
                horizon = MathF.Max(horizon, rise * (1 - 0.8f * ring / Rings[^1]));
                if (k == 1)
                    bendNear -= rise / Azimuths;
                else if (k == 3)
                    bendFar -= rise / Azimuths;
                else if (k == TiltRing)
                    tilt += there / (ring * Azimuths / 2) * way;
            }
            shade += horizon <= 0 ? 0 : MathF.Pow(horizon, 1.3f) / Azimuths;
        }
        float curve = Math.Clamp(3 * bendNear, -1, 1) * 0.5f + Math.Clamp(3 * bendFar - 0.1f, -1, 1) * 0.5f;
        return (Math.Clamp(1 - 1.25f * shade, 0.06f, 1), curve, 1 - Clamp01(Vector4.Dot(normal, Normalize(u - tilt / r))));
    }

    static readonly Vector2[] Ways =
    [
        .. Enumerable
            .Range(0, Azimuths)
            .Select(a => new Vector2(
                MathF.Cos(a * 2 * MathF.PI / Azimuths + 0.3f),
                MathF.Sin(a * 2 * MathF.PI / Azimuths + 0.3f)
            )),
    ];

    /// <summary>Light of molten rock (linear): dull red at the edges, orange, then yellow where it is hottest.</summary>
    static Vector4 GlowTone(float heat)
    {
        for (int i = 1; i < GlowStops.Length; i++)
            if (heat <= GlowStops[i].At)
                return Vector4.Lerp(
                    GlowStops[i - 1].Tone,
                    GlowStops[i].Tone,
                    (heat - GlowStops[i - 1].At) / (GlowStops[i].At - GlowStops[i - 1].At)
                );
        return GlowStops[^1].Tone;
    }

    static readonly (float At, Vector4 Tone)[] GlowStops =
    [
        (0, default),
        (0.16f, new(0.070f, 0.007f, 0, 0)),
        (0.45f, new(0.50f, 0.055f, 0.002f, 0)),
        (0.75f, new(0.95f, 0.19f, 0.010f, 0)),
        (1, new(1, 0.38f, 0.045f, 0)),
    ];

    static uint Pack(Vector4 v)
    {
        v = Vector4.Clamp(v * 255 + new Vector4(0.5f), Vector4.Zero, new Vector4(255));
        return (uint)v.X | (uint)v.Y << 8 | (uint)v.Z << 16 | 0xFF000000;
    }

    static uint PackSrgb(Vector4 c) => Pack(new Vector4(Srgb(c.X), Srgb(c.Y), Srgb(c.Z), 1));

    static float Srgb(float c)
    {
        c = Clamp01(c);
        return c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1 / 2.4f) - 0.055f;
    }
}
