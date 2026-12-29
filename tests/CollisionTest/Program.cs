using StellarAllegiance.Shared;

// Guard for the SHARED collision response the client and server both run. The server self-test
// already covers ConvexHull/SphereVsHull geometry; this pins the new kinematic response + the
// own-base dock-disc carve-out, which is exactly what makes the client predict the server's bounce.

int failures = 0;

void Check(string name, bool ok)
{
    Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}");
    if (!ok)
        failures++;
}

bool Near(float a, float b, float eps = 1e-3f) => MathF.Abs(a - b) <= eps;

// A square docking door: centre `c`, INWARD unit normal `n` (direction a ship travels entering),
// half-extent `e` on both in-plane axes. Used to build test doors without the full 5-marker parse.
DockFace SquareDoor(Vec3 c, Vec3 n, float e)
{
    Vec3 seed = MathF.Abs(n.Y) < 0.9f ? new Vec3(0, 1, 0) : new Vec3(1, 0, 0);
    Vec3 u = Vec3.Cross(n, seed);
    u *= 1f / u.Length();
    Vec3 v = Vec3.Cross(n, u);
    v *= 1f / v.Length();
    return new DockFace(c, n, u, v, e, e);
}

// A unit cube hull, axis-aligned at the origin (faces at ±1).
var cube = ConvexHull.Build(
    new[]
    {
        new Vec3(-1, -1, -1),
        new Vec3(1, -1, -1),
        new Vec3(-1, 1, -1),
        new Vec3(1, 1, -1),
        new Vec3(-1, -1, 1),
        new Vec3(1, -1, 1),
        new Vec3(-1, 1, 1),
        new Vec3(1, 1, 1),
    }
);

const float shipR = 0.5f;
const float rest = CollisionConfig.CollisionRestitution; // the shared constant IS the expectation

// 1) Sphere just inside the +X face → outward normal +X, penetration = radius − faceGap.
//    pos.X 1.4, faceGap = 1.0, so the 0.5-radius sphere overlaps by 0.5 − 0.4 = 0.1.
bool hit = Collide.SphereVsHull(new Vec3(1.4f, 0, 0), shipR, cube, default, Quat.Identity, 1f, out var n, out var pen);
Check("sphere-vs-cube: contacts +X face", hit && Near(n.X, 1f) && Near(n.Y, 0f) && Near(n.Z, 0f));
Check("sphere-vs-cube: penetration 0.1", Near(pen, 0.1f));

// 2) Bounce pushes the ship to the surface and reflects the inbound normal velocity: it applies
//    vel −= n·((1+rest)·vn), so an inbound vn = −1 (moving −X into the face) leaves
//    vx = −1 − (1+rest)·(−1) = rest.
//    EVERY restitution-dependent expectation below is DERIVED from `rest`, never a literal: the
//    suite silently rotted once when CollisionConfig.CollisionRestitution went 0.3 → 0.6 and four
//    hardcoded 0.3-era numbers stayed behind. Keep it that way.
const float bounceVx = rest;
var s = new ShipState { Pos = new Vec3(1.4f, 0, 0), Vel = new Vec3(-1, 0, 0) };
Collide.Bounce(ref s, n, pen, rest, out float vn);
Check("bounce: reports closing vn = −1", Near(vn, -1f));
Check("bounce: pushed out to x = 1.5", Near(s.Pos.X, 1.5f));
Check($"bounce: reflected vx = rest ({bounceVx:0.###})", Near(s.Vel.X, bounceVx));

// 3) ResolveStatics over a body list: an asteroid hull bounces the ship out.
var rock = Collide.StaticBody.AsteroidHull(cube, default, Quat.Identity, 1f);
var st = new ShipState { Pos = new Vec3(1.4f, 0, 0), Vel = new Vec3(-1, 0, 0) };
bool any = Collide.ResolveStatics(
    ref st,
    shipR,
    new[] { rock },
    localTeam: -1,
    0,
    rest,
    CollisionConfig.DockFaceDepth,
    out _
);
Check("resolve-statics: asteroid bounces ship out", any && Near(st.Pos.X, 1.5f));

// 4) Own-base dock-door carve-out: a door at the +X face (inward normal −X, the way a ship enters)
//    lets the OWN team's ship through (no bounce), while an ENEMY ship still bounces off the hull.
var doors = new[] { SquareDoor(new Vec3(1, 0, 0), new Vec3(-1, 0, 0), 7f) };
var baseBody = Collide.StaticBody.BaseHull(
    cube,
    default,
    team: 0,
    doors,
    DockRules.UnknownStationClass,
    DockRules.LargestFaceIndex(doors)
);

var own = new ShipState { Pos = new Vec3(1.4f, 0, 0), Vel = new Vec3(-1, 0, 0) };
Collide.ResolveStatics(ref own, shipR, new[] { baseBody }, localTeam: 0, 0, rest, CollisionConfig.DockFaceDepth, out _);
Check("own base: dock door lets ship through (no bounce)", Near(own.Pos.X, 1.4f) && Near(own.Vel.X, -1f));

var enemy = new ShipState { Pos = new Vec3(1.4f, 0, 0), Vel = new Vec3(-1, 0, 0) };
Collide.ResolveStatics(ref enemy, shipR, new[] { baseBody }, localTeam: 1, 0, rest, CollisionConfig.DockFaceDepth, out _);
Check("enemy base: solid hull bounces ship out", Near(enemy.Pos.X, 1.5f));

// 4b) Angle-of-attack gate: the dock skip demands the velocity DIRECTION close on the door inside
//     the 45° cone — speed is irrelevant, and a parked ship passes trivially — otherwise the
//     (uncarved) aperture is solid shell. Same door as above: inward normal −X; the ship overlaps
//     the +X face (pen 0.1 ⇒ bounce → x=1.5).
var slide = new ShipState { Pos = new Vec3(1.4f, 0, 0), Vel = new Vec3(0, 0, 5) };
Collide.ResolveStatics(ref slide, shipR, new[] { baseBody }, localTeam: 0, 0, rest, CollisionConfig.DockFaceDepth, out _);
Check("aoa gate: parallel slide across the door bounces", Near(slide.Pos.X, 1.5f));

// Cone probes sit ABOVE the direction deadzone (|v| > 2) so the angle itself is what's tested.
var shallow = new ShipState { Pos = new Vec3(1.4f, 0, 0), Vel = new Vec3(-3, 3.3f, 0) }; // ~47.7° off-normal
Collide.ResolveStatics(ref shallow, shipR, new[] { baseBody }, localTeam: 0, 0, rest, CollisionConfig.DockFaceDepth, out _);
Check("aoa gate: just outside the 45° cone bounces", Near(shallow.Pos.X, 1.5f));

var steep = new ShipState { Pos = new Vec3(1.4f, 0, 0), Vel = new Vec3(-3, 2.7f, 0) }; // ~42° off-normal
Collide.ResolveStatics(ref steep, shipR, new[] { baseBody }, localTeam: 0, 0, rest, CollisionConfig.DockFaceDepth, out _);
Check("aoa gate: just inside the 45° cone glides through", Near(steep.Pos.X, 1.4f) && Near(steep.Vel.Y, 2.7f));

var crawl = new ShipState { Pos = new Vec3(1.4f, 0, 0), Vel = new Vec3(-3, 0, 0) }; // face-on, directional but slow
Collide.ResolveStatics(ref crawl, shipR, new[] { baseBody }, localTeam: 0, 0, rest, CollisionConfig.DockFaceDepth, out _);
Check("aoa gate: slow face-on approach glides through (no speed floor)", Near(crawl.Pos.X, 1.4f));

var parked = new ShipState { Pos = new Vec3(1.4f, 0, 0), Vel = default }; // zero velocity = no direction to reject
Collide.ResolveStatics(ref parked, shipR, new[] { baseBody }, localTeam: 0, 0, rest, CollisionConfig.DockFaceDepth, out _);
Check("aoa gate: parked ship touching the face glides through", Near(parked.Pos.X, 1.4f));

// Sub-deadzone motion has no meaningful direction (brake wobble at the face must not flicker the
// gate off), so even a tiny OUTWARD drift still counts as parked-on-face.
var wobble = new ShipState { Pos = new Vec3(1.4f, 0, 0), Vel = new Vec3(0.9f, 0, 0) }; // |v| < 2 u/s deadzone
Collide.ResolveStatics(ref wobble, shipR, new[] { baseBody }, localTeam: 0, 0, rest, CollisionConfig.DockFaceDepth, out _);
Check("aoa gate: sub-deadzone brake wobble still glides through", Near(wobble.Pos.X, 1.4f));

var receding = new ShipState { Pos = new Vec3(1.4f, 0, 0), Vel = new Vec3(5, 0, 0) }; // genuinely backing away
Collide.ResolveStatics(ref receding, shipR, new[] { baseBody }, localTeam: 0, 0, rest, CollisionConfig.DockFaceDepth, out _);
Check("aoa gate: receding ship gets pushed out, not docked", Near(receding.Pos.X, 1.5f));

