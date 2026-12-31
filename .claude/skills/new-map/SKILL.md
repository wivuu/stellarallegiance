---
name: new-map
description: Author new playable MAPS — standalone sector-layout YAML files (geometry, garrisons, gate links, per-sector environment) that ship next to the binary and are picked by name. Use when creating or editing a map, adding sectors/garrisons/links, designing a map's 2D silhouette, or touching server/Content/maps/*.yaml, schemas/map.schema.json, or MapLoader.cs.
---

# Map authoring

A **map** is a standalone YAML file describing sector geometry — it is NOT part of the
faction/tech-tree content pipeline (see the `tech-tree-content` skill for that). One map = one
`.yaml` file in `server/Content/maps/`. The stock reference map is
[`server/Content/maps/brimstone-gambit.yaml`](../../../server/Content/maps/brimstone-gambit.yaml) —
its header is the authoritative field-by-field reference. Read it before authoring.

## Pipeline (file → world)

```
server/Content/maps/*.yaml     authored map (kebab-case keys; schema below)
  └─ MapLoader.LoadAvailable   server/Content/MapLoader.cs — parses stock + SIM_MAPS_DIR, keyed by name
       └─ MapLoader.Resolve    picks the selected map by name (case-insensitive), fail-fast
            └─ MapLoader.ApplyTo(map, WorldConfig)   projects sectors/links/scale onto the live world
                 └─ MapCatalog.Build → streamed to the lobby map picker
```

- Stock maps ship at `<binary>/content/maps/` (the csproj copies `server/Content/maps/`).
- Operators drop extra maps into the folder named by `SIM_MAPS_DIR` / `--maps-dir`; a map there
  with the same `name` **overrides** a stock one.
- Select with `SIM_MAP` / `--map "<name>"` (default `"Brimstone Gambit"`).

## Schema & validation

`schemas/map.schema.json` is the JSON Schema, bound in `.vscode/settings.json` to
`server/Content/maps/*.yaml`, so editors validate live. **`additionalProperties: false`
everywhere** — an unknown/misspelled key is an error. The schema is generated from `MapDef`
(`MapLoader.cs`); regenerate after changing the C# model:

```sh
dotnet run --project server -- --gen-schemas   # writes schemas/*.json (default outdir: schemas/)
```

Quick key-check a map without a full build (uses the yaml lib already in the repo):

```sh
node -e '
const YAML=require("./.opencode/node_modules/yaml"),fs=require("fs");
const s=JSON.parse(fs.readFileSync("schemas/map.schema.json","utf8"));
const top=new Set(Object.keys(s.properties)), sp=s.properties.sectors.items.properties;
const sec=new Set(Object.keys(sp)), env=new Set(Object.keys(sp.environment.properties));
const d=YAML.parse(fs.readFileSync(process.argv[1],"utf8")), ids=new Set(d.sectors.map(x=>x.id)), e=[];
for(const k of Object.keys(d)) if(!top.has(k)) e.push("top:"+k);
for(const x of d.sectors){ for(const k of Object.keys(x)) if(!sec.has(k)) e.push("sec"+x.id+":"+k);
  for(const k of Object.keys(x.environment||{})) if(!env.has(k)) e.push("env"+x.id+":"+k); }
for(const [a,b] of (d.links||[])) if(!ids.has(a)||!ids.has(b)) e.push("link "+a+"-"+b);
console.log(e.length?e:"OK");
' server/Content/maps/<file>.yaml
```

Full validation (and the real fail-fast messages) happens at server boot — a malformed or
nameless map **throws** rather than loading silently.

## Hard constraints (enforced by MapLoader — violating these throws at boot)

1. **`name` is required.** It is also the case-insensitive selection key. Two maps in one dir
   with the same name → the later (deterministic order) wins.
2. **At least one garrison.** A `garrison: { team: N }` on a sector = team N's home base. The
   SET of garrison team-ids across the map = the sides of the match: 2 to 6, numbered from 0
   without a gap. Each side should reach its neighbors over the same distance and the same kinds of sector.
3. **Every `links` entry is a pair `[a, b]`** and both ids must exist in `sectors`. Links are
   bidirectional gate (aleph) edges. Omit `links` entirely → the sim rings the sectors by id.
4. **`asteroids` is `field` | `belt` | `none`** (omit → `field`).
5. **`sector.id`s** are referenced by `garrison`-bearing sectors and by `links`; keep them a
   contiguous `0..N-1` set unless you have a reason not to.

## Designing the 2D silhouette (`map-pos`)

`map-pos: [x, y]` (each ~`-1..1`) is where the sector's node draws on the minimap / lobby
preview — this is the map's *shape*. Omit `map-pos` on ALL sectors → the client auto-lays them
on a ring. To author a deliberate silhouette, give every sector a `map-pos` and place the two
homes at opposing extremes. The other maps in this folder are worked examples:

