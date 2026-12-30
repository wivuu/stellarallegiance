# GLB & Hardpoint Format — Ships and Bases

How visual meshes (`.glb`) and the **hardpoint** mount points that drive their FX,
weapons, lights and docking markers are authored, transported, and consumed in this
project.

There are two things that the words "hardpoint" and "GLB" touch, and they meet at one
naming convention:

1. **The hardpoint data contract** — the runtime list of mount points is a `HardpointDef`
   list on each `ShipClassDef`/`BaseDef` (`shared/Defs.cs`), sent **server → client over the
   wire** (`Protocol.MsgDefs`) and rendered by the client. This is live today.
2. **The GLB mesh convention** — a ship/base mesh is a `.glb` that carries its hardpoints
   *in the mesh itself* as empty nodes named `HP_<Kind>_<Index>`. **The GLB is now the
   authoritative source for the hardpoint inventory AND geometry**: at content load the
   server reads the mesh nodes and folds them into each hull/station's hardpoint list
   (`server/Content/HardpointGeometryMerge.cs`). The YAML content bundle
   (`server/Content/core/hulls.yaml` / `stations.yaml`) is a **binding/override layer** — it
   binds weapon-ids to mounts and may override a mount's position/direction, but it no longer
   declares *how many* mounts a hull has or where they sit. See §4.

The single rule that ties them together:

> **A hardpoint is a local-space node named `HP_<Kind>_<Index>` whose local +Z axis is the
> hardpoint's forward.** The GLB nodes, the streamed `HardpointDef`s, and the client markers
> all obey this, so the mesh geometry, the sim muzzles, and the client FX share one frame.

### File names

A `.glb` is named after what it is in the game, so the name can be read without a lookup table:

- **Lowercase kebab-case**, letters, digits and hyphens only: `gat-gun.glb`, never `GatGun.glb` or
  `gat_gun.glb`. Exported builds and Linux servers are case-sensitive.
- **A faction's own art starts with its acronym and an underscore**: `ic_` is the Iron Coalition, as in
  `ships/ic_scout.glb`, `bases/ic_garrison.glb` and `ships/paint/ic_adv-fighter.png`. That is the only
  underscore. Art any faction can use (guns, missiles, turrets, packs, asteroids) has no prefix.
- **The content id, without the tier**: `gat-gun-1/2/3` share `parts/gat-gun.glb`; `supremacy` and
  `supremacy-adv` share `bases/ic_supremacy.glb`. The `enh-` and `lt-` of a hull id are tiers too:
  `enh-fighter` is `ic_fighter.glb`, `lt-interceptor` is `ic_interceptor.glb`.
- **A mesh shared by different items takes the id of the lowest tier that uses it**: the Adv Fighter
  flies `ships/ic_fighter.glb` under its own paint. An item that gets its own mesh gets its own name.
- **The folder is the kind**, so the name does not repeat it: `missiles/mrm-seeker.glb`. Asteroids are the
  exception: `asteroids/asteroid-<class>-<shape>.glb`.
- **No source codes, versions or dates** (`wc_icfig`, `p1_fig`, `scout-v2`). A replacement keeps the name.

`model-name` in the content YAML is the file name without `.glb`. The server streams it to clients, so
renaming a shipped mesh needs a `Wire.ProtocolVersion` bump if the last release has the same version.

---

## 1. Coordinate & axis conventions

Everything is **local to the hull/base origin**, in the engine's `+Z = forward` convention.

| Axis | Direction |
|------|-----------|
| `+Z` | forward (nose / muzzle aim / "out the front") |
| `-Z` | aft (engine nozzles point their *forward* here, i.e. `Dir = (0,0,-1)`) |
| `+Y` | up |
| `+X` | right (ship's starboard) |

- **Offset** (`OffX/OffY/OffZ`) is the mount's position relative to the hull origin.
- **Forward / direction** (`DirX/DirY/DirZ`) is a (normally unit) vector giving the
  hardpoint's facing. A weapon muzzle faces `+Z`; an engine nozzle faces `-Z` (its plume
  streams aft).
- Units are world units (the same units the sim integrates in). Authored meshes are built
  at their true game size — there is no separate scale factor for ships (asteroids *are*
  scaled by `row.Radius`; ships/bases are not).