// 5) Touches (audio probe) agrees with the geometry: overlapping = true, clear = false.
Check(
    "touches: overlapping ship reports contact",
    Collide.Touches(new Vec3(1.4f, 0, 0), default, shipR, new[] { rock }, -1, 0, CollisionConfig.DockFaceDepth)
);
Check(
    "touches: clear ship reports none",
    !Collide.Touches(new Vec3(3f, 0, 0), default, shipR, new[] { rock }, -1, 0, CollisionConfig.DockFaceDepth)
);

// 6) Rock tumble: the spin is deterministic (server/client parity) and the live rotation actually
//    moves the collision surface, so the hull tracks the rendered rock instead of staying frozen.
var (axis, speed) = Collide.RockSpin(0xABCDEF12);
var (axisB, speedB) = Collide.RockSpin(0xABCDEF12);
Check(
    "rockspin: deterministic for an id",
    Near(axis.X, axisB.X) && Near(axis.Y, axisB.Y) && Near(axis.Z, axisB.Z) && Near(speed, speedB)
);
Check("rockspin: unit axis", Near(axis.Length(), 1f));
Check("rockspin: rate in 0.03..0.15 band", speed >= 0.03f && speed <= 0.15f);

var spawn = Collide.RockRotation(0.3f, 0.7f, 1.1f);
var probe = new Vec3(1, 2, 3);
var at0 = Collide.RockRotationAt(spawn, axis, speed, 0f);
Check(
    "rockrotationat: t=0 is the spawn pose",
    Near(at0.Rotate(probe).X, spawn.Rotate(probe).X) && Near(at0.Rotate(probe).Y, spawn.Rotate(probe).Y)
);
var at5 = Collide.RockRotationAt(spawn, axis, speed, 5f);
Check(
    "rockrotationat: advances with time",
    !Near(at5.Rotate(probe).X, spawn.Rotate(probe).X) || !Near(at5.Rotate(probe).Y, spawn.Rotate(probe).Y)
);

// A sphere off the cube's +X face clears the axis-aligned face, but a 45° spin swings a corner out
// to meet it — proving SphereVsHull honours the live rotation the server/client now feed it.
var rot45 = Collide.RockRotationAt(Quat.Identity, new Vec3(0, 0, 1), (float)(System.Math.PI / 4), 1f);
bool clearWhenAligned = !Collide.SphereVsHull(new Vec3(1.5f, 0, 0), 0.3f, cube, default, Quat.Identity, 1f, out _, out _);
bool hitWhenSpun = Collide.SphereVsHull(new Vec3(1.5f, 0, 0), 0.3f, cube, default, rot45, 1f, out _, out _);
Check("spin: rotating the hull changes the contact", clearWhenAligned && hitWhenSpun);

// ---------------------------------------------------------------------------------------------
// COMPOUND (multi-hull) STATIC BODIES — the concavity win. A base baked with authored COL_ parts
// resolves against the DEEPEST-penetration sub-hull, so a ship bounces off the actual superstructure
// and passes through the gaps a single merged shrink-wrap would have (wrongly) filled.
// ---------------------------------------------------------------------------------------------

// Two separated unit cubes: A at x=-3 (faces ±1 → spans x ∈ [-4,-2]), B at x=+3 (x ∈ [2,4]).
ConvexHull CubeAt(float cx) =>
    ConvexHull.Build(
        new[]
        {
            new Vec3(cx - 1, -1, -1),
            new Vec3(cx + 1, -1, -1),
            new Vec3(cx - 1, 1, -1),
            new Vec3(cx + 1, 1, -1),
            new Vec3(cx - 1, -1, 1),
            new Vec3(cx + 1, -1, 1),
            new Vec3(cx - 1, 1, 1),
            new Vec3(cx + 1, 1, 1),
        }
    );
var cubeA = CubeAt(-3f);
var cubeB = CubeAt(3f);

// Merged shrink-wrap spans the whole x ∈ [-4,4] slab (its concavity is exactly the gap).
var mergedAB = ConvexHull.Build(
    new[]
    {
        new Vec3(-4, -1, -1),
        new Vec3(-2, -1, -1),
        new Vec3(-4, 1, -1),
        new Vec3(-2, 1, -1),
        new Vec3(-4, -1, 1),
        new Vec3(-2, -1, 1),
        new Vec3(-4, 1, 1),
        new Vec3(-2, 1, 1),
        new Vec3(2, -1, -1),
        new Vec3(4, -1, -1),
        new Vec3(2, 1, -1),
        new Vec3(4, 1, -1),
        new Vec3(2, -1, 1),
        new Vec3(4, -1, 1),
        new Vec3(2, 1, 1),
        new Vec3(4, 1, 1),
    }
);
var compound = Collide.StaticBody.BaseHull(
    mergedAB,
    new[] { cubeA, cubeB },
    center: default,
    team: 0,
    faces: System.Array.Empty<DockFace>(),
    DockRules.UnknownStationClass,
    -1
);

// Sphere contacting cube A (just off A's -X face at x=-4.4) resolves with A's normal (−X), not B's.
bool hitA = Collide.SphereVsBody(new Vec3(-4.4f, 0, 0), shipR, compound, out var na, out var pa);
Check(
    "compound: contacts cube A with A's −X normal",
    hitA && Near(na.X, -1f) && Near(na.Y, 0f) && Near(na.Z, 0f) && Near(pa, 0.1f)
);

// Sphere contacting cube B (just off B's +X face at x=4.4) resolves with B's normal (+X), not A's.
bool hitB = Collide.SphereVsBody(new Vec3(4.4f, 0, 0), shipR, compound, out var nb, out var pb);
Check("compound: contacts cube B with B's +X normal", hitB && Near(nb.X, 1f) && Near(pb, 0.1f));

// THE CONCAVITY WIN: a sphere centred in the empty gap (x=0) touches NEITHER sub-hull — a merged
// hull over the same cloud would (wrongly) report contact there.
bool gapClear = !Collide.SphereVsBody(new Vec3(0, 0, 0), shipR, compound, out _, out _);
bool mergedWouldHit = Collide.SphereVsHull(new Vec3(0, 0, 0), shipR, mergedAB, default, Quat.Identity, 1f, out _, out _);
Check("compound: no contact in the gap between parts", gapClear);
Check("compound: merged hull WOULD wrongly fill the gap", mergedWouldHit);

// Deepest-contact selection: a sphere overlapping BOTH cubes picks the deeper one. Place it so it
// digs 0.3 into A (x=-2 face, sphere at x=-1.8 ⇒ pen 0.5−0.2=0.3) but only 0.1 into B (x=2 face,
// sphere at x=-1.8 is 3.8 away — no B overlap). Instead centre it to straddle: shrink the gap idea —
// use a big sphere at the origin large enough to reach both, deeper toward A.
var bigCubeA = CubeAt(-1.2f); // A' spans x ∈ [-2.2,-0.2]
var bigCubeB = CubeAt(1.6f); // B' spans x ∈ [0.6,2.6]
var mergedBig = ConvexHull.Build(
    new[]
    {
        new Vec3(-2.2f, -1, -1),
        new Vec3(-0.2f, -1, -1),
        new Vec3(-2.2f, 1, -1),
        new Vec3(-0.2f, 1, -1),
        new Vec3(-2.2f, -1, 1),
        new Vec3(-0.2f, -1, 1),
        new Vec3(-2.2f, 1, 1),
        new Vec3(-0.2f, 1, 1),
        new Vec3(0.6f, -1, -1),
        new Vec3(2.6f, -1, -1),
        new Vec3(0.6f, 1, -1),
        new Vec3(2.6f, 1, -1),
        new Vec3(0.6f, -1, 1),
        new Vec3(2.6f, -1, 1),
        new Vec3(0.6f, 1, 1),
        new Vec3(2.6f, 1, 1),
    }
);
var compound2 = Collide.StaticBody.BaseHull(
    mergedBig,
    new[] { bigCubeA, bigCubeB },
    default,
    0,
    System.Array.Empty<DockFace>(),
    DockRules.UnknownStationClass,
    -1
);

// Sphere radius 0.8 at x=0: overlaps A' (right face x=−0.2, sphere reaches x=−0.8 ⇒ pen 0.8−0.2=0.6)
// and B' (left face x=0.6, sphere reaches x=0.8 ⇒ pen 0.8−0.6=0.2). Deeper = A' ⇒ normal +X (out of A').
bool bothHit = Collide.SphereVsBody(new Vec3(0, 0, 0), 0.8f, compound2, out var nBoth, out var pBoth);
Check("compound: deepest contact wins (cube A' over B')", bothHit && Near(nBoth.X, 1f) && Near(pBoth, 0.6f));

