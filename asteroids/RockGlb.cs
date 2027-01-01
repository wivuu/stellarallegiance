using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace StellarAllegiance.Asteroids;

/// <summary>Reads and writes the mesh of a rock as .glb. Its textures are made apart: see <see cref="RockCache"/>.</summary>
public static class RockGlb
{
    const int Header = 12,
        ChunkHeader = 8,
        Float = 5126,
        Uint = 5125;

    /// <summary>Reads the mesh of a .glb that <see cref="Write"/> made.</summary>
    public static RockMesh Read(byte[] glb)
    {
        int length = BinaryPrimitives.ReadInt32LittleEndian(glb.AsSpan(Header)),
            body = Header + ChunkHeader + length + ChunkHeader;
        using var json = JsonDocument.Parse(glb.AsMemory(Header + ChunkHeader, length));
        var root = json.RootElement;
        var primitive = root.GetProperty("meshes")[0].GetProperty("primitives")[0];
        var attributes = primitive.GetProperty("attributes");
        return new RockMesh(
            Vectors(View<float>(attributes.GetProperty("POSITION")), 3),
            Vectors(View<float>(attributes.GetProperty("NORMAL")), 3),
            Vectors(View<float>(attributes.GetProperty("TANGENT")), 4),
            View<Vector2>(attributes.GetProperty("TEXCOORD_0")).ToArray(),
            View<uint>(primitive.GetProperty("indices")).ToArray()
        );

        ReadOnlySpan<T> View<T>(JsonElement accessor)
            where T : struct
        {
            var view = root.GetProperty("bufferViews")[
                root.GetProperty("accessors")[accessor.GetInt32()].GetProperty("bufferView").GetInt32()
            ];
            int offset = view.TryGetProperty("byteOffset", out var o) ? o.GetInt32() : 0;
            return MemoryMarshal.Cast<byte, T>(glb.AsSpan(body + offset, view.GetProperty("byteLength").GetInt32()));
        }

        static Vector4[] Vectors(ReadOnlySpan<float> flat, int width)
        {
            var v = new Vector4[flat.Length / width];
            for (int i = 0; i < v.Length; i++)
                v[i] = new Vector4(flat[i * width], flat[i * width + 1], flat[i * width + 2], 0);
            return v;
        }
    }

    public static byte[] Write(JsonElement rock, RockMesh mesh)
    {
        var recipe = rock.GetProperty("recipe");
        var blob = new MemoryStream();
        JsonArray views = [],
            accessors = [];
        var (low, high) = (mesh.Positions.Aggregate(Vector4.Min), mesh.Positions.Aggregate(Vector4.Max));
        Accessor(Flat(mesh.Positions, null), Float, "VEC3", mesh.Positions.Length, ("min", low), ("max", high));
        Accessor(Flat(mesh.Normals, null), Float, "VEC3", mesh.Normals.Length);
        Accessor(MemoryMarshal.AsBytes(mesh.Uvs.AsSpan()), Float, "VEC2", mesh.Uvs.Length);
        Accessor(Flat(mesh.Tangents, 1), Float, "VEC4", mesh.Tangents.Length); // normal x tangent points up the image
        Accessor(MemoryMarshal.AsBytes(mesh.Indices.AsSpan()), Uint, "SCALAR", mesh.Indices.Length);

        var material = new JsonObject
        {
            ["name"] = "asteroid_" + recipe.GetProperty("kind").GetString(),
            ["pbrMetallicRoughness"] = new JsonObject { ["metallicFactor"] = 0, ["roughnessFactor"] = 1 },
        };
        var document = new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0", ["generator"] = "asteroid-gen" },
            ["scene"] = 0,
            ["scenes"] = new JsonArray(new JsonObject { ["nodes"] = new JsonArray(0) }),
            ["nodes"] = new JsonArray(
                new JsonObject { ["mesh"] = 0, ["name"] = $"asteroid_{recipe.GetProperty("seed").GetInt64()}" }
            ),
            ["meshes"] = new JsonArray(
                new JsonObject
                {
                    ["primitives"] = new JsonArray(
                        new JsonObject
                        {
                            ["attributes"] = new JsonObject
                            {
                                ["POSITION"] = 0,
                                ["NORMAL"] = 1,
                                ["TEXCOORD_0"] = 2,
                                ["TANGENT"] = 3,
                            },
                            ["indices"] = 4,
                            ["material"] = 0,
                        }
                    ),
                }
            ),
            ["materials"] = new JsonArray(material),
        };
        document["accessors"] = accessors;
        document["bufferViews"] = views;
        document["buffers"] = new JsonArray(new JsonObject { ["byteLength"] = Pad(blob) });

        byte[] json = Encoding.UTF8.GetBytes(document.ToJsonString());
        int padded = (json.Length + 3) & ~3;
        var glb = new byte[Header + ChunkHeader + padded + ChunkHeader + blob.Length];
        var at = glb.AsSpan();
        Words(at, 0x46546C67, 2, (uint)glb.Length, (uint)padded, 0x4E4F534A);
        at[(Header + ChunkHeader)..(Header + ChunkHeader + padded)].Fill((byte)' ');
        json.CopyTo(at[(Header + ChunkHeader)..]);
        Words(at[(Header + ChunkHeader + padded)..], (uint)blob.Length, 0x004E4942);
        blob.ToArray().CopyTo(at[(Header + 2 * ChunkHeader + padded)..]);
        return glb;

        int View(ReadOnlySpan<byte> data)
        {
            views.Add(
                (JsonNode)
                    new JsonObject
                    {
                        ["buffer"] = 0,
                        ["byteOffset"] = Pad(blob),
                        ["byteLength"] = data.Length,
                    }
            );
            blob.Write(data);
            return views.Count - 1;
        }

        void Accessor(
            ReadOnlySpan<byte> data,
            int type,
            string shape,
            int count,
            params ReadOnlySpan<(string, Vector4)> bounds
        )
        {
            var a = new JsonObject
            {
                ["bufferView"] = View(data),
                ["componentType"] = type,
                ["count"] = count,
                ["type"] = shape,
            };
            foreach (var (name, v) in bounds)
                a[name] = new JsonArray(v.X, v.Y, v.Z);
            accessors.Add((JsonNode)a);
        }
    }

    static int Pad(MemoryStream blob)
    {
        while (blob.Length % 4 != 0)
            blob.WriteByte(0);
        return (int)blob.Length;
    }

    static void Words(Span<byte> to, params ReadOnlySpan<uint> words)
    {
        for (int i = 0; i < words.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(to[(4 * i)..], words[i]);
    }

    static byte[] Flat(Vector4[] values, float? w)
    {
        var flat = new List<float>(values.Length * 4);
        foreach (var v in values)
        {
            flat.AddRange([v.X, v.Y, v.Z]);
            if (w is { } last)
                flat.Add(last);
        }
        return MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(flat)).ToArray();
    }
}