The client builds a marker's basis with `BasisFacingZ(forward)` (orthonormal, local +Z
along `forward`; see `ShipModelLoader.BasisFacingZ` / `BaseModelLoader.BasisFacingZ`). A
GLB node should be oriented the same way: **point the node's local +Z down the forward
vector.**

---

## 2. Hardpoint kinds (`HardpointKind`)

Defined in `shared/Defs.cs`. The enum is serialized as a **byte by declaration order**, so
it is **append-only** — never reorder or remove members, only add to the end.

| Byte | Kind | Meaning | Consumed today by |
|------|------|---------|-------------------|
| 0 | `Weapon` | gun muzzle; `WeaponId` names which `WeaponDef` fires from here | muzzle spawn (client prediction + server) |
| 1 | `MainEngine` | primary thruster nozzle | engine glow + team-trail anchor |
| 2 | `Booster` | afterburner / secondary nozzle | engine glow + team-trail anchor |
| 3 | `Thruster` | maneuvering (RCS) thruster | engine glow (cosmetic) |
| 4 | `Turret` | turret base | marker only (firing logic is a later phase) |
| 5 | `Light` | blinking nav light | blinking team-tinted beacon (`BaseBeacon`) |
| 6 | `DockingEntrance` | rectangular docking DOOR — markers **group in fives** into one bounded face a ship docks through (see [Docking doors](#docking-doors-grouped-dockingentrance)) | dock trigger + no-bounce carve-out (server sim + client prediction) |
| 7 | `DockingExit` | where a ship spawns back out | launch placement (`PlaceAtBase`: catapult along `normalize(pos)`) — one hardpoint = one exit |
| 8 | `Cockpit` | eye point for the first-person camera | first-person view (`CameraRig` parks the eye here; **client-only** — the sim never reads it) |

`Index` disambiguates multiples of one kind on the same hull (e.g. a Fighter's two
`Booster`s are `Booster_0` and `Booster_1`). `WeaponId` is meaningful only for `Weapon`
hardpoints (0 otherwise) and references a `WeaponDef.WeaponId`.

**Empty weapon mounts** — a `Weapon` hardpoint whose `WeaponId == HardpointDef.NoWeapon`
(`uint.MaxValue`) is an **empty mount**: it exists on the hull and streams to the client, but
fires nothing and is assignable via the loadout UI. It never resolves in `WeaponDefs`, so
every `TryGetValue`-guarded consumer (sim muzzles, client `DefRegistry.WeaponSlots`, payload
mass) skips it. `0` cannot mean "empty" — `weapon-id 0` is a real weapon (the scout cannon).
A GLB `HP_Weapon_N` node with no YAML entry binding it becomes exactly such an empty mount.

### How each kind is used by the client

- **Weapon** — `DefRegistry.TryGetWeapon` finds the first `Weapon` hardpoint and its
  `WeaponDef`; `PredictionController` spawns the bolt at `origin + Rot·Offset`, aimed along
  `Rot·Dir` (`PredictionController.cs:180`). The offset/forward fully determine the muzzle,
  so moving the hardpoint moves the muzzle with no code change.
- **MainEngine / Booster / Thruster** — `ShipModelLoader.AttachEngineGlow` collects every
  engine-class nozzle offset and feeds them to the `EngineGlow`; the average nozzle Z
  anchors the `TeamTrail`. (A pod gets the trail but no glow — it's a powered-down
  lifeboat.)
- **Light** — `BaseModelLoader` parks a self-phasing blinking `BaseBeacon` (emissive mote +
  `OmniLight3D`) at each `Light`, team-tinted. When the loaded `base.glb` carries its own
  `HP_Light_*` nodes the beacons follow those authored hull positions (via
  `GlbLoader.FindHardpoints`); they fall back to the def-seeded `Light` offsets only for the
  procedural sphere placeholder.
- **Turret** — carried as data and shown as a positioned `HP_` marker now; firing logic is a later
  phase.
- **DockingEntrance / DockingExit** — real gameplay: entrances define the rectangular docking doors a
  ship docks through (below); the exit is the launch mouth (`PlaceAtBase` catapults a spawning ship
  from `HP_DockingExit_0` outward along `normalize(pos)`).
- **Cockpit** — `CameraRig` resolves the local ship's `HP_Cockpit_0` marker to a ship-local eye
  offset for the first-person camera (falling back to `(0, 0.5, 1)` when a hull carries none).
  Client-only: no server plumbing, no wire change (`Kind` is a generic `u8`).

### Docking doors (grouped `DockingEntrance`)

`HP_DockingEntrance_*` markers are **NOT** independent docking points. They come in **groups of five,
in ascending index order**, each group defining ONE bounded **rectangular docking face** ("door").
Sort every `HP_DockingEntrance_*` by its trailing index and chunk into consecutive fives — a base may
author **any number of doors** (the current `base.glb` has exactly one, indices `0..4`):

- **ONE** marker of the group is the **face marker**: its position is the face reference point and
  its forward (local +Z node axis = the parsed `Dir`) is the **INWARD normal** — the direction a ship
  travels when entering. A ship docks when it intersects this bounded virtual plane. The face marker
  is detected by **ORIENTATION**, not by its slot in the group: source art may author it
  at an arbitrary position among the five, with the four rim markers' forwards pointing **outward in
  the face plane** (at/away from their opposite sibling) and only the face marker's forward
  perpendicular to the spread. `DockFaceParser.FaceMarker` scores each marker by its worst |cos|
  against any sibling direction and takes the least-aligned; when all five share one forward (legacy
  authoring: face first) every score ties at ~0 and the lowest index wins — the old first-is-face
  rule falls out as the tiebreak.
- The **other four** markers mark the door **boundary** — nominally the bottom / top / left / right
  side midpoints of the rectangle. They are parsed **order-agnostically**: each is projected onto the
  face plane and their projections define the two in-plane axes and half-extents (never assume which
  of the four is which side).

Docking triggers on pure geometry — no facing/velocity gate. A ship (a sphere of
`CollisionConfig.ShipRadius`) docks when it is within the rectangle laterally (± the half-extents +
ship radius) and within a depth window `along ∈ [−CollisionConfig.DockFaceDepth, +ShipRadius]` of the
face along its inward normal (the depth window is an anti-tunneling slack so a fast ship can't skip
the thin plane between ticks). The rest of the base is a solid hull.

**Multi-door example** — a station with two docking bays authors ten entrance markers:

```
HP_DockingEntrance_0..4   door A (1 face marker + 4 boundary side-midpoints,
HP_DockingEntrance_5..9   door B  in ANY order within the group — orientation decides)
```

The shipping `ic_garrison.glb` has two one-way galleries running in opposite directions. Each has a door
at its green mouth (face markers `Entrance_0` and `Entrance_5`) and a `DockingExit` at its red mouth. `ic_outpost.glb` has one
such gallery (face marker `Entrance_0`), and so do `ic_supremacy.glb`, `ic_expansion.glb` and `ic_tactical.glb`.

Indices need not restart at multiples of five — they are sorted then chunked. If the total entrance
count is **not** a multiple of five, the leftover markers fall back to legacy single-point discs
(old behaviour) with a load warning, so a mis-authored asset never hard-crashes.

**One parser, both peers.** `shared/Collision/DockFace.cs` (`DockFaceParser.Build`) turns the grouped
markers into `DockFace[]` from the SAME GLB bytes for BOTH the server sim (`World.LoadBase`) and the
client prediction (`CollisionWorld.AddBase`) — the geometry must stay bit-identical or the ship
rubber-bands at the bay mouth. `tools/collision-hull/bake.py` reads the SAME grouped doors to carve
the flight corridor per door (radius = the door rectangle's half-diagonal + a ship radius) so no baked
COL part can cap a doorway.

---

## 3. The data contract: `HardpointDef`

`shared/Defs.cs`:

```csharp
public sealed class HardpointDef
{
    public HardpointKind Kind;
    public byte  Index;            // disambiguates multiples of one kind
    public float OffX, OffY, OffZ; // local offset from hull origin
    public float DirX, DirY, DirZ; // local forward (+Z muzzle / −Z nozzle)
    public uint  WeaponId;         // Weapon hardpoints only; NoWeapon = empty mount; 0 otherwise
}
```

Hardpoints hang off the content defs that own them:

- `ShipClassDef.Hardpoints` (one def per ship class; `ClassId` is a raw byte — new hulls are
  data-only additions; the pod uses reserved `ClassId = 255`).
- `BaseDef.Hardpoints` (one def per base type; also carries `Radius` and `MaxHealth`).

The values are **authored in YAML** (`server/Content/core/hulls.yaml` / `stations.yaml`) and
merged with the GLB mesh nodes at load (§4); there is **no compile-in content**. The client
keeps **no compile-time tuning fallback** — until the `MsgDefs` frame arrives it guards
(holds authority) rather than rendering baked numbers.

### How the stock hulls resolve (post-merge)

The merged hardpoint list is **YAML-declared entries first (in YAML order), then the
unclaimed GLB nodes appended by kind byte, then index**. For the stock content:

| Hull / base | Merged hardpoints (armed weapons **bold**) |
|-------------|-----------|
| **Scout** (class 0) | **Weapon_0** (id 0, YAML-bound to mesh); Cockpit_0 (YAML); *appended:* Weapon_1 (empty/`NoWeapon`), Booster_0/1, Thruster_0, Light_0..2 → 9 total |
| **Fighter** (class 1) | **Weapon_0**/**Weapon_1** (id 1), **Weapon_2** (id 3 seeker) (all YAML-bound to mesh); Booster_0/1 (YAML); Cockpit_0 (YAML); *appended:* Thruster_0, Light_0..4 → 12 total |
| **Bomber** (class 2) | **Weapon_0**/**Weapon_3** (id 0), **Weapon_1**/**Weapon_2** (id 12), **Weapon_4** (id 5 anti-base rack), **Turret_0/1** (id 0) (all YAML-bound to mesh); *appended:* MainEngine_0/1, Booster_0/1, Light_0..4, Cockpit_0 → 17 total |
| **Pod** (class 255) | *no YAML entries;* ic_pod.glb supplies all: MainEngine_0, Light_0..3, Cockpit_0 → 6 total (unarmed) |
| **Garrison base** (type 0) | *no YAML entries;* ic_garrison.glb supplies all: Turret_0..3, Light_0..43, DockingEntrance_0..9, DockingExit_0..1 → 60 total |

Geometry is world-scaled at merge time by `ws = ModelLength / LongestAxis` (ships) or
`Radius*2 / LongestAxis` (stations) — the same scale `World.LoadShipHull` / `World.LoadBase`
bake for the sim hull, so muzzles/markers land on the visible mesh feature.

### Wire format (`Protocol.MsgDefs`)

Sent once, right after `Welcome`, full-float (not a hot per-tick frame). Hardpoints are
encoded by `Protocol.WriteHardpoints` (`server/Net/Protocol.cs`). `WeaponId` is a full `u32`,
so the `NoWeapon` (`uint.MaxValue`) empty-mount sentinel round-trips to the client
(`GameNetClient.ReadHardpoints` reads `r.ReadUInt32()`):

```
count : u8
repeat count times:
  Kind     : u8   (HardpointKind)
  Index    : u8
  OffX,OffY,OffZ : f32 f32 f32
  DirX,DirY,DirZ : f32 f32 f32
  WeaponId : u32
```

The same block is embedded per ship class (after its flight stats + `MaxHull` + `FactionId`)
and per base type (after `Radius` + `MaxHealth`). The client deserializes into the same
`HardpointDef` and stashes them in `DefRegistry`.

**Operator runtime edits** flow through here: an `Upsert*` that moves a nozzle or muzzle is
reflected on the **next spawn** with no client rebuild, because the marker positions are
derived from the def, not hard-coded.

---

## 4. The GLB mesh convention

A ship/base `.glb` is the planned replacement for the procedural placeholder mesh. The
contract is intentionally identical to the marker contract so the swap is transparent.

### Node naming

Each hardpoint is an **empty / `Marker3D`-equivalent node** in the GLB scene tree, named
exactly:

```
HP_<Kind>_<Index>
```

where `<Kind>` is the `HardpointKind` name (`Weapon`, `MainEngine`, `Booster`, `Thruster`,
`Turret`, `Light`, `DockingEntrance`, `DockingExit`, `Cockpit`) and `<Index>` is the byte index. This
is the same string the loaders synthesize today:
`Name = $"HP_{hp.Kind}_{hp.Index}"` (`ShipModelLoader.cs:161`, `BaseModelLoader.cs:78`).

Examples: `HP_Weapon_0`, `HP_Booster_0`, `HP_Booster_1`, `HP_MainEngine_0`,
`HP_Light_1`, `HP_DockingExit_0`.

### Node transform

- **Position** = the hardpoint local offset.
- **Orientation** = local **+Z points along the hardpoint forward**. (Engine nozzles face
  `-Z`/aft; weapon muzzles face `+Z`/forward.)
- Nodes are **children of the mesh node** (the +Z-forward hull node), so the whole mesh can
  be re-parented/rotated as a unit and the hardpoints ride along in the same local frame.

### Mesh authoring

- Build the hull/base at **true game scale**, centered on the hull origin, nose along `+Z`.
- Use a **glTF metallic-roughness** material (the standard PBR set: baseColor / normal /
  ORM). It imports onto a Godot `StandardMaterial3D` with colour/roughness/metalness/AO
  wired automatically. The team tint is currently applied as a `MaterialOverride`; an
  authored GLB should expect its material to be tinted or overridden per team.
- **Normal maps are OpenGL-style** (green = +Y), Godot's default — no flip.

### Server-side GLB → hardpoint merge (live)

At content load the server folds the GLB mesh nodes into each hull/station's hardpoint list —
`server/Content/HardpointGeometryMerge.cs`, run inside `ContentLoader.Load` **between**
`CoreValidator.Validate` and `FactionsContentProjection.Project`, mutating the core model's
`Hull.Hardpoints` / `Station.Hardpoints` in place (the projection stays a dumb field cast).
The merge is generic — **no per-hull special cases in code**:

For each hull/station with a `model-name`, it loads `ships/<model>.glb` /
`bases/<model>.glb` via `SimAssets.TryLoad`, world-scales each `HP_<Kind>_<Index>` node's
position by `ws` (see above), then:

1. **YAML entries bind and override, keyed by `(kind, index)`.** A YAML hardpoint supplies
   `weapon-id` and, when it authors any `off-*`/`dir-*`, **overrides** the mesh node's
   position/direction; unauthored geometry falls back to the matching mesh node. A YAML entry
   with **neither** authored geometry **nor** a matching mesh node is a **boot error** (naming
   id + kind + index). Fully-authored YAML entries may add mounts the mesh lacks (the cockpit
   on hulls whose GLB has no `HP_Cockpit_0`).
2. **Every mesh node not claimed by a YAML entry is appended**, in deterministic order (kind
   byte, then index). An appended `Weapon` node becomes an **empty mount** (`WeaponId =
   NoWeapon`); every other kind gets `0`. Appended empty weapon mounts land at the end and are
   skipped by every armed-weapon consumer, so the barrel spread-seed indices of the bound guns
   (server `Simulation`, client `DefRegistry.WeaponSlots`) are unchanged.
3. **No model / missing GLB ⇒ nodes is empty**, so every YAML entry must be fully authored
   (else boot error) and nothing is appended. Boot therefore requires the assets dir for stock
   content (the published layout and the test dirs both resolve it via `SimAssets.Resolve`).

Boot-time validation (merge + shared `ContentValidator`): a hardpoint with no position
source, no direction source, a zero-length authored/mesh direction, a duplicate `(kind,index)`
(in YAML or GLB), or a `ModelLength`/`Radius ≤ 0` alongside a `model-name` all fail fast. A
bound weapon-id that doesn't resolve is still an error; `NoWeapon` is accepted.

Downstream everything reads the merged, streamed defs: `AttachEngineGlow`, the weapon/muzzle
spawn, the beacons, `CameraRig` cockpit, `TargetMarkers` — they only ever look up
nodes/offsets by the `HP_` contract, so the merge needs no client change to the wire.

> **One committed file per asset:** the `.glb` is the *only* file checked in per asset (it
> embeds its own PNG textures). Godot still imports it the normal way — `GlbLoader` loads the
> resulting `res://...glb` `PackedScene` — but the import artifacts it leaves on disk
> (`.glb.import`, the extracted `_N.png`, and their `.png.import`) are **gitignored**
> (`client/.gitignore`: `assets/**/*.import`, `assets/**/*.png`), not committed.
>
> Because the sidecars aren't in the repo, anything that loads `res://` assets **must run an
> import first** or it silently falls back to the procedural placeholder
> (`ResourceLoader.Exists` is false until then). The editor imports on open; for headless /
> CI / export builds run `godot --headless --import --path client` before exporting.
>
> **Embedded textures stay compressed on the graphics card.** The `client/addons/glb_textures` editor plugin picks
> each texture's settings from the material slot that uses it, during the import itself (editor or headless), so
> there is no sidecar to commit. Base colour and ORM become Basis Universal, which is quick to import, small on disk
> and turned into BC7 / ASTC while loading (about 0.1 s per 4K texture, on the loading thread). Normal maps become
> BC5 / EAC RG11, emission BC1 / ETC2, all with mipmaps. Ship paints (`assets/ships/paint/*.png`) are treated like
> base colour. To change the policy edit `texture_policy.gd` and run `tools/godot-import.ps1 -Force`:
> it redoes the textures affected. Don't edit a `.png.import` by hand, the plugin puts it back. Other textures
> outside a `.glb` (UI, cursors, icons) are not touched.

---

## 5. `ship-gen` — the procedural ship/GLB generator

`tools/ship-gen/` turns a compact **YAML part list** into a single Godot-ready `.glb` with
baked PBR materials and the `HP_<Kind>_<Index>` nodes already placed. It is the sibling of
`tools/asteroid-gen/` (pure Python: numpy + Pillow + pygltflib, no system deps), and the
same Docker-as-canonical-producer rule applies (same input ⇒ same bytes within the pinned
build image).

> The Python sources (`parts.py`, `glb.py`, `bake.py`) build the GLB from the YAML below;
> outputs land in `tools/ship-gen/build/` (gitignored, like `asteroid-gen`). None of the hulls
> in `client/assets/ships/` is ship-gen output any more; `ship-1-0N` are generated examples. `build/manifest.json` records each output's bytes / sha256 /
> part & hardpoint counts.

### YAML schema

```yaml
name: ship-1-00          # output basename (-> ship-1-00.glb)
seed: 1755663524         # RNG seed (deterministic shape, if procedurally varied)
parts:                   # the mesh, assembled from primitive parts
  - type: cylinder
    material: hull       # hull | cockpit | engine  (-> a baked PBR material)
    radius: 2.04
    length: 6.05
    taper: 0.36          # scalar end-taper (cylinder)
    segments: 16
  - type: ellipsoid
    material: cockpit
    size:    [0.9, 0.48, 1.09]
    pos:     [0.0, 0.54, 1.36]
  - type: cylinder
    material: engine
    radius: 0.42
    length: 1.64
    segments: 12
    pos:     [1.3, 0.0, -2.53]
    mirror:  x           # also emit the X-mirrored copy (port/starboard symmetry)
  - type: wedge
    material: hull
    size:    [0.15, 2.13, 2.31]
    rot:     [0, 0, -90] # Euler degrees
    pos:     [1.83, 0.0, -0.6]
    mirror:  x
hardpoints:              # -> HP_<Kind>_<Index> nodes baked into the GLB
  - kind: Weapon         # a HardpointKind name
    index: 0
    offset:  [0.0, 0.0, 3.52]
    forward: [0, 0, 1]   # +Z muzzle
  - kind: Booster
    index: 0
    offset:  [-1.3, 0.0, -3.35]
    forward: [0, 0, -1]  # -Z nozzle
  - kind: Booster
    index: 1
    offset:  [1.3, 0.0, -3.35]
    forward: [0, 0, -1]
```

### Part fields

| field | applies to | meaning |
|-------|-----------|---------|
| `type` | all | primitive: `cylinder`, `ellipsoid`, `wedge`, `taper`, … |
| `material` | all | `hull` / `cockpit` / `engine` — selects a baked PBR material |
| `pos` | all | `[x,y,z]` local position (default origin) |
| `rot` | all | `[x,y,z]` Euler **degrees** (default none) |
| `mirror` | all | `x` (or `y`/`z`) — also emit the axis-mirrored copy |
| `radius`, `length`, `segments` | `cylinder` | tube dimensions + radial tessellation |
| `taper` | `cylinder` | scalar end-radius factor; `taper` part takes a `[ex,ey]` pair |
| `size` | `ellipsoid`/`wedge`/`taper` | `[x,y,z]` extents |

The `hardpoints:` block maps **one-to-one** onto `HardpointDef` (`kind`→`Kind`,
`index`→`Index`, `offset`→`Off*`, `forward`→`Dir*`). The generator writes them as
`HP_<Kind>_<Index>` nodes (forward → local +Z), so the GLB satisfies the §4 convention by
construction.

### The GLB is the authority; content YAML binds

The GLB's `HP_<Kind>_<Index>` nodes are now the **authoritative inventory and geometry** — the
server-side merge (§4) reads them at load and streams the result. When authoring a hull:

- Put every mount **in the mesh** (`ship-gen` `hardpoints:` block below, or by hand). The
  count and placement of `Weapon`/`Booster`/`Thruster`/`Turret`/`Light`/`Docking*` mounts come
  from the GLB — you do **not** list them in `hulls.yaml`.
- In `hulls.yaml` / `stations.yaml`, author **only** what the mesh can't carry: `weapon-id`
  bindings for the mounts you want armed (an unbound `HP_Weapon_N` streams as an empty mount),
  a `Cockpit` (no GLB carries one), and any deliberate position/direction **override** (e.g.
  the bomber's belly torpedo, whose authored `off/dir` win over the mesh `HP_Weapon_1`).
- A `weapon-id` bound to a mount whose mesh node is absent is a boot error — bind only mounts
  the mesh actually has (or author full `off/dir` to add a mesh-less mount).

---

## 6. Quick reference — adding a new hull or base

1. **Author the mesh** as `name.glb` via `ship-gen` YAML (parts + `hardpoints:`), or by hand
   in a DCC tool placing empty nodes named `HP_<Kind>_<Index>` (local +Z = forward).
2. **Add the gameplay def** in `shared/Defs.cs` `GameContent`:
   a `ShipClassDef` (new byte `ClassId`) or `BaseDef`, with a matching `Hardpoints` list.
   Flight stats come from a `FlightModel` block; weapons reference a `WeaponDef.WeaponId`.
3. **Ship the GLB to the client**: copy the single `.glb` into `client/assets/...` and import it
   (open the editor or `godot --headless --import --path client`). Commit only the `.glb` — the
   regenerated `.import`/`.png` artifacts are gitignored.
4. The defs flow server → client automatically on connect (`MsgDefs`); the client guards
   until they arrive, then renders markers/FX from them (and, once the GLB loader path is
   wired, overrides the placeholder with your mesh).

## Source map

| File | Role |
|------|------|
| `shared/Defs.cs` | `HardpointKind`, `HardpointDef` (incl. `NoWeapon` sentinel), `ShipClassDef`, `BaseDef` |
| `server/Content/core/hulls.yaml` / `stations.yaml` | authored hull/station content: weapon-id bindings, cockpit, geometry overrides |
| `server/Content/HardpointGeometryMerge.cs` | folds GLB `HP_` nodes into the hardpoint lists (inventory + geometry authority) at load |
| `server/Content/ContentLoader.cs` | runs the merge between `CoreValidator` and the projection |
| `shared/ContentValidator.cs` | boot-time hardpoint checks (unique `(kind,index)`, non-zero dir, weapon-id resolves or `NoWeapon`) |
| `server/Net/Protocol.cs` | `WriteHardpoints` / `BuildDefs` — the `MsgDefs` wire encoding |
| `client/scripts/DefRegistry.cs` | client-side def store; `GetHardpoints`, `TryGetWeapon` |
| `client/scripts/ShipModelLoader.cs` | ship placeholder mesh + `HP_` markers + engine glow/trail |
| `client/scripts/BaseModelLoader.cs` | base placeholder sphere + `HP_` markers + nav beacons |
| `client/scripts/PredictionController.cs` | muzzle spawn from the `Weapon` hardpoint offset/forward |
| `tools/ship-gen/` | YAML-parts → `.glb` (+ baked PBR + `HP_` nodes) generator |
| `tools/asteroid-gen/README.md` | sibling generator; reference for the GLB/Godot import pipeline |