// Dock-door skip bypasses the WHOLE compound body (all sub-hulls), same as the single-hull carve-out.
// Door at cube A's −X face, inward normal +X (the way a docker at x=−4.4 moving +X would enter).
var discBody = Collide.StaticBody.BaseHull(
    mergedAB,
    new[] { cubeA, cubeB },
    default,
    team: 0,
    faces: new[] { SquareDoor(new Vec3(-4, 0, 0), new Vec3(1, 0, 0), 7f) },
    DockRules.UnknownStationClass,
    0
);
var docker = new ShipState { Pos = new Vec3(-4.4f, 0, 0), Vel = new Vec3(1, 0, 0) };
Collide.ResolveStatics(ref docker, shipR, new[] { discBody }, localTeam: 0, 0, rest, CollisionConfig.DockFaceDepth, out _);
Check("compound: own dock door skips the whole body (no bounce)", Near(docker.Pos.X, -4.4f) && Near(docker.Vel.X, 1f));
Check(
    "compound: dock door still bypasses when Touches probes",
    !Collide.Touches(
        new Vec3(-4.4f, 0, 0),
        new Vec3(1, 0, 0),
        shipR,
        new[] { discBody },
        localTeam: 0,
        0,
        CollisionConfig.DockFaceDepth
    )
);

// Regression guard: a SINGLE-hull StaticBody routed through SphereVsBody === the old SphereVsHull.
Collide.SphereVsHull(new Vec3(1.4f, 0, 0), shipR, cube, default, Quat.Identity, 1f, out var nRef, out var pRef);
var single = Collide.StaticBody.BaseHull(
    cube,
    default,
    team: 0,
    System.Array.Empty<DockFace>(),
    DockRules.UnknownStationClass,
    -1
);
bool sHit = Collide.SphereVsBody(new Vec3(1.4f, 0, 0), shipR, single, out var nS, out var pS);
Check(
    "single-hull via SphereVsBody === SphereVsHull",
    sHit && Near(nS.X, nRef.X) && Near(nS.Y, nRef.Y) && Near(nS.Z, nRef.Z) && Near(pS, pRef)
);

// ---------------------------------------------------------------------------------------------
// REAL BAKED ic_garrison.glb (the shipping garrison base):
// SimModel.FromGlb must expose the generated sub-hulls (tools/collision-hull --kind base: a voxel
// solid-fill decomposed by CoACD into convex parts) with the merged metrics UNCHANGED — the parts
// are each strictly interior to the visual convex hull, so they never enlarge the merged hull.
// Locate the repo GLB by probing up from the test binary (mirrors server/Assets/SimAssets.cs).
// ---------------------------------------------------------------------------------------------
string? FindBaseGlb()
{
    foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
    {
        var d = new DirectoryInfo(start);
        for (int up = 0; up < 8 && d is not null; up++, d = d.Parent)
        {
            string cand = Path.Combine(d.FullName, "client", "assets", "bases", "ic_garrison.glb");
            if (File.Exists(cand))
                return cand;
        }
    }
    return null;
}

string? glbPath = FindBaseGlb();
if (glbPath is null)
{
    Console.WriteLine("  [SKIP] ic_garrison.glb not found — skipping baked compound-hull check");
}
else
{
    var baseModel = SimModel.FromGlb(File.ReadAllBytes(glbPath), glbPath);
    Check(
        $"baked base: generated sub-hulls (COL_ parts) present (got {baseModel.Hulls.Count}, expect 8..512)",
        baseModel.Hulls.Count is >= 8 and <= 512
    );
    Check(
        $"baked base: merged LongestAxis unchanged (~121.558, got {baseModel.LongestAxis:0.######})",
        Near(baseModel.LongestAxis, 121.558006f, 1e-2f)
    );
    Check(
        $"baked base: merged BoundingRadius unchanged (~61.7290, got {baseModel.BoundingRadius:0.######})",
        Near(baseModel.BoundingRadius, 61.72901f, 1e-2f)
    );
    Check(
        $"baked base: merged Hull plane count unchanged (got {baseModel.Hull.Planes.Length}, expect 188)",
        baseModel.Hull.Planes.Length == 188
    );
    bool allNonDegenerate = true;
    bool allBounded = true;
    for (int i = 0; i < baseModel.Hulls.Count; i++)
    {
        if (baseModel.Hulls[i].Planes.Length <= 3)
            allNonDegenerate = false;
        // Every part is strictly interior to the merged hull (B1 containment bake), so its bounding
        // radius must be smaller than the merged envelope's.
        if (!(baseModel.Hulls[i].BoundingRadius < baseModel.BoundingRadius))
            allBounded = false;
    }
    Check("baked base: every sub-hull non-degenerate (>3 planes)", allNonDegenerate);
    Check("baked base: every sub-hull bounded by the merged hull", allBounded);

    // ---------------------------------------------------------------------------------------------
    // GROUPED DOCKING DOORS on the real ic_garrison.glb: HP_DockingEntrance markers chunk in FIVES
    // (1 face marker + 4 boundary markers) into TWO rectangular doors. The original rework
    // regression stays covered generically: no HP_DockingExit point may trigger a dock, while every
    // door centre must.
    // ---------------------------------------------------------------------------------------------
    float ws = CollisionConfig.BaseRadius * 2f / MathF.Max(1e-3f, baseModel.LongestAxis); // ≈ 1.481
    DockFace[] baseFaces = DockFaceParser.Build(baseModel.Hardpoints, ws);
    Check($"ic_garrison.glb: exactly two docking doors parsed (got {baseFaces.Length})", baseFaces.Length == 2);
    if (baseFaces.Length == 2)
    {
        const float shipR3 = CollisionConfig.ShipRadius; // 3
        const float depth = CollisionConfig.DockFaceDepth; // 9

        foreach (var (door, di) in baseFaces.Select((f, i) => (f, i)))
        {
            // (a) The door face centre DOES dock.
            Check(
                $"ic_garrison.glb door {di}: door-centre point DOES dock",
                Collide.IntersectsDockFace(door.Center, baseFaces, depth, shipR3)
            );

            // (b) Just past a rectangle edge (half-extent + shipRadius + margin) does NOT dock —
            //     but only if that probe doesn't land inside the OTHER door's slab.
            Vec3 pastEdgeU = door.Center + door.U * (door.Eu + shipR3 + 1f);
            Check(
                $"ic_garrison.glb door {di}: point past the U edge does NOT dock",
                !Collide.IntersectsDockFace(pastEdgeU, new[] { door }, depth, shipR3)
            );
            Vec3 pastEdgeV = door.Center + door.V * (door.Ev + shipR3 + 1f);
            Check(
                $"ic_garrison.glb door {di}: point past the V edge does NOT dock",
                !Collide.IntersectsDockFace(pastEdgeV, new[] { door }, depth, shipR3)
            );
        }

        // (c) The exit-tube regression, generalized: neither HP_DockingExit hardpoint (world-scaled)
        //     may intersect any dock face — launching ships must not instantly re-dock.
        int exits = 0;
        foreach (var hp in baseModel.Hardpoints)
        {
            if (!hp.Name.StartsWith("HP_DockingExit", StringComparison.Ordinal))
                continue;
            exits++;
            Check(
                $"ic_garrison.glb: exit hardpoint {hp.Name} does NOT dock",
                !Collide.IntersectsDockFace(hp.Pos * ws, baseFaces, depth, shipR3)
            );
        }
        Check($"ic_garrison.glb: two exit hardpoints present (got {exits})", exits == 2);

        // Sanity on the derived rectangles: one door per flight gallery, spanning the clear opening
        // of its green mouth (32.8 x 9.5 local), so both half-diagonals are 17.07. Matches bake.py's
        // dock_doors parse of the SAME markers.
        float HalfDiag(DockFace f) => MathF.Sqrt(f.Eu * f.Eu + f.Ev * f.Ev) / ws;
        float dLo = MathF.Min(HalfDiag(baseFaces[0]), HalfDiag(baseFaces[1]));
        float dHi = MathF.Max(HalfDiag(baseFaces[0]), HalfDiag(baseFaces[1]));
        Check(
            $"ic_garrison.glb doors: half-diagonals ≈ {{17.07, 17.07}} local (got {{{dLo:0.##}, {dHi:0.##}}})",
            Near(dLo, 17.07f, 0.25f) && Near(dHi, 17.07f, 0.25f)
        );
        // Door inward normals in the authored (z-up) frame: each gallery is one-way and the two run in
        // opposite directions — door 0 enters along +Y, door 1 along −Y.
        bool opposedY =
            baseFaces.Count(f => Near(f.Normal.Y, -1f, 1e-2f)) == 1
            && baseFaces.Count(f => Near(f.Normal.Y, 1f, 1e-2f)) == 1;
        Check("ic_garrison.glb doors: inward normals are -Y and +Y (authored frame)", opposedY);
    }
}

