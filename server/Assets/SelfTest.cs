using SimServer.Content;
using SimServer.Sim;
using StellarAllegiance.Shared;
using static StellarAllegiance.Shared.Vec3;

namespace SimServer.Assets;

// Sanity checks for the server-side collision pipeline, runnable via `--selftest` without a
// separate test-project restore (tests/CollisionTest mirrors these for CI). Covers the
// hand-rolled ConvexHull/QuickHull queries on a known cube and World's loading of the shared
// GLBs into a base hull + bay frame + per-rock hulls.
public static class SelfTest
{
    private static int _failures;

    public static int Run()
    {
        TestCubeHull();
        TestWorldModels();
        Console.WriteLine(_failures == 0 ? "SelfTest: ALL PASS" : $"SelfTest: {_failures} FAILURE(S)");
        return _failures == 0 ? 0 : 1;
    }

    private static void TestCubeHull()
    {
        var pts = new List<Vec3>();
        for (int x = -1; x <= 1; x += 2)
        for (int y = -1; y <= 1; y += 2)
        for (int z = -1; z <= 1; z += 2)
            pts.Add(new Vec3(x, y, z));

        var hull = ConvexHull.Build(pts);
        Check("cube: planes >= 6", hull.Planes.Length >= 6);
        Approx("cube: longestAxis", hull.LongestAxis, 2f);
        Approx("cube: boundingRadius", hull.BoundingRadius, MathF.Sqrt(3f));

        Check("cube: center sphere hits", hull.ResolveSphere(new Vec3(0, 0, 0), 0.5f, out _, out _));
        Check("cube: far point misses", !hull.ResolveSphere(new Vec3(2f, 0, 0), 0.5f, out _, out _));
        bool near = hull.ResolveSphere(new Vec3(1.4f, 0, 0), 0.5f, out Vec3 n, out float pen);
        Check("cube: near +X face hits", near);
        Approx("cube: +X normal.X", n.X, 1f, 0.01f);
        Approx("cube: penetration", pen, 0.1f, 0.01f);

        bool ray = hull.RayEntry(new Vec3(5f, 0, 0), new Vec3(-1f, 0, 0), 100f, 0f, out float t);
        Check("cube: ray enters", ray);
        Approx("cube: ray t", t, 4f, 0.01f);
        hull.RayEntry(new Vec3(5f, 0, 0), new Vec3(-1f, 0, 0), 100f, 0.5f, out float tm);
        Approx("cube: ray t (margin .5)", tm, 3.5f, 0.01f);
    }

