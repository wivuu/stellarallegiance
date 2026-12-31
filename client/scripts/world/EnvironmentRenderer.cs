using System;
using System.Collections.Generic;
using Godot;
using StellarAllegiance.Net;

// The per-sector shadow-occluder system: picks the bases + camera-near rocks that cast shadows into the
// sector dust, caches their LOCAL-frame outline points, and drives the SectorEnvironment
// sun/dust/shadow renderer. The coordinator's ApplySectorEnv seeds a sector here (sun/dust + initial
// occluders) and _Process re-gathers as the camera moves. A plain class (uses Godot math/mesh types, not a
// Node). WarmAsteroidVariant is static so AssetPreloader can warm the mesh-hull cache during the splash.
public sealed class EnvironmentRenderer
{
    private readonly SectorEnvironment? _sectorEnv; // sibling; drives per-sector sun + 3D dust clouds
    private readonly BaseRenderer _bases;
    private readonly AsteroidRenderer _rocks;

    public EnvironmentRenderer(SectorEnvironment? sectorEnv, BaseRenderer bases, AsteroidRenderer rocks)
    {
        _sectorEnv = sectorEnv;
        _bases = bases;
        _rocks = rocks;
    }

    // Shadow-casting occluders are chosen by CAMERA DISTANCE, not a flat count: every base in the sector
    // plus the rocks near the camera cast a shadow into the dust (DustShadowMap). The set is
    // re-evaluated as the camera moves (throttled by OccluderRegatherStep). A big rock reaches from farther
    // (its shadow is larger); a generous nearest-N backstop keeps a dense belt from building a thicket.
    private const float ShadowOccluderRadius = 2500f; // base camera-distance cut for a rock to cast (world units)
    private const float OccluderRegatherStep = 150f; // re-select the occluder set only after the camera moves this far
    private const int MaxShadowOccluders = 256; // safety backstop: keep at most the NEAREST this many in range
    private readonly List<(Node3D Node, ulong RockId, float D)> _occluderScratch = new(); // D = distance² to camera; bases have RockId 0 and sort first
    private readonly List<(Node3D Node, Vector3[] LocalVerts)> _sectorEnvOccluders = new();
    private readonly Dictionary<Node3D, Vector3[]> _hullVertCache = new(); // per-base LOCAL hull verts, built once
    private readonly Dictionary<ulong, Vector3[]> _rockVerts = new(); // the same per rock, shared between rocks of one mesh

    private Vector3 _lastOccluderCamPos = new(float.MaxValue, float.MaxValue, float.MaxValue);

    // Whether the current sector casts shadows (has a sun + dust). The coordinator guards its
    // per-frame re-gather on this so a sunless sector doesn't even compute a camera reference position.
    public bool CastsShadows => _sectorEnv is { CastsSectorShadows: true };

    // Seed a sector: anchor the move-throttle at `refPos` and drive the sun + dust + initial occluder
    // set. Mirrors the coordinator's old ApplySectorEnv body (minus the Starscape backdrop, which stays).
    public void ApplySector(uint sector, SectorEnv? env, Vector3 refPos)
    {
        // A launch from the sector already on screen changes nothing here; the camera's jump to the ship
        // makes Tick re-select the occluders.
        if (_sectorEnv is null || _sectorEnv.Shows(sector, env))
            return;
        _lastOccluderCamPos = refPos;
        _sectorEnv.Apply(sector, env, GatherShadowOccluders(sector, refPos));
    }

    // A sector row just streamed in (Welcome / MsgReveal): bake its dust in the background, a slice
    // per frame, so the first warp there only switches to it.
    public void PrewarmSector(uint sector, SectorEnv? env) => _sectorEnv?.PrewarmDust(sector, env);

    // Camera-distance occluder re-scan, throttled to when the camera has actually moved a meaningful step.
    // Sun + dust are static per sector, so this refreshes ONLY the set that casts shadows. Gated on the sector
    // actually casting them so sunless sectors idle.
    public void Tick(Vector3 refPos, uint viewSector)
    {
        if (_sectorEnv is not { CastsSectorShadows: true })
            return;
        if (refPos.DistanceSquaredTo(_lastOccluderCamPos) < OccluderRegatherStep * OccluderRegatherStep)
            return;
        _lastOccluderCamPos = refPos;
        long probe = FrameProbe.Now();
        _sectorEnv.UpdateOccluders(GatherShadowOccluders(viewSector, refPos));
        FrameProbe.Mark("occluders", probe);
    }

