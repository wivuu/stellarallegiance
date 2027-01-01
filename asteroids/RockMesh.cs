using System.Numerics;
using System.Text.Json;
using static StellarAllegiance.Asteroids.RockMath;

namespace StellarAllegiance.Asteroids;

/// <summary>A rock's mesh: one grid per cube face, in the order of the texture atlas. W is unused and 0.</summary>
public sealed record RockMesh(Vector4[] Positions, Vector4[] Normals, Vector4[] Tangents, Vector2[] Uvs, uint[] Indices)
{
    /// <param name="segments">Quads along a face edge: 64 gives 49,152 triangles.</param>
    public static RockMesh Build(JsonElement rock, int segments = 64)
    {
        var field = new RockField(rock);
        float radius = rock.Float("radius");
        int edge = segments + 1,
            perFace = edge * edge,
            count = 6 * perFace;
        float[] tan =
        [
            .. Enumerable.Range(0, edge).Select(i => (float)Math.Tan(((double)i / segments - 0.5) * Math.PI / 2)),
        ];
        var dirs = new Vector4[count];
        for (int i = 0; i < count; i++)
            dirs[i] = CubeSphere.Direction(i / perFace, tan[i % edge], tan[i % perFace / edge]);

        // Vertices on cube edges are doubled for their UVs, but must share one position and one normal.
        var seen = new Dictionary<(int, int, int), int>();
        var weld = new int[count];
        for (int i = 0; i < count; i++)
        {
            var d = dirs[i] * 1e5f;
            var key = ((int)MathF.Round(d.X), (int)MathF.Round(d.Y), (int)MathF.Round(d.Z));
            if (!seen.TryGetValue(key, out weld[i]))
                seen[key] = weld[i] = i;
        }

        // Average the field over each vertex's own patch, or relief finer than the mesh would turn into spikes.
        var surface = new Vector4[count];
        float reach = MathF.PI / 4 / segments;
        Parallel.ForEach(seen.Values, i =>
        {
            var u = dirs[i];
            var side = Normalize(Cross(u, new Vector4(0.31f, 0.83f, 0.46f, 0)));
            var up = Cross(u, side);
            int[] craters = field.CratersNear(u, 2 * reach);
            float r = field.Evaluate(u, craters).R;
            for (int k = 0; k < 8; k++)
            {
                var (sin, cos) = MathF.SinCos(k * MathF.PI / 4);
                r += field.Evaluate(Normalize(u + reach * (cos * side + sin * up)), craters).R;
            }
            surface[i] = u * (r / 9);
        });

        var indices = new uint[6 * segments * segments * 6];
        var normals = new Vector4[count];
        int at = 0;
        for (int i = 0; i < count; i++)
        {
            if (i % edge == segments || i % perFace / edge == segments)
                continue;
            ReadOnlySpan<int> corners = [i, i + edge, i + 1, i + 1, i + edge, i + edge + 1];
            for (int t = 0; t < 6; t += 3)
            {
                var (a, b, c) = (weld[corners[t]], weld[corners[t + 1]], weld[corners[t + 2]]);
                var area = Cross(surface[b] - surface[a], surface[c] - surface[a]);
                normals[a] += area;
                normals[b] += area;
                normals[c] += area;
            }
            foreach (int v in corners)
                indices[at++] = (uint)v;
        }

        const float Gutter = 1 / 64f; // a fixed part of the face, so the UVs fit every texture size
        var mesh = new RockMesh(new Vector4[count], new Vector4[count], new Vector4[count], new Vector2[count], indices);
        for (int i = 0; i < count; i++)
        {
            int face = i / perFace;
            var n = Normalize(normals[weld[i]]);
            var right = CubeSphere.Right(face);
            right -= Vector4.Dot(right, dirs[i]) * dirs[i];
            mesh.Positions[i] = surface[weld[i]] * radius;
            mesh.Normals[i] = n;
            mesh.Tangents[i] = Normalize(right - Vector4.Dot(right, n) * n);
            float u = Gutter + (1 - 2 * Gutter) * (i % edge) / segments,
                v = Gutter + (1 - 2 * Gutter) * (i % perFace / edge) / segments;
            mesh.Uvs[i] = new Vector2((face % 3 + u) / 3, (face / 3 + v) / 2);
        }
        return mesh;
    }
}
