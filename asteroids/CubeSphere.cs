using System.Numerics;
using static StellarAllegiance.Asteroids.RockMath;

namespace StellarAllegiance.Asteroids;

/// <summary>
/// Cube-sphere layout shared by the mesh and every texture: six equal faces in a 3x2 atlas. Unlike latitude and
/// longitude there are no poles, so nothing pinches. Each face carries a gutter, whose texels are evaluated just past
/// the face's edge, so filtering and mipmaps never pull in an unrelated face.
/// </summary>
public sealed class CubeSphere
{
    static readonly Vector4 X = new(1, 0, 0, 0),
        Y = new(0, 1, 0, 0),
        Z = new(0, 0, 1, 0);

    // (centre, image-right, image-down)
    static readonly (Vector4 C, Vector4 A, Vector4 B)[] Faces =
    [
        (Z, X, -Y),
        (X, -Z, -Y),
        (-Z, -X, -Y),
        (-X, Z, -Y),
        (Y, X, Z),
        (-Y, X, -Z),
    ];

    /// <summary>Which way the image runs to the right on a face.</summary>
    public static Vector4 Right(int face) => Faces[face].A;

    /// <summary>Direction of a point on a face, its two angles given as tangents.</summary>
    public static Vector4 Direction(int face, float right, float down) =>
        Normalize(Faces[face].C + right * Faces[face].A + down * Faces[face].B);

    readonly float[] _tan;
    readonly int _gutter;

    public int Size { get; }

    public CubeSphere(int size)
    {
        (Size, _gutter) = (size, size / 64);
        _tan =
        [
            .. Enumerable
                .Range(0, size)
                .Select(i => (float)Math.Tan(((i + 0.5 - _gutter) / (size - 2 * _gutter) - 0.5) * Math.PI / 2)),
        ];
    }

    public Vector4 Texel(int face, int row, int col) => Direction(face, _tan[col], _tan[row]);

    /// <summary>Index (face, row, column) of the texel nearest to a direction.</summary>
    public int Locate(Vector4 u)
    {
        float x = MathF.Abs(u.X),
            y = MathF.Abs(u.Y),
            z = MathF.Abs(u.Z);
        int face =
            x >= y && x >= z ? (u.X > 0 ? 1 : 3)
            : y >= z ? (u.Y > 0 ? 4 : 5)
            : (u.Z > 0 ? 0 : 2);
        var (right, down, depth) = face switch
        {
            0 => (u.X, -u.Y, z),
            1 => (-u.Z, -u.Y, x),
            2 => (-u.X, -u.Y, z),
            3 => (u.Z, -u.Y, x),
            4 => (u.X, u.Z, y),
            _ => (u.X, -u.Z, y),
        };
        return (face * Size + Nearest(down / depth)) * Size + Nearest(right / depth);
    }

    int Nearest(float slope) =>
        Math.Clamp((int)(_gutter + (Arctan(slope) * (2 / MathF.PI) + 0.5f) * (Size - 2 * _gutter)), 0, Size - 1);

    /// <summary>arctan on [-1, 1], within 0.00001 radians: a hundredth of a texel.</summary>
    static float Arctan(float x)
    {
        float q = x * x;
        return x
            * (
                0.99997726f
                + q * (-0.33262347f + q * (0.19354346f + q * (-0.11643287f + q * (0.05265332f + q * -0.01172120f))))
            );
    }

    /// <summary>For each texel of a face edge: the mesh vertex before it, and the weight of the next one.</summary>
    public (int Vertex, float Weight)[] MeshSteps(int segments) =>
        [
            .. Enumerable
                .Range(0, Size)
                .Select(i =>
                {
                    double x = (i + 0.5 - _gutter) / (Size - 2 * _gutter) * segments;
                    int v = Math.Clamp((int)Math.Floor(x), 0, segments - 1);
                    return (v, (float)(x - v));
                }),
        ];
}
