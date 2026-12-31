using System;
using Godot;
using StellarAllegiance.Shared;

// One planet as the server sends it.
public readonly record struct SkyPlanet(
    PlanetType Type,
    byte Style,
    uint Seed,
    Vector3 Dir,
    float Distance,
    float Radius,
    Color ColorA,
    Color ColorB,
    float Atmosphere,
    bool HasRings,
    float RingTilt,
    Color RingColor
)
{
    // How large it looks: the sine of its angular radius.
    public float Closeness => Radius / Distance;

    // So close that its rings leave its picture, and may pass under the viewer: the sky shader draws them.
    public bool RingsAround => HasRings && Closeness > Planets.RingsAroundFrom;

    // Where its rings begin, in its radii. Seen from among them there are faint inner ones too.
    public float RingStart => RingsAround ? 1.08f : 1.32f;

    // How large such a planet is in world units: it sets how fast its rings go by a ship. They are 0.34 of it thick, which
    // is always more than a sector of this radius is wide.
    private static float WorldRadius(float sectorRadius) => Mathf.Max(12_000f, sectorRadius * 7.5f);

    // Planets shift as the camera crosses the sector, as if a unit of their Distance were about this many world units.
    // Much nearer than any real planet, so that flying shows it: one at distance 6 moves by some 9 degrees from the
    // middle of the sector to its edge.
    public static float WorldUnit(SkyPlanet[] planets, float sectorRadius)
    {
        float sector = Mathf.Max(sectorRadius, SmallestSector),
            unit = sector;
        foreach (var p in planets)
            unit = Mathf.Max(
                unit,
                p.RingsAround ? WorldRadius(sectorRadius) / p.Radius : 2f * sector / (p.Distance - p.Radius) // well clear of the sector
            );
        return unit;
    }

    // How far from the middle of the sector the camera still shifts them.
    public static float Roam(float sectorRadius) => 1.25f * Mathf.Max(sectorRadius, SmallestSector);

    private const float SmallestSector = 1000f;

    // How it looks from `eye`, in units of Distance from the middle of the sector. Keep in step with PlanetShaders.
    public SkyPlanet SeenFrom(Vector3 eye)
    {
        var to = Dir * Distance - eye;
        return this with { Dir = to.Normalized(), Distance = to.Length() };
    }
}