    // World teardown (WorldRenderer.Reset): drop the sector-env cache so the fresh Welcome rebuilds the
    // dust even for the same sector id (Reset frees the rocks that shade it).
    public void Invalidate() => _sectorEnv?.Invalidate();

    // Force the next Tick to re-gather the occluder set regardless of camera movement. Called when the
    // time-sliced rock insert queue finishes draining: the field just materialized around a possibly
    // stationary camera, which the movement throttle alone would never notice.
    public void MarkOccludersDirty() => _lastOccluderCamPos = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);

    // World teardown: clear the hull caches (their nodes are being freed) + reset the throttle.
    public void ClearCaches()
    {
        _hullVertCache.Clear();
        _rockVerts.Clear();
        _lastOccluderCamPos = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
    }

    // The shadow-casting occluders for `sector` given a camera/reference position: every base in the sector
    // (few, always worth a shadow) plus the nearest rocks within ShadowOccluderRadius (extended by each
    // rock's own radius so large rocks reach farther). Each is (its node, its LOCAL-frame hull vertices) for
    // DustShadowMap to draw at its current pose. Nearest-first, backstopped.
    private List<(Node3D Node, Vector3[] LocalVerts)> GatherShadowOccluders(uint sector, Vector3 refPos)
    {
        _occluderScratch.Clear();
        foreach (var (node, _, _, _) in _bases.List)
            if (InSector(node, sector))
                _occluderScratch.Add((node, 0, 0f)); // bases always cast: sort ahead of every rock
        foreach (var (id, row) in _rocks.Rows)
        {
            // Everything here comes from the decoded rock ROW: an engine call per rock dominated the whole
            // pass in a 200-rock belt, and gathers re-run every 150u of camera travel.
            if (row.SectorId != sector)
                continue;
            float rockRadius = row.CurrentRadius > 0f ? row.CurrentRadius : row.Radius;
            float reach = ShadowOccluderRadius + rockRadius; // big rocks cast from farther out
            float d2 = new Vector3(row.PosX, row.PosY, row.PosZ).DistanceSquaredTo(refPos);
            if (d2 <= reach * reach && _rocks.Nodes.TryGetValue(id, out var n))
                _occluderScratch.Add((n, id, d2));
        }
        _occluderScratch.Sort((a, b) => a.D.CompareTo(b.D)); // nearest first (bases at 0)

        _sectorEnvOccluders.Clear();
        int take = Mathf.Min(_occluderScratch.Count, MaxShadowOccluders);
        for (int i = 0; i < take; i++)
        {
            var (node, rockId, _) = _occluderScratch[i];
            var verts = rockId != 0 ? RockVerts(rockId, node) : HullVertsFor(node);
            if (verts.Length >= 4)
                _sectorEnvOccluders.Add((node, verts));
        }
        return _sectorEnvOccluders;
    }

    // A rock is one mesh, so its hull is the mesh's own extremes, identical for every rock of a variant. Kept by
    // rock id so that a re-gather makes no engine calls (what is hung on the rock since, like shot marks, casts
    // no shadow of its own).
    private Vector3[] RockVerts(ulong id, Node3D node)
    {
        if (_rockVerts.TryGetValue(id, out var cached))
            return cached;
        return _rockVerts[id] = node is MeshInstance3D { Mesh: { } mesh } ? MeshExtremesOf(mesh) : [];
    }

    // Cache the (static, LOCAL-frame) hull verts per base so the throttled re-gather doesn't re-walk its
    // meshes every time it re-selects the set; cleared on world teardown.
    private Vector3[] HullVertsFor(Node3D node)
    {
        if (_hullVertCache.TryGetValue(node, out var cached))
            return cached;
        var verts = CollectHullVerts(node);
        _hullVertCache[node] = verts;
        return verts;
    }

    private static bool InSector(Node3D n, uint sector) => SectorView.InSector(n, sector);

    // Collect an occluder's silhouette-relevant vertices in the occluder NODE's LOCAL frame, reduced to
    // directional extremes. Local (not world) so that one set of points serves the rock however it has
    // tumbled since. Walks every MeshInstance3D under
    // `node` (a rock IS one; a base is a small hierarchy) so both come from their actual meshes.
    private static readonly List<Vector3> _hullVertScratch = new();

    private static Vector3[] CollectHullVerts(Node3D node)
    {
        _hullVertScratch.Clear();
        Transform3D rootInv = node.GlobalTransform.AffineInverse();
        CollectMeshVerts(node, rootInv, _hullVertScratch);
        return _hullVertScratch.Count >= 4 ? ShadowOutline.Extremes(_hullVertScratch, 48) : Array.Empty<Vector3>();
    }

    // Per-mesh LOCAL 48-direction extreme vertices. The raw surface readback (SurfaceGetArrays over
    // every vert) + reduction runs ONCE per Mesh — it used to run per NODE per world rebuild, and a
    // garrison-sized readback cost ~100ms inside the sector-apply frame. Hierarchy collection then just
    // transforms these few points per part and re-reduces the small union. Static: meshes are shared
    // resources, and AssetPreloader warms this per base/ship scene during the splash.
    private static readonly Dictionary<Mesh, Vector3[]> _meshExtremes = new();

    private static Vector3[] MeshExtremesOf(Mesh mesh)
    {
        if (_meshExtremes.TryGetValue(mesh, out var cached))
            return cached;
        var pts = new List<Vector3>();
        CollectSurfaceVerts(mesh, Transform3D.Identity, pts);
        var ext = pts.Count >= 4 ? ShadowOutline.Extremes(pts, 48) : Array.Empty<Vector3>();
        _meshExtremes[mesh] = ext;
        return ext;
    }

    private static void CollectMeshVerts(Node node, Transform3D rootInv, List<Vector3> outVerts)
    {
        // Not what casts no shadow, like a station's blinking lights: reading back their dozens of quads took over
        // 20 ms in the frame that a station came into view.
        if (node is MeshInstance3D { CastShadow: not GeometryInstance3D.ShadowCastingSetting.Off, Mesh: { } mesh } mi)
        {
            // The mesh's cached extremes into the occluder-root's local frame: undo the root, apply the
            // sub-mesh's own world placement. For a lone-mesh rock (mi is the root) this collapses to the
            // mesh extremes themselves. Extremes-of-transformed-extremes is the same 48-direction
            // approximation the dust shadows already live with.
            Transform3D x = rootInv * mi.GlobalTransform;
            foreach (var v in MeshExtremesOf(mesh))
                outVerts.Add(x * v);
        }
        foreach (var child in node.GetChildren())
            CollectMeshVerts(child, rootInv, outVerts);
    }

    // Warm every mesh under a base/ship scene: instantiate off-tree, bake each mesh's extreme-vert set
    // (the expensive readback above) AND its raycast BVH, then free. Called by AssetPreloader during the
    // splash so a first-sight base/ship insert does neither on a gameplay frame.
    public static void WarmModelScene(PackedScene scene)
    {
        if (scene.Instantiate() is not Node root)
            return;
        WarmMeshesUnder(root);
        root.QueueFree();
    }

    private static void WarmMeshesUnder(Node node)
    {
        if (node is MeshInstance3D mi && mi.Mesh is Mesh mesh)
        {
            MeshExtremesOf(mesh);
            MeshRaycaster.WarmMesh(mesh);
        }
        foreach (var child in node.GetChildren())
            WarmMeshesUnder(child);
    }

    private static void CollectSurfaceVerts(Mesh mesh, Transform3D xform, List<Vector3> outVerts)
    {
        for (int s = 0; s < mesh.GetSurfaceCount(); s++)
        {
            var arrays = mesh.SurfaceGetArrays(s);
            if (arrays.Count <= (int)Mesh.ArrayType.Vertex)
                continue;
            foreach (var v in arrays[(int)Mesh.ArrayType.Vertex].AsVector3Array())
                outVerts.Add(xform * v);
        }
    }

    // Startup warm (AssetPreloader, time-sliced during the splash/browser screen): pull the variant GLB into
    // the static mesh cache (GD.Load is near-free once the threaded load landed) and bake its shadow-occluder
    // extremes, so the first sector reveal does neither on a gameplay frame.
    public static void WarmAsteroidVariant(string variant)
    {
        var (mesh, _, _) = AsteroidRenderer.AsteroidMesh(variant);
        if (mesh is null)
            return;
        MeshRaycaster.WarmMesh(mesh); // beam/impact traces BVH, else baked at first in-flight hit
        MeshExtremesOf(mesh); // shadow-occluder extreme verts (shared by every rock of the variant)
        RockSpray.Warm(variant); // the chips broken out of it
    }
}