| Map | Shape | map-pos idea |
|-----|-------|--------------|
| `kestrel-cross.yaml`  | cruciform (+) | hub `[0,0]`, arms `[±1,0]`/`[0,±1]`; homes on opposite arms |
| `vesper-crown.yaml`   | hexagon ring  | six points on a hex (`[±0.866,±0.5]`,`[0,±1]`); homes top/bottom |
| `serpents-reach.yaml` | serpentine S  | zig-zag `[-1,-0.7]→[-0.4,0.4]→[0,0]→[0.4,-0.4]→[1,0.7]`; a pure chain |
| `perennial.yaml`      | hexagon + rungs | homes `[±1,0]`, four seasons `[±0.4,±0.75]`; a rung joins each side's two |
| `fathomless.yaml`     | diamond (◇)   | homes on the side corners, `[0,1]` the short road, `[±0.5,-0.5]→[0,-1]` the long one |
| `orrery.yaml`         | hexagon + axis | hub `[0,0]` between the homes, two outer roads `[±0.45,±0.8]` |
| `tricorne.yaml`       | triangle, 3 sides | homes on the corners, a sector halfway along each edge, all three open into `[0,0]` |
| `saltire.yaml`        | square + X, 4 sides | homes on the corners, a sector on each edge, and `[0,0]` open to every home |
| `cinquefoil.yaml`     | five-pointed star, 5 sides | homes on a pentagon, a ring of five at 0.55 between them |
| `six-thrones.yaml`    | six-pointed star, 6 sides | homes on a hexagon, a ring of six at 0.58 between them |

**Make the `links` topology match the drawn shape** — a cross should link only through its hub,
a chain should link only end-to-end, a ring should close the loop. The picture and the pathing
should tell the same story.

## Per-sector feel (optional)

Everything below is optional; an omitted key falls back to ONE shared default (see the
brimstone header for exact fallbacks). `environment:` carries the look:

