using System;

namespace StellarAllegiance.Shared
{
    // The shape of a warp gate's funnel: a horn running from the star at the end of its throat out to a wide
    // rim, open toward the sector's centre. One copy for both sides: the client draws it (AlephView) and the
    // server warps a player who touches it (Simulation.TryWarp), so what you see is what carries you off.
    // Lengths are in units, measured from the gate's position; "height" runs along the mouth axis.
    public static class AlephShape
    {
        // Where the last wisps vanish.
        public const float OuterRadius = 70.4f;

        // The star is Depth behind the gate's position and the rim Lift in front of it (× OuterRadius).
        public const float Depth = 1.6f;
        public const float Lift = 0.6f;

        // The dust thins out toward the rim. Beyond this radius (× OuterRadius) there is too little of it
        // left to see, so nothing there to touch.
        private const float SolidRadius = 0.7f;

        // The dust is a layer about this deep either side of the wall. With a ship's own radius on top, no ship
        // is fast enough to cross it between two ticks unnoticed.
        private const float Thickness = 4f;

        // The wall from the star outward, as (radius, height) points. Point i stands at i / WallSteps on the way
        // from the star to the rim, the shader's "s".
        private static readonly (float Radius, float Height)[] Wall = BuildWall();
        public static ReadOnlySpan<(float Radius, float Height)> WallPoints => Wall;
        public const int WallSteps = 24;

        // The farthest any part of the wall is from the gate's position.
        private const float Reach = OuterRadius * Depth + 4f;

        // Is a sphere touching the dust of the funnel's wall, from inside or outside? `offset` is its centre relative to
        // the gate, `axis` the unit vector out of the mouth. The open space inside the horn does not count.
        public static bool TouchesWall(Vec3 offset, Vec3 axis, float radius)
        {
            radius += Thickness;
            float distanceSq = offset.LengthSquared();
            if (distanceSq > (Reach + radius) * (Reach + radius))
                return false;
            // The horn is round, so the angle about the axis does not matter: this is a 2D problem.
            float height = Vec3.Dot(offset, axis);
            float across = MathF.Sqrt(MathF.Max(0f, distanceSq - height * height));
            for (int i = 1; i < Wall.Length; i++)
            {
                var (ar, ah) = Wall[i - 1];
                float dr = Wall[i].Radius - ar;
                float dh = Wall[i].Height - ah;
                float along = Math.Clamp(((across - ar) * dr + (height - ah) * dh) / (dr * dr + dh * dh), 0f, 1f);
                float r = across - ar - dr * along;
                float h = height - ah - dh * along;
                if (r * r + h * h <= radius * radius)
                    return true;
            }
            return false;
        }

        // Follows radius_at, wall_radius and funnel_point in AlephView's shader, less the slow waves.
        private static (float, float)[] BuildWall()
        {
            var points = new System.Collections.Generic.List<(float, float)>();
            for (int i = 0; i <= WallSteps; i++)
            {
                float s = (float)i / WallSteps;
                float r = 0.022f + 0.978f * MathF.Pow(s, 1.85f);
                float t = Math.Clamp(s / 0.5f, 0f, 1f);
                float bore = 0.05f + 0.16f * (t * t * (3f - 2f * t));
                float wide = MathF.Sqrt(r * r + bore * bore);
                if (wide > SolidRadius)
                    break;
                points.Add((OuterRadius * wide, OuterRadius * (Lift * s - Depth * MathF.Pow(1f - s, 1.7f))));
            }
            return points.ToArray();
        }
    }
}
