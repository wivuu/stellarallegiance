# asteroid-gen

Standalone, deterministic, headless tooling that turns a **pseudo-random seed** into a
detailed asteroid: a low-poly mesh **plus a full PBR texture set**, packaged as a single
Godot-ready `.glb`. Pure Python (numpy + Pillow + pygltflib), no system dependencies.

```
seed ─► shape field (numpy) ─┬─► cube-sphere mesh ────┐
                             ├─► normal bake ─────────┤
                             ├─► albedo / ORM bake ───┼─► GLB  (mesh + UVs/normals/tangents + normal/albedo/ORM)
                             └─► height bake ─────────┘   + _height.png sidecar
```

Same seed ⇒ the **same asteroid**, every run. File bytes are reproducible within a fixed
build environment (the pinned Docker image); across CPU architectures the
*shape* is identical but raw bytes may differ by a last-ULP rounding (`sin`/`cos`/`exp` aren't
bit-identical across arches). Treat the Docker image as the canonical producer.

## Kinds

| kind | body | look |
|------|------|------|
| `carbonaceous` | rubble | dark blue-grey, dusty |
| `regolith` | rubble | dull grey-brown dust, muted hue variation per seed |
| `stony` (Silicon) | fractured | green-white silicate with patches of rock layers |
| `uranium` | fractured | rust-orange crust with molten rock glowing in the gaps between its plates |
| `metallic` | fractured | steely fresh metal under dull dust (not used by the game) |
| `helium3` | crystal | blue-grey rock with small cyan crystals just breaking the surface |

- **Rubble** is uneven and heavily cratered, sometimes with two lobes.
- **Fractured** is cut by break planes and concave bites.
- **Crystal** is a rounded host rock with pairs of small hexagonal crystals. They stand only a few percent of
  the radius above the rock and are only slightly paler than it, so the rock carries the look.

## How it works

All randomness lives in `shapefield.py`, which turns a seed into a *star-shaped* radial field
`r(direction)` (no overhangs or caves). The mesh and every texture sample that one field, so they always
line up. Layers, in order: body, craters (many small, few large, with rims), chipped rock, cracks and
rock layers, dust, loose boulders.

- **Keep fine relief subtle.** Relief shrinks with scale. If the grain is as steep as the large forms, it
  hides them and every rock turns into the same noise pattern.
- **Colour follows shape.** Dust settles on gentle slopes, in hollows and on crater floors. Mineral shows on
  worn edges, fresh craters, veins and crystals. `_MATERIAL` holds the tones, in linear colour.
- **Lava glows by itself.** `_lava` opens the crust in some regions and leaves others cold. `_glow` in `bake.py`
  turns the heat into an emissive map, which only kinds with lava get. The client's own rock shaders
  (`RockWaves`, `RockSpray`) read that map too.
- **No poles.** `cubesphere.py` maps six faces into a 3x2 atlas with a padded edge around each face.
- **Normal maps are encoded against the mesh's own normals and tangents,** so use both from the GLB.
- **Collision is a convex hull** of the mesh. Deep necks, big bites and long crystals leave empty space
  that ships still bump into, so keep them shallow.

## Usage

Everything runs in Docker (no host deps beyond Docker):

```pwsh
./build.ps1                                                   # build image + generate the catalog into ./build
./build.ps1 one --seed 4242 --kind metallic                  # one ad-hoc asteroid
```

