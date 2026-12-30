using System;

namespace StellarAllegiance.Shared
{
    // The kinds of planet that can stand in a sector's sky. Values are wire-significant: append only.
    public enum PlanetType : byte
    {
        GasGiant = 0, // banded clouds and storms
        Rocky = 1, // craters and plains, no air to speak of
        Terran = 2, // oceans, land, white clouds
        Ice = 3, // pale and smooth, crossed by cracks
        Lava = 4, // dark crust, glowing cracks that show at night
    }

    // One planet in a sector's background, with every value settled. Backdrop only: the sim never reads it.
    // Streamed, and drawn by the client's sky.
    public sealed class SectorPlanet
    {
        public PlanetType Type;
        public byte Style; // which of its type's looks: an index into Planets.StylesOf
        public uint Seed; // draws the surface
        public float Azimuth; // degrees, same convention as the sun
        public float Elevation; // degrees above the sector plane
        public float Distance; // in the same made-up units as Radius: only their ratio shows
        public float Radius;
        public Vec3 ColorA;
        public Vec3 ColorB;
        public float Atmosphere; // 0..1
        public PlanetRings? Rings;
    }

    public sealed class PlanetRings
    {
        public float Tilt; // degrees: 0 = seen edge-on, 90 = face-on
        public Vec3 Color;
    }

    // A planet as a map writes it. Whatever is null is drawn from the seed (Planets.Settle).
    public sealed class PlanetSpec
    {
        public PlanetType Type;
        public byte? Style;
        public uint? Seed;
        public float? Azimuth;
        public float? Elevation;
        public float? Distance;
        public float? Radius;
        public Vec3? ColorA;
        public Vec3? ColorB;
        public float? Atmosphere;
        public bool HasRings;
        public float? RingTilt;
        public Vec3? RingColor;
    }

    public static class Planets
    {
        // What one sector may have: the sky shader draws exactly this many.
        public const int MaxPerSector = 4;

        // How near a planet may come, as radius over distance. Closer than this it would hide half the sky.
        public const float MaxCloseness = 0.7f;

        // From here on a planet's rings reach around the viewer, who from 1 / RingReach stands among them.
        public const float RingsAroundFrom = 0.4f;

        // Outer edge of the rings, in planet radii.
        public const float RingReach = 2.25f;

        // The looks each type comes in, by the name a map uses. The index is streamed: append only.
        public static string[] StylesOf(PlanetType type) =>
            type switch
            {
                PlanetType.GasGiant => new[] { "calm", "stormy" }, // like Saturn, like Jupiter
                PlanetType.Rocky => new[] { "cratered", "basin" }, // basin: one vast old impact, its floor dark
                PlanetType.Terran => new[] { "temperate", "violet" }, // violet: plants of another color
                PlanetType.Ice => new[] { "pale", "dark" }, // dark lines on pale ice like Europa, or the reverse
                _ => new[] { "molten", "embers" }, // embers: a cold crust whose cracks show at night
            };

        // Degrees an unplaced planet keeps from the sun, so that it neither hides it nor shows only its night side.
        private const float SunBerth = 50f;

        // Settle everything a map left out. A pure function of its arguments, and the order of the draws is part of the
        // look: adding or moving one changes planets on maps that leave values out.
        public static SectorPlanet Settle(PlanetSpec spec, uint sectorId, int index, float? sunAzimuth)
        {
            uint seed = spec.Seed ?? unchecked(sectorId * 2654435761u + (uint)index * 40503u + 17u);
            ulong state = seed * 7919UL + 104729UL;
            float Draw(float min, float max) => min + (max - min) * (float)Next(ref state);

            float around = Draw(SunBerth, 360f - SunBerth);
            float elevation = Draw(-22f, 22f);
            float distance = Draw(8f, 13f);
            float size = Draw(0.85f, 1.15f);
            float palette = Draw(0f, 1f);
            float tilt = Draw(8f, 28f);
            byte style = spec.Style ?? (byte)(Draw(0f, 1f) < 0.5f ? 0 : 1);
            var pairs = PaletteOf(spec.Type, style);
            var (colorA, colorB) = pairs[Math.Min(pairs.Length - 1, (int)(palette * pairs.Length))];

            var planet = new SectorPlanet
            {
                Type = spec.Type,
                Style = style,
                Seed = seed,
                Azimuth = spec.Azimuth ?? ((sunAzimuth ?? 0f) + around) % 360f,
                Elevation = spec.Elevation ?? elevation,
                Distance = spec.Distance ?? distance,
                Radius = spec.Radius ?? size * (spec.Type == PlanetType.GasGiant ? 2.6f : 1.1f),
                ColorA = spec.ColorA ?? colorA,
                ColorB = spec.ColorB ?? colorB,
                Atmosphere = spec.Atmosphere ?? AtmosphereOf(spec.Type),
            };
            if (spec.HasRings)
                planet.Rings = new PlanetRings
                {
                    Tilt = spec.RingTilt ?? tilt,
                    Color = spec.RingColor ?? (planet.ColorA + planet.ColorB) * 0.35f + new Vec3(0.18f, 0.17f, 0.16f),
                };
            return planet;
        }

