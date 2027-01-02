---
name: hulls-weapons
description: Author and tune playable HULLS (ships), WEAPONS (guns), and LAUNCHERS/expendables (missiles, mines, decoys, probes) in server/Content/core. Use when adding or rebalancing a hull's stats/shield/afterburner/payload, mounting or swapping a weapon on a hull, tuning a cannon/missile/torpedo, budgeting payload-capacity vs default cargo, or debugging a CoreValidator/ContentValidator boot refusal about loadouts, mass, or win conditions. For HP_ node geometry/placement use the `hardpoints` skill; for wiring a brand-new authored FIELD end-to-end (model→wire→client) use the `tech-tree-content` skill.
---

# Configuring hulls, ships & weapons

All ship/weapon balance is **authored YAML, streamed at runtime** — no compile-time content, no
client fallback (see the `tech-tree-content` skill for the full pipeline & iron rules). This skill
is the hands-on reference for the content files that define what a ship *is* and *carries*.

## The files (all under `server/Content/core/`)

| File | Defines | Wire id |
|------|---------|---------|
| `hulls.yaml` | playable ships + escape pod: flight stats, payload, hardpoint bindings, default cargo, equipment slots (`allowed-parts`/`preferred-parts`), energy/ammo pools | `class-id` |
| `weapons.yaml` | guns (cannons): damage via projectile, cadence, spread, mass, `mount-family`, `ammo-per-shot`/`energy-per-shot` | `weapon-id` |
| `projectiles.yaml` | the bolt each gun fires: damage (`power`), speed, `damage-type`, look | — |
| `damage.yaml` | the damage table: what each `damage-type` does to each `defense-type` | — |
| `launchers.yaml` | missile racks + chaff/mine/probe dispensers: `amount` (rounds on a hull without `magazine-capacity`), cadence, mounted `mass`, referenced expendable | `weapon-id` |
| `expendables.yaml` | the payloads a launcher fires: missiles/mines/decoys/probes — ballistics, `mass`, `cargo-id`, `can-damage-base` — plus `fuels:` (fuel pods) and `ammo-packs:` (both pure cargo, no launcher; auto-load into the tank/magazine when it runs dry; at most ONE ammo-pack entry — ContentValidator refuses a second) | `cargo-id` (dispensed kinds) |
| `equipment.yaml` | the shield/afterburner/cloak PARTS a hull's `allowed-parts` may pick from — one per-ship slot each, no payload cost | `EquipmentDef.EquipmentId` (catalog position) |
| `drones.yaml` | the drones the commander buys besides miner and constructor (layers, carriers): price, build time, techs, the hull it flies (`hull-id`), what it lays | list position |
| `stations.yaml` | bases/garrisons (`base-type-id`) — see `hardpoints` skill for their docking nodes | `base-type-id` |

The manifest `core.manifest.yaml` lists which files load; bump its `version:` when adding a file.

## The shared weapon-id namespace

`weapons.yaml` guns and `launchers.yaml` racks share **one** `weapon-id` space. A hull hardpoint's
`weapon-id` may resolve to either. Current stock ids (verify against the files — do not trust this
table blindly after edits):