// ---------------------------------------------------------------------------------------------
// SYNTHETIC MULTI-DOOR PARSE: N docking faces per base (base.glb is just the N=1 case). Two groups
// of 5 HP_DockingEntrance markers (indices 0–4 = door A, 5–9 = door B), boundary markers SHUFFLED to
// prove the order-agnostic axis derivation. worldScale = 1 so authored == world.
// ---------------------------------------------------------------------------------------------
{
    var hps = new List<(string Name, Vec3 Pos, Vec3 Forward)>
    {
        // Door A: face at origin, inward normal +Z; boundary ±X (half 4) and ±Y (half 3), shuffled.
        ("HP_DockingEntrance_0", new Vec3(0, 0, 0), new Vec3(0, 0, 1)),
        ("HP_DockingEntrance_1", new Vec3(0, 3, 0), new Vec3(0, 1, 0)),
        ("HP_DockingEntrance_2", new Vec3(-4, 0, 0), new Vec3(-1, 0, 0)),
        ("HP_DockingEntrance_3", new Vec3(0, -3, 0), new Vec3(0, -1, 0)),
        ("HP_DockingEntrance_4", new Vec3(4, 0, 0), new Vec3(1, 0, 0)),
        // Door B: face at (100,0,0), inward normal +X; boundary ±Y (half 2) and ±Z (half 5), shuffled.
        ("HP_DockingEntrance_5", new Vec3(100, 0, 0), new Vec3(1, 0, 0)),
        ("HP_DockingEntrance_6", new Vec3(100, 0, 5), new Vec3(0, 0, 1)),
        ("HP_DockingEntrance_7", new Vec3(100, -2, 0), new Vec3(0, -1, 0)),
        ("HP_DockingEntrance_8", new Vec3(100, 0, -5), new Vec3(0, 0, -1)),
        ("HP_DockingEntrance_9", new Vec3(100, 2, 0), new Vec3(0, 1, 0)),
        // A non-entrance hardpoint that must be ignored by the parser.
        ("HP_DockingExit_0", new Vec3(0, -20, 0), new Vec3(0, -1, 0)),
    };
    DockFace[] faces2 = DockFaceParser.Build(hps, 1f);
    Check($"multi-door: two doors parsed from 10 markers (got {faces2.Length})", faces2.Length == 2);
    if (faces2.Length == 2)
    {
        DockFace a = faces2[0],
            b = faces2[1];
        Check(
            "multi-door A: centre at origin, inward normal +Z",
            Near(a.Center.X, 0) && Near(a.Center.Y, 0) && Near(a.Center.Z, 0) && Near(a.Normal.Z, 1f, 1e-3f)
        );
        Check(
            "multi-door A: half-extents {4,3} (order-agnostic)",
            Near(MathF.Max(a.Eu, a.Ev), 4f, 1e-3f) && Near(MathF.Min(a.Eu, a.Ev), 3f, 1e-3f)
        );
        Check("multi-door B: centre at (100,0,0), inward normal +X", Near(b.Center.X, 100f) && Near(b.Normal.X, 1f, 1e-3f));
        Check(
            "multi-door B: half-extents {5,2} (order-agnostic)",
            Near(MathF.Max(b.Eu, b.Ev), 5f, 1e-3f) && Near(MathF.Min(b.Eu, b.Ev), 2f, 1e-3f)
        );

        const float shipR3 = CollisionConfig.ShipRadius;
        const float depth = CollisionConfig.DockFaceDepth;
        // A ship at door A's centre docks; a ship out at (50,0,0) — between the doors — docks at neither.
        Check(
            "multi-door: ship at door A centre docks",
            Collide.IntersectsDockFace(new Vec3(0, 0, 0), faces2, depth, shipR3)
        );
        Check(
            "multi-door: ship at door B centre docks",
            Collide.IntersectsDockFace(new Vec3(100, 0, 0), faces2, depth, shipR3)
        );
        Check(
            "multi-door: ship midway between doors docks at neither",
            !Collide.IntersectsDockFace(new Vec3(50, 0, 0), faces2, depth, shipR3)
        );
    }

    // Leftover-marker fallback: 6 entrance markers (not a multiple of 5) ⇒ one door + one legacy disc.
    var hps2 = new List<(string Name, Vec3 Pos, Vec3 Forward)>(hps.GetRange(0, 5))
    {
        ("HP_DockingEntrance_5", new Vec3(0, 50, 0), new Vec3(0, 1, 0)),
    };
    DockFace[] faces3 = DockFaceParser.Build(hps2, 1f);
    Check($"multi-door: 6 markers ⇒ 1 door + 1 legacy disc (got {faces3.Length} faces)", faces3.Length == 2);
}

// ---------------------------------------------------------------------------------------------
// LAUNCH-STATION-CLASSES DOCK RULES (2026-07-21): a restricted hull (LaunchClassMask != 0) gets a
// dock carve-out ONLY at own bases of an allowed station class, and there ONLY through the base's
// LARGEST door; unrestricted hulls (mask 0) keep every legacy behaviour above bit-for-bit.
// ---------------------------------------------------------------------------------------------
{
    const ushort shipyardMask = 1 << (int)StationClassId.Shipyard; // launch-station-classes: [shipyard]

    Check(
        "dockrules: mask 0 allows any class (incl. unknown)",
        DockRules.ClassAllowed(0, (byte)StationClassId.Garrison) && DockRules.ClassAllowed(0, DockRules.UnknownStationClass)
    );
    Check(
        "dockrules: shipyard mask allows shipyard only",
        DockRules.ClassAllowed(shipyardMask, (byte)StationClassId.Shipyard)
            && !DockRules.ClassAllowed(shipyardMask, (byte)StationClassId.Garrison)
            && !DockRules.ClassAllowed(shipyardMask, DockRules.UnknownStationClass)
    );
    Check(
        "dockrules: a ripcord receiver has no bay, whatever the mask says",
        !DockRules.ClassAllowed(0, (byte)StationClassId.Ripcord)
            && !DockRules.ClassAllowed(1 << (int)StationClassId.Ripcord, (byte)StationClassId.Ripcord)
    );

    // Two doors on the cube base: a big one carved into the +X face, a small one into −X.
    var bigDoor = SquareDoor(new Vec3(1, 0, 0), new Vec3(-1, 0, 0), 7f);
    var smallDoor = SquareDoor(new Vec3(-1, 0, 0), new Vec3(1, 0, 0), 2f);
    var twoDoors = new[] { bigDoor, smallDoor };
    Check(
        "dockrules: largest-face pick by area (tie → lowest index, empty → -1)",
        DockRules.LargestFaceIndex(twoDoors) == 0
            && DockRules.LargestFaceIndex(new[] { smallDoor, bigDoor }) == 1
            && DockRules.LargestFaceIndex(new[] { bigDoor, bigDoor }) == 0
            && DockRules.LargestFaceIndex(System.Array.Empty<DockFace>()) == -1
    );
    Check(
        "dockrules: allowed-face is -1 unrestricted / largest restricted",
        DockRules.AllowedFace(0, 0) == -1 && DockRules.AllowedFace(shipyardMask, 0) == 0
    );

    int largest = DockRules.LargestFaceIndex(twoDoors);
    var shipyardBase = Collide.StaticBody.BaseHull(cube, default, team: 0, twoDoors, (byte)StationClassId.Shipyard, largest);
    var garrisonBase = Collide.StaticBody.BaseHull(cube, default, team: 0, twoDoors, (byte)StationClassId.Garrison, largest);

    // Restricted hull at a class-DISALLOWED own base: fully solid, even dead-centre in the big door.
    var capAtGarrison = new ShipState { Pos = new Vec3(1.4f, 0, 0), Vel = new Vec3(-1, 0, 0) };
    Collide.ResolveStatics(
        ref capAtGarrison,
        shipR,
        new[] { garrisonBase },
        localTeam: 0,
        shipyardMask,
        rest,
        CollisionConfig.DockFaceDepth,
        out _
    );
    Check("restricted hull: own garrison-class base is solid (bounced)", Near(capAtGarrison.Pos.X, 1.5f));

    // Restricted hull at an ALLOWED base: the LARGEST door admits it…
    var capBigDoor = new ShipState { Pos = new Vec3(1.4f, 0, 0), Vel = new Vec3(-1, 0, 0) };
    Collide.ResolveStatics(
        ref capBigDoor,
        shipR,
        new[] { shipyardBase },
        localTeam: 0,
        shipyardMask,
        rest,
        CollisionConfig.DockFaceDepth,
        out _
    );
    Check(
        "restricted hull: shipyard's largest door admits it (no bounce)",
        Near(capBigDoor.Pos.X, 1.4f) && Near(capBigDoor.Vel.X, -1f)
    );

    // …but the SMALL side door stays solid for it, while an unrestricted hull still glides through.
    var capSmallDoor = new ShipState { Pos = new Vec3(-1.4f, 0, 0), Vel = new Vec3(1, 0, 0) };
    Collide.ResolveStatics(
        ref capSmallDoor,
        shipR,
        new[] { shipyardBase },
        localTeam: 0,
        shipyardMask,
        rest,
        CollisionConfig.DockFaceDepth,
        out _
    );
    Check("restricted hull: side door is solid for it (bounced)", Near(capSmallDoor.Pos.X, -1.5f));
    var scoutSmallDoor = new ShipState { Pos = new Vec3(-1.4f, 0, 0), Vel = new Vec3(1, 0, 0) };
    Collide.ResolveStatics(
        ref scoutSmallDoor,
        shipR,
        new[] { shipyardBase },
        localTeam: 0,
        0,
        rest,
        CollisionConfig.DockFaceDepth,
        out _
    );
    Check("unrestricted hull: side door still admits it (no bounce)", Near(scoutSmallDoor.Pos.X, -1.4f));

    // The doors of an enemy station open only to a hull that captures, and only once its shield is down. A wreck's
    // open to nobody.
    bool GetsIn(Collide.StaticBody body, int team, bool captures)
    {
        var pos = new Vec3(1.4f, 0, 0);
        var vel = new Vec3(-1, 0, 0);
        var ship = new ShipState { Pos = pos, Vel = vel };
        var bodies = new[] { body };
        const float depth = CollisionConfig.DockFaceDepth;
        bool bounced = Collide.ResolveStatics(ref ship, shipR, bodies, team, 0, rest, depth, out _, captures);
        bool window = Collide.InOwnDockWindow(pos, vel, bodies, team, 0, depth, shipR, captures);
        bool thud = Collide.Touches(pos, vel, shipR, bodies, team, 0, depth, captures);
        Check("dock window, thud and bounce agree on whether a door is open", window != bounced && window != thud);
        return window;
    }
    var openBase = garrisonBase with { OpenToCapture = true };
    var wreck = garrisonBase with { Wrecked = true };
    Check("capture: a shielded enemy station is solid", !GetsIn(garrisonBase, 1, captures: true));
    Check("capture: with its shield down it lets a capture hull in", GetsIn(openBase, 1, captures: true));
    Check("capture: other enemy hulls still bounce", !GetsIn(openBase, 1, captures: false));
    Check("capture: its own side docks as before", GetsIn(garrisonBase, 0, captures: false));
    Check("a wreck's doors are solid for its own side too", !GetsIn(wreck, 0, captures: false));

    // Touches mirrors the same gating (collision-thud parity with the bounce above).
    Check(
        "touches: restricted hull thuds in the side door",
        Collide.Touches(
            new Vec3(-1.4f, 0, 0),
            new Vec3(1, 0, 0),
            shipR,
            new[] { shipyardBase },
            0,
            shipyardMask,
            CollisionConfig.DockFaceDepth
        )
    );
    Check(
        "touches: restricted hull silent in the largest door",
        !Collide.Touches(
            new Vec3(1.4f, 0, 0),
            new Vec3(-1, 0, 0),
            shipR,
            new[] { shipyardBase },
            0,
            shipyardMask,
            CollisionConfig.DockFaceDepth
        )
    );

    // The onlyFace overload the filter rides on: exactly one door is tested.
    Check(
        "dock-face onlyFace: largest-only accepts a big-door point",
        Collide.IntersectsDockFace(new Vec3(1f, 0, 0), twoDoors, CollisionConfig.DockFaceDepth, shipR, 0)
    );
    Check(
        "dock-face onlyFace: largest-only rejects a small-door point",
        !Collide.IntersectsDockFace(new Vec3(-1f, 0, 0), twoDoors, CollisionConfig.DockFaceDepth, shipR, 0)
    );

    // REAL ic_shipyard.glb: two authored doors — the big +X capital entrance
    // (66x60 at world scale) and the small-craft hangar on its side (~37x19). LargestFaceIndex must pick the
    // capital entrance, and the restricted filter must reject a point in the top door.
    string? shipyard = null;
    foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
    {
        var d = new DirectoryInfo(start);
        for (int up = 0; up < 8 && d is not null; up++, d = d.Parent)
        {
            string cand = Path.Combine(d.FullName, "client", "assets", "bases", "ic_shipyard.glb");
            if (File.Exists(cand))
                shipyard = cand;
        }
    }
    if (shipyard is null)
        Console.WriteLine("  [SKIP] ic_shipyard.glb not found — skipping door-rule check");
    else
    {
        var yard = SimModel.FromGlb(File.ReadAllBytes(shipyard), shipyard);
        float yws = 111.35f * 2f / MathF.Max(1e-3f, yard.LongestAxis); // stations.yaml shipyard radius 111.35
        DockFace[] yardFaces = DockFaceParser.Build(yard.Hardpoints, yws);
        Check($"ic_shipyard.glb: two docking doors parsed (got {yardFaces.Length})", yardFaces.Length == 2);
        if (yardFaces.Length == 2)
        {
            int yl = DockRules.LargestFaceIndex(yardFaces);
            int ysmall = 1 - yl;
            Check(
                $"ic_shipyard.glb: largest door is the 66x60 capital entrance (got {yardFaces[yl].Eu * 2:0}x{yardFaces[yl].Ev * 2:0})",
                yardFaces[yl].Eu * yardFaces[yl].Ev > yardFaces[ysmall].Eu * yardFaces[ysmall].Ev
                    && MathF.Min(yardFaces[yl].Eu, yardFaces[yl].Ev) * 2f > 55f
            );
            Check(
                "ic_shipyard.glb: largest-only filter accepts the capital door centre",
                Collide.IntersectsDockFace(
                    yardFaces[yl].Center,
                    yardFaces,
                    CollisionConfig.DockFaceDepth,
                    CollisionConfig.ShipRadius,
                    yl
                )
            );
            Check(
                "ic_shipyard.glb: largest-only filter rejects the hangar door centre",
                !Collide.IntersectsDockFace(
                    yardFaces[ysmall].Center,
                    yardFaces,
                    CollisionConfig.DockFaceDepth,
                    CollisionConfig.ShipRadius,
                    yl
                )
            );
            Check(
                $"ic_shipyard.glb: one authored launch exit",
                yard.Hardpoints.Count(hp => hp.Name.StartsWith("HP_DockingExit", StringComparison.Ordinal)) == 1
            );
        }
    }
}

