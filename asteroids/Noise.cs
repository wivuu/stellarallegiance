using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace StellarAllegiance.Asteroids;

/// <summary>Table-driven noise. The tables come from the rock's seed (see export_params.py).</summary>
public sealed class Noise
{
    readonly int[] _perm;
    readonly Vector4[] _vec;
    readonly Vector4[] _point;
    readonly float[] _value0;
    readonly float[] _value1;
    readonly Vector4[] _offset;

    public Noise(int[] perm, float[] vec, float[] point, float[] value, float[] offset)
    {
        // The lookups below are unchecked: a hash is always 0..255, and two of them add up to at most 510.
        if (
            perm.Length != 512
            || perm.Any(p => p is < 0 or > 255)
            || vec.Length != 768
            || point.Length != 768
            || value.Length != 512
        )
            throw new InvalidDataException("bad noise tables");
        _perm = perm;
        _vec = RockMath.Vectors(vec);
        _point = RockMath.Vectors(point);
        _value0 = [.. value.Where((_, i) => i % 2 == 0)];
        _value1 = [.. value.Where((_, i) => i % 2 == 1)];
        _offset = RockMath.Vectors(offset);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static T At<T>(T[] table, int i) => Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(table), i);

    /// <summary>Smooth noise, roughly in [-1, 1].</summary>
    public float Gradient(Vector4 p, int layer)
    {
        p += _offset[layer];
        var cell = RockMath.Floor(p);
        var f = p - cell;
        int x = (int)cell.X,
            y = (int)cell.Y,
            z = (int)cell.Z;
        int y0 = y & 255,
            y1 = (y + 1) & 255,
            z0 = z & 255,
            z1 = (z + 1) & 255;
        int a = At(_perm, x & 255),
            b = At(_perm, (x + 1) & 255);
        int aa = At(_perm, a + y0),
            ab = At(_perm, a + y1),
            ba = At(_perm, b + y0),
            bb = At(_perm, b + y1);
        var w = f * f * f * (f * (f * 6 - new Vector4(15)) + new Vector4(10));

        var near = new Vector4(
            Vector4.Dot(f, At(_vec, At(_perm, aa + z0))),
            Vector4.Dot(f - new Vector4(0, 1, 0, 0), At(_vec, At(_perm, ab + z0))),
            Vector4.Dot(f - new Vector4(1, 0, 0, 0), At(_vec, At(_perm, ba + z0))),
            Vector4.Dot(f - new Vector4(1, 1, 0, 0), At(_vec, At(_perm, bb + z0)))
        );
        var far = new Vector4(
            Vector4.Dot(f - new Vector4(0, 0, 1, 0), At(_vec, At(_perm, aa + z1))),
            Vector4.Dot(f - new Vector4(0, 1, 1, 0), At(_vec, At(_perm, ab + z1))),
            Vector4.Dot(f - new Vector4(1, 0, 1, 0), At(_vec, At(_perm, ba + z1))),
            Vector4.Dot(f - new Vector4(1, 1, 1, 0), At(_vec, At(_perm, bb + z1)))
        );
        var d = near + (far - near) * w.Z;
        float low = d.X + (d.Y - d.X) * w.Y,
            high = d.Z + (d.W - d.Z) * w.Y;
        return 1.6f * (low + (high - low) * w.X);
    }

    public float Fbm(Vector4 p, int layer, int octaves, float gain = 0.5f)
    {
        float total = 0,
            amp = 1,
            scale = 1;
        for (int k = 0; k < octaves; k++)
        {
            total += amp * Gradient(p * scale, layer + k);
            amp *= gain;
            scale *= 2.03f;
        }
        return total;
    }

    /// <summary>Three independent fbm fields as one vector, <paramref name="step"/> layers apart.</summary>
    public Vector4 Warp(Vector4 p, int layer, int step, int octaves) =>
        new(Fbm(p, layer, octaves), Fbm(p, layer + step, octaves), Fbm(p, layer + 2 * step, octaves), 0);

