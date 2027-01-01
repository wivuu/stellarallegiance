using System.Numerics;
using System.Text.Json;
using static StellarAllegiance.Asteroids.RockMath;

namespace StellarAllegiance.Asteroids;

/// <summary>What the material needs to know about one point of the surface.</summary>
public struct Signals
{
    public float R,
        Dust,
        Fresh,
        Crack,
        Boulder,
        Crystal,
        Heat;

    /// <summary>The point on the cratered body, before rock relief. Colour noise is sampled here.</summary>
    public Vector4 Body;
}

/// <summary>
/// A rock's shape as a radius over direction, with no overhangs. The mesh and every texel sample this one field,
/// so they always line up. It is built in the order a real rock is: body, craters, chipped rock with cracks and
/// layers, dust, loose boulders; uranium then opens its crust over lava.
///
/// Relief shrinks with scale, so large forms carry the shading. If fine grain is ever made as steep as they are,
/// it hides them and every rock turns into the same noise pattern.
///
/// Changing anything here, noise layer numbers included, changes every shipped rock: its textures would no longer
/// fit its mesh.
/// </summary>
public sealed class RockField
{
    static readonly float[] ChipScales = [3.2f, 8.5f, 23f];
    static readonly float[] BoulderScales = [7f, 17f, 42f];
    const float CraterReach = 2.4f;

    readonly Noise _noise;
    readonly string _shape;

    // body
    readonly Vector4 _axes,
        _neckDir,
        _rotX,
        _rotY,
        _rotZ;
    readonly float _lumpiness,
        _neckDepth;
    readonly Vector4[] _lobeDir = [],
        _planeDir = [],
        _biteCentre = [],
        _crystalAxis = [],
        _crystalDir = [];
    readonly float[] _lobeAmp = [],
        _lobeSharp = [],
        _planeDist = [],
        _biteRadius = [],
        _crystalDist = [];

    // craters
    readonly Vector4[] _craterDir;
    readonly float[] _craterSize,
        _craterDepth,
        _craterAge;

    // rock
    readonly float[] _chips,
        _chipsInDust,
        _cover;
    readonly float _crack,
        _layers,
        _lava,
        _layerCount,
        _grain,
        _dust,
        _boulderHeight;
    readonly Vector4 _layerDir;

    public bool HasLava => _lava > 0;

    /// <param name="p">The contents of a .rock.json file, see <see cref="RockRecipe"/>.</param>
    public RockField(JsonElement p)
    {
        _shape = p.GetProperty("shape").GetString()!;
        var n = p.GetProperty("noise");
        _noise = new Noise(
            [.. n.GetProperty("perm").EnumerateArray().Select(x => x.GetInt32())],
            n.Floats("vec"),
            n.Floats("point"),
            n.Floats("value"),
            n.Floats("offset")
        );

        var b = p.GetProperty("body");
        _axes = b.Vector("axes");
        // direction * matrix, so keep its columns
        var rot = b.Floats("rot");
        (_rotX, _rotY, _rotZ) = (Column(0), Column(1), Column(2));
        switch (_shape)
        {
            case "rubble":
                (_lumpiness, _neckDepth, _neckDir) = (b.Float("lumpiness"), b.Float("neck_depth"), b.Vector("neck_dir"));
                (_lobeDir, _lobeAmp, _lobeSharp) = (b.Vectors("lobe_dir"), b.Floats("lobe_amp"), b.Floats("lobe_sharp"));
                break;
            case "fractured":
                (_planeDir, _planeDist) = (b.Vectors("plane_dir"), b.Floats("plane_dist"));
                (_biteCentre, _biteRadius) = (b.Vectors("bite_centre"), b.Floats("bite_radius"));
                break;
            default:
                (_crystalAxis, _crystalDir, _crystalDist) = (
                    b.Vectors("crystal_axis"),
                    b.Vectors("crystal_dir"),
                    b.Floats("crystal_dist")
                );
                break;
        }

        var c = p.GetProperty("craters");
        (_craterDir, _craterSize, _craterDepth, _craterAge) = (
            c.Vectors("dir"),
            c.Floats("size"),
            c.Floats("depth"),
            c.Floats("age")
        );

        var r = p.GetProperty("rock");
        (_chips, _chipsInDust, _cover) = (r.Floats("chips"), r.Floats("chips_in_dust"), r.Floats("boulder_cover"));
        (_crack, _layers, _lava, _grain) = (r.Float("crack"), r.Float("layers"), r.Float("lava"), r.Float("grain"));
        (_layerCount, _layerDir) = (r.Float("layer_count"), r.Vector("layer_dir"));
        (_dust, _boulderHeight) = (r.Float("dust"), r.Float("boulder_height"));

        Vector4 Column(int k) => new(rot[k], rot[3 + k], rot[6 + k], 0);
    }