| id(s) | thing | file | mounted mass |
|----|-------|------|--------------|
| 0/1/2 | PW Gat Gun 1/2/3 — the all-round gun | weapons | 1 |
| 9/10/11 | PW Mini-Gun 1/2/3 — rapid-fire | weapons | 1 |
| 12/13/14 | PW AutoCan 1/2/3 — heavy assault gun | weapons | 1 |
| 15/16/17 | ER Nanite 1/2/3 — the **healing** gun | weapons | 2 |
| 3/18/19 | MRM Seeker 1/2/3 | launchers | 4 |
| 4/20/21 | SRM Quickfire 1/2/3 (ids `mrm-quickfire-*`) | launchers | 2 |
| 5/22/23 | SRM Anti-Base 1/2/3 (**`can-damage-base`**) | launchers | 4 |
| 24/25/26 | SRM Dumbfire 1/2/3 (needs no lock, never leads) | launchers | 4 |
| 6/27/28 · 7/29/30 · 8/31/32 | counter / prox-mine / ews-probe dispenser tiers 1/2/3 (NOT hull-mounted — dispensed from cargo, on hulls that accept `counter` / `prox-mine` / `probe`) | launchers | 0 |
| 35/36/37 · 38 | EW Disruptor 1/2/3 · EW Galvonic Blaster | weapons | see file |
| 39/40/41 | PW Mini-AC 1/2/3 — the Gunship's fixed gun | weapons | 1 |
| 42/43 · 44 · 49/50 | XRM Anti-Base 1/2 · SRM Seismic (all **`can-damage-base`**) · LRM 2-Side / 1-Side Resonator | launchers | see file |
| 66/67 · 68/69/70 | EW Sniper 1/2 · EW Utl Cannon 1/2/3 — the stealth hulls' energy guns (`stealth-gun`; shots ignore the ship's speed) | weapons | 2 |
| 71/72/73 · 74/75 | LRM Hunter 1/2/3 · LRM Killer 1/2 (needs no lock, in any direction) — stealth hulls, bombers, Gunship | launchers | 4 |
| 76/77 | EMP Mine dispensers 1/2 (cargo-id 15; only hulls that accept `emp-mine`: scouts and stealth fighters) | launchers | 0 |
| 78 · 79 · 106 | Tower AC · Tower SC · Caltrop Mine — what the layer drones set down (`drones.yaml`; no cargo-id, so no pilot loads them) | launchers | 0 |
| 80/81/82 · 83 | PW SkyCap 1/2/3 · PW LongTom — the capital ships' exploding guns | weapons | 1 · 2 |
| 84 | EW SkyRip — the Devastator's energy gun (**`can-damage-base`**) | weapons | 2 |
| 85/86 · 87/88/89 · 92/93 | LRM Killer Swarm 1/2 (salvo of 5) · XRM Hunter Killer 1/2/3 · XRM Torpedo 1/2 (salvo of 2) — the capital racks against ships | launchers | see file |
| 90/91 · 94 · 95/96 | XRM Cruise Missile 1/2 · MRM Seismic · SRM Tactical Nuke 1/2 — the capital racks against bases (all **`can-damage-base`**) | launchers | see file |
| 97/98/99 | hvy-counter dispensers 1/2/3 (cargo-id 25; only hulls that accept `hvy-counter` stock them, and they share the one chaff bay with the Counter) | launchers | 0 |
| 46/47 | mine-pack dispensers (cargo-id 8, `mount-family: mine-pack`; share the one mine bay with the prox mines, listed AFTER them) | launchers | 0 |
| 45 · 48 | ripcord-probe 2 · rescue-probe (cargo-id 9) dispensers (`mount-family: probe`, like the EWS line) | launchers | 0 |
| 52/53 | PW EMP Cannon 1/2 — hurts shields, not hulls; explodes (`blast-power`) | weapons | 1 |
| 54 | SRM EMP — bombers and the Hvy Troop Transport | launchers | 4 |
| 55/56/57 · 58/59/60 | quick-load Seeker / Dumbfire 1/2/3 — the Hvy Scout only | launchers | 4 |
| 61/62 | pulse-probe dispensers (cargo-id 10, `mount-family: pulse-probe`) — Interceptor and Hvy Interceptor only | launchers | 0 |
| 34 | ripcord-probe dispenser (cargo-id 7; shares the one probe bay with the EWS line, and must stay listed AFTER it, because the first probe launcher names the default line) | launchers | 0 |

Tier-2/3 ids (18–32) are the appended higher tiers of each line, chained via
`obsoleted-by-techs`/`successor-part-id`; dispenser tiers 2/3 carry no `cargo-id` (spawn resolution
walks the tier chain).

