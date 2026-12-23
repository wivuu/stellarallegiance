# Original Allegiance art still in the repo

Meshes and textures converted from the open-source (MIT) Allegiance release that we have not
replaced with our own. License text: [NOTICE](NOTICE). Each model's textures are embedded in its
`.glb`, so replacing the model replaces its art. Paths are under `client/assets/`.

Files are named after the item they draw: see
[File names](docs/GLB-AND-HARDPOINT-FORMAT.md#file-names). The original name is the one Allegiance used,
for finding a mesh in the original art.

When a model is replaced, move its row to [Replaced](#replaced). `mdl2glb` in a GLB's
`asset.generator` marks a converted original.

## To replace

### Ships and stations

| In game | File | Original name | Triangles | Notes |
| --- | --- | --- | --- | --- |
| Devastator | `ships/devastator.glb` | `cap09` | 538 | Capital hull, drawn 75 units long |
| Supremacy Center, Adv Supremacy Center | `bases/supremacy.glb` | `ss21a` | 313 | One mesh for both tiers |
| Shipyard, Shipyard (Dry) | `bases/shipyard.glb` | `acs05` | 646 | One mesh for both tiers |

### Missiles, mines, chaff and probes

One mesh covers all three tiers of each.

| In game | File | Original name | Triangles |
| --- | --- | --- | --- |
| MRM Seeker | `missiles/mrm-seeker.glb` | `mis06` | 78 |
| MRM Quickfire | `missiles/mrm-quickfire.glb` | `mis08` | 78 |
| SRM Dumbfire | `missiles/srm-dumbfire.glb` | `mis05` | 78 |
| SRM Anti-Base | `missiles/srm-anti-base.glb` | `mis11` | 78 |
| Prox Mine | `mines/prox-mine.glb` | `dn_ptminprx` | 80 |
| Counter (chaff) | `chaff/counter.glb` | `acs40` | 64 |
| EWS Probe | `probes/ews-probe.glb` | `utl23` | 214 |

### Salvage pickups

Drawn only when the item floats loose in space.

| In game | File | Original name | Triangles |
| --- | --- | --- | --- |
| Gat Gun | `parts/gat-gun.glb` | `wep09` | 130 |
| Mini-Gun | `parts/mini-gun.glb` | `wep16` | 146 |
| AutoCan | `parts/autocan.glb` | `wep02` | 62 |
| ER Nanite | `parts/nanite.glb` | `wep18` | 62 |
| Fuel pod | `parts/fuel-pod.glb` | `acs36` | 176 |
| Ammo pack | `parts/ammo-pack.glb` | `acs29` | 56 |

## Named in content, never imported

`server/Content/core/equipment.yaml` names models that are not in the repo. Dropped
equipment is drawn as a plain puff until a mesh exists at `parts/<name>.glb`.

| Equipment | Model name | Original name |
| --- | --- | --- |
| Small, medium, large shield | `sm-shield`, `med-shield`, `lrg-shield` | `acs30`, `acs39`, `acs34` |
| Booster | `booster` | `acs48` |
| Light, cruise, heavy booster | `lt-booster`, `crs-booster`, `hvy-booster` | `dn_ptaftlgt`, `dn_ptaftcrs`, `dn_ptafthvy` |
| Signature cloak | `sig-cloak` | `acs38` |

## Replaced

These are ours now. The original name is what each file was called before the rename.

| In game | File | Original name |
| --- | --- | --- |
| Garrison, Garrison (Str) | `bases/garrison.glb` | |
| Outpost, Outpost (Hvy) | `bases/outpost.glb` | |
| Scout | `ships/scout.glb` | `fig13` |
| Lt Interceptor | `ships/lt-interceptor.glb` | `wc_icint` |
| Enh Fighter | `ships/enh-fighter.glb` | `wc_icfig` |
| Adv Fighter | `ships/enh-fighter.glb` painted with `ships/paint/adv-fighter.png` | |
| Bomber | `ships/bomber.glb` | `wc_icbmb` |
| Miner | `ships/miner.glb` | `utl19` |
| Constructor | `ships/constructor.glb` | `utl11` |
| Escape pod | `ships/pod.glb` | |
| Asteroids (13) | `asteroids/*.glb` | |
| Explosions and wreckage | `fx/` | |

Alephs, the sky and other effects are drawn in code. The logo, icons and cursors are our own.

Sounds are outside this list. Most of `audio/` is still original Allegiance audio: see
[audio-index.md](audio-index.md).