    /// <summary>The craters that can reach any direction within <paramref name="spread"/> radians of <paramref name="centre"/>.</summary>
    public int[] CratersNear(Vector4 centre, float spread) =>
        [
            .. Enumerable
                .Range(0, _craterDir.Length)
                .Where(k =>
                    MathF.Acos(Math.Clamp(Vector4.Dot(_craterDir[k], centre), -1, 1)) < spread + CraterReach * _craterSize[k]
                ),
        ];

    public Signals Evaluate(Vector4 u, ReadOnlySpan<int> craters)
    {
        var (r, crystal) = Body(u);
        var (fresh, floor) = Craters(u, craters, crystal, ref r);

        var pos = u * r;
        float patches = Smooth(-0.25f, 0.35f, _noise.Fbm(u * 2.2f, 15, 4));
        float dust = Clamp01(MathF.Max(floor, patches * _dust)) * (1 - crystal);
        float bare = 1 - dust;

        var warped = pos + 0.05f * _noise.Warp(pos * 5, 18, 3, 3);
        float relief = 0;
        for (int k = 0; k < 3; k++)
        {
            float keep = _chipsInDust[k];
            relief += _chips[k] * _noise.Chips(warped * ChipScales[k], 27 + k) * (keep + (1 - keep) * bare);
        }

        float line = 1 - 2 * MathF.Abs(_noise.Gradient(warped * 3.1f, 30));
        float crack = line <= 0.93f ? 0 : Smooth(0.93f, 1, line) * Smooth(-0.1f, 0.3f, _noise.Gradient(pos * 2, 31)) * bare;
        relief -= _crack * crack;

        if (_layers > 0)
        {
            float band = Vector4.Dot(warped, _layerDir) * _layerCount + 1.3f * _noise.Fbm(pos * 1.7f, 32, 2);
            band -= MathF.Floor(band);
            float shown = Smooth(-0.05f, 0.4f, _noise.Gradient(pos * 1.5f, 34));
            relief += _layers * (Smooth(0, 0.75f, band) - Smooth(0.8f, 1, band)) * bare * shown;
        }

        relief += _grain * _noise.Fbm(pos * 14, 35, 6, 0.48f) * (0.35f + 0.65f * bare);
        relief *= 1 - 0.93f * crystal;

        float boulder = 0;
        for (int k = 0; k < 3; k++)
            boulder = MathF.Max(
                boulder,
                _noise.Boulders(pos * BoulderScales[k], 42 + k, _cover[k]) / BoulderScales[k] * (0.55f + 0.6f * dust)
            );
        boulder *= _boulderHeight * (1 - crystal);

        float heat = 0;
        if (HasLava)
        {
            (float molten, heat) = Lava(pos);
            relief = relief * (1 - 0.85f * molten) - _lava * molten;
            boulder *= 1 - molten;
            dust *= 1 - molten;
        }

        return new Signals
        {
            Body = pos,
            R = r + relief + boulder,
            Dust = dust,
            Fresh = fresh,
            Crack = crack,
            Boulder = Smooth(0, 0.004f, boulder),
            Crystal = crystal,
            Heat = heat,
        };
    }

    /// <summary>Noise that only colours the rock. Smooth enough to sample once per colour texel.</summary>
    public (float Tone, float Speckle, float Vein) Colour(Vector4 pos) =>
        (
            _noise.Fbm(pos * 2.3f, 48, 5),
            _noise.Fbm(pos * 11, 53, 4),
            Smooth(0.80f, 0.97f, 1 - 2 * MathF.Abs(_noise.Fbm(pos * 2.6f, 45, 3)))
        );

    (Vector4 Warped, float Radius) Ellipsoid(Vector4 u, float amount)
    {
        var q = Normalize(u + amount * _noise.Warp(u * 1.6f, 0, 3, 3));
        var v = new Vector4(
            Vector4.Dot(q, _rotX) / _axes.X,
            Vector4.Dot(q, _rotY) / _axes.Y,
            Vector4.Dot(q, _rotZ) / _axes.Z,
            0
        );
        return (q, 1 / v.Length());
    }

    /// <summary>Radius of the rounded rock that crystals grow out of.</summary>
    internal float Host(Vector4 u) => 0.92f * Ellipsoid(u, 0.10f).Radius * (1 + 0.12f * _noise.Fbm(u * 1.6f, 9, 3));