    private static void TestWorldModels()
    {
        if (SimAssets.AssetsDir is null)
        {
            Console.WriteLine("  [skip] assets dir not found — cannot exercise World GLB models");
            return;
        }
        var content = ContentLoader.Load(
            Path.Combine(AppContext.BaseDirectory, "content", "core", "core.manifest.yaml"),
            Path.Combine(AppContext.BaseDirectory, "content", "core", "world.yaml")
        );
        var world = new World(1, content.World, content.Bases[0].MaxHealth, content.Start, content.Ships, content.Bases);
        Check("world: base hull loaded", world.BaseHull is not null);
        Check("world: base hull has planes", world.BaseHull is { Planes.Length: > 0 });

        // Compound superstructure: the baked base.glb carries the generated COL_ parts (tools/collision-hull
        // `--kind base`: a voxel solid-fill of the visual mesh greedy-merged into ~90 axis-aligned boxes that
        // SEAL the interior). This is the DEPLOY GUARD — if the bake is missing (or reverted to a single
        // welded mesh) BaseSubHulls collapses to 1 and this fails loudly, so ships would silently bounce
        // off (and fly through) the merged shrink-wrap again. The window is a sane cap, not the exact
        // count, so a re-bake at a different box_res stays green while a missing bake still fails.
        Check(
            $"world: base has generated sub-hulls (got {world.BaseSubHulls.Length}, expect 8..512)",
            world.BaseSubHulls.Length is >= 8 and <= 512
        );
        bool allSubHullsSolid = true;
        foreach (var sub in world.BaseSubHulls)
            if (sub.Planes.Length <= 3)
                allSubHullsSolid = false; // a real 3-D convex part is a tetrahedron (4) or more
        Check("world: every base sub-hull has >3 planes", allSubHullsSolid);
        Check("world: at least one docking exit", world.BaseExits.Length >= 1);
        Approx("world: EntryAxis is unit", world.BaseEntryAxis.Length(), 1f, 1e-3f);
        Check("world: rock bodies built", world.RockBodies.Count > 0);
        Approx(
            "world: base hull longest axis ~ 2R",
            world.BaseHull!.LongestAxis,
            World.BaseRadius * 2f,
            World.BaseRadius * 0.05f
        );
        Check("world: dock doors built (>=1)", world.BaseDockFaces.Length >= 1);
        bool faceNormalsUnit = true;
        bool faceAxesOrthonormal = true;
        foreach (var f in world.BaseDockFaces)
        {
            if (MathF.Abs(f.Normal.Length() - 1f) > 1e-3f)
                faceNormalsUnit = false;
            // U,V must be unit and mutually ⟂ and ⟂ N (a clean in-plane basis), and the door must
            // have a real area (positive half-extents) — degenerate doors would dock everywhere.
            float du = Dot(f.U, f.V),
                dun = Dot(f.U, f.Normal),
                dvn = Dot(f.V, f.Normal);
            if (
                MathF.Abs(f.U.Length() - 1f) > 1e-3f
                || MathF.Abs(f.V.Length() - 1f) > 1e-3f
                || MathF.Abs(du) > 1e-3f
                || MathF.Abs(dun) > 1e-3f
                || MathF.Abs(dvn) > 1e-3f
                || f.Eu <= 0f
                || f.Ev <= 0f
            )
                faceAxesOrthonormal = false;
        }
        Check("world: dock face normals are unit", faceNormalsUnit);
        Check("world: dock face axes orthonormal + positive extents", faceAxesOrthonormal);
        Console.WriteLine(
            $"  base: {world.BaseHull!.Planes.Length} planes, exits={world.BaseExits.Length} [{string.Join("; ", Array.ConvertAll(world.BaseExits, e => $"pos=({F(e.Pos)}) dir=({F(e.Dir)})"))}], EntryAxis=({F(world.BaseEntryAxis)}), dockFaces={world.BaseDockFaces.Length}, doorCenter=({F(world.BaseDoorCenter)}); rocks with hulls: {world.RockBodies.Count}"
        );

        // Ships catapult from a random DockingExit hardpoint along its launch axis — the OPPOSITE
        // of the node's inward-pointing forward — nudged out by warp-exit-offset + ShipRadius
        // (PlaceAtBase). EVERY authored exit must produce a valid spawn: unit axis, a real
        // hardpoint, and a spawn point that isn't deeply embedded (any residual overlap is a
        // damage-free pop).
        for (int i = 0; i < world.BaseExits.Length; i++)
        {
            var exit = world.BaseExits[i];
            Approx($"world: exit {i} axis is unit", exit.Dir.Length(), 1f, 1e-3f);
            Check($"world: exit {i} hardpoint is real (not the (0,0,0) fallback)", exit.Pos.LengthSquared() > 1f);
            Vec3 spawn = exit.Pos + exit.Dir * (World.ShipRadius + content.World.Mechanics.WarpExitOffset);
            // Clearance against the COMPOUND superstructure (the real bounce geometry), not the
            // merged shrink-wrap: the deepest contact across the authored sub-hulls is what
            // BounceShip would push out, so that's the penetration that must stay below ShipRadius
            // for a damage-free launch pop.
            float spawnPen = 0f;
            foreach (var sub in world.BaseSubHulls)
                if (sub.ResolveSphere(spawn, World.ShipRadius, out _, out float pen) && pen > spawnPen)
                    spawnPen = pen;
            Check(
                $"world: exit {i} spawn clears the bay mouth (deepest sub-hull penetration {spawnPen:0.##} < ShipRadius)",
                spawnPen < World.ShipRadius
            );
        }

        // Dock-face WINDOW reachability: for EVERY door (a base may author N), fire a ray from well
        // outside along the face's INWARD normal straight at the face centre. The bake no longer
        // carves an approach corridor — the aperture crust may sit AT the face plane — so the ray
        // only has to reach the dock trigger's depth window (within DockFaceDepth − ShipRadius of
        // the face): a face-on ship enters the skip window, and everything past that is skipped
        // geometry. A sub-hull further out than the window blocks the approach and fails the boot.
        // This mirrors the bake-time face-window validation.
        bool corridorsClear = true;
        foreach (var f in world.BaseDockFaces)
        {
            float probe = World.BaseRadius * 2f; // start outside the whole hull, aim inward at the face
            Vec3 origin = f.Center - f.Normal * probe; // approach side (opposite the inward normal)
            Vec3 dir = f.Normal;
            foreach (var sub in world.BaseSubHulls)
                // The face sits at t == probe; a sub-hull entered before the depth window begins
                // (t < probe − (DockFaceDepth − ShipRadius)) blocks the approach. Base sub-hulls
                // are identity-frame, world-scaled ⇒ ray in local == world.
                if (
                    sub.RayEntry(origin, dir, probe, 0f, out float th)
                    && th < probe - (World.DockFaceDepth - World.ShipRadius)
                )
                    corridorsClear = false;
        }
        Check("world: every dock approach reaches its face window without hitting a sub-hull", corridorsClear);

        // Per-type base roster (v37+): the garrison above is type 0; every OTHER runtime base type
        // (Outpost/Supremacy/Shipyard) must also load a compound hull with docking
        // doors + launch exits so constructor-built forward bases can be docked/launched through. Same
        // structural checks as the garrison, radius-relative (a base may author fewer sub-hulls than the
        // garrison's 8, so only assert >= 2 — a real compound decomposition, not a single shrink-wrap).
        // A ripcord receiver is the exception: no doors, and its one exit is where ships arrive.
        foreach (var bd in content.Bases)
        {
            byte t = bd.BaseTypeId;
            if (t == 0)
                continue; // garrison covered above
            var subs = world.BaseSubHullsOf(t);
            var exits = world.BaseExitsOf(t);
            var doors = world.BaseDockFacesOf(t);
            float typeR = world.BaseRadiusOf(t);
            Check($"world: base type {t} ({bd.Name}) hull loaded", world.BaseHullOf(t) is { Planes.Length: > 0 });
            Check($"world: base type {t} has compound sub-hulls (got {subs.Length}, expect >= 2)", subs.Length >= 2);
            Check($"world: base type {t} has >= 1 docking exit", exits.Length >= 1);
            bool receiver = content.StationCatalog.Any(s =>
                s.BaseTypeId == t && s.StationClass == (byte)StationClassId.Ripcord
            );
            if (receiver)
                Check($"world: base type {t} is a ripcord receiver with no dock door", doors.Length == 0);
            else
                Check($"world: base type {t} has >= 1 dock door", doors.Length >= 1);
            for (int i = 0; i < exits.Length; i++)
            {
                Approx($"world: base type {t} exit {i} axis is unit", exits[i].Dir.Length(), 1f, 1e-3f);
                Vec3 spawn = exits[i].Pos + exits[i].Dir * (World.ShipRadius + content.World.Mechanics.WarpExitOffset);
                float pen = 0f;
                foreach (var sub in subs)
                    if (sub.ResolveSphere(spawn, World.ShipRadius, out _, out float p) && p > pen)
                        pen = p;
                Check(
                    $"world: base type {t} exit {i} spawn clears the bay mouth (pen {pen:0.##} < ShipRadius)",
                    pen < World.ShipRadius
                );
            }
            bool typeCorridorsClear = true;
            foreach (var f in doors)
            {
                float probe = typeR * 2f;
                Vec3 origin = f.Center - f.Normal * probe;
                foreach (var sub in subs)
                    // Same window semantics as the garrison check above: the approach only has to
                    // stay clear until the dock trigger's depth window (uncarved aperture crust
                    // may sit at the face plane).
                    if (
                        sub.RayEntry(origin, f.Normal, probe, 0f, out float th)
                        && th < probe - (World.DockFaceDepth - World.ShipRadius)
                    )
                        typeCorridorsClear = false;
            }
            Check($"world: base type {t} every dock approach reaches its face window", typeCorridorsClear);
            Console.WriteLine(
                $"  base type {t} ({bd.Name}): {subs.Length} sub-hulls, {exits.Length} exits, {doors.Length} doors, radius {typeR:0.#}"
            );
        }

        TestShipHulls(world);
    }

