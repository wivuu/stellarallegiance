#!/usr/bin/env dotnet
#:project ../asteroids/Asteroids.csproj
#:property PublishAot=false
#:property NuGetAudit=false
// Makes asteroids. Each one is a settings file, client/assets/asteroids/NAME.rock.json, and a model made from it,
// NAME.glb. See asteroids/README.md.
//
//   dotnet run tools/asteroid-gen.cs -- new NAME --kind KIND --seed N [--radius N] [--facets N] ...
//   dotnet run tools/asteroid-gen.cs -- glb NAME ... [--out DIR]
//   dotnet run tools/asteroid-gen.cs -- textures [NAME ...] [--out DIR [--raw]]
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using StellarAllegiance.Asteroids;

CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
const string Extension = ".rock.json";
List<string> names = [];
Dictionary<string, string> options = [];
for (int i = 1; i < args.Length; i++)
{
    if (args[i] == "--raw")
        options["raw"] = "";
    else if (args[i].StartsWith("--") && i + 1 < args.Length)
        options[args[i][2..]] = args[++i];
    else
        names.Add(args[i]);
}
string here = AppContext.GetData("EntryPointFileDirectoryPath") as string ?? ".";
string rocks = Take("rocks") ?? Path.GetFullPath(Path.Combine(here, "../client/assets/asteroids"));
var all = Stopwatch.StartNew();

switch (args.FirstOrDefault())
{
    case "new" when names.Count == 1:
        New(names[0]);
        break;
    case "glb" when names.Count > 0:
        string folder = Take("out") ?? rocks;
        Done();
        foreach (string name in names)
            Glb(name, folder);
        break;
    case "textures" when !options.ContainsKey("out"): // where the launcher and the game look for them
        Done();
        var cache = new RockCache(RockCache.DefaultFolder());
        foreach (string name in names.Count > 0 ? names : RockCache.Rocks)
        {
            var one = Stopwatch.StartNew();
            cache.Save(name, RockSkin.Make(RockCache.SettingsOf(name)));
            Console.WriteLine($"{cache.PathOf(name)}: {one.ElapsedMilliseconds} ms");
        }
        break;
    case "textures" when Take("out") is { } folder2:
        bool raw = options.Remove("raw");
        Done();
        if (names.Count == 0)
            names.AddRange(
                Directory.GetFiles(rocks, "*" + Extension).Select(f => Path.GetFileName(f)[..^Extension.Length]).Order()
            );
        foreach (string name in names)
            Textures(name, folder2, raw);
        Console.WriteLine(
            $"{names.Count} rocks: {all.Elapsed.TotalSeconds:F1} s on {Environment.ProcessorCount} threads, "
                + $"cpu {Process.GetCurrentProcess().TotalProcessorTime.TotalSeconds:F0} s, peak memory {Process.GetCurrentProcess().PeakWorkingSet64 / 1e6:F0} MB"
        );
        break;
    default:
        Console.Error.WriteLine(
            "usage: new NAME --kind KIND --seed N [...] | glb NAME ... | textures [NAME ...] [--out DIR [--raw]]"
        );
        return 2;
}
return 0;

string? Take(string option) => options.Remove(option, out string? value) ? value : null;

void Done()
{
    if (options.Count > 0)
        throw new ArgumentException("unknown option: --" + string.Join(", --", options.Keys));
}

void New(string name)
{
    string path = Path.Combine(rocks, name + Extension);
    if (File.Exists(path))
        throw new InvalidOperationException($"{path} already exists. Delete it first, or edit it by hand.");
    var recipe = new RockRecipe(uint.Parse(Need("seed")), Need("kind"));
    recipe = recipe with
    {
        Radius = Number("radius", recipe.Radius),
        Lobes = (int)Number("lobes", recipe.Lobes),
        Lumpiness = Number("lumpiness", recipe.Lumpiness),
        Facets = (int)Number("facets", recipe.Facets),
        Gouges = (int)Number("gouges", recipe.Gouges),
        Craters = Take("craters") is { } craters ? int.Parse(craters) : null,
        Rocks = (int)Number("rocks", recipe.Rocks),
        RockAmp = Number("rock-amp", recipe.RockAmp),
        Roughness = Number("roughness", recipe.Roughness),
        Value = Number("value", recipe.Value),
    };
    Done();
    File.WriteAllText(path, recipe.Create());
    Console.WriteLine($"wrote {path}\nnext: dotnet run tools/asteroid-gen.cs -- glb {name}");

    string Need(string option) => Take(option) ?? throw new ArgumentException($"--{option} is required");
    float Number(string option, float normal) => Take(option) is { } text ? float.Parse(text) : normal;
}

JsonDocument Load(string name) => JsonDocument.Parse(File.ReadAllBytes(Path.Combine(rocks, name + Extension)));

void Glb(string name, string folder)
{
    using var rock = Load(name);
    Directory.CreateDirectory(folder);
    byte[] glb = RockGlb.Write(rock.RootElement, RockMesh.Build(rock.RootElement));
    File.WriteAllBytes(Path.Combine(folder, name + ".glb"), glb);
    Console.WriteLine($"{name}.glb: {glb.Length / 1e6:F1} MB");
}

// Compressed for the graphics card, with mipmaps, fitted to the model that is there already.
void Textures(string name, string folder, bool raw)
{
    using var rock = Load(name);
    var mesh = RockGlb.Read(File.ReadAllBytes(Path.Combine(rocks, name + ".glb")));
    var watch = Stopwatch.StartNew();
    List<string> times = [];
    var textures = new RockTextures(rock.RootElement, mesh);
    textures.Bake(Step);
    List<(string Name, Map Map)> maps = [("normal", textures.Normal), ("albedo", textures.Albedo), ("orm", textures.Orm)];
    if (textures.Glow is { } glow)
        maps.Add(("glow", glow));
    byte[][] packed = [];
    Step("compress", () => packed = [.. maps.Select(m => BlockCompress.WithMipmaps(m.Map, m.Name == "normal"))]);
    Console.WriteLine($"{name}: {watch.ElapsedMilliseconds} ms ({string.Join(", ", times)})");
    Directory.CreateDirectory(folder);
    foreach (var ((kind, map), data) in maps.Zip(packed))
    {
        File.WriteAllBytes(Path.Combine(folder, $"{name}_{kind}.bin"), data);
        if (raw)
            File.WriteAllBytes(Path.Combine(folder, $"{name}_{kind}.rgba"), MemoryMarshal.AsBytes(map.Pixels.AsSpan()));
    }

    void Step(string what, Action run)
    {
        var step = Stopwatch.StartNew();
        run();
        times.Add($"{what} {step.ElapsedMilliseconds}");
    }
}
