# collision-hull/ — compound collision-proxy baker for any mesh GLB

A visual GLB (a station, a ship, a round asteroid) is **one welded, concave visual mesh**. Both the
native sim server and the Godot client build collision geometry from the same GLB bytes, and by
default they wrap that whole cloud in a **single QuickHull convex hull** — a "shrink-wrap" balloon
fatter than the visible superstructure, so ships and bolts bounce off empty space between the spokes
and over the docking bay.

`bake.py` replaces that single hull with a **compound hull: one convex hull per part**. It GENERATES
those parts straight from the mesh volume (voxel solid-fill → seal → marching cubes → **CoACD
convex decomposition** → hull-clamp) and bakes each into the GLB as a small triangulated convex
mesh node named `COL_<Name>`. There is **no dock-corridor carve**: bases bake fully solid — docking
is handled in code by the runtime dock-face skip (`Collide.IntersectsDockFace` with its
angle-of-attack gate), whose depth window a docking ship enters before it contacts the aperture
crust. The visual mesh, its material, and every `HP_`
empty are left untouched; the client hides `COL_*` meshes at load so they never render
(`client/scripts/GlbLoader.HideCollisionProxies`). There is **no hand-authored spec** — the parts
are always regenerated from the mesh.

All tuning is via CLI args resolved from a per-`--kind` preset. Pick the kind, pass the GLB
(`--glb` is always required — no baked-in asset paths), optionally override a knob, run `--check`,
then bake.

## Scope caveat

The runtime consumes compound COL_ hulls **only for bases** (`server/Sim/World.cs` `LoadBase` →
`BaseSubHulls`). Ships and asteroids use the single merged hull (`LoadShipHull` reads `model.Hull`,
not `model.Hulls`). Baking a **ship** is metric-neutral and forward-safe but currently **unconsumed**
— use it for previewing/validating only, and **do not commit baked ship GLBs**. An `asteroid` kind is
an explicit non-goal for now.

## Usage

