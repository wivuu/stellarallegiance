using Godot;

namespace StellarAllegiance.Ui;

// =====================================================================
//  HangarModel.cs — THE HANGAR'S MODEL, WHILE IT IS NEEDED
//
//  Its textures take about 150 MB of graphics memory, and nobody sees them in flight. So Hud calls Unload
//  once the pilot is away from their bases, and Load when they come close to one or the ship is gone.
//  Loading runs in the background and takes half a second; LoadoutPreview stays dark until Scene is there.
//
//  Not for GlbLoader, which keeps every scene for good. Whoever takes Scene must not hold on to it.
// =====================================================================
public static class HangarModel
{
    private const string Path = "res://assets/hangar/ic_hangar.glb";

    private static PackedScene? _scene;
    private static bool _requested;
    private static bool _missing;
    private static ulong _startMs;

    // False when this build has no such model.
    public static bool Available => !_missing;

    // Loaded, or on its way.
    public static bool Held => _scene != null || _requested;

    public static bool Loading => _requested && Scene == null && !_missing;

    // Null until it is loaded.
    public static PackedScene? Scene
    {
        get
        {
            if (!_requested)
                return _scene;
            var status = ResourceLoader.LoadThreadedGetStatus(Path);
            if (status == ResourceLoader.ThreadLoadStatus.InProgress)
                return null;
            _requested = false;
            _scene =
                status == ResourceLoader.ThreadLoadStatus.Loaded
                    ? ResourceLoader.LoadThreadedGet(Path) as PackedScene
                    : null;
            if (_scene == null)
                Missing();
            else
                Log.Print($"[HangarModel] loaded in {Time.GetTicksMsec() - _startMs}ms");
            return _scene;
        }
    }

    // Starts loading, unless it is there or on its way. Called every frame, so it also takes in a finished load.
    public static void Load()
    {
        if (Scene != null || _requested || _missing)
            return;
        _startMs = Time.GetTicksMsec();
        _requested = ResourceLoader.Exists(Path) && ResourceLoader.LoadThreadedRequest(Path) == Error.Ok;
        if (!_requested)
            Missing();
    }

    // Lets go of it; the memory is free once no hangar stands any more. A load on its way can't be stopped, so
    // call this again until it is done.
    public static void Unload()
    {
        // Disposed rather than dropped: see GlbLoader about scenes left to the garbage collector.
        Scene?.Dispose();
        _scene = null;
    }

    private static void Missing()
    {
        _missing = true;
        Log.Warn($"[HangarModel] '{Path}' unavailable — ships are shown without the hangar");
    }
}
