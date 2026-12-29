---
name: base-collision
description: Rebake the compound collision hull (COL_ convex parts) for a base/station GLB from its visual mesh volume with tools/collision-hull/bake.py --kind base. Use when adding a new base model, editing a base mesh (ic_garrison.glb/ic_outpost.glb/ic_supremacy.glb/ic_shipyard.glb) art, ships fly through or bounce off empty space near a station, a dock approach or launch ray gets blocked, or a CollisionTest/SelfTest sub-hull or merged-metric assertion fails. Generic knob reference lives in the collision-hull-generator skill.
---

# Base collision hulls (compound COL_ parts from the mesh)

A station GLB is ONE welded, concave visual mesh. Server and client both build collision from the
same GLB bytes: every `COL_`-prefixed mesh node becomes one convex sub-hull
(`shared/Collision/GlbReader.CollisionParts` → `SimModel.Hulls` → `World.BaseSubHulls` /
`CollisionWorld.AddBase`). No COL_ nodes ⇒ single QuickHull shrink-wrap balloon (ships bounce off
empty space AND can fly through concavities into the hollow interior — the playtest bug).

**Never hand-place the parts.** `tools/collision-hull/bake.py --kind base` GENERATES them from the
actual mesh volume via CoACD convex decomposition of the sealed voxel solid. Bases bake FULLY
SOLID — there is no dock-corridor carve; docking is the runtime dock-face skip
(`Collide.IntersectsDockFace` + its angle-of-attack gate), whose depth window a face-on ship
enters before contacting the aperture crust. This skill is the base-preset wrapper; the full
pipeline, knob table, and visualizer reference is the **`collision-hull-generator`** skill.

## Regenerate / rebake (--glb is always required — no default asset path)

```sh
cd tools/collision-hull
uv run bake.py --kind base --glb ../../client/assets/bases/ic_garrison.glb --check  # validate only (all four validations)
uv run bake.py --kind base --glb ../../client/assets/bases/ic_garrison.glb          # bake COL_ parts in place (SHIPPING home base — Garrison V2)
uv run bake.py --kind base --glb ../../client/assets/bases/ic_supremacy.glb             # runtime Supremacy / Adv Supremacy
uv run bake.py --kind base --glb ../../client/assets/bases/ic_shipyard.glb             # runtime Shipyard / Shipyard (Dry)
uv run bake.py --kind base --glb ../../client/assets/bases/ic_outpost.glb           # runtime Outpost / Outpost (Hvy)
tools/godot-import.ps1 -Force                    # ALWAYS after a rebake (client res:// import)
```

To eyeball a rebake, add `--show` (interactive window, rotate/zoom the 3D view) or `--preview out.png`
(saved figure) — both compose with `--check`; details + when-to-pick in the `collision-hull-generator` skill.

Then verify (all must pass):

```sh
dotnet run --project tests/CollisionTest        # sub-hull count + bit-exact merged metrics
dotnet run --project server -- --selftest       # sub-hulls, spawn clearance, dock-approach windows
```

Determinism / byte-identity: a no-override `--kind base` bake reproduces each committed base GLB
**byte-for-byte** (via its resolved preset). One base resolves through a per-model `MODEL_PRESETS`
entry: `ic_shipyard.glb` (Shipyard / Shipyard Dry, sha256
`eb77ad2b4180cb725e3ebe423e3940cc2bea5aea2f05fd89a523ab6453661890`, **64 parts**,
`voxel_res=1.0, mc_smooth=0.0, threshold=0.05` — an open drydock cage whose thin beams smoothing
would blur away, and whose ring corners the base 0.1 threshold would cut, putting invisible walls in
the open bay; `dock_fill=26.0, dock_fill_enclosed, dock_fill_door=1` fills only its small-craft hangar). Home `ic_garrison.glb` (Garrison V2, SHIPPING, sha256
`371e22835d351dde0389efbb30ec626d05de5739ead68532b4f4a8d91c65621b`, **16 parts**) also has an entry:
`dock_fill=27.8` fills its two flight galleries, which are modelled open at both ends, so a ship docks
at the mouth instead of flying through. `ic_outpost.glb` (Outpost / Outpost Hvy, sha256 `666f298e8718afe4ec296af1f8bfa0f8d1493954bf579ebf077f6a6c038921a4`, **10 parts**) does the same for its one gallery with `dock_fill=29.74`. `ic_supremacy.glb` (Supremacy / Adv Supremacy,
sha256 `7171a166e884acf5a346a76306dfae5307368a33169d0a11fecebac8cca3093f`, **26 parts**) uses `dock_fill=47.5` plus
`dock_fill_enclosed`, which keeps the fill inside its gallery's sloped (trapezoid) walls.
`ic_expansion.glb` (Expansion, sha256 `28eac725c8f6ba193709475c7eef04e2695e2ae7f236c8cf6d2e3a47bb4b372e`, **15 parts**) uses `dock_fill=30.5`, `dock_fill_enclosed` and
`seal_gap=1.5`: slits in the art lead into its lower blade, which otherwise bakes hollow with an open belly
while all four validations pass. Probe a point deep inside each big part of a new station in CollisionTest.
`ic_tactical.glb` (Tactical Center, sha256 `0ba777bfb522512611a17b0e7a6897309299b9ebee7ac4913eb256c6da9318eb`, **25 parts**) uses `threshold=0.05`, `dock_fill=41.1` and
`dock_fill_enclosed`: the base 0.1 threshold put an invisible wall between its tower's foot and the hangar.
The server's `.simmodel` sidecar cache self-heals on SHA change.