// ---------------------------------------------------------------------------------------------
// REAL ic_expansion.glb (the Expansion station): one gallery, in at the green mouth and out at the red
// one, baked solid like every other station's, and an open gap between its two blades.
// ---------------------------------------------------------------------------------------------
if (glbPath is not null)
{
    string path = Path.Combine(Path.GetDirectoryName(glbPath)!, "ic_expansion.glb");
    // Authored frame: +Z is up and ships leave along -Y; one mesh unit is one world unit.
    var station = SimModel.FromGlb(File.ReadAllBytes(path), path);
    Check($"ic_expansion.glb: compound sub-hulls baked (got {station.Hulls.Count})", station.Hulls.Count is >= 8 and <= 512);
    Check(
        $"ic_expansion.glb: drawn at the modelled size (longest axis {station.LongestAxis:0.##})",
        MathF.Abs(station.LongestAxis - 125.2f) < 0.05f
    );
    int doorCount = DockFaceParser.Build(station.Hardpoints, 1f).Length;
    Check($"ic_expansion.glb: one docking door (got {doorCount})", doorCount == 1);
    var exits = station.Hardpoints.Where(hp => hp.Name.StartsWith("HP_DockingExit", StringComparison.Ordinal)).ToArray();
    Check($"ic_expansion.glb: one launch point (got {exits.Length})", exits.Length == 1);
    bool Hits(Vec3 p, float r) => station.Hulls.Any(h => h.ResolveSphere(p, r, out _, out _));
    if (exits.Length == 1)
    {
        Vec3 launch = Vec3.Normalize(exits[0].Forward * -1f); // a node's forward points back into the bay
        Check("ic_expansion.glb: ships leave out of the red mouth", launch.Y < -0.999f);
        bool clear = true;
        for (float t = CollisionConfig.ShipRadius + 1.5f; t <= 90f; t += 0.5f)
            clear &= !Hits(exits[0].Pos + launch * t, CollisionConfig.ShipRadius);
        Check("ic_expansion.glb: the way out is clear past the blades", clear);
        Check("ic_expansion.glb: the gallery is solid", Hits(exits[0].Pos - launch * 15f, 0.1f));
    }
    Check("ic_expansion.glb: the gap between the blades is open", !Hits(new Vec3(4.4f, -45f, 7.2f), 2f));
    Check(
        "ic_expansion.glb: both blades are solid",
        Hits(new Vec3(4.4f, -45f, 20f), 0.5f) && Hits(new Vec3(4.4f, -45f, -8f), 0.5f)
    );
}