- **`sun`**: `azimuth`/`elevation` (deg), `color` `[r,g,b]`, `energy`, `ambient` (flat fill —
  raise for open/lit sectors, drop for murky ones), `planet-light` (0..4, default 0: how much the sector's
  planets add to `ambient`, in their own color; 1 is natural), `size` (disc width, default 900),
  `god-rays`, `bloom` (multiplier on the client's glow strength, default 1),
  `specular` (0..1, how hard the sun glints off metal hulls, default 0.3; near 1 it whites them out).
- **`nebula`**: the procedural sky. `style` is `emission` (default: a glowing cloud with dark dust lanes),
  `reflection` (thin strands around bright stars; most of the sky stays empty) or `dark-cloud` (black
  dust in front of dense starlight, for murky or empty sectors). `intensity` is the strength
  (0.04 to 0.10 is typical), `seed` picks the cloud shapes, `color-a`/`color-b` the palette.
  `azimuth`/`elevation` (deg, like the sun's) put the main cloud somewhere on purpose; omit both and the
  seed places it away from the sun. `size` (0.5 to 1.5) scales the clouds (not `dark-cloud`), `stars`
  (0 to 3) the star brightness. A value out of range refuses to load.
  Preview a sky without a server, with the same keys as options:
  `godot-mono --path client res://scenes/FxShowcase.tscn -- --fx=sky --fx-style=emission --fx-nebula-seed=4 --fx-intensity=0.08 --fx-color-a=0.42,0.2,0.55 --fx-color-b=0.2,0.34,0.68 --fx-sun=40,22`
  (add `--fx-out=<dir>` to save a still and quit, `--fx-view=back` to look the other way).
  Strong red gas lowers the contrast of red target markers, so keep red `emission` skies a little dimmer.
- **`planets`**: up to 4 planets in the background. Scenery only: nobody can reach one and radar ignores them.
  Only `type` is required. Each comes in two `style`s: `gas-giant` calm|stormy, `rocky` cratered|basin,
  `terran` temperate|violet, `ice` pale|dark, `lava` molten|embers (its cracks glow at night). The `seed` draws the surface and
  settles whatever is left out, and an unplaced planet keeps 50 degrees or more from the sun.
  `azimuth`/`elevation` place it like the sun. `distance` and `radius` share made-up units: only their ratio
  shows (radius / distance at most 0.7; more refuses to load). A gas giant's storms
  move once it is close enough (ratio above about 0.15). `color-a`/`color-b`, `atmosphere` (0..1) and
  `rings: { tilt, color }` (tilt 0 = edge-on, 90 = face-on; `rings: {}` lets the seed decide) are optional.
  With rings and a ratio above 0.45 the sector lies among them (Verge on Brimstone Gambit): at
  `elevation: 0` and `tilt: 0` they are level with the sector plane, as its belt is. They are thicker than the sector
  is wide and clear around the ships: give the sector an asteroid belt and `dust` for what is close by.
  Give them a pale color under a dim sun.
  90 to 140 degrees from the sun shows a good day side; near the sun you only see a crescent, and in front of
  it the planet hides the sun. It then also casts its shadow on the sector: ships, rocks and bases in it
  get only `ambient` light (looks only, radar ignores it). For the shadow, a unit of `distance` is as long as the sector's
  radius. So a planet of `radius` 1 or more can shade a whole sector, and one that stands beside the sun by its own
  angular radius, asin(radius / distance), shades half of it (Defaultio on Brimstone Gambit). The star chart marks the one that looks
  largest. A large, well lit planet drowns the gas and stars around it: keep it away from a nebula you want seen.
  Planets shade each other: distances and radii in one sector share their units, so a moon that stands between a
  planet and the sun drops its shadow on it. `--fx-moon=2.2,0.45,0.15` (toward the sun, aside, size, in the
  planet's radii) previews one and prints its map keys. Planets are as bright as the sun's `energy` makes them.
  Preview: `--fx=sky --fx-view=planet --fx-planet=gas-giant --fx-planet-seed=6 --fx-planet-at=100,5 --fx-sun=205,20`
  (`--fx-planet=rocky/basin:7,ice/dark:4` with `--fx-out` saves a still of each).
- **`dust`**: `amount` (0..1 how dusty: cloud count, size and thickness) and `opacity` (0..1, default 1)
  change both the look and how hard the dust cuts radar/vision. `density` (0.1 to 3, default 1) and
  `brightness` (0 to 3, default 1) are **visual only**: how thick the dust is drawn and how brightly it is
  lit. Set radar with the first two, then correct the look with these. Out of range refuses to load.
  Preview: `--fx=dust --fx-map=verge --fx-density=1 --fx-brightness=1` in `FxShowcase`.
  Omit the whole `dust` block → no dust and no dust shadow-shafts.
- **`aleph`**: colour of the warp gates standing in this sector, `blue` (default) or `brown`. Visual only.
  The gate at the other end of the link follows its own sector's setting.
- `radius` (absolute world units; omit → map `sector-radius` × scale), `asteroid-density`
  (per-sector multiplier).

## Recipe for a new map

1. Copy `brimstone-gambit.yaml` (keep its header) → `server/Content/maps/<kebab-name>.yaml`.
2. Set a unique `name`. Decide team count = number of garrisons; place homes at shape extremes.
3. Lay out `sectors` with `id`, `name`, `map-pos` forming your silhouette; give homes a larger
   `radius` and a garrison.
4. Write `links` so the gate topology matches the drawn shape.
5. Give each sector an `environment` block for mood (homes bright/lit, chokepoints murky/dusty).
   Mirror the two sides (cool vs. warm sun) so teams read as opposed but balanced.
6. Decide the research rocks (carbonaceous, silicon, uranium) of the neutral sectors, with the same odds on both
   sides. `special-spawn-chance: { carbonaceous: 0.8, silicon: 0.5, uranium: 0.15 }` rolls each class on its own
   every match (0 never, 1 always), so one can be missing from a match: that is intended. Give every class a
   chance somewhere (`tests/ConstructorTest` checks it). `special-count` + `special-weights` preset them instead.
7. Validate (node check above; then a real boot). Fix any `additionalProperties`/typo errors.
8. Smoke it: `dotnet run --project server -- --server --map "<name>"` and confirm the boot log
   lists it; the client lobby map picker shows it and draws the silhouette.

## Gotchas

- Kebab-case keys only (`sector-radius`, `map-pos`, `color-a`, `god-rays`). camelCase silently
  fails schema validation and boots as a null/default.
- Colors are `[r, g, b]` floats ~`0..1`, not 0–255.
- Changing `MapDef`/`SectorEnvDef` fields means: update the XML doc comment, then rerun
  `--gen-schemas`, then update `brimstone-gambit.yaml`'s header reference. A brand-new block
  **class** also needs a `[YamlSerializable(typeof(X))]` line in `server/Content/ServerYaml.cs`
  (build error `YDNG001` if missing) — map YAML is read through a source-generated context.
  `--gen-schemas` runs from source only (`dotnet run --project server -- …`); the published
  NativeAOT binary refuses it.
- Maps are geometry only — no ship/weapon/price/tech values live here (that's
  `tech-tree-content`). A map may override world `sector-scale` / `asteroid-density` /
  `sector-radius`, nothing else gameplay-balance.