**Mounted mass is the launcher's own `mass`, not the missile's.** An anti-base rack costs 4 to
mount whatever its missiles weigh: those are free of payload. How many it holds goes by the hull
(`magazine-capacity` ÷ the missile's `size`, both raw IGC; `spare-racks` more of them in the hold).

## Mounting a weapon on a hull

A hull hardpoint entry **binds** a weapon-id to a mesh `HP_Weapon_<index>` node:

```yaml
hardpoints:
  - { kind: weapon, index: 0, weapon-id: 2 }   # binds mesh HP_Weapon_0
  - { kind: weapon, index: 1, weapon-id: 2 }   # binds mesh HP_Weapon_1
  - { kind: weapon, index: 2, weapon-id: 5 }   # binds mesh HP_Weapon_2
```

- **Geometry comes from the mesh** — the muzzle position/direction is the GLB `HP_` node, NOT
  authored here. `off-*`/`dir-*` are the deliberate *override* knob only. **For anything about HP_
  node inventory, placement, or geometry overrides, use the `hardpoints` skill.**
- **`index` ordering matters**: keep guns at the low indices and racks after them, because the
  index is the per-barrel spread-seed the server and client both key off — reordering desyncs the
  spread pattern. Add new mounts at the end.
- An unbound mesh `HP_Weapon_*` node that NO yaml entry binds or types becomes **NonMountable** —
  NOT a loadout slot: hidden in the hangar, rejected by the server. To expose it as an empty
  ASSIGNABLE mount, author an entry with `mount:` (and no `weapon-id`).
- **Mount types** (loadout gate): every weapon mount has a type — **gun** (Bolt only), **missile**
  (racks only), **any**, or **non-mountable** (accepts nothing, hidden) — enforced identically by
  the hangar filter and the server's `ResolveLoadout` (`HardpointDef.Takes`). Default derives
  from the bound weapon (gun → gun mount, rack → missile mount); an UNAUTHORED empty mesh mount →
  **non-mountable**. Author `mount: gun|missile|any` on the entry to type it — the only way to
  expose an EMPTY mount (mesh HP_ nodes carry no gun/missile distinction):
  `- { kind: weapon, index: 1, mount: missile }` (no `weapon-id` = empty, assignable in the hangar).
  A `mount:` contradicting the bound weapon, or a `successor-part-id` that would change a
  weapon's category at tier migration, refuses boot.
- **Mount families** (which guns and racks): each gun and rack names one `mount-family`, and a hull lists the
  families its mounts and turret stations take in `accepts`; a hardpoint's own `accepts` replaces that list for
  one mount. No `accepts` = anything of the mount's type. A new weapon line needs a family, and every hull
  that should carry it must list it. A dispenser (chaff/mine/probe launcher) names one too: only hulls whose own
  `accepts` lists it can load its cargo, and without one it would fit every hull. A default weapon its mount doesn't take refuses boot. The values are
  Allegiance's part masks; `--dump hulls` and `--dump parts` in the `igc-format` skill print them.
  ```yaml
  accepts: [standard-gun, mrm-rack, dumbfire-rack]
  hardpoints:
    - { kind: weapon, index: 1, weapon-id: 12, accepts: [autocan] }
  ```

## Damage and armor types

A weapon's damage is its shot's `power` × the damage table (`damage.yaml`): the shot's `damage-type` (on the
projectile, missile or mine) against the target's `defense-type` (hull, shield part, probe; stations use
`defense-type-armor`). 0 = no effect, a pair left out = 1, and a weapon or target that names no type is plain
damage. A new weapon should name a row: the table already has one for every Iron weapon, including those not
imported yet. A `can-damage-base` weapon whose row is 0 against every station refuses boot. Give each tier of a
line the same row. GLOSSARY "Damage Table"; suite `tests/DamageTest`.

Asteroids are a target too: all share `rock-defense-type` (world.yaml `combat:`), and only a weapon whose row has a
number for `asteroid` breaks them. A new row that should leave rocks alone needs `asteroid: 0`, since a number left
out is 1. GLOSSARY "Breakable Rocks".

## Scale

Weapons match Allegiance (`ac_20.igc`): everything that is damage to ships is IGC ×12/35 (0.343), the scale of our armor and
shields: gun, missile and mine `power`, `blast-power`, a mine's `endurance`, the hit points of missiles and probes, and what ER Nanites mend. Our guns fire half as often, so
a shot carries twice as much. Speeds, lifespans, ranges, turn rates, lock numbers and load times are IGC's own. Stations and
asteroids are on other scales, which the `station`, `station-shield` and `asteroid` columns of `damage.yaml` make up for. The
Rail Gun is ours. A mine's `power` isn't damage a second as it stands: ship size and speed come in squared (world.yaml
`mine-*-ref`, GLOSSARY "Minefield").