// ---------------------------------------------------------------------------------------------
// REAL ic_tactical.glb (the Tactical Center): one gallery under a slanted pylon, in at the green mouth
// and out at the red one, baked solid, with open air between the hangar and the parts above it.
// ---------------------------------------------------------------------------------------------
if (glbPath is not null)
{
    string path = Path.Combine(Path.GetDirectoryName(glbPath)!, "ic_tactical.glb");
    // Authored frame: +Z is up and ships leave along +Y; one mesh unit is one world unit.
    var station = SimModel.FromGlb(File.ReadAllBytes(path), path);
    Check($"ic_tactical.glb: compound sub-hulls baked (got {station.Hulls.Count})", station.Hulls.Count is >= 8 and <= 512);
    Check(
        $"ic_tactical.glb: drawn at the modelled size (longest axis {station.LongestAxis:0.##})",
        MathF.Abs(station.LongestAxis - 125.16f) < 0.05f
    );
    int doorCount = DockFaceParser.Build(station.Hardpoints, 1f).Length;
    Check($"ic_tactical.glb: one docking door (got {doorCount})", doorCount == 1);
    var exits = station.Hardpoints.Where(hp => hp.Name.StartsWith("HP_DockingExit", StringComparison.Ordinal)).ToArray();
    Check($"ic_tactical.glb: one launch point (got {exits.Length})", exits.Length == 1);
    bool Hits(Vec3 p, float r) => station.Hulls.Any(h => h.ResolveSphere(p, r, out _, out _));
    if (exits.Length == 1)
    {
        Vec3 launch = Vec3.Normalize(exits[0].Forward * -1f); // a node's forward points back into the bay
        Check("ic_tactical.glb: ships leave out of the red mouth", launch.Y > 0.999f);
        bool clear = true;
        for (float t = CollisionConfig.ShipRadius + 1.5f; t <= 90f; t += 0.5f)
            clear &= !Hits(exits[0].Pos + launch * t, CollisionConfig.ShipRadius);
        Check("ic_tactical.glb: the way out is clear", clear);
        Check("ic_tactical.glb: the gallery is solid", Hits(exits[0].Pos - launch * 15f, 0.1f));
    }
    Vec3[] inside =
    [
        new(0f, -25f, 12f), // wedge, upper shell
        new(0f, -25f, -0.5f), // wedge, lower shell
        new(0f, 30f, 10.5f), // neck
        new(20f, 34f, -1f), // pylon
        new(0f, 52.8f, 25f), // tower above the collar
        new(0f, 52.8f, -4f), // tower below it
    ];
    Check("ic_tactical.glb: hull, neck, pylon and tower are solid", inside.All(p => Hits(p, 0.1f)));
    Check(
        "ic_tactical.glb: the air under the wedge, the neck and the tower is open",
        !Hits(new Vec3(0f, -25f, -10f), 3f) && !Hits(new Vec3(0f, 30f, -5f), 3f) && !Hits(new Vec3(-2f, 52.8f, -18f), 3f)
    );
}

// ---------------------------------------------------------------------------------------------
// REAL ic_carrier.glb (the Carrier): a ship whose flight bay stays open, in at the stern's green mouth
// and out at the bow's red one. Ships collide as one hull today, so only the baked parts leave it open.
// ---------------------------------------------------------------------------------------------
if (glbPath is not null)
{
    string path = Path.Combine(Path.GetDirectoryName(glbPath)!, "..", "ships", "ic_carrier.glb");
    // Ship frame: +Y is up, +Z is the bow; one mesh unit is one world unit.
    var carrier = SimModel.FromGlb(File.ReadAllBytes(path), path);
    Check($"ic_carrier.glb: compound sub-hulls baked (got {carrier.Hulls.Count})", carrier.Hulls.Count is >= 8 and <= 512);
    Check(
        $"ic_carrier.glb: drawn at the modelled size (longest axis {carrier.LongestAxis:0.##})",
        MathF.Abs(carrier.LongestAxis - 100f) < 0.05f
    );
    int doorCount = DockFaceParser.Build(carrier.Hardpoints, 1f).Length;
    Check($"ic_carrier.glb: one docking door (got {doorCount})", doorCount == 1);
    int Count(string kind) => carrier.Hardpoints.Count(hp => hp.Name.StartsWith(kind, StringComparison.Ordinal));
    Check(
        "ic_carrier.glb: one launch point, one gun mount and two turret mounts",
        Count("HP_DockingExit") == 1 && Count("HP_Weapon") == 1 && Count("HP_Turret") == 2
    );
    bool Hits(Vec3 p, float r) => carrier.Hulls.Any(h => h.ResolveSphere(p, r, out _, out _));
    bool clear = true;
    for (float z = -110f; z <= 110f; z += 0.5f)
        foreach (float x in new[] { -6f, 0f, 6f })
            clear &= !Hits(new Vec3(x, 2.5f, z), CollisionConfig.ShipRadius);
    Check("ic_carrier.glb: a ship can fly straight through the bay", clear);
    Vec3[] inside =
    [
        new(0f, -5f, 10f), // hull under the bay
        new(0f, -4.5f, 38f), // bow under the mouth
        new(0f, 8.6f, 10f), // roof
        new(13f, 2.5f, 10f), // port wall
        new(-13f, 2.5f, 10f), // starboard wall
        new(11.9f, -6f, -35f), // port engine
        new(-11.9f, -6f, -35f), // starboard engine
        new(0f, -4f, -40f), // landing deck
    ];
    Check("ic_carrier.glb: floor, roof, walls, engines and deck are solid", inside.All(p => Hits(p, 0.1f)));
    Check("ic_carrier.glb: the gap between the engines is open", !Hits(new Vec3(0f, -11.5f, -35f), 2f));

    // The bay another ship meets: open it is the parts, closed the one hull over all of them.
    Check("ship bay: only a carrier has one", ShipBay.Build(new ShipClassDef(), carrier, 1f) is null);
    var bay = ShipBay.Build(new ShipClassDef { Roles = HullRoles.Carrier }, carrier, 1f)!;
    bool Meets(Vec3 at, ConvexHull[]? parts) =>
        Collide.ShipShipContact(
            at,
            Quat.Identity,
            null,
            CollisionConfig.ShipRadius,
            default,
            Quat.Identity,
            carrier.Hull,
            carrier.Hull.BoundingRadius,
            CollisionConfig.ShipRadius,
            out _,
            out _,
            null,
            parts
        );
    Vec3 middle = new(0f, 2.5f, 0f);
    Check("ship bay: closed it is solid, open it is not", Meets(middle, null) && !Meets(middle, bay.Parts));
    Check("ship bay: the walls stay solid when it is open", Meets(new Vec3(11f, 2.5f, 10f), bay.Parts));
    Quat turned = new(0f, MathF.Sin(0.6f), 0f, MathF.Cos(0.6f));
    Vec3 door = new Vec3(500f, -40f, 9f) + turned.Rotate(new Vec3(0f, 2.5f, -20.5f));
    Vec3 inward = turned.Rotate(new Vec3(0f, 0f, 60f));
    Vec3 drift = new(35f, 0f, -20f);
    Vec3 center = new(500f, -40f, 9f);
    Check(
        "ship bay: a ship crosses the door of a moving, turned carrier inbound only",
        bay.Crosses(door, drift + inward, center, turned, drift) && !bay.Crosses(door, drift - inward, center, turned, drift)
    );
}

// ---------------------------------------------------------------------------------------------
// REAL ic_teleport.glb (the Teleport Receiver): no docking doors, one arrival point at the lens
// centre facing out of the dish, and a bowl whose collision stays open along that axis.
// ---------------------------------------------------------------------------------------------
{
    string? receiver = null;
    foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
    {
        var d = new DirectoryInfo(start);
        for (int up = 0; up < 8 && d is not null; up++, d = d.Parent)
        {
            string cand = Path.Combine(d.FullName, "client", "assets", "bases", "ic_teleport.glb");
            if (File.Exists(cand))
                receiver = cand;
        }
    }
    if (receiver is null)
        Console.WriteLine("  [SKIP] ic_teleport.glb not found — skipping receiver check");
    else
    {
        // Authored frame: the dish opens along +Z, and one mesh unit is one world unit.
        var dish = SimModel.FromGlb(File.ReadAllBytes(receiver), receiver);
        Check(
            $"ic_teleport.glb: compound sub-hulls baked (got {dish.Hulls.Count})",
            dish.Hulls.Count >= 8 && dish.Hulls.Count <= 512
        );
        Check(
            $"ic_teleport.glb: drawn at the modelled size (longest axis {dish.LongestAxis:0.##})",
            MathF.Abs(dish.LongestAxis - 76.55f) < 0.05f
        );
        Check("ic_teleport.glb: no docking doors", DockFaceParser.Build(dish.Hardpoints, 1f).Length == 0);
        var exits = dish.Hardpoints.Where(hp => hp.Name.StartsWith("HP_DockingExit", StringComparison.Ordinal)).ToArray();
        Check($"ic_teleport.glb: one arrival point (got {exits.Length})", exits.Length == 1);
        if (exits.Length == 1)
        {
            Vec3 lens = exits[0].Pos;
            Vec3 launch = Vec3.Normalize(exits[0].Forward * -1f); // a node's forward points back into the bay
            Check("ic_teleport.glb: ships leave along the dish axis", launch.Z > 0.999f);
            bool Hits(Vec3 p, float r) => dish.Hulls.Any(h => h.ResolveSphere(p, r, out _, out _));
            bool clear = true;
            for (float t = CollisionConfig.ShipRadius + 1.5f; t <= 60f; t += 0.5f)
                clear &= !Hits(lens + launch * t, CollisionConfig.ShipRadius);
            Check("ic_teleport.glb: the way out of the dish is clear", clear);
            Check("ic_teleport.glb: the lens floor is solid", Hits(lens - launch * 4f, 0.1f));
            Check("ic_teleport.glb: the bowl wall is solid", Hits(new Vec3(27f, 0f, 36f), 0.5f));
        }
    }
}