    /// <summary>Lower envelope of randomly tilted, slightly curved planes: flat faces that meet in hard creases.</summary>
    public float Chips(Vector4 p, int layer)
    {
        p += _offset[layer];
        var cell = RockMath.Floor(p);
        var f = p - cell;
        int x = (int)cell.X,
            y = (int)cell.Y,
            z = (int)cell.Z;
        float best = 9;
        for (int i = -1; i <= 1; i++)
        {
            int a = At(_perm, (x + i) & 255);
            for (int j = -1; j <= 1; j++)
            {
                int b = At(_perm, a + ((y + j) & 255));
                for (int k = -1; k <= 1; k++)
                {
                    int h = At(_perm, b + ((z + k) & 255));
                    var q = f - new Vector4(i, j, k, 0) - At(_point, h);
                    best = MathF.Min(
                        best,
                        0.75f * Vector4.Dot(q, At(_vec, (h * 7 + 3) & 255))
                            + 0.55f * Vector4.Dot(q, q)
                            + 0.25f * At(_value0, h)
                    );
                }
            }
        }
        return best - 0.35f;
    }

    /// <summary>Distance to the nearest border between irregular plates, in cells (0 on the border).</summary>
    [SkipLocalsInit]
    public float Plates(Vector4 p, int layer)
    {
        p += _offset[layer];
        var cell = RockMath.Floor(p);
        var f = p - cell;
        int x = (int)cell.X,
            y = (int)cell.Y,
            z = (int)cell.Z;
        Span<Vector4> to = stackalloc Vector4[27];
        float near = 9;
        int first = 0,
            n = 0;
        for (int i = -1; i <= 1; i++)
        {
            int a = At(_perm, (x + i) & 255);
            for (int j = -1; j <= 1; j++)
            {
                int b = At(_perm, a + ((y + j) & 255));
                for (int k = -1; k <= 1; k++, n++)
                {
                    var v = new Vector4(i, j, k, 0) + At(_point, At(_perm, b + ((z + k) & 255))) - f;
                    to[n] = v;
                    float d = Vector4.Dot(v, v);
                    if (d < near)
                        (near, first) = (d, n);
                }
            }
        }
        var centre = to[first];
        float border = 9;
        for (n = 0; n < 27; n++)
        {
            var across = to[n] - centre;
            float gap = across.Length();
            if (gap > 1e-4f)
                border = MathF.Min(border, 0.5f * Vector4.Dot(to[n] + centre, across) / gap);
        }
        return border;
    }

    /// <summary>Height of scattered, partly flattened blocks (0 where there are none).</summary>
    public float Boulders(Vector4 p, int layer, float cover)
    {
        p += _offset[layer];
        var cell = RockMath.Floor(p);
        var f = p - cell;
        int x = (int)cell.X,
            y = (int)cell.Y,
            z = (int)cell.Z;
        float top = 0;
        for (int i = -1; i <= 1; i++)
        {
            int a = At(_perm, (x + i) & 255);
            for (int j = -1; j <= 1; j++)
            {
                int b = At(_perm, a + ((y + j) & 255));
                for (int k = -1; k <= 1; k++)
                {
                    int h = At(_perm, b + ((z + k) & 255));
                    if (At(_value1, h) >= cover)
                        continue;
                    var q = f - new Vector4(i, j, k, 0) - At(_point, h);
                    float v = At(_value0, h),
                        size = 0.16f + 0.34f * v * v;
                    float lean = Vector4.Dot(q, At(_vec, (h * 5 + 1) & 255));
                    float e = MathF.Sqrt(Vector4.Dot(q, q) + 1.3f * lean * lean) / size;
                    if (e >= 1)
                        continue;
                    e = MathF.Max(e, 1.25f * MathF.Abs(Vector4.Dot(q, At(_vec, (h * 11 + 7) & 255))) / size + 0.25f);
                    if (e < 1)
                        top = MathF.Max(top, size * MathF.Sqrt(1 - e * e));
                }
            }
        }
        return top;
    }
}
