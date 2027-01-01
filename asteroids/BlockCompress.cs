using System.Buffers.Binary;
using System.Numerics;

namespace StellarAllegiance.Asteroids;

/// <summary>Compresses a map and its mipmaps for the graphics card: BC5 for normals, BC7 (mode 6 only) for the rest.</summary>
public static class BlockCompress
{
    /// <summary>All mipmap levels, largest first, laid out as Godot's Image expects a compressed texture.</summary>
    public static byte[] WithMipmaps(Map map, bool normals, ParallelOptions? limits = null)
    {
        limits ??= new ParallelOptions();
        var levels = new List<Map> { map };
        while (levels[^1] is not { Width: 1, Height: 1 })
            levels.Add(Halve(levels[^1], normals, limits));
        var offsets = new int[levels.Count];
        int total = 0;
        for (int i = 0; i < levels.Count; i++)
        {
            offsets[i] = total;
            total += (levels[i].Width + 3) / 4 * ((levels[i].Height + 3) / 4) * 16;
        }
        var data = new byte[total];
        for (int i = 0; i < levels.Count; i++)
        {
            var level = levels[i];
            int offset = offsets[i],
                across = (level.Width + 3) / 4;
            Parallel.For(0, (level.Height + 3) / 4, limits, by =>
            {
                Span<uint> texels = stackalloc uint[16];
                for (int bx = 0; bx < across; bx++)
                {
                    for (int t = 0; t < 16; t++)
                        texels[t] = level.Pixels[
                            Math.Min(by * 4 + t / 4, level.Height - 1) * level.Width
                                + Math.Min(bx * 4 + t % 4, level.Width - 1)
                        ];
                    var block = data.AsSpan(offset + (by * across + bx) * 16, 16);
                    if (normals)
                    {
                        Bc4(texels, 0, block);
                        Bc4(texels, 8, block[8..]);
                    }
                    else
                        Bc7(texels, block);
                }
            });
        }
        return data;
    }

    static Map Halve(Map from, bool normals, ParallelOptions limits)
    {
        var to = new Map(Math.Max(1, from.Width / 2), Math.Max(1, from.Height / 2));
        Parallel.For(0, to.Height, limits, y =>
        {
            int y0 = Math.Min(2 * y, from.Height - 1) * from.Width,
                y1 = Math.Min(2 * y + 1, from.Height - 1) * from.Width;
            for (int x = 0; x < to.Width; x++)
            {
                int x0 = Math.Min(2 * x, from.Width - 1),
                    x1 = Math.Min(2 * x + 1, from.Width - 1);
                var v =
                    (
                        Unpack(from.Pixels[y0 + x0])
                        + Unpack(from.Pixels[y0 + x1])
                        + Unpack(from.Pixels[y1 + x0])
                        + Unpack(from.Pixels[y1 + x1])
                    ) / 4;
                if (normals)
                    v = (RockMath.Normalize(v - new Vector4(127.5f)) + Vector4.One) * 127.5f;
                v += new Vector4(0.5f);
                to.Pixels[y * to.Width + x] = (uint)v.X | (uint)v.Y << 8 | (uint)v.Z << 16 | 0xFF000000;
            }
        });
        return to;
    }

    /// <summary>The three colour bytes. Alpha is always opaque, and W holds 127.5 so that a normal has none.</summary>
    static Vector4 Unpack(uint p) => new(p & 255, p >> 8 & 255, p >> 16 & 255, 127.5f);

    /// <summary>One channel: two end values and the six steps between them.</summary>
    static void Bc4(ReadOnlySpan<uint> texels, int shift, Span<byte> block)
    {
        int low = 255,
            high = 0;
        foreach (uint t in texels)
        {
            int v = (int)(t >> shift & 255);
            (low, high) = (Math.Min(low, v), Math.Max(high, v));
        }
        ulong bits = (uint)high | (uint)low << 8;
        if (high > low)
        {
            int range = high - low;
            for (int i = 0; i < 16; i++)
            {
                int step = ((high - (int)(texels[i] >> shift & 255)) * 14 + range) / (2 * range); // 0 = high, 7 = low
                bits |=
                    (ulong)
                        (uint)(
                            step switch
                            {
                                0 => 0,
                                7 => 1,
                                _ => step + 1,
                            }
                        ) << (16 + 3 * i);
            }
        }
        BinaryPrimitives.WriteUInt64LittleEndian(block, bits);
    }

