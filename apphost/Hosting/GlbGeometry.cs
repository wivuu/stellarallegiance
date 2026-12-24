using System.Text.Json.Nodes;

namespace StellarAllegiance.AppHost.Hosting;

// Reduces a .glb to what the sim server reads from it (shared/Collision/GlbReader.cs): the node tree with its
// names and transforms, and each mesh's vertex positions in their original order. Textures, materials, normals,
// UVs and triangle indices are dropped, so the result is for collision only and does not draw as a model.
//
// Positions and node transforms are copied exactly, never re-rounded: the server's hulls must come out
// bit-identical to the ones clients build from the full file. tests/CollisionTest checks that for every model.
public static class GlbGeometry
{
    const uint GlbMagic = 0x46546C67; // "glTF"
    const uint ChunkJson = 0x4E4F534A; // "JSON"
    const uint ChunkBin = 0x004E4942; // "BIN\0"
    const int FloatComponent = 5126;
    const int PositionSize = 12; // VEC3 of f32

    public static byte[] Strip(byte[] glb, string label)
    {
        var (json, bin) = ReadChunks(glb, label);
        var source = JsonNode.Parse(json.Span)!.AsObject();
        var accessors = new JsonArray();
        var views = new JsonArray();
        var newAccessorOf = new Dictionary<int, int>(); // meshes may share an accessor
        using var positions = new MemoryStream();

        var meshes = new JsonArray();
        foreach (var mesh in source["meshes"]?.AsArray() ?? [])
        {
            var primitives = new JsonArray();
            foreach (var primitive in mesh!["primitives"]!.AsArray())
                if (primitive!["attributes"]?["POSITION"] is { } position)
                    primitives.Add(
                        new JsonObject { ["attributes"] = new JsonObject { ["POSITION"] = CopyPositions((int)position) } }
                    );
            meshes.Add(new JsonObject { ["primitives"] = primitives });
        }

        var result = new JsonObject
        {
            ["asset"] = source["asset"]?.DeepClone(),
            ["nodes"] = source["nodes"]?.DeepClone(),
            ["meshes"] = meshes,
            ["accessors"] = accessors,
            ["bufferViews"] = views,
            ["buffers"] = new JsonArray(new JsonObject { ["byteLength"] = positions.Length }),
        };
        return WriteChunks(System.Text.Encoding.UTF8.GetBytes(result.ToJsonString()), positions.ToArray());

        int CopyPositions(int index)
        {
            if (newAccessorOf.TryGetValue(index, out int known))
                return known;
            var accessor = source["accessors"]![index]!;
            if ((int)accessor["componentType"]! != FloatComponent || (string)accessor["type"]! != "VEC3")
                throw new InvalidDataException($"{label}: accessor {index} is not a float VEC3 position");
            if (accessor["bufferView"] is null || accessor["sparse"] is not null)
                throw new InvalidDataException($"{label}: accessor {index} is sparse, which the server cannot read");
            var view = source["bufferViews"]![(int)accessor["bufferView"]!]!;
            int count = (int)accessor["count"]!;
            int start = ((int?)view["byteOffset"] ?? 0) + ((int?)accessor["byteOffset"] ?? 0);
            int stride = (int?)view["byteStride"] ?? PositionSize;

            long offset = positions.Length;
            for (int i = 0; i < count; i++)
                positions.Write(bin.Span.Slice(start + i * stride, PositionSize));
            views.Add(
                new JsonObject
                {
                    ["buffer"] = 0,
                    ["byteOffset"] = offset,
                    ["byteLength"] = positions.Length - offset,
                }
            );
            accessors.Add(
                new JsonObject
                {
                    ["bufferView"] = views.Count - 1,
                    ["componentType"] = FloatComponent,
                    ["type"] = "VEC3",
                    ["count"] = count,
                }
            );
            return newAccessorOf[index] = accessors.Count - 1;
        }
    }

    static (ReadOnlyMemory<byte> Json, ReadOnlyMemory<byte> Bin) ReadChunks(byte[] glb, string label)
    {
        if (glb.Length < 12 || BitConverter.ToUInt32(glb, 0) != GlbMagic)
            throw new InvalidDataException($"{label}: not a GLB file (a Git LFS pointer or a bad checkout?)");
        ReadOnlyMemory<byte> json = default,
            bin = default;
        for (int at = 12; at + 8 <= glb.Length; )
        {
            int length = BitConverter.ToInt32(glb, at);
            uint type = BitConverter.ToUInt32(glb, at + 4);
            var data = glb.AsMemory(at + 8, length);
            if (type == ChunkJson)
                json = data;
            else if (type == ChunkBin)
                bin = data;
            at += 8 + Padded(length);
        }
        if (json.IsEmpty)
            throw new InvalidDataException($"{label}: no glTF JSON chunk");
        return (json, bin);
    }

    static byte[] WriteChunks(byte[] json, byte[] bin)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(GlbMagic);
        writer.Write(2); // glTF version
        writer.Write(12 + 8 + Padded(json.Length) + 8 + Padded(bin.Length));
        WriteChunk(ChunkJson, json, (byte)' ');
        WriteChunk(ChunkBin, bin, 0);
        return stream.ToArray();

        void WriteChunk(uint type, byte[] data, byte padding)
        {
            writer.Write(Padded(data.Length));
            writer.Write(type);
            writer.Write(data);
            for (int i = data.Length; i < Padded(data.Length); i++)
                writer.Write(padding);
        }
    }

    static int Padded(int length) => (length + 3) & ~3; // chunks are 4-byte aligned
}
