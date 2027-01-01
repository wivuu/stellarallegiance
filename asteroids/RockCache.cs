using System.Security.Cryptography;

namespace StellarAllegiance.Asteroids;

/// <summary>
/// The textures of the game's rocks, made once on each computer and kept in a folder of the player's. Shipping them
/// would add 150 MB to every download. The Game Launcher fills the folder; the game reads it, and fills in what is
/// missing when nobody else did.
///
/// A file's name holds a hash of the rock's settings and of the code that makes textures, so an update makes again
/// exactly what it changes, and two versions never take each other's files.
/// </summary>
public sealed class RockCache(string folder)
{
    const string Extension = ".rock",
        Settings = "rocks/",
        Code = "code/";

    static readonly Dictionary<string, string> Files = Hash();

    /// <summary>The rocks of this build: the file names in client/assets/asteroids.</summary>
    public static IReadOnlyList<string> Rocks { get; } = [.. Files.Keys.Order(StringComparer.Ordinal)];

    public string Folder => folder;

    /// <summary>%LOCALAPPDATA%\StellarAllegianceCache, ~/Library/Caches/StellarAllegiance, or ~/.cache/StellarAllegiance.</summary>
    /// <remarks>Not %LOCALAPPDATA%\StellarAllegiance: that is the install, which Velopack owns.</remarks>
    public static string DefaultFolder()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "StellarAllegianceCache",
                "asteroids"
            );
        if (OperatingSystem.IsMacOS())
            return Path.Combine(home, "Library/Caches/StellarAllegiance/asteroids");
        string? cache = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
        return Path.Combine(
            string.IsNullOrEmpty(cache) ? Path.Combine(home, ".cache") : cache,
            "StellarAllegiance/asteroids"
        );
    }

    public string PathOf(string rock) => Path.Combine(folder, Files[rock]);

    public List<string> Missing() => [.. Rocks.Where(r => !File.Exists(PathOf(r)))];

    public static byte[] SettingsOf(string rock) => Resource(Settings + rock);

    /// <summary>A rock's textures from the folder, or null. A damaged file counts as missing and is deleted.</summary>
    public RockSkin? Load(string rock)
    {
        string path = PathOf(rock);
        try
        {
            return File.Exists(path) ? RockSkin.Read(File.ReadAllBytes(path)) : null;
        }
        catch (InvalidDataException)
        {
            Delete(path);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Save(string rock, RockSkin skin)
    {
        Directory.CreateDirectory(folder);
        // Under another name until it is whole: a launcher and a game may be at it at once, and either can be closed.
        string draft = PathOf(rock) + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var file = File.Create(draft))
                skin.Write(file);
            File.Move(draft, PathOf(rock), overwrite: true);
        }
        catch
        {
            Delete(draft);
            throw;
        }
    }

    /// <summary>Makes what is missing, and then deletes what older versions left behind.</summary>
    /// <param name="progress">Called with the rock being made (from 1), how many there are, and 0 to 1 for all of them.</param>
    public void Fill(Action<int, int, float> progress, ParallelOptions limits)
    {
        var missing = Missing();
        for (int i = 0; i < missing.Count; i++)
        {
            int n = i;
            progress(n + 1, missing.Count, (float)n / missing.Count);
            Save(
                missing[n],
                RockSkin.Make(
                    SettingsOf(missing[n]),
                    progress: f => progress(n + 1, missing.Count, (n + f) / missing.Count),
                    limits: limits
                )
            );
        }
        foreach (string path in Directory.Exists(folder) ? Directory.GetFiles(folder, "*" + Extension + "*") : [])
            if (!Files.ContainsValue(Path.GetFileName(path)))
                Delete(path);
    }

    /// <summary>For uninstalling: the folder and, where it is ours alone, the one around it.</summary>
    public static void DeleteDefaultFolder()
    {
        string around = Path.GetDirectoryName(DefaultFolder())!;
        try
        {
            Directory.Delete(around, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // never there, or in use
        }
    }

    static void Delete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // in use, or not ours to delete: it only takes up room
        }
    }

    static Dictionary<string, string> Hash()
    {
        string[] names = typeof(RockCache).Assembly.GetManifestResourceNames();
        using var code = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string name in names.Where(n => n.StartsWith(Code, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
            code.AppendData(Resource(name));
        byte[] maker = code.GetHashAndReset();
        return names
            .Where(n => n.StartsWith(Settings, StringComparison.Ordinal))
            .ToDictionary(
                n => n[Settings.Length..],
                n =>
                    $"{n[Settings.Length..]}-{Convert.ToHexStringLower(SHA256.HashData([.. maker, .. Resource(n)]))[..16]}{Extension}"
            );
    }

    static byte[] Resource(string name)
    {
        using var stream = typeof(RockCache).Assembly.GetManifestResourceStream(name)
            ?? throw new ArgumentException($"no rock called {name}", nameof(name));
        var data = new byte[stream.Length];
        stream.ReadExactly(data);
        return data;
    }
}