## What the base bake produces

Voxelize the visual triangles → seal the hollow interior → gaussian-smooth + marching-cubes the
sealed solid → CoACD convex decomposition → hull-containment clamp. No corridor carve of any kind.
Current garrison output: **16 convex parts** (1017 total planes), ~99 % solid-voxel coverage, 0
reachable hollow voxels, mean visual sink ~0.03 world units. The bake-time dock-approach validator
walks each door's FULL approach lane (the server's BaseRadius*2-world probe) starting at the
runtime skip window's edge, so lane blockers fail the bake, not the deploy. Step-by-step in the
`collision-hull-generator` skill.

## The four hard validations (bake fails loudly)

1. **Hull containment** — every COL vertex ≥ `margin` inside the visual convex hull. This is what
   keeps the merged hull **bit-unchanged**: `LongestAxis` **121.558006**, `BoundingRadius`
   **61.72901**, **188 planes** for the current ic_garrison.glb — asserted in
   `tests/CollisionTest/Program.cs` and `server/Assets/SelfTest.cs`. A strictly-interior point can
   never be a directional extreme, so world-scale (`ws = BaseRadius*2/LongestAxis`) never drifts.
2. **Dock approach** — each door's straight-in lane must be clear of COL parts beyond the runtime
   dock trigger's depth window (within `DockFaceDepth − ShipRadius` = 6 world units of the face
   crust is legal — the skip window owns that zone), and each exit's outward launch ray clear.
   Auto-gated on HP_Docking* presence; a per-model preset can waive it (`dock_check=False`).
3. **Reachability guard** (regression test for the fly-inside bug) — rasterize the FINAL parts,
   flood the exterior with free space eroded by the ship radius; no ship-fits interior-hollow cell
   may be reachable. Runs in `--check` too.
4. **Surface-backing guard** (regression test for the fly-THROUGH bug) — FAIL if solid-voxel coverage
   drops below `--min-coverage` (base 0.50) or the fraction of visible-surface voxels with no COL
   within a ship radius exceeds `--max-surface-unbacked` (base 0.60). Catches a shell/open-frame the
   reach-guard passes because its interior is (trivially) sealed while the visible skin is un-backed —
   the shipyard's original fly-through (20% cover / 91% un-backed, yet reach-guard green).

## Downstream assertion map (touch when part count/metrics change)

- `tests/CollisionTest/Program.cs` — probes `client/assets/bases/ic_garrison.glb`; sub-hull count
  window (**8..512**) + bit-exact merged metrics + parsed docking-door geometry (2 doors, inward
  -Y and +Y in the authored frame, half-diagonals ≈11.43/11.61 authored).
- `server/Assets/SelfTest.cs` — same window (deploy guard: missing bake ⇒ count 1 ⇒ FAIL), spawn
  clearance vs sub-hulls, per-entrance corridor ray test.
- A NEW base model with different geometry ⇒ new merged metrics: re-derive the LongestAxis /
  BoundingRadius / plane-count constants from a `--check` run and update both files.

## Knobs

The **base preset is a byte-identity contract**, not a default to tweak: `voxel_res 0.5`,
`margin 0.05`, `threshold 0.1`, `max_ch_vertex 64`, `seed 0`, `mc_smooth 1.0`, part-count window
2..1024, `hull_extremes 0` (must stay 0 or the SHA drifts). A no-override `--kind base` bake reproduces the committed GLBs
byte-for-byte. To override any knob, or for the full per-kind table and visualizer usage, see the
**`collision-hull-generator`** skill.

## Gotchas

- Client hides `COL_*` at load (`GlbLoader.HideCollisionProxies`) — bake + client must ship
  together; never rename the `COL_` prefix.
- The GLB needs `HP_DockingEntrance_*`/`HP_DockingExit_*` empties BEFORE baking (see the
  `hardpoints` skill) or the dock-approach validator has nothing to check (it auto-gates on their
  presence) — and the runtime has no dock faces to open at.
- `bake.py` strips prior COL_ nodes first (idempotent); always safe to re-run.
- Deps are uv-managed (`tools/collision-hull/pyproject.toml`); first `uv run` provisions the venv.
- Full background + the box-vs-CoACD benchmark that motivated the current generator:
  `tools/collision-hull/README.md`.
