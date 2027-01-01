using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Text.Json;

namespace StellarAllegiance.Asteroids;

/// <summary>Small maths shared by the field and the bake, and readers for the exported parameters.</summary>
public static class RockMath
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Clamp01(float x) => MathF.Min(MathF.Max(x, 0), 1);

    /// <summary>Also runs backwards, when <paramref name="a"/> is the larger edge.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Smooth(float a, float b, float x)
    {
        float t = Clamp01((x - a) / (b - a));
        return t * t * (3 - 2 * t);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector4 Normalize(Vector4 v) => v / MathF.Max(v.Length(), 1e-12f);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector4 Floor(Vector4 v) => Vector128.Floor(v.AsVector128()).AsVector4();

    public static Vector4 Cross(Vector4 a, Vector4 b) =>
        new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X, 0);

    public static Vector4[] Vectors(float[] flat) =>
        [.. Enumerable.Range(0, flat.Length / 3).Select(i => new Vector4(flat[3 * i], flat[3 * i + 1], flat[3 * i + 2], 0))];

    public static float Float(this JsonElement e, string name) => e.GetProperty(name).GetSingle();

    public static float[] Floats(this JsonElement e, string name) =>
        [.. e.GetProperty(name).EnumerateArray().Select(x => x.GetSingle())];

    public static Vector4 Vector(this JsonElement e, string name) => Vectors(e.Floats(name))[0];

    public static Vector4[] Vectors(this JsonElement e, string name) => Vectors(e.Floats(name));
}
