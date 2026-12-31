using System.Collections.Generic;
using Godot;

// =====================================================================
//  GlbLoader.cs — CLIENT GLB HULL/BASE LOADING HELPERS
//
//  Shared plumbing for the documented GLB mesh convention (see
//  docs/GLB-AND-HARDPOINT-FORMAT.md §4): load an authored `.glb` in place of the
//  procedural placeholder, scale an arbitrary-scale art asset to the silhouette the
//  def-seeded hardpoints expect, and answer "does this GLB already carry its own HP_
//  node?" so a hand-authored mesh's nodes can override the markers. An authored hull keeps
//  its own baked PBR materials (friend/foe is read from the HUD, not a flat team tint).
//
//  ShipModelLoader and BaseModelLoader stay deliberately independent parallel files for
//  their own (placeholder geometry, FX) logic; only this asset-IO plumbing is shared.
// =====================================================================
public static class GlbLoader
{
    // res:// paths we've already failed to load, so a missing asset warns once and then
    // falls back silently (the procedural placeholder) instead of spamming per spawn.
    private static readonly HashSet<string> _missing = [];

    // Every scene loaded here, held for the life of the process. Dropping a scene's C# wrapper while
    // AssetPreloader still has the same path queued is not safe in Godot 4.8 (godotengine/godot#112067):
    // once the GC clears the wrapper, and until its finalizer has run, the resource cache still hands out
    // the native scene, whose binding is left with a dead GC handle. AssetPreloader's LoadThreadedGet then
    // logs "Handle is not initialized". If the finalizer wins instead, the GLB is read from disk again.
    private static readonly Dictionary<string, PackedScene> _scenes = [];

    // GD.Load a GLB scene and keep it (see _scenes), or null if it can't be loaded. Main thread only.
    // Load model scenes through this, never with a bare GD.Load whose result is dropped.
    public static PackedScene? LoadScene(string resPath)
    {
        if (_scenes.TryGetValue(resPath, out var kept))
            return kept;
        if (GD.Load<PackedScene>(resPath) is not { } scene)
            return null;
        _scenes[resPath] = scene;
        return scene;
    }

    // Instantiate the GLB at `resPath` as a Node3D, or null if it's absent/failed (the caller
    // then builds the procedural placeholder). Each call yields a fresh instance, so per-team
    // MaterialOverride and per-instance scaling don't leak across ships.
    public static Node3D? Load(string resPath)
    {
        if (_missing.Contains(resPath))
            return null;
        if (ResourceLoader.Exists(resPath) && LoadScene(resPath) is { } scene && scene.Instantiate() is Node3D root)
        {
            HideCollisionProxies(root, resPath);
            return root;
        }

        _missing.Add(resPath);
        Log.Warn($"[GlbLoader] '{resPath}' unavailable — using procedural placeholder");
        return null;
    }

    // Hide every COL_* MeshInstance3D in a freshly instantiated GLB. Those are the authored
    // convex COLLISION-PROXY parts baked into the .glb by tools/collision-hull (COL_<Name> nodes): the
    // shared/server + client hull pipeline consumes their geometry to build one convex hull per
    // part, but they must NEVER render. Hiding them here (rather than per-loader) covers bases and
    // ships alike — any future COL_-baked mesh is invisible by construction. Godot's importer
    // preserves node names, and only a `-col`/`-colonly` SUFFIX is an import hint, so the COL_
    // PREFIX is a safe, render-only marker. MeshAabb still walks these (visibility-agnostic), so
    // NormalizeLongestAxis is unaffected — the baked parts are validated to stay inside the visual
    // AABB, keeping the scale contract intact.
    // Where they are is looked up once per GLB: walking a model's nodes makes a lot of garbage.
    private static void HideCollisionProxies(Node root, string resPath)
    {
        if (!_proxies.TryGetValue(resPath, out var paths))
        {
            var found = new List<NodePath>();
            Find(root);
            _proxies[resPath] = paths = [.. found];

            void Find(Node node)
            {
                if (node is MeshInstance3D mi && mi.Name.ToString().StartsWith("COL_", System.StringComparison.Ordinal))
                    found.Add(root.GetPathTo(mi));
                foreach (Node child in node.GetChildren())
                    Find(child);
            }
        }
        foreach (var path in paths)
            root.GetNode<MeshInstance3D>(path).Visible = false;
    }