    /// <summary>Radius of the bare silhouette, and how much of it is crystal.</summary>
    (float Radius, float Crystal) Body(Vector4 u)
    {
        if (_shape == "crystal")
        {
            float host = Host(u),
                tip = 0;
            for (int k = 0; k < _crystalAxis.Length; k++)
            {
                if (Vector4.Dot(u, _crystalAxis[k]) <= 0.3f)
                    continue; // the far side is open
                float inv = 0;
                for (int i = 12 * k; i < 12 * k + 12; i++)
                    inv = MathF.Max(inv, MathF.Max(Vector4.Dot(u, _crystalDir[i]), 1e-3f) / _crystalDist[i]);
                tip = MathF.Max(tip, 1 / inv);
            }
            return (MathF.Max(host, tip), Smooth(0, 0.02f, tip - host));
        }

        var (q, r) = Ellipsoid(u, _shape == "rubble" ? 0.16f : 0.07f);
        if (_shape == "rubble")
        {
            r *= 1 + 0.45f * _lumpiness * _noise.Fbm(u * 1.25f, 9, 3);
            for (int k = 0; k < _lobeDir.Length; k++)
                r += _lobeAmp[k] * MathF.Exp(_lobeSharp[k] * (Vector4.Dot(q, _lobeDir[k]) - 1));
            if (_neckDepth > 0)
            {
                float x = (Vector4.Dot(q, _neckDir) - 0.12f) / 0.26f;
                r *= 1 - _neckDepth * MathF.Exp(-x * x);
            }
            return (r, 0);
        }

        // a soft minimum over the planes gives slightly worn edges
        const float k60 = 60;
        float total = MathF.Exp(k60 * (1 / r - 1));
        for (int k = 0; k < _planeDir.Length; k++)
        {
            float inv = Vector4.Dot(q, _planeDir[k]) / _planeDist[k];
            if (inv > 0.5f) // the rest add nothing a float can hold
                total += MathF.Exp(k60 * (MathF.Min(inv, 2) - 1));
        }
        r = 1 / (MathF.Log(total) / k60 + 1);
        for (int k = 0; k < _biteCentre.Length; k++)
        {
            var centre = _biteCentre[k];
            float along = Vector4.Dot(q, centre),
                inside = along * along - Vector4.Dot(centre, centre) + _biteRadius[k] * _biteRadius[k];
            if (inside > 0 && along > 0)
                r = MathF.Min(r, along - MathF.Sqrt(inside));
        }
        return (r * (1 + 0.04f * _noise.Fbm(u * 1.8f, 9, 3)), 0);
    }

    (float Fresh, float Floor) Craters(Vector4 u, ReadOnlySpan<int> craters, float crystal, ref float r)
    {
        float fresh = 0,
            floor = 0,
            ragged = float.NaN;
        foreach (int k in craters)
        {
            float size = _craterSize[k],
                angle = MathF.Acos(Math.Clamp(Vector4.Dot(u, _craterDir[k]), -1, 1));
            if (angle >= CraterReach * size)
                continue;
            if (float.IsNaN(ragged))
                ragged = _noise.Fbm(u * 9, 12, 3);
            float age = _craterAge[k],
                x = angle / size * (1 + 0.13f * ragged);
            float depth = 0.30f * size * _craterDepth[k] * (1 - 0.55f * age);
            float bowl = x < 1 ? x * x - 1 : 0.08f * MathF.Exp(-2.5f * (x - 1)) * Smooth(1, 1.15f, x);
            float lip = (x - 1.02f) / (0.13f + 0.16f * age);
            r += depth * (bowl + 0.24f * MathF.Exp(-lip * lip)) * Smooth(CraterReach, 1.8f, x) * (1 - crystal);
            float erase = MathF.Min(x, 1);
            fresh = MathF.Max(fresh * erase, (1 - age) * Smooth(1.9f, 0.9f, x));
            floor = MathF.Max(floor * erase, Smooth(0.75f, 0.2f, x) * (0.4f + 0.6f * age));
        }
        return (fresh, floor);
    }

    /// <summary>Where the crust is open, and how brightly it glows there and just beside it.</summary>
    (float Molten, float Heat) Lava(Vector4 pos)
    {
        var bent = pos * 4.5f;
        var q =
            pos + 0.07f * new Vector4(_noise.Gradient(bent, 58), _noise.Gradient(bent, 59), _noise.Gradient(bent, 60), 0);
        float hot = Smooth(-0.50f, 0.25f, _noise.Fbm(pos * 1.5f, 61, 2));
        float wide = _noise.Plates(q * 2.7f, 63),
            churn = _noise.Fbm(pos * 13, 55, 3);
        float width = (0.012f + 0.070f * hot * hot) * (1 + 0.7f * churn);
        float main = (1 - Smooth(0.25f * width, width, wide)) * Smooth(0.02f, 0.35f, hot);
        float small =
            hot <= 0.45f ? 0 : (1 - Smooth(0.01f, 0.055f, _noise.Plates(q * 7.5f, 57))) * Smooth(0.45f, 0.95f, hot);
        float molten = MathF.Max(main, 0.6f * small);
        float glow =
            molten <= 0
                ? 0
                : molten
                    * (0.35f + 0.50f * hot)
                    * (1 + 0.45f * churn)
                    * (1 - 0.6f * Smooth(0.05f, 0.45f, _noise.Gradient(pos * 24, 60)));
        return (molten, Clamp01(MathF.Max(glow, 0.30f * MathF.Exp(-wide / 0.07f) * hot)));
    }
}
