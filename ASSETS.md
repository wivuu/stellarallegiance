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
| Shipyard, Shipyard (Dry) | `bases/ic_shipyard.glb` | `acs05` | 646 | One mesh for both tiers |

## Replaced

These are ours now. The original name is what each file was called before the rename.
"Not drawn yet" means the game has no place that shows the model: equipment doesn't drop as
salvage, and the hangar shows no part models.

| In game | File | Original name |
| --- | --- | --- |
| Garrison, Garrison (Str) | `bases/ic_garrison.glb` | |
| Outpost, Outpost (Hvy) | `bases/ic_outpost.glb` | |
| Supremacy Center, Adv Supremacy Center | `bases/ic_supremacy.glb` | `ss21a` |
| Scout | `ships/ic_scout.glb` | `fig13` |
| Lt Interceptor | `ships/ic_interceptor.glb` | `wc_icint` |
| Enh Fighter | `ships/ic_fighter.glb` | `wc_icfig` |
| Adv Fighter | `ships/ic_fighter.glb` painted with `ships/paint/ic_adv-fighter.png` | |
| Bomber | `ships/ic_bomber.glb` | `wc_icbmb` |
| Devastator | `ships/ic_devastator.glb` | `cap09` |
| Miner | `ships/ic_miner.glb` | `utl19` |
| Constructor | `ships/ic_constructor.glb` | `utl11` |
| Escape pod | `ships/ic_pod.glb` | |
| Prox Mine | `mines/prox-mine.glb` | `dn_ptminprx` |
| MRM Seeker | `missiles/mrm-seeker.glb` | `mis06` |
| MRM Quickfire | `missiles/mrm-quickfire.glb` | `mis08` |
| SRM Dumbfire | `missiles/srm-dumbfire.glb` | `mis05` |
| SRM Anti-Base | `missiles/srm-anti-base.glb` | `mis11` |
| Counter (chaff) | `chaff/counter.glb` | `acs40` |
| EWS Probe | `probes/ews-probe.glb` | `utl23` |
| Gat Gun | `parts/gat-gun.glb` | `wep09` |
| Mini-Gun | `parts/mini-gun.glb` | `wep16` |
| AutoCan | `parts/autocan.glb` | `wep02` |
| ER Nanite | `parts/nanite.glb` | `wep18` |
| Fuel pod | `parts/fuel-pod.glb` | `acs36` |
| Ammo pack | `parts/ammo-pack.glb` | `acs29` |
| Small shield (not drawn yet) | `parts/sm-shield.glb` | `acs30` |
| Medium shield (not drawn yet) | `parts/med-shield.glb` | `acs39` |
| Large shield (not drawn yet) | `parts/lrg-shield.glb` | `acs34` |
| Booster (not drawn yet) | `parts/booster.glb` | `acs48` |
| Light booster (not drawn yet) | `parts/lt-booster.glb` | `dn_ptaftlgt` |
| Cruise booster (not drawn yet) | `parts/crs-booster.glb` | `dn_ptaftcrs` |
| Heavy booster (not drawn yet) | `parts/hvy-booster.glb` | `dn_ptafthvy` |
| Signature cloak (not drawn yet) | `parts/sig-cloak.glb` | `acs38` |
| Small turret, at a manned Bomber station | `parts/small-turret.glb` | |
| Large turret, at a manned capital-ship station | `parts/large-turret.glb` | |
| Asteroids (13) | `asteroids/*.glb` | |
| Explosions (their smoke is also the booster trail's) and wreckage | `fx/` | |

Alephs, the sky and other effects are drawn in code. The logo, icons and cursors are our own.

Sounds are outside this list. Most of `audio/` is still original Allegiance audio: see
[audio-index.md](audio-index.md).
