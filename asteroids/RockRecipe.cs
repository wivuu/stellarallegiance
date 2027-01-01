using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using static StellarAllegiance.Asteroids.RockMath;

namespace StellarAllegiance.Asteroids;

/// <summary>
/// What to make a new rock from. <see cref="Create"/> rolls the dice once and writes every result down as the rock's
/// .rock.json, which is all that the mesh and the textures are made from. So a shipped rock never depends on a random
/// generator, and its numbers can be edited by hand.
/// </summary>
public sealed record RockRecipe(uint Seed, string Kind)
{
    public float Radius { get; init; } = 20;

    /// <summary>Rubble: number of broad lumps.</summary>
    public int Lobes { get; init; } = 7;

    /// <summary>Rubble: how uneven the body is.</summary>
    public float Lumpiness { get; init; } = 0.35f;

    /// <summary>Fractured: break planes. Crystal: number of crystal pairs.</summary>
    public int Facets { get; init; } = 14;

    /// <summary>Fractured: concave bites.</summary>
    public int Gouges { get; init; } = 5;

    public int? Craters { get; init; }

    /// <summary>Loose boulders: 240 is normal cover.</summary>
    public int Rocks { get; init; } = 240;

    /// <summary>Loose boulder height: 0.05 is normal.</summary>
    public float RockAmp { get; init; } = 0.05f;

    /// <summary>Fine grain: 0.05 is normal.</summary>
    public float Roughness { get; init; } = 0.05f;

    /// <summary>Brightness.</summary>
    public float Value { get; init; } = 1;

    public static IEnumerable<string> Kinds => Materials.Keys;

    /// <summary>
    /// Tones are linear, so keep them low or rocks read washed out. Rock is the bare host; dust the fines in hollows;
    /// mineral the fresh faces, worn edges, veins and crystals, and it carries the class colour hardest. Rough is the
    /// roughness of those three, Metal the metalness of the mineral, Exposed how much mineral shows.
    /// </summary>
    sealed record Material(
        string Shape,
        Vector3 Rock,
        Vector3 Dust,
        Vector3 Mineral,
        Vector3 Rough,
        float Metal,
        float Exposed
    );

    static readonly Dictionary<string, Material> Materials = new()
    {
        ["carbonaceous"] = new(
            "rubble",
            new(0.030f, 0.043f, 0.074f),
            new(0.050f, 0.066f, 0.100f),
            new(0.085f, 0.125f, 0.210f),
            new(0.86f, 0.96f, 0.60f),
            0,
            0.25f
        ),
        ["stony"] = new(
            "fractured",
            new(0.150f, 0.200f, 0.135f),
            new(0.225f, 0.275f, 0.190f),
            new(0.420f, 0.520f, 0.370f),
            new(0.78f, 0.93f, 0.45f),
            0,
            0.45f
        ),
        ["metallic"] = new(
            "fractured",
            new(0.240f, 0.235f, 0.230f),
            new(0.170f, 0.155f, 0.140f),
            new(0.560f, 0.560f, 0.590f),
            new(0.55f, 0.88f, 0.30f),
            0.9f,
            0.80f
        ),
        ["uranium"] = new(
            "fractured",
            new(0.140f, 0.044f, 0.010f),
            new(0.250f, 0.086f, 0.018f),
            new(0.460f, 0.135f, 0.018f),
            new(0.70f, 0.95f, 0.45f),
            0,
            0.40f
        ),
        ["helium3"] = new(
            "crystal",
            new(0.075f, 0.140f, 0.170f),
            new(0.170f, 0.300f, 0.345f),
            new(0.300f, 0.620f, 0.700f),
            new(0.70f, 0.88f, 0.16f),
            0,
            0.40f
        ),
        ["regolith"] = new(
            "rubble",
            new(0.060f, 0.049f, 0.039f),
            new(0.098f, 0.080f, 0.062f),
            new(0.135f, 0.115f, 0.092f),
            new(0.90f, 0.98f, 0.80f),
            0,
            0.15f
        ),
    };