    private static readonly Dictionary<string, NodePath[]> _proxies = [];
    private static readonly Dictionary<string, HashSet<string>> _names = [];
    private static readonly Dictionary<string, float> _longest = [];

    // Uniform-scale `root` so its longest local axis equals `target` world units. Re-used
    // Allegiance hulls aren't authored at game scale, so this maps each to the placeholder
    // silhouette the fixed def hardpoints (muzzle +Z, nozzles −Z) were sized against. An
    // authored-to-scale mesh measures ≈ target and barely moves.
    public static void NormalizeLongestAxis(Node3D root, float target)
    {
        string resPath = root.SceneFilePath; // empty for a procedural placeholder
        if (!_longest.TryGetValue(resPath, out float longest))
        {
            Aabb box = MeshAabb(root);
            longest = Mathf.Max(box.Size.X, Mathf.Max(box.Size.Y, box.Size.Z));
            if (resPath.Length > 0)
                _longest[resPath] = longest;
        }
        if (longest > 1e-4f && target > 0f)
            root.Scale = Vector3.One * (target / longest);
    }

    // The names of all nodes in a hull, walked once per GLB. When a GLB author placed a hardpoint
    // (HP_<Kind>_<Index>) in-mesh, its node overrides the def-seeded marker, so the caller skips
    // adding a duplicate.
    public static HashSet<string> NamesIn(Node hull)
    {
        string resPath = hull.SceneFilePath; // empty for a procedural placeholder
        if (_names.TryGetValue(resPath, out var names))
            return names;
        names = [];
        Add(hull);
        if (resPath.Length > 0)
            _names[resPath] = names;
        return names;

        void Add(Node node)
        {
            names.Add(node.Name);
            foreach (Node child in node.GetChildren())
                Add(child);
        }
    }

    // Find every node whose name starts with `prefix` (e.g. "HP_Light_"), returning each node's
    // transform relative to `hull` (hull's own transform excluded — same subtree semantics as
    // NamesIn). Lets the loaders place beacons/markers at GLB-authored hardpoints instead of
    // def-seeded offsets. Walks the tree accumulating each node's transform, mirroring MeshAabb.
    public static List<(string Name, Transform3D Local)> FindHardpoints(Node hull, string prefix)
    {
        var found = new List<(string, Transform3D)>();

        void Recurse(Node node, Transform3D xform)
        {
            Transform3D local = node != hull && node is Node3D n3 ? xform * n3.Transform : xform;
            if (node != hull && node.Name.ToString().StartsWith(prefix))
                found.Add((node.Name, local));
            foreach (Node child in node.GetChildren())
                Recurse(child, local);
        }

        Recurse(hull, Transform3D.Identity);
        return found;
    }

    // Local-space box of every mesh in the subtree, for camera framing and sizing. Root's own transform is
    // excluded (measure a container whose child hull carries the scale/rotation, not the hull alone; see
    // ShipModelLoader.Build).
    public static Aabb MeshLocalAabb(Node3D root) => MeshAabb(root);

    // Combined AABB of every mesh in the subtree, in `root`'s local space (root's own transform
    // is ignored — it's the freshly-instantiated, not-yet-scaled hull node). Walks the tree
    // accumulating each node's transform and expands over each mesh AABB's 8 corners.
    private static Aabb MeshAabb(Node root)
    {
        bool found = false;
        Aabb acc = new();

        void Recurse(Node node, Transform3D xform)
        {
            Transform3D local = node != root && node is Node3D n3 ? xform * n3.Transform : xform;
            if (node is MeshInstance3D mi && mi.Mesh is Mesh mesh)
            {
                Aabb b = mesh.GetAabb();
                for (int i = 0; i < 8; i++)
                {
                    Vector3 p = local * b.GetEndpoint(i);
                    if (!found)
                    {
                        acc = new Aabb(p, Vector3.Zero);
                        found = true;
                    }
                    else
                        acc = acc.Expand(p);
                }
            }
            foreach (Node child in node.GetChildren())
                Recurse(child, local);
        }

        Recurse(root, Transform3D.Identity);
        return acc;
    }
}
