// Headless tests for the asteroid generator (asteroids/). The shipped models must still be what their settings files
// describe: textures are made from the settings but worn by the model, so if the two drift apart, relief and shadows
// land in the wrong places. Also makes a new rock of every kind. Console PASS/FAIL, exits non-zero on any failure.
using System.Numerics;
using System.Text.Json;
using StellarAllegiance.Asteroids;

int failures = 0;
void Check(bool cond, string label)
{
    Console.WriteLine($"{(cond ? "PASS" : "FAIL")}: {label}");
    if (!cond)
        failures++;
}

string assets = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../client/assets/asteroids"));
string[] shipped = [.. Directory.GetFiles(assets, "*.glb").Order()];
Check(shipped.Length > 0, $"found {shipped.Length} shipped rocks");
foreach (string path in shipped)
{
    string name = Path.GetFileNameWithoutExtension(path),
        settings = Path.ChangeExtension(path, ".rock.json");
    if (!File.Exists(settings))
    {
        Check(false, $"{name} has a settings file");
        continue;
    }
    using var rock = JsonDocument.Parse(File.ReadAllBytes(settings));
    float radius = rock.RootElement.GetProperty("radius").GetSingle();
    RockMesh ours = RockMesh.Build(rock.RootElement),
        theirs = RockGlb.Read(File.ReadAllBytes(path));
    bool same = ours.Indices.AsSpan().SequenceEqual(theirs.Indices) && ours.Positions.Length == theirs.Positions.Length;
    float off = same ? ours.Positions.Zip(theirs.Positions, Vector4.Distance).Max() / radius : float.NaN;
    float turned = same ? ours.Normals.Zip(theirs.Normals, Vector4.Distance).Max() : float.NaN;
    float twisted = same ? ours.Tangents.Zip(theirs.Tangents, Vector4.Distance).Max() : float.NaN;
    float shifted = same ? ours.Uvs.Zip(theirs.Uvs, Vector2.Distance).Max() : float.NaN;
    Check(
        same && off < 0.001f && turned < 0.02f && twisted < 0.02f && shifted < 1e-6f,
        $"{name}: the model fits its settings (off by at most {off:E1} of its radius, normals {turned:E1}, tangents {twisted:E1})"
    );
}

foreach (string kind in RockRecipe.Kinds)
{
    var recipe = new RockRecipe(7, kind) { Radius = 12 };
    string text = recipe.Create();
    Check(
        text == recipe.Create() && text != (recipe with { Seed = 8 }).Create(),
        $"{kind}: the same seed gives the same rock, another seed another"
    );

    using var rock = JsonDocument.Parse(text);
    var mesh = RockMesh.Build(rock.RootElement, 16);
    float nearest = mesh.Positions.Min(p => p.Length()) / 12,
        farthest = mesh.Positions.Max(p => p.Length()) / 12;
    Check(
        nearest > 0.3f && farthest < 1.6f,
        $"{kind}: a sensible body ({nearest:F2} to {farthest:F2} radii from its centre)"
    );

    var textures = new RockTextures(rock.RootElement, mesh, 128);
    textures.Bake();
    Check(
        new[] { textures.Normal, textures.Albedo, textures.Orm }.All(m => m.Pixels.Distinct().Count() > 50),
        $"{kind}: textures have detail"
    );
    Check(textures.Glow is not null == (kind == "uranium"), $"{kind}: glows only if it is uranium");

    var again = RockGlb.Read(RockGlb.Write(rock.RootElement, mesh));
    Check(
        again.Positions.SequenceEqual(mesh.Positions)
            && again.Normals.SequenceEqual(mesh.Normals)
            && again.Tangents.SequenceEqual(mesh.Tangents)
            && again.Uvs.SequenceEqual(mesh.Uvs)
            && again.Indices.SequenceEqual(mesh.Indices),
        $"{kind}: survives a trip through .glb"
    );

    // 128 texels a face: 384x256, then 9 halvings, one 16-byte block per 4x4 texels
    Check(
        BlockCompress.WithMipmaps(textures.Normal, true).Length == 16 * (6144 + 1536 + 384 + 96 + 24 + 6 + 2 + 1 + 1),
        $"{kind}: every mipmap is there"
    );
}

// What the launcher writes and the game reads.
Check(
    RockCache.Rocks.SequenceEqual(shipped.Select(p => Path.GetFileNameWithoutExtension(p)!)),
    "the launcher and the game know every shipped rock"
);
string folder = Path.Combine(Path.GetTempPath(), $"rocks-{Guid.NewGuid():N}");
var cache = new RockCache(folder);
string lava = RockCache.Rocks.First(r => r.Contains("uranium"));
Check(cache.Missing().Count == shipped.Length && cache.Load(lava) is null, "an empty folder: every rock is missing");
var skin = RockSkin.Make(RockCache.SettingsOf(lava), 128);
cache.Save(lava, skin);
Check(
    cache.Load(lava) is { Glow: { } glowBack } back
        && back.Normal.Data.SequenceEqual(skin.Normal.Data)
        && back.Albedo.Data.SequenceEqual(skin.Albedo.Data)
        && glowBack.Data.SequenceEqual(skin.Glow!.Data)
        && (back.Normal.Width, back.Normal.Height) == (384, 256),
    "a saved rock comes back the same"
);
byte[] whole = File.ReadAllBytes(cache.PathOf(lava));
File.WriteAllBytes(cache.PathOf(lava), whole[..^1]);
Check(cache.Load(lava) is null && cache.Missing().Contains(lava), "a file cut short counts as missing, and is gone");

foreach (string rock in RockCache.Rocks) // stand-ins, so that only one is left to make
    if (rock != lava)
        File.WriteAllBytes(cache.PathOf(rock), whole);
File.WriteAllText(Path.Combine(folder, "asteroid-gone-0123456789abcdef.rock"), "");
List<float> seen = [];
cache.Fill((rock, of, done) => seen.Add(rock == 1 && of == 1 ? done : -1), new ParallelOptions());
Check(
    cache.Load(lava) is { Normal.Width: 3072 } && Directory.GetFiles(folder).Length == shipped.Length,
    "filling the folder makes the one missing rock and deletes what an older version left"
);
Check(seen is [0, .., 1] && seen.SequenceEqual(seen.Order()), "progress runs from 0 to 1");
using (var stop = new CancellationTokenSource())
{
    File.Delete(cache.PathOf(lava));
    bool stopped = false;
    try
    {
        cache.Fill((_, _, done) => stop.Cancel(), new ParallelOptions { CancellationToken = stop.Token });
    }
    catch (OperationCanceledException)
    {
        stopped = true;
    }
    Check(stopped && Directory.GetFiles(folder).Length == shipped.Length - 1, "stopping half way leaves no half files");
}
Directory.Delete(folder, recursive: true);

Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
return failures == 0 ? 0 : 1;