    /// <summary>The text of the rock's .rock.json.</summary>
    public string Create()
    {
        if (!Materials.TryGetValue(Kind, out var material))
            throw new ArgumentException($"unknown kind '{Kind}', expected one of: {string.Join(", ", Kinds)}");
        var dice = new Dice(Seed);
        bool rubble = material.Shape == "rubble";
        int[] perm = dice.Shuffled(256);
        var rock = new JsonObject
        {
            ["recipe"] = new JsonObject
            {
                ["seed"] = Seed,
                ["kind"] = Kind,
                ["radius"] = Radius,
                ["lobes"] = Lobes,
                ["lumpiness"] = Lumpiness,
                ["facets"] = Facets,
                ["gouges"] = Gouges,
                ["craters"] = Craters,
                ["rocks"] = Rocks,
                ["rock_amp"] = RockAmp,
                ["roughness"] = Roughness,
                ["value"] = Value,
            },
            ["shape"] = material.Shape,
            ["radius"] = Radius,
            ["noise"] = new JsonObject
            {
                ["perm"] = new JsonArray([.. perm.Concat(perm).Select(i => (JsonNode)i)]),
                ["vec"] = List(dice.Directions(256)),
                ["point"] = List(dice.Many(768, 0, 1)),
                ["value"] = List(dice.Many(512, 0, 1)),
                ["offset"] = List(dice.Many(192, 0, 200)), // one independent region of noise per layer
            },
            ["body"] = Body(dice, material.Shape),
            ["craters"] = CraterList(dice, Craters ?? (rubble ? 150 : 26), rubble ? 0.40f : 0.24f),
            ["rock"] = new JsonObject
            {
                ["chips"] = material.Shape switch
                {
                    "rubble" => List(0.050f, 0.024f, 0.012f),
                    "fractured" => List(0.070f, 0.042f, 0.017f),
                    _ => List(0.060f, 0.030f, 0.014f),
                },
                ["chips_in_dust"] = rubble ? List(0.35f, 0.15f, 0.10f) : List(0.60f, 0.35f, 0.20f),
                ["crack"] = rubble ? 0.010f : 0.022f,
                ["layers"] = Kind == "stony" ? 0.011f : 0,
                ["lava"] = Kind == "uranium" ? 0.024f : 0, // how deep the molten gaps lie
                ["layer_dir"] = List(dice.Directions(1)),
                ["layer_count"] = dice.Next(6, 10),
                ["grain"] = 0.012f * Roughness / 0.05f,
                ["dust"] = rubble ? 0.85f : 0.35f,
                ["boulder_cover"] = List([
                    .. new[] { 0.10f, 0.22f, 0.34f }.Select(c => c * (rubble ? 1 : 0.4f) * Rocks / 240),
                ]),
                ["boulder_height"] = 0.85f * MathF.Pow(RockAmp / 0.05f, 0.4f), // gentle: tall blocks become thorns
            },
            ["colour"] = Colour(dice, material),
        };
        if (material.Shape == "crystal")
            GrowCrystals(dice, rock);
        return Layout(rock);
    }

    JsonObject Body(Dice dice, string shape)
    {
        // Let the break planes, not the ellipsoid, set the outline of a fractured rock.
        float scale = shape == "fractured" ? 1.12f : 1;
        var body = new JsonObject
        {
            ["axes"] = List(scale, scale * dice.Next(0.76f, 0.92f), scale * dice.Next(0.66f, 0.84f)),
            ["rot"] = List(dice.Rotation()),
        };
        if (shape == "rubble")
        {
            body["lumpiness"] = Lumpiness;
            body["lobe_dir"] = List(dice.Directions(Lobes));
            body["lobe_amp"] = List([.. dice.Many(Lobes, -0.6f, 1).Select(a => 0.55f * Lumpiness * a)]);
            body["lobe_sharp"] = List(dice.Many(Lobes, 2, 7));
            body["neck_dir"] = List(dice.Directions(1));
            // Shallow enough that the convex collision hull still follows the waist.
            body["neck_depth"] = dice.Next(0, 1) < 0.5f ? dice.Next(0.12f, 0.26f) : 0;
        }
        else if (shape == "fractured")
        {
            body["plane_dir"] = List(dice.SpreadDirections(Facets));
            body["plane_dist"] = List(dice.Many(Facets, 0.60f, 0.90f));
            // A bite is a sphere outside the rock; the rock stops where a ray enters it.
            float[] size = dice.Many(Gouges, 0.45f, 1.1f),
                gap = dice.Many(Gouges, 0.58f, 0.74f);
            body["bite_centre"] = List([.. dice.SpreadDirections(Gouges).Select((d, i) => d * (size[i] + gap[i]))]);
            body["bite_radius"] = List(size);
        }
        else
        {
            foreach (string name in (ReadOnlySpan<string>)["crystal_axis", "crystal_dir", "crystal_dist"])
                body[name] = new JsonArray();
        }
        return body;
    }

    /// <summary>Pairs of crystals, a main one and a smaller one leaning beside it. They only just break the surface:
    /// the rock carries the shape, and the convex collision hull has no space between tips to bridge.</summary>
    void GrowCrystals(Dice dice, JsonObject rock)
    {
        using var bare = JsonDocument.Parse(rock.ToJsonString());
        var ground = new RockField(bare.RootElement);
        var main = dice.SpreadDirections(Facets);
        var lean = dice.Directions(Facets).Select((d, i) => Normalize(main[i] + 0.30f * d));
        Vector4[] axes = [.. main, .. lean];
        List<Vector4> faces = [];
        List<float> dists = [];
        for (int i = 0; i < axes.Length; i++)
        {
            var a = axes[i];
            float big = i < Facets ? dice.Next(0.7f, 1) : dice.Next(0.35f, 0.65f),
                floor = ground.Host(a);
            var side = Normalize(Cross(a, dice.Directions(1)[0]));
            var other = Cross(a, side);
            float width = 0.11f * big,
                length = floor + 0.065f * big * dice.Next(0.7f, 1);
            for (int k = 0; k < 6; k++)
            {
                var (sin, cos) = MathF.SinCos(k * MathF.PI / 3);
                var n = cos * side + sin * other;
                var tip = Normalize(n + dice.Next(1.1f, 1.7f) * a); // uneven pyramid tip
                faces.AddRange([Normalize(n + 0.10f * a), tip]); // the wall tapers slightly
                dists.AddRange([width * dice.Next(0.85f, 1.15f) + 0.10f * floor, length * Vector4.Dot(tip, a)]);
            }
        }
        var body = rock["body"]!;
        body["crystal_axis"] = List(axes);
        body["crystal_dir"] = List([.. faces]);
        body["crystal_dist"] = List([.. dists]);
    }