// ---------------------------------------------------------------------------------------------
// SHIP-VS-SHIP (shared Pass C kernel + the client's local-share resolver). ShipShipContact is the
// contact math the server's CollideShips and the client's prediction both call; ResolveShipsLocal
// applies only the LOCAL ship's mass-weighted share of the server's impulse + push-out.
// ---------------------------------------------------------------------------------------------
{
    // (a) Hull-less pair: legacy equal-radius sphere overlap. A at x=0.8, B at origin, shipR 0.5
    //     ⇒ minD 1.0, dist 0.8, n = +X (b → a), pen = 0.2.
    bool ssHit = Collide.ShipShipContact(
        new Vec3(0.8f, 0, 0),
        Quat.Identity,
        null,
        shipR,
        new Vec3(0, 0, 0),
        Quat.Identity,
        null,
        shipR,
        shipR,
        out var ssN,
        out var ssPen
    );
    Check("ship-ship: sphere pair contacts with n = b→a (+X)", ssHit && Near(ssN.X, 1f) && Near(ssPen, 0.2f));
    bool ssClear = !Collide.ShipShipContact(
        new Vec3(1.2f, 0, 0),
        Quat.Identity,
        null,
        shipR,
        new Vec3(0, 0, 0),
        Quat.Identity,
        null,
        shipR,
        shipR,
        out _,
        out _
    );
    Check("ship-ship: separated sphere pair reports none", ssClear);

    // (b) Hull-aware: A's center (a shipR sphere) vs B's cube hull — same +X face contact as test 1.
    bool hullHit = Collide.ShipShipContact(
        new Vec3(1.4f, 0, 0),
        Quat.Identity,
        null,
        shipR,
        new Vec3(0, 0, 0),
        Quat.Identity,
        cube,
        cube.BoundingRadius,
        shipR,
        out var hn,
        out var hp
    );
    Check("ship-ship: sphere vs other's hull (+X face)", hullHit && Near(hn.X, 1f) && Near(hp, 0.1f));

    // (c) The mirrored case: A carries the hull, B is the sphere — the normal is negated to b → a.
    bool mirHit = Collide.ShipShipContact(
        new Vec3(0, 0, 0),
        Quat.Identity,
        cube,
        cube.BoundingRadius,
        new Vec3(1.4f, 0, 0),
        Quat.Identity,
        null,
        shipR,
        shipR,
        out var mn,
        out var mp
    );
    Check("ship-ship: own hull contact negates n to b→a (−X)", mirHit && Near(mn.X, -1f) && Near(mp, 0.1f));

    // (d) ResolveShipsLocal, equal masses (1 vs 1): the local ship takes HALF the push-out and half
    //     the restitution impulse. iA = iB = 1 ⇒ invSum = 2; n = +X, pen 0.2, relVn = −1, so
    //     Δv = −(1+rest)·relVn/invSum·iA = (1+rest)/2 ⇒ vx = −1 + (1+rest)/2. The push-out share
    //     Δpos = pen·(iA/invSum) = 0.2·(1/2) = 0.1 ⇒ x = 0.9 carries no restitution.
    const float equalShareVx = -1f + (1f + rest) / 2f;
    var others = new[] { new Collide.MovingShip(new Vec3(0, 0, 0), Quat.Identity, new Vec3(0, 0, 0), 1f, null, shipR) };
    var loc = new ShipState
    {
        Pos = new Vec3(0.8f, 0, 0),
        Vel = new Vec3(-1, 0, 0),
        Mass = 1f,
    };
    bool locHit = Collide.ResolveShipsLocal(ref loc, shipR, null, shipR, others, rest, out _);
    Check("ship-ship local: half push-out (x = 0.9)", locHit && Near(loc.Pos.X, 0.9f));
    Check($"ship-ship local: half impulse (vx = −1 + (1+rest)/2 = {equalShareVx:0.###})", Near(loc.Vel.X, equalShareVx));

    // (e) Mass weighting: a 3× heavier other ship ⇒ iA=1, iB=1/3, invSum=4/3. The light local ship
    //     absorbs the larger share (iA/invSum = 3/4): Δv = (1+rest)·1·(3/4) ⇒ vx = −1 + (1+rest)·3/4.
    //     The push-out Δpos = 0.2·(3/4) = 0.15 ⇒ x = 0.95 is again restitution-independent.
    const float heavyShare = 1f / (4f / 3f); // iA/invSum with iA = 1, invSum = 4/3
    const float heavyVx = -1f + (1f + rest) * heavyShare;
    var heavy = new[] { new Collide.MovingShip(new Vec3(0, 0, 0), Quat.Identity, new Vec3(0, 0, 0), 3f, null, shipR) };
    var loc2 = new ShipState
    {
        Pos = new Vec3(0.8f, 0, 0),
        Vel = new Vec3(-1, 0, 0),
        Mass = 1f,
    };
    Collide.ResolveShipsLocal(ref loc2, shipR, null, shipR, heavy, rest, out _);
    Check("ship-ship local: heavy other ⇒ larger local share (x = 0.95)", Near(loc2.Pos.X, 0.95f));
    Check($"ship-ship local: heavy other ⇒ vx = −1 + (1+rest)·3/4 = {heavyVx:0.###}", Near(loc2.Vel.X, heavyVx));

    // (f) Separating contact (relVn ≥ 0): overlap still pushes out, but NO impulse (same gate as the
    //     server's ResolveShipImpulse).
    var loc3 = new ShipState
    {
        Pos = new Vec3(0.8f, 0, 0),
        Vel = new Vec3(1, 0, 0),
        Mass = 1f,
    };
    Collide.ResolveShipsLocal(ref loc3, shipR, null, shipR, others, rest, out _);
    Check("ship-ship local: separating contact pushes out, keeps velocity", Near(loc3.Pos.X, 0.9f) && Near(loc3.Vel.X, 1f));

    // (g) The other ship's velocity feeds the relative-velocity gate: local drifting +X at 1 while a
    //     faster other chases at +2 ⇒ relVn = −1 (closing) despite the local ship moving away.
    //     Equal masses again, so the local share is (1+rest)/2 ⇒ vx = 1 + (1+rest)/2.
    const float chasedVx = 1f + (1f + rest) / 2f;
    var chasing = new[] { new Collide.MovingShip(new Vec3(0, 0, 0), Quat.Identity, new Vec3(2, 0, 0), 1f, null, shipR) };
    var loc4 = new ShipState
    {
        Pos = new Vec3(0.8f, 0, 0),
        Vel = new Vec3(1, 0, 0),
        Mass = 1f,
    };
    Collide.ResolveShipsLocal(ref loc4, shipR, null, shipR, chasing, rest, out _);
    Check(
        $"ship-ship local: chased from behind ⇒ knocked forward (vx = 1 + (1+rest)/2 = {chasedVx:0.###})",
        Near(loc4.Vel.X, chasedVx)
    );
}