// Everything that shapes one planet's picture. Value-equal looks share one baked texture (PlanetBaker).
// Sunlight is the strength of the sector's sun, 1 for an ordinary one (energy 4).
// ShadeA..C are the sector's other planets where their shadows reach this one: where they stand from its middle and
// their radius (w), both in its radii; zero = no shadow.
public readonly record struct PlanetLook(
    SkyPlanet Planet,
    Vector3 SunDir,
    Color SunColor,
    float Sunlight,
    Vector4 ShadeA = default,
    Vector4 ShadeB = default,
    Vector4 ShadeC = default
)
{
    // How fast a shadow's edge softens with distance from whatever casts it. Keep in step with PlanetShaders.
    private const float Penumbra = 0.03f;

    // The light it sends the viewer, brightness times apparent size: about 0.2 for a cloudy planet 25 degrees wide in
    // ordinary sunlight, 0.003 for a moon.
    public float Light
    {
        get
        {
            float sunlight = Brightness(NebulaLayout.Linear(SunColor)) * Sunlight;

            // A sphere's phases: 1 when full, a third at half, next to nothing as a crescent.
            float phase = Mathf.Acos(Mathf.Clamp(-SunDir.Dot(Planet.Dir), -1f, 1f));
            float day = (Mathf.Sin(phase) + (Mathf.Pi - phase) * Mathf.Cos(phase)) / Mathf.Pi;

            float size = Planet.Closeness / 0.2f,
                area = size * size;
            if (Planet is { HasRings: true, RingsAround: false })
                area *= 1f + 1.5f * Mathf.Abs(Mathf.Sin(Mathf.DegToRad(Planet.RingTilt)));
            return Mathf.Max(Brightness(Ground) * sunlight * day * area, 1e-6f); // rounding can take a planet right before the sun below 0
        }
    }

    // What its ground throws back of the light on the whole, going by its colors. Close to what PlanetShaders paints.
    private Vector3 Ground
    {
        get
        {
            var ground = NebulaLayout.Linear(Planet.ColorA).Lerp(NebulaLayout.Linear(Planet.ColorB), 0.35f);
            return Planet.Type == PlanetType.Terran ? ground.Lerp(Vector3.One * 0.85f, 0.4f) : ground; // clouds and polar ice
        }
    }

    // The light that a sector's planets throw on everything in it: its color at full brightness, and its strength for an
    // Environment's AmbientLightEnergy. The strength grows slower than the light, as it does for an eye.
    public static (Color Color, float Energy) Shine(PlanetLook[] looks)
    {
        float light = 0f;
        var sum = Vector3.Zero;
        foreach (var look in looks)
        {
            light += look.Light;
            var color = look.Ground * NebulaLayout.Linear(look.SunColor);
            sum += color * (look.Light / Brightness(color));
        }
        if (light <= 0f)
            return (Colors.White, 0f);
        sum /= Mathf.Max(sum.X, Mathf.Max(sum.Y, sum.Z));
        return (new Color(sum.X, sum.Y, sum.Z).LinearToSrgb(), 0.35f * Mathf.Pow(5f * light, 0.4f));
    }

    private static float Brightness(Vector3 c) => Mathf.Max(c.Dot(new Vector3(0.2126f, 0.7152f, 0.0722f)), 1e-4f);

    // This look with the shadows that `all` the sector's planets cast on it.
    public PlanetLook ShadedBy(SkyPlanet[] all)
    {
        Span<Vector4> shade = stackalloc Vector4[Planets.MaxPerSector - 1];
        shade.Clear();
        int count = 0;
        var middle = Planet.Dir * Planet.Distance;
        float reach = Planet.HasRings ? Planets.RingReach : 1f;
        foreach (var other in all)
        {
            var from = (other.Dir * other.Distance - middle) / Planet.Radius;
            float radius = other.Radius / Planet.Radius,
                along = from.Dot(SunDir);
            bool sunward = along > 0f && from.Length() > radius; // it stands on the sun's side, and is not this planet
            if (other == Planet || !sunward || count == shade.Length)
                continue;
            if ((from - SunDir * along).Length() < reach + radius + Penumbra * (along + reach))
                shade[count++] = new Vector4(from.X, from.Y, from.Z, radius);
        }
        return this with { ShadeA = shade[0], ShadeB = shade[1], ShadeC = shade[2] };
    }
}

// Where things sit on a planet and in its picture. The planet has radius 1 here, the viewer stands at the origin
// and the picture is a square around the planet in stereographic projection, which keeps circles round however
// large the planet is. Pure CPU maths, the same for every player; the order of the random draws is part of the look.
public sealed class PlanetLayout
{
    public const int MaxStorms = 5;
    public const int MovingStorms = 3; // the sky shader stirs only the first few

    // Storms start to move once the planet's angular radius passes the first of these, and move fully at the second.
    private const float StillDegrees = 8f;
    private const float ChurnDegrees = 14f;

    public readonly Vector3 Fwd; // to the planet
    public readonly Vector3 Right;
    public readonly Vector3 Up;
    public readonly float Distance; // in planet radii
    public readonly float Extent; // half the picture's width, on the projection plane
    public readonly Vector3 Pole;
    public readonly Vector3I NoiseSeed;
    public int StormCount => _storms;

    // Storms on a gas giant, cyclones on a terran planet, the great impact on a rocky one with a basin:
    // direction from the planet's middle, w = angular radius.
    public readonly Vector4[] Storm = new Vector4[MaxStorms];
    public readonly float Churn; // 0..1 how much the storms move

    public readonly float Drowns; // 0..1 how much of the gas and stars beside it its light drowns
    public readonly float DrownsWithin; // and how far around it, 1 = most of the view

    private ulong _state;
    private int _storms;

