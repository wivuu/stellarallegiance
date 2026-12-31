# tools/

Standalone, offline content-generation and load-testing tooling. None of this runs as part of a
live match — these produce the assets (`client/assets/`) that the game loads, or exercise the
server under load. Each tool is self-contained.

## Content generators

### `asteroid-gen/` — procedural asteroid catalog
Deterministic, headless Python (numpy + Pillow + pygltflib) that turns a **seed** into a
detailed asteroid: a low-poly mesh plus a full PBR texture set, packaged as a Godot-ready
`.glb`. Same seed ⇒ same asteroid. Three spectral types (carbonaceous / stony / metallic) each
get a characteristic silhouette and material. See [`asteroid-gen/README.md`](asteroid-gen/README.md)
for details; the pinned Docker image is the canonical, byte-reproducible producer.

### `cursor-gen/` — procedural mouse cursors
Draws the Stellar Allegiance mouse cursors (`client/assets/ui/cursor.png`,
`cursor_ibeam.png`) procedurally with Pillow — 8x supersampled, Void-dark fill with the base
cyan chrome accent, colors mirrored from `DesignTokens`. Run
`python3 tools/cursor-gen/gen_cursor.py`.

### `font-instancer/` — static fonts for the Game Launcher
The launcher (Avalonia) cannot select weights from variable fonts, so `instance_fonts.py` (fontTools)
pins the game's two variable TTFs into the static instances the launcher embeds
(`launcher/App/Assets/Fonts/`: Saira 300/400/500 at width 100 — Saira's DEFAULT weight is Thin and it has
a second `wdth` axis — and JetBrains Mono 400). Deterministic; outputs are committed. See
[`font-instancer/README.md`](font-instancer/README.md).

### `star-charts/` — star charts for the website
`charts.py` draws every map in `server/Content/maps/` as SVG in the look of the game's star chart: with names, without
names, and as a small thumbnail (`public-lobby/wwwroot/maps/`; outputs are committed). Run it after changing a map:
`uv run --with pyyaml --with fonttools --with numpy --with contourpy python tools/star-charts/charts.py`.

### `launcher-art/` — Game Launcher icons + background
`gen_icons.py` rasterises `client/assets/ui/app_icon.svg` into `app.ico` / `icon-256.png` and downsizes the
logo; `menu-sky.png` is a picture of one of the menus' nebulas, taken in the game. The outputs are committed
under `launcher/App/Assets/` (plus a copy of `app.ico` at `client/assets/ui/app_icon.ico` for the Windows game export). See [`launcher-art/README.md`](launcher-art/README.md).

### `collision-hull/` — compound collision baker
Generates and bakes compound `COL_` convex collision parts into any mesh GLB from its visual
volume: voxel solid-fill → seal interior → carve dock corridors → marching cubes →
[CoACD](https://github.com/SarahWeiii/CoACD) convex decomposition → strict visual-hull clamp,
with hard containment/corridor/reachability validations and a deterministic (byte-identical
re-bake) output. See [`collision-hull/README.md`](collision-hull/README.md) and the
`base-collision` / `collision-hull-generator` skills.

### `collision-sidecars/` — the packaged client's collision data
`dotnet run -c Release --project tools/collision-sidecars -- client/assets` writes `<name>.glb.simmodel`
beside every base / ship / asteroid GLB: that model's BUILT collision model (merged hull planes, hardpoints,
compound `COL_` sub-hulls) in the shared `.simmodel` format (`shared/Collision/SimModelCodec.cs` — the same
bytes as the server's hull cache). A packaged client has no raw `.glb` to build from — Godot's exporter ships
an imported GLB as its imported scene only — so these ~270 KiB are the collision data of every release; the
export presets' `include_filter="*.simmodel"` ships them. References only `shared/`, so what ships is
bit-identical to what the server resolves. Idempotent (a sidecar whose key matches its GLB is left alone),
removes sidecars whose GLB is gone, gitignored. Run by `scripts/package-clients.ps1` and
`scripts/export-clients.ps1` right before the Godot export — never by hand for a release.

### `glb-geometry/` — the game server's models without textures
`dotnet run -c Release --project tools/glb-geometry -- <assets dir> <output dir>` copies every `.glb`, keeping
only what the sim server reads: the node tree and the vertex positions, copied exactly. `server/Dockerfile` runs
it before the publish, so the released AppImage and every server image carry a few MB of models instead of
hundreds. Railway uploads use the same code before sending (`apphost/Hosting/RailwayUpload.cs`).
`tests/CollisionTest` checks that every stripped model collides bit-identically to the full one.

### `launcher-stubgame/` — stand-in game for launcher tests
A few-hundred-KB console app that lands where the real game sits inside a Velopack package, records how it
was started (args + the launcher's env vars) and exits with a scripted code. Used only by
`scripts/launcher-e2e.ps1` and the **Package dry-run** workflow. Lives here, not under `tests/`, because
`scripts/run-tests.ps1` runs every `tests/<Name>` as a suite.

## Load testing

### `simbot/` — bot swarm
A .NET console load generator that spins up N WebSocket bots against the sim server (wire
protocol single-sourced in `shared/Net/Wire.cs`). Each bot does Hello → ready-up → Spawn, then sends 30 Hz input frames **every
tick** (worst-case ingest). `--orbit` keeps the swarm packed in one sector for sustained
worst-case AOI overlap; it tracks received snapshot bytes/rate and the freshest server tick to
report both directions of the pipe. Run the server with `--autostart` so the match goes live as
the bots ready up.

```bash
dotnet run --project tools/simbot -- --bots 50 --url ws://localhost:8090/game --seconds 60 [--orbit]
```

## Misc

### `glb-gallery/`
Renders a labeled contact sheet of every GLB in a source folder (defaults to `pick-assets/`) via
Godot headless thumbnails composed into a grid. Run `tools/glb-gallery/gallery.ps1 [-SrcDir <dir>]
[-OutPng <png>] [-Size <n>] [-Limit <n>]`.

### `hardpoint-viewer/`
Interactive in-browser inspector for a GLB's `HP_<Kind>_<Index>` hardpoints — orbit the hull,
toggle hardpoint kinds, and read each node's world position + forward. No LLM/build step; just
`tools/hardpoint-viewer/view.ps1 [SRC_DIR]` starts a stdlib-only Python server (library defaults
to `pick-assets/`) and opens the viewer. The parser (`js/gltf.js`) is a from-scratch,
dependency-free glTF reader verifiable against the `hardpoints` skill's `glb_hardpoints.py`
(`node tools/hardpoint-viewer/selftest.js <file.glb>`). See
[`hardpoint-viewer/README.md`](hardpoint-viewer/README.md).

### `godot-import.ps1`
Runs Godot's headless import pass (`godot --headless --import`) so freshly committed `.glb`s get
their `res://` import artifacts generated — required before headless/CI runs or exports, which
otherwise silently fall back.