    /// <summary>One line through the block's colours with 16 steps on it.</summary>
    static void Bc7(ReadOnlySpan<uint> texels, Span<byte> block)
    {
        Span<Vector3> c = stackalloc Vector3[16];
        Span<int> index = stackalloc int[16];
        var mean = Vector3.Zero;
        for (int i = 0; i < 16; i++)
            mean += c[i] = new Vector3(texels[i] & 255, texels[i] >> 8 & 255, texels[i] >> 16 & 255);
        mean /= 16;

        // the direction in which the colours vary most
        Vector3 xs = default,
            ys = default,
            zs = default;
        foreach (var v in c)
        {
            var d = v - mean;
            xs += d * d.X;
            ys += d * d.Y;
            zs += d * d.Z;
        }
        var axis =
            xs.X >= ys.Y && xs.X >= zs.Z ? xs
            : ys.Y >= zs.Z ? ys
            : zs;
        for (int i = 0; i < 4 && axis.LengthSquared() > 1e-6f; i++)
        {
            axis /= axis.Length();
            axis = axis.X * xs + axis.Y * ys + axis.Z * zs;
        }
        axis = axis.LengthSquared() > 1e-6f ? Vector3.Normalize(axis) : Vector3.Zero;
        float low = 0,
            high = 0;
        foreach (var v in c)
        {
            float t = Vector3.Dot(v - mean, axis);
            (low, high) = (MathF.Min(low, t), MathF.Max(high, t));
        }

        var (a, b) = (Quantize(mean + axis * low), Quantize(mean + axis * high));
        Assign(c, a, b, index);

        // move the ends to where they fit the chosen steps best
        float aa = 0,
            ab = 0,
            bb = 0;
        Vector3 ca = default,
            cb = default;
        for (int i = 0; i < 16; i++)
        {
            float w = Weights[index[i]] / 64f,
                v = 1 - w;
            aa += v * v;
            ab += v * w;
            bb += w * w;
            ca += v * c[i];
            cb += w * c[i];
        }
        float det = aa * bb - ab * ab;
        if (det > 1e-4f)
        {
            (a, b) = (Quantize((ca * bb - cb * ab) / det), Quantize((cb * aa - ca * ab) / det));
            Assign(c, a, b, index);
        }

        if (index[0] >= 8) // the first index has no room for its top bit
        {
            (a, b) = (b, a);
            for (int i = 0; i < 16; i++)
                index[i] = 15 - index[i];
        }
        UInt128 bits = 1u << 6;
        int at = 7;
        Write(ref bits, ref at, a.R, 7);
        Write(ref bits, ref at, b.R, 7);
        Write(ref bits, ref at, a.G, 7);
        Write(ref bits, ref at, b.G, 7);
        Write(ref bits, ref at, a.B, 7);
        Write(ref bits, ref at, b.B, 7);
        Write(ref bits, ref at, 127, 7); // opaque, with both shared low bits set
        Write(ref bits, ref at, 127, 7);
        Write(ref bits, ref at, 3, 2);
        for (int i = 0; i < 16; i++)
            Write(ref bits, ref at, index[i], i == 0 ? 3 : 4);
        BinaryPrimitives.WriteUInt128LittleEndian(block, bits);
    }

    static readonly int[] Weights = [0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64];

    static void Write(ref UInt128 bits, ref int at, int value, int count)
    {
        bits |= (UInt128)(uint)value << at;
        at += count;
    }

    static (int R, int G, int B) Quantize(Vector3 v)
    {
        v = Vector3.Clamp(v / 2, Vector3.Zero, new Vector3(127)); // value = 2 * bits + 1
        return ((int)v.X, (int)v.Y, (int)v.Z);
    }

    static void Assign(ReadOnlySpan<Vector3> c, (int R, int G, int B) a, (int R, int G, int B) b, Span<int> index)
    {
        var from = new Vector3(a.R, a.G, a.B) * 2 + Vector3.One;
        var line = new Vector3(b.R - a.R, b.G - a.G, b.B - a.B) * 2;
        float length = line.LengthSquared();
        line = length > 0 ? line * (15 / length) : Vector3.Zero;
        for (int i = 0; i < 16; i++)
            index[i] = Math.Clamp((int)(Vector3.Dot(c[i] - from, line) + 0.5f), 0, 15);
    }
}