Or directly with [uv](https://docs.astral.sh/uv/):

```bash
uv run generate.py all                                        # render asteroids.json into ./build
uv run generate.py one --seed 1234 --kind stony --radius 20 --grid 192 --map-size 4096
```

### Parallelism

`--jobs` (default = all cores) controls CPU use, and it scales both ways:

- **`all`** parallelizes *across asteroids* (one process each). If the catalog has fewer
  asteroids than cores, the leftover cores are handed to each asteroid's bake as threads
  (e.g. 3 asteroids on 12 cores → 3 procs × 4 bake threads).
- **`one`** parallelizes *within* the asteroid, across blocks of texture rows (threads).

BLAS is pinned to one thread per process so the two levels never oversubscribe. Scaling is
ultimately memory-bandwidth bound (~4–6× on a typical desktop), and output is byte-identical
regardless of `--jobs`.

### Outputs (in `build/`, gitignored)

The GLB is self-contained, so the default set is lean:

| file | when | what |
|------|------|------|
| `<name>.glb`        | always | **the asset Godot uses** — mesh + UVs/tangents + embedded normal/albedo/ORM |
| `<name>_height.png` | default (off with `--no-height`/`--glb-only`) | 16-bit height; NOT in the GLB (sidecar) |
| `<name>.json`       | always | per-asteroid manifest (seed, type, params, file hashes) |
| `manifest.json`     | `all`  | aggregate of all catalog entries |
| `<name>_normal/_albedo/_orm.png` (and `_glow.png` with lava) | `--maps` | standalone PNGs — **byte-identical to what's embedded in the GLB** |

### Tuning output size

The 4K normal maps dominate size, so the levers are resolution and which extras you emit:

```bash
uv run generate.py all                          # lean: GLB + height + manifest
uv run generate.py all --glb-only               # smallest: GLB + manifest only
uv run generate.py all --map-size 2048 --tex-size 1024   # globally halve texture res
uv run generate.py one --seed 7 --kind stony --maps      # also dump loose PNGs (DCC/debug)
```

`--grid`, `--map-size`, `--tex-size` on the CLI override the catalog per-entry values, so you
can do a fast low-res pass without editing `asteroids.json`.

## Catalog (`asteroids.json`)

A small committed list; only `name`, `seed`, `kind` are needed, the rest default:

```json
[
  { "name": "asteroid-flint",  "seed": 1001, "kind": "carbonaceous" },
  { "name": "asteroid-gem",    "seed": 3003, "kind": "metallic", "radius": 30, "facets": 14, "tint": [0.04, 0.02, -0.03] },
  { "name": "asteroid-quartz", "seed": 1003, "kind": "stony", "facets": 8, "value": 1.7, "tint": [0.06, 0.06, 0.07] }
]
```

Each seed already gets a small automatic colour shift (brightness + a subtle warm/cool/green
lean) so two asteroids of the same type don't read identically. `value`/`tint` are optional
**deliberate** nudges on top of that — used here to pale a stony block into a "quartz" or to
lean a metallic warm — without adding a fourth material. Keep them subtle.

| field | default | meaning |
|-------|---------|---------|
| `kind`      | `carbonaceous` | `carbonaceous` / `stony` / `metallic` |
| `radius`    | 20    | overall size (world units) |
| `lobes`     | 7     | rubble: number of broad lumps |
| `lumpiness` | 0.35  | rubble: how uneven the body is |
| `facets`    | 14    | fractured: number of break planes; crystal: number of crystal pairs |
| `gouges`    | 5     | fractured: number of concave bites |
| `craters`   | 150 / 26 | crater count (rubble / other bodies) |
| `rocks`     | 240   | loose boulder cover (240 = normal) |
| `rock_amp`  | 0.05  | loose boulder height (0.05 = normal) |
| `roughness` | 0.05  | fine grain strength (0.05 = normal) |
| `value`     | 1.0   | per-entry brightness multiplier (e.g. `1.7` to pale-out a stony "quartz") |
| `tint`      | `[0,0,0]` | per-entry additive RGB nudge (keep small, ~±0.05) for a deliberate warm/cool/coloured lean |
| `grid`      | 256   | mesh segments around the equator (a quarter per cube face); 49k triangles |
| `map_size`  | 4096  | normal-map texels around the equator (3072x2048 atlas); a multiple of 256 and of `tex_size` |
| `tex_size`  | 2048  | albedo / ORM / height texels around the equator (1536x1024 atlas) |

## Godot integration

The `.glb` imports directly: UVs, tangents, and the **normal + albedo + ORM** maps are bound
to a standard glTF metallic-roughness material, so it lands on a `StandardMaterial3D` with
colour, roughness, metalness and AO already wired. To use: copy the `.glb`s into
`client/assets/asteroids/`; `AsteroidRenderer.Insert`
(`client/scripts/world/AsteroidRenderer.cs`) loads the per-variant mesh from
`res://assets/asteroids/`, scaled by `row.Radius` (the GLB is authored at the catalog
`radius`), and falls back to a `SphereMesh` + shared `_asteroidMat` only when a variant is
missing.

Notes:
- **Normal convention** is OpenGL-style (green = +Y), Godot's default `NormalMap` — no flip.
- **Height map** is a *sidecar* PNG (glTF has no standard displacement slot). Wire it manually
  in Godot for height/parallax (`StandardMaterial3D` → Height) if desired; otherwise ignore it.
- **New meshes change collision.** Update client and server together, and rerun
  `tools/collision-sidecars` before packaging a client.

## Files

| file | role |
|------|------|
| `shapefield.py`   | seed → params, the shape field and its surface signals |
| `cubesphere.py`   | cube-sphere directions, mesh, atlas layout |
| `bake.py`         | mesh, normal map, albedo/ORM/height |
| `glb.py`          | GLB assembler (pygltflib) |
| `generate.py`     | CLI orchestrator (`one` / `all`, parallel) |
| `Dockerfile`, `build.ps1` | headless containerized build |