    // Each ship class (+pod) loads a convex hull scaled to its client silhouette length, and that
    // hull both bounces a sphere driven into it and is entered by a bolt fired along its axis.
    private static void TestShipHulls(World world)
    {
        (byte cls, bool pod, string name, float target)[] kinds =
        {
            (0, false, "scout", 4.0f),
            (1, false, "fighter", 5.5f),
            (2, false, "bomber", 9.6f),
            (4, false, "miner", 6.5f),
            (7, false, "devastator", 75.0f), // v39 capital hull — collision-hull load + silhouette
            (30, false, "frigate", 66.7f),
            (31, false, "assault ship", 50.0f),
            (32, false, "cruiser", 100.0f),
            (0, true, "pod", 2.8f),
        };
        foreach (var (cls, pod, name, target) in kinds)
        {
            var body = world.ShipHull(cls, pod);
            Check($"ship {name}: hull loaded", body is not null);
            if (body is not World.ShipBody sb)
                continue;
            // Pre-scaled to the silhouette length: longest hull axis ≈ target (within 5%).
            Approx($"ship {name}: longest axis ~ target", sb.Hull.LongestAxis, target, target * 0.05f);
            // The ship center is inside its own hull → a sphere there must contact.
            Check($"ship {name}: center sphere hits", sb.Hull.ResolveSphere(default, World.ShipRadius, out _, out _));
            // A bolt fired from well outside, straight at the center, enters the hull.
            Vec3 o = new(0f, 0f, sb.BoundingRadius + 10f);
            bool ray = sb.Hull.RayEntry(o, new Vec3(0f, 0f, -1f), 100f, World.ProjectileRadius, out _);
            Check($"ship {name}: axial bolt enters hull", ray);
        }
    }

    private static void Check(string name, bool ok)
    {
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}");
        if (!ok)
            _failures++;
    }

    private static void Approx(string name, float got, float want, float tol = 1e-3f)
    {
        bool ok = MathF.Abs(got - want) <= tol;
        Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}: got {got:0.####}, want {want:0.####}");
        if (!ok)
            _failures++;
    }

    private static string F(Vec3 v) => $"{v.X:0.###}, {v.Y:0.###}, {v.Z:0.###}";
}
