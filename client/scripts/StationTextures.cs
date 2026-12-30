using System.Collections.Generic;
using Godot;

// The textures of the station models, about 75 MB of graphics memory each: nearly all a station takes up. Only the
// stations of the current match have theirs. Everything else about a station model (meshes, collision, trace trees,
// GPU pipelines) is small but slow to make, so AssetPreloader makes it for all of them behind the menus and it stays.
//
// A station is wanted from when it starts being built (ConstructionRenderer) or is first seen (BaseRenderer, which
// keeps it hidden until it is Ready and then fades it in). Loading happens in the background, one texture at a time.
// One that is only to be photographed for the menus (PartPicture) has them for that moment.
public static class StationTextures
{
    // Every match starts with one, so it never goes.
    private const string Always = BaseModelLoader.DefaultModel;

    // How long textures outlive the world that wanted them: the next one, or the same one after a reconnect, usually
    // wants them again.
    private const ulong KeepMs = 10_000;

    private enum State
    {
        Loaded,
        Loading,
        Gone,
    }

    private sealed class Model
    {
        public readonly List<(BaseMaterial3D Material, BaseMaterial3D.TextureParam Slot, string Path)> Slots = [];
        public readonly Dictionary<string, Texture2D?> Textures = []; // by path, null for one that failed; empty when Gone
        public State State;
    }

    private static readonly Dictionary<string, Model> _models = []; // by model name
    private static readonly HashSet<string> _wanted = [];
    private static readonly HashSet<string> _posing = []; // for its picture
    private static string? _loading; // the model whose textures are on their way
    private static string? _path; // the one being loaded now
    private static ulong _releaseAt;
    private static ulong _startMs; // of the load that is running

    // A background load is running.
    public static bool Busy => _path != null;

    // From AssetPreloader, once it is done with the model. It has its textures, as the scene brings them along.
    public static void Register(string name, PackedScene scene)
    {
        if (_models.ContainsKey(name) || scene.Instantiate() is not Node root)
            return;
        var model = _models[name] = new Model();
        var seen = new HashSet<Material>();
        Collect(root);
        root.Free();

        void Collect(Node node)
        {
            if (node is MeshInstance3D { Mesh: { } mesh })
                for (int i = 0; i < mesh.GetSurfaceCount(); i++)
                    if (mesh.SurfaceGetMaterial(i) is BaseMaterial3D material && seen.Add(material))
                        for (var slot = (BaseMaterial3D.TextureParam)0; slot < BaseMaterial3D.TextureParam.Max; slot++)
                            if (material.GetTexture(slot) is { ResourcePath.Length: > 0 } texture)
                            {
                                model.Slots.Add((material, slot, texture.ResourcePath));
                                model.Textures[texture.ResourcePath] = texture;
                            }
            foreach (var child in node.GetChildren())
                Collect(child);
        }
    }

    // This station is in the match, or about to be.
    public static void Want(string name) => _wanted.Add(name);

    public static void Pose(string name, bool on)
    {
        if (on)
            _posing.Add(name);
        else
            _posing.Remove(name);
    }

    // Its textures are here. True for a model that has none or isn't registered: there is nothing to wait for.
    public static bool Ready(string name) => !_models.TryGetValue(name, out var model) || model.State == State.Loaded;

    // The world went away, and with it whatever was wanted.
    public static void Forget()
    {
        if (_wanted.Count == 0)
            return;
        _wanted.Clear();
        _releaseAt = Time.GetTicksMsec() + KeepMs;
    }

    // Every frame.
    public static void Tick()
    {
        if (_loading != null)
        {
            Continue(_loading, _models[_loading]);
            return;
        }
        foreach (var (name, model) in _models)
        {
            bool wanted = name == Always || _wanted.Contains(name) || _posing.Contains(name);
            if (wanted && model.State == State.Gone)
            {
                model.State = State.Loading;
                _startMs = Time.GetTicksMsec();
                _loading = name;
                Continue(name, model);
                return;
            }
            if (!wanted && model.State == State.Loaded && Time.GetTicksMsec() >= _releaseAt)
                Release(model);
        }
    }

    private static void Continue(string name, Model model)
    {
        if (_path != null)
        {
            if (ResourceLoader.LoadThreadedGetStatus(_path) == ResourceLoader.ThreadLoadStatus.InProgress)
                return;
            Keep(model, _path, ResourceLoader.LoadThreadedGet(_path));
            _path = null;
        }
        foreach (var (_, _, path) in model.Slots)
            if (!model.Textures.ContainsKey(path))
            {
                ResourceLoader.LoadThreadedRequest(path);
                _path = path;
                return;
            }
        _loading = null;
        Apply(model);
        Log.Print($"[StationTextures] {name} loaded in {Time.GetTicksMsec() - _startMs}ms");
    }

    private static void Keep(Model model, string path, Resource? loaded)
    {
        model.Textures[path] = loaded as Texture2D;
        if (loaded is not Texture2D)
            Log.Warn($"[StationTextures] can't load {path}, the station stays without it");
    }

    private static void Apply(Model model)
    {
        foreach (var (material, slot, path) in model.Slots)
            Set(material, slot, model.Textures.GetValueOrDefault(path));
        model.State = State.Loaded;
    }

    private static void Release(Model model)
    {
        foreach (var (material, slot, _) in model.Slots)
            Set(material, slot, null);
        foreach (var texture in model.Textures.Values)
            texture?.Dispose(); // or it would wait for the garbage collector
        model.Textures.Clear();
        model.State = State.Gone;
    }

    // Which texture a material has doesn't change its shader, so this never compiles anything.
    private static void Set(BaseMaterial3D material, BaseMaterial3D.TextureParam slot, Texture2D? texture)
    {
        material.SetTexture(slot, texture);
        foreach (var copy in ModelPaint.CopiesOf(material))
        {
            copy.SetTexture(slot, texture);
            if (slot == BaseMaterial3D.TextureParam.Normal)
                copy.DetailNormal = texture;
        }
    }
}