A missile's guidance: `initial-speed`, `ready-time` (s it coasts), `acceleration` (required: the engine is what steers it),
`turn-rate` (deg/s, of its nose), `lifespan`. One that locks has `max-lock` (0..1, how much of the target's speed a full lock leads),
`lock-time` (× the target's `ecm`, hulls.yaml) and `lock-angle`; one without the three needs no lock. The range
isn't authored: it is how far the missile flies.

## Special ordnance

What a weapon can do beyond a plain hit, and the keys that turn it on (suites `tests/OrdnanceTest`, `MissileTest`,
`MineTest`):

| Mechanic | Keys | File |
|----------|------|------|
| Gun shot that explodes (SkyCap, LongTom, SkyRip) | `blast-power` + `blast-radius`, both or neither; not on a beam or healing gun | projectiles |
| Shot that ignores its ship's speed (SkyRip, the stealth guns) | `ignore-ship-velocity: true` | projectiles |
| Salvo (Killer Swarm 5, Torpedo 2) | `launch-count` on the rack, up to its `amount`; `dispersion` (radians) on the missile | launchers, expendables |
| Missile that can be shot down | `hit-points`, `hit-radius`, `defense-type: probe` (Allegiance: from 1 for the Quickfire to 40 for siege missiles; ×12/35 here) | expendables |
| Minefield that wears out | `endurance`: all the damage it has in it; 0 = never | expendables |
| Gate bomb (Aleph Resonator) | `abilities: [warp-bomb-dual]` (both mouths blow up) or `[warp-bomb-single]` (only the far one) + `fuse-delay` (s), both or neither; GLOSSARY "Aleph Resonator" | expendables |
| Probe that takes in pods (Rescue Probe) | `abilities: [rescue]` | expendables |
| Probe that shoots (tower drones) | `projectile-id`, `burst-time`, `accuracy`, `dispersion`, `ammo` (-1 = endless), `arm-delay`, `abilities: [shoot-ships, shoot-missiles, shoot-stations, shoot-only-target]`; the projectile needs `speed` and `lifespan` | expendables, projectiles |

## Equipment slots (shield / afterburner / cloak)

Unlike guns/racks, these three are NOT hardpoint mounts — every hull gets at most one of each,
picked in the hangar from `equipment.yaml`'s catalog (shields, then afterburners, then cloaks; a
part's `EquipmentId` is its position in that order — append within a section, never reorder).

- **`allowed-parts`** (hulls.yaml, keys `shield`/`afterburner`/`cloak`) is what gives a hull a slot
  at all — an omitted key means the hull has NO such slot (e.g. the Lt Interceptor has no `shield`
  key, so it has no shield, ever). A listed part's whole successor chain
  (`obsoleted-by-techs`/`successor-part-id`) is IMPLICITLY allowed too, so listing just `sm-shield-1`
  is enough to also permit `sm-shield-2`/`-3` once researched:
  ```yaml
  allowed-parts:
    shield: [sm-shield-1]
    afterburner: [booster-1, lt-booster-1, crs-booster]
  ```
- **`preferred-parts`** (a flat list, IGC `preferredPartsTypes` order) picks each slot's STATIC
  default: the first entry the slot allows whose `required-techs` the HULL ITSELF already requires
  (so the default is always buildable the moment the hull is — a research-locked preferred part is
  skipped, never handed out free). A researched tier then migrates that default live at spawn — no
  YAML change needed when a new tier lands.
- **A default GUN or rack may be locked.** One the team hasn't researched (and the hull itself doesn't require) launches
  as an empty mount and fills by itself once it is (`WeaponTier.DefaultLocked`, server and hangar). The Hvy Troop
  Transport's EMP weapons are the stock case.
- **No payload cost, but it weighs.** Equipment never counts against `payload-capacity`; its `mass` does
  add to the ship's flight mass (with guns, missiles and packs), × world.yaml `load-mass-scale`.
- **Energy + ammo pools** are hull fields, not equipment: `max-energy`/`energy-recharge-rate`
  (drawn by energy guns and a cloak) and `max-ammo` (drawn by ammo guns, refilled by ammo packs)
  live in `hulls.yaml` beside `allowed-parts`. A cloak slot needs `max-energy > 0` — boot refuses
  otherwise.
- **Per-shot costs on `weapons.yaml`**: `ammo-per-shot` (u16) and/or `energy-per-shot` (float) per
  gun. Keep Allegiance's drain PER SECOND at our cadence: `cost = IGC cost × fire-interval-ticks ÷
  (30 × IGC dtimeBurst)`, rounded to a whole round for ammo. A shot the ship's pools can't cover
  doesn't fire and doesn't stamp cooldown — CoreValidator/ContentValidator refuse a default loadout
  whose cheapest gun can't afford one shot from a full pool on its hull.
- **REMOVED / tombstoned hull keys** — `shield-capacity`/`-recharge`/`-delay` and
  `ab-accel`/`-on-rate`/`-off-rate`/`-fuel-drain` moved onto the equipment parts (`max-strength`/
  `regen-rate`/`recharge-delay` on a shield; `max-thrust`/`on-rate`/`off-rate`/`fuel-consumption` on
  an afterburner). They survive on `Hull.cs` only as nullable properties CoreValidator REFUSES when
  set (a boot error naming the key), so an old bundle that still authors them fails loudly instead of
  silently flying with no shield/boost. `max-fuel` (the tank) and `ab-fuel-recharge` stay hull
  fields.

## Payload budgeting (boot gate — `CoreValidator`)

Every armed hull must satisfy, or the server **refuses to boot**
(`CoreValidator.cs` `ValidateHulls` payload budget, throw ~L135: "authored default loadout payload … exceeds payload-capacity"):

```
sum(mounted weapon/launcher mass)  +  sum(default-cargo count × expendable mass)   ≤   payload-capacity
```

Stock expendable masses: prox-mine 1, counter 1, hvy-counter 1, ews-probe 2, ripcord-probe 2, fuel-pod 1, mrm-seeker 4,
mrm-quickfire 3, srm-dumbfire 4, srm-anti-base 6 (only the `default-cargo`-dispensed items count here —
magazine ammo rides free inside its launcher). Fuel pods additionally require the hull to model fuel
(`max-fuel > 0`) — authoring them on a fuel-less hull refuses boot. When you add or up-mass a weapon, **either raise `payload-capacity` to keep
the existing default cargo, or trim `default-cargo`**. Keep the inline `# math …` comment in sync —
it's the reviewer's check.

`price` (expendables.yaml, missiles and probes only) is what one costs each time a pilot launches with it, wherever it is
aboard; no stock hull carries a priced one by default. GLOSSARY "Dock Refund"; suite `tests/PayTest`.

`cargo-capacity` (int, 0..255, default 0) is a SEPARATE budget: hold SLOTS for loose salvage the hull
can't equip (a gun with no free mount, foreign-rack rounds, a pack past the payload budget, a fuel pod
with no tank). One slot per part or per consumable stack; hold contents cost no payload, re-drop on
death and are emptied on dock (but for captured parts, GLOSSARY). 0 = no hold — the hull ricochets what it can't use. Stock: scout/
lt-interceptor 2, enh/adv fighter 3, bomber 4, frigate and assault ship 5, cruiser 6, devastator 5. Not validated against the loadout
(nothing in it is equipped). GLOSSARY "Cargo hold (cargo-capacity)".