    public PlanetLayout(in PlanetLook look)
    {
        var planet = look.Planet;
        _state = planet.Seed * 6151UL + 2027UL;
        NoiseSeed = new Vector3I((int)(Next() * 1e6), (int)(Next() * 1e6), (int)(Next() * 1e6));

        Fwd = planet.Dir;
        Right = Fwd.Cross(Mathf.Abs(Fwd.Y) > 0.99f ? Vector3.Forward : Vector3.Up).Normalized();
        Up = Right.Cross(Fwd);
        Distance = 1f / planet.Closeness;

        // The pole leans toward or away from the viewer, then a little to one side.
        float lean = planet.HasRings ? Mathf.DegToRad(planet.RingTilt) : (float)(Next() - 0.5) * 0.9f;
        float roll = (float)(Next() - 0.5) * 0.9f;
        if (planet.RingsAround)
            roll = 0f; // level with the sector, whose rocks are then part of them
        Pole = (Up * Mathf.Cos(lean) - Fwd * Mathf.Sin(lean)).Rotated(Fwd, roll).Normalized();

        float reach = planet is { HasRings: true, RingsAround: false } ? Planets.RingReach : 1f + 0.14f * planet.Atmosphere;
        Extent = Mathf.Tan(Mathf.Asin(Mathf.Min(0.95f, reach / Distance)) * 0.5f) * 1.03f;

        // The light it sends the viewer decides how much of the sky it drowns, and how far around it.
        float light = look.Light;
        Drowns = 1f - Mathf.Exp(-60f * light);
        DrownsWithin = Mathf.Min(Mathf.Pow(5f * light, 0.4f), 1.25f);

        if (planet.Type == PlanetType.Rocky && planet.Style == 1)
            AddStorms(1, look.SunDir, false, _ => 0.24f + 0.14f * (float)Next());
        else if (planet.Type == PlanetType.Terran)
            AddStorms(2 + (int)(Next() * 2), look.SunDir, false, _ => 0.10f + 0.10f * (float)Next());
        if (planet.Type != PlanetType.GasGiant)
            return;
        float size = Mathf.RadToDeg(Mathf.Asin(planet.Closeness));
        Churn = Mathf.SmoothStep(StillDegrees, ChurnDegrees, size);
        bool calm = planet.Style == 0;
        AddStorms(calm ? 1 + (int)(Next() * 2) : 3 + (int)(Next() * (MaxStorms - 2)), look.SunDir, planet.HasRings, i =>
            calm ? 0.03f + 0.03f * (float)Next()
            : i == 0 ? 0.09f + 0.06f * (float)Next()
            : 0.022f + 0.03f * (float)Next()
        );
    }

    private void AddStorms(int count, Vector3 sun, bool rings, Func<int, float> radiusOf)
    {
        for (; _storms < count; _storms++)
        {
            float radius = radiusOf(_storms);
            var at = Place(sun, radius, _storms, rings);
            Storm[_storms] = new Vector4(at.X, at.Y, at.Z, radius);
        }
    }

    // A place in the middle latitudes, away from the other storms: the best seen and lit of a few.
    private Vector3 Place(Vector3 sun, float radius, int index, bool rings)
    {
        var east = Pole.Cross(Mathf.Abs(Pole.Dot(Fwd)) > 0.95f ? Right : Fwd).Normalized();
        var ahead = east.Cross(Pole);
        var best = Vector3.Zero;
        float bestScore = float.MinValue;
        for (int i = 0; i < 24; i++)
        {
            float latitude = (0.18f + 0.55f * (float)Next()) * (Next() < 0.5 ? -1f : 1f);
            float longitude = (float)Next() * Mathf.Tau;
            float chance = (float)Next();
            var at =
                Pole * Mathf.Sin(latitude)
                + (east * Mathf.Sin(longitude) + ahead * Mathf.Cos(longitude)) * Mathf.Cos(latitude);
            float seen = at.Dot(-Fwd) - 1f / Distance; // over the horizon
            float score = Mathf.Min(seen, 0.35f) + Mathf.Min(at.Dot(sun), 0.45f) + 0.35f * chance;
            for (int k = 0; k < index; k++)
                if (at.AngleTo(new Vector3(Storm[k].X, Storm[k].Y, Storm[k].Z)) < 2.4f * (radius + Storm[k].W))
                    score -= 5f;
            if (rings && BehindRings(at))
                score -= 0.6f;
            if (score > bestScore)
                (bestScore, best) = (score, at);
        }
        return best;
    }

    private bool BehindRings(Vector3 at)
    {
        var point = Fwd * Distance + at;
        float down = point.Dot(Pole);
        if (Mathf.Abs(down) < 1e-4f)
            return true;
        float along = Fwd.Dot(Pole) * Distance / down; // where the line of sight crosses their plane; 1 = at the surface
        return along is > 0f and < 1f && (point * along - Fwd * Distance).Length() < Planets.RingReach;
    }

    private double Next() => NebulaLayout.Next(ref _state);

    // Texels across the picture so that one matches a screen pixel at `perRadian` pixels per radian.
    public int TexelsAcross(float perRadian) =>
        Mathf.Clamp(Mathf.CeilToInt(perRadian * 4f * Extent / PlanetBaker.TileSize) * PlanetBaker.TileSize, 64, 2048);
}
