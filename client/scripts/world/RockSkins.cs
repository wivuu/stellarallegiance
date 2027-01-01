using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;
using StellarAllegiance.Asteroids;
using StellarAllegiance.Shared;

// The asteroids' textures. They are not in the game's files: they are made on the player's computer, once, which
// keeps 150 MB out of the download (asteroids/RockCache.cs). Normally the Game Launcher has made them before the game
// starts. When it hasn't (the game was started without it, runs from source, or the launcher's try failed) the game
// makes them itself: small blurred ones at once, and the real ones in the background, which it saves for the next start.
public static class RockSkins
{
    private const int DraftFaceSize = 128; // against RockSkin.FullSize: 1/64 of the work

    // For tools that take pictures: no drafts, whatever it takes.
    public static bool WaitForAll { get; set; }

    private static readonly RockCache Cache = new(
        OS.GetEnvironment(LauncherContract.EnvRocks) is { Length: > 0 } folder ? folder : RockCache.DefaultFolder()
    );

    private sealed class Rock
    {
        public readonly List<StandardMaterial3D> Worn = [];
        public Look? Look;
    }

    private sealed record Look(ImageTexture Normal, ImageTexture Albedo, ImageTexture Orm, ImageTexture? Glow);

    private static readonly Dictionary<string, Rock> _rocks = [];
    private static readonly ConcurrentQueue<(string Variant, RockSkin Skin)> _made = new();
    private static readonly BlockingCollection<string> _toMake = [];
    private static Task? _maker;

    // Puts a rock's textures on `mat`, now or as soon as they exist. Main thread only.
    public static void Wear(string variant, StandardMaterial3D mat)
    {
        if (DisplayServer.GetName() == "headless")
            return;
        bool isNew = !_rocks.TryGetValue(variant, out var rock);
        if (rock is null)
            _rocks[variant] = rock = new Rock();
        rock.Worn.Add(mat);
        if (rock.Look is { } look)
            Put(look, mat);
        else if (isNew && Cache.Load(variant) is { } skin)
            Show(rock, skin);
        else if (isNew)
        {
            Show(rock, Make(variant, WaitForAll ? RockSkin.FullSize : DraftFaceSize, background: false));
            if (WaitForAll)
                return;
            _toMake.Add(variant);
            _maker ??= Task.Factory.StartNew(Work, TaskCreationOptions.LongRunning);
        }
    }

    // Shows what the background work has finished, one rock per call. Call it while no threaded load is running (see
    // AssetPreloader.MaxLoadsInFlight).
    public static void Tick()
    {
        if (_made.TryDequeue(out var made))
            Show(_rocks[made.Variant], made.Skin);
    }

    private static void Show(Rock rock, RockSkin skin)
    {
        rock.Look = new Look(
            Texture(skin.Normal, Image.Format.RgtcRg),
            Texture(skin.Albedo, Image.Format.BptcRgba),
            Texture(skin.Orm, Image.Format.BptcRgba),
            skin.Glow is { } glow ? Texture(glow, Image.Format.BptcRgba) : null
        );
        foreach (var mat in rock.Worn)
            Put(rock.Look, mat);

        static ImageTexture Texture(SkinMap map, Image.Format format)
        {
            using var image = Image.CreateFromData(map.Width, map.Height, true, format, map.Data);
            return ImageTexture.CreateFromImage(image);
        }
    }

    // What Godot's importer makes of a glTF material with these textures. The color stays: some rocks are tinted.
    private static void Put(Look look, StandardMaterial3D mat)
    {
        mat.AlbedoTexture = look.Albedo;
        mat.NormalEnabled = true;
        mat.NormalTexture = look.Normal;
        mat.Metallic = 1f;
        mat.MetallicTexture = look.Orm;
        mat.MetallicTextureChannel = BaseMaterial3D.TextureChannel.Blue;
        mat.Roughness = 1f;
        mat.RoughnessTexture = look.Orm;
        mat.RoughnessTextureChannel = BaseMaterial3D.TextureChannel.Green;
        mat.AOEnabled = true;
        mat.AOTexture = look.Orm;
        mat.AOTextureChannel = BaseMaterial3D.TextureChannel.Red;
        mat.TextureRepeat = false;
        if (look.Glow is null)
            return;
        mat.EmissionEnabled = true;
        mat.EmissionTexture = look.Glow;
    }

    // On every core for a draft the main thread waits for; on half of them in the background, as a match may be running.
    private static RockSkin Make(string variant, int faceSize, bool background)
    {
        int cores = System.Environment.ProcessorCount;
        var limits = new ParallelOptions { MaxDegreeOfParallelism = background ? Math.Max(1, cores / 2) : cores };
        return RockSkin.Make(RockCache.SettingsOf(variant), faceSize, limits: limits);
    }

    private static void Work()
    {
        foreach (string variant in _toMake.GetConsumingEnumerable())
        {
            try
            {
                var skin = Make(variant, RockSkin.FullSize, background: true);
                _made.Enqueue((variant, skin));
                Cache.Save(variant, skin);
                if (_toMake.Count == 0)
                    Log.Print($"[RockSkins] made the asteroids' textures, in {Cache.Folder}");
            }
            catch (Exception ex)
            {
                Log.Warn($"[RockSkins] {variant}: {ex.Message}"); // its draft stays on
            }
        }
    }
}