Dependencies are managed with [uv](https://docs.astral.sh/uv/) (see `pyproject.toml`); the first
`uv run` provisions the venv.

```bash
cd tools/collision-hull
uv run bake.py --kind base --glb ../../client/assets/bases/ic_outpost.glb --check   # validate only
uv run bake.py --kind base --glb ../../client/assets/bases/ic_outpost.glb          # validate + bake in place
uv run bake.py --kind base --glb PATH --preview /tmp/col.png   # + ONE combined reviewer figure
uv run bake.py --kind base --glb PATH --dump /tmp/snap.txt     # + a provenance snapshot of resolved args

# Any ship mesh — --model-length is REQUIRED (ws = model_length / LongestAxis); --check only
uv run bake.py --kind ship --glb ../../client/assets/ships/ic_fighter.glb --model-length 5.5 --check
```

`bake.py` prints the mesh AABB / longest axis / world-scale, a per-part summary (vertex count,
distinct plane count, AABB, margin-to-visual-hull) plus a parts/verts/planes TOTAL line (server
`SphereVsBody` cost is O(planes) per sub-hull), the AABB + dock-approach + reachability results, and
(on a real bake) the output size + SHA256. After a real bake, regenerate Godot's import artifacts:

```pwsh
tools/godot-import.ps1 -Force
```

## Pipeline (why CoACD decomposes the voxel solid, not the raw mesh)

1. **Voxelize** the visual TRIANGLES at `--voxel-res` (robust for a concave, non-watertight shell).
2. **Seal the interior** — flood the exterior from the grid boundary; free cells it can't reach are
   the hollow the player could fly around inside ⇒ mark solid.
3. **Marching-cubes** the sealed solid into a watertight surface. The binary volume is
   gaussian-smoothed first (`--mc-smooth`, sigma in cells): the raw voxel STAIRCASE reads as
   concavity to CoACD, which then shatters curved geometry into hundreds of thin crust plates
   (measured: 367 parts for a plain sphere; smoothed: 1). The faces are also rewound — skimage
   emits them inside-out for CoACD, with the same shattering symptom.
4. **CoACD** ([SarahWeiii/CoACD](https://github.com/SarahWeiii/CoACD), the `coacd` PyPI package)
   decomposes that solid into convex parts (`--threshold` concavity tolerance, `seed=0`,
   `--max-ch-vertex` cap).
5. **Hull-containment clamp** — each part's halfspaces are intersected with the visual-hull planes
   offset inward by `--margin` (Chebyshev-centre + halfspace intersection); parts that collapse are
   dropped. This is the metric-neutrality contract (below).

CoACD is deliberately NOT run on the raw visual mesh: it would hug the hangar walls and leave the
sealed interior **hollow**, so a ship could fly through into the station — the exact fly-inside bug
the reachability guard exists to catch. The sealed voxel solid encodes "interior filled", so every
validator is shared with the volume the guard floods. Docking needs no hole in any of this: the
runtime skips a base's collision for a ship closing on a dock face inside the approach cone, and
the dock-approach validator (below) proves each face's window is reachable from open space.

## Args

| arg | default | meaning |
|---|---|---|
| `--kind {base,ship}` | required | preset selector (base = station + reach/surface guards + dock-approach check; ship = guards off unless present) |
| `--glb PATH` | required | source mesh |
| `--out PATH` | rewrite `--glb` in place | output path |
| `--check` | off | validate only, do not write |
| `--dump PATH` | — | human-readable provenance snapshot (kind + resolved args + parts) |
| `--preview PATH.png` | — | ONE combined figure (ortho triptych + 3D) |
| `--preview-dir DIR` | — | reviewer pair `<stem>-col-ortho.png` / `<stem>-col-3d.png` |
| `--show` | off | interactive matplotlib window (composes with `--check`) |
| `--world-diameter FLOAT` | 180.0 | base scale basis (CollisionConfig.BaseRadius*2); `ws = world_diameter/LongestAxis` |
| `--model-length FLOAT` | — (REQUIRED ship) | ship scale basis; `ws = model_length/LongestAxis` |
| `--voxel-res` | 0.5 | classification/guard grid (authored units ≈ one ship radius) |
| `--margin` | 0.05 | hull-containment clearance |
| `--threshold` | base 0.1 / ship 0.05 | CoACD concavity tolerance — lower = more, tighter parts |
| `--max-hulls` | -1 | CoACD `max_convex_hull` cap (-1 = unlimited) |
| `--max-ch-vertex` | 64 | max verts per CoACD hull (CoACD's native 256 is far too many planes for the sim) |
| `--seed` | 0 | CoACD RNG seed — keep 0 (determinism contract) |
| `--mc-smooth` | 1.0 | gaussian sigma (cells) on the solid before marching cubes; 0 = off. Walls thinner than ~2·sigma cells can blur away — the validators catch it; lower it then |
| `--min-extent` | 0.0 | skip visual prims with AABB extent below this (tiny marker/placeholder meshes in FOREIGN preview assets). Changes the containment hull — committed bakes keep 0 |
| `--ship-radius` | `3.0/ws` | ship radius in authored units |
| `--hull-extremes INT` | 0 | 0 = full-cloud containment hull; >0 = N Fibonacci extremes (mirrors ConvexHull.cs 256) |
| `--reach-guard` / `--no-reach-guard` | base on / ship off | sealed-interior fly-through guard |
| `--dock-check` / `--no-dock-check` | auto (on iff HP_Docking*) | dock-approach validator (lanes clear beyond the face window + exit rays clear) |
| `--surface-check` / `--no-surface-check` | base on / ship off | visible-surface backing guard (fly-THROUGH) |
| `--min-coverage` | base 0.50 / ship 0 | surface guard: FAIL below this solid-voxel coverage |
| `--max-surface-unbacked` | base 0.60 / ship 1 | surface guard: FAIL above this fraction of un-backed visible surface |

Part-count window per kind (the bake FAILS outside it): base **2..1024**, ship **1..100000**.

Per-model knob/gate overrides live in `MODEL_PRESETS` (keyed by GLB stem) so a plain bake reproduces
a fix byte-stably; explicit CLI args still win. `ic_shipyard` (open drydock cage) uses `voxel_res=1.0,
mc_smooth=0.0, threshold=0.05` (no smooth keeps the thin beams and crane arms; the ship-grade threshold
stops CoACD cutting the ring corners, which would put invisible walls in the open bay).

## Per-kind scale basis

The tool reasons in AUTHORED mesh units, then converts to world units via the SAME world-scale the
server/client derive at load:

- **base:** `ws = --world-diameter / LongestAxis` (default 180 = `CollisionConfig.BaseRadius*2`).
- **ship:** `ws = --model-length / LongestAxis`. `--model-length` values live in
  `server/Content/core/hulls.yaml` (`model-length:`): scout 4.5, fighter 5.5, bomber 7.2, pod 2.8.

A ship is `WORLD_SHIP_RADIUS` (3.0 world) = `3.0/ws` authored units — size `--voxel-res` and the gap
thresholds off THAT, never the raw world number. The tool prints `longestAxis`, `worldScale`, and
`shipRadius(authored)` up front. The world constants (`WORLD_SHIP_RADIUS` = 3.0, `WORLD_BASE_RADIUS`
= 90, `WORLD_DOCK_FACE_DEPTH` = 9 in `bake.py`) MIRROR `shared/Collision/CollisionConfig.cs` — keep
them in sync if collision config changes.

## Metric neutrality (why baking is invisible to the merged-hull code)

`shared/Collision/GlbReader` merges **every** mesh's vertices (COL parts included) into one point
cloud, and `ConvexHull.Build` reduces that cloud to ~256 directional extremes before hulling. It
also derives `LongestAxis` (base world-scale) and `BoundingRadius` from the merged cloud, and the
client's `GlbLoader.MeshAabb` measures every mesh regardless of visibility. So the bake is only safe
if **no COL vertex is ever a directional extreme, and none enlarges the AABB or bounding radius.**

`bake.py` enforces exactly that with four HARD validations (the bake FAILS loudly otherwise):

1. **Hull containment** — every COL vertex sits `--margin` (default 0.05 authored units) *inside*
   every face of the convex hull of the visual mesh (the clamp adds a small epsilon of headroom so
   the GLB's float32 quantization can't tip a vertex back over the threshold). Because the maximum
   of any linear functional (and of `|p|`) over a convex set is attained at a vertex, a
   strictly-interior point can never win any direction in `ReduceToExtremes`, never widen the AABB,
   and never grow the bounding radius. Result: the merged hull, its `LongestAxis`, and its
   `BoundingRadius` are **bit-unchanged**. (A weaker explicit AABB-containment check is also
   asserted, matching the `MeshAabb` scale contract.)
2. **Dock approach** — `HP_DockingEntrance` markers group in FIVES into rectangular docking DOORS
   (1 face marker + 4 boundary markers, the face marker detected by ORIENTATION within its group,
   not assumed first; see `docs/GLB-AND-HARDPOINT-FORMAT.md` and the shared `DockFaceParser`).
   A base may author N doors. The validator walks each door's inward-normal approach axis (the
   exact ray the server SelfTest fires) and asserts every sample beyond the runtime dock trigger's
   depth window — within `WORLD_DOCK_FACE_DEPTH − WORLD_SHIP_RADIUS` (6 world units) of the face —
   lies **outside** all COL parts, plus each `HP_DockingExit`'s outward launch ray. Crust AT the
   face plane is legal (the runtime skip window owns that zone); structure further out blocks the
   approach and fails the bake. Auto-skipped when the mesh has no `HP_Docking*` nodes.
3. **Reachability guard** *(regression test for the fly-inside bug)* — the FINAL parts are rasterized
   into a fine voxel grid and the exterior is flooded with the free space **eroded by the ship
   radius**. No cell of the *interior hollow* (a sealed cell where a ship of radius
   `CollisionConfig.ShipRadius` actually FITS) may be reached from outside. Default on for base,
   off for ship (`--reach-guard`).
4. **Surface-backing guard** *(regression test for the fly-THROUGH bug)* — FAIL if solid-voxel
   coverage falls below `--min-coverage` (base 0.50) or the fraction of visible-surface voxels with
   no COL part within one ship radius exceeds `--max-surface-unbacked` (base 0.60). The reach-guard
   only proves the sealed INTERIOR isn't fly-into-able; it says nothing about the visible skin, so a
   shell / open frame can pass it while ships clip straight through the art (the shipyard
   once shipped 20% coverage, 91% surface un-backed, reach-guard green). Default on for base, off
   for ship (`--surface-check`).

## Why CoACD (benchmark vs the retired greedy-box baker)

CoACD replaced the previous greedy box merge + shell-pass fitting (and a spheroid cover for round
meshes) in July 2026. Head-to-head on the shipping station + five `pick-assets/` meshes, `--check`
metrics from the same voxel stage (sink = world-unit distance a ship sinks past the visible skin,
mean/p90/max over all surface voxels):

| mesh | generator | valid | parts | planes | solid cov | surf cov | sink |
|---|---|---|---|---|---|---|---|
| Outpost (ships) | box | PASS | 407 | 2442 | 89.3% | 80.9% | 1.17/3.95/24.0 |
| Outpost (ships) | **coacd** | PASS | **41** | 2026 | **91.8%** | **83.1%** | **0.93/2.79/23.7** |
| ss27 (docking hub) | box | **FAIL (reach guard, 349 leaks)** | 474 | 2844 | 82.0% | 24.3% | 18.7/41.2/67.1 |
| ss27 (docking hub) | **coacd** | PASS | **6** | 556 | **98.0%** | 29.6% | 17.3/40.6/69.3 |
| belters_flagplat | box | PASS | 202 | 1212 | 85.0% | 71.2% | 0.40/1.35/3.0 |
| belters_flagplat | **coacd** | PASS | **13** | 681 | **94.7%** | **89.5%** | **0.15**/1.35/4.3 |
| acs01 (capital) | box | PASS | 24 | 144 | 36.6% | 26.2% | 17.8/32.5/48.7 |
| acs01 (capital) | **coacd** | PASS | **3** | 168 | **69.8%** | **54.8%** | **7.6/16.2/32.5** |
| apm_gt_corv | box | PASS | 9 | 54 | 13.8% | 13.7% | 15.0/28.9/36.9 |
| apm_gt_corv | **coacd** | PASS | **2** | 128 | **50.6%** | **41.9%** | **6.9/14.5/20.4** |
| aleph_sphere | box | PASS | 33 | 198 | 36.6% | 3.0% | 19.0/28.5/45.0 |
| aleph_sphere | spheroid | PASS | 317 | 25360 | 75.1% | — | — |
| aleph_sphere | **coacd** | PASS | **1** | 68 | **77.1%** | **34.1%** | **6.2/9.0/20.1** |

CoACD parts are true convex hulls of mesh regions, so they hug concave detail (recessed docking
bays) that box fitting could only approximate with hundreds of shell boxes — an order of magnitude
fewer parts at equal-or-lower total plane cost, higher coverage, shallower sink, and it passes the
reachability guard on station meshes where the box pipeline could not. Bake time is the one
regression (~47s vs ~14s for Outpost) — offline-only cost. Per-part vertex/face counts are higher
than a box's 8 verts (capped by `--max-ch-vertex`), which is why the TOTAL planes line is printed:
the sim's cost model is planes-per-part, not parts.

## Determinism & byte-identity

The output is written deterministically (fixed node ordering, cleaned float32, prior COL_ nodes
stripped first) and CoACD is pinned to `seed=0`, so a re-bake of unchanged input + identical
resolved args yields a **byte-identical GLB** (identical SHA — verified across repeated runs). A
no-override `uv run bake.py --kind base --glb <committed GLB>` reproduces the committed bytes
**byte-for-byte**:

- `client/assets/bases/ic_garrison.glb` (the shipping garrison base, Garrison V2;
  `MODEL_PRESETS["ic_garrison"]`) — sha256
  `371e22835d351dde0389efbb30ec626d05de5739ead68532b4f4a8d91c65621b`, 16 parts.
  Its `dock_fill=27.8` fills each door's rectangle from the face plane inward: the two flight
  galleries are modelled open at both ends, so the exterior flood would otherwise leave them hollow.
- `client/assets/bases/ic_shipyard.glb` (Shipyard drydock cage; `MODEL_PRESETS["ic_shipyard"]`) — sha256
  `eb77ad2b4180cb725e3ebe423e3940cc2bea5aea2f05fd89a523ab6453661890`, 64 parts.
  `dock_fill=26.0` with `dock_fill_door=1` fills only its small-craft hangar (door 1, trapezoid mouth, so
  also `dock_fill_enclosed`); the capital bay behind door 0 stays open.
- `client/assets/bases/ic_supremacy.glb` (Supremacy / Adv Supremacy; `MODEL_PRESETS["ic_supremacy"]`) — sha256
  `7171a166e884acf5a346a76306dfae5307368a33169d0a11fecebac8cca3093f`, 26 parts.
  `dock_fill=47.5` for its one open gallery, plus `dock_fill_enclosed`: the gallery's section is a
  trapezoid, so the fill keeps only what the walls enclose instead of the whole door rectangle.
- `client/assets/bases/ic_outpost.glb` (Outpost / Outpost Hvy; `MODEL_PRESETS["ic_outpost"]`,
  `dock_fill=29.74` for its one open gallery) — sha256
  `666f298e8718afe4ec296af1f8bfa0f8d1493954bf579ebf077f6a6c038921a4`, 10 parts
- `client/assets/bases/ic_expansion.glb` (Expansion; `MODEL_PRESETS["ic_expansion"]`) — sha256
  `28eac725c8f6ba193709475c7eef04e2695e2ae7f236c8cf6d2e3a47bb4b372e`, 15 parts.
  `dock_fill=30.5` plus `dock_fill_enclosed` for its one open gallery, whose walls slope. `seal_gap=1.5` stops
  the exterior flood at openings narrower than that, because slits in the art lead into its lower blade; without
  it the blade bakes as a shell with an open belly, and the four validations still pass.
- `client/assets/bases/ic_tactical.glb` (Tactical Center; `MODEL_PRESETS["ic_tactical"]`) — sha256
  `0ba777bfb522512611a17b0e7a6897309299b9ebee7ac4913eb256c6da9318eb`, 25 parts.
  `dock_fill=41.1` plus `dock_fill_enclosed` for its one open gallery, whose walls slope. `threshold=0.05`, because
  the base 0.1 put an invisible wall between the tower's foot and the hangar.
- `client/assets/ships/ic_carrier.glb` (Carrier; `--kind ship --model-length 100`, no model preset) — sha256
  `a42e272f900d23eb1033a87fbeb78239ebe1cb3251f883b5be87e32de86ac352`, 28 parts. The only ship with baked
  parts: its flight bay stays open. The sim still collides ships as one merged hull, so the parts have no effect
  until ship collision uses them (#142).
- `client/assets/bases/ic_teleport.glb` (Teleport Receiver; no model preset, it has no docking doors) — sha256
  `1708fb70fc810ac55da7da0c5eeb022f3f4884277ba378813809027f6414ac45`, 17 parts. The bowl stays open; the thin needles have no collision.

keeping `tests/CollisionTest` (garrison: LongestAxis 121.558006 / BoundingRadius 61.72901 / 188
merged planes / 8..512 sub-hulls) and `server --selftest` green. Any knob override breaks
byte-identity — verify with `git status` on the GLB. `--dump PATH` records the resolved-arg
provenance (never consumed; the bake regenerates from the mesh each run).

The dock-approach validator walks each door's FULL approach lane (`longestAxis` authored units out
— the same `BaseRadius*2`-world probe the server SelfTest fires) starting at the runtime skip
window's edge, so a part crossing the lane anywhere outside the window fails the bake instead of
the deploy. Exit launch rays sweep from the exit point outward only.

## Visualizer

Both preview modes work under `--check` (visualize without writing the GLB):

```bash
uv run bake.py --kind base --glb PATH --check --preview /tmp/col.png   # ONE combined figure
uv run bake.py --kind base --glb PATH --check --preview-dir /tmp/col   # ortho + 3D reviewer pair
```

Grey = visual cloud, coloured wireframes = generated COL_ parts. Every `HP_<Kind>` hardpoint is
rendered when present (kind-coloured markers + forward-direction arrows, legended by kind; docking
HPs keep their red star) — a no-op for HP-less meshes. A plain bake with neither flag defaults to
`./preview`. `mesh_only_view.py --glb PATH` shows the visual mesh + hardpoints without COL parts.