// ---------------------------------------------------------------------------------------------
// .simmodel CODEC (shared/Collision/SimModelCodec.cs) — the server's hull cache AND the collision
// sidecars that are a packaged client's ONLY collision data (tools/collision-sidecars). The contract is
// exactness: a decoded model must resolve contacts bit-identically to one built from the GLB, or the
// client predicts a different bounce than the server resolves. So compare FLOAT BITS, never "near".
// Runs over every GLB the game collides with, so a new model that breaks the round trip fails here.
// ---------------------------------------------------------------------------------------------
Console.WriteLine();
Console.WriteLine("simmodel codec (hull cache + client collision sidecars):");
{
    static bool SameBits(float a, float b) => BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);
    static bool SameVec(Vec3 a, Vec3 b) => SameBits(a.X, b.X) && SameBits(a.Y, b.Y) && SameBits(a.Z, b.Z);
    static bool SameHull(ConvexHull a, ConvexHull b)
    {
        if (!SameBits(a.BoundingRadius, b.BoundingRadius) || !SameBits(a.LongestAxis, b.LongestAxis))
            return false;
        if (a.Planes.Length != b.Planes.Length)
            return false;
        for (int i = 0; i < a.Planes.Length; i++)
            if (!SameVec(a.Planes[i].N, b.Planes[i].N) || !SameBits(a.Planes[i].D, b.Planes[i].D))
                return false;
        return true;
    }
    static bool Partless(SimModel m) => m.Hulls.Count == 1 && ReferenceEquals(m.Hulls[0], m.Hull);
    static bool SameModel(SimModel a, SimModel b)
    {
        if (!SameHull(a.Hull, b.Hull) || a.Hardpoints.Count != b.Hardpoints.Count)
            return false;
        for (int i = 0; i < a.Hardpoints.Count; i++)
            if (
                a.Hardpoints[i].Name != b.Hardpoints[i].Name
                || !SameVec(a.Hardpoints[i].Pos, b.Hardpoints[i].Pos)
                || !SameVec(a.Hardpoints[i].Forward, b.Hardpoints[i].Forward)
            )
                return false;
        // Partless stays partless (its Hulls must ALIAS the merged hull again — same object, no drift);
        // a compound keeps every part, in order.
        if (Partless(a) != Partless(b) || a.Hulls.Count != b.Hulls.Count)
            return false;
        for (int i = 0; i < a.Hulls.Count; i++)
            if (!SameHull(a.Hulls[i], b.Hulls[i]))
                return false;
        return true;
    }

    string? assetsDir = glbPath is null ? null : Path.GetDirectoryName(Path.GetDirectoryName(glbPath));
    if (assetsDir is null)
        Console.WriteLine("  [SKIP] client/assets not found — skipping the codec round trip");
    else
    {
        // The same folder → pre-rotation table tools/collision-sidecars writes with.
        (string Folder, Quat Pre)[] folders =
        [
            ("bases", CollisionConfig.BaseModelRotation),
            ("ships", default),
            ("asteroids", default),
        ];
        int models = 0,
            exact = 0,
            compoundModels = 0;
        var broken = new List<string>();
        byte[]? garrisonBytes = null,
            garrisonKey = null;
        foreach (var (folder, pre) in folders)
        foreach (
            string glb in Directory
                .GetFiles(Path.Combine(assetsDir, folder), "*.glb")
                .OrderBy(f => f, StringComparer.Ordinal)
        )
        {
            byte[] data = File.ReadAllBytes(glb);
            var built = SimModel.FromGlb(data, Path.GetFileName(glb), pre);
            byte[] key = SimModelCodec.KeyHash(data, pre);
            byte[] encoded = SimModelCodec.Encode(key, built);
            models++;
            if (!Partless(built))
                compoundModels++;
            bool ok =
                SimModelCodec.TryDecode(encoded, out byte[] readKey, out SimModel? decoded)
                && decoded is not null
                && readKey.AsSpan().SequenceEqual(key)
                && SameModel(built, decoded)
                // Deterministic bytes: encoding what was decoded gives the same file (no hidden state).
                && SimModelCodec.Encode(readKey, decoded).AsSpan().SequenceEqual(encoded);
            if (ok)
                exact++;
            else
                broken.Add($"{folder}/{Path.GetFileName(glb)}");
            if (Path.GetFileName(glb) == "ic_garrison.glb")
                (garrisonBytes, garrisonKey) = (encoded, key);
        }
        Check(
            $"every collidable GLB round-trips BIT-EXACTLY ({exact}/{models}; {compoundModels} compound){(broken.Count > 0 ? " — broken: " + string.Join(", ", broken) : "")}",
            models > 0 && exact == models
        );
        Check("the set covers compound bases AND partless ships/asteroids", compoundModels > 0 && compoundModels < models);

        if (garrisonBytes is not null && garrisonKey is not null)
        {
            // Keys: the pre-rotation is part of the key (re-orienting a base invalidates what was built
            // from it); an identity rotation is the bare file hash.
            byte[] glb = File.ReadAllBytes(glbPath!);
            Check(
                "key: identity pre-rotation = SHA-256 of the GLB bytes",
                SimModelCodec.KeyHash(glb, default).AsSpan().SequenceEqual(System.Security.Cryptography.SHA256.HashData(glb))
                    && SimModelCodec.KeyHash(glb, Quat.Identity).AsSpan().SequenceEqual(SimModelCodec.KeyHash(glb, default))
            );
            Check(
                "key: a base's pre-rotation changes it",
                !SimModelCodec
                    .KeyHash(glb, CollisionConfig.BaseModelRotation)
                    .AsSpan()
                    .SequenceEqual(SimModelCodec.KeyHash(glb, default))
            );

            bool Reads(byte[] bytes, byte[]? expectKey = null)
            {
                using var ms = new MemoryStream(bytes);
                return SimModelCodec.TryRead(ms, expectKey, out _, out SimModel? m) && m is not null;
            }
            Check(
                "expected key: the right one reads, a wrong one is a miss (the server's stale-cache gate)",
                Reads(garrisonBytes, garrisonKey) && !Reads(garrisonBytes, new byte[SimModelCodec.KeyLength])
            );

            // Bad DATA must read as "not a model" — never throw, never allocate for a garbage count.
            bool threw = false;
            int rejected = 0,
                cases = 0;
            void Reject(byte[] bytes)
            {
                cases++;
                try
                {
                    if (!Reads(bytes))
                        rejected++;
                }
                catch (Exception)
                {
                    threw = true;
                }
            }
            for (int cut = 0; cut < garrisonBytes.Length; cut += Math.Max(1, garrisonBytes.Length / 64))
                Reject(garrisonBytes[..cut]); // every truncation point, header through the last sub-hull
            Reject(garrisonBytes[..^1]);
            byte[] badMagic = (byte[])garrisonBytes.Clone();
            badMagic[0] ^= 0xFF;
            Reject(badMagic);
            byte[] oldVersion = (byte[])garrisonBytes.Clone();
            oldVersion[4] = 1; // a v1 file (no sub-hull block): its owner must rebuild, not misread
            Reject(oldVersion);
            byte[] hugeCount = (byte[])garrisonBytes.Clone();
            int planeCountAt = 4 + 4 + SimModelCodec.KeyLength + 4 + 4; // magic, version, key, 2 floats
            BitConverter.TryWriteBytes(hugeCount.AsSpan(planeCountAt, 4), int.MaxValue);
            Reject(hugeCount);
            byte[] negativeCount = (byte[])garrisonBytes.Clone();
            BitConverter.TryWriteBytes(negativeCount.AsSpan(planeCountAt, 4), -1);
            Reject(negativeCount);
            Check(
                $"truncated / foreign / garbled bytes are rejected without throwing ({rejected}/{cases})",
                !threw && rejected == cases
            );
        }
    }
}

// ---------------------------------------------------------------------------------------------
// BROAD PHASE: SphereVsBody skips a rock whose bounding radius plus 4 ship radii doesn't reach the
// ship. The hull test reports contacts beyond the true surface near corners, so that slack must cover
// the furthest one on every rock shape, or skipping would change where ships bounce.
// ---------------------------------------------------------------------------------------------
if (glbPath is not null)
{
    string rocks = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(glbPath))!, "asteroids");
    float furthest = 0f; // in ship radii beyond the bounding radius
    string furthestRock = "";
    string[] files = Directory.GetFiles(rocks, "*.glb");
    foreach (string path in files)
    {
        ConvexHull hull = SimModel.FromGlb(File.ReadAllBytes(path), Path.GetFileName(path), default).Hull;
        foreach (float rockRadius in new[] { 10f, 40f, 190f })
        {
            float r = CollisionConfig.ShipRadius * hull.BoundingRadius / rockRadius; // in the hull's own space
            const int Directions = 20_000;
            for (int i = 0; i < Directions; i++)
            {
                // Evenly spread over the sphere (a Fibonacci spiral).
                float y = 1f - 2f * (i + 0.5f) / Directions;
                float ring = MathF.Sqrt(1f - y * y);
                float turn = i * 2.3999632f;
                var u = new Vec3(ring * MathF.Cos(turn), y, ring * MathF.Sin(turn));
                float last = float.PositiveInfinity; // contact this way
                foreach (var plane in hull.Planes)
                {
                    float toward = Vec3.Dot(plane.N, u);
                    if (toward > 1e-6f)
                        last = MathF.Min(last, (plane.D + r) / toward);
                }
                float beyond = (last - hull.BoundingRadius) / r;
                if (beyond > furthest)
                    (furthest, furthestRock) = (beyond, $"{Path.GetFileName(path)} at radius {rockRadius}");
            }
        }
    }
    Check(
        $"broad phase: no contact on {files.Length} rock shapes beyond the 4 ship radii of slack (furthest {furthest:0.00}, {furthestRock})",
        files.Length > 0 && furthest < 4f
    );
}

// ---------------------------------------------------------------------------------------------
// STRIPPED MODELS: a packaged or deployed game server has its GLBs reduced to geometry
// (tools/glb-geometry). Its hulls and hardpoints must stay bit-identical to the ones clients
// build from the full file, or it would collide ships differently from what they predict.
// ---------------------------------------------------------------------------------------------
if (glbPath is not null)
{
    string assetsDir = Path.GetDirectoryName(Path.GetDirectoryName(glbPath))!;
    byte[] noKey = new byte[SimModelCodec.KeyLength];
    long fullBytes = 0,
        strippedBytes = 0;
    foreach (string folder in new[] { "bases", "ships", "asteroids" })
    {
        Quat pre = folder == "bases" ? CollisionConfig.BaseModelRotation : default;
        var different = new List<string>();
        string[] models = Directory.GetFiles(Path.Combine(assetsDir, folder), "*.glb");
        foreach (string path in models)
        {
            byte[] full = File.ReadAllBytes(path);
            byte[] stripped = StellarAllegiance.Tools.GlbGeometry.Strip(full, path);
            fullBytes += full.Length;
            strippedBytes += stripped.Length;
            byte[] expected = SimModelCodec.Encode(noKey, SimModel.FromGlb(full, path, pre));
            byte[] actual = SimModelCodec.Encode(noKey, SimModel.FromGlb(stripped, path, pre));
            if (!expected.AsSpan().SequenceEqual(actual))
                different.Add(Path.GetFileName(path));
        }
        Check(
            $"stripped {folder}: {models.Length} models collide exactly like the full files (different: {string.Join(", ", different)})",
            models.Length > 0 && different.Count == 0
        );
    }
    Check(
        $"stripping drops the textures ({fullBytes / 1e6:0} MB to {strippedBytes / 1e6:0} MB, expect under a tenth)",
        strippedBytes < fullBytes / 10
    );
}

Console.WriteLine(failures == 0 ? "ALL TESTS PASSED" : $"{failures} TEST(S) FAILED");
return failures == 0 ? 0 : 1;
