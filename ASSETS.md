# Original Allegiance art still in the repo

Meshes and textures converted from the open-source (MIT) Allegiance release that we have not
replaced with our own. License text: [NOTICE](NOTICE). Each model's textures are embedded in its
`.glb`, so replacing the model replaces its art. Paths are under `client/assets/`.

When a model is replaced, move its row to [Replaced](#replaced). `mdl2glb` in a GLB's
`asset.generator` marks a converted original.

## To replace

### Ships and stations

| In game | File | Triangles | Notes |
| --- | --- | --- | --- |
| Devastator | `ships/cap09.glb` | 538 | Capital hull, drawn 75 units long |
| Constructor | `ships/utl11.glb` | 640 | Replacement started in the art repo (`alleg-art`) |
| Supremacy Center, Adv Supremacy Center | `bases/ss21a.glb` | 313 | One mesh for both tiers |
| Shipyard, Shipyard (Dry) | `bases/acs05.glb` | 646 | One mesh for both tiers |

### Missiles, mines, chaff and probes

One mesh covers all three tiers of each.

| In game | File | Triangles |
| --- | --- | --- |
| MRM Seeker | `missiles/mis06.glb` | 78 |
| MRM Quickfire | `missiles/mis08.glb` | 78 |
| SRM Dumbfire | `missiles/mis05.glb` | 78 |
| SRM Anti-Base | `missiles/mis11.glb` | 78 |
| Prox Mine | `mines/dn_ptminprx.glb` | 80 |
| Counter (chaff) | `chaff/acs40.glb` | 64 |
| EWS Probe | `probes/utl23.glb` | 214 |

### Salvage pickups

Drawn only when the item floats loose in space.

| In game | File | Triangles |
| --- | --- | --- |
| Gat Gun | `parts/wep09.glb` | 130 |
| Mini-Gun | `parts/wep16.glb` | 146 |
| AutoCan | `parts/wep02.glb` | 62 |
| ER Nanite | `parts/wep18.glb` | 62 |
| Fuel pod | `parts/acs36.glb` | 176 |
| Ammo pack | `parts/acs29.glb` | 56 |

## Unused originals

Nothing in the game content uses these. They can be deleted instead of replaced.

| File | Was |
| --- | --- |
| `ships/fighter.glb`, `ships/scout.glb`, `ships/bomber.glb`, `ships/miner.glb` | Early ship models. `fighter.glb` is still the example in `tools/collision-hull/README.md` |
| `ships/wc_icadv.glb` | Adv Fighter, before it shared the Enh Fighter mesh |
| `missiles/mis01.glb`, `missiles/mis09.glb` | Early missiles |
| `mines/acs41.glb` | Early mine |
| `probes/acs64.glb` | Early probe |

## Named in content, never imported

`server/Content/core/equipment.yaml` names original models that are not in the repo. Dropped
equipment is drawn as a plain puff until a mesh exists at `parts/<name>.glb`.

| Equipment | Model name |
| --- | --- |
| Small, medium, large shield | `acs30`, `acs39`, `acs34` |
| Booster | `acs48` |
| Light, cruise, heavy booster | `dn_ptaftlgt`, `dn_ptaftcrs`, `dn_ptafthvy` |
| Signature cloak | `acs38` |

## Replaced

These are ours now. Some files keep their original Allegiance name.

| In game | File |
| --- | --- |
| Garrison, Garrison (Str) | `bases/garrison.glb` |
| Outpost, Outpost (Hvy) | `bases/Outpost.glb` |
| Scout | `ships/fig13.glb` |
| Lt Interceptor | `ships/wc_icint.glb` |
| Enh Fighter | `ships/wc_icfig.glb` |
| Adv Fighter | `ships/wc_icfig.glb` painted with `ships/paint/adv-fighter.png` |
| Bomber | `ships/wc_icbmb.glb` |
| Miner | `ships/utl19.glb` |
| Escape pod | `ships/pod.glb` |
| Asteroids (13) | `asteroids/*.glb` |
| Explosions and wreckage | `fx/` |

Alephs, the sky and other effects are drawn in code. The logo, icons and cursors are our own.

Sounds are outside this list. Most of `audio/` is still original Allegiance audio: see
[audio-index.md](audio-index.md).
