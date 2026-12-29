---
name: tech-tree-content
description: The tech-tree/content configuration pipeline — how ALL gameplay/balance values (hull stats, weapon stats, payload/cargo, prices, tech gating) are authored in YAML and streamed to clients. Use when adding/tuning any gameplay stat, hull, weapon, cargo/expendable, tech, or development; when touching server/Content/core/*.yaml, shared/Defs.cs, Protocol.BuildDefs, GameNetClient.ApplyDefs, or DefRegistry; or when tempted to hardcode a balance number anywhere.
---

# Tech-tree content pipeline

Every gameplay value in this game is **authored YAML, streamed at runtime**. There is no
compile-time content and no client fallback. If you are about to hardcode a stat, derive one
client-side, or invent a placeholder constant — stop and author it through this pipeline instead.

## The pipeline (source → client)

```
server/Content/core/*.yaml            authored bundle (manifest-driven, kebab-case keys)
  └─ CoreSerializer.Load                  factions/src/Allegiance.Factions/Serialization/CoreSerializer.cs
       └─ CoreValidator.Validate          factions/.../Validation/CoreValidator.cs  (boot gate #1 — throws)
            └─ FactionsContentProjection  server/Content/FactionsContentProjection.cs (Core → runtime defs)
                 └─ ContentValidator      shared/ContentValidator.cs (boot gate #2, on projected defs)
                      └─ ContentSet       server/Content/ContentSet.cs (Ships/Weapons/CargoItems/Bases/World)
                           └─ Protocol.BuildDefs (MsgDefs)   server/Net/Protocol.cs — sent once after Welcome
                                └─ GameNetClient.ApplyDefs   client/scripts/GameNetClient.cs (mirrors writer)
                                     └─ DefRegistry          client/scripts/DefRegistry.cs (client def store)
```

- **Library** (`factions/src/Allegiance.Factions/`): pure content data model (Buildable/Hull/
  Part/Weapon/Expendable/Development/Tech…). Never references game code. Game-runtime-only
  fields (wire ids, hardpoints, tick ballistics, payload) are optional "runtime extension"
  fields on the models — see `Model/RuntimeData.cs` header and the extension banners in
  `Hull.cs` / `Parts/Weapon.cs` / `Expendables/Expendable.cs`.
- **Live bundle**: `server/Content/core/` (manifest `core.manifest.yaml`). Now carries a real
  tech tree — `techs.yaml`, `developments.yaml`, and per-faction gating in
  `factions/iron-coalition.yaml` (all listed in the manifest `catalog:`/`factions:`).
  `factions/sample-data/` is a second worked example (tech.yaml, developments.yaml).
- **Runtime entry with a wire id = streamed def**: `class-id` (hull), `weapon-id` (weapon),
  `base-type-id` (station), `cargo-id` (expendable), `EquipmentDef.EquipmentId` (a shield/
  afterburner/cloak part in `equipment.yaml` — the id IS the part's position in the streamed
  catalog, grouped shields → afterburners → cloaks; append within a section, never reorder).
  Catalog entries without one are tech-tree/catalog-only and never reach the wire.
- **Tech gating today**: `Simulation.ResolveTeamUnlocks` (server/Sim/Simulation.cs) resolves
  buildable hull classes per team from the catalog (`BuildableResolver`).
- **Stat boosts**: a development with `attributes:` (kebab-case `GameAttribute` → multiplier, tiers stack) changes what
  the whole team already has. Leave `tech-only` off: a second tier grants nothing, and CoreValidator refuses a
  `tech-only` development that grants nothing. Finishing it is tracked by itself (`TeamState.CompletedDevs`), so it
  needs no granted tech. Which attributes do something, and where: GLOSSARY "Team
  Attribute Vector". Stock: the ENHANCEMENTS at the end of `developments.yaml`.
- **Station shields, repair, capture**: per station `max-shield`, `shield-regen`, `armor-regen`, `defense-type-shield`, and the
  abilities `capture` (can be captured) and `flag` (a major base: a side with none left is out, and it counts for conquest);
  the rules' own numbers are `world.yaml` `stations:`. GLOSSARY "Station Shields, Repair & Capture".
- **Ripcord receivers**: a station or probe becomes one with `abilities: [ripcord]`; its `ripcord-multiplier` replaces
  the default for its kind in world.yaml's `ripcord:` block. Stock: `teleport-receiver`
  (base-type-id 8, `class: ripcord` = no launching or docking) and `ripcord-probe-1` (cargo-id 7), not the garrisons.
  `dev-ripcord` grants the `ripcord-1` tech that unlocks both. GLOSSARY "Ripcord".
- **Drones** (`drones.yaml`): what the commander buys besides miners and constructors. `pilot:` picks the behavior
  (`carrier`, `layer`…), `hull-id` the ship, which no player can then launch. The list position is the wire index: append
  only. An upgrade is a second entry behind a tech that is in the first one's `obsoleted-by-techs`. GLOSSARY "Drone Catalog".
- **Development `group:`** is a free-text cluster label the Research tab groups nodes by — not
  wire data, purely a client display grouping. Stock values: `SHIPS`, `UPGRADES`, `WEAPONS`,
  `ENHANCEMENTS` (stat boosts), and `EQUIPMENT` (the shield/afterburner/cloak research lines in `developments.yaml`, each `tech-only:
  true` granting one same-named tech that `EquipmentDef.RequiredTechIdx`/`ObsoletedByTechIdx`
  reference — see the `hulls-weapons` skill's *Equipment slots* section for the authoring side).

## Iron rules

1. **No compile-time gameplay values.** The client guards until defs arrive (empty
   lists/false getters from `DefRegistry`) — it never falls back to baked constants or stub
   catalogs. Server-side, the sim resolves stats only from `ContentSet`.
2. **Wire layout changes bump `Wire.ProtocolVersion`** (`shared/Net/Wire.cs`) — the single
   source. `Protocol.Version` (server/Net/Protocol.cs) and `GameNetClient.ProtocolVersion`
   (client/scripts/GameNetClient.cs) are aliases that auto-follow it. Writer (`BuildDefs`) and
   reader (`ApplyDefs`) must mirror field-for-field, in order.
3. **Append-only enums** (`HardpointKind`, `WeaponKind` + their `Runtime*` library mirrors) —
   the wire encodes them as bytes.
4. **Runtime extension fields are omit-when-default** so the library's sample-data and tests
   are unaffected by game-specific additions.
5. **Validate at boot, not at runtime.** Authoring mistakes must refuse server boot with a
   named YAML key (e.g. an armed hull whose default weapons exceed `payload-capacity`), never
   surface as a mid-match KeyNotFound or a soft-locked UI.
6. **Determinism**: two loads of the same bundle must project byte-identical `MsgDefs`
   (tests/ContentTest guards this). Keep projection iteration in Core list order; no
   dictionary-order dependence.

## Checklist: adding a new authored field end-to-end

1. **Model** — add the property to the library model (kebab-case YAML key is automatic via
   `HyphenatedNamingConvention`). Game-runtime-only? Put it in the runtime-extension section.
   A new **property** needs nothing else to be read. A new YAML-bound **class** (a nested block type)
   must also be registered with one `[YamlSerializable(typeof(X))]` line — in
   `Serialization/FactionsYamlContext.cs` for the bundle, in `server/Content/ServerYaml.cs` for
   `world.yaml`/maps — because YAML is read through YamlDotNet's source-generated static context
   (the server publishes as NativeAOT). Forgetting it is build error `YDNG001`. Stick to plain
   settable properties, `List<T>`, arrays and `Dictionary<K,V>`: any other collection type needs a
   read converter (see `Serialization/ModelCollectionConverters.cs`).
2. **Validator** — if bad authoring can break gameplay, add a `CoreValidator` rule (library
   invariants) and/or a `shared/ContentValidator` rule (projected-def invariants).
3. **Shared def** — add the field to the matching record in `shared/Defs.cs`.
4. **Projection** — map it in `server/Content/FactionsContentProjection.cs` (and extend
   `ContentSet` if it's a new def kind).
5. **Wire** — write it in `Protocol.BuildDefs`, read it in `GameNetClient.ApplyDefs`
   (same position!), bump `Wire.ProtocolVersion` (`shared/Net/Wire.cs`) — the aliases follow.
6. **Client store** — extend `DefRegistry.Load` + accessors if it's a new def kind. Sorted
   accessors (`All*` by id) keep UI order stable.
7. **YAML** — author values in `server/Content/core/*.yaml`; add new files to the
   manifest `catalog:`; bump the manifest `version:`.
8. **Tests** — spot-check in `tests/ContentTest` (projection + wire determinism) and
   `tests/FactionsTest` (raw YAML fields); validator cases in
   `factions/tests/Allegiance.Factions.Tests/ValidationTests.cs`.

## Verify

```sh
dotnet test factions/tests/Allegiance.Factions.Tests
dotnet run --project tests/FactionsTest/FactionsTest.csproj -c Release
dotnet run --project tests/ContentTest/ContentTest.csproj -c Release
dotnet build server/SimServer.csproj -c Release && dotnet build client/stellarallegiance.csproj
```

Deploy note: a protocol bump means deployed servers (Railway) and clients must redeploy
together — old clients get the protocol-mismatch toast by design.

## Worked example

The payload/cargo system (2026-07): `payload-capacity` on hulls, `mass` on weapons (reusing
`Part.Mass`), expendables with `cargo-id`/`mass`/`glyph` → `CargoItemDef` streamed to the
hangar's cargo hold. Before this, the client derived payload from mass/damage heuristics —
that placeholder shipped fighter/bomber defaults overburdened, which is exactly why rule #1
exists.