        // The planet that takes up the most sky, for the star chart; null when there is none.
        public static SectorPlanet? Largest(SectorPlanet[]? planets)
        {
            SectorPlanet? largest = null;
            foreach (var planet in planets ?? Array.Empty<SectorPlanet>())
                if (largest is null || planet.Radius / planet.Distance > largest.Radius / largest.Distance)
                    largest = planet;
            return largest;
        }

        // Color A is what most of the planet looks like, B the second tone: the other bands, the plains, the sea, the
        // cracks, the glow.
        private static (Vec3 A, Vec3 B)[] PaletteOf(PlanetType type, byte style) =>
            (type, style) switch
            {
                (PlanetType.GasGiant, 0) => new[]
                {
                    (new Vec3(0.80f, 0.71f, 0.55f), new Vec3(0.62f, 0.51f, 0.38f)), // butter
                    (new Vec3(0.56f, 0.68f, 0.74f), new Vec3(0.42f, 0.55f, 0.65f)), // pale blue
                    (new Vec3(0.68f, 0.72f, 0.62f), new Vec3(0.50f, 0.57f, 0.49f)), // jade
                },
                (PlanetType.GasGiant, _) => new[]
                {
                    (new Vec3(0.80f, 0.74f, 0.65f), new Vec3(0.52f, 0.36f, 0.26f)), // cream and rust
                    (new Vec3(0.62f, 0.67f, 0.72f), new Vec3(0.38f, 0.28f, 0.22f)), // slate and tobacco
                    (new Vec3(0.70f, 0.64f, 0.64f), new Vec3(0.42f, 0.33f, 0.36f)), // ash and dull mauve
                },
                (PlanetType.Rocky, _) => new[]
                {
                    (new Vec3(0.54f, 0.52f, 0.49f), new Vec3(0.33f, 0.32f, 0.32f)), // the Moon
                    (new Vec3(0.52f, 0.46f, 0.40f), new Vec3(0.35f, 0.30f, 0.27f)), // Mercury
                    (new Vec3(0.64f, 0.46f, 0.34f), new Vec3(0.38f, 0.28f, 0.23f)), // Mars
                },
                (PlanetType.Terran, 0) => new[]
                {
                    (new Vec3(0.24f, 0.32f, 0.16f), new Vec3(0.04f, 0.13f, 0.27f)), // green on blue
                    (new Vec3(0.40f, 0.36f, 0.21f), new Vec3(0.04f, 0.17f, 0.25f)), // savanna, teal sea
                },
                (PlanetType.Terran, _) => new[]
                {
                    (new Vec3(0.29f, 0.20f, 0.30f), new Vec3(0.05f, 0.12f, 0.25f)), // plum
                    (new Vec3(0.34f, 0.19f, 0.20f), new Vec3(0.04f, 0.15f, 0.23f)), // wine
                },
                (PlanetType.Ice, 0) => new[]
                {
                    (new Vec3(0.80f, 0.83f, 0.84f), new Vec3(0.50f, 0.40f, 0.34f)), // rusty lines
                    (new Vec3(0.76f, 0.82f, 0.86f), new Vec3(0.38f, 0.48f, 0.57f)), // blue lines
                },
                (PlanetType.Ice, _) => new[]
                {
                    (new Vec3(0.20f, 0.24f, 0.30f), new Vec3(0.70f, 0.76f, 0.81f)), // blue-black
                    (new Vec3(0.24f, 0.24f, 0.25f), new Vec3(0.73f, 0.73f, 0.70f)), // soot
                },
                _ => new[]
                {
                    (new Vec3(0.28f, 0.25f, 0.24f), new Vec3(1.00f, 0.38f, 0.10f)), // orange
                    (new Vec3(0.25f, 0.23f, 0.24f), new Vec3(1.00f, 0.27f, 0.08f)), // deep red
                },
            };

        private static float AtmosphereOf(PlanetType type) =>
            type switch
            {
                PlanetType.GasGiant => 0.45f,
                PlanetType.Rocky => 0.05f,
                PlanetType.Terran => 0.7f,
                PlanetType.Ice => 0.25f,
                _ => 0.3f,
            };

        // splitmix64, 0 to 1.
        private static double Next(ref ulong state)
        {
            ulong z = state += 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            z ^= z >> 31;
            return (z >> 11) / 9007199254740992.0;
        }
    }
}
