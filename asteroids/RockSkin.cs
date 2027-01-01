using System.Text.Json;

namespace StellarAllegiance.Asteroids;

/// <summary>One texture with all its mipmaps, compressed for the graphics card.</summary>
public sealed record SkinMap(int Width, int Height, byte[] Data);

/// <summary>The textures one rock wears: BC5 for the normal map, BC7 for the rest.</summary>
public sealed record RockSkin(SkinMap Normal, SkinMap Albedo, SkinMap Orm, SkinMap? Glow)
{
    public const int FullSize = 1024;

    static readonly byte[] Magic = "SAROCK01"u8.ToArray();

    /// <param name="faceSize">See <see cref="RockTextures"/>.</param>
    /// <param name="progress">Called with 0 to 1.</param>
    /// <param name="limits">How many cores to use, and how to stop early.</param>
    public static RockSkin Make(
        byte[] settings,
        int faceSize = FullSize,
        Action<float>? progress = null,
        ParallelOptions? limits = null
    )
    {
        limits ??= new ParallelOptions();
        using var rock = JsonDocument.Parse(settings);
        var textures = new RockTextures(rock.RootElement, RockMesh.Build(rock.RootElement), faceSize);
        textures.Bake(
            (part, run) =>
            {
                run();
                progress?.Invoke(
                    part switch
                    {
                        "shape" => 0.6f,
                        "normals" => 0.7f,
                        _ => 0.85f,
                    }
                );
            },
            limits
        );
        var skin = new RockSkin(
            Pack(textures.Normal, true),
            Pack(textures.Albedo, false),
            Pack(textures.Orm, false),
            textures.Glow is { } glow ? Pack(glow, false) : null
        );
        progress?.Invoke(1);
        return skin;

        SkinMap Pack(Map map, bool normals) => new(map.Width, map.Height, BlockCompress.WithMipmaps(map, normals, limits));
    }

    public void Write(Stream to)
    {
        using var w = new BinaryWriter(to);
        w.Write(Magic);
        foreach (var map in new[] { Normal, Albedo, Orm, Glow })
        {
            w.Write(map?.Width ?? 0);
            w.Write(map?.Height ?? 0);
            w.Write(map?.Data.Length ?? 0);
            if (map is not null)
                w.Write(map.Data);
        }
    }

    /// <exception cref="InvalidDataException">It is not a skin, or not all of it.</exception>
    public static RockSkin Read(byte[] file)
    {
        if (!file.AsSpan().StartsWith(Magic))
            throw new InvalidDataException("not a rock skin");
        int at = Magic.Length;
        SkinMap? normal = Next(),
            albedo = Next(),
            orm = Next(),
            glow = Next();
        if (normal is null || albedo is null || orm is null || at != file.Length)
            throw new InvalidDataException("a rock skin with parts missing");
        return new RockSkin(normal, albedo, orm, glow);

        SkinMap? Next()
        {
            if (file.Length - at < 12)
                throw new InvalidDataException("a rock skin cut short");
            int width = BitConverter.ToInt32(file, at),
                height = BitConverter.ToInt32(file, at + 4),
                length = BitConverter.ToInt32(file, at + 8);
            at += 12;
            if (length < 0 || length > file.Length - at)
                throw new InvalidDataException("a rock skin cut short");
            at += length;
            return length == 0 ? null : new SkinMap(width, height, file[(at - length)..at]);
        }
    }
}