## Boot-time invariants that bite

- **Capturing** (GLOSSARY "Station Shields, Repair & Capture"): a hull with `abilities: [can-capture]` takes an enemy
  station by docking while its shield is under 10%. Give a weapon a `station-shield` value in `damage.yaml` and
  `can-damage-base` if it is meant to bring those shields down. The Hvy Troop Transport is the hull; its SRM EMP
  (`emp`: 0 against the hull, 0.29 against the shield) is the weapon.
- **Win condition** (`shared/ContentValidator.cs` ~L330-348): at least one hull's *default* loadout must
  mount a `can-damage-base` weapon that hurts a station's hull, else "bases can never be destroyed, matches can never end" and
  boot fails. Today the **SRM Anti-Base line (weapon-ids 5/22/23)**, mounted by the **bomber** (id 5) and **Hvy Bomber** (id 10), and
  the **Rail Gun** (id 33), mounted by the **Devastator**, and the **Tactical Nuke** (id 95), mounted by the **Frigate** and the **Cruiser**, are `can-damage-base` — keep at least one.
- **Shield / afterburner stats live in `equipment.yaml` now** (see *Equipment slots* above) — a
  shield part needs a positive `regen-rate` (else it never comes back) and `recharge-delay >= 0`
  (left out on every stock part: they recharge under fire, as in Allegiance); an afterburner part needs a `max-thrust` that isn't 0
  (negative = a Retro Booster, which pushes backward) and `fuel-consumption > 0`.
- **Afterburner fuel pairing**: a hull with an `afterburner` key in `allowed-parts` MUST author
  `max-fuel > 0` (and vice-versa); `ab-fuel-recharge` must stay BELOW the lowest `fuel-consumption`
  of any allowed booster (never net-refills in flight). `ab-fuel-recharge: 0` = valid "dock-only"
  refuel (the stock value everywhere).
- **Cloak**: a `cloak` key in `allowed-parts` requires `max-energy > 0`; the part itself needs
  `0 < max-cloaking < 1` and positive `on-rate`/`off-rate`.
- **Every hardpoint** needs a mesh node OR authored geometry; a zero-length direction, a duplicate
  `(kind,index)`, or a dangling `weapon-id` all fail boot.
- **`radar-signature` must be positive** on ships and bases.

## Hull flight-stat derivation