    /// <summary>Many small craters and few large ones, sorted so that the small land on top of the big.</summary>
    static JsonObject CraterList(Dice dice, int count, float largest) =>
        new()
        {
            ["dir"] = List(dice.Directions(count)),
            ["size"] = List([
                .. dice.Many(count, 0, 1)
                    .Select(x => MathF.Min(0.035f * MathF.Pow(x + 1e-3f, -1 / 1.9f), largest))
                    .OrderDescending(),
            ]),
            ["depth"] = List(dice.Many(count, 0.35f, 1)),
            ["age"] = List(dice.Many(count, 0, 1)),
        };

    JsonObject Colour(Dice dice, Material m)
    {
        // Colour tells players what a rock holds, so resource kinds only vary in brightness. Regolith, the common
        // filler, also leans grey, tan or olive, which breaks up a field of clones.
        var (spread, warmth, greenness) = Kind switch
        {
            "regolith" => (0.18f, 0.08f, 0.05f),
            "metallic" => (0.22f, 0.16f, 0.09f),
            _ => (0.10f, 0f, 0f),
        };
        float warm = dice.Next(-warmth, warmth),
            green = dice.Next(-greenness, greenness);
        var gain = dice.Next(1 - spread, 1 + spread) * Value * (Vector3.One + new Vector3(warm, green, -warm));
        return new JsonObject
        {
            ["rock"] = Tone(m.Rock),
            ["dust"] = Tone(m.Dust),
            ["mineral"] = Tone(m.Mineral),
            ["rough"] = List(m.Rough.X, m.Rough.Y, m.Rough.Z),
            ["metal"] = m.Metal,
            ["exposed"] = m.Exposed,
        };

        JsonArray Tone(Vector3 tone)
        {
            tone = Vector3.Clamp(tone * gain, new Vector3(0.005f), new Vector3(0.95f));
            return List(tone.X, tone.Y, tone.Z);
        }
    }

    static JsonArray List(params float[] values) => new([.. values.Select(v => (JsonNode)v)]);

    static JsonArray List(Vector4[] values) => List([.. values.SelectMany(v => new[] { v.X, v.Y, v.Z })]);

    /// <summary>One line per value, so that a change to a rock reads well in a diff.</summary>
    static string Layout(JsonObject rock) =>
        "{\n"
        + string.Join(
            ",\n",
            rock.Select(p =>
                $"  \"{p.Key}\": "
                + (
                    p.Value is JsonObject o && p.Key != "recipe"
                        ? "{\n" + string.Join(",\n", o.Select(q => $"    \"{q.Key}\": {Text(q.Value)}")) + "\n  }"
                        : Text(p.Value)
                )
            )
        )
        + "\n}\n";

    static string Text(JsonNode? value) => value?.ToJsonString() ?? "null";

    sealed class Dice(uint seed)
    {
        readonly Random _random = new((int)seed);

        public float Next(float from, float to) => from + (to - from) * _random.NextSingle();

        public float[] Many(int count, float from, float to) => [.. Enumerable.Range(0, count).Select(_ => Next(from, to))];

        public Vector4[] Directions(int count) => [.. Enumerable.Range(0, count).Select(_ => Direction())];

        public int[] Shuffled(int count)
        {
            int[] order = [.. Enumerable.Range(0, count)];
            _random.Shuffle(order);
            return order;
        }

        Vector4 Direction()
        {
            while (true)
            {
                var v = new Vector4(Next(-1, 1), Next(-1, 1), Next(-1, 1), 0);
                if (v.LengthSquared() is > 0.01f and <= 1)
                    return Normalize(v);
            }
        }

        /// <summary>Random directions that avoid crowding: each is the loneliest of several candidates.</summary>
        public Vector4[] SpreadDirections(int count)
        {
            List<Vector4> chosen = [];
            while (chosen.Count < count)
                chosen.Add(Directions(6).MinBy(c => chosen.Count == 0 ? 0 : chosen.Max(d => Vector4.Dot(c, d))));
            return [.. chosen];
        }

        public Vector4[] Rotation()
        {
            var x = Direction();
            var y = Normalize(Cross(x, Direction()));
            return [x, y, Cross(x, y)];
        }
    }
}
