using System;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;

// Everything that shapes one sector's gas. Value-equal looks share one baked cubemap (NebulaBaker).
// What only scales the finished sky (intensity, star brightness) is deliberately not in here, so
// changing it never needs a new bake.
public readonly record struct NebulaLook(
    NebulaStyle Style,
    ulong Seed,
    Color ColorA,
    Color ColorB,
    Vector3 SunDir,
    Vector3 CloudDir, // zero = the seed decides
    float Size
);

// The layout the seed draws for a look: where the clouds, their stars and the dust band sit. Pure CPU
// maths, the same for every player. The order of the random draws is part of the look: adding or moving
// one changes every sector's sky.
public sealed class NebulaLayout
{
    public const int Clouds = 3;
    public const int MaxStars = 6;

    private static readonly float[] EmissionPower = { 1f, 0.42f, 0.45f };
    private static readonly float[] ReflectionPower = { 1f, 0.55f, 0.4f, 0.3f, 0.45f, 0.3f };

    public readonly Vector3I NoiseSeed;
    public readonly Vector4[] Cloud = new Vector4[Clouds]; // centre, w = radius
    public readonly int StarCount;
    public readonly Vector4[] Star = new Vector4[MaxStars]; // position, w = power
    public readonly float[] StarMix = new float[MaxStars]; // 0 = colour A, 1 = colour B
    public readonly Vector4[] Hero = new Vector4[MaxStars]; // the same stars as seen in the sky: direction, w = power
    public readonly Vector3[] HeroColor = new Vector3[MaxStars];
    public readonly int HeroCount;
    public readonly Vector3 BandNormal;
    public readonly Vector3 Grain;

    private ulong _state;

    public NebulaLayout(in NebulaLook look)
    {
        _state = look.Seed * 7919UL + 12345UL;
        bool emission = look.Style == NebulaStyle.Emission;
        bool reflection = look.Style == NebulaStyle.Reflection;
        NoiseSeed = new Vector3I((int)(Next() * 1e6), (int)(Next() * 1e6), (int)(Next() * 1e6));

        // Main cloud: where the map puts it, else anywhere the seed likes that is clear of the sun's glare
        // and not near a pole. The two smaller ones keep their distance from it.
        var c0 = look.CloudDir;
        if (c0 == Vector3.Zero)
            do c0 = OnSphere();
            while (c0.Dot(look.SunDir) > -0.05f || Mathf.Abs(c0.Y) > 0.45f);
        Vector3 c1;
        do c1 = OnSphere();
        while (c1.Dot(c0) > 0.1f || c1.Dot(look.SunDir) > 0.35f);
        Vector3 c2;
        do c2 = OnSphere();
        while (c2.Dot(c0) > 0.5f || c2.Dot(c1) > 0.3f);
        Vector3[] centre = { c0, c1 * 1.25f, c2 * 1.5f };
        float[] radius = { 0.56f, 0.34f, 0.3f };
        for (int i = 0; i < Clouds; i++)
            Cloud[i] = Vec4(centre[i], radius[i] * look.Size);

        var side = c0.Cross(Mathf.Abs(c0.Y) > 0.99f ? Vector3.Forward : Vector3.Up).Normalized();
        var up = side.Cross(c0).Normalized();
        Vector3 colorA = Linear(look.ColorA),
            colorB = Linear(look.ColorB);

        StarCount = emission ? 3 : MaxStars;
        HeroCount = emission || reflection ? StarCount : 0; // the dark cloud has no lights of its own
        for (int i = 0; i < StarCount; i++)
        {
            Vector3 q;
            if ((emission && i < 2) || (reflection && i < 4))
            {
                double spread =
                    (
                        i == 0 ? 0.10
                        : reflection ? 0.42
                        : 0.34
                    ) * look.Size;
                q = c0 + side * (float)((Next() - 0.5) * 2.0 * spread);
                q += up * (float)((Next() - 0.5) * 1.3 * spread);
                q += c0 * (float)(reflection ? (Next() - 0.6) * 0.16 : -0.10 - 0.08 * Next());
            }
            else
                q = centre[reflection ? 1 + i % 2 : 1] + OnSphere() * 0.05f;
            float power = emission ? EmissionPower[i] : ReflectionPower[i];
            StarMix[i] = i == 0 ? 0.85f : (float)Next();
            // Light falls off with distance squared, so a scaled cloud needs scaled stars to look as bright.
            Star[i] = Vec4(q, power * look.Size * look.Size);
            Hero[i] = Vec4(q.Normalized(), power * (emission ? 0.55f : 1f));
            var tint = colorA.Lerp(colorB, StarMix[i]);
            HeroColor[i] = (tint / Mathf.Max(1e-3f, Mathf.Max(tint.X, Mathf.Max(tint.Y, tint.Z)))).Lerp(Vector3.One, 0.72f);
        }
        BandNormal = (up * 0.85f + side * (float)((Next() - 0.5) * 1.6) + c0 * 0.05f).Normalized();
        Grain = (side + up * (float)((Next() - 0.5) * 1.4)).Normalized();
    }

    public static Vector3 Linear(Color c)
    {
        var l = c.SrgbToLinear();
        return new Vector3(l.R, l.G, l.B);
    }

    private static Vector4 Vec4(Vector3 v, float w) => new(v.X, v.Y, v.Z, w);

    private Vector3 OnSphere()
    {
        double y = Next() * 2.0 - 1.0;
        double t = Next() * Math.Tau;
        double r = Math.Sqrt(1.0 - y * y);
        return new Vector3((float)(r * Math.Cos(t)), (float)y, (float)(r * Math.Sin(t)));
    }

    private double Next() => Next(ref _state);

    // splitmix64, 0 to 1.
    public static double Next(ref ulong state)
    {
        ulong z = state += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        z ^= z >> 31;
        return (z >> 11) / 9007199254740992.0;
    }
}