YAML → runtime `ShipClassDef` (see `hulls.yaml` header comment): `mass`→mass, `speed`→max-speed,
`thrust`→accel, `max-turn-rates`→rate-*-deg, `armor-hit-points`→max-hull,
`strafe/reverse-thrust-multiplier`→side/back-mult. `class-id`, `drift-*-deg`, `ab-fuel-recharge`,
`max-energy`/`energy-recharge-rate`/`max-ammo`, `allowed-parts`/`preferred-parts`, `scanner-range`, and
`hardpoints` are explicit runtime extensions.

## Launch/dock base restriction (`launch-station-classes`)

`launch-station-classes: [shipyard]` (list of station `class:` keywords from stations.yaml) restricts
which base CLASSES the hull may **launch from and dock at**. Omitted = anywhere (every hull but the
Devastator, Frigate, Assault Ship, Cruiser and Attack Carrier). A restricted hull bounces off other friendly bases like an enemy one, and at an allowed
base enters only through the **largest docking door** (side doors stay small-ship-only). Projected to
`ShipClassDef.LaunchClassMask` (u16 bitmask over `StationClassId`); shared rules live in
`shared/Collision/DockRules.cs`, server gate in `Simulation.TryResolveLaunchSite` (spawn, pre-charge
reject) + `ResolveOwnBaseDock` (dock). An unknown keyword fails YAML enum parse at boot; authoring it
on a hull with no `class-id` is a `CoreValidator` error. Distinct from `required-techs` (team-wide
unlock) — this gates WHERE, not WHETHER.

## Ripcord (`ripcord-multiplier`)

A hull's `ripcord-multiplier` scales its ripcord countdown: `ripcord.base-delay-seconds` (world.yaml, 10 s) × hull ×
target ÷ team attribute. Omitted = 1. Stock values are Allegiance's per-hull seconds ÷ 10: scout and bomber 1.0, enh
fighter 0.9, adv fighter 0.8, devastator and cruiser 2.0. `abilities: [no-ripcord]` forbids the jump (the interceptors, pod,
frigate, assault ship), and authoring both fails boot. Miners and constructors have 3.0 and jump to stations by themselves. GLOSSARY "Ripcord".

`successor-hull-id` replaces a hull with a better model once it is researched: drones launch as it, and the hangar stops listing the old one. GLOSSARY "Replacement Models".

`ripcord-cost` is the energy a jump takes out of a ripcord PROBE, by hull size (scout 25, enh fighter 35, adv fighter 40,
bomber 60, devastator and cruiser 100; omitted = none). The probe holds `ripcord-energy` (100) and regains `ripcord-recharge` (1) a
second (expendables.yaml). A hull that costs more than a full probe can never jump to one. Bases need no energy.
A receiver SHIP pays `ripcord-cost` × `ripcord.ship-energy-per-cost` (world.yaml, 40) from its `max-energy` pool.

## Ship roles (`abilities`)

| Ability | Effect |
|---|---|
| `is-carrier` | friendly ships land in its flight bay while its shield is down; needs a mesh with an open bay along the Z axis (GLOSSARY "Carrier") |
| `can-land-on-carrier` | this hull may land there: every light hull, not capitals, miners, constructors or pods |
| `is-ripcord-target` | every hull that can ripcord can jump to this ship |
| `is-light-ripcord-target` | only hulls with `can-light-ripcord` can jump to it |
| `can-light-ripcord` | scouts, fighters and stealth ships |

A new light hull needs `can-land-on-carrier`, and `can-light-ripcord` if it is a scout, fighter or stealth ship.

## Verify

```sh
dotnet run --project tests/ContentTest      # projection + merged hardpoints + payload + win-condition
dotnet run --project tests/FactionsTest     # raw YAML field parsing
dotnet run --project tests/EquipmentTest    # equipment slots, defaults, tier migration, loadout rows
dotnet run --project tests/AmmoEnergyTest   # ammo/energy pools, per-shot gating, PIG rearm
```

`tests/ContentTest/Program.cs` asserts per-hull merged layouts and payload capacities — **update
those assertions when you change a hull's weapons or capacity** (they pin exact weapon-ids, mount
counts, and `PayloadCapacity` floats). For a live in-client check, use the `verify` skill
(server + autofly capture). If you added a new authored *field* (not just values), follow the
`tech-tree-content` end-to-end checklist and bump the wire protocol — the single
`Wire.ProtocolVersion` constant (`shared/Net/Wire.cs`), which both `Protocol.Version` and
`GameNetClient.ProtocolVersion` alias.
