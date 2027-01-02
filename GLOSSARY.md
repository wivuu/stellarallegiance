# Glossary — Stellar Allegiance

Reference guide for common terminology across the Stellar Allegiance codebase. Organized by domain with key file locations for modification and extension.

**When to update:** Add new entries when introducing new gameplay systems, content mechanics, or architectural patterns. Cross-reference CLAUDE.md memories and related terms for consistency.

---

## Simulation & Physics

### World Layout Seed
Single `ulong` from which the whole static arena — base positions, asteroid fields/belts, aleph pair, dust clouds — is deterministically placed (`new World(seed, …)`). By DEFAULT it is rolled fresh (cryptographically random) per match, so each match reshuffles the layout even on the same map and players must re-scout. Pin it with `SIM_SEED` / `--seed N` (flag wins over env) to rebuild an EXACT arena for tests/benchmarks/bug repro. Server-side only — clients never re-derive from the seed; every static is streamed per-entity via Welcome/MsgReveal.
- **Frequency:** Domain-specific
- **Key Files:**
  - `server/Program.cs` — seed sourcing (random default, `SIM_SEED`/`--seed` pin), per-match reroll in `BuildWorldForMap`
  - `server/Sim/World.cs` — `Seed`; `DetRng` streams for bases (`seed ^ 0xB453…`), asteroids/alephs (`DetRng(seed)`), dust (own RNG)
  - `tests/FogTest/Program.cs` — same-seed identical / different-seed differ layout assertions
- **Related:** [[Minefield]], [[Per-Sector Environment (God Rays / Nebula / Dust Clouds)]]
- **Notes:** Each rolled match seed is logged (`match world: … seed=…`) so any live layout is reproducible with `--seed`. Asteroids + alephs share `DetRng(seed)` (reroll together by design); dust runs on its own RNG so it never perturbs rock/aleph placement. Rock placement enforces minimum spawn spacing (`seeding.rock-min-gap` rock↔rock, `seeding.base-clearance` rock↔base; surface-to-surface, 0 disables) by deterministic rejection sampling — a rock that can't fit after a fixed attempt count is dropped, and ore classes are assigned afterwards from the survivors so guaranteed He3/special counts are unaffected. Aleph gate mouths in the SAME sector are likewise spaced (`seeding.aleph-min-gap`, centre-to-centre, 0 disables) so two gates never overlap by chance — but a gate is REQUIRED for connectivity and is never dropped: if no roll clears the gap the best-separated one is kept. They also stay `seeding.aleph-rock-clearance` from every rock's surface, by the same rolls.

### Flight Model
Core deterministic physics system shared between server and client for ship movement, thrust, and rotation.
- **Frequency:** Very common
- **Key Files:** 
  - `shared/FlightModel.cs` — deterministic physics (shared across server/client); also the canonical `Vec3.Dot/Normalize/NormalizeOrZero/NormalizeOr` and `MathUtil.Clamp1` helpers (single copies since 2026-09-09 — never re-add private duplicates, they must stay bit-identical)
  - `client/scripts/PredictionController.cs` — client-side input prediction and reconciliation
  - `server/Sim/Simulation.cs` — authoritative server simulation loop (30 Hz tick); partial family: `.Firing.cs` (TryFire/ResolveDueShots/base damage), `.Missiles.cs`, `.Collisions.cs`, `.Warp.cs`, `.Vision.cs`, `.Pig.cs`, `.Constructors.cs`, `.Mining.cs`, `.Orders.cs`, `.Research.cs`, `.Scoring.cs`, `.Mines.cs`, `.Chaff.cs`, `.Probes.cs`, `.Avoidance.cs`, `.Ripcord.cs`
  - `client/scripts/GameNetClient.cs` — connection lifecycle, Send API, socket I/O; frame application lives in `client/scripts/net/FrameApplier.cs` (per-message handlers + streamed state) and `client/scripts/net/DefsApplier.cs` (MsgDefs → DefRegistry mirror)
- **Related:** [[SimTick]], [[Held-Input Replay]]
- **Notes:** Server is single source of truth; client predicts and reconciles against server snapshots

### Flight Mass
What a ship weighs in flight: its hull plus the guns, remaining missiles, equipment and packs it carries,
mounted or in the [[Cargo hold (cargo-capacity)]].
More weight means slower acceleration and turning, never a lower top speed (drag follows the same mass).
Firing or dropping something makes the ship lighter from the next tick; moving a part into the hold does not.
- **Key Files:**
  - `server/Sim/Simulation.Salvage.cs` — `FlightMass`; `Simulation.cs` — recomputed at the end of Pass A
  - `server/Content/core/world.yaml` — `mechanics.load-mass-scale` (0 = every ship flies at its bare hull mass)
  - `shared/Net/Records.cs` — `ShipRecord.Mass`, a half; the server rounds to the same half before integrating
  - `client/scripts/PredictionController.cs` — a changed mass replays the unacknowledged ticks
- **Related:** [[Flight Model]], [[Payload]], [[Equipment (per-ship slots)]]
- **Notes:** An afterburner's `max-thrust` is a FORCE, so a booster pushes a light hull harder. Steering code
  brakes with `AccelNow(ship)`, not `Stats.Accel`.

### Held Throttle / Vector Lock
Allegiance's engine controls, beside Tab/S (full / reverse while held). The held throttle keeps a set share of
top speed (10% notches, presets, match target speed) and stands at full at launch; vector lock coasts, keeping the ship's velocity while it
turns. Side-on above about half speed the engine can't cancel all the drag, so the speed bleeds down to that.
- **Key Files:**
  - `client/scripts/ShipController.Throttle.cs` — both latches, match speed, stick shaping, rumble, `--throttle-test`
  - `shared/FlightModel.cs` — `ShipInputState.VectorLock` (`InputFlags` bit 128); the throttle is plain `Thrust`
  - `client/scripts/KeyLayouts.cs` — what each [[Key Layout]] binds
  - `server/Sim/Simulation.cs` — `ApAwaitNeutral`: a throttle held while engaging autopilot is not an override
- **Related:** [[Flight Model]], [[Autopilot / AutoSteer]], [[Ripcord]]

### SimTick
Server's authoritative 30 Hz simulation loop that drives all gameplay state updates.
- **Frequency:** Very common
- **Key Files:**
  - `server/Sim/Simulation.cs` — main loop tick handler
  - `server/Sim/Simulation.Pig.cs` — pig brain decision integration
  - `shared/Net/Records.cs` (`ShipRecord`, 57 B) + `server/Net/Frames.cs` (`ShipRecordOf`) — the quantized snapshot record and its fill; `server/Net/Protocol.cs` is the byte facade the hub calls
- **Related:** [[Flight Model]], [[PigBrain]]
- **Notes:** Never blocks on network I/O; runs deterministically regardless of client connections, except on an empty server at its idle lobby, where it sleeps (see [[Dormant Sim Loop]])

### Held-Input Replay
Client technique for smoothing input predictions: store held inputs, replay against server state deltas, avoid jitter when server corrects position.
- **Frequency:** Common
- **Key Files:**
  - `client/scripts/PredictionController.cs` — input history buffer and replay logic
  - `shared/FlightModel.cs` — deterministic replay against consistent physics
- **Related:** [[Flight Model]], [[Client Prediction]]
- **Notes:** Prevents popcorn/jitter when client overshoots and server corrects

### AOI (Area of Interest)
Distance-based visibility culling: server only streams entities within fixed distance tiers from each client.
- **Frequency:** Common
- **Key Files:**
  - `server/Sim/World.cs` — entity spatial indexing
  - `server/Net/ClientHub.cs` — per-client entity interest filtering
  - `shared/Defs.cs` — AOI radius constants (SIM_*_RADIUS tuning)
- **Related:** [[Snapshot]], [[Spatial Grid]]
- **Notes:** Fixed nearest-60 replaced by distance tiers + environment knobs (SIM_NEAR_RADIUS, SIM_FAR_RADIUS, SIM_FAR_EVERY)

### Reliable / Lossy Outbound Tiers
Two-tier write discipline on the per-client outbound frame queue (bounded, `FullMode.Wait`). RELIABLE (`SendReliable`) is for one-shot frames with no repair path — Welcome, Defs, YouAre, ShipGone, chat, lobby roster, gone-events, rock deltas; a full queue parks them in the client's `PendingControl`, flushed FIFO next tick (delayed, never lost). LOSSY (`SendLossy`) is for self-healing streams — snapshots, change+keepalive frames, FX; a full queue just drops the write.
- **Frequency:** Every outbound frame
- **Key Files:**
  - `server/Net/OutboundChannel.cs` — `OutboundChannel` (one per client: `SendReliable` / `FlushReliable` / `SendLossy` / `TryWrite`, `QueueDepth`), `OutFrame`, `OutboundStats` (drop/park counters)
  - `server/Net/ClientHub.cs` — holds one `OutboundChannel` per `Client` and picks the tier at every send site
- **Related:** [[Snapshot]], [[AOI (Area of Interest)]]
- **Notes:** NEVER use `DropOldest` or raw `TryWrite` for control frames — evicting a one-shot YouAre/ShipGone deadlocks the relaunch flow (client retries MsgSpawn forever; server drops each as "already flying"). Queue pressure is logged throttled (`OutboundQueuePressure`). The client additionally self-heals its local-ship binding from the lobby roster (`GameNetClient.ApplyLobbyState` adopt/ghost heal).

### Step Events (`Simulation.Events`)
The sim→hub seam for one step: `server/Sim/StepEvents.cs` holds every one-shot event that becomes a frame (deaths, missile/mine/probe/salvage gone, chaff pops, lost contacts, reclaims, new bases), every change flag that gates a low-rate stream (`MinefieldsChanged`, `ProbesChanged`, `BasesChanged`, `TeamStateChanged`, `LoadoutsChanged`, `StatsChanged`, `ResearchChanged`, `ConstructorChanged`, `SalvageChangedSectors`) and the team/pilot system-chat notices. The sim writes `Events.X` during `Step()`, `ClientHub.AfterStep()` reads `_sim.Events.X` on the same thread afterwards, and `Events.Clear()` resets it at the top of the next `Step()`. (The two rock sets stay on `World`.)
- **Frequency:** Every tick
- **Key Files:**
  - `server/Sim/StepEvents.cs` — the object + `Clear()`; `server/Sim/Simulation.cs` — `Events` field, the clear at the top of `Step()`
  - `server/Net/ClientHub.cs` / `ClientHub.Streams.cs` — the consumers (`PrepareBroadcastFrames`, `DrainStepNotices`, the streams' `Due` gates)
  - `tests/TestKit` — `FakeHubTransport` + `HubFrames` for suites that drive the real hub
- **Related:** [[Low-Rate Streams (`LowRateStream`)]], [[Reliable / Lossy Outbound Tiers]]
- **Notes:** A new event kind = one field here + its producer + its consumer. Tuple element names are read by name downstream (`g.reason`, `g.byShipId`) — keep them.

### Low-Rate Streams (`LowRateStream`)
The hub's cadence-driven frames — bases, team state, loadouts, research, miner targets, constructor builds/roster, fog-off base reveal, rock despawn, fog contacts, probes, minefields, salvage — are each ONE declaration in `server/Net/ClientHub.Streams.cs`: a **scope** (`Global` / `PerTeam` / `AnchorSector`), a **tier** (`Reliable` / `Lossy` / `Cursor` = TryWrite-gated, per-client `LastAnchor` slot advanced only on a successful enqueue), a cadence gate (`Due`: the sim's `*ChangedThisStep` flag or the coarse keepalive) and a `Build`. `ClientHub.SendStreams` builds at most once per scope key per tick and sends on the tier; the per-client pass runs the EARLY streams, then the fog reveal slice, then the one-shot gone-events, then the LATE set streams (probes/minefields/salvage) — that order is load-bearing (a reliable gone-event is the FX authority and must precede the set frame that prunes the same id). Client side, `client/scripts/net/SetReconciler.cs` is the reconcile-by-omission bookkeeping the set streams share.
- **Frequency:** Every tick (each stream fires on its own cadence)
- **Key Files:**
  - `server/Net/ClientHub.Streams.cs` — `LowRateStream`, the stream classes, `SendStreams`, the ordered `_earlyStreams` / `_lateStreams` registration
  - `server/Net/ClientHub.cs` — `TickEvents` (the one-shot events), `PrepareBroadcastFrames`, `SendPerClientFrames` (the phase order)
  - `client/scripts/net/SetReconciler.cs` + `FrameApplier.cs` — probes / minefields / salvage appliers
- **Related:** [[Reliable / Lossy Outbound Tiers]], [[Wire Frames (source-generated codecs)]], [[AOI (Area of Interest)]]
- **Notes:** A new streamed table = one class + one registration entry. Not streams (bespoke on purpose): the ship snapshot (AOI hot path), missiles (per-client AOI), the fog reveal slice (per-client cursor), rock-update deltas (chunked, on-change only), and the gone/death one-shots.

### Wire Frames (source-generated codecs)
Every frame and record on the wire is a partial C# type in `shared/Net/` (`Messages.cs`, `Records.cs`, plus the content-def classes in `shared/Defs.cs`) whose public fields, in declaration order, ARE the byte layout. The `tools/wire-gen` Roslyn source generator (an analyzer reference on `Shared.csproj`) emits `Measure` / `Write` / `Read` / `TryParse` and a compile-time `Size` for every `[WireMessage(id)]` / `[WireRecord]` type, so the server, the Godot client, the test suites and simbot compile ONE layout instead of hand-mirroring four. Field types pick the encoding; `[Wire(WireEnc.Pos|Half|Quat|Angle|U8|U16|U32|StrU8|Str7Bit)]`, `[WireCount]`, `[WireOptional]` and `[WireIgnore]` cover quantized, narrowed, optional-tail and count-prefixed fields.
- **Frequency:** Every frame
- **Key Files:**
  - `shared/Net/WireAttributes.cs` — the attribute vocabulary + encoding table; `shared/Net/WireIO.cs` — `WireWriter` / `WireReader` span cursors (the reader never throws: hostile input fails `TryParse`)
  - `shared/Net/Messages.cs` / `Records.cs` — every message (both directions) and embedded record; `shared/Net/ShipFlags` / `InputFlags`
  - `server/Net/Frames.cs` — the server fill layer (sim/world/content → frame structs)
  - `tools/wire-gen/WireGenerator.cs` — the generator; generated partials land under `shared/obj/.../generated/` for inspection
  - `tests/WireTest` — legacy-writer equivalence, client-layout equivalence, round-trips, hostile input, pinned goldens (`--print-goldens` re-pins after an intended layout change)
- **Related:** [[Snapshot]], [[Reliable / Lossy Outbound Tiers]], [[YAML Content Pipeline]]
- **Notes:** Decision + alternatives in `docs/adr/0003-wire-format-source-generator.md`. A layout change = edit the field list, bump `Wire.ProtocolVersion` (once per release: not if it is already above the last release's), re-pin the goldens. Generated bodies are straight-line little-endian span writes (no reflection/boxing/delegates) — zero runtime cost over the hand writers they replace. Optional trailing fields read as EMPTY ("" / empty collection) when absent.

### Compound Base Hull (COL_ parts)
Per-part convex collision for a station: `COL_`-prefixed mesh nodes baked into the base GLB (e.g. `ic_garrison.glb`, `ic_outpost.glb`) each become one sub-hull, replacing the single QuickHull shrink-wrap so ships bounce off the real superstructure and cannot fly into the hollow interior. Parts are GENERATED from the visual mesh volume (voxel solid-fill → marching cubes → CoACD convex decomposition) by `tools/collision-hull/bake.py --kind base --glb <glb>` — never hand-placed.
- **Frequency:** Domain-specific
- **Key Files:**
  - `tools/collision-hull/` — args-driven bake tool for any mesh GLB (per-kind presets, hull-containment / dock-approach / reachability / surface-backing validations; no dock carve — bases bake fully solid)
  - `shared/Collision/GlbReader.cs` (`CollisionParts`), `SimModel.cs` (`Hulls`), `Collide.cs` (`SphereVsBody` deepest-contact)
  - `server/Sim/World.cs` — `BaseSubHulls`; `server/Assets/SelfTest.cs` + `tests/CollisionTest` — deploy-guard assertions
- **Related:** [[Hull]], [[Dock Refund]]
- **Notes:** Merged-hull metrics stay bit-exact (LongestAxis 32.243610 / BoundingRadius 16.543488 / 172 planes) because every part is clamped strictly inside the visual convex hull. Deterministic bake (same GLB + same resolved args = same SHA). Runtime consumes compound hulls only for bases today. See the `base-collision` and `collision-hull-generator` skills.

### Autopilot / AutoSteer
Server-side hands-off navigation for player ships (protocol v30), reusing the PIG steering. The player picks a target — Tab cycles ships → bases → asteroids in view, or the F3 map left-click selects an entity / drops a grid-plane **waypoint** — and presses **T** (`engage_autopilot`) to fly there. `AutoSteer` is a shared, pure static extraction of the PIG steer/attack bodies (float-identical, so it's determinism-guarded by the PIG suites); the server synthesizes input at the `InputFor()` seam exactly like a PIG. Arrival rules: brake-to-standoff on waypoints/rocks/enemy bases, keep-station (never auto-fires) on enemy ships, fly-to-door auto-dock on a friendly base, gate by gate across sectors along links the team knows ([[Known Links / Team Routes]]); with no known route it disengages and tells the pilot. Disengage on arrival/dock/death/target-loss or any real manual stick input (cruise-control handback). The client runs **follow-authority prediction** while engaged: it suspends own-ship `Step()` and eases the render onto authoritative snapshots via the reconcile spring (chase cam stays smooth, `ReconcileCount` doesn't climb), and keeps sampling+sending real sticks so the server can detect override.
- **Frequency:** Domain-specific
- **Key Files:**
  - `shared/AutoSteer.cs` — pure `SteerToPoint` / `AttackPoint` (verbatim PIG steering; avoidance injected as a delegate so `shared/` never depends on server `World`)
  - `server/Sim/Simulation.cs` — `ShipSim.ApEngaged/ApKind/ApTargetId/ApWaypoint*`, `EnqueueSetAutopilot`, `InputFor` autopilot branch + `AutopilotStep` + `ManualOverride`; `server/Sim/Simulation.Pig.cs` — thin PIG wrappers over AutoSteer
  - `server/Net/Protocol.cs` — `MsgSetAutopilot=11` (client→server engage/disengage), `ShipFlagAutopilot=16` (echo bit in the ship-record flags byte)
  - `client/scripts/PredictionController.cs` — `SetAutopilot(bool)` follow-authority mode; `client/scripts/ShipController.cs` — T toggle / `EngageAutopilot` / manual-override handback / `ApEngagedLocal`; `client/scripts/SectorOverview.cs` — F3 pick + waypoint; `client/scripts/TargetMarkers.cs` — extended Tab, waypoint diamond, AUTOPILOT banner + disengage toast
  - `tests/AutopilotTest` — approach / standoff / stop+disengage / aleph / avoidance / manual-override / friendly-dock / target-loss
  - `server/Content/core/world.yaml` — every maneuver knob is authored under `ai:` (`brake-margin`, `arrival-band-mult`, `dock-*`); `WorldLoader.ValidateAi` refuses boot on `dock-capture <= brake-margin`, `dock-outer-standoff <= dock-standoff`, an out-of-(0,1] throttle/facing-dot, or a non-positive roll-tol
- **Related:** [[Flight Model]], [[PigBrain]], [[Client Prediction]], [[SimTick]]
- **Notes:** Follow-authority (not client-replicated steering) because bit-identical target/fog/rock state client-side is impossible; input latency is irrelevant hands-off, only smoothness matters. The engaged flag broadcasts to all viewers (shared record scratch — accepted v1 leak). *Deferred: enemy-ghost tracking through fog; reuse for constructors.*

### Ripcord
The jump (**Ctrl+R**, in the Stellar layout **R**, or right-click a sector on the minimap). The pilot names a sector, or "nearest" (fewest
gates away), and the SERVER picks the receiver there: a base or a deployed probe whose def carries a ripcord
multiplier, or a friendly receiver ship. The fastest target wins, so bases beat probes. A receiver in the ship's own sector nearer than
`min-distance` is never offered. Countdown = `base-delay-seconds` × the hull's `ripcord-multiplier` × the target's
(1 for a base, probe or ship unless it authors its own) ÷ the team's `RipcordTime` attribute (a speed: 1.15 = 15% faster).
- **During it** the server flies the ship (it brakes and slowly turns) and its cloak drops. Any flight control, a
  trigger, autopilot or a gate transit cancels. Damage, countermeasures and turret gunners don't.
- **Warm-up:** a ripcord probe takes nobody for its first `ripcord-time` seconds (30; the second tier 15), half of the
  minute it lasts, so its side has to hold it (`WeaponDef.ProbeArmTicks`).
- **Probe energy:** a ripcord probe holds `ripcord-energy` (100). Each arriving ship takes its hull's `ripcord-cost`, more
  for bigger ships (scout 25 … devastator 100), and it refills by `ripcord-recharge` a second. A probe without enough is
  passed over, or refused with the wait. A running countdown reserves its share, so a later ship can't take it. Bases need none.
  `ProbeRecord.RipcordCharge` streams the percentage shown under the probe's marker (0 while it warms up);
  `ProbeView` dims the lens of `ripcord-probe.glb` (its `Charge` material) with it.
- **Ships as receivers:** a hull with `is-ripcord-target` (the Assault Ship) takes every ship that can ripcord; one with
  `is-light-ripcord-target` (the [[Carrier]]s) only hulls with `can-light-ripcord`: scouts, fighters and stealth ships
  (`CanRipcordTo` in `shared/Defs.cs`). The receiver pays `ripcord-cost` × `ship-energy-per-cost` (40) out of its energy
  pool; one that can't is passed over or refused with the wait, as a probe is. The ship arrives beside it. Player ships and
  combat drones only: miners, constructors and carrier drones jump to bases alone.
- **Receiver lost:** another in the same sector takes over and the countdown can only get longer; with none, it cancels.
- **Probe trade-off:** a ripcord probe is loud (`signature` 5, more than any ship or station) and lives only 2 minutes.
- **Radar spike:** an arriving ship's radar signature is `arrival-signature-mult` (8) times as loud for one vision sweep
  (0.5 s), then normal at once. See [[Radar Signature (dynamic pipeline)]].
- **Arrival:** out of a base's `HP_DockingExit` at launch speed, or at rest `arrival-standoff` from a probe. The point is
  chosen clear of ships, rocks, bases, gates and probes. Missiles chasing the ship lose their lock.
- **Drones** jump on a commander's order into another sector, when that beats the flight (`TryDroneRipcord`).
- **Miners and constructors** jump by themselves when a leg changes sector (`Simulation.UtilityRipcord.cs`), after
  Allegiance's `bShouldUseRipcord`: only to a station, the one fewest gates from where they are going, if that is nearer
  to it than they are. The countdown is 30 s (`ripcord-multiplier: 3.0`) and isn't weighed against the flight.
- **Who can't:** hulls with the `no-ripcord` ability (the three Interceptors, Frigate, Assault Ship, escape pod).
- **Receivers:** the **Teleport Receiver** station (base type 8, class `ripcord`, no launching or docking:
  `DockRules.ClassAllowed`) and the Ripcord Probe (cargo 7), both unlocked by `dev-ripcord`. Any station becomes one
  with `ripcord` in its `abilities` (`stations.yaml`); the garrisons don't have it.
- **Frequency:** Domain-specific
- **Key Files:**
  - `server/Sim/Simulation.Ripcord.cs` — request, target pick (`RipcordReceiver`: Base, Probe, Ship), countdown, arrival; `server/Content/core/world.yaml` `ripcord:` — tuning
  - `shared/Defs.cs` — the countdown formula and `RipcordMult`/`ProbeRipcordMult`; `shared/Net/Messages.cs` — `RipcordMessage` (client → server), `RipcordFxMessage` (fog-gated: a viewer is told only of the end it can see); `ShipRecord.RipcordLeft` — countdown in 0.2 s steps
  - `client/scripts/ShipController.cs` — R, cancel, `CanRipcordTo`; `client/scripts/TargetMarkers.cs` — the HUD countdown
  - `client/scripts/RipcordFx.cs` — charge sparks, the collapse into a point, the arrival; `client/scripts/ui/JumpWarp.cs` — the screen bend (setting JUMP DISTORTION); preview with `FxShowcase --fx=ripcord --fx-view=leave|arrive|probe|chase|pilot`
  - `tests/RipcordTest`; live: `--ripcord-test` (cancel, jump within a sector, jump home; needs content whose garrison has the `ripcord` ability) and `--receiver-test` (`ShipController.ReceiverTest.cs`: research, build a receiver, jump to it, jump to a probe; about 6 minutes)
- **Related:** [[Autopilot / AutoSteer]], [[Recon Probe]], [[Constructor (AI base-builder drone) & per-type Bases]], [[Cloak]], [[World Tuning Blocks]]
- **Notes:** Protocol 48. Inputs are stamped a few ticks ahead, so a request waits up to 1/3 s for neutral controls before it is refused. No `_rng` draw anywhere in it.

### Rock Class / Ore (Mining)
Stage-4 resource layer over the seeded asteroids. Every rock gets a `RockClass` (Carbonaceous / Silicon / Uranium / Helium3, append-only in `shared/Defs.cs`) chosen by a **per-sector deterministic selection pass** — per-rock derived hashes (`Mix(seed, rock.Id)`), never extra draws on the shared world `DetRng` stream, so pinned-seed layouts stay byte-identical (guard-tested golden). Only **Helium-3** is harvestable: the map holds `mining.ore-per-team` for every team it seats, shared out over its He3 rocks by size (radius-cubed volume factor × world/map richness knobs), and a rock **shrinks volume-proportionally** as it's mined down to a floor fraction and slowly grows back (`World.RegrowOre`, `mining.ore-regrowth-per-minute`), through the single seam `World.SetOreRemaining` (recomputes `CurrentRadius`, re-scales the collision body, flags the change). Live shrink streams as `MsgRockUpdate` (on-change only; fog on → per-team, discovered rocks only); Welcome/Reveal rock statics carry class + current radius + ore % so late joiners are never stale. **A rock's mesh/texture now reflects its class**: after the class pass, `World.AssignVariants` overwrites each rock's cosmetic `Variant` with one from that class's pool (`AsteroidShapes.VariantForClass`, keyed on the same per-rock `OreMix` hash — never the shared RNG, so positions stay byte-stable), and the rare **special** rocks (Carbonaceous/Silicon/Uranium — not He3) are landmark-**oversized** by `SpecialRockRadiusMult` (stock 1.6×). Each of the 5 classes owns a pool of `tools/asteroid-gen` variants sharing that class's PBR "kind" (He3 = pale-cyan crystal, Regolith = dull grey-brown dust, Uranium = green-steel, Silicon = tan, Carbonaceous = charcoal). The client stays dumb (loads the streamed variant name); the server's collision hull keys off the same class-derived `Variant`, so hull and visual match.
- **Frequency:** Domain-specific
- **Key Files:**
  - `server/Sim/World.cs` — `RockOre` (OreState dict), `RockClassOf`, `RockCurrentRadius`, `SetOreRemaining`, class/capacity seeding, `AssignVariants` (class→mesh); `shared/Defs.cs` — `RockClass`, `WorldSeedingTuning` rock-class knobs (`He3PerSector`/`He3PerHomeSector`/`SpecialPerSector`/`HomeSpecialChance`/`SpecialRockRadiusMult`; per-sector `He3Count`/`SpecialCount` overrides on `SectorConfig`), `WorldMiningTuning` (harvest/economy + ore capacity)
  - `shared/AsteroidShapes.cs` — `Variants[]` (wire-indexed mesh names) + `ClassPools`/`VariantForClass`/`PoolFor` (RockClass → mesh pool); `asteroids/` (`RockRecipe.cs` per-class kinds; run by `tools/asteroid-gen.cs`) → `client/assets/asteroids/*.rock.json` (settings) + `*.glb`
  - `server/Content/core/world.yaml` — rock-class knobs under `seeding:` (incl. `home-special-chance`, stock 0 = no special rock in a garrison sector), harvest/economy under `mining:` (both server-only, not streamed) + `schemas/world.schema.json` / `schemas/map.schema.json` mirrors
  - `server/Net/Protocol.cs` — `WriteRockStatic` (class/radius/orePct), `MsgRockUpdate = 22`, `BuildRockUpdates(For)`
  - `client/scripts/WorldRenderer.cs` — `NetUpdateRock` mesh re-scale + collision update; `client/scripts/TargetMarkers.cs` — class name + `DEPLETED` bracket
  - `tests/MiningTest` — class/capacity determinism, pinned-seed layout golden, shrink arithmetic, wire round-trip
- **Related:** [[World Layout Seed]], [[Fog of War (Team Vision)]], [[Miner (AI ore drone)]]
- **Notes:** Non-He3 classes are cosmetic v1 (future refinery/shipyard hooks). Vision occlusion + PIG avoidance stay at spawn radius (conservative, deferred). Grid membership stays spawn-size — a rock never outgrows it.

### Miner (AI ore drone)
A team-owned, unarmed AI ship (`ShipSim.IsMiner`, `ShipFlagMiner = 32`, hull class-id 4 with `ore-capacity`) that harvests He3 rocks and offloads ore at friendly bases for team credits — alongside, not replacing, the flat paycheck. Each team seeds **one free miner slot** per match; more are bought under **Construction** (see [[Investments]]; `MsgBuyMiner=16`, commander-gated, same `TryReserveSpawn` charge seam as player hulls) up to `mining.max-miners-per-team`. `MinerSlot` is a separate pool from `PigSlot`: purchased lifecycle, no wave respawn, no pod — a killed miner's slot is gone until repurchased. Brain at the PIG 5 Hz cadence (`MinerBrainStep`): picks **team-discovered** He3 rocks in **authorized sectors** (`TeamState.AuthorizedMiningSectors`, seeded to the garrison, extended by a commander's `MsgOrder=12` sector task from F3; transit is free, only *selection* is gated), preferring its previous rock, avoiding friendly claims unless miners outnumber rocks, else nearest by gate hops, and skipping any that holds less than a quarter load (`WorthATrip`). Steering at 30 Hz (`MinerExecute` via the `InputFor` seam) reuses `AutoSteer` + the 3-phase `DockApproach`; cross-sector legs route `RoutesFor(team).NextGateTo`. The dock-trigger collision pass routes miners to `OffloadMiner` (credits + `GoneClean` despawn + delayed relaunch) — never `DockShip` (which refunds `PaidCost` and rebinds a client). `MinersEnabled` mirrors `PigsEnabled` as the test kill-switch; results/errors reach the team as `MinerNoticesThisStep` system chat. Miners collide like any ship (the ship-ship pass runs between ALL ships, friend or foe): any physical bump — ship, asteroid, or base, damaging or not — stamps `ShipSim.LastCollisionTick` and the `DisruptCollidedMiners` sweep knocks a Harvesting miner back to ToRock (beam reset, cargo + claim kept). A miner whose hull drops below `mining.retreat-health-frac` (stock 0.8) of max abandons the field (`GoHome`), offloads whatever it carries, and relaunches at full health.
- **Frequency:** Domain-specific
- **Key Files:**
  - `server/Sim/Simulation.Mining.cs` — `HarvestStep`, `MinerSlot`/`MinerState`, brain + steering + offload + buy/order/status queues
  - `server/Sim/Simulation.cs` — `SeedMinerSlots` (StartMatch), `MinerBrainStep`/`MinerExecute`/`OffloadMiner`/`KillMiner` hook sites, `DrainMinerQueues`
  - `server/Net/ClientHub.cs` — `MsgBuyMiner`/`MsgOrder` handling (commander-gated; miners are bought as [[Investments]] and sector/rock-tasked via F3, not chat commands), `SystemToTeam` notice relay; `client/scripts/Chat.cs` — command relay + `/help`
  - `server/Content/core/hulls.yaml` — `miner` (class-id 4, unarmed, `ore-capacity`) and its better models, see [[Replacement Models]]; `client/assets/ships/ic_miner.glb`
  - `tests/MiningTest` — full loop, claim rules, cross-sector return, authorization/discovery gating
- **Related:** [[Rock Class / Ore (Mining)]], [[PigBrain]], [[Autopilot / AutoSteer]], [[Dock Refund]]
- **Notes:** Enemy PIGs auto-hunt miners via the normal chase path (intended). Any teammate can buy/order v1 (Stage-2 bootstrap authority; commander tightens later). Miners scout as they fly (hull vision values) — a miner's own vision reveals new rocks.

### Replacement Models
A hull's `successor-hull-id` (`ShipClassDef.SuccessorClassId`) names the model that takes its place once the team can build
it: Miner → Enh → Adv, Constructor → Enh → Adv, and for pilots Scout → Adv → Hvy, Lt Interceptor → Interceptor → Hvy,
Enh Fighter → Adv, Stealth Fighter → Adv Stl, Bomber → Hvy. `Simulation.BestHullOf` walks the chain to the furthest one the team can
build. New drones launch as that model at the first model's price; a miner in flight changes when it docks to offload; a
constructor never docks, so it keeps its hull. The hangar lists only the best model of each hull (`DefRegistry.Offered`);
that is display only, the server still launches an older one it is asked for.
- **Key Files:** `server/Sim/Simulation.Successors.cs`; `DefRegistry.BestHullOf` (Build tab, hangar); `CoreValidator.CheckSuccessors` (same job, no loop)
- **Related:** [[Miner (AI ore drone)]], [[Constructor (AI base-builder drone) & per-type Bases]], [[Tech Paths / Research]]

### Constructor (AI base-builder drone) & per-type Bases
Proto v37 base building. A **constructor** is a team-owned AI drone (`ShipKind.Constructor`,
`ShipFlagConstructor=128`, hull `is-builder` → `ShipClassDef.IsConstructor`) modeled on the miner: a
commander buys one from the docked **Build tab** bound to a station TYPE (`MsgBuildConstructor=14`,
charges the station price), it launches from a **garrison** (from another station with a bay once the side has none), and — F3-ordered
to a compatible asteroid (reuses the miner order plumbing; stock outpost → **Regolith**) — it navigates,
then runs the v38 build sequence: **Aligning** (nose-locked at the standoff shell for the station's
`align-time-seconds`), **Approaching** (creeps at `approach-speed` until the hull TOUCHES the rock),
**Sinking** (creeps at `sink-speed` until embedded `sink-depth-frac` below the surface — DISTANCE-gated,
not timed; the **build sphere** emerges from the rock center here, its growth tracking the real embed
depth), then **Building**: the sphere envelops the asteroid over the station's `build-time-seconds`
before the base appears fully constructed and its capabilities are granted. **The finished base CONSUMES its asteroid**: `CompleteConstruction` calls
`World.RemoveRock` (drops the rock from the asteroid list, spatial grid, ore + collision-body state, and
the id cache), and the removal broadcasts as `MsgRockGone=27` (reliable, fog-agnostic) so every client
deletes its rock node + client collision — nothing lingers under the new base (a rock that was shot apart goes the same
way, in the message's `BrokenIds`: [[Breakable Rocks]]). The swap is hidden under
the build sphere (full envelop + opaque core); the client caches the rock's last radius (`_buildRockRadius`)
so the sphere keeps growing after the node is gone. The **collision-flicker** fix is related: a
constructor skips asteroid collision with **its own target rock** while Aligning/Sinking/Building
(`ConstructorEmbeddedRock` → `ResolveAsteroidCollisions` ignore) so the embedded drone isn't shoved out
each tick (Approaching included — the phase ends BY touching). **Bases are now per-type data like ship
hulls**: `BaseDef.ModelName` picks the
GLB (server collision `World.LoadBaseModel` + client `BaseModelLoader`/`CollisionWorld`, keyed by
`BaseSite.BaseTypeId` on the wire), and `World.CreateBase` appends a base at runtime (the base list +
parallel `BaseHealth`/`ResearchByBase` are APPEND-ONLY so indices never shift). A new base reveals via
the owning team's fog reveal log (fog-off: a broadcast `BuildBaseReveal`). How stations decide the match: [[Station Shields, Repair & Capture]].
**A Teleport Receiver is built on its side**: `World.SideFacing` turns the model so its dish faces a random direction in the
sector plane, picked when construction finishes. `BaseSite` carries that rotation, and collision, fire and arrivals follow it.
- **Frequency:** Domain-specific
- **Key Files:**
  - `server/Sim/Simulation.Constructors.cs` — the drone (FSM Idle→ToRock→Aligning→Approaching→Sinking→Building, buy/charge, brain+steering, completion, orders, build-stream view)
  - `server/Sim/World.cs` — `BaseSite.BaseTypeId`, `_baseModels`/`BaseHullOf`/`BaseRadiusOf`/…, `CreateBase`, `ResetMatchBases`, `GarrisonCount`; `Simulation.cs` — per-type collision sweep, `IsConstructorClass`
  - `server/Net/Protocol.cs` — `MsgBuildConstructor=14`, `MsgConstructorBuilds=25`, `MsgRockGone=27`/`BuildRockGone` (rock despawn), `BuildBaseReveal`, `WriteBaseStatic` (+baseTypeId/per-type radius); `server/Content/core/stations.yaml` (outpost) + `hulls.yaml` (constructor)
  - `client/scripts/BuildSphere.cs` — the enveloping VFX (preview: `FxShowcase --fx=build`); `WorldRenderer.UpdateBuildSpheres`/`NetRemoveRock`, `CollisionWorld.RemoveAsteroid`; `ui/Investments.cs` — the order (`GameNetClient.SendBuildConstructor`)
  - `tests/ConstructorTest` — full loop, rock-class gate, def flags; `Capture.cs` — station capture and winning
- **Related:** [[Miner (AI ore drone)]], [[Autopilot / AutoSteer]], [[Commander orders / F3 select-and-command]], [[Tech Paths / Research]], [[Investments]]
- **Notes:** The outpost base type binds `ic_outpost.glb` (green mouth docks, red mouth launches) for both server collision and client model. The other 6 station types are authored placeholders — add `base-type-id`+`model-name`+`build-on-rock-class` to activate, no code. Cost = station price. **All beats are YAML (v38)**: per-station `align-time-seconds` + `build-time-seconds` (stations.yaml, streamed on the catalog), drone-wide creep speeds / standoff / embed depth / production dwell under world.yaml `constructor:` (server-only, mirrors `mining:`). Gotcha: `AutoSteer.ApproachPoint` is bang-bang (thrust 0/1) — the slow legs instead COMMAND a speed (throttle = speed/hull-max via `SteerToPoint`, the `Creep` helper), so tuning a hull's max-speed is NOT how you pace the approach.

### Drone Catalog
The team drones the commander buys besides the miner and the constructor: layers and carriers. Authored in
`drones.yaml` (price, build time, techs, the hull it flies, what it lays), streamed as `DroneDef` at the end of
`MsgDefs`, bought with `BuyDroneMessage` (46) by list position. An order waits in the same per-base build queue as
a constructor (`ConstructorSlot`), whose `Product` (`BuildProduct`: base, miner, carrier, layer) says what it turns into;
for a carrier or layer the roster's `StationTypeId` holds the drone index. A hull some drone flies is a drone hull
(`Simulation.IsDroneClass`, `DefRegistry.IsDroneHull`): no pilot can launch it. A drone can be bought at every base its
hull can launch from.
- **Frequency:** Occasional
- **Key Files:**
  - `shared/Defs.cs` — `DroneDef`, `BuildProduct`; `server/Content/FactionsContentProjection.cs` — `ProjectDrone`
  - `server/Sim/Simulation.Drones.cs` — buying (`TryBuyDrone`), launch by product (`LaunchDrone`)
  - `client/scripts/ui/Investments.cs` — the drones and their orders
  - `tests/ConstructorTest` — scenario 1f
- **Related:** [[Constructor (AI base-builder drone) & per-type Bases]], [[Investments]]

### Layer Drone (Tower & Caltrop)
A drone of the [[Drone Catalog]] that sets down **one tower or one minefield** where the commander orders it and is used
up. It launches as a `ShipKind.Constructor` in its own hull (`tower-layer`, `caltrop-layer`) and waits near its base. A
**point order** is where it lays; a **sector order** only sends it there to wait; rocks, bases and ships are refused.
Ordered **onto a gate** (within the funnel's radius; the F3 map sends the gate's own position when a layer is clicked onto
one), a minefield lies in front of the mouth with its edge at the gate, and a tower stands off to the side of the way out
with the gate at 80% of its gun's reach. A spot inside a rock or base moves out of it (`ClearOfObstacles`). Nobody is
credited with a layer's kills. Not taken over from Allegiance: a damaged layer does not run home to repair.
- **Frequency:** Occasional
- **Key Files:**
  - `server/Sim/Simulation.Drones.cs` — `SpawnLayer`, `ApplyLayerOrder`, `LayingSpot`, `TryLay`; `PlaceProbe` / `PlaceMinefield` are shared with the ships' dispensers
  - `client/scripts/SectorOverview.cs` — `GateAt`; `client/scripts/ProbeView.cs` — `Fire` turns a tower to its target
  - `tests/ConstructorTest` — scenario 1g
- **Related:** [[Recon Probe]], [[Minefield]], [[Commander orders / F3 select-and-command]]

### Carrier
A ship that others land on and ripcord to (`HullRoles.Carrier`, from the hull ability `is-carrier`). The Carrier and Enh
Carrier (class-id 35, 36) are drones; the Attack Carrier (37) is flown by players from a Shipyard.
- **Flight bay:** open through the hull, 20 × 10 u, stern to bow. With the shield down a carrier collides as its mesh's
  `COL_` parts, which leave the bay open (`ShipBay`); with it up, as its one merged hull, which has no hole.
  `ShipFlags.BayOpen` tells clients which of the two it is.
- **Landing:** a friendly ship whose hull has `can-land-on-carrier` is refitted as it crosses a landing door, at no cost:
  hull, shield, fuel, energy, ammo and the missiles, mines and packs it launched with (what it picked up stays), except those with a price ([[Dock Refund]]).
  It keeps flying and leaves by the bow. One refit per visit: it must get clear of the carrier before the next.
  The pilot gets `CarrierLandingMessage` (52). Capitals, miners, constructors and pods can't land.
- **Shield switch:** `toggle_shield` (default **P**) sends `ShieldSwitchMessage` (51). Lowering it drops the charge to 0
  and opens the bay; raising it closes the bay (once no friend is inside) and the shield recharges from empty. The HUD says BAY OPEN · SHIELD DOWN. The
  drones have no shield, so their bays are always open.
- **Carrier drone:** bought in the Build tab ([[Drone Catalog]], `pilot: carrier`). It takes move, hold and follow orders from
  F3, never flees or fights, and docks only at its own Shipyards, for repair. A drone launched or repaired after the Enh
  Carrier research is an Enh Carrier. Orders past the sector's edge stop at the edge.
- **Attack Carrier:** needs a Shipyard and the `attack-carrier` tech, which several stations and class upgrades grant.
  Besides its bow gun and turret it has one missile rack under the bow, placed by `hulls.yaml` (the mesh has no node for
  it); the drone carriers, on the same mesh, have none.
- **Frequency:** Domain-specific
- **Key Files:**
  - `server/Sim/Simulation.Carriers.cs` — shield switch, landing and refit, the drone's launch, orders and steering
  - `shared/Collision/ShipBay.cs` — the bay's box and walls, shared by server and client prediction
  - `client/scripts/world/CollisionSystem.cs`, `PredictionController.cs` — predicting a flight through the bay (a refilled tank is adopted, see `RefuelMargin`)
  - `client/scripts/TargetMarkers.cs` — the bay banner and the landing note
  - `server/Content/core/hulls.yaml`, `drones.yaml` — under "Carriers"
  - `tests/CarrierTest`, `tests/CollisionTest` (bay walls), `tests/RipcordTest` (section 12); live: `--carrier-test` (`ShipController.CarrierTest.cs`: buy a drone, fly through its bay while it moves, ripcord back to it; add `--fighter` to burn fuel as well, where the team has the Enh Fighter)
- **Related:** [[Ripcord]], [[Drone Catalog]], [[Shield]], [[Launch Station Classes (hull base restriction)]]

### Rock-Discovery Construction Gate (DiscoveredRockClasses)
A constructor station is only buyable once the team's fog of war has **revealed at least one asteroid
of its `build-on-rock-class`** — the Supremacy Center (Carbonaceous, a rare hash-rolled special
seeded only in NON-home sectors) must literally be scouted before it unlocks; common Regolith unlocks
on the garrison's first vision apply so outpost/shipyard never notice the gate. State is a per-team
byte bitmask `World.TeamState.DiscoveredRockClasses` (`1 << (byte)RockClass`), **monotonic like
`TeamVision.DiscoveredRocks`** and folded at exactly that set's sim-thread write sites
(`Simulation.Vision.DiscoverRockClass`: boundary apply, warp-time discovery, `ResetVision` clear).
**Fog OFF stamps `0xFF`** at match (re)start AND the server gate short-circuits on `!FogEnabled` —
without fog there is no gate. Server-enforced in `TryBuyConstructor` (before the caps/tech
`StationAvailableTo` check, one seam covering the Build tab + `/build` chat); streamed as a trailing
`u8` on `MsgTeamState` so the client Build list predicts the lock (hidden unless
"Show locked" is on, then "Needs a {class} asteroid"). The tech bases are otherwise **independent of the Outpost** —
the placeholder-era `expansion-allowed` chain was removed (IGC-faithful: rock + credits are the gate).
- **Frequency:** Domain-specific
- **Key Files:**
  - `server/Sim/Simulation.Vision.cs` — `DiscoverRockClass` + the three write sites; `server/Sim/World.cs` — `TeamState.DiscoveredRockClasses`
  - `server/Sim/Simulation.Constructors.cs` — the `TryBuyConstructor` gate; `server/Net/Protocol.cs` — `BuildTeamState` tail
  - `client/scripts/WorldRenderer.cs` — `TeamRockClassDiscovered` (defers-to-server pre-team-state); `client/scripts/ui/Investments.cs` — says that the rock isn't found yet
  - `tests/ConstructorTest` scenarios 6/7, `tests/FogTest` 14/14b
- **Related:** [[Constructor (AI base-builder drone) & per-type Bases]], [[Fog of War (Team Vision)]], [[Rock Class / Ore (Mining)]]
- **Notes:** Every stock map rolls its special rocks per match with `special-spawn-chance` (`SpecialSpawnChance` in `shared/Defs.cs`: each class on its own, 0 never to 1 always), so a research base may be out of reach for a whole match, on purpose (not on Brimstone Gambit, the test map, where every chance is 1); ConstructorTest only checks that no class is ruled out. `special-count` + `special-weights` preset them instead (`SpecialWeights.Deal` repeats no class within a sector until each weighted one is there). A sector that sets none of these gets 1 special per non-home sector of a random class, so a research base may be out of reach there. Mask is monotonic: building on the only discovered Carbonaceous rock does NOT re-lock the card (a second constructor just finds no valid target, same as any no-rock case). Test gotcha: an unmapped test world (no `MapLoader.ApplyTo`) has ONLY home sectors ⇒ zero specials ⇒ no Carbonaceous anywhere — use ConstructorTest's `NewMappedSim`.

---

## Weapons & Combat

### Missile
Guided projectile that flies as in Allegiance (`MissileGuidance`). Its nose and its momentum are separate: it coasts for
`ready-time`, then turns its nose toward its target and pushes that way for the rest of its life, with no top speed. So it has to
burn off the sideways speed its ship gave it, and can drift wide or fly past. It goes for its pilot's target with or without a
[[Target Lock]]; the lock decides how well it leads one that moves. It hurts only what it hits: no splash. Enemy fire can shoot one
down: it has `hit-points` (Allegiance's ×12/35, like all weapon damage), a `hit-radius` and a `defense-type`, and one that
runs out of them goes off where it is. Enemy missiles that meet destroy each other. A rack with a
`launch-count` fires a **salvo**: that many rounds per pull of the trigger, fanned out by the missile's
`dispersion` (Killer Swarm 5, Torpedo 2). How many a full rack holds goes by the ship: its `magazine-capacity` ÷ the
missile's `size` (`ShipClassDef.MagazineOf`, both raw ac_20), at least one. A Scout holds 2 Seekers, a Gunship 8. `model-size` is how long one is drawn (a Tactical Nuke 5 units). A missile with a `fuse-delay` is a **gate bomb** instead: [[Aleph Resonator]].
- **Frequency:** Very common
- **Key Files:**
  - `factions/src/Allegiance.Factions/Model/Expendables/Missile.cs` — missile data model
  - `server/Sim/Simulation.Missiles.cs` — `LaunchMissile` (salvo), `DamageMissile`, `Detonate`, `ApplyBlast`; `tests/MissileTest`
  - `server/Sim/MissileGuidance.cs` — the steering, held to flights recorded from the original's own code by `tests/MissileTest` §0
  - `client/scripts/MissileView.cs` — client-side missile rendering (it points along its nose, not its path); `client/scripts/world/BoltRenderer.cs` sparks shots on enemy ones
  - `server/Net/Protocol.cs` — MsgMissiles message separate from ship snapshots
- **Related:** [[Seeker]], [[Chaff]], [[Blast Radius]], [[Damage Table]]
- **Notes:** Proto v15: MsgMissiles separate stride (never extend MsgSnapshot records); author racks AFTER guns for barrel-seed alignment

### Aleph Resonator
A **gate bomb** (LRM 2-Side and 1-Side Resonator, 1000 credits each): a missile that locks onto a gate (aleph), not a ship,
and picks the one nearest the ship's nose by itself. It hurts nothing it meets on the way. One that flies into its gate
sets it off `fuse-delay` seconds later (10): a blast that hits everybody in reach, the side that fired it and pods
included, and wears down minefields; asteroids and stations are safe. The **2-Side** blows up both mouths, the **1-Side**
only the far one. They are two weapons, not two tiers: a team with both picks one in the hangar. It fades to a quarter halfway out and nothing
at the edge. As in Allegiance damage upgrades don't raise it, and nobody gets the kills. The gate stays open the whole time and after. Everyone is told once a second (`MsgGateBlast`), and the
label of each mouth that will blow up counts down.
- **Frequency:** Domain-specific
- **Key Files:**
  - `server/Content/core/expendables.yaml` — `abilities: [warp-bomb-dual]` or `[warp-bomb-single]` + `fuse-delay`; `launchers.yaml` `resonator-rack-*`
  - `shared/Defs.cs` — `WeaponDef.GateFuseTicks` / `GateFarOnly`, `GameContent.GateLockId` / `IsGateLock` (a gate's id in the lock field)
  - `server/Sim/Simulation.Missiles.cs` — `GateAhead`, `StepGateBlasts`; `tests/OrdnanceTest` §5
  - `client/scripts/GateBlastFx.cs` — what it looks like: the star throbs, the whirlpool is blown
    out as a shockwave round a black hole (`AlephView.Wave`), a new funnel grows from the star; `client/scripts/world/AlephRenderer.cs` `NetBlast`.
    Preview: `FxShowcase --fx=gate`
- **Related:** [[Missile]], [[Blast Radius]], [[Target Lock]]
- **Notes:** Allegiance has you target the gate, and charges 1000 credits a missile; here the lock is automatic and
  the limit is a rack of one. Chaff can't draw it away.

### Seeker
The MRM Seeker line, and loosely what any missile is after: `ResolveSeekerTarget` (the ship) or `DecoyOf` (the puff that
drew it off).
- **Frequency:** Common
- **Key Files:**
  - `server/Sim/Simulation.Missiles.cs` — `TryMissileTarget` at launch, `ResolveSeekerTarget` in flight
- **Related:** [[Missile]], [[Chaff]], [[Target Lock]]

### Chaff
Expendable decoy puff (the Counter line) a ship ejects (`drop_chaff`, `Z`). Dropping one gives it a single chance at every
missile that is after the ship at that moment, at any distance (`Simulation.DecoyChance`: `ChaffStrength` against the
missile's `ChaffResistance`, as in Allegiance; a Counter 1 draws off 2 in 3 Seeker 1s). One it wins follows the puff
instead, flies through it and on. **Hvy Counters** are
stronger and only for capital ships: their dispenser names a [[Mount Family]] (`hvy-counter`), so only a hull that
`accepts` it can stock them. A ship has one chaff bay: it holds Counters or Hvy Counters, never both.
- **Frequency:** Common
- **Key Files:**
  - `factions/src/Allegiance.Factions/Model/Expendables/Chaff.cs` — chaff model (ChaffStrength)
  - `server/Sim/Simulation.Chaff.cs` — ChaffSim + TryDropChaff/DecoyChance/StepChaff/DecoyOf
  - `server/Net/Protocol.cs` — `MsgChaff=15` one-shot spawn broadcast (28 B); dispenser WeaponDef (Chaff kind)
  - `client/scripts/ChaffFx.cs` — client puff sprites (Track A fills)
- **Related:** [[Missile]], [[Seeker]], [[Expendables]], [[Minefield]]
- **Notes:** Proto v18: chaff is a launcher-projected `WeaponKind.Chaff` WeaponDef linked to its cargo item
  by `CargoId`; ammo comes from spawn cargo counts, not a rack. Which kind is
  aboard rides `ShipLoadoutRecord.ChaffCargoId`. The puff comes out behind the hull, however long it is

### Minefield
A deployed cloud of proximity mines (`drop_mine`, `C`): one deploy scatters `MineCloudCount` mines within
`MineCloudRadius` and arms after `MineArmTicks`. The whole cloud is ONE damage volume: every enemy inside takes
damage that grows with the square of its own speed and length (`Simulation.MineDamageRate`, Allegiance's rule; world.yaml
`mine-speed-ref`, `mine-ship-length-ref`, `mine-radius-ref`), so a slow ship hardly feels it and a fast or big one can't
cross it. What it gives **wears it out**: `endurance` is all the damage it has
in it (686/857/1029 by tier), it hits as hard as it has strength left (at half, half as hard), and its mines
disappear in step, nearest the victim first. A spent field is gone before its time (15/18/21 s). Explosions of
either side wear it too, and break up one that is down to a quarter. Two lines share the ONE mine bay, the Prox Mine
and the Mine Pack (smaller fields, two to a pack); `ShipSim.MineCargoId` / `ShipLoadoutRecord.MineCargoId` says which,
by the same rules as the probe bay ([[Recon Probe]]).
- **Frequency:** Domain-specific
- **Key Files:**
  - `factions/src/Allegiance.Factions/Model/Expendables/Mine.cs` — mine model (CloudRadius/CloudCount/ArmDelay/BlastRadius)
  - `shared/MinefieldLayout.cs` — splitmix64 seed→cloud offsets, shared by sim/client/tests
  - `server/Sim/Simulation.Mines.cs` — MineFieldSim + TryDeployMine/StepMines, `SpendMinefield` (THE wear rule), `WearMinefields` (explosions); `tests/MineTest`
  - `server/Net/Protocol.cs` — `MsgMinefields=13` (41-B seed records, per anchor sector) + `MsgMineGone=14`
  - `client/scripts/MinefieldViews.cs` — client sprite clouds (Track B fills) + deploy expand animation
  - `server/Sim/Simulation.Vision.cs` — armed fields as radar targets (`VisibleEnemyMines`, `IsMinefieldVisibleToTeam`): faint as in Allegiance (`signature` 0.15, Caltrop 0.25), plus the field's own radius
- **Related:** [[Chaff]], [[Blast Radius]], [[Expendables]], [[Fog of War (Team Vision)]]
- **Notes:** Proto v18: seed-based wire (client regenerates offsets); `aliveMask` (CloudCount ≤ 64) is which mines are left.
  Fog on: own fields always stream; an enemy field streams once ARMED and radar-detected (signature-scaled,
  probe-style — arming window is radar-silent) OR its center is in direct LOS; a freshly-laid field's cloud
  expands from center (~0.35 s) and a team-colored hazard-burst HUD glyph marks any visible field while on-screen

### Known Links / Team Routes
The aleph links a team's ships may fly by under fog. Finding either end of a link, or flying through it, makes BOTH ends
usable (`TeamVision.KnownGates`); `Simulation.RoutesFor(team)` gives the shortest routes over them, for player autopilot,
every drone, the ripcord comparisons and the AI commander. Fog off: the whole map.
- **Frequency:** Common
- **Key Files:**
  - `server/Sim/SectorRoutes.cs` — the all-pairs next-gate and hop table over a set of gates
  - `server/Sim/Simulation.Vision.cs` — `RoutesFor`, `LearnLink`, `TeamVision.KnownGates`
  - `tests/AutopilotTest` — section 11
- **Related:** [[Fog of War (Team Vision)]], [[Autopilot / AutoSteer]]
- **Notes:** `KnownGates` is for routing only; `DiscoveredAlephs` alone decides what the map shows. `World.NextGateTo` and
  `World.SectorHops` cover every gate, found or not: don't fly or rank by them for a team. The exceptions are a drone's
  escape pod with no known way home, and drones wandering or chasing through a gate next door (`AlephTo`).

### Fog of War (Team Vision)
Server-authoritative per-team vision: undiscovered map data never reaches the client. Ships/bases/
probes see as in Allegiance (`Scanner`): `scanner-range` × the target's `RadarSignature` + both radii, unless an
asteroid is in between. A ship sees that far ahead and to the sides and only a quarter as far straight behind; stations
and probes see it all round. Ranges and signatures are raw ac_20 numbers, so fighters lean on Scouts, probes and bases to
find targets. An outer "eyeball" tier (ours: × `fog-eyeball-multiplier`, ships only) streams a ship's mesh
without radar/HUD detection. Computed at 2 Hz on a dedicated worker thread, pipelined one interval
deep so the applied timeline is tick-deterministic regardless of worker speed. Enemy ships lost from
view persist as last-known "ghost" contacts (HUD/radar only) until re-scouted or re-spotted.
- **Frequency:** Core (fog-of-war on by default)
- **Key Files:**
  - `server/Sim/Scanner.cs` — the range and its shape, used by every vision check
  - `server/Sim/Simulation.Vision.cs` — `TeamVision`, the 2 Hz snapshot-in/apply-at-boundary worker, `IsPointVisibleToTeam`
  - `server/Net/Protocol.cs` — `MsgReveal=16` (newly-scouted statics), `MsgContacts=17` (ghosts + radar-id list)
  - `client/scripts/WorldRenderer.cs` — `GhostContacts`, `NetSetContacts`; `TargetMarkers.cs` — dim ghost glyphs
  - `server/Sim/Simulation.Pig.cs` / missile lock gating — PIGs and lock acquisition respect team vision
- **Related:** [[Recon Probe]], [[Threat Lock (being-locked warning)]], [[Radar Signature (dynamic pipeline)]]
- **Notes:** Per-server world-YAML knob `fog-of-war` (default on); off ⇒ behavior/bytes identical to pre-fog

### Radar Signature (dynamic pipeline)
A ship's effective radar signature — what scales every viewer's fog detection range against it — is worked out
every tick, not a hull constant: `clamp(sum × fireMult × boostMult × shieldMult × dustMult × ripcordMult, rails)
× (1 − cloaking) ÷ team Signature`. The sum is Allegiance's (`ChangeSignature` in its source), with every part's value
from ac_20:
- the hull's `radar-signature` + `signature`, always;
- the shield, the cloak, each missile rack and each loaded dispenser, while mounted (`MountedSignature`);
- each gun, a turret's too, for the fire window after a shot (`FiringSignature`);
- the booster's × how hard it burns (`AbPower`).

The multipliers are ours and stand at 1, except dust: sitting in a cloud quiets the ship, on top of the sightline
attenuation. A [[Cloak]] hides a fraction of whatever is left AFTER the clamp (the rails bound the loudness, not the
cloak), and firing does not break it. The team attribute divides, as in Allegiance (Iron's 0.85 = seen from 18% farther),
and also applies to the team's stations, probes and minefields (`Simulation.TeamSignature`; see [[Team Attribute Vector]]).
Computed on the sim thread at vision capture (`SignatureModel.Compute`) and kept on `ShipSim.RadarSignature`; a pilot is
told their own ship's value and nobody else's (see [[Awareness (Spotted / Signature)]]). The hangar shows the sum at rest.
- **Frequency:** Core (fog-only)
- **Key Files:**
  - `server/Sim/SignatureModel.cs` — the pure pipeline (`SignatureKnobs`/`SignatureInputs`/`Compute`), `SignatureInputs.Cloaking`
  - `server/Sim/Simulation.Vision.cs` — capture-time call (passes the live cloak level), `MountedSignature`, `FiringSignature`, `DustCoverageAt`, `_sigKnobs` cache
  - `server/Content/core/world.yaml` — `boost/shield/dust-signature-mult`, `signature-min/max-mult` rails
  - `server/Content/core/weapons.yaml`, `launchers.yaml`, `equipment.yaml` — each part's `signature`
- **Related:** [[Cloak]], [[Equipment (per-ship slots)]], [[Fog of War (Team Vision)]], [[Awareness (Spotted / Signature)]], [[Per-Sector Environment (God Rays / Nebula / Dust Clouds)]]
- **Notes:** tests/FogTest section 0 (unit) + 21 (live-sim boost/shield/dust/bias) guard the pipeline;
  new cloak-after-clamp and cloaked-hull-undetected cases were added alongside (equipment PR).

### Per-Sector Environment (God Rays / Nebula / Dust Clouds)
Optional `environment:` block on each sector in a map YAML, driving that sector's look AND — for dust —
its gameplay. Besides `aleph` (`blue` or `brown`: the look of the warp gates standing in the sector, `AlephStyle`, drawn by
`client/scripts/AlephView.cs`), four sub-blocks, all optional (an omitted block keeps the legacy default): `sun`
(azimuth/elevation + color + energy + `specular` highlight strength + `god-rays` strength), `nebula` (style, strength, seed,
palette, cloud direction/size and star brightness of the client's procedural sky, see [[Sector Sky (Nebula Styles)]]), `belt` (per-sector asteroid field/belt shape — **server-only**, the
client already receives concrete rocks), and `dust`. **Dust clouds** are procedurally *distributed*
(YAML sets count/size/coverage/density/color + attenuation; the server seeds the actual clouds
deterministically on a dedicated RNG so they never perturb asteroid/aleph placement). Sun/nebula/dust
stream to the client per sector, which draws the dust as a ray-marched volume (see [[Dust Volume]]).
**God rays** are a **screen-space crepuscular
pass** (`GodRayShaderCode`) on a CanvasLayer below the HUD: it smears the bright sun + sunlit dust into
shafts and only amplifies already-bright pixels, so it never flat-tints geometry; driven by
`sun.god-rays`.
- **Frequency:** Core (map-authored; stock map "Brimstone Gambit" ships env blocks)
- **Gameplay:** A dust cloud on the viewer→target sightline **shrinks radar/vision range** via
  `dust.vision-mult` — the effective radar/eyeball range is multiplied by an optical-depth factor
  in `ClassifyTarget` + `IsPointVisibleToTeam` + `TeamStillSeesShipLive`. Fog-off never runs this path
  (byte-identical). New vision-range modifiers must fold into all three, like signature.
- **Key Files:**
  - `shared/Defs.cs` — `SectorEnvironment`/`SectorSun`/`SectorNebula`/`SectorBelt`/`SectorDust` on `WorldSectorConfig.Env`
  - `server/Content/MapLoader.cs` — YAML DTOs + `ProjectEnv`; `server/Content/maps/brimstone-gambit.yaml` — reference
  - `server/Sim/World.cs` — `DustCloud`/`DustClouds`, `SeedDustClouds` (own RNG), belt overrides threaded into `SeedAsteroid*`
  - `server/Sim/Simulation.Vision.cs` — `DustVisionMult`/`SegmentSphereChord`, `_dustClouds`/`_dustFloor` cache
  - `server/Net/Protocol.cs` — `WriteSectorEnv` appended to `WriteSectorStatic` (Welcome + `MsgReveal`); proto v25
  - `client/scripts/SectorEnvironment.cs` — sun, dust and screen-space god rays; `Starscape.cs` — the nebula
  - `client/scripts/WorldRenderer.cs` — `ApplySectorEnv` seam (routes every sector transition, AND `NetAddSector` when the viewed sector's own row lands after it was painted — so a client that never changes sector still gets the authored look)
- **Related:** [[Fog of War (Team Vision)]], [[YAML Content Pipeline]], [[MsgWelcome]]
- **Notes:** Belt tuning is server-only; only sun/nebula/dust-visual + the seeded cloud list ride the wire

### Dust Volume
A dusty sector on screen. The streamed clouds are warped and torn by fractal noise into one 3D texture per
sector, together with how much sunlight and skylight reaches each point of it; every frame, half-resolution rays
are marched through that and stop at the depth buffer, so ships and rocks sink into the dust instead of being
covered by it. Rocks and stations shade it through a sun-space map of their outlines. It is drawn before anything
transparent, so engine glows and bolts shine through it undimmed; the sun disc, its glare and warp gates dim
themselves (`DustShaders.Extinction`). While a gate is on screen the dust is also drawn onto Godot's screen copy, which
the gate's lens bends. `dust.amount` and `dust.opacity` set how thick it is and how
far radar reaches through it, `dust.density` the drawn thickness alone. `dust.color`, the sun's keys and
`dust.brightness` set how bright it is. Needs the RenderingDevice, like the nebula: no dust when headless.
- **Frequency:** Common
- **Key Files:**
  - `client/scripts/world/DustShaders.cs` — all of its GLSL, step by step
  - `client/scripts/world/DustVolumes.cs` — per-sector bake (a slice per frame as sector rows arrive)
  - `client/scripts/world/DustEffect.cs` — the `CompositorEffect` that draws it into the main view and the scope
  - `client/scripts/world/DustShadowMap.cs` — rock and station shadows, drawn on a worker thread
  - `client/scripts/DustField.cs` — the motes sliding past the ship, denser and tinted inside a cloud
  - `client/scripts/DustStage.cs` — `FxShowcase --fx=dust`: stills and GPU timings of stock dusty sectors
- **Related:** [[Per-Sector Environment (God Rays / Nebula / Dust Clouds)]], [[Sun Glare]]
- **Notes:** In a compositor callback under MSAA only the multisampled depth buffer is filled in, and
  `GetCamProjection` already has reversed depth in it.

### Sun Glare
What the sun does inside the camera: glare, aperture rays, lens reflections, and an exposure that closes down
so stars and nebula fade while the sun is in view. One full-screen additive pass before tonemapping, under the
HUD. It counts how much of the disc is uncovered in the depth buffer, so it follows the outline of whatever
crosses the sun; a warp gate's throat hides it too (`AlephView.LightPast`). Its strength follows `sun.energy`, its colour `sun.color`, its size `sun.size`.
- **Frequency:** Common
- **Key Files:**
  - `client/scripts/Sun.cs` — the disc; `client/scripts/SunGlare.cs` — the glare and the exposure
  - `client/scripts/world/NebulaShaders.cs` — the sky dims by `sun_dazzle`
- **Related:** [[Per-Sector Environment (God Rays / Nebula / Dust Clouds)]], [[Sector Sky (Nebula Styles)]]
- **Notes:** `sun_dazzle` is a project-wide shader global on purpose: changing one of the sky's own uniforms every frame would rebuild its reflection map

### Sector Sky (Nebula Styles)
The procedural nebula behind a sector, in one of three **styles** a map picks per sector: **emission**
(glowing cloud, lit cavity, dark dust lanes; the default), **reflection** (combed strands lit by a few
stars) and **dark-cloud** (black dust in front of dense starlight). The gas is ray-marched ONCE by a
compute shader into a cubemap, a few tiles per frame; the sky shader then only reads it and adds stars and
sun glare. All sectors are queued as their rows arrive: a small cubemap for each first, then the sharp
ones, the viewed sector first, so a gate jump never waits. The Video tab's **Nebula detail** sets the sharp
size (256 / 512 / 768). Behind the main menu and the match lobby, `MenuSky` fades slowly from one of six
such nebulas to the next.
- **Frequency:** Domain-specific
- **Key Files:**
  - `client/scripts/Starscape.cs` — resolves a sector's look, owns the sky material
  - `client/scripts/world/NebulaBaker.cs` — bake queue, frame budget, memory limit
  - `client/scripts/world/NebulaLook.cs` — the look (cache key) and the seeded layout of clouds and stars
  - `client/scripts/world/NebulaShaders.cs` — bake (GLSL compute), sky and menu shader sources
  - `client/scripts/ui/MenuSky.cs` — the menu's and the lobby's nebulas, with a baker of its own while one of them shows
  - `client/scripts/FxShowcase.cs` — `--fx=sky` previews a sky without a server
- **Notes:** Noise uses an integer hash so every GPU draws the same clouds. The order of the seed's random
  draws in `NebulaLayout` is part of every authored sky: changing it changes them all.
- **Related:** [[Per-Sector Environment (God Rays / Nebula / Dust Clouds)]]

### Sector Planets
Planets in a sector's background, authored per sector as `environment.planets` (up to 4; types **gas giant**,
**rocky**, **terran**, **ice**, **lava**, each in two styles, `Planets.StylesOf`). Scenery only: the sim, radar and collision never see them. The server
settles everything a map leaves out from the seed (`Planets.Settle`) and streams finished values, so all players
see the same planet and the star chart knows its color. The client paints each planet ONCE, lit by its sector's
sun, into a texture of its own, sized by how large it looks and by **Nebula detail**; the sky shader lays the
pictures over stars and gas, so everything in the sector is in front of them. They don't rotate, but they shift as
the camera crosses the sector (`SkyPlanet.WorldUnit`, `SeenFrom`; `planet_here` in the shader): the nearer, the more. The sun
does not shift, so flying can take you into an eclipse (`Sun.PlanetsClear`), and the planet's shadow lies across ships, rocks and
bases (`PlanetShade`, looks only). A close gas
giant's storms turn: the sky shader stirs the finished picture, driven by the global `planet_churn`. A planet drowns
the gas and stars around it; its brightness times its apparent size decides how much and how far (`beside_planets`,
`PlanetLook.Light`). A map's `sun.planet-light` adds that light, in the planets' color, to the sector's ambient light
(`PlanetLook.Shine`). Moons and planets shade each other (`PlanetLook.ShadedBy`), and their brightness follows the sun's `energy`.
- **Frequency:** Domain-specific
- **Key Files:**
  - `shared/Planets.cs` — types, limits, palettes, `Settle`; `server/Content/MapLoader.cs` — YAML and validation
  - `client/scripts/world/PlanetLook.cs` — the look (cache key) and layout; `PlanetBaker.cs` — queue and memory limit
  - `client/scripts/world/PlanetShaders.cs` — the painting (GLSL compute) and the sky shader's part
  - `client/scripts/Sun.cs` — a planet in front of the sun hides its disc, glare and god rays (`PlanetsClear`)
  - `client/scripts/world/PlanetShade.cs` — its shadow: objects by place on render layers that the sun or parts of it light
  - `client/scripts/ui/StarChart.cs` — `DrawPlanet`, the mark on the chart
- **Notes:** Planets are not in the depth buffer; anything that asks "is the sun hidden" needs `PlanetsClear` too.
  The order of the random draws in `Settle` and `PlanetLayout` is part of every authored planet.
  A ringed planet close enough to put the viewer among its rings (`Planets.RingsAroundFrom`) has only its body painted;
  the sky shader draws those rings (`rings_around`) as layered haze around the sector, thicker than it is wide and moving
  with the camera (`sky_eye`).
  The Shipyard view paints its own picture of them (`Starscape.BackdropOf`): lit by the yard's light, with the largest
  one at `ShipyardView.ToPlanet`, in the open sky beside the ship.
- **Related:** [[Sector Sky (Nebula Styles)]], [[Per-Sector Environment (God Rays / Nebula / Dust Clouds)]]

### Recon Probe
Deployable, stationary sensor buoy (`drop_probe`, `3`): one deploy spends a probe-cargo charge
and drops a probe just ahead of the ship, which sees all round for its team
(`scanner-range`, `ProbeSightRadius`) until it expires after `ProbeLifespanSec`. Enemy fire can destroy it.
An **armed probe** (one that authors a `projectile-id`: Tower AC and Tower SC, set down by a [[Layer Drone (Tower & Caltrop)]]) also shoots: from `arm-delay` on, every
`burst-time`, at the closest enemy its team sees within reach. Its `shoot-ships` / `shoot-missiles` /
`shoot-stations` abilities say what at (stations first, and an exploding shot prefers missiles to ships), and
`shoot-only-target` limits it to what its pilot had targeted when dropping it. `accuracy` is how much of the target's
motion it leads by. It dies with its last shot (`ammo`, -1 = endless), shooting gives it away to enemies in the
sector, and its kills go to the pilot who dropped it.
A **rescue probe** (`abilities: [rescue]`) takes in its own team's escape pods: one that reaches it is home, as if a
ship had picked it up (`tests/RescueTest`).
- **Frequency:** Domain-specific
- **Key Files:**
  - `factions/src/Allegiance.Factions/Model/Expendables/Probe.cs` — probe model (SightRadius/Lifespan/ModelName)
  - `server/Sim/Simulation.Probes.cs` — `ProbeSim` + `TryDeployProbe`/`StepProbes`; feeds an extra unoccluded
    sphere viewer into `Simulation.Vision.cs`'s `CaptureVisionInput` (no new worker code path)
  - `server/Sim/Simulation.Probes.cs` `TryFireProbe`/`AimProbe` — the gun; shots run through the guns' own `CastShot`; `tests/OrdnanceTest`
  - `server/Net/Protocol.cs` — `MsgProbes=18` (own probes, and enemy ones that are detected), `MsgProbeGone=19`, `MsgProbeShots=36` (→ `BoltRenderer.SpawnProbeBolt`)
  - `client/scripts/ProbeView.cs` — stationary GLB visual (`assets/probes/<ModelName>.glb`), team-tinted fallback
- **Related:** [[Fog of War (Team Vision)]], [[Minefield]], [[Chaff]], [[Expendables]], [[Ripcord]]
- **Notes:** Proto v23: `WeaponKind.Probe` dispenser, ammo/cadence rides the same D6/D9 seam as chaff/mine.
  Three lines share the ONE probe bay: the EWS Probe, the Ripcord Probe (a [[Ripcord]] receiver) and the Rescue Probe. A ship
  carries one of them (`ShipSim.ProbeCargoId`, `ShipLoadoutRecord.ProbeCargoId`): a spawn asking for
  two falls back to the hull's default hold, and the hangar swaps one for another.

### Salvage (dropped items)
The Allegiance treasure loop. When a combat hull dies, every piece it still carried rolls
`salvage.drop-chance` ON ITS OWN — each mounted gun, the missile magazine (dropped as ONE bare-missile
item whose `Count` is the remaining rounds, never the rack), each stowed stack, and each cargo kind
(chaff/mine/probe/fuel). PIG wrecks drop too, behind `drop-from-drones`. Survivors become
server-authoritative items that fly out on a random vector off the wreck's velocity, drag to rest,
bounce off asteroids, bases, constructor build shells and ships that can't carry them, stay bound to
their sector, never dock, expire after `lifetime-seconds`, and are capped per sector (oldest expires
first). Any PLAYER hull — either team, no tech gate — collects by touch, in two tiers. EQUIP first: a
gun needs an empty type-compatible mount plus payload headroom; a shield, booster or cloak needs its slot
empty; either then has to arm ([[In-flight inventory]]); loose rounds join the magazine when
the item's rack id equals the picker's first effective rack; cargo packs mirror `SeedDispenserAmmo`
(fuel needs a tank, an ammo pack needs a magazine — `MaxAmmo > 0`, [[Ammo Pool & Ammo Pack]]).
Whatever the equip tier refuses goes to the CARGO HOLD second
(see [[Cargo hold (cargo-capacity)]]): a hull with a free slot carries ANY item — a gun with no mount, foreign-rack
rounds, a pack past the payload budget — and only a hull that can neither use nor hold it makes it
ricochet ("Can't carry …: hold full", or the equip reason when the hull has no hold at all). After
docking, a part the side can't make can fly once more ([[Captured parts]]). What a pilot drops ([[In-flight inventory]]) is the same kind of item. The equipment
a wreck had mounted does not drop, only what it had in its hold.
- **Frequency:** Domain-specific
- **Key Files:**
  - `server/Sim/Simulation.Salvage.cs` — `SalvageSim` + `DropSalvage`/`StepSalvage`/`TryAcceptSalvage` (`EquipSalvage*` → `StowSalvage`)/`PayloadUsed`
  - `shared/Collision/Collide.cs` — `BounceBody`/`ResolveStaticSphereBody`, the bit-identical kernels `Bounce`/`ResolveStaticSphere` now share
  - `server/Net/Protocol.cs` — `MsgSalvage=30` (29-B records, per anchor sector) / `MsgSalvageGone=31`, plus the loadout hold tail
  - `server/Net/ClientHub.cs` — `BuildSalvageFor`, `SalvageVisFor` (fog), `Client.LastSalvageAnchor` sentinel
  - `client/scripts/world/SalvageRenderer.cs` / `client/scripts/SalvageView.cs` — item views, dead-reckoned drift, pickup FX
  - `client/scripts/TargetMarkers.cs` — `DrawSalvagePass` crate glyph + labels + the `SALVAGED …` banner
  - `client/scripts/WeaponsPanel.cs` — the `HOLD n/cap` rows for the cargo hold
  - `client/assets/parts/` — IGC part meshes (`gat-gun`/`mini-gun`/`autocan`/`nanite` guns, `fuel-pod`, `ammo-pack`)
  - `server/Content/core/world.yaml` — the `salvage:` tuning block
  - `tests/SalvageTest` — drops, physics, pickup/reject, wire + hub streaming
- **Related:** [[Cargo hold (cargo-capacity)]], [[Expendables]], [[Per-Ship Weapon Loadout (mount overrides)]], [[Minefield]], [[Fog of War (Team Vision)]]
- **Notes:** Protocol 39 (hold tail: 40). Streamed on a per-SECTOR change set (a wreck in sector A never re-streams sector
  B), reconciled by omission, with `MsgSalvageGone` reliable because reason 2 (picked up) is the only
  authority for the collect FX/banner. Fog is plain point visibility (`IsPointVisibleToTeam`) — no owner
  privilege, unlike probes/own minefields. `--salvage-test` drives a client onto the nearest item for a
  pickup smoke; PIGs are OFF by default, so a drop smoke needs `SIM_PIGS=1`.


### Cargo hold (cargo-capacity)
A hull's SLOTS for loose items: spares packed in the hangar, parts taken off in flight, and salvage it has no place
for. Authored per hull as `cargo-capacity` in
`hulls.yaml` (stock: scout/lt-interceptor 2, enh/adv fighter 3, bomber 4, the capital ships 5-6; miner,
constructor and pod 0 = no hold). Distinct from `payload-capacity` (the MASS budget of what is
mounted/loaded): hold contents cost no payload, but they weigh ([[Flight Mass]]). A ship launches with `spare-racks` full
racks of its default missile in it, as Allegiance fills the slots its other supplies leave free (a Scout 2, a Bomber 3); the
pilot can pack something else in the hangar. An emptied rack reloads from them by itself. The pilot mounts, loads and drops
them in flight ([[In-flight inventory]]). They
re-drop on death exactly as they came aboard (a stowed gun becomes a Part item again). Docking empties the
hold, but for [[Captured parts]]. The hangar packs anything the side has researched, also parts for other ships, to drop for
a teammate ("For others"). One entry per slot: a gun or a piece of equipment is one slot and never merges; a Missiles/Cargo stack
merges into a same-id entry already aboard WITHOUT spending a slot (count capped at 255). Lives on
`ShipSim.Hold` as `(Kind, ItemId, Count)` in the salvage kind encoding; streamed on the
`MsgShipLoadout` tail (`u8 nHold`, `u8 kind | u32 itemId | u8 count`), and `ShipClassDef.CargoCapacity`
rides the ship def block last (u8) so the HUD can show `Hold n of cap`. IGC gives every hull the same
fixed cargo bay; we author it per hull so bigger hulls scavenge more.
- **Frequency:** Domain-specific
- **Key Files:**
  - `factions/src/Allegiance.Factions/Model/Hull.cs` — `CargoCapacity` (+ `CoreValidator` 0..255 refusal)
  - `server/Content/core/hulls.yaml` — the `cargo-capacity:` values
  - `server/Sim/Simulation.Salvage.cs` — `StowSalvage` (the hold tier), the hold re-drop in `DropSalvage`
  - `server/Sim/Simulation.cs` — `ShipSim.Hold`
  - `client/scripts/WeaponsPanel.cs` / `client/scripts/PredictionController.cs` — the hold's rows / `Hold` mirror
  - `client/scripts/ui/ShipLoadout.cs` — the hangar's `n SLOTS · HOLD c` caption
  - `tests/SalvageTest` — scenario 15 + the hold variants of 7/8/9
- **Related:** [[Salvage (dropped items)]], [[In-flight inventory]], [[Per-Ship Weapon Loadout (mount overrides)]], [[Hull]]
- **Notes:** Protocol 40. Pickups try EQUIP first and the hold second, so a usable pack still loads on
  a hull whose hold is full. Test worlds pass `hold: 0` to `BootSim` to reproduce the no-hold rules.
### Captured parts
Parts a pilot docked with, mounted or in the hold, that their side can't make. As in Allegiance (`PurchaseShipLoadout`) they
can go along on the next launch, in any ship they fit, as often as there were any; racks and packs keep the rounds and
charges they had. What that launch leaves behind is gone, and so is all of it on death, on changing sides, on leaving and at the
end of the match. A launch that is refused loses nothing. Once the side makes the part, or a better model of it, it is an
ordinary one. A turret station takes only what the side makes.
- **Frequency:** Domain-specific
- **Key Files:**
  - `server/Sim/Simulation.Inventory.cs` — `RememberDocked` / `DockedParts` / `MayLaunchWith` (the one check whether a part may launch)
  - `client/scripts/ui/CapturedParts.cs` — what the hangar offers, and the picks put back after docking
  - `tests/InventoryTest` — section 9
- **Related:** [[Salvage (dropped items)]], [[Cargo hold (cargo-capacity)]], [[Per-Ship Weapon Loadout (mount overrides)]]
### In-flight inventory
What a pilot does with the ship's parts while flying, as in Allegiance. Every action is a `LoadoutActionMessage` that
names the item it expects, so a late request does nothing instead of hitting the wrong one; the server decides and the
client shows the result when the next `MsgShipLoadout` arrives. Only the pilot, never a pod, and never a turret's gun.
- **Swap:** a gun, rack, shield, booster, cloak or dispenser bay against a hold item that fits (`Inventory.Fits`, the
  hangar's own rules; no tech check, as with salvage). With nothing that fits it goes into the hold. Refused with a
  notice when the hold is full or the payload would be too much.
- **Arming:** a part mounted in flight takes `mechanics.mount-seconds` (5 s) before it works: guns and racks don't fire,
  a shield stands at 0, a booster or cloak counts as absent. `ShipSim.ReadyTicks` holds the tick per mount (`MountReady`).
- **Reload:** tops up the rack and the dispenser bays from the hold, and happens by itself when one runs empty. An ammo or
  fuel pack can be loaded early; it is used whole.
- **Drop:** the item leaves astern at `mechanics.drop-speed` as [[Salvage (dropped items)]] for `drop-lifetime-seconds`; the
  ship that dropped it can't scoop it up for `drop-pickup-delay-seconds`.
- **Guns on and off:** each gun by itself, any number at once. It is the pilot's choice and never a cap on how many fire.
  `InputMessage.GunsOff` carries it with the input, so prediction and the server switch on the same tick.
- **Frequency:** Domain-specific
- **Key Files:**
  - `shared/Inventory.cs` — `ItemKind`, `MountKind`, `MountReady`, `Inventory.Fits` / `UsableOn` / `NextFit`
  - `server/Sim/Simulation.Inventory.cs` — the actions, arming, spares
  - `shared/FireCadence.cs` — `SwitchedOn` / `GunLive`, asked by the server, prediction and the bolts of other ships
  - `client/scripts/InventoryPanel.cs` — the panel and its keys: bound ones in Allegiance Original, as there; in Stellar `InputBindings.Lend` lets it borrow some while open
  - `client/scripts/ui/ShipLoadout.Parts.cs` — the hangar's Spares list
  - `server/Content/core/world.yaml` — the `mechanics:` knobs
  - `tests/InventoryTest`, `tests/ResourcePredictTest` (a swap or a switch in mid-burst)
- **Related:** [[Cargo hold (cargo-capacity)]], [[Salvage (dropped items)]], [[Per-Ship Weapon Loadout (mount overrides)]], [[Flight Mass]], [[Equipment (per-ship slots)]]
- **Notes:** A swap in mid-burst costs one correction on the pilot's screen, a switch none.

### Reload (load-from-hold)
The time it takes to pull the next charge out of the cargo hold. Authored per expendable as
`load-time` (SECONDS, the core Allegiance field) in `expendables.yaml`, projected to ticks onto the
launcher's `WeaponDef.ReloadTicks` (and, for the fuel pod, onto `CargoItemDef.ReloadTicks`), and
streamed to clients on `MsgDefs`. A cargo-fed launcher/dispenser is usable again after
`FireCadence.LoadIntervalTicks(FireIntervalTicks, ReloadTicks)` — **one** window, longest wins — so
`load-time: 0`/omitted is exactly the legacy cadence-only behavior. Guns are excluded from THIS
mechanic — they have no `WeaponDef.ReloadTicks` of their own; a gun's own ammo now lives in the ship's
shared magazine ([[Ammo Pool & Ammo Pack]]), and the AMMO PACK that refills it is cargo that follows
this exact load-time rule, same as the fuel pod.
- **Frequency:** Common
- **Key Files:**
  - `shared/FireCadence.cs` — `LoadIntervalTicks`, the single rule server + HUD both read
  - `server/Content/core/expendables.yaml` — authored `load-time` per expendable, EVERY tier
  - `server/Sim/Simulation.cs` — `TryFireMissile` gate + the Pass A fuel-pod loader
    (`ShipSim.FuelLoadEndTick` / `FuelPodReloadTicks`); `Simulation.Chaff/Mines/Probes.cs` gates
  - `client/scripts/PredictionController.cs` — `ConsumeFuelPod` two-phase mirror + `FuelLoadFrac`
  - `client/scripts/GameNetClient.cs` — `Local*LoadTick`: the spend tick derived from the streamed
    ammo-byte edge (no new wire bytes — same "derive, don't stream" trade as per-mount gun cadence)
  - `client/scripts/WeaponsPanel.cs` / `SystemRing.cs` — `Reloading` rows + the ring's `Loading nn%`
  - `tests/ReloadTest`, `tests/FuelPodTest` — the gate, the window boundary, and the 0-tick legacy path
- **Related:** [[Fuel Pod]], [[Expendables]], [[Weapon Loadouts]], [[Payload]]
- **Notes:** Wire v36. The charge leaves the hold at USE time (the streamed ammo byte keeps meaning
  "rounds you can still fire"); the reload is the window before the slot is usable again. Stock
  content deliberately authors every load time ABOVE its launcher cadence, so the reload — not the
  cadence — is the governing gate everywhere. `MissileTest`'s chaff-spacing case reads the window
  through the shared rule, not `FireIntervalTicks`.

### Weapon Tier Migration
A researched tier automatically replaces the weapons it obsoletes, so an authored or hangar-saved
mount flies as its live successor with nothing to re-equip. Authored per part in `launchers.yaml` /
`weapons.yaml` as `obsoleted-by-techs` + `successor-part-id`; applied at spawn by the server, and
mirrored by every client surface that names a weapon. A successor NO HEAVIER than its predecessor is
required — a boot-valid loadout is only guaranteed to fit `PayloadCapacity` at its authored masses,
so a heavier tier is left for the player to mount explicitly. Dispenser CARGO is tier-neutral (one
hangar row per line, always owned by the tier-1 def), so migration is the only thing that decides
which tier a hold actually deploys.
- **Frequency:** Common
- **Key Files:**
  - `shared/WeaponTier.cs` — `Migrate`, the single rule; callers pass their own def + tech lookups
  - `server/Sim/Simulation.cs` — `MigrateWeaponTier` (authoritative), applied by `ResolveLoadout`
    for mounts and `SeedDispenserAmmo` for the hold
  - `client/scripts/DefRegistry.cs` — `MigrateWeaponTier` (display) + `DispenserTier`, the 1-based
    tier number the hangar's cargo rows append
  - `client/scripts/ui/ShipLoadout.cs` / `WeaponsPanel.cs` — equipped slots, arsenal, cargo + HUD
    dispenser rows, all of which must name what the server will hand the ship
  - `shared/ContentValidator.cs` — refuses a succession chain that changes weapon CATEGORY
  - `tests/LoadoutTest` — scenario 8 (mounted rack) and 8b (cargo hold)
- **Related:** [[Per-Ship Weapon Loadout (mount overrides)]], [[Expendables]], [[Payload]], [[Tech Paths / Research]], [[Equipment (per-ship slots)]]
- **Notes:** Migration runs even on a pure authored spawn, so a quick-launch also flies the current
  tier. The client copy is a DISPLAY mirror with no authority — if it disagrees with the server the
  screen is simply lying about what you will carry. `shared/EquipmentTier.cs` mirrors this exact rule
  for the shield/afterburner/cloak slots ([[Equipment (per-ship slots)]]'s succession) — same
  successor walk, but with NO mass guard, since equipment costs no payload and can never push a hull
  over its capacity.

### Fuel Pod
Reserve afterburner fuel carried as pure cargo (no launcher, no key): when a hull with an EQUIPPED
afterburner part burns its tank to 0 while boost is held, one charge is committed pre-Integrate and —
after the pod's `load-time` (stock 2 s), during which the tank and the afterburner stay DEAD — the tank
refills by `fuel-per-charge` (clamped to `max-fuel` — the stock 999 value means "full refill"). The
TANK stays a hull stat (`max-fuel`, authored only on a hull with an afterburner slot); since the
equipment PR the DRAIN is the equipped part's own `fuel-consumption` (`EquipmentDef.FuelDrain`), not a
hull field, so re-equipping a thirstier booster changes burn time without touching the hull.
`ab-fuel-recharge` is 0 on every stock hull — Allegiance never refuels in flight, and any recharge at
or above the frugal Lt Booster's 0.195/s drain would be free boost (`CoreValidator` refuses one at or
above any allowed booster's drain).
- **Frequency:** Domain-specific
- **Key Files:**
  - `factions/src/Allegiance.Factions/Model/Expendables/FuelPod.cs` — authoring model (`fuels:` in expendables.yaml)
  - `server/Content/core/equipment.yaml` — `afterburners:` — each part's `max-thrust`/`fuel-consumption` (the drain source)
  - `server/Sim/Simulation.cs` — `ShipSim.FuelPodAmmo` + the Pass A auto-load before `FlightModel.Integrate`
  - `client/scripts/PredictionController.cs` — `ConsumeFuelPod` prediction mirror (live Step + reconcile replay)
  - `client/scripts/SystemRing.cs` — `+N` pods beside the fuel number, `Loading nn%` + a thin
    sweep inside the blocks while a pod is loading
- **Related:** [[Reload (load-from-hold)]], [[Expendables]], [[Payload]], [[Equipment (per-ship slots)]]
- **Notes:** Proto v35: ship record appends u8 fuelPodAmmo; cargo defs append f32 FuelPerCharge.
  FlightModel.Integrate is untouched (PIG determinism) — the refill lands between InputFor and
  Integrate so the boost gate (which reads pre-tick fuel) never blinks. Hangar hides the row on
  fuel-less hulls; server rejects fuel cargo there (whole-request authored fallback).
  v36 (2026-07-24): the load is TIMED — the pod is committed (count drops) the tick the tank runs dry
  and the tank stays at 0 until `FuelLoadEndTick`, so the afterburner really does cut out and relight;
  releasing boost mid-load does not abort the spent charge. `SetAfterburner` no longer keeps the plume
  lit on `pods > 0` (a 0-tick load still shows no flicker).

### Target Lock
How far a ship's lock on its target has got, 0 to 1 (`ShipSim.Lock`), as in Allegiance: it builds in the missile's `lock-time` × the target's `ecm`
with the target dead ahead, slower toward the edge of the `lock-angle` cone, drains outside it, and starts over when the
target changes, gets out of range or a missile is fired. It decides how well the missile leads, not whether it can be fired.
A missile without a `max-lock` (Dumbfire, Killer, all siege missiles) needs none: its row in the weapons panel says `In range` instead of `Locked`.
- **Frequency:** Common
- **Key Files:**
  - `server/Sim/Simulation.Missiles.cs` — `UpdateLock`; on the wire `LockState` (bit 7 locked, the rest the percentage; locked at 0 = needs none)
  - `client/scripts/WeaponsPanel.cs` — `DecodeLockState`, `TargetPane.cs`, `ui/MarkerDraw.cs` `LockRing`
- **Related:** [[Missile]], [[Threat Lock (being-locked warning)]]

### Threat Lock (being-locked warning)
Warning that an enemy missile-armed ship is locking you: `ShipSim.ThreatLockState` (0 none / 1 locking /
2 locked) rides free bits in the snapshot flags byte (`ShipFlagLockingMe=4`, `ShipFlagLockedMe=8`).
- **Frequency:** Domain-specific
- **Key Files:**
  - `server/Sim/Simulation.cs` — per-tick ThreatLockState reset before Pass A; UpdateLock raises it (Track A)
  - `client/scripts/GameNetClient.cs` — decodes flags → `Ship.ThreatLock` / `LocalThreatLock`
- **Related:** [[Target Lock]], [[Missile]]

### Awareness (Spotted / Signature)
What the server tells a pilot about their own ship and nobody else (`MsgAwareness=37`, reliable, sent only when it
changes; a gunner gets the ridden ship's): whether an enemy team has it on radar, its live
[[Radar Signature (dynamic pipeline)]], the two ships that hurt it most lately, and its last missile. The
gauge ring (`SystemRing`) shows the first two as `Spotted` and `Signature nn%` (100% = seen from exactly the viewer's listed range),
only with fog on. Who hurt it comes from `DamageTrack`: damage per attacking ship, shield damage included, in eight
slots of 5 s each, as in Allegiance. Each hit is also told on its own (`MsgHitBy=39`, at most two a second per
attacker): a red arc outside the ring points at the attacker, whose marker flashes and shows its type.
- **Frequency:** Domain-specific
- **Key Files:**
  - `server/Sim/DamageTrack.cs` — the ledger, on `ShipSim.HurtBy` (player ships only); fed by `Simulation.ApplyDamage`
  - `server/Sim/Simulation.Vision.cs` — `OnEnemyRadar`
  - `server/Net/ClientHub.cs` — `SendAwareness`
  - `client/scripts/SystemRing.cs` — the two readouts and the red arcs (`FindHits`)
  - `client/scripts/TargetMarkers.cs` — `DrawEnemyShip`: the flash
  - `tests/AwarenessTest/`
- **Related:** [[Fog of War (Team Vision)]], [[Target Keys]], [[Threat Lock (being-locked warning)]]
- **Notes:** a probe's shots count against nobody, since there is no ship to target; a mine's count against its layer.
  Only an attacker in sight gets an arc or a flash, so a hit from the dark doesn't give its place away. Damage from
  leaving the sector or from a collision has no attacker.

### Key Layout
The set of default keys a player picks in Settings > Controls: **Allegiance Original** (the old game's own map, its mouse buttons and key combinations too, for everybody who hasn't chosen) or **Stellar** (W throttle, Space fires, Shift boosts). Rebound keys are changes on top of the layout, saved for each one apart, so switching loses nothing.
- **Frequency:** Common
- **Key Files:**
  - `client/scripts/KeyLayouts.cs` — what each binds; the gamepad is the same in both
  - `client/scripts/InputBindings.cs` — `UseLayout`, rebinding; `client/scripts/UserPrefs.cs` — `KeyLayout`, `Binding`
- **Related:** [[Target Keys]]
- **Combinations:** a binding may have Ctrl, Shift or Alt with it. While that is down, the plain key's own action doesn't count (`InputBindings.Refresh`, told by `ModifierKeys`). A mouse button that is bound counts only in flight with the mouse steering (`InputGate`).
- **Notes:** Settings saved before there were layouts hold changes to Stellar's keys, so a player who has some starts on Stellar (`SettleKeyLayout`). A new action needs a key free in both; look in Allegiance's `defaultinputmap.mdl` first.

### Target Keys
One key per kind of target, beside the cycle through all (`1`): enemy or friendly ship, fighter, bomber, miner, constructor, base,
and friendly escape pod. A press takes the nearest; pressing again steps outward. Hold NEAREST or PREVIOUS with any of
them for that instead. Single keys: whoever hurts us most (else the nearest enemy), what is under the reticle, the
target of our order, and clear. Settings → Controls → Targeting lists and rebinds them all.
- **Frequency:** Common
- **Key Files:**
  - `client/scripts/TargetPicker.cs` — which contact a key picks (no Godot types; `tests/TargetPickerTest`)
  - `client/scripts/TargetMarkers.cs` — `HandleTargetKeys`, `GatherContacts`, `TargetMyOrder`
  - `client/scripts/InputBindings.cs` — `Category.Targeting`; `client/scripts/KeyLayouts.cs` — their keys
  - `server/Content/core/hulls.yaml` — `abilities: is-fighter / threat-to-station` → `ShipClassDef.Roles` (`HullRoles`)
- **Related:** [[Target Lock]], [[Target Pane]], [[Awareness (Spotted / Signature)]], [[Commander Order]]
- **Notes:** the fighter keys leave out bombers, miners and pods. Only what the team can see in the viewed sector is
  picked, with one exception: with no such base in this sector, a base key puts the waypoint on the closest one the
  team knows of elsewhere, by jumps (`SeekBase`, `TargetPicker.Route`), and pressing again steps outward. An order
  about a base, rock or place out of sight becomes the waypoint too. While the waypoint is in another sector, the gate
  to take is marked `Waypoint` with the name of the sector behind it, whatever the [[Labels]] show.

### Labels
How many marks and names the HUD shows, stepped by one key (`cycle_labels`, F2) and remembered separately for flight
and the F3 map (`UserPrefs.LabelMode`). ALL: names on everything. DEFAULT: all marks, few names. TARGET: enemies and
what concerns us, no names. NONE: only our target, our order's target and whoever is hitting us. Flight starts on
DEFAULT and the map on ALL.
- **Frequency:** Common
- **Key Files:**
  - `client/scripts/TargetMarkers.cs` — `Labels`, `Marked` (ships) and a check in each draw pass
  - `client/scripts/RemoteShip.cs` — the pilot nameplate follows `TargetMarkers.Marks`
- **Related:** [[Target Keys]], [[Awareness (Spotted / Signature)]]

### Target Pane
The target display at the bottom center of the flight HUD (issues #97, #159): name, armor and shield arcs, and two
columns of readings around the target's 3D model, drawn as an outline hologram. DESIGN.md ("Target display") says what
it shows for a ship, a base and an asteroid. The model is seen down the line of sight from your hull with the screen's
up, so your own yaw and pitch never turn it; roll does, as on screen. The shield arc's maximum follows the target's
EQUIPMENT (`DefRegistry.MaxShield`, the client's copy of the rule in [[Shield]]), so a target without a shield part
shows none. Aspect angle: 0° = nose-on to you.
- **Frequency:** Domain-specific
- **Key Files:**
  - `client/scripts/TargetPane.cs` — the pane (reads `TargetMarkers.FocusedId` + `HudSubject`)
  - `client/scripts/Hud.cs` — wiring; `--ui-open=target|target-base|target-rock|target-he3` focuses the
    nearest ship / base / rock / He3 rock for a `--ui-shot`
- **Related:** [[Target Lock]]
- **Notes:** hidden under the F3 overview, and beside the sector map while the zoom scope is open (`HudLayout.TargetAside`);
  while closed the SubViewport neither renders nor processes
  (a previewed base's beacons), so it costs nothing when nothing is focused. A rock preview shares the
  world rock's mesh/material and follows its mining shrink.

### Dock Refund
Voluntary dock at your own base pays back the ship's `PaidCost`, to the pilot's wallet up to what came out of it and then
to the team (relaunch pays again → net-free rearm/repair); death refunds nothing (pods don't inherit PaidCost).
`PaidCost` is the hull plus the priced items it launched with (`price` in `expendables.yaml`: Ripcord Probes, the Rescue
Probe, the Aleph Resonators), in the racks, in the packs and among the spares. It falls with each one that leaves the ship
and never rises, so one picked up in flight earns nothing. Captured ones (the side can't make them) fly for free. The hangar shows the same sum as the ship's cost.
- **Frequency:** Domain-specific
- **Key Files:**
  - `server/Sim/Simulation.cs` — `ShipSim.PaidCost` and `PaidLoad` set in SpawnCombatShip; DockShip refunds
  - `server/Sim/Simulation.Pay.cs` — `PricedLoad`, `WriteOffSpent`
  - `client/scripts/DefRegistry.cs` `LaunchCost`, `client/scripts/ui/LoadoutState.cs` `LoadCost`; `tests/PayTest/`
- **Related:** [[Hull]], [[Payload]], [[Wallet / Payday]]

### Docking Door
Where a ship docks at its own base. `HP_DockingEntrance_*` markers group in **fives** into one bounded
**rectangular face** (1 face marker whose +Z is the inward normal + 4 boundary side-midpoints; the
face marker is detected by ORIENTATION within its five — rim forwards point outward in-plane — not
assumed first); a base may author N doors. A ship (a `ShipRadius` sphere) docks by intersecting the
face — inside the rectangle laterally and within a depth window `[−DockFaceDepth, +ShipRadius]`
along the inward normal — while its VELOCITY direction closes on the door inside the
**angle-of-attack gate** (within a 45° half-cone of the inward normal; direction only, no speed
requirement — below the ~2 u/s direction deadzone a ship counts as parked and docks on touch;
`CollisionConfig.DockApproachMinCosSq`/`DockDirectionDeadzoneSq` compile-time constants, sqrt-free
cos² compare on both peers). The client latches **dock-pending** the tick the predicate passes
(`PredictionController.DockPending`): statics and the collision thud are suppressed for the ghost
ticks predicted before `ShipGone` lands, so a dock never pops/thuds. Bases bake **fully solid** (no
corridor carve); the same gated test is the own-base no-bounce skip, so client prediction and
server agree — a gate-failing approach (parallel slide, drift, wild angle) bounces off the real
structure. `HP_DockingExit_*` (one = one exit) is the launch mouth. NOT the old "dock disc"
per-hardpoint model (retired 2026-07).
- **Frequency:** Domain-specific
- **Key Files:**
  - `shared/Collision/DockFace.cs` — `DockFace` struct + `DockFaceParser.Build` (the ONE parser both peers call)
  - `shared/Collision/Collide.cs` — `IntersectsDockFace` (vel-gated overload) + own-base skip in `ResolveStatics`/`Touches`
  - `server/Sim/World.cs` — `LoadBase` → `BaseDockFaces`; `Simulation.cs` dock trigger
  - `client/scripts/CollisionWorld.cs` — client-prediction mirror (bit-identical parse)
  - `tools/collision-hull/bake.py` — dock-approach window validator; `docs/GLB-AND-HARDPOINT-FORMAT.md` — spec
- **Related:** [[Hardpoint]], [[SimModel]], [[Dock Refund]], [[Launch Station Classes]]

### Launch Station Classes (hull base restriction)
Per-hull authored `launch-station-classes: [shipyard]` (hulls.yaml, list of station `class:`
keywords) restricting which base CLASSES the hull may LAUNCH from and DOCK at. Omitted = anywhere
(stock). Restricted hulls (the [[Capital Ships]] → shipyard, covering Shipyard(3) + Shipyard Dry(6)): other
friendly bases are fully solid (bounce like an enemy base), and at an allowed base only the
**largest docking door** (by rectangle area, `DockRules.LargestFaceIndex`) admits them — side doors
stay small-ship-only. Projected to `ShipClassDef.LaunchClassMask` (u16 bitmask over
`StationClassId`; streamed LAST in the ship block); base class resolved via the station catalog's
`BaseTypeId → StationClass` map on BOTH peers. Server rejects an illegal spawn pre-charge
(`TryResolveLaunchSite`); the hangar lists the hull only while a base that can launch it is
selected. Related rule: a base whose loaded model has **no authored `HP_DockingExit`**
can't launch anything ("NO LAUNCH BAY" grey; `World.BaseLaunchCapableOf`; model-less test bases
stay launch-capable).
- **Frequency:** Domain-specific
- **Key Files:**
  - `shared/Collision/DockRules.cs` — `ClassAllowed` / `LargestFaceIndex` / `AllowedFace` (both peers)
  - `factions/src/Allegiance.Factions/Model/Hull.cs` — `LaunchStationClasses` authoring
  - `server/Content/FactionsContentProjection.cs` — `LaunchMask` projection
  - `server/Sim/Simulation.cs` — `TryResolveLaunchSite` spawn gate; `ResolveOwnBaseDock` dock gate; `SelectDockDoor` autopilot pin
  - `client/scripts/DefRegistry.cs` — `HullMayLaunchFrom` / `BaseLaunchCapable` mirrors
  - `client/scripts/ui/ShipLoadout.cs` + `.Hangar.cs` — WrongBase / NO LAUNCH BAY UX
- **Related:** [[Docking Door]], [[Dock Refund]], [[Def (Definition)]]

### Equipment (per-ship slots)
Per-ship gear picked in the hangar: one **shield**, one **afterburner** and one **cloak** slot
(`EquipmentDef.SlotShield`/`SlotAfterburner`/`SlotCloak`, `SlotCount = 3`). A hull has a slot only if
its `allowed-parts` (hulls.yaml, keys `shield`/`afterburner`/`cloak`) lists it; a listed part
implicitly allows its whole successor chain (`Part.SuccessorPartId`), so a hull allowed Sm Shield 1 can
also carry Sm Shield 2/3 once researched. `preferred-parts` (Allegiance's `preferredPartsTypes`) picks
each slot's STATIC default: the first listed part the slot allows whose `required-techs` the hull
ITSELF already requires (`EquipmentResolver.StaticDefault`, Allegiance's `TryToBuyParts` — a
research-locked part is never handed out free); a researched tier then migrates the default live (see
[[Weapon Tier Migration]]'s equipment twin). Equipment costs NO payload but its `mass` does add to the [[Flight Mass]],
and its `signature` to the [[Radar Signature (dynamic pipeline)]]. Parts can be swapped in flight ([[In-flight inventory]]). Equipment ids are the part's position in the streamed
catalog, grouped shields → afterburners → cloaks (stock 0-8, 9-16, 17-19); append within a section, never
reorder. **Wire omission rule:** a ship with no `MsgShipLoadout` row flies its hull's literal
`DefaultEquipment` — the server sends a row whenever the effective equipment differs from that
default, including a research-migrated one. The **Retro Booster** is an afterburner with negative `max-thrust`: held, it
brakes the ship and then backs it away. The Scouts carry it.
- **Frequency:** Domain-specific
- **Key Files:**
  - `server/Content/core/equipment.yaml` — the shield/afterburner/cloak catalog (stock Iron Coalition parts, translated from ac_20)
  - `factions/src/Allegiance.Factions/Model/Hull.cs` — `AllowedParts` / `PreferredParts`; `Model/Parts/Shield.cs` / `Afterburner.cs` / `Cloak.cs` — the three part kinds
  - `factions/src/Allegiance.Factions/Resolution/EquipmentResolver.cs` — `SlotOf` / `SlotAccepts` / `AllowedClosure` / `StaticDefault`, shared by `CoreValidator` and the projection
  - `shared/Defs.cs` — `EquipmentDef` (catalog entry) + `ShipClassDef.AllowedEquipment` / `DefaultEquipment` / `DefaultEquipmentFor` / `AllowsEquipment`
  - `shared/EquipmentTier.cs` — the succession rule (WeaponTier's twin; no mass guard — equipment costs no payload)
  - `server/Sim/Simulation.Equipment.cs` — `ApplyEquipment` (resolves the 3 parts + derives flight stats), `TryResolveEquipment` (hangar request validation + tier migration)
  - `client/scripts/DefRegistry.cs` (`AllowedEquipment`/`HasEquipmentSlot`/`DefaultEquipmentId`/`EffectiveEquipment`), `ui/LoadoutState.cs`, `ui/ShipLoadout.Hangar.cs` — the hangar's E1 SHIELD / E2 AFTERBURNER / E3 CLOAK rows
  - `client/scripts/ui/PartPicture.cs` — the picture of each part on those rows: its painting (`client/assets/part-pictures/`, named like `EquipmentDef.ModelName`), or else a photo of its model (`client/assets/parts/`)
  - `shared/Net/Records.cs` — `ShipLoadoutRecord.EquipmentIds`, `EquipmentOverrideRecord` (the `MsgSpawn` tail)
- **Related:** [[Shield]], [[Energy Pool]], [[Cloak]], [[Weapon Tier Migration]], [[Per-Ship Weapon Loadout (mount overrides)]], [[Hull]]
- **Notes:** Protocol 44. The seven fields equipment replaced — hull `shield-capacity`/`-recharge`/
  `-delay` and `ab-accel`/`-on-rate`/`-off-rate`/`-fuel-drain` — are nullable **tombstones** on
  `Hull.cs`: `CoreValidator` refuses to boot a bundle that still authors any of them ("moved to
  equipment parts, see equipment.yaml"), because the YAML deserializer otherwise silently ignores
  unknown keys and a custom bundle would lose its shields and boost with no warning. The hull keeps
  `max-fuel` (the tank) and `ab-fuel-recharge` (0 on every stock hull: dock-only refuel — see
  [[Fuel Pod]]).

### Shield
Regenerating energy layer over the raw-health model — now an EQUIPPED PART (`EquipmentDef.SlotShield`,
one of the three [[Equipment (per-ship slots)]] slots), not a hull constant. A ship's shield strength
and regen are the part's `max-strength` / `regen-rate` × the team's `MaxShieldShip` /
`ShieldRegenerationShip` attributes ([[Team Attribute Vector (`TeamStateRecord.Attributes`)]]), read
LIVE every tick — a research change or a dropped multiplier applies at once, clamping the pool down if
the new maximum is smaller. Absorbs incoming damage before the hull; overflow from a shield-popping hit
spills into the hull the same tick. As in Allegiance a shield recharges even under fire, and at a tenth of its
strength or less (world.yaml `shield-down-fraction`, the stations' number too) it is DOWN: it stops nothing, and every hit
still takes charge off it, so steady fire keeps it down. A part may author a `recharge-delay` (quiet seconds after a
hit before regen; ours, no stock part has one). No shield
part equipped (an emptied slot, or a hull with no shield slot at all, like the Lt Interceptor) = no
shield: 0 capacity, 0 regen. How much a weapon takes off it is the [[Damage Table]]'s number for the shield's
`defense-type`, times the weapon's own `shield-damage-multiplier` (default 1.0, unused in stock).
- **Frequency:** Common
- **Key Files:**
  - `server/Content/core/equipment.yaml` — the Sm/Med/Lrg Shield 1-3 parts (`max-strength`/`regen-rate`/`recharge-delay`)
  - `factions/src/Allegiance.Factions/Model/Parts/Shield.cs` — `MaxStrength`/`RegenRate`/`RechargeDelay`; `Model/Parts/Part.cs` — `ShieldDamageMultiplier`
  - `server/Sim/Simulation.Equipment.cs` — `ShieldCapacityFor`/`ShieldRechargeFor`/`ShieldDelayTicksFor` (the part × live team-attribute reads)
  - `server/Sim/Simulation.cs` — `ApplyDamage` (single damage seam for all 7 sites), the end-of-Step recharge sweep (per-ship clamp-down), `ShieldsEnabled` test toggle
  - `server/Net/Protocol.cs` — shield f16 rides the ship record + `EquipmentDef`'s shield fields in `MsgDefs`
  - `client/scripts/DefRegistry.cs` — `MaxShield(team, classId, isPod, equipIds, teams)`, the client mirror of `ShieldCapacityFor`
  - `client/scripts/SystemRing.cs` — the shield arc; `client/scripts/ShieldSkin.cs` — hit ripples and how it burns away when it breaks (see [[Shield Skin]])
- **Related:** [[Equipment (per-ship slots)]], [[Team Attribute Vector (`TeamStateRecord.Attributes`)]], [[Hull]], [[Blast Radius]]
- **Notes:** Protocol 44 moved the stats from the hull onto the part; a pod carries no equipment, so it
  has no shield. `ShieldsEnabled=false` lets damage-mechanic tests isolate raw damage. `tests/ShieldTest`
  is the determinism guard (continuous regen, a shield that is down, and a part with a `recharge-delay`).

### Damage Table
What makes one weapon good against light hulls and another against capital ships or stations. Every projectile,
missile and mine names a `damage-type` (a row), every hull, shield, station, probe and missile a `defense-type` (a
column; all asteroids share world.yaml's `rock-defense-type`), and `damage.yaml` holds the multiplier for each pair. 0 = no effect; a pair left out, or a weapon or
target that names no type, is 1. The numbers are Allegiance's own (ac_20), except stations: IGC ÷ 10, to
match our station armor. The Rail Gun is ours and names no type. A shield and the hull behind it are looked up
apart: the shield takes the hit at its number, and what it can't hold goes on to the hull at the hull's. A
healing gun's repairs scale by the hull's number too. Collisions and the sector boundary have no type.
The hangar says it in words ("Good against heavy ships. No effect on stations."): each defense type has its `name` (a ship's
armor class, a shield's class), its `targets` and its `group` in `damage.yaml`, sent once with the definitions.
- **Frequency:** Domain-specific
- **Key Files:**
  - `server/Content/core/damage.yaml` — `defense-types` with their words + `damage-types`, with the rows for weapons still to come
  - `shared/DamageWords.cs` — the sentences; `DefenseTypeDef` in `shared/Defs.cs` (`DefsMessage.DefenseTypes`, index = defense type)
  - `shared/Defs.cs` — `WeaponDef.DamageVs` (the weapon's own row, streamed) and the `DefenseType` on hull, shield, base and probe; `WeaponRules`: `Against`, `VsShield`, `Hit` (THE hit rule) and `Kills`
  - `server/Sim/Simulation.cs` `ApplyDamage` / `ApplyHeal`, `Simulation.Firing.cs` `ApplyBaseDamage`, `Simulation.Probes.cs` `DamageProbe`
  - `client/scripts/world/ShipRenderer.cs` `WouldKill` — the beam's kill forecast runs the same rule
  - `server/Content/FactionsContentProjection.cs` `CombatIds` — names to indices and rows; `tests/DamageTest`
- **Related:** [[Shield]], [[Projectile]], [[Missile]], [[Minefield]], [[Kill Credit]]
- **Notes:** `can-damage-base` still decides whether a weapon can hit a station at all; the table then scales
  it. ContentValidator refuses a `can-damage-base` weapon whose row does nothing to any station. Asteroids are the one
  target that takes nothing from a weapon without a row ([[Breakable Rocks]]).

### Breakable Rocks
A rock takes damage from weapons whose `damage-type` has a number for `asteroid`: Allegiance's siege weapons, the
Galvonic Blaster and SkyRip at ×1 and the Seismic weapons at ×15. In stock those are the Anti-Base missiles, the SRM Seismic (made for it) and the Galvonic Blaster. Only
the shot or missile that hits it counts, never a blast nearby. It has `rock-hit-points` per unit of radius (world.yaml
`combat:`; helium rocks `he3-rock-hit-points`, double), doesn't shrink or heal, and breaks up for good when they are
gone. Miners, constructors and orders that were after it find it gone, as when a base used it up.
- **Frequency:** Domain-specific
- **Key Files:**
  - `server/Sim/Simulation.Rocks.cs` — `DamageRock`; `Simulation.Constructors.cs` `CommitPendingRockRemovals` takes it out of the world
  - `shared/Net/Messages.cs` — `RockGoneMessage.BrokenIds`; `client/scripts/world/AsteroidRenderer.cs` blows it up
  - `tests/OrdnanceTest` §3
- **Related:** [[Damage Table]], [[Rock Class / Ore (Mining)]], [[Constructor (AI base-builder drone) & per-type Bases]]
- **Notes:** The numbers are ours: Allegiance's rocks are about ten times the size of ours, so its 500–2235 hit points
  became a rate that costs our biggest common rock about as many Anti-Base missiles (4) as one of its own (3). With fog on
  a broken rock leaves at the next vision step, up to half a second later.

### Energy Pool
Per-ship rechargeable resource that energy guns (the ER Nanite) and an engaged/ramping [[Cloak]] draw
from: `ShipClassDef.MaxEnergy` × the team's `MaxEnergy` attribute
(see [[Team Attribute Vector (`TeamStateRecord.Attributes`)]]), refilled at `EnergyRecharge` per second
(`ShipResourceStats.RechargePerTick` = that × `FlightModel.Dt`). Iron's `max-energy` is the raw IGC
value (Scout 1200, ×1.2 Iron = 1440) — previously resolved but INERT, now live. A weapon spends
`WeaponDef.EnergyPerShot` per shot (today only the ER Nanite, 60/shot — the per-shot formula that keeps
Allegiance's drain-per-second at our half-rate cadence is authored in `weapons.yaml`); a shot the pool
can't cover doesn't fire and doesn't stamp cooldown. 0 `MaxEnergy` (most non-combat/unarmed hulls) = no
pool, no energy gate, ever.
- **Frequency:** Domain-specific
- **Key Files:**
  - `server/Content/core/hulls.yaml` — `max-energy` / `energy-recharge-rate` per hull
  - `server/Content/core/weapons.yaml` — `energy-per-shot` (ER Nanite only, stock)
  - `shared/Defs.cs` — `ShipClassDef.MaxEnergy`/`EnergyRecharge`; `WeaponDef.EnergyPerShot`
  - `shared/ShipResources.cs` — `ShipResourceStats.MaxEnergy`/`RechargePerTick`, `EnergyStep` (the recharge + cloak-drain step)
  - `server/Sim/Simulation.Equipment.cs` — `ResourceStatsFor` (reads the team's live MaxEnergy attribute)
  - `client/scripts/DefRegistry.cs` — `MaxEnergy(team, classId, isPod, teams)`, `TryResourceStats`
  - `client/scripts/SystemRing.cs` — the energy arc; `client/scripts/WeaponsPanel.cs` — `No energy`
- **Related:** [[Resource Rule (`ShipResources`)]], [[Cloak]], [[Ammo Pool & Ammo Pack]], [[Team Attribute Vector (`TeamStateRecord.Attributes`)]], [[Weapon]]
- **Notes:** Protocol 44. Energy rides the wire as raw f32 (`ShipPools.Energy`) — a Half/u16 would flip
  the fire gate at fractional energy, breaking exact replay. `EnergyEnabled=false` (the
  `ShieldsEnabled` test-isolation precedent) pins the pool full and disables the gate; the cloak still
  ramps, drawing nothing.

### Ammo Pool & Ammo Pack
The magazine every ammo-costing gun on a ship shares (`ShipClassDef.MaxAmmo`, e.g. Enh Fighter 720 —
its three Gats each draw `WeaponDef.AmmoPerShot` = 2 per shot, ~24 s of continuous fire), refilled at
dock/relaunch and — mid-sortie — by an **Ammo Pack** carried in the cargo hold: the Fuel Pod's twin,
authored as an `Expendable` in `expendables.yaml` (`ammo-packs:`, cargo-id 6, appended after `fuels:`
so the cargo catalog order stays stable), 1000 ammo per charge, 2 s load. The magazine auto-loads a
charge — **input-independent**, so it runs even when a gunner (not the pilot) is the one draining ammo
— the instant it drops below the cheapest ammo gun over the ship's EFFECTIVE mounts (pilot barrels
**and** turret stations: one shared magazine), a pack is aboard, and nothing is already loading; the
charge is spent at once (`AmmoPacks--`) and its ammo lands `AmmoReloadTicks` later, during which the
ammo guns stay dry (energy guns are unaffected — they never touch this pool). Refused as cargo on a
0-`MaxAmmo` hull. 0 `MaxAmmo` (unarmed hulls, and hulls with only energy guns) = no magazine, ever.
`ContentValidator` allows ONE ammo-pack line: every line's charges would pool into `AmmoPacks` but load
at a single line's per-charge refill and load time.
- **Frequency:** Domain-specific
- **Key Files:**
  - `server/Content/core/hulls.yaml` — `max-ammo` per hull; `server/Content/core/weapons.yaml` — `ammo-per-shot` per gun
  - `server/Content/core/expendables.yaml` — `ammo-packs:` (mirrors `fuels:`)
  - `factions/src/Allegiance.Factions/Model/Expendables/AmmoPack.cs` — `record AmmoPack : Expendable { int AmmoPerCharge }`
  - `shared/Defs.cs` — `ShipClassDef.MaxAmmo`; `WeaponDef.AmmoPerShot`; `CargoItemDef.AmmoPerCharge`
  - `shared/ShipResources.cs` — `ShipResourceStats.MinAmmoPerShot`/`AmmoPerCharge`/`AmmoReloadTicks`, `AmmoStep` (the load-commit rule)
  - `server/Sim/Simulation.Equipment.cs` — `RefreshMinAmmoPerShot` (barrels + turret stations, cached on the ship)
  - `client/scripts/DefRegistry.cs` — `AmmoCargoItem()` (the `FuelCargoItem()` twin), `MinAmmoPerShot`
  - `client/scripts/SystemRing.cs` — the ammo arc, its number and `+P` packs; `client/scripts/WeaponsPanel.cs` — the `Ammo` row, `No ammo` / `Loading`
- **Related:** [[Resource Rule (`ShipResources`)]], [[Energy Pool]], [[Fuel Pod]], [[Reload (load-from-hold)]], [[Cargo hold (cargo-capacity)]]
- **Notes:** Protocol 44. `weapons.yaml`'s old "infinite ammo" header is gone — see
  [[Reload (load-from-hold)]]. Ammo rides the wire as an exact `u16` (`ShipPools.Ammo`), packs as a `u8`.
  `AmmoEnabled=false` disables the gate outright (no gun spends, no pack ever commits, no PIG flies
  home to rearm — see [[PIG Rearm]]). Only `tests/AmmoEnergyTest` flips it, to prove the kill-switch
  itself and as the PIG-rearm control; every other suite runs with both gates live.

### Cloak
The optional third equipment slot (`EquipmentDef.SlotCloak`): `toggle_cloak` (default **K**, pad
**L3**) flips a CLIENT LATCH sent every tick as a held input LEVEL bit (`InputFlags.Cloak = 64`;
held-input replay forbids edge detection, so a toggle press can't be "missed" or double-applied), not
an edge. While engaged the level ramps on an integer `u16` scale (`ShipPools.Cloak`,
0..`ShipResources.CloakFull`) at the equipped part's `on-rate`/`off-rate` (at least 1 step/tick, so
even a slow cloak moves) toward the part's `max-cloaking` (0 < value < 1 — a full cloak never reaches
total invisibility); it keeps draining `EnergyDrain`/s from the [[Energy Pool]] while engaged **or**
still ramping down, so releasing mid-ramp doesn't cut the drain short. A pool that can't cover the
tick's drain spends whatever is left and scales the RAMP TARGET by `(energy / need)²` instead of
gating outright (Allegiance, `cloakIGC.cpp:59-120`) — a starved cloak fades rather than snapping off,
and it keeps draining until the level reaches 0. The cloaked fraction (`ShipResources.CloakFraction` =
level ÷ full) multiplies [[Radar Signature (dynamic pipeline)]]'s clamped output AFTER the min/max
rails — a cloaked ship can drop below the normal detection floor, and firing does not break it (both
match Allegiance, `shipIGC.h:270`). Every viewer who RECEIVES the ship (fog alone decides whether an
enemy streams at all) sees a translucent shimmer scaled by that same fraction — the owner's own ship is
capped LESS than everyone else's view of it (0.75 vs 0.85 max transparency), so the chase cam still
reads it. As in ac_20, the Stealth Fighters and the Stealth Bomber take a Sig Cloak (tier 1: 115 energy/s, 0.4 max cloaking) or
a Hvy Cloak (hides more, costs more), the Frigate and the Assault Ship a Hvy Cloak only, and no other hull cloaks.
- **Frequency:** Domain-specific
- **Key Files:**
  - `server/Content/core/equipment.yaml` — `cloaks:` (Sig Cloak 1, Hvy Cloak 1-2; header explains why Sig Cloak 2/3 aren't ported)
  - `factions/src/Allegiance.Factions/Model/Parts/Cloak.cs` — `EnergyDrain`/`MaxCloaking`/`OnRate`/`OffRate`
  - `shared/ShipResources.cs` — `EnergyStep`'s cloak half (the ramp + shortfall math), `CloakFraction`
  - `client/scripts/InputBindings.cs` — `toggle_cloak` binding; `client/scripts/ShipController.cs` — the latch (flips on press only when the ship has a cloak, else `ActionDenied`)
  - `client/scripts/CloakFx.cs` — the shimmer (per-instance `Transparency` + a shared fresnel `MaterialOverlay` shader, faction-tinted) + `EngineGlow.SetCloak`
  - `server/Sim/SignatureModel.cs` — `SignatureInputs.Cloaking`, applied after the clamp
  - `server/Sim/Simulation.Vision.cs` — passes the live level into the signature pipeline
- **Related:** [[Equipment (per-ship slots)]], [[Energy Pool]], [[Radar Signature (dynamic pipeline)]], [[Resource Rule (`ShipResources`)]], [[Fog of War (Team Vision)]]
- **Notes:** Protocol 44 (`InputFlags.Cloak`, `ShipPools.Cloak`). `--cloak-test` game flag drives a
  Stealth Fighter through engage/starve/disengage for smoke (the server's side must own `tactical-1`). `EquipmentTier` migrates a cloak pick like any
  other equipment (no mass guard — a cloak costs no payload).

### Resource Rule (`ShipResources`)
THE single per-tick rule for a ship's energy, ammo, ammo-pack and cloak pools (`ShipPools`: `float
Energy; ushort Ammo; byte AmmoPacks; ushort Cloak; ushort AmmoLoadLeft` — 11 B), called identically by every peer that steps
a ship so the pools can never drift (the [[Flight Model]]/`FireCadence`/`WeaponTier` single-rule
pattern, now shared by the server's Pass A, the owner's client-side
[[Resource Mirror (client prediction)]], and a remote's replay in `BoltRenderer`). Tick order,
exactly, on every peer:
1. **Ammo step** (`ShipResources.AmmoStep`, input-independent) — land a finished pack load
   (`Ammo = min(MaxAmmo, Ammo + AmmoPerCharge)`), then commit a new one when the magazine can't afford
   the cheapest ammo gun over the ship's EFFECTIVE mounts, a pack is aboard, and nothing is already
   loading. Runs even when a gunner (not the pilot) is the one draining the shared magazine. It then
   stamps `AmmoLoadLeft` (ticks until the pending load lands), so the snapshot carries the load too.
2. **Snapshot** — the pools right now become `PoolsAtFire` (`ShipSim.PoolsAtFire`): what
   `ShipRecord.Pools` streams for `LastInputTick`, i.e. the pools the FIRE PHASE below will spend
   from, not the tick's end state. A remote row whose `LastFireTick == LastInputTick` replays step 4 on
   exactly this snapshot to learn which mounts fired — no fired-mask on the wire.
3. Fuel pod auto-load + `FlightModel.Integrate` (unchanged; Integrate never reads a pool).
4. **Fire phase** (`ShipResources.TrySpendShot`) — pilot mounts in barrel declaration order, then
   turret stations: a cadence-eligible mount fires only if the pools also cover its
   `EnergyPerShot`/`AmmoPerShot`; a BLOCKED mount does NOT stamp its cooldown, so it fires on the first
   tick the pools allow instead of losing that cycle.
5. **Energy step** (`ShipResources.EnergyStep`) — recharge (clamped to `MaxEnergy`, which also clamps
   a pool DOWN the tick a smaller team multiplier lands), then the cloak ramp/drain (see [[Cloak]]).
The pools entering tick T+1 are exactly the pools leaving tick T. Deterministic on purpose: plain f32
`+ - * /` and compares in one fixed order (no FMA, no doubles), and the cloak level is an integer ramp
— energy crosses the wire as raw f32 so a replay gates at the same fractional values the server did.
- **Frequency:** Every tick (any ship with a nonzero pool)
- **Key Files:**
  - `shared/ShipResources.cs` — the whole rule: `ShipPools`, `ShipResourceStats`, `StatsFor`, `AmmoStep`, `TrySpendShot`, `EnergyStep`, `MinAmmoPerShot`, `CloakFraction`
  - `server/Sim/Simulation.cs` — Pass A calls the rule in this exact order (authority)
  - `server/Sim/Simulation.Firing.cs` — `TryFire`/`TryFireTurrets` gate each mount through `TrySpendShot`
  - `client/scripts/ResourceMirror.cs` — the client mirror (see [[Resource Mirror (client prediction)]])
  - `client/scripts/world/BoltRenderer.cs` — remote replay of step 4 off a row's `Pools`
  - `shared/Net/Records.cs` — `ShipRecord.Pools` (the snapshot from step 2, 81-byte record)
  - `tests/AmmoEnergyTest`, `tests/ResourcePredictTest` — the determinism + derivation-invariant guards
- **Related:** [[Energy Pool]], [[Ammo Pool & Ammo Pack]], [[Cloak]], [[Resource Mirror (client prediction)]], [[Flight Model]], [[Held-Input Replay]], [[Per-Ship Weapon Loadout (mount overrides)]]
- **Notes:** Protocol 44 (`ShipRecord` 67 → 78 B). Shields are NOT in `ShipPools` — they're a separate,
  simpler per-ship value (see [[Shield]]); this rule only ever covers energy/ammo/cloak. Two test
  kill-switches, `AmmoEnabled`/`EnergyEnabled` (default on, the `ShieldsEnabled` precedent), let a
  PIG-heavy or long-firing suite disable one gate without disabling the other.

### Resource Mirror (client prediction)
The client half of [[Resource Rule (`ShipResources`)]]: a Godot-free class (`client/scripts/
ResourceMirror.cs`, linked directly by `tests/ResourcePredictTest`) that predicts the LOCAL ship's
energy/ammo/cloak pools tick-by-tick in the server's exact order, so the HUD, the gun gate and the
cloak respond the instant the pilot acts instead of a round trip later — the fuel pod's
`ConsumeFuelPod` pattern, generalized. Keeps a 64-tick ring of pre-fire snapshots (`RingSize` — deeper
than the flight reconcile buffer) plus each tick's per-mount cadence stamps, so a reconcile (`Resync`)
can REPLAY every recorded tick after a divergent one from the authoritative pools with the SAME
recorded inputs, re-deriving cadence stamps on the way — a trigger the server applied a tick late
converges within one ack instead of leaving the cadence out of phase (and the pools mismatching) for
the rest of a burst. The pending ammo-pack load rides the row too (`ShipPools.AmmoLoadLeft`), so a
replay restarts it exactly — even a load a gunner's shots or a salvaged pack committed, which the
prediction never saw happen. When the acked tick's recorded stamps show no mount ready although the
server fired (a press it took a tick late, whose ack was lost), the replay re-derives WHICH mounts from
the previous tick's stamps (before the client's early shot), and only then falls back to every mount
the pools allow — which would put a mixed-cadence loadout's still-cycling mount out of phase.
`SelectBarrels` — the actual fire-gate loop
(cadence AND resources) — is a `static` method shared verbatim by this mirror, its own replay, AND
`BoltRenderer`'s remote replay, so every client derives the same fired set from the same row.
`PredictionController` wraps the mirror with the HUD-ready seams: `Energy`/`MaxEnergy`/`Ammo`/
`MaxAmmo`/`AmmoPacks`/`AmmoLoading`/`AmmoLoadFrac`/`CloakLevel`/`CloakEngaged`/`Equipment`
(`EquipmentSet`)/`HasCloak`/`HasAfterburner`/`LastGateBlock`/`GateBlockFor(w)`, plus `MaxShield` via the
same live team-attribute function [[Shield]] uses.
- **Frequency:** Domain-specific
- **Key Files:**
  - `client/scripts/ResourceMirror.cs` — `ResourceMirror`, `EquipmentSet`, `GateBlock`, `SelectBarrels`
  - `client/scripts/PredictionController.cs` — drives `BeginTick`/`FireStep`/`EndTick` around the
    existing fuel-pod/Integrate/muzzle code, calls `Resync` on every authoritative ack, exposes the HUD seams
  - `client/scripts/world/BoltRenderer.cs` — the remote-row twin of `SelectBarrels`
  - `client/scripts/DefRegistry.cs` — `TryResourceStats` (refreshed live, never stamped at spawn)
  - `tests/ResourcePredictTest` — links this file + references SimServer directly (`FuelPodTest`'s
    pattern), asserting tick-exact pools under identical inputs
- **Related:** [[Resource Rule (`ShipResources`)]], [[Client Prediction]], [[Held-Input Replay]], [[Fuel Pod]]
- **Notes:** `[predict-stats]` logs `res_resync=` — the resource-mirror replays within that stats
  window (the delta of the static `PredictionController.ResourceResyncs`, summed over every local ship;
  `[cloak-test]` prints the running total); ≈0 during ordinary flight is the smoke-test signal (see
  `--combat-test --interp-stats`). Crewed ships:
  the captain's client can't predict a GUNNER's spend, so a turret shot is an expected, bounded
  one-round-trip resync, not a bug.

### Blast Radius
How far an explosion reaches: every enemy ship, probe and missile inside takes its `blast-power`, and any minefield
wears. Rocks, stations, friends and pods take nothing. It fades by (1 − d/r)², measured from the target's surface
(`WeaponRules.BlastLeft`), as in Allegiance. Some guns have one (`blast-power`/`blast-radius` on the projectile), and of the missiles only
the [[Aleph Resonator]]. What the shot hits takes the hit and the full blast, and a shot that
hits nothing explodes at the end of its flight.
- **Frequency:** Common
- **Key Files:**
  - `factions/src/Allegiance.Factions/Model/Expendables/Missile.cs` and `Model/Projectile.cs` — the two numbers
  - `server/Sim/Simulation.Missiles.cs` — `ApplyBlast`, for both; `Simulation.Firing.cs` `ResolveDueShots` for guns
  - `client/scripts/world/BoltRenderer.cs` — `EndBolt` draws a gun shot's explosion; `tests/OrdnanceTest` §1
- **Related:** [[Missile]], [[Projectile]]

### Projectile
Client-side synthetic representation of ballistic fire (bolts, cannon rounds); never stored server-side. A shot
carries the motion of the ship that fired it, unless its projectile says `ignore-ship-velocity` (Allegiance's
`absoluteF`: no stock gun yet, the Sniper to come). Whatever fires, predicts or aims one asks
`WeaponRules.ShotVelocity` / `CarriedVelocity`. A shot hits a ship when it passes within `CollisionConfig.ShotShipMargin`
(2.25 u) of its hull: our ships are a third of Allegiance's size at the original's gun ranges. Everything else it must
come within 1 u of.
- **Frequency:** Very common
- **Key Files:**
  - `client/scripts/world/BoltField.cs` — moves and draws every bolt, one draw call per look
  - `client/scripts/world/TargetGrid.cs` — which ships, probes, missiles and gates a bolt came near this frame, for `BoltRenderer.CheckBoltImpacts`
  - `server/Sim/Simulation.cs` — server-side ballistic hit detection (in-memory `ShotResolution`, no wire message)
  - `shared/Defs.cs` — projectile speed/lifetime constants
- **Related:** [[ShotResolution]], [[Client-Side Hit Sparks]]
- **Notes:** No server Projectile table — the client synthesizes bolts (and intercepts hit sparks locally), while the server tracks ballistic hits in-memory; the native sim is the sole gameplay path.

### Bolt Look
How a gun's shots are drawn: the `bolt:` block of its projectile in `projectiles.yaml` (shape, size, two colors, glow, halo, opacity, spin, count, thickness), streamed as `WeaponDef.Look`. Shapes: `bolt` (smooth tracer), `twist` (strands wound around a thin core), `drill` (ridged round), `rings` (one or more hollow rings; the ER Nanite fires one per shot), `star` (short spinning star, the Mini-Gun), `beam` (a [[Beam Weapon]]'s line of light, with an `after-image`). Visual only: hits come from the projectile's speed and width.
- **Frequency:** Common
- **Key Files:**
  - `server/Content/core/projectiles.yaml` — the looks, every key explained at the top
  - `shared/Defs.cs` — `BoltLookDef`, `BoltShape` (append only)
  - `client/scripts/world/BoltModels.cs` — builds one shared mesh and material per look; a new shape is a case here
  - `client/scripts/BoltRange.cs` — preview without a server: `FxShowcase.tscn -- --fx=bolts --fx-view=fire`
- **Related:** [[Projectile]], [[Client-Side Hit Sparks]], [[YAML Content Pipeline]]
- **Notes:** Turning runs in the shader. Bolts thinner than a pixel are widened and dimmed, so distant tracers don't flicker.

### Capital Ships
The big player-flown hulls: **Frigate** (nukes stations), **Assault Ship** (support), **Cruiser** (the most armor)
and **Devastator** (Rail Gun). They launch from and dock at Shipyards only ([[Launch Station Classes]]). Upgrade Medium
Class opens the Frigate and the Assault Ship; Upgrade Heavy Class, which needs Medium Class and a research base, the other
two. Their guns explode: the SkyCap line, the slow LongTom and the Devastator's SkyRip. Their racks are the Tactical
Nuke, Cruise Missile and MRM Seismic against stations, and the Hunter Killer, Killer Swarm and Torpedo against ships.
- **Frequency:** Common
- **Key Files:**
  - `server/Content/core/*.yaml` — the sections headed "Capital ships and heavy weapons"
  - `tests/ContentTest` (the three hulls' numbers), `tests/LoadoutTest` §4c-4d, `tests/MissileTest` §19b, `tests/AutopilotTest` ("slow turner", launch)
- **Related:** [[Mount Family]], [[Crew / Turret Station]], [[Missile]], [[Chaff]], [[Launch Station Classes]]
- **Notes:** The meshes have more turret nodes than a hull has crew stations; `hulls.yaml` binds the ones that leave no
  blind side.

### Beam Weapon
A gun whose shot arrives at once (`kind: beam` in `weapons.yaml`, `WeaponKind.Beam`); the Devastator's Rail Gun is the only one. The ray goes straight along the barrel for `beam-range` units, unmoved by the speed of either ship, and stops at the first rock, station, gate, probe or enemy ship. A ship it destroys doesn't stop it: the beam goes on through. Its damage is full up to `beam-full-range`, then drops evenly to nothing at `beam-range` (`WeaponRules.BeamPower`), and its light dissipates by the same rule. With `can-damage-base`, as on the Rail Gun, it damages the enemy stations it hits. Everything else is as for a bolt gun: mounts, cadence, energy and ammo, turrets, salvage (`WeaponRules.IsGun`).
- **Frequency:** Occasional
- **Key Files:**
  - `server/Sim/Simulation.Firing.cs` — `FireBolt`, the same cast with everything standing still; damage lands on the next tick
  - `client/scripts/world/BoltRenderer.cs` — `FireBeam` (what the drawn beam meets), `DrawDueBeams` (other ships' beams wait until their ship is drawn where it fired)
  - `client/scripts/BeamView.cs` — the line and its after-image: it stays where it was fired and fades over the look's `after-image` seconds
  - `tests/BeamTest`
- **Related:** [[Bolt Look]], [[Muzzle Flash]]
- **Notes:** The lead marker for a beam only makes up for the target being drawn slightly in the past (`RemoteShip.DrawnMs`); there is no lag compensation on the server. Bots aim every gun as if it were a Gat.

### Muzzle Flash
The burst at a gun for every shot (`client/scripts/MuzzleFlash.cs`), spawned next to the bolt in `BoltRenderer`. It has no settings: colors, brightness and size come from the [[Bolt Look]] of the shot. It is a child of the ship, so it stays on the gun at any speed, and the ship keeps it for its next shot.
- **Frequency:** Common
- **Related:** [[Bolt Look]], [[Projectile]]

### ShotResolution
In-memory, server-only ballistic hit record (target ship ID, impact position, time offset) — NOT a wire message (the old STDB `ShotResolution` table is gone).
- **Frequency:** Common
- **Key Files:**
  - `server/Sim/Simulation.cs` — batched `ShotResolution` drain + ballistic hit detection (the in-memory equivalent of the removed module's table)
  - `client/scripts/world/BoltField.cs` — client-side bolt render only (no resolution consumer)
- **Related:** [[Projectile]], [[Client-Side Hit Sparks]]
- **Notes:** Hit detection is server-authoritative; there is no `MsgShotResolution` and the client never consumes resolutions — hit VFX are client-side interception (`CheckBoltImpacts`) per [[Client-Side Hit Sparks]].

### Per-Ship Weapon Loadout (mount overrides)
The hangar's weapon-slot assignments (swap or leave-empty per Weapon hardpoint) AND — since the
equipment PR — its EQUIPMENT-slot picks (shield/afterburner/cloak, [[Equipment (per-ship slots)]]),
carried on MsgSpawn (`Mounts` tail + `Equipment` tail: `EquipmentOverrideRecord[]`, overridden slots
only, `0xFFFF` = explicitly empty; `Spares` tail: one item a slot of the
[[Cargo hold (cargo-capacity)]], racks and packs full), validated + stored per-ship in the sim, and echoed to every client
via MsgShipLoadout=28 (full table, reconcile-by-omission: an omitted ship flies its authored class
loadout AND its hull's `DefaultEquipment`).
- **Frequency:** Domain-specific
- **Key Files:**
  - `client/scripts/ui/LoadoutState.cs` — hangar model; WeaponOverridesFor / ExpectedEffectiveIds / `EquipmentPicksFor` / `ExpectedEquipment`
  - `server/Sim/Simulation.cs` — ResolveLoadout (joint mount+cargo validation: mountable kind, PayloadCapacity), ShipSim.MountWeaponIds/MountLastFire, WeaponIdAt
  - `server/Sim/Simulation.Equipment.cs` — `TryResolveEquipment` (the loadout's equipment half: slot/kind validation + tier migration)
  - `server/Sim/Simulation.Inventory.cs` — `TryResolveSpares` (each something some ship can use), `MayLaunchWith` (researched, or one of the [[Captured parts]])
  - `shared/FireCadence.cs` — THE per-mount gun-cadence rule shared by server TryFire, PredictionController, and WorldRenderer.SpawnBoltFor
  - `shared/Net/Records.cs` — `ShipLoadoutRecord.EquipmentIds`, `EquipmentOverrideRecord`
  - `client/scripts/DefRegistry.cs` — WeaponSlots (positional, empties kept); SlotsForShip loadout overlay; MissileMount
- **Related:** [[Projectile]], [[Dock Refund]], [[Held-Input Replay]], [[Equipment (per-ship slots)]]
- **Notes:** Guns fire on PER-MOUNT cooldowns; the wire carries only LastFireTick — clients derive WHICH mounts fired by replaying FireCadence against a per-ship shadow, so hardpoint count is unlimited (no fired-mask field). Barrel index = position in the FULL Weapon-hardpoint list (empties included) and seeds the spread — barrel-indexed code must never use the filtered mount list. A part the pilot can't have is left out and its slot keeps the hull's own; any other bad request → authored fallback for the whole of it (mounts AND cargo); empty cargo alongside overrides = deliberately empty hold, not "seed default". Mount TYPES gate what fits each slot (gun mounts take guns, missile mounts take racks, `any` mounts take either, and an UNAUTHORED empty mesh mount is `NonMountable` — hidden in the hangar, not a slot), and [[Mount Family]] which guns and racks: one rule, `HardpointDef.Takes`, asked by the hangar and ResolveLoadout. Bots/pods always fly authored (MountWeaponIds null). tests/LoadoutTest covers the seams; equipment picks are covered by `tests/EquipmentTest`.

### Mount Family
The kind of mount a gun or missile rack needs: Allegiance's part masks with names. Each part names one
`mount-family` (`standard-gun`, `mini-gun`, `autocan`, `mini-autocan`, `nanite`, `rail-gun`, `galvonic`, `mrm-rack`,
`dumbfire-rack`, `anti-base-rack`, `xrm-anti-base-rack`, `resonator-rack`, `skycap`, `skyrip`, `cruise-rack`, `heavy-rack`, `counter`, `hvy-counter`, `prox-mine`, `mine-pack`, `emp-mine`, `probe`, `pulse-probe`); a hull's `accepts` lists the ones its mounts and turret stations take, and a hardpoint's own
`accepts` replaces that list for one mount. A hull that lists nothing takes anything of the mount's type. So
only the Scouts carry the ER Nanite, only the Hvy Bomber the XRM Anti-Base, and a Lt Interceptor only Mini-Guns.
- **Frequency:** Domain-specific
- **Key Files:**
  - `shared/Defs.cs` — `HardpointDef.Takes(weapon)`, THE rule; `HardpointDef.AcceptMask` and `WeaponDef.FamilyBit` (both streamed)
  - `server/Content/core/hulls.yaml` (`accepts`), `weapons.yaml` / `launchers.yaml` (`mount-family`)
  - Who asks it: `LoadoutState` (hangar), `Simulation.ResolveLoadout` (launch), `ResolveTurretWeapon` (turret picks), `EquipSalvagePart` (a loose gun), `ContentValidator` (default weapons)
  - `tests/LoadoutTest` §4c — what every stock mount takes
- **Related:** [[Hardpoint]], [[Per-Ship Weapon Loadout (mount overrides)]], [[Crew / Turret Station]], [[Weapon Tier Migration]]
- **Dispensers:** every chaff, mine and probe launcher a pilot can load names a family too. It says who may carry the cargo: only a
  hull whose own `accepts` lists it (`ShipClassDef.TakesDispenser`; the hangar hides the row elsewhere, the launch and
  salvage refuse it). So only the Scouts and two capital ships lay Prox Mines, a fighter carries Mine Packs, and a Lt
  Interceptor or a Bomber only Counters. A dispenser without a family fits every hull.
- **Notes:** The bits come from the order the families first appear in the catalog, at most 32, and are never
  authored. Every tier of a line shares one family; the validator refuses a successor with another.

### Crew / Turret Station
A **turret station** is an authored `kind: turret` hardpoint (hulls.yaml) that binds a mesh `HP_Turret_N` node and names a default gun; a **crew** is the set of pilots seated in a hull's stations. A docked **captain** advertises their selected turret hull + per-station gun picks (`MsgHangarIntent`=17); a shipless teammate claims / moves / leaves a **seat** (`MsgCrewSeat`=18); the server streams each team's roster (`MsgCrew`=32, reliable, full reconcile) so the sidebar lists CREWED SHIPS, the captain sees who mans what, and a seated **gunner** rides along once the captain launches (no ship of their own; camera follows the captain's ship). Once launched, the gunner AIMS and FIRES the station: a turret hardpoint's `Dir` is its **zenith** (outward mount normal — mesh `HP_Turret` nodes point +Z into the hull, so the geometry merge negates them) and the firing **arc** is a 105° cone around it (a hemisphere plus 15° of depression under the mount's horizon, `TurretAim.ArcHalfAngleRad`); the gunner's client runs a FREE LOOK (`TurretLook`: the mouse turns a ship-local look basis about its own axes, the arc edge is the only fence; wheel-in past the tightest gun cam or `toggle_view` sits the gunner INSIDE the turret with the ridden hull hidden; the telescopic scope `ZoomView` works from the seat too — `ScopePose` looks down the station's aim and the mouse gain divides by the magnification) and sends the ship-local aim + fire flag (`MsgTurretInput`=19, held-input, latest wins); turret aim is CLIENT-AUTHORITATIVE — `MsgTurretInput` carries the gun's ACTUAL aim, and the server's only edit is `TurretAim.Clamp` into the arc (so a stale or forged aim can never fire through the hull); the station's authored `slew-deg` (streamed as `HardpointDef.TurretSlewRad`; a station that authors none takes world.yaml `turret.default-slew-deg`, stock 180°/s; Devastator 110; the sibling `turret-size`, streamed as `HardpointDef.TurretSize`, only scales the drawn gun and where its bolts visibly start, and the hull's `turret-model` names that gun's GLB) is the CLIENT-side limit on the look's — and so the gun's — SUSTAINED turn rate. It is a **slew bucket** (`TurretAim.SlewLimit`: a token bucket holding `SlewWindowSec` = 0.15 s of traverse, refilled at the slew rate), so a motion smaller than the bucket passes 1:1 on EVERY mount and only a held spin is brought down to the rate; mouse → angle is strictly linear (`TurretStations.RadPerStickUnit`, ~0.07°/px at default sensitivity) — there is no wind-up and no lag between sight and gun. The server fires the station's gun on its own per-station cadence along the ACTUAL aim (spread seed barrel `0x80|index`, never touching the pilot's `LastFireTick`), credits hits to the GUNNER, and streams every manned station's aim + own `LastFireTick` to clients in range (`MsgTurrets`=33, per-client AOI, lossy) so they rebuild the bolt and turn the drawn turret. Slice 1 (protocol 41) = seats + gun assignment + ride-along; slice 2 (protocol 42) = aim + fire.
- **Frequency:** Domain-specific
- **Key Files:**
  - `server/Sim/Simulation.Crew.cs` — roster (`CrewShip`, `_crewByCaptain`, `_seatOf`), queue drains + validation matrix, `ResolveTurretWeapon` (same tech gate + tier migration as mounts), bind in SpawnCombatShip / release in ApplyStructural + RemoveShipNow + ReturnToLobby, `TryPromoteGunner` (succession, called from the leave drain + `ExpireHeldOrphans`)
  - `server/Net/ClientHub.cs` + `ClientHub.Streams.cs` — handlers 17/18 (spawn team gate), riding gunner's AOI anchor follows the captain's ship, `CrewStream` (PerTeam, Reliable, `Events.CrewChanged || coarse`)
  - `server/Content/FactionsContentProjection.cs` — turret projection: authored → `Mount Gun`; an unauthored mesh turret node → `NoWeapon` + `NonMountable` (marker only)
  - `client/scripts/world/CrewStore.cs` — client roster (`SeatOf`, `ShipOf`, `Version`, `SeatId` = `T{n}`); `client/scripts/world/ShipRenderer.cs` — `RidingShipId` / `SetRiding` (sector follow via the spawn + warp seams)
  - `client/scripts/ui/ShipLoadout.Crew.cs`, `CommandSidebar.cs`, `ui/GunnerStrip.cs` — CREWED SHIPS cards, TURRET STATIONS + turret arsenal mode, the CREWING view, the in-flight gunner strip
  - `shared/TurretAim.cs` — THE arc/rest/gimbal rule (`Clamp`, `Rest`, `FromGimbal`, `SpreadBarrel`, `DefaultSlewDeg`, `SlewLimit`/`SlewCapacity`/`SlewWindowSec` — the slew bucket); `server/Sim/Simulation.Firing.cs` `TryFireTurrets` — held gunner input → arc clamp → `FireBolt` with the gunner as attacker; `ClientHub` `MsgTurrets` per-client AOI build (in view of the anchor, or riding it)
  - `client/scripts/TurretController.cs` (gunner gimbal + input send + own-bolt prediction), `CameraRig.cs` gun cam, `TurretBarrelView.cs`, `ui/TurretReticle.cs`, `world/TurretStations.cs` (seat→slot POCO), `ShipRenderer.ApplyTurrets` (remote turret bolts + barrels)
  - `tests/CrewTest`, `tests/CrewStoreTest`
- **Related:** [[Per-Ship Weapon Loadout (mount overrides)]], [[Hardpoint]], [[AOI (Area of Interest)]]
- **Notes:** Docked captains only — no mid-flight boarding. Seat ids on the wire are the turret `HardpointDef.Index` (the sim maps to a station slot). Turret guns are exempt from `payload-capacity` and never drop as salvage. A gunner's own MsgSpawn auto-vacates the seat; the gunner's hangar bar has **Leave crew** and **Launch my <ship>** (the ship last picked, under Launch's rules; hidden once the ride is in flight), which leaves the seat first and then launches as usual, because the server takes turret-gun picks only from a pilot without a seat; join-while-seated = move; a pilot ADVERTISING their own hull who claims a seat elsewhere has that advertisement withdrawn by the SUCCESSFUL claim (its gunners freed; a refused claim costs nothing) — the hangar advertises the selected hull on open, so refusing made ＋ JOIN a dead button; the captain's DEATH ejects every seated gunner into their own escape pod (no EJ scored for them) and dissolves the crew, while a clean DOCK keeps the record (ShipId 0, seats held, joinable again) until a gunner leaves or the captain advertises a different class; a captain who LEAVES the game (MsgBye, or a held orphan whose reconnect grace expired) does NOT take a LAUNCHED hull with them — `Simulation.TryPromoteGunner` PROMOTES the seated gunner in the lowest station slot to captain (seat vacated, held input and crew-record key migrated exactly as a reclaim does, `_clientInfo` copied over, no `MigrateStats` so they keep their own scoreboard row, no ShipGone and nothing scored) and the other gunners stay seated; a crew with no launched ship, or with nobody aboard, still dissolves; a team change clears crew participation; a captain reclaim migrates the roster key. Riding gunners get no reconnect grace (a shipless drop is a clean leave). A fresh/reconnected client first sees the roster on the next `CrewChanged` or the coarse keepalive (~0.5 s). PIG bombers fly authored stations, unbound. Turret fire is NOT part of the deterministic flight step (no exact-tick input ring); the gunner's client ignores its own seat in `MsgTurrets` (it predicts its own aim and bolts). Vision signature and PIG aggro read `max(LastFireTick, LastTurretFireTick)`. A seated gunner gets the PILOT's HUD (`HudSubject` seam: aim reticle, lead indicator, Tab target cycle, system ring, prograde marker, weapons panel) fed from the ridden hull and the seat's gun; the gun cam is a pilot-style FREE LOOK (`client/scripts/world/TurretLook.cs`: the mouse yaws/pitches the look basis about its own axes — no azimuth/elevation state — carrying straight over the zenith until the arc edge rotates the whole basis back). The camera IS that look, and so is the gun: constrained only by the mount's position, the hull's pose, the arc fence and the station's slew SPEED, which limits the look's SUSTAINED turn rate through the slew bucket (small motions are never limited; motion past the bucket is dropped, not banked). That limit is the only turret physics left, and the client is the one that applies it. **Turret feel rig:** `scripts/turret-test.ps1` (server + a still captain client + your gunner client, `--turret-test=captain|gunner|auto`, `TurretTestProbe` readout / `[turret-stats]` log, env tuning `TURRET_GAIN` / `TURRET_SLEW_DEG` / `TURRET_SLEW_WINDOW`; flag + env honoured in DEBUG builds only, `OS.IsDebugBuild()`); `-Auto` is the scripted linearity + gunner-chat check.

### Station Shields, Repair & Capture
Allegiance's station rules, all in `Simulation.Stations.cs`. A station's **shield** soaks a hit first; what it can't hold reaches the hull. Guns do nothing to it (`station-shield` column of `damage.yaml`), anti-base missiles and the Rail Gun do, and the SRM EMP takes most of it in one hit while leaving the hull alone. A station mends its **hull first**, and only a whole one charges its shield. An ER Nanite mends a friendly station's hull at a tenth of its power, never the shield.

**Capture**: a hull with the `can-capture` ability (`HullRoles.Capture`) that flies through a dock door of an enemy station with the `capture` ability, while its shield is under 10%, takes it. Iron's is the Hvy Troop Transport. The station keeps half the hull it had and gets 7 s worth of shield. Launching, docking, ripcord, orders, miners, fog and AI all read `BaseSite.Team`, so they follow by themselves; research and drones under way inside, and the station's techs, are handed over (`CaptureBase`). The old owner keeps its techs, and drones already launched.

**Winning**: a side is out when it has no **major** station left: one with the `flag` ability, so garrisons and tech bases. Outposts and Teleport Receivers don't keep it in, even though pilots could still launch from an Outpost. In a **conquest** game a side also wins by holding a set share of all major stations. Off by default (at 100% it repeats the rule above); `conquest-percent` in `world.yaml`, or the host's `/conquest 51..100|off`.
- **Frequency:** Domain-specific
- **Key Files:**
  - `server/Sim/Simulation.Stations.cs` — damage, repair, `StationCanBeCapturedBy`, `DoorsOpenTo`, `CaptureBase`, `SettleMatch`
  - `server/Content/core/stations.yaml` — `max-shield`, `shield-regen`, `armor-regen`, `defense-type-shield`, the abilities; `world.yaml` `stations:` — the rules' own numbers
  - `shared/Collision/Collide.cs` — `LetsIn`: whom a dock door admits, for the server's rule and the client's prediction (`CollisionWorld.SetBaseDoors`)
  - `client/scripts/world/BaseRenderer.cs` — `ChangeOwner`, shield fractions
  - `tests/ShieldTest/Stations.cs`, `tests/ConstructorTest/Capture.cs`, `tests/TeamBoostTest` (station attributes); live: `--capture-test` (`ShipController.CaptureTest.cs`)
- **Related:** [[Constructor (AI base-builder drone) & per-type Bases]], [[Shield]], [[Match Finale]], [[Scoreboard]], [[Fog of War]]
- **Notes:** Ownership needs no message of its own: the station's row is sent again through the reveal path with its new team, to both sides whatever the fog. Shields ride `MsgBases` beside the hull. The team attributes `max-shield-station`, `shield-regeneration-station`, `armor-regeneration-station` and `max-armor-station` all work.

### Crash Damage
What a collision does to a ship, by Allegiance's formula (shipIGC.cpp): `collision-damage-scale` × the square of the speed
it changes, (1 + `collision-elasticity`) × the closing speed. A ship takes twice that off a rock, station or probe; two
ships take it by mass, the light one more. Nothing takes more than what it hit had left in it. So a scrape is nothing, and
flying straight into a rock at full speed kills a Scout or a fighter unless its shield saves it, and takes a tenth of a
Devastator's hull. Escape pods bounce unharmed off
everything that doesn't move, and off their own side. Drones and bots are hurt like anybody.
- **Frequency:** Domain-specific
- **Key Files:**
  - `server/Sim/Simulation.Collisions.cs` — `CollisionDamage`, `CrashIntoStatic`, `CrashShips`, `Cushioned`; the bounce itself is the shared `Collide`
  - `server/Content/core/world.yaml` — `combat:`; `tests/DamageTest` §5
- **Related:** [[Damage Table]], [[World Tuning Blocks]]

### Kill Bonus
Every enemy ship a pilot shoots down since they last lost an escape pod makes the damage and repairs they do stronger:
`kill-bonus-max` × kills ÷ (kills + `kill-bonus-half-kills`), so 10% after the first, 25% after four, never over 50%. Pods
don't count. Ejecting keeps it, losing the pod ends it, and a reconnect keeps it. The pilot is told at each kill. Drones
have none.
- **Frequency:** Domain-specific
- **Key Files:**
  - `server/Sim/Simulation.Scoring.cs` — `KillBonus`, `AddToStreak`; applied where shots, missiles, blasts and mines land
  - `server/Content/core/world.yaml` — `combat:`; `tests/ScoreboardTest` §2b
- **Related:** [[Kill Credit]]

### Kill Credit
Who a death is scored to. Every hit that reaches a ship's HULL through the single `ApplyDamage` seam stamps `ShipSim.LastHitByClient`/`LastHitTick` with the attacking PILOT's client id; when the ship dies, the killer is that pilot if the stamp is younger than `scoring.credit-window-seconds`, else nobody. Unowned damage (a PIG, a collision, the sector boundary, an ownerless mine) deliberately does NOT clear the stamp — shoving a wounded foe into a rock still credits the shooter — and a shield-only hit doesn't stamp at all. Allegiance loss semantics: destroying a pilot's COMBAT SHIP is an EJECTION for them (they fly out in a pod), destroying the POD is a DEATH, so EJ ≥ D; a pod that docks or is rescued is neither. A pod nobody picks up within `pod-lifetime-seconds` (200) is lost too (`Simulation.StepLifeSupport`), and its pilot is warned a minute ahead. Scoring runs only while `Phase == Active`.
- **Frequency:** Domain-specific
- **Key Files:**
  - `server/Sim/Simulation.cs` — `ApplyDamage` stamp seam, `PendingShot.AttackerClientId`, `MissileSim/MineFieldSim.OwnerClientId`, `ApplyBaseDamage` base-kill credit
  - `server/Sim/Simulation.Scoring.cs` — `PilotStats` ledger, `CreditedKiller`, `ScoreDeath`, `AddPoints`, `ResetMatchStats`, `ClearMatchResult`, `MigrateStats`
  - `server/Content/core/world.yaml` — the `scoring:` weight block
  - `tests/ScoreboardTest` — credit window, unowned damage, reclaim/leaver, garrison kill, Σ-points invariant
- **Related:** [[Scoreboard]], [[MsgMatchStats]], [[World Tuning Blocks]], [[Shield]]
- **Notes:** Team score is exactly Σ its pilots' points — `AddPoints` is the only writer of `TeamState.Score`. A reconnect reclaim remaps to a NEW client id, so the ledger row migrates with it. Bases are POINTS, not kills.

---

## Content Pipeline & Game Data

### YAML Content Pipeline
Server-driven content authoring: gameplay/balance values (hulls, weapons, techs, factions) live in YAML files, compiled to binary defs, streamed to clients at runtime.
- **Frequency:** Very common
- **Key Files:**
  - `server/Content/core/` — all content YAML (*.yaml)
  - `factions/src/Allegiance.Factions/` — content model classes and serialization
  - `server/Content/ContentLoader.cs` — boot-time loading
  - `shared/ContentValidator.cs` — YAML→defs consistency checks
  - `shared/Net/Messages.cs` (`DefsMessage`) + the `[WireRecord]` def classes in `shared/Defs.cs` — the MsgDefs wire format (generated codec)
  - `client/scripts/DefRegistry.cs` — client-side def subscription and caching
- **Related:** [[Def]], [[Protocol.MsgDefs]], [[Tech Tree]], [[World Tuning Blocks]]
- **Notes:** Patchless runtime streaming; no client fallback (client holds authority until defs load)

### World Tuning Blocks
Server-side sim tuning authored in the standalone `server/Content/core/world.yaml` (NOT part of the factions bundle manifest; loaded by `WorldLoader`, overridable via `SIM_WORLD`/`--world`) — `ai:` (PIG drone difficulty/behavior **plus the server-side navigation knobs**: `brake-margin`/`arrival-band-mult` shared by every approach leg, and the full autopilot docking maneuver — `dock-standoff`/`clearance`/`creep-throttle`/`hull-margin`/`los-slack`/`detour-step-rad`/`capture`/`outer-standoff`/`axis-slop`/`descent-margin`/`descent-max-throttle`/`capture-speed-sq`/`roll-gain`/`facing-dot`/`roll-tol`), `combat:` (crash and mine damage, kill bonus, boundary hazard, breakable rocks), `mechanics:` (gates/docking/pods/economy/match flow), `seeding:` (asteroid field/belt shapes + base placement), `mining:` (harvest/ore economy), `constructor:` (base-builder creep speeds/standoff/embed/dwell), `build:` (per-garrison build-queue parallel/queue limits), `scoring:` (per-pilot kill/loss point weights + the kill-credit window), `ripcord:` (countdown, target multipliers, arrival spacing, drift; its `min-distance` is the one value here that IS streamed), `salvage:` (wreck drop chance/drone opt-out, eject speed + drag/rest, item + pickup radii, restitution, lifetime, per-sector cap), plus root radar-signature knobs (`aleph-radar-signature`/`rock-radar-signature`, the `boost/shield/dust-signature-mult` fog multipliers, and the `signature-min/max-mult` rails). Every key optional; omitted keys keep stock values (the shared classes' field initializers). Not streamed (except `ripcord.min-distance`) — no protocol impact.
- **Frequency:** Common (any sim-balance sweep)
- **Key Files:**
  - `server/Content/core/world.yaml` — authored values (stock = documented defaults); standalone, not a manifest fragment
  - `factions/src/Allegiance.Factions/Model/RuntimeData.cs` — AiTuning/CombatTuning/MechanicsTuning/SeedingTuning records (nullable = "unauthored")
  - `shared/Defs.cs` — WorldAiTuning/WorldCombatTuning/WorldMechanicsTuning/WorldSeedingTuning (initializers = stock)
  - `server/Content/WorldLoader.cs` — WorldDef DTOs + Load/Project override-or-stock resolve
  - `server/Sim/Simulation.Pig.cs` — InitPigTuning (seconds→ticks conversion)
- **Related:** [[YAML Content Pipeline]], [[PigBrain]], [[WorldConfig]]
- **Notes:** Durations authored in seconds, converted at TickHz; the most sides stays compile-time (`Wire.MaxTeams` — engine limit, not a knob)

### Def (Definition)
Compiled gameplay constant: hull stats, weapon stats, tech gating, prices, etc. Streamed from server to clients via MsgDefs.
- **Frequency:** Very common
- **Key Files:**
  - `shared/Defs.cs` — core def table registry and subscriptions
  - `client/scripts/DefRegistry.cs` — client caching and subscription logic
  - `server/Net/Frames.cs` (`Defs`) — MsgDefs fill; layout = `shared/Net/Messages.cs` `DefsMessage`
- **Related:** [[YAML Content Pipeline]], [[Tech Tree]], [[Hull]], [[Weapon]]
- **Notes:** Immutable after server boot; clients guard all gameplay until defs load

### Hull
Playable ship chassis with base stats (armor, speed, turn-rate) and hardpoints for weapons/payloads.
- **Frequency:** Very common
- **Key Files:**
  - `factions/src/Allegiance.Factions/Model/Hull.cs` — hull data model
  - `server/Content/core/*.yaml` — hull definitions per faction
  - `client/scripts/ShipController.cs` — hull selection UI
  - `tools/ship-gen/` — modular hull generation from YAML parts
- **Related:** [[Weapon]], [[Payload]], [[Docking]], [[Hardpoint]]
- **Notes:** Immutable after game start; hulls can share a GLB (and so its hardpoints and collision shape) and differ by [[Model Paint]]. A `model-pose` folds the parts of a shared mesh into another stance when it is drawn (`shared/ModelPoses.cs`: the Gunship is a Bomber with its rack pods folded up); the hull still collides as modelled. `magazine-capacity` caps the MASS of missiles a hull's rack holds, below the rack's own rounds (`ShipClassDef.MagazineOf`: 2 torpedoes on a Fighter/Bomber).

### Model Paint
An RGBA texture blended over a ship or base GLB's base color, so two hulls, or two tiers of a base, can share one mesh and look different. A hull or station opts in with `paint: <name>` in YAML (`ShipClassDef.Paint` / `BaseDef.Paint`, streamed). The client loads `assets/ships/paint/<name>.png` or `assets/bases/paint/<name>.png`; a mesh with several textured materials takes one file each, `<name>.<material>.png` (the garrison: `.garrison-structure` and `.garrison-flight`). The PNG uses the mesh's own UVs and its alpha is the coverage. The Adv Fighter is the Enh Fighter mesh plus paint; no base wears one yet.
- **Frequency:** Domain-specific (ship and base art)
- **Key Files:**
  - `client/scripts/ModelPaint.cs` — applies or swaps the layer, using shared material copies
  - `client/scripts/world/BaseRenderer.cs` — repaints a base in place when it upgrades
  - `client/scripts/BaseDestruction.cs` — `BaseWreck` carries the paint into the wreck
  - `client/assets/ships/paint/` — the paint PNGs, committed with their `.import` settings
- **Related:** [[Hull]], [[Hardpoint]]
- **Notes:** Untextured surfaces (glass, engine glow, trim) are never painted; roughness, metal and normals stay the mesh's own. Preview a base's paint with `FxShowcase --fx=base --fx-model=… --fx-paint=…`

### Hardpoint
Mount point on a hull/base: weapon muzzle, engine nozzle, nav light, turret, docking entrance/exit, cockpit eye. The GLB mesh's `HP_<Kind>_<Index>` empty nodes (local +Z = forward) are the AUTHORITATIVE inventory and geometry; YAML `hardpoints:` entries only bind weapon-ids and override pos/dir when `off-*`/`dir-*` are explicitly authored. An unbound mesh Weapon node that no YAML entry binds or types streams as `NonMountable` (`HardpointDef.NoWeapon`, hidden — not a loadout slot); author a `mount:` entry (no `weapon-id`) to expose it as an empty assignable mount. Every Weapon mount carries a MOUNT TYPE (`WeaponMountKind` any/gun/missile/non-mountable, streamed): authored via `mount:` in YAML or derived from the bound weapon (gun→gun, rack→missile, unauthored empty→non-mountable) — and may list which kinds of gun or rack it takes ([[Mount Family]]). The hangar and `ResolveLoadout` both ask `HardpointDef.Takes`.
- **Frequency:** Very common
- **Key Files:**
  - `server/Content/HardpointGeometryMerge.cs` — the mesh→def merge pass (in ContentLoader.Load)
  - `shared/Collision/GlbReader.cs` — HP_ node extraction (pos + world +Z forward)
  - `shared/Defs.cs` — `HardpointDef` / `HardpointKind` / `NoWeapon` sentinel
  - `docs/GLB-AND-HARDPOINT-FORMAT.md` — the full contract
  - `.claude/skills/hardpoints/` — inspection tool (dumps a GLB's HP_ nodes, authored + world units)
- **Related:** [[Hull]], [[Weapon]], [[Def (Definition)]], [[Docking]]
- **Notes:** World scale = model-length / mesh longest axis (bases: radius*2); YAML weapon order stays at the list head so barrel spread-seed indices are stable; `HP_Cockpit_0` comes from the mesh on newer hulls (scout, interceptor, bomber, miner, constructor, pod) and from YAML on the rest

### Weapon
Armament with barrel, fire-rate, projectile type, and damage tuning.
- **Frequency:** Very common
- **Key Files:**
  - `factions/src/Allegiance.Factions/Model/Parts/Weapon.cs` — weapon model
  - `server/Content/core/*.yaml` — weapon definitions
  - `client/scripts/WorldRenderer.cs` (`SpawnBoltFor`), `PredictionController.cs`, `shared/FireCadence.cs` — client firing/cadence seams (HUD panel = `client/scripts/WeaponsPanel.cs`)
  - `shared/FlightModel.cs` — barrel velocity and spread calculations
- **Related:** [[Hull]], [[Projectile]], [[Blast Radius]]
- **Notes:** Barrel-seed alignment: author weapon racks AFTER guns in YAML for consistent spawn positions

### Payload
Cargo, expendables, or equipment slot on a hull (e.g., missiles, chaff, fuel pods).
- **Frequency:** Common
- **Key Files:**
  - `factions/src/Allegiance.Factions/Model/Parts/Launcher.cs`, `Model/Expendables/` — payload/cargo models
  - `server/Content/core/*.yaml` — payload definitions
  - `client/scripts/ui/LoadoutState.cs`, `client/scripts/ui/ShipLoadout.cs` — loadout UI
- **Related:** [[Hull]], [[Missile]], [[Chaff]], [[Expendables]]
- **Notes:** Consumable slots track ammo; non-consumable payloads are always active

### Expendables
Single-use consumables (missiles, chaff, fuel boost) with limited ammo count.
- **Frequency:** Common
- **Key Files:**
  - `factions/src/Allegiance.Factions/Model/Expendables/` — all expendable types
  - `server/Sim/Simulation.cs` — expendable consumption and effect logic
- **Related:** [[Missile]], [[Chaff]], [[Payload]]
- **Notes:** Ammo tied to player ship; respawn restocks loadout

### Tech Tree
Unlock progression system: techs gate hull/weapon/payload availability; advancing development lines unlocks tiers.
- **Frequency:** Very common
- **Key Files:**
  - `server/Content/core/*.yaml` — tech tree structure
  - `factions/src/Allegiance.Factions/Resolution/TechResolver.cs` — tech unlock logic
  - `shared/Defs.cs` — tech table registry
- **Related:** [[YAML Content Pipeline]], [[Def]], [[Hull]], [[Weapon]]
- **Notes:** Server-side gates available items; clients only render unlocked techs; tech data is a def

---

### Tech Paths / Research
The team investment tree: a commander spends credits at a friendly base to research a YAML-authored
**development** over wall-clock time; on completion the whole team gains its granted **techs** and
**capabilities**, and the unlock set re-resolves mid-match (e.g. the bomber unlocks once
`heavy-ordnance` is researched). Per-base research runs in configurable slots plus one on-deck queue
slot; credits deduct at start and at queue-reservation; cancel refunds 100%. State encodes
startTick+duration — the client derives live progress from ServerTick.
What a team has finished is kept in its own right (`TeamState.CompletedDevs`, streamed as
`TeamStateRecord.CompletedDevs`), not read off the owned techs. That is what lets a **stat boost** (the
ENHANCEMENTS group: `attributes:`, not `tech-only`) count although its second tier grants no tech, and
keeps it from being bought twice.
**Research is scoped per base FAMILY:** a development is researched at the base family whose
tech/capability unlocks it — guns/missiles at the Supremacy, the starter lines (Mini-Gun/Mine/
Counter/Nanite/Bomber, gated only on `base`) at the Garrison, single-scope upgrades at their
from-type base. A base family = a root base type + every tier reachable through its
`SuccessorBaseTypeId` chain (Garrison↔Garrison Str, Supremacy↔Adv Supremacy, …). The home family is
**derived** (no authored field, no wire change) from `StationCatalogDef.GrantedTechIdx` + the
successor chains + the existing `UpgradeFromType`/`TriggeredUpgrades` derivation. The client
lists all families of the side ([[Investments]]) and sends each order to a base that can take it; the sim's `ResearchOpStart` rejects a non-upgrade
development started at the wrong family (mirrored derivation — keep the two in sync).
- **Frequency:** Common
- **Key Files:**
  - `server/Sim/Simulation.Research.cs` — the sim engine (enqueue/step/complete, on-deck promotion)
  - `server/Content/core/techs.yaml`, `developments.yaml` — the authored tech + development catalog
  - `client/scripts/ui/Investments.cs` — what a side can research and at which base; `InvestmentView.cs` — how it looks
  - `shared/Net/Wire.cs`, `server/Net/Protocol.cs`, `client/scripts/GameNetClient.cs` — `MsgResearch` (13, c→s: start/queue/cancel) + `MsgResearchState` (24, s→c: per-team live progress)
- **Related:** [[Tech Tree]], [[YAML Content Pipeline]], [[Def]], [[Investments]]
- **Notes:** Client status is derived from streamed data only (owned techs/caps + per-base research),
  never baked; non-commanders see a disabled affordance. The hub drops every gameplay frame a connection sends after its MsgBye (a quitting client's world reset pops the hangar, whose teardown would otherwise retract the crew advertisement and dissolve the crew before the leave drains). Protocol v36 introduced the wire.

---

### Team Attribute Vector (`TeamStateRecord.Attributes`)
The team-wide stat multipliers (Allegiance's `GameAttribute`s) and how they reach both the sim and the CLIENT.
`Simulation.RecomputeTeamAttributes` resolves faction base × completed developments into
`World.TeamAttr` at match start and on every research completion. `TeamStateRecord.Attributes` streams
only the NON-NEUTRAL entries (`AttrMod[]`, sorted by attribute byte, != 1.0), exact f32, on the low-rate
team-state stream. Every effective value is then computed by ONE shared function on both peers, off
the SAME bits — the client is never guessing a multiplier from local defs.

| Attribute | What it multiplies | Rule |
| --- | --- | --- |
| MaxSpeed, Thrust, TurnRate, TurnTorque | the flight profile (Thrust: engine and afterburner) | `FlightBoost` into `ShipStats.FromDef` |
| MaxArmorShip, MaxArmorStation | full hull; hulls in play keep their fraction when it changes | `HullFor` / `DefRegistry.MaxHull`, `BaseMaxHealthOf` |
| MaxShieldStation, ShieldRegenerationStation, ArmorRegenerationStation | full station shield (kept in proportion when it changes), and how fast stations mend | `BaseMaxShieldOf`, `StationStep` ([[Station Shields, Repair & Capture]]) |
| MaxShieldShip, ShieldRegenerationShip, MaxEnergy | the ship's pools | [[Shield]], [[Energy Pool]] |
| AmmoSpeed, EnergyLifespan | shot speed of ammo guns, shot life or beam length of energy guns: both mean range | `WeaponRules.Boosted`, via `TeamGun` on each side |
| GunDamage, MissileDamage, MissileTurnRate | damage, seeker turn rate | server |
| ScanRange | sight of ships, stations and probes | server ([[Fog of War]]) |
| Signature | DIVIDES how far off the team's ships, stations, probes and mines are seen: above 1 = stealthier | server ([[Radar Signature (dynamic pipeline)]]) |
| MiningRate, MiningYield, MiningCapacity | harvest speed, credits per load, hold size | server |
| RipcordTime | DIVIDES the countdown | `WorldRipcordTuning.DelaySeconds` |

Not read by anything yet: DevelopmentCost / DevelopmentTime.
- **Frequency:** Domain-specific (streams only while a team owns a non-neutral attribute)
- **Key Files:**
  - `shared/Net/Records.cs` — `TeamStateRecord.Attributes` (`AttrMod[]`, required — an array element, not `[WireOptional]`)
  - `server/Sim/Simulation.cs` — `RecomputeTeamAttributes`, `ApplyTeamAttributes` (brings the ships and stations in play up to a change), `TeamAttr(team, attribute)` (the live read everything traces to)
  - `server/Net/Frames.cs` — fills the team-state row's `Attributes` tail
  - `client/scripts/world/TeamStateStore.cs` — `TeamAttr(team, attr)`, `FlightBoostOf(team)`, `HasAttributes(team)`, the wire-byte consts (`Attr…`)
  - `shared/Defs.cs` — `AttrMod`; the factions model's `GameAttribute` enum (APPEND-ONLY — the wire byte IS the list index)
  - `tests/TeamBoostTest` — what each multiplier does in the sim; `tests/TeamStateStoreTest` — the client store
- **Related:** [[Tech Paths / Research]], [[Equipment (per-ship slots)]], [[Shield]], [[Energy Pool]]
- **Notes:** `TeamStateStore.HasAttributes(team)` gates the client's own-ship flight and resource
  prediction: it waits for the first attribute frame rather than assuming 1.0 neutral, since a guessed
  multiplier would fly a different ship than the server's (or gate shots the server allows) until corrected.

---

### Investments
Everything a side can spend credits on, in one list: bases (by constructor drone), miners and other drones under **Construction**,
and the research of each [[Tech Paths / Research]] family. The same list shows in the hangar's Build and Research pages and,
over the flight view, in the Investment panel (key 1). An entry is open, running, next in line, blocked with the reason, or
finished; what a side can't have yet because of a missing tech, or a base whose kind of asteroid nobody has found, is hidden
unless "Show locked" is on. A family's research shows only while the side has a base of that family. The commander's order goes
to the picked base if that can take it, and else to the one of ours that can take it soonest.
- **Frequency:** Common
- **Key Files:**
  - `client/scripts/ui/Investments.cs` — reads the lists from the game and sends the orders (`SendBuildConstructor`, `SendBuyMiner`, research)
  - `client/scripts/ui/InvestmentView.cs`, `InvestmentPanel.cs` — the list, the details and the panel over the flight view
  - `client/scripts/ui/InvestmentLook.cs` — the word, the model or the icon that says what kind of thing an entry is
  - `server/Content/core/stations.yaml` — the station catalog; `shared/Defs.cs` — `StationCatalogDef` (streamed in `MsgDefs`)
- **Related:** [[Constructor (AI base-builder drone) & per-type Bases]], [[Miner (AI ore drone)]], [[Drone Catalog]], [[Tech Paths / Research]], [[YAML Content Pipeline]], [[Def]]
---

## Networking & Protocol

### Protocol
Binary wire format with quantized/compressed snapshots, separate missile stride, WebRTC/WebSocket dual transport.
- **Frequency:** Very common
- **Key Files:**
  - `shared/Net/Messages.cs` / `Records.cs` — message definitions (generated codecs); `server/Net/Frames.cs` — fills; `server/Net/Protocol.cs` — byte facade (ids/sizes/`Build*`)
  - `client/scripts/GameNetClient.cs` — deserialization and state application
  - `shared/WireQuant.cs` — quantization (f16 compression)
- **Related:** [[MsgSnapshot]], [[MsgMissiles]], [[WebRTC]], [[Server Notice]]
- **Notes:** Little-endian, delta-encoded snapshots; missiles in separate MsgMissiles (never extend MsgSnapshot)

### MsgSnapshot
Quantized world state: player positions, rotations, velocities, health, weapons state.
- **Frequency:** Very common
- **Key Files:**
  - `shared/Net/Messages.cs` (`SnapshotMessage`) + `Records.cs` (`ShipRecord`) — MsgSnapshot structure; `server/Net/ClientHub.cs` assembles the body from pre-serialized record slices
  - `client/scripts/GameNetClient.cs` — snapshot application and reconciliation
  - `server/Sim/Simulation.cs` — snapshot generation per SimTick
- **Related:** [[Protocol]], [[WireQuant]], [[AOI]]
- **Notes:** Sent once per SimTick to clients within AOI; quantized positions use f16

### MsgMissiles
Separate protocol message for active missiles; never packed into ship snapshots.
- **Frequency:** Common
- **Key Files:**
  - `shared/Net/Messages.cs` (`MissilesMessage`) + `Records.cs` (`MissileRecord`) — MsgMissiles structure
  - `client/scripts/GameNetClient.cs` — missile state application
  - `server/Sim/Simulation.cs` — missile lifecycle updates
- **Related:** [[Missile]], [[MsgSnapshot]], [[Protocol]]
- **Notes:** Proto v15: separate stride prevents missile data bloat; missiles sent per-missile once per tick

### MsgSalvage / MsgSalvageGone
The wreck-salvage pair (ids 30 and 31, proto v39). `MsgSalvage` is `u16 anchorSector | u8 count |
count × 29-B record` (`u64 id | u8 kind | u32 itemId | u8 count | u8 team | 3× i16 sector-local pos |
3× f16 vel | u16 ticksLeft`) — the minefield cadence exactly: sent when THAT sector's change set fired,
on the coarse keepalive, or when the client's anchor sector changes (`Client.LastSalvageAnchor`); the
records are the whole truth for that sector, so the client prunes by omission and an empty frame is how
a removal propagates. `MsgSalvageGone` (26 B: `u64 id | u8 reason | u16 sector | 3× i16 pos | u64
byShipId`) is a RELIABLE broadcast because reason 2 (picked up, `byShipId` = the collector) is the only
authority for the collect FX and the owner's `SALVAGED …` banner — the omission reconcile cannot tell a
pickup from an expiry (reason 0) or match cleanup (reason 1); an unknown id no-ops.
- **Frequency:** Domain-specific
- **Key Files:**
  - `server/Net/Protocol.cs` — `MsgSalvage`/`MsgSalvageGone`, `SalvageRecordSize`, `WriteSalvage`, `BuildSalvageGone`
  - `server/Net/ClientHub.cs` — `BuildSalvageFor`, `SalvageVisFor` (per-team fog cache), the anchor-gated send site
  - `client/scripts/net/FrameApplier.cs` — `ApplySalvage` (upsert + prune-all) / `ApplySalvageGone`
  - `tests/SalvageTest` — wire round-trip + the hub streaming/fog/prune cases
- **Related:** [[Salvage (dropped items)]], [[Minefield]], [[Fog of War (Team Vision)]], [[Protocol]]
- **Notes:** Per-SECTOR change set — a wreck in sector A must not re-stream sector B every tick. Fog on,
  an item streams only while `IsPointVisibleToTeam` holds for its point (no owner privilege). `MsgShipLoadout`
  (28) also carries the hold tail (v40: `u8 nHold`, then `u8 kind | u32 itemId | u8 count`) so the owner sees what is in it, then the ready ticks
  and the guns that are off ([[In-flight inventory]]).

### MsgMatchStats
The match scoreboard ledger (id 29, proto v37): `u8 nPilots`, then per pilot `i32 clientId | str name | u8 team | u8 flags (bit0 = connected) | u16 kills | u16 deaths | u16 ejects | i32 points`, then `u8 nTeams` × `u8 team | u8 garrisonsDestroyed | u8 outpostsDestroyed | u8 basesCaptured`. Full table keyed by client id (never reconcile-by-omission), broadcast RELIABLE and only when the ledger changes. Name+team ride the frame rather than being joined against the lobby roster because a disconnect drops both server-side and a leaver must stay on the board. PTS is signed (a penalty weight can push a pilot negative); a team's SCORE is deliberately absent — it is exactly Σ its pilots' points and already rides MsgTeamState.
- **Frequency:** Domain-specific
- **Key Files:**
  - `server/Net/Protocol.cs` — `MsgMatchStats`, `StatsEntry`, `BuildMatchStats`
  - `server/Net/ClientHub.cs` — `_pilotIdentity` memo (leavers), `BroadcastMatchStats` + its call sites
  - `client/scripts/GameNetClient.cs` — `ApplyMatchStats` reader + `MatchStatsChanged`
  - `client/scripts/world/MatchStatsStore.cs` — the client ledger (filter/aggregate/sort); `tests/MatchStatsStoreTest`
- **Related:** [[Scoreboard]], [[Kill Credit]], [[Protocol]], [[Lobby]]
- **Notes:** The ledger persists across a match ending (so the post-match board and the lobby roster keep reading it) and is cleared server-side only by `StartMatch` or by the empty-server recycle (`Simulation.ClearMatchResult`, run by the sim loop after the reset report, so a later joiner never inherits the last match's board or team scores); client-side only by a world rebuild. No dotnet suite loads the Godot client, so a writer↔reader field-order bug only shows at runtime — smoke a change with `--autofly`.

### MsgKill
Who shot down whom (id 53): the pilots by connection id, or -1 for a ship without one, with their team and hull; `KillerTeam` is
`Wire.NoTeam` when no ship did it (a collision, the sector's edge). Sent reliably to everybody whenever a pilot is on either end of it.
- **Frequency:** Domain-specific
- **Key Files:**
  - `shared/Net/Messages.cs` — `KillMessage`; `server/Sim/Simulation.Scoring.cs` — `ReportKill`
  - `client/scripts/ui/MatchFeed.cs` — the line for each, "You were killed by …", and the score when it changes
- **Related:** [[Kill Credit]], [[MsgMatchStats]]

### WireQuant (Wire Quantization)
Half-precision (f16) floating-point compression for network transmission of velocities, power levels, and health.
- **Frequency:** Common
- **Key Files:**
  - `shared/WireQuant.cs` — f16 encoding/decoding
  - `server/Net/Protocol.cs` — applied to position/velocity in MsgSnapshot
- **Related:** [[MsgSnapshot]], [[Protocol]]
- **Notes:** Trades ~1.5% accuracy for 50% bandwidth savings; safe for physics/visuals

### WebRTC
Peer-to-peer data channel transport; preferred over WebSocket for lower latency and direct connectivity.
- **Frequency:** Very common
- **Key Files:**
  - `server/Net/WebRtcListener.cs` — server-side WebRTC peer handler
  - `client/scripts/GameNetClient.cs` — client WebRTC data channel logic
  - `public-lobby/Signaling.cs` — SDP offer/answer relay
  - `shared/Net/WebRtcSdp.cs` — SDP parsing
- **Related:** [[DIRECT-FIRST]], [[Public Lobby]], [[Signaling]]
- **Notes:** Dual WS/WebRTC; DIRECT-FIRST: answerer ondatachannel fires already-open, attach onmessage early or Hello drops

### DIRECT-FIRST
Reachability probe strategy: attempt direct P2P connection first; only fall back to relay if P2P fails.
- **Frequency:** Common
- **Key Files:**
  - `public-lobby/ReachabilityProbe.cs` — STUN probing logic
  - `public-lobby/Signaling.cs` — fallback routing
  - `server/Net/WebRtcListener.cs` — direct accept handling
- **Related:** [[WebRTC]], [[Public Lobby]]
- **Notes:** NO TURN server; reintroducing TURN would add latency and cost

### Join Token
Short-lived (60s), single-use ES256 JWT the public lobby issues to a signed-in player for ONE listing (`aud` = listing id, `sub` = player id, `points` = the player's ladder points); verified offline by the game server against the lobby's JWKS. Anonymous joins carry none.
- **Frequency:** Common
- **Key Files:**
  - public lobby: `public-lobby/` — issuer (WP1.3)
  - game server: `server/Net/JoinTokenVerifier.cs` — offline JWKS verification (WP2.2, pending)
- **Related:** [[MsgWelcome]], [[Team]], [[Public Lobby]]
- **Notes:** See `public-lobby/CONTEXT.md` ("Join Token") for full language; replaces the old STDB-era HMAC-SHA256 derivation (`shared/JoinTokens.cs`), removed in WP0.4 — that file now holds only the constant-time compare used by the connect-time shared-secret authenticator

### MsgWelcome
Handshake message from server to client: assigns player ID, initial ship, world state snapshot, reconnect token.
- **Frequency:** Common
- **Key Files:**
  - `shared/Net/Messages.cs` (`WelcomeMessage`) + the `*Static` records in `Records.cs` — MsgWelcome structure; `server/Net/Frames.cs` (`Welcome`) — the fog-gated fill
  - `client/scripts/GameNetClient.cs` — welcome handler and world rebuild
  - `server/Net/ClientHub.cs` — welcome generation
- **Related:** [[Reconnect Grace]], [[MsgSnapshot]]
- **Notes:** Triggers client world rebuild; reconnect token valid for 5s (ship held server-side during grace period)

### Reconnect Grace
5-second window after disconnect: server holds dropped ship state; client can reconnect and resume without respawn.
- **Frequency:** Common
- **Key Files:**
  - `server/Net/ClientHub.cs` — reconnect token validation and ship reclaim
  - `client/scripts/GameNetClient.cs` — reconnect logic
  - `server/Net/Lobby.cs` — ship state caching
- **Related:** [[MsgWelcome]], [[Join Token]]
- **Notes:** Proto v9+; voluntary leave must send MsgBye to release ship immediately. Only an UNREQUESTED drop auto-reconnects: `GameNetClient.Disconnect` retires the connect seq, so a link the client hung up on itself (Leave, quit to desktop) reports nothing, and a quit is terminal in `ConnectionManager` — tearing a WebRTC peer connection down fires the same close events a dropped one does.

---

## Client Rendering & UI

### Client Prediction
Client-side extrapolation of ship state between server snapshots to reduce perceived latency. The predicted local ship also resolves collisions each tick: against the sector's static hulls (`CollisionWorld` — same GLB bytes → bit-identical hulls) AND against the other ships it can see (`Collide.ShipShipContact` + `ResolveShipsLocal`, the shared kernel behind the server's ship-ship Pass C, applying only the LOCAL ship's mass-weighted impulse/push-out share against each remote's interpolated pose).
- **Frequency:** Very common
- **Key Files:**
  - `client/scripts/PredictionController.cs` — prediction state and reconciliation
  - `client/scripts/RemoteShip.cs` — remote ship interpolation (consumes [[MotionInterpolator]])
  - `client/scripts/CollisionWorld.cs` — client mirror of the server's static + per-class ship hulls
  - `shared/Collision/Collide.cs` — `ShipShipContact` / `ResolveShipsLocal` (one kernel, both peers)
  - `client/scripts/WorldRenderer.cs` — frame rendering + `ShipObstacles` provider
- **Related:** [[Flight Model]], [[Held-Input Replay]], [[MsgSnapshot]], [[MotionInterpolator]]
- **Notes:** Never blocks authority; server snapshot always wins. Remote poses lag by the interp delay, so a hard ship bump may still reconcile — the spring absorbs it; the win is never visibly interpenetrating another ship.

### Collision Sidecar (`.glb.simmodel`)
A GLB's BUILT collision model — merged hull planes, hardpoints and compound `COL_` sub-hulls — stored beside it as `<name>.glb.simmodel` in the shared `.simmodel` format. It is the ONLY collision data a packaged client has: Godot's exporter replaces an imported `.glb` by its imported scene (only importer `keep` ships the raw file), so the bytes `SimModel.FromGlb` needs are never in a package. The sidecar stores the face planes `ConvexHull.Build` produced, float for float, so a decoded model resolves contacts bit-identically to one built from the GLB — and to the server, whose own hull cache is the same format (for the same GLB bytes the two files are byte-identical; a packaged server's GLBs are stripped by `tools/glb-geometry`, so there only the key differs).
- **Frequency:** Domain-specific (packaging / prediction parity)
- **Key Files:**
  - `shared/Collision/SimModelCodec.cs` — the byte format (`Write` / `TryRead` / `KeyHash`; key = SHA-256 of the GLB + a non-identity pre-rotation)
  - `tools/collision-sidecars/` — the generator (folder → pre-rotation table: bases get `CollisionConfig.BaseModelRotation`); run by `package-clients.ps1` / `export-clients.ps1` before the Godot export
  - `client/export_presets.cfg` — `include_filter="*.simmodel"` (an unknown extension ships as a plain file); `client/.gitignore` — generated, never tracked
  - `client/scripts/CollisionModels.cs` — `FromSidecar` / `FromRaw`: a package reads the sidecar; a run from source reads the raw `.glb` (the truth on disk — a sidecar there may predate an edit)
  - `server/Assets/SimModel.cs` — `SimModelCache`, the same codec as a disk cache; `tests/CollisionTest` — bit-exact round trip over every collidable GLB
- **Related:** [[Collision Model Fault]], [[Asset Verification (`--verify-assets`)]], [[Compound Base Hull (COL_ parts)]], [[Client Prediction]]
- **Notes:** `SA_COLLISION_SIDECARS=only` makes a run from source load models the way a package does (fly the shipped path, or `--verify-assets` the sidecars, without exporting). ~270 KiB for all 31 models, against 193 MB of raw GLBs that are 83% embedded textures.


### Hull Cache Stamp (`.simmodel.stamp`)
A small text file beside each server `.simmodel` remembering its key together with the GLB's size, modified time and pre-rotation. While those match, `SimModelCache.Load` uses the remembered key and never opens the GLB, so boot and every match start skip reading 185 MB of models, which a container host would otherwise bill as memory through the page cache.
- **Frequency:** Domain-specific (server boot / hosting cost)
- **Key Files:**
  - `server/Assets/SimModel.cs` — `SimModelCache` (`StampOf`, `TryReadStamped`, `WriteStamp`); anything else falls back to the full [[Collision Sidecar (`.glb.simmodel`)]] content hash
  - `server/Program.cs` — `--pregen-assets` bakes every base, ship and asteroid, with stamps, into the image
  - `tests/ContentTest` — the "hull cache" section
- **Related:** [[Collision Sidecar (`.glb.simmodel`)]], [[Dormant Sim Loop]]
- **Notes:** An edit that keeps both the size and the modified time exactly the same goes unnoticed. The model file itself is still validated by the codec, so a stale or damaged stamp is only a miss.

### Collision Model Fault
A collision model the client could NOT build for a GLB (`CollisionModels.Load` returned null: neither its [[Collision Sidecar (`.glb.simmodel`)]] nor its raw `.glb` is readable, the sidecar does not decode, the hull build threw, or the geometry is degenerate). Nothing crashes — the caller stands a sphere in for the body — and that is the danger: the server still resolves the real hull, so every contact near that body is a mispredict and a reconcile. A base is the worst case (`BaseSphere` of the def radius with no docking doors: the ship LAUNCHES inside it). A fault is therefore never quiet: an `ERROR` in the log per model, a standing Danger `AlertBox` on the server browser (the whole ledger, before anyone joins), and — for a **fielded** fault, a model the SERVER actually put in this match — a standing alert on the flight HUD.
- **Frequency:** Rare (it means a broken build or install)
- **Key Files:**
  - `client/scripts/CollisionModels.cs` — the ONE loader + cache + fault ledger (`Faults`, `FieldedFaults`, polled by `Version`; written from `AssetPreloader`'s worker, so no events)
  - `client/scripts/CollisionWorld.cs` — `Fielded(…)` at each sphere fallback (base / named asteroid variant / ship hull)
  - `client/scripts/ServerLobbyOverlay.cs`, `client/scripts/Hud.cs` — the two alerts
  - `client/scripts/AssetPreloader.cs` — `GlbsIn` skips ORPHANED `.import` sidecars when run from source (a gitignored sidecar outlives a deleted GLB; it is not a fault)
- **Related:** [[Client Prediction]], [[Compound Base Hull (COL_ parts)]], [[Collision Sidecar (`.glb.simmodel`)]], [[Asset Verification (`--verify-assets`)]]
- **Notes:** v0.0.13 and v0.0.14 shipped with EVERY model faulted: Godot's exporter replaces an imported `.glb` by its imported scene (only importer `keep` ships the raw file), so `include_filter="*.glb"` never put the bytes the reader needs into a package, and nothing else did either. It read as server lag. Collision sidecars are the fix; the fault reporting is what keeps it fixed. Test hook: `SA_FAULT_COLLISION_MODELS=all|<path fragment>[,…]` forces faults from a dev run (where the raw files are always readable) to see the alerts and the reconcile storm.

### MotionInterpolator
Reusable snapshot-smoothing engine for any server-controlled streamed entity (remote ships today; missiles etc. can adopt it). Samples are stamped on the server-tick timeline and rendered behind an adaptive delay sized to each entity's smoothed inter-arrival gap (full-rate ships ~100 ms, coarse-AOI ~1.5× their gap): cubic HERMITE interpolation between samples using the RAW wire velocities as tangents (an EMA-smoothed tangent lagged the heading on turns and bent every 50 ms segment — a constant ~0.15 u/frame kink at 150 u/s), bounded velocity/angular-velocity dead-reckoning past the newest sample, and error-blend correction (a late authoritative sample glides in over ~100 ms instead of snapping; a teleport-sized error snaps). It owns NO clock: `Evaluate(serverNowMs)` takes the client-wide [[Render Timeline]] and subtracts this entity's delay. The remote-ship jerk that survived every earlier smoothing pass was the clock and the wire, not the curve — see [[Render Timeline]] and the `tests/InterpTest` table.
- **Frequency:** Domain-specific
- **Key Files:**
  - `client/scripts/MotionInterpolator.cs` — the engine (Tunables, Push/Evaluate/Reset)
  - `client/scripts/RemoteShip.cs` — the ship-flavored consumer (flags/HUD/glow stay local)
  - `tests/InterpTest/` — offline harness: real interpolator + real wire quantizers + modelled clocks; the `current` rows are regression-gated, the `baseline` rows are the frozen pre-2026-09 path
  - `server/Net/ClientHub.cs` — AOI distance tiers + motion-based cadence promotion
- **Related:** [[Render Timeline]], [[Client Prediction]], [[AOI (Area of Interest)]], [[MsgSnapshot]]
- **Notes:** Wire velocity + LOCAL angular velocity (f16) ride every ship record; rotation extrapolation right-composes yaw→pitch→roll like `FlightModel.Step`. Ship records carry raw f32 position and a 20-bit smallest-three quaternion (`WireEnc.QuatFine`) because a remote hull renders straight off them: the old 0.25 u / 0.17° steps were a visible 30 Hz wobble up close.

### Render Timeline
The one playback clock every server-driven entity is rendered on (`MatchClock.RenderMs` / `ServerNowMs`). `RenderMs` advances once per frame by the frame delta Godot reports — under vsync with delta smoothing that is the display cadence, i.e. the instant the frame will be SHOWN — never by a raw `Time.GetTicksMsec()` read (integer ms, sampled whenever the CPU reaches a node: on a loaded machine that scheduling jitter rendered straight into remote ships as a per-frame kink of ~1.4 u at 150 u/s for 2 ms of jitter). `ServerNowMs` maps it onto the server tick axis through ONE offset observed per drained snapshot (`OnSnapshot(tick)` from `WorldRenderer.NetSetMatch`), seeded from the connect burst's freshest tick, converged fast during the first ~2 s (lobby) and thereafter rate-limited to ≤0.5 % so estimator motion can never be a step. The own ship already renders on the same delta-accumulated timeline (`ShipController` accumulator → `PredictionController.RenderAlpha`) and so do bolts (`Bolt._elapsed`), so the two-clocks split is gone. Relies on the frame delta being the presentation cadence, which Godot's delta smoothing (`application/run/delta_smoothing`, on by default) provides under vsync — `[interp-stats] delta_snap=NN%` reports whether that holds for a given run/display; with raw deltas the clock is exactly as jittery as the wall clock was (InterpTest `-raw` arms). Movie Maker mode (`--write-movie`/`--fixed-fps`) reports a fixed movie-time delta, so `WorldRenderer` feeds the clock measured wall time there instead.
- **Frequency:** Domain-specific
- **Key Files:**
  - `client/scripts/world/MatchClock.cs` — `RenderMs`, `ServerNowMs`, `Advance(delta, frame)`, `OnSnapshot(tick)`
  - `client/scripts/WorldRenderer.cs` — `_Process` advances it first in tree order; `NetSetMatch` observes
  - `client/scripts/RemoteShip.cs` — evaluates the interpolator at `ServerNowMs`
  - `client/scripts/InterpStats.cs` — `delta_snap` / `delta_med` diagnostics
- **Related:** [[MotionInterpolator]], [[Client Prediction]], [[SimTick]]
- **Notes:** Rule (unchanged, now enforced by design): camera-relative render timelines never read `GetTicksMsec/Usec`.

### WorldRenderer
Master 3D scene renderer: camera, world geometry, ships, projectiles, effects.
- **Frequency:** Very common
- **Key Files:**
  - `client/scripts/WorldRenderer.cs` — main rendering orchestrator
  - `client/scripts/CameraRig.cs` — camera control and follow logic
  - `client/scripts/ShipController.cs` — local player ship rendering
  - `client/scripts/RemoteShip.cs` — remote ship rendering
- **Related:** [[GLB]], [[Collision]], [[Client Prediction]]
- **Notes:** Uses Godot 4.6 .NET; GLB models imported per-hull

### Sector-Entrance Streaming (Time-Sliced Inserts & Prewarm)
How the client absorbs a heavy sector (dense belt + dust) without dropping frames as things appear. Welcome/MsgReveal rock rows are QUEUED, not inserted — `AsteroidRenderer.DrainInserts` spends a per-frame time budget (bigger pre-spawn and under the warp flash, small in open flight; a ~200-rock belt used to stall one frame ~0.5s). Dust is baked ONCE per sector, a slice per frame as sector rows stream, and `SectorEnvironment.ShowDust` just switches to it on entry. The outline points that cast shadows are cached per MESH, and `AssetPreloader` warms base/ship GLBs + SimModels + BVHs at boot so first-sight inserts don't cold-load.
- **Frequency:** Occasional
- **Key Files:**
  - `client/scripts/world/AsteroidRenderer.cs` — pending-row queue + `DrainInserts` budget drain
  - `client/scripts/SectorEnvironment.cs` — switches the sector's dust ([[Dust Volume]])
  - `client/scripts/world/EnvironmentRenderer.cs` — per-mesh occluder extremes cache, `WarmModelScene`
  - `client/scripts/AssetPreloader.cs` — boot-time GLB/SimModel/BVH warming (asteroids + bases + ships)
- **Related:** [[WorldRenderer]], [[Fog of War]], [[Per-Sector Environment (God Rays / Nebula / Dust Clouds)]]
- **Notes:** Queued rocks still honor MsgRockUpdate/MsgRockGone (rows mutate/drop in the queue); the warp settle window stays open while the drain runs, so the flash covers the streaming. `[perf]`-tagged threshold logs at these seams stay in the build for future spike attribution.

### Hangar Ring
The 3D room behind the docked screen's HANGAR tab. Hangar **bays** stand in a ring, 45 degrees apart, and all face its centre. The selected ship floats over the turning **plate** of a bay; picking another ship turns the camera to the next bay, whose doors open as it arrives while those of the bay it leaves close. Both ships keep turning meanwhile. A later ship in the list is to the right, an earlier one to the left. Only two bays exist and take turns: both are the same GLB, which holds every arm and loose part once, and a layout file says where they go in each of the four **versions** of a bay.
- **Frequency:** Occasional
- **Key Files:**
  - `client/scripts/ui/HangarRing.cs` — bays, doors, arms, lamps and the camera's path
  - `client/scripts/ui/HangarModel.cs` — loads the model and lets go of it; `Hud` decides when
  - `client/scripts/ui/LoadoutPreview.cs` — the view: input, zoom, mounts, and which place the ship is shown in (hangar, [[Yard View]], or the plain view when neither can be had)
  - `client/scripts/ui/ShipLoadout.Hangar.cs` — `HangarShade`, and the `--hangar-demo` steps that photograph it
  - `client/assets/hangar/ic_hangar.glb` + `ic_hangar.json` — the model, and the layout taken from the art repo's `manifest.json`; replace them together
- **Related:** [[Warm-Up (`RenderWarmup` / `MethodWarmup`)]], [[Hardpoint]]
- **Notes:** A corner pillar is made of two halves, one from each neighbouring bay. In the GLB the doors stand partly open and the loose parts lie under the floor, so a bay must be dressed before it is shown. The model is not kept in flight: its textures take about 150 MB of graphics memory. It loads in the background, which takes half a second, when the pilot comes within 400 units of a base of theirs or their ship is gone (after a death, behind the death cam), and goes again 700 units out. The room fades in from dark. Anything that keeps a reference to its meshes, materials or textures keeps them in memory, `--frame-probe` included.

### Yard View
What the HANGAR tab shows at a Shipyard or Drydock instead of the [[Hangar Ring]]: the ship out in the station's own model, under the sector's own sky, as an outside camera sees it. Hulls up to `ShipyardView.MaxHeldLength` hang in the crane, held by three of its arms while the fourth carries the camera; longer ones float in the bay, seen from the exit ring. Every camera sits on a piece of the yard. Picking another ship makes the picture break up, go dark and come back from another camera (the **cut**). A hull too long for the hangar is shown in a yard at any station.
- **Frequency:** Occasional
- **Key Files:**
  - `client/scripts/ui/ShipyardView.cs` — cameras, crane arms, where they take hold, light
  - `client/scripts/ui/CameraFeed.cs` — the camera picture (bent edges, grain, lines) and the cut
  - `client/assets/hangar/<station model>.json` — the shots, in the model's own metres; a station model without one has no yard
  - `client/scripts/Starscape.cs` — `BackdropOf`, a sector's sky for a viewport other than the main one
- **Related:** [[Hangar Ring]], [[Station Textures]], [[Hardpoint]]
- **Notes:** The arms find their grips by casting rays at the hull, so a new ship needs no data. Everything on the picture goes through `CameraFeed.ToScreen` / `ToPicture`, because the lens moves it. The sky is turned so that the sector's main cloud is behind the yard, and the light always comes from the same side.

### Warm-Up (`RenderWarmup` / `MethodWarmup`)
Doing the expensive "first time" work behind the menus instead of in the fight. The graphics driver compiles a pipeline the first time a shader+mesh mix is DRAWN and the frame waits for it; loading the model or the shader does not trigger that. `RenderWarmup` therefore plays one of everything a match can show (hulls, stations, rocks, blasts, shots, ripcord, gates) on a tiny hidden stage after `AssetPreloader` has loaded the models, and prepares the hangar's symbols and part pictures. `MethodWarmup` JIT-compiles the client's own methods on a background thread; a packaged game has them precompiled (ReadyToRun).
- **Frequency:** Occasional
- **Key Files:**
  - `client/scripts/RenderWarmup.cs` — the stage and its acts; **a new effect needs an act here**, or its first use stalls again
  - `client/scripts/MethodWarmup.cs` — background JIT
  - `client/scripts/ScriptKeeper.cs` — keeps every C# script loaded, or Godot reloads a class's script each time its last instance is gone
  - `client/scripts/ui/UiFonts.cs` — `Symbols`: **a new UI symbol or hull glyph that our fonts lack goes here**, or finding it in the system's fonts drops a frame
  - `client/scripts/AssetPreloader.cs` — starts both
- **Related:** [[Sector-Entrance Streaming (Time-Sliced Inserts & Prewarm)]], [[Frame Probe (`--frame-probe`)]], [[VFX (Visual Effects)]]
- **Notes:** Pipelines depend on the view's anti-aliasing, so every SubViewport that shows game models copies the root's `Msaa3D`. Drivers keep compiled pipelines on disk: the long warm-up happens in the first session after an install, a driver update or a shader change.

### Station Textures
A station's textures take about 75 MB of graphics memory, so only the stations of the current match have theirs loaded. The rest of a station model (meshes, collision, pipelines) is warmed for all of them at boot and stays. A station is wanted from the moment its build sphere appears; one that is first seen finished (an enemy's, or on joining late) stays hidden for the third of a second its textures take, then fades in. They are released ten seconds after the world that wanted them is gone; the Garrison's never are.
- **Frequency:** Occasional
- **Key Files:**
  - `client/scripts/StationTextures.cs` — loads one texture at a time in the background, and releases them
  - `client/scripts/world/BaseRenderer.cs` — keeps an unready station hidden, then reveals it
  - `client/scripts/world/ConstructionRenderer.cs` — asks for them when the build sphere appears
- **Related:** [[Warm-Up (`RenderWarmup` / `MethodWarmup`)]], [[GLB]], [[Fog of War (Team Vision)]]
- **Notes:** Code that shows a station model must call `StationTextures.Want` (`BaseModelLoader` does), or it can turn up untextured. Import settings: `docs/GLB-AND-HARDPOINT-FORMAT.md`.

### GLB
3D model format (glTF binary): embeds textures (except the asteroids: [[Asteroid Textures]]), used for hulls, asteroids, and collision geometry.
- **Frequency:** Very common
- **Key Files:**
  - `client/scripts/GlbLoader.cs` — client-side GLB loading
  - `server/Assets/SimAssets.cs` — server-side GLB reading for collision
  - `shared/Collision/GlbReader.cs` — GLB parsing
  - `tools/ship-gen/` — hull GLB generation
- **Related:** [[Hull]], [[Collision]], [[SimModel]]
- **Notes:** Named in kebab-case after the content id without its tier (`gat-gun.glb`; rules in `docs/GLB-AND-HARDPOINT-FORMAT.md` "File names"). Commit ONLY the .glb (embeds textures); .import sidecars are gitignored; run `godot --headless --import` for Godot import cache

### SimModel
The collision representation of one GLB on BOTH peers: merged convex hull, compound sub-hulls and docking hardpoints, in authored units. Built from the raw GLB bytes (`SimModel.FromGlb`) or decoded from its stored form (`.simmodel`).
- **Frequency:** Common
- **Key Files:**
  - `shared/Collision/SimModel.cs` — hull + docking geometry
  - `shared/Collision/SimModelCodec.cs` — the `.simmodel` byte format, shared by the server's cache and the client's [[Collision Sidecar (`.glb.simmodel`)]]
  - `server/Assets/SimAssets.cs` — cached .simmodel loading (`SimModelCache`)
  - `shared/Collision/ConvexHull.cs` — QuickHull hull generation
- **Related:** [[GLB]], [[Collision]], [[Hull]], [[Collision Sidecar (`.glb.simmodel`)]]
- **Notes:** Uncommitted server cache in `<binary>/sim-cache/` (`<name>.simmodel`); the client's sidecars sit beside each GLB (`<name>.glb.simmodel`), generated at export time. Ships exit via DockingExit

### Client-Side Hit Sparks
Visual hit feedback: spawned client-side on projectile collision, not server-driven.
- **Frequency:** Common
- **Key Files:**
  - `client/scripts/world/BoltRenderer.cs` — hit effect spawning
  - `client/scripts/SfxManager.cs` — impact audio playback
  - `server/Net/Protocol.cs` — ShotResolution message confirms hit
- **Related:** [[Projectile]], [[ShotResolution]], [[VFX]]
- **Notes:** Client visual interception; server never deletes/reduces health client-side; friendly fire sparks too

### Shield Skin
What a [[Shield]] looks like: a second skin over the hull's own meshes, invisible until a bolt strikes it. Each hit
ripples across the hull from the point of impact, with arcs that grow as the charge drops; when the
shield goes down the skin burns away from the last hit outward. Client visual only.
- **Frequency:** Common
- **Key Files:**
  - `client/scripts/ShieldSkin.cs` — skin, hits and break: shaders, impact point on the hull, light
  - `client/scripts/CockpitCues.cs` (`ShieldLatch`) — when a shield counts as broken, and whole again
  - `client/scripts/world/ShipRenderer.cs` — `TryHitShield`, `ObserveShield` (break + sound)
  - `client/scripts/world/BoltRenderer.cs` — `CheckBoltImpacts`, which bolt strikes which ship
- **Related:** [[Shield]], [[Client-Side Hit Sparks]], [[VFX]]
- **Notes:** A shield breaks at a tenth of its charge, where it stops nothing any more, and counts as back at 0.15; until
  then hits spark on the hull. Shields recharge under fire, so without that gap it could break again at every hit. Tune the look with
  `FxShowcase --fx=shield` (`--fx-view=inside` for the cockpit, where the hull is hidden and
  the ripples run over a faint ellipsoid around the pilot instead).

### Rock Spray
Chips and dust flying off an asteroid where a miner's laser cuts it (`RockSpray.Cutting`) or a constructor
grinds its way in (`RockSpray.Grinding`). The chips are broken out of that asteroid's own model (its coarsest
useful detail with a few sides cut off) and wear its textures and per-rock tint, so they match every rock type.
- **Frequency:** Domain-specific
- **Key Files:**
  - `client/scripts/RockSpray.cs` — the chips, built once per asteroid model at startup, and the dust
  - `client/scripts/MiningBeam.cs` / `client/scripts/world/ConstructionRenderer.cs` — where it is aimed
  - `client/scripts/RockWaves.cs` — the rock's surface rippling around a laser's cut, within 150 units of the camera
- **Related:** [[Rock Class / Ore (Mining)]], [[Miner (AI ore drone)]], [[VFX (Visual Effects)]]
- **Notes:** Preview with `FxShowcase --fx=debris` (`--fx-by=drone`, `--fx-rock=carbon-hunk`).

### Hull Damage
How battered a ship looks, client visual only. A hit on bare hull throws sparks and leaves a glowing spot; scorch marks
add up below 80% hull, smoke starts below 50%, and below 25% it thickens and the marks spark and smoulder. All of it
fades as the hull is repaired.
- **Frequency:** Common
- **Key Files:**
  - `client/scripts/HullDamage.cs` — marks, embers, smoke, and where a hit meets the hull
  - `client/scripts/HullHit.cs` — the flash and sparks of one hit
  - `client/scripts/world/ShipRenderer.cs` — `HitHull`, `ObserveHull` (feeds it the snapshot's hull)
- **Related:** [[Shield Skin]], [[Client-Side Hit Sparks]], [[VFX]]
- **Notes:** A mark goes where a shot was just seen to land; damage with no visible hit (missiles, mines, the sector
  edge, a ship first seen damaged) gets a place derived from the ship's id. It hangs under `ShipModel`, so first person
  shows only the sparks. A cloaked ship doesn't smoke or smoulder. Tune the look with `FxShowcase --fx=damage`.

### Aleph Wake
Blue motes a ship sheds as it closes on a gate (aleph): from 100 units out, faster the closer it gets. Client visual only.
None from a ship that stands still, flies away from the gate or is cloaked.
- **Frequency:** Domain-specific
- **Key Files:**
  - `client/scripts/AlephWake.cs` — distance, rate and look, and the one pool of motes all ships share
  - `client/scripts/world/AlephWakeRenderer.cs` — which ships shed them
- **Related:** [[VFX (Visual Effects)]], [[Cloak]]
- **Notes:** In a cockpit the motes leave the middle of the view clear. Preview with `FxShowcase --fx=trail --fx-gate=blue`.

### VFX (Visual Effects)
Screen-space and world-space visual feedback: explosions, engine glow, hit flashes, lens flares.
- **Frequency:** Common
- **Key Files:**
  - `client/scripts/ExplosionEffect.cs` — one explosion: size, timing, seed, light (only the 24 that look biggest have one), drift
  - `client/scripts/ExplosionLayers.cs` — its shared meshes and shaders (flash, sparks, smoke, wreckage, streamers)
  - `client/scripts/BaseDestruction.cs` — a station's staged death and the charred wreck it leaves (`BaseWreck`)
  - `client/scripts/FxShowcase.cs` — explosion, booster trail and sun test bench (`scenes/FxShowcase.tscn`; `--fx=trail` flies `TrailFlight.cs`, `--fx=sun` looks at the sun, `--fx=shield` shoots at shields, `--fx=damage` at bare hulls)
  - `client/scripts/EngineGlow.cs` — engine thrust glow (ships and missiles) and a ship's booster smoke trail; the smoke uses the explosions' flipbooks
  - `client/scripts/TrailField.cs` — draws the team-coloured ribbons behind all ships (`TeamTrail`) at once
  - `client/scripts/MissileSmoke.cs` — the trails of all missiles: one ring of motes drawn at once, so a trail outlives its missile
  - `client/scripts/EngineFlame.cs` — the flames of all of a ship's nozzles as one mesh, with one material for every ship
  - `client/scripts/HitFlash.cs` — flash of a hit on a rock, station or probe, and of a healing shot
  - `client/scripts/HullHit.cs` / `HullDamage.cs` — hits on a bare hull and lasting damage (see [[Hull Damage]])
  - `client/scripts/ShieldSkin.cs` — shield hit ripples and break (see [[Shield Skin]])
  - `client/scripts/Sun.cs` / `SunGlare.cs` — the sun's disc, and what it does in the camera (see [[Sun Glare]])
- **Related:** [[Client-Side Hit Sparks]], [[SfxManager]]
- **Notes:** Hooked into AddBolt/DeleteShip collision checks; spatial audio tied to world position

### DesignTokens
Godot centralized UI palette and type scale: colors, fonts, sizes. Source of truth for visual theme.
- **Frequency:** Very common
- **Key Files:**
  - `client/scripts/ui/DesignTokens.cs` — token definitions
  - `client/scripts/ui/UiFonts.cs` — font asset loading
  - `DESIGN.md` — palette and type documentation
- **Related:** [[UI Components]], [[UiKit]], [[Theme]]
- **Notes:** Applied per-overlay (not globally); every UI element derives from tokens. The launcher has its own copy (`launcher/Core/Theme/DesignTokens.cs`) with the older look

### UI Components
Reusable Godot .NET UI controls: `FlatButton`, `ListRow`, `Dialog`, `StarChart`, `ModalHost`, `SettingsDialog`, etc.
- **Frequency:** Very common
- **Key Files:**
  - `client/scripts/ui/` — all component classes
  - `client/scripts/ui/FlatButton.cs` — the button; `Lists.cs` — rows, column heads, search; `Dialog.cs` — the dialogs' base
  - `client/scripts/ui/ModalHost.cs` — overlay layer manager
  - `client/scenes/UiShowcase.tscn` — live gallery (F9 in-game)
- **Related:** [[DesignTokens]], [[DESIGN.md]], [[UiKit]]
- **Notes:** Never hardcode colors/fonts; derive from DesignTokens; add new components to UiShowcase.tscn

### UiKit
Static factory helper for stock UI controls: `MakeLabel`, `MakeButton`, `MakeCheckbox`, `MakeSegmented`.
- **Frequency:** Common
- **Key Files:**
  - `client/scripts/ui/UiKit.cs` — factory methods
- **Related:** [[UI Components]], [[DesignTokens]]
- **Notes:** Use `UiKit.MakeLabel(text, TextStyle, color?)` instead of setting fonts by hand

### Side Panel
What comes up over the running game: Investment (F5), pilots (F6), state of the game (/), the key card (F1) and the Esc menu. One
at a time, the ship keeps answering the keyboard, and a click on the game goes back to flying without closing it.
- **Frequency:** Common
- **Key Files:**
  - `client/scripts/ui/SidePanel.cs` — sliding, the mouse, keys; `KeyCard.cs`, `TeamPanel.cs`, `GameStatePanel.cs`, `InvestmentPanel.cs`, `EscapeMenu.cs`
  - `client/scripts/InputBindings.cs` — the keys of the screens: Allegiance's, and they can be changed like all others
- **Related:** [[UI Components]], [[Investments]], [[Scoreboard]]

### Command Map
The F3 map: the sector from outside with every ship in sight on a stem over the plane. Our ship and our target stand at the left
edge, and the order bar at the bottom says who gets the next order and what a right-click would tell them.
- **Frequency:** Common
- **Key Files:**
  - `client/scripts/SectorOverview.cs` — the camera, picking, orders; `client/scripts/MapWords.cs` — an order in words, or why it can't be given
  - `client/scripts/ui/OrderBar.cs`, `client/scripts/ui/MapReadout.cs`
- **Related:** [[Commander Order]], [[Autopilot / AutoSteer]], [[Labels]]
- **Notes:** `MapWords` repeats the refusals of `Simulation.Orders.cs`: change both.

### Star Chart
A map drawn as an old sky chart, in Find a match, the match lobby and the map dialog: per sector its size, the tint of its sky, its dust (hatching), how its asteroids lie (dots), and the gates between them. A home sector has a second ring in its team's color. Where in that sector the garrison stands is NOT sent before the match.
- **Frequency:** Common
- **Key Files:**
  - `client/scripts/ui/StarChart.cs` — `ChartMap` / `ChartSector` (data), `StarChart` (drawing), `ChartView` (with legend and scale)
  - `server/Net/Protocol.cs` / `shared/Net/Records.cs` — the map catalog's sectors; `shared/Lobby/LobbyContracts.cs` — `ListingSector`
- **Related:** [[Match Browser]], [[Lobby]], [[Listing Game]]

### Match Browser
"Find a match", the game's first screen: the public list with search, filters and sortable columns, and the picked game's star chart, rules and pilots.
- **Frequency:** Common
- **Key Files:**
  - `client/scripts/ui/MatchBrowser.cs` — the view; `client/scripts/ServerLobbyOverlay.cs` — feeds it (listings, sign-in, pings, connecting)
  - `client/scripts/PingProbe.cs` — measures the ping to the listed servers
- **Related:** [[Public Lobby]], [[Listing Game]], [[Star Chart]]

### Pilots Screen
The main menu's second screen: the ladder, to search and sort, and the record of the pilot picked there.
- **Frequency:** Occasional
- **Key Files:**
  - `client/scripts/ui/PilotsView.cs` — the view; `client/scripts/PilotsLink.cs` — asks the public lobby
  - `public-lobby/Api/LadderEndpoints.cs` — `GET /api/ladder`, `GET /api/pilots/{name}`; `QueryGrain.LadderSearch` / `LadderRank`
- **Related:** [[Public Lobby]], [[Ranked]], [[Match Browser]]

### UI Script (`--ui-do`)
Test harness that works the real client with real input events: `--ui-do="press Join this side; key Enter; type hello; shot /tmp/a.png; quit"` (after the `--`). Works with `--headless` too, except for `shot`; prints `UI_DO_FAILED:<step>` when a step finds nothing.
- **Frequency:** Occasional
- **Key Files:**
  - `client/scripts/UiScript.cs` — the steps, listed at the top
- **Related:** [[UI Components]]

### ModalHost
Overlay layer manager: manages z-order for menus, dialogs, settings.
- **Frequency:** Common
- **Key Files:**
  - `client/scripts/ui/ModalHost.cs` — layer orchestration
  - `client/scripts/ui/SettingsDialog.cs` — settings UI
  - `client/scripts/ui/EscapeMenu.cs` — escape menu
- **Related:** [[UI Components]], [[DesignTokens]]
- **Notes:** Layer 200 for modals. In the settings a change counts at once, and each row can put back what it was

### Display Prefs (UI Scale / Render Scale / Anti-Aliasing)
The settings' Video tab's `[display]` section of `settings.cfg`: window mode (windowed / borderless = Godot `Fullscreen` / fullscreen = `ExclusiveFullscreen`), vsync, max FPS (`Engine.MaxFps`), **render scale** (the root viewport's `Scaling3DScale`, FSR 1.0 below 100% — the GPU-cost lever, since Godot never changes the display's video mode), **anti-aliasing** (the root viewport's `Msaa3D`: off / 2× / 4×, default 2×), **nebula detail** (see [[Sector Sky (Nebula Styles)]]), **contact shading** (SSAO in flight, the Hangar and the Shipyard: `ContactShading.Follow`), **graphics quality** (low / medium / high: sets those four in one go and isn't saved itself; medium is the default of each, low also turns contact shading off, anything else reads Custom), and **UI scale** (the root's `ContentScaleFactor`; stretch mode stays `disabled`). UI scale AUTO = the display's own scale (`DisplayServer.ScreenGetScale`, 2 on a Retina display) or window height / 1440 in 25% steps, whichever is larger, from 100% to 200%; any pick is capped so the logical canvas stays ≥ 1600×900, and re-resolved on every root `SizeChanged` and `DpiChanged`. **Gauge ring** (small / medium / large) sizes only the ring around the crosshair, on top of UI scale.
- **Frequency:** Occasional
- **Key Files:**
  - `client/scripts/UserPrefs.cs` — the prefs, `ApplyDisplayPrefs` (boot), `IsPlayerLaunch` (harness guard), UI-scale cap/AUTO math
  - `client/scripts/ui/SettingsDialog.cs` — the Video and HUD pages
  - `client/scripts/ConnectionManager.cs` — boot call in `_Ready`
- **Related:** [[ModalHost]], [[UserPrefs]]
- **Notes:** Boot apply runs only on a PLAYER launch (no args beyond `--host`/`--lobby`/`--join-listing`/`--anonymous`, nothing after `--`, no `--write-movie`) and never headless, so harness captures keep the project window; `SA_DISPLAY_PREFS=1` opts a harness run back in. Captured-mouse aim reads `InputEventMouseMotion.ScreenRelative` — `Relative` shrinks with the UI scale.

### Theme
Per-overlay Godot UI theme application; not global.
- **Frequency:** Common
- **Key Files:**
  - `client/scripts/ui/DesignTokens.cs` — theme wiring
  - `DESIGN.md` — theme application rules
- **Related:** [[DesignTokens]], [[UI Components]]
- **Notes:** Call `UiTheme.Apply(control)` on each full-screen overlay root; cannot live on CanvasLayer

### Zoom Mode (Telescopic Scope)
Circular picture-in-picture magnifier centred on screen: a second Camera3D renders the live world (shared World3D, narrow FOV) into a SubViewport, drawn clipped to a disc in place of the SystemRing gauges. `+`/`KpAdd` opens at 5x and steps 5→10→20 (capped); `−`/`KpSubtract` steps down and closes below 5x; Esc dismisses. Mouse-look sensitivity is divided by the magnification for fine aim.
- **Frequency:** Occasional
- **Key Files:**
  - `client/scripts/ZoomView.cs` — the scope (SubViewport + narrow-FOV camera, circular draw, input, `Active`/`Magnification` statics)
  - `client/scripts/Hud.cs` — instantiates it after WeaponsPanel
  - `client/scripts/SystemRing.cs` / `VelocityIndicator.cs` / `TargetMarkers.cs` — hidden while `ZoomView.Active`
  - `client/scripts/ShipController.cs` — Esc bail-out + mouse gain ÷ `ZoomView.Magnification`
- **Related:** [[UI Components]], [[DesignTokens]]
- **Notes:** Scope FOV = 2·atan(tan(75°/2)/M); shares the main World3D (split-screen idiom), never OwnWorld3D (that's the hangar preview)

### First-Person View (Cockpit Camera)
The chase camera's two-mode state machine: THIRD PERSON (the behind-the-ship chase shot) and FIRST PERSON (the pilot's eye, parked at the hull's `Cockpit` hardpoint). Both framings share the ship's basis, so switching is a purely positional, smoothstep-eased dolly (~0.3 s) between the chase offset and the cockpit offset — never a hard cut. First person is the DEFAULT, persisted per player (`UserPrefs.FirstPersonView`, default true). `V` toggles modes without touching the zoom; with the wheel free (the Stellar layout; in Allegiance Original it is the throttle) winding it IN past the closest chase shot dives into the cockpit, winding OUT of the cockpit pulls back to the tightest chase framing. The own hull / team-trail / engine-glow / own-nameplate hide only once the transition completes (`CameraRig.FirstPersonActive`), so the ship stays visible throughout the dolly.
- **Frequency:** Common
- **Key Files:**
  - `client/scripts/CameraRig.cs` — the view-mode state machine, `V` toggle, wheel transitions, cockpit-offset lookup, `FirstPersonActive`/`ViewLabel` statics, `--view-demo=<dir>` self-drive (`--view-demo-delay=<s>` waits first)
  - `client/scripts/PredictionController.cs` — hides the own ShipModel/TeamTrail/glow/nameplate while `FirstPersonActive && !SectorOverview.Active`
  - `client/scripts/EngineGlow.cs` — `Suppressed` flag folded into the per-frame `Visible` recompute
  - `client/scripts/HudAlerts.cs` — the short note ("View: …") on a toggle
  - `client/scripts/UserPrefs.cs` — `FirstPersonView` persisted pref
  - `server/Content/core/hulls.yaml` — the `kind: cockpit` hardpoint (eye point) on each hull
- **Related:** [[Looks and Outside Cameras]], [[Zoom Mode (Telescopic Scope)]], [[Hardpoint]], [[UserPrefs]]
- **Notes:** `Cockpit` = `HardpointKind` byte 8 (append-only, client-only — no wire/sim change); marker `HP_Cockpit_0` resolved to ship-local space, fallback `(0, 0.5, 1)`; F3 sector overview un-hides the own ship

### Looks and Outside Cameras
Other views for a pilot. LOOKS turn the view left, right or back while the key is held (two keys together: over that
shoulder). OUTSIDE CAMERAS stay on until their key or `V` is pressed: TARGET (close up on the focused thing, from our
side), FLYBY (side-on, us and the focused thing both in frame), MISSILE (behind our last missile, at what it is
after; one after nothing looks back at us), ORBIT (slowly round our own ship) and TRACKING (behind our ship, always
facing the focused thing: Allegiance's external target view). The ship is flown as before in all of them.
- **Frequency:** Occasional
- **Key Files:**
  - `client/scripts/CameraRig.cs` — `HeldLook`, `OutsideCamera`, `OutsideShot`, `LookingAway`
  - `client/scripts/SystemRing.cs` / `VelocityIndicator.cs` / `TargetMarkers.cs` — the ring, the velocity marker and the reticle hide while `LookingAway`
- **Related:** [[First-Person View (Cockpit Camera)]], [[Target Keys]], [[Awareness (Spotted / Signature)]]
- **Notes:** a lost subject holds the last shot for 1 s (TRACKING not at all); then TARGET, FLYBY and TRACKING end, and MISSILE goes back to the normal
  view until the next launch. Not for crew gunners, who have their own cameras.

### Match Finale
The shot that ends a match: every client's camera goes to the base that decided it (`MsgMatchDecided=41`) and holds on it blowing up, or in its captors' hands, for 4.6 s before the post-match board opens (F5 skips to the board). Skipped when our team never discovered that base.
- **Key Files:**
  - `client/scripts/world/MatchFinale.cs` — the hold and the camera pose
  - `client/scripts/world/BaseRenderer.cs` — `BlowUp`
- **Related:** [[Scoreboard]], [[VFX (Visual Effects)]]
- **Notes:** Must stay shorter than `ended-to-lobby-seconds` (world.yaml, stock 6), or the lobby cuts it off.

### Scoreboard
The figures of a match's pilots, from one ledger (`WorldRenderer.MatchStats`). **During the match** the Team panel (F6) shows both sides: kills, deaths and points are the match's record and always there, but what an enemy flies and where only as far as our side can see it. **After it** the result screen comes up by itself: who won and how, both sides' totals, the best pilot, and a table to sort. F6 in the lobby opens it again.
- **Frequency:** Common
- **Key Files:**
  - `client/scripts/ui/TeamPanel.cs` — during the match; `client/scripts/ui/Scoreboard.cs` — the result
  - `client/scripts/world/MatchStatsStore.cs` — the ledger + all filter/aggregate/sort rules (headless-tested)
  - `client/scripts/Hud.cs` — its key, and opening the result when the match ends
- **Related:** [[MsgMatchStats]], [[Kill Credit]], [[Lobby]], [[Fog of War (Team Vision)]], [[UI Components]]
- **Notes:** The Team panel leaves the ship its keyboard, like every [[Side Panel]]. The result frees the cursor on open, because it comes a beat after you were flying. The step after the win the server sweeps the finished match out of the world (`Simulation.DespawnMatchEntities`: every ship leaves with ShipGone reason 3 `GoneMatchEnd` — silent, never a dock or a death — plus missiles, probes, mines, salvage, crews; no spawns outside Active), so the ~6s `ended-to-lobby-seconds` hold is board-only and the lobby flip has nothing left to explode. From that same Ended edge — or earlier, when the reliable reason-3 ShipGone overtakes the lossy Ended snapshot — `WorldRenderer.MatchOver` (cleared only on the edge into the next Active, or a world rebuild) takes the finished match out of play: it IS part of `FlightInputFree`, `ShipController` samples neutral input and drops its flight seat, and the Lobby comes up under the board — so Esc / BACK TO LOBBY lands in the lobby, never back in flight. A perpetual server (`SIM_AUTOSTART`) starts the next match the moment the hold ends (`WorldRenderer.RolledOver`): that match pulls nobody into the hangar, and the board keeps its own copy of the result, so it stays up until dismissed. `--ui-open=team` and `--ui-open=result` open them for a `--ui-shot` capture.

---

## Server Architecture

### Dormant Sim Loop
The state of the 30 Hz `SimLoop` thread when nobody is connected and the sim has reached its idle lobby (`Simulation.IsIdle`): instead of polling every millisecond it sleeps until a client registers, stepping once per second. A few seconds in it runs one aggressive GC to return what boot or the last match left behind, then a gen0 once a minute so that what idling allocates reuses the same memory instead of touching more.
- **Frequency:** Domain-specific (idle hosting cost)
- **Key Files:**
  - `server/Program.cs` — the sim thread (`DormantNapMs`, `DormantCollectAfterNaps`, `DormantGen0EveryNaps`)
  - `server/Net/ClientHub.Update.cs` — `ClientArrived`, set in `TryAdmit`, wakes it at once
- **Related:** [[SimTick]], [[Hull Cache Stamp (`.simmodel.stamp`)]]
- **Notes:** Only reached with zero connections, after the 5 s empty-server reset. With anyone connected, including pilots sitting in the lobby, the loop runs exactly as before.

### Lobby
In-game social state: player roster, team assignment, ready status, faction selection.
- **Frequency:** Very common
- **Key Files:**
  - `server/Net/Lobby.cs` — lobby state and player management
  - `server/Net/LobbyRegistrar.cs` — multi-lobby registry
  - `client/scripts/Lobby.cs` — the client's lobby; `client/scripts/ui/MatchLobby.cs` — how it looks; `ui/MapDialog.cs` — the maps
- **Related:** [[Team]], [[Faction]], [[Ready State]], [[Star Chart]]
- **Start:** a match starts at once when every pilot with a side is ready. If somebody isn't, one ready pilot is enough, but the others get a 5 s countdown (`LobbyStateMessage.StartsIn`), which stops when the last ready pilot stands down.
- **Roster:** also carries each pilot's round trip (`Ping`, measured by the client), whether they are away, and their ladder points (join token claim). It is only resent for a clear change, at most every 2 s.
- **Remove:** `RemovePilotMessage` (22) takes a pilot off their side, not off the server. The side's commander and the host may. `MakeCommanderMessage` (21) hands command over.
- **Mute:** `client/scripts/ChatMutes.cs` hides a pilot's chat, on this client only and until the game closes.
- **Notes:** Server-hosted; no external DB; team/ready state replicated to all clients. Protocol 39 (the salvage branch's one bump over master's 38): `MsgLobbyState` carries ONE row per team (`TeamRowRecord`: name + commander id) — the row count is the team count; the hub's `SideCount` is that of the map up next in the lobby and of the world during a match, and the client exposes `TeamCount` / `TeamNameOf` / `CommanderIdOf`. A pilot whose side the next map doesn't have is without one again.

### Team
A side of the match, numbered from 0. The map's garrisons decide how many there are, 2 to `Wire.MaxTeams` (6). Each has a color, `DesignTokens.Faction(team)`: blue, red, gold, violet, green, magenta.
- **Out:** a side that loses its last major station is out of the match (`Simulation.IsOut`, `Simulation.Stations.cs`): its ships and drones blow up without pods (`GoneSideOut`), nothing of it launches or gets built again, and what else it had standing stays. The others play on, and the last side left wins. The client reads it off `TeamState.MajorStations` (`WorldRenderer.IsSideOut`). Its pilots may join another side.
- **Frequency:** Very common
- **Key Files:**
  - `server/Net/Lobby.cs` — team assignment logic
  - `shared/Defs.cs` — team constant definitions
  - `client/scripts/ui/DesignTokens.cs` — faction color mapping
- **Related:** [[Faction]], [[Join Token]]
- **Notes:** Immutable after game start; faction colors are Faction0 (blue) / Faction1 (red), names in `FactionText0/1`

### Faction
Gameplay variant: faction-specific hulls, weapons, techs. Loaded from YAML at server boot.
- **Frequency:** Very common
- **Key Files:**
  - `server/Content/core/*.yaml` — all faction content
  - `server/Content/FactionStart.cs` — faction startup
  - `factions/src/Allegiance.Factions/Model/Faction.cs` — faction model
- **Related:** [[YAML Content Pipeline]], [[Tech Tree]], [[Hull]]
- **Notes:** Immutable after boot; factions are defs; team assignment determines which faction player uses

### Ready State
Player signal that they are prepared for match: used for team-balanced start conditions.
- **Frequency:** Common
- **Key Files:**
  - `server/Net/Lobby.cs` — ready flag and state machine
  - `client/scripts/Lobby.cs` — ready toggle UI
- **Related:** [[Team]], [[Lobby]]
- **Notes:** Server gates match start until all players ready

### PigBrain
Server-side AI decision system: 5 Hz decision tick, evaluates targets/actions, steers cached decisions.
- **Frequency:** Common
- **Key Files:**
  - `server/Sim/Simulation.Pig.cs` — PigBrainTick and decision logic
  - `server/Sim/PigDecision.cs` — steering action encoding
  - `server/Sim/Simulation.cs` — decision caching and re-steering
- **Related:** [[SimTick]], [[Flight Model]], [[AI Commander]], [[Commander Order]], [[PIG Rearm]]
- **Notes:** Decoupled from SimTick (30 Hz vs 5 Hz); PigBrainTick evaluates fresh targets; SimTick re-steers from cache; safe to hot-swap scheduled table. A squad launches as soon as PIGs are live (`DronesLive`: the match is on and a pilot is on a side, docked or flying) and patrols on its own until it gets orders; once all of it is lost, the next one follows `ai.squad-delay-seconds` later (an [[AI Commander]]'s side replaces each loss instead). Drones on every side launch only what their team has unlocked, though free of charge: `DroneHullFor` turns the slot's role into a hull (a fighter flies the Lt Interceptor until the Enh Fighter is unlocked; the bomber slot stays home until the Bomber is), and `ResolveLoadout` picks its gun, rack and equipment tiers as for a player spawn. One already flying keeps what it launched with. A drone aims with its own gun (`PigLeadGun`), whose shot speed and life set its lead and reach. Chasing (`PigChaseInput`), it holds its booster while reaching gun range would take longer than `ai.boost-close-seconds`. A scout leaves one [[Recon Probe]] in every sector away from home that its team has none in, clear of the gates (`PigWantsProbe`), until it has none left. Ordered into another sector, it [[Ripcord]]s when a receiver there beats the flight (`TryDroneRipcord`); a scouting sweep always flies

### PIG Rearm
The drone half of Allegiance's sortie → dock → rearm rhythm (equipment PR): a PIG whose guns have run
dry (`PigNeedsRearm` — every BOLT gun it flies costs ammo, the shared magazine is below the cheapest of
them with no pack aboard or loading, AND it carries no missile rack or has emptied it; an energy-only
or gunless drone is never "dry"; a SIEGE hull, whose rack damages bases, is dry as soon as that rack is
empty, because it never fires guns at a base) flies home and docks instead of fighting (`PigKindRearm` / `TryRearm`),
via the SAME nearest-dockable-base search, gate routing (`RoutesFor(team).NextGateTo`) and 3-phase `DockApproach`
that pods, miners and player autopilot use. `TryRearm` sits in `PigDecide` right after `TryRescue` —
a downed teammate still outranks going home, but a dry drone outranks every offensive goal (an order, a
chase, an attack run): it can't shoot, so nothing else it could be told to do is useful. `DockShip`
frees the PIG's slot the instant it docks (`FreePigPodSlot(s, tick + 1, tick)`) so the slot relaunches
immediately as a FRESH hull with full pools — the dock itself IS the rearm, no separate refill logic.
The team's lone BOMBER slot is the exception: a docked bomber (not its pod) waits out
`ai.bomber-respawn-seconds` exactly as a lost one does, so docking never relaunches a bomber sooner
than losing it would.
`AmmoEnabled = false` (the test kill-switch) disables the whole goal.
- **Frequency:** Domain-specific (only while `AmmoEnabled` and a PIG's guns can run dry)
- **Key Files:**
  - `server/Sim/Simulation.Pig.cs` — `PigKindRearm`, `PigState.Rearm`, `TryRearm`, `PigNeedsRearm`, `NearestDockableFriendlyBase`, `PigRearmInput`
  - `server/Sim/Simulation.cs` — `DockShip`'s `FreePigPodSlot` call (every PIG kind, not just rearm — this also fixes a pre-existing dangling `slot.Ship` on any PIG dock)
  - `shared/ShipResources.cs` — the pool `TryRearm` reads (`s.Pools`, `s.AmmoLoadEndTick`)
- **Related:** [[PigBrain]], [[Ammo Pool & Ammo Pack]], [[Commander Order]], [[Miner (AI ore drone)]], [[Dock Refund]]
- **Notes:** `tests/AmmoEnergyTest` §6 drives REAL drones (`PigsEnabled = true`, pinned RNG,
  CommanderTest's `WaitForPig` idiom): a drained drone flies home and docks (`GoneClean`) and its slot
  relaunches a full one; a drone with ammo, and a dry one with `AmmoEnabled` off, never go home; a
  drained bomber's slot relaunches only after the bomber cooldown. A commander order a
  rearming drone was obeying dies with the docked hull (keyed by `ShipId`) — the relaunch starts
  fresh, not mid-order.

### Commander
Per-team AI decision authority (proto 34): the ONE pilot whose orders AI vessels execute; also gates miner buys (`MsgBuyMiner`) and F3 miner orders (`MsgOrder`). Explicit STATE (not derived like the rename-gating LeaderOf): seeded to the first pilot to join the side, falls to the next-lowest client id when the commander leaves, manually handed off via `/commander <name>` or "Make commander" in the lobby (sitting commander or host). Streamed on the `MsgLobbyState` tail; marked in the roster.
- **Frequency:** Common
- **Key Files:**
  - `server/Net/Lobby.cs` — `CommanderOf` / `SetCommander` / `FixCommanderLocked` state
  - `server/Net/ClientHub.cs` — `CommanderOrWarn` gate, `/commander` hand-off
  - `client/scripts/GameNetClient.cs` — `CommanderIdOf` / `IsCommander`
  - `tests/LobbyTest/` — seed / fall-through / manual-set coverage
- **Related:** [[Commander Order]], [[AI Commander]], [[Lobby]], [[Team]]
- **Notes:** A side with no pilots has no commander (`CommanderOf` = -1); while PIGs are on, the [[AI Commander]] runs it. With `--ai-commanders` it runs every side: `ClientHub.CommanderOf` (what every gate and the roster ask) is then -1 for all, while the lobby still remembers who commands once it is off. Does NOT survive reconnect (new client id → rank falls to next senior; re-promote manually); host is a separate server-wide role

### AI Commander
The stand-in that runs a side with NO pilots while PIGs are on (`/pigs on`, `SIM_PIGS=1`): it scouts, buys miners, builds bases, researches, defends and eventually attacks. It takes over once a side has been empty for `takeover-seconds` and hands back within one brain tick of a pilot joining (its drones' orders are dropped; purchases, research and constructors carry on), with one system chat line each way. It acts only through the `Enqueue*` seams the hub uses for a human commander, so prices, tech gates, queue limits and caps apply to it unchanged, and it plays by the fog: only discovered bases/rocks/sectors and live radar contacts.

**Every side** (`AiCommandersForAll`; `--ai-commanders`, `SIM_AI_COMMANDERS=1`, host's `/aicommanders on|off`): it also runs sides WITH pilots, at once, and they only fly. Still tied to PIGs being on (`AiCommandsEverySide`): with PIGs off, pilots command as usual.
- **Frequency:** Common
- **Key Files:**
  - `server/Sim/Simulation.AiCommander.cs` — takeover (`AiCommanderStep`), spending (`AiSpend`), constructor sites, mining sectors, drone jobs (`AiDirectDrones`)
  - `server/Sim/Simulation.Pig.cs` — launch rules on an AI-run side (`SimulatePigLifecycle`: losses replaced after `reinforce-seconds`, bomber held until a wave)
  - `server/Net/ClientHub.cs` — sets `TeamHasPilot` from the lobby roster, announces `Events.AiCommandChanges`, `/aicommanders`
  - `server/Content/core/world.yaml` — `ai-commander:` tuning (`WorldAiCommanderTuning` in `shared/Defs.cs`)
  - `tests/AiCommanderTest/` — run with `--trace [--seed N]` to print every decision of a match with its time
- **Related:** [[Commander]], [[Commander Order]], [[PigBrain]], [[Tech Paths / Research]], [[Miner (AI ore drone)]], [[Fog of War]]
- **Notes:** Opening: ripcord research and a Teleport Receiver in the garrison's sector (so scouts can jump home to defend it), then an Outpost in the nearest empty sector, then the economy; `AiSpend` holds the order. At most ONE purchase per think; a goal that is only short of credits makes it save up, any other blocker makes it move on. "Useful" research is derived from content, never listed by id: a hull its drones fly (`AiUnlocksDroneHull`, bought ahead of further miners and outposts, since no attack starts without the Bomber), a tier of what those hulls launch with and use (guns, racks, shields, boosters, probes), a team-wide stat boost, or an upgrade of a base it owns. `TeamHasPilot` unset (every other test suite) = no AI commander; call it only OUTSIDE `_qLock` (the hub nests lobby lock → `_qLock`). The order seams don't check discovery for base and constructor-rock targets, so the AI checks before ordering. Its drone orders are not announced in chat (they change every few seconds); its pilots get a gold line when an attack starts or ends (`AiTellTeam`)

### Commander Order
An F3-map command for a friendly ship (`MsgOrder`, proto 34): left-click SELECTS entities (multi-select set tracked in `SectorOverview`, separate from Tab focus), right-click names a target, and the verb (`OrderVerb`: attack, capture, defend, pick up, go to, repair, join) is the one picked in the order bar or else the one that fits the target (`OrderVerbs.Default`: enemy → attack, friendly ship or base → defend, pod → pick up, a place → go to); targetKind 255 = release. Anyone may issue; AI executes only the commander's (hub-gated) — orders to human teammates relay as gold advisory chat directives (`MsgChatRelay` scope 2, `DesignTokens.CmdrGold`), and the pilot's client also gets the target and the wording (`MsgPilotOrder=38`): they stand at the top left of the HUD until the pilot accepts or declines them (`answer_yes` / `answer_no`, Page Up / Page Down), and the order key in [[Target Keys]] targets them. The sender is told the answer.
- **Frequency:** Common
- **Key Files:**
  - `shared/OrderVerbs.cs` — the verbs, which fit which target, and the default for each
  - `server/Sim/Simulation.Orders.cs` — `_pigOrders`, `ApplyCommandOrder`, `TryObeyOrder`
  - `server/Net/ClientHub.cs` — `HandleOrder` routing/authorization
  - `client/scripts/SectorOverview.cs` — selection + right-click dispatch
  - `client/scripts/TargetMarkers.cs` — the wording of the pilot's order (`OrderLine`, drawn by `ui/AnswerPrompt.cs`), `EndFinishedOrder`
  - `tests/CommanderTest/` — 9 sim-level scenarios
- **Related:** [[Commander]], [[PigBrain]], [[Fog of War]], [[Quick Call]], [[Wings]]
- **Notes:** A pilot's order line ends when the place is reached, the target is gone, the order is withdrawn, or the pilot drops it (`drop_order`, ] or Delete), which the sender is told. A drone refuses to capture or repair with a hull that can't, and says why. The client always sends an explicit verb: the server can't always tell a teammate's AI ship from an enemy. Drone orders complete-and-revert (target dead / radar contact lost / base destroyed → autonomy); rescue outranks orders; fog-gated at issue AND execution (no wallhack); keyed by ShipId so respawned drones never inherit; miner subjects map onto mining state (rock pins claim, point authorizes + retargets that miner's sector — the old `/mine`, friendly base = pinned offload)

### Chat Commands (`ChatCommands`)
The lines that start with `/`, in flight and in the lobby: `/help`, `/wing`, `/pigs`, `/aicommanders` and the others. Typing `/` lists them with what they do, Tab fills in a command and then its argument. Host commands are only listed for the host.
- **Frequency:** Common
- **Key Files:**
  - `client/scripts/ChatCommands.cs` — the one list (also what `/help` prints), the suggestions, and the commands answered on the client
  - `client/scripts/ui/ChatSuggestions.cs` — the list at the chat field
  - `server/Net/ClientHub.cs` — `HandleCommand`, the commands the server carries out
- **Related:** [[Wings]], [[AI Commander]]
- **Notes:** A new command needs a row in `ChatCommands.All`; the client refuses what isn't there.

### Alert (`AlertWatch`)
News of a side: a base, miner or constructor under attack, a bomber, capital ship, carrier or transport spotted, a sector secured or lost, research done, a constructor, carrier, miner or base lost, an enemy base destroyed or taken by us. Follows Allegiance's `GetClusterWarning`: one threat level per side and sector, told only when it rises. The client shows a HUD note and a chat line, plays a sound, speaks a [[Voice Line]] and lets the sector pulse on the minimap and F3 map.
- **Frequency:** Common
- **Key Files:**
  - `server/Sim/AlertWatch.cs` — when each one is raised, after every vision sweep
  - `shared/AlertKind.cs` — the kinds, and which are good news
  - `client/scripts/HudAlerts.cs`, `client/scripts/Minimap.cs`, `client/scripts/net/TeamLink.cs` (`News`)
  - `tests/AlertTest/`
- **Related:** [[Fog of War]], [[Commander]]
- **Notes:** "Under attack" needs a real hit and is told again only after 30 quiet seconds. Spotted = the side's radar has it, so an alert never says more than the map does.

### Chat Scopes and Whispers
Who reads a chat line (`ChatScope`): all, the team, a wing, one pilot (`@name text`, `/r` answers the last one), or the gold line of an order, which only the server may send. A whisper reaches any pilot on the server.
- **Frequency:** Common
- **Key Files:**
  - `shared/ChatScope.cs` — the scopes and the longest text
  - `server/Net/Comms.cs` — who gets what; refuses scopes a client may not use
  - `client/scripts/Chat.cs`, `client/scripts/ChatEntry.cs` — typing, name completion with Tab, `/r`
  - `client/scripts/ChatMutes.cs` — a muted pilot's whispers are hidden too
  - `tests/CommsTest/`
- **Related:** [[Wings]], [[Quick Call]]

### Wings
Allegiance's ten named groups within a side (command, attack, defend, escort, search, alpha to echo; `Wings` in `shared/ChatScope.cs`). A pilot picks their own in the Pilots screen or with `/wing`, and the commander may assign others. A wing has its own chat channel and quick calls. Nobody is in one at first.
- **Frequency:** Occasional
- **Key Files:** `shared/ChatScope.cs`, `server/Net/Lobby.cs`, `client/scripts/ui/TeamTools.cs`
- **Related:** [[Chat Scopes and Whispers]], [[Commander Order]]

### Quick Call
A canned line from the quick chat menu (`quick_chat`, default the backtick key as in Allegiance, then digits; the ship keeps flying), such as "Cover me!". It can carry a target: the sender's, whoever hurts them most, or themselves. Team and wing see it marked for 8 seconds, and the order key picks it when there is no order.
- **Frequency:** Common
- **Key Files:**
  - `shared/QuickCalls.cs` — the menus and lines
  - `server/Net/Comms.cs` — checks the target against the sender's team radar, drops it from calls to everyone, limits the rate
  - `client/scripts/QuickChat.cs`, `client/scripts/TargetMarkers.cs` (`DrawCall`)
- **Related:** [[Target Keys]], [[Fog of War]]

### Ballot (Mutiny and Resign)
A vote on one side: make the proposer the commander, or give up the match. Lasts 30 seconds or until everyone voted, and passes with more yes than no; the proposer counts as yes. One at a time per side, and a pilot waits 60 seconds before the next. Started from the Pilots screen, `/mutiny` or `/resign`; answered with Page Up / Page Down.
- **Frequency:** Occasional
- **Key Files:**
  - `server/Net/Ballots.cs` — the rules, without sockets
  - `client/scripts/ui/AnswerPrompt.cs` — the prompt; `client/scripts/Lobby.cs` shows it there
  - `tests/CommsTest/`
- **Related:** [[Commander]], [[Match Finale]]
- **Notes:** The commander isn't shown a mutiny, so on a side of two it passes at once, as in Allegiance. A side that resigned keeps its bases standing, but they no longer count for conquest (`MatchDecidedMessage.Resigned`).

### Wallet / Payday
A faction's `income-money` is paid every `pay: interval-seconds`, split equally among the side's pilots. A pilot's share goes to the team's pool while they donate (`auto-donate`, the default), else into their own wallet, if the faction allows it (`allow-keep`). A ship is paid from the wallet first, then the pool, and a dock refund goes back the same way; research, bases and drones use the pool only.
- **Frequency:** Common
- **Key Files:**
  - `server/Sim/Wallets.cs`, `server/Sim/Simulation.Pay.cs`
  - `server/Content/core/factions/*.yaml` — `income-money`, `pay:`
  - `client/scripts/world/TeamStateStore.cs` — `Purse`, counted by `CheckSpawnGate`
  - `client/scripts/ui/TeamTools.cs` — donate switch, gifts, asking for money
  - `tests/PayTest/`
- **Related:** [[Investments]], [[Dock Refund]], [[Reconnect Grace]]
- **Notes:** Leaving a side returns the wallet to its pool. Only its owner is sent a balance, with the most any one teammate could give (`MostOfAMate`), but not who.

### Money Request (`MoneyRequests`)
A pilot in the hangar who is short for a ship asks their side for exactly the missing credits ("Ask for 150" beside Launch). Every teammate who has that much gets a prompt and pays it with the key that accepts an order. The first one pays; the money goes into the asker's [[Wallet / Payday]], and nothing launches by itself.
- **Frequency:** Occasional
- **Key Files:**
  - `server/Sim/MoneyRequests.cs` — one open request per pilot, when it is over, who may pay it
  - `client/scripts/ui/ShipLoadout.cs` — `LaunchCost`, `RefreshLaunchGate`; `client/scripts/ui/AnswerPrompt.cs` — the prompt
  - `tests/PayTest/`, `tests/CommsTest/`
- **Related:** [[Wallet / Payday]], [[Commander Order]]
- **Notes:** The client names the amount, since only it knows the loadout that will be paid for; the server refuses more than one teammate has. A request ends after 30 seconds, or when it is paid, the pilot launches or leaves the side, or the team can pay the ship. "Ask for 500" in the Pilots screen is only a chat line.

### NativeAOT Server (static contexts)
How the sim server ships: `dotnet publish` compiles it ahead-of-time into one native executable (no JIT, no .NET runtime in the container), while `dotnet run`/`build` and every test suite stay on the JIT. The consequence that shapes server code: **no runtime reflection over our own types** — serialization is source-generated, and the trim/AOT warnings are build errors.
- **Frequency:** Occasional (any new JSON body, YAML block class, or server dependency)
- **Key Files:**
  - `server/SimServer.csproj` — `PublishAot`, the IL-warnings-as-errors list, the vetted-dependency warning collapse
  - `server/Net/ServerJson.cs` — `LobbyHttpJson` / `LobbyWsJson` source-generated JSON contexts + every lobby wire DTO
  - `server/Content/ServerYaml.cs` — `ServerYamlContext` (world.yaml / maps); `factions/.../Serialization/FactionsYamlContext.cs` — the bundle
  - `factions/.../Serialization/ModelCollectionConverters.cs` — read converters for `TechSet` / `CapabilitySet` / `AttributeModifiers`
  - `server/TrimmerRoots.xml` — third-party types the trimmer must keep (SIPSorcery's SCTP cookie)
  - `server/Dockerfile` — clang build stage, `runtime-deps` final stage, the binary as entrypoint
- **Related:** [[YAML Content Pipeline]], [[WebRTC]], [[Game Server]]
- **Notes:** "Static context" = YamlDotNet's source-generated type inspector/object factory; a new YAML-bound **class** needs one `[YamlSerializable(typeof(X))]` line (missing = build error `YDNG001`), a new property needs nothing. Reading ALWAYS uses the static path (JIT too) so tests exercise what production runs; YAML *writing* and `--gen-schemas` are reflection tooling and JIT-only (the native binary refuses the flag). The trap that motivated `TrimmerRoots.xml`: SIPSorcery JSON-serializes its SCTP state cookie by reflection — trimmed, ICE+DTLS still connect but the data channel never opens, so only NAT-mode joins break. Guards: `tests/ContentTest` (static reader ≡ reflection reader for every stock file), `tests/LobbyTest` `WireJsonTests` (lobby JSON byte-identical to the reflection-era output).

---

## Public Lobby & Signaling

### Public Lobby
Standalone .NET web service: game server registry, WebRTC signaling relay, server browser UI.
- **Frequency:** Common
- **Key Files:**
  - `public-lobby/PublicLobby.cs` — main web service
  - `public-lobby/ServerRegistry.cs` — active server tracking
  - `public-lobby/Signaling.cs` — WebRTC SDP relay
  - Live: `stellarlobby.wivuu.com`
- **Related:** [[WebRTC]], [[DIRECT-FIRST]], [[Railway Deploy]], [[Verified Listing]]
- **Notes:** Separate from gameplay servers; handles discovery and P2P setup only. Also co-hosts a single-replica Orleans silo in the same process (`public-lobby/Hosting/OrleansHosting.cs`, `public-lobby/Grains/`) — entity grains are the sole writers of their own Postgres rows through EF Core (ADR-0002); ADO.NET clustering/reminders share the lobby's Postgres by default (`LOBBY_ORLEANS_CLUSTERING=adonet`), or run in-memory for dev/tests (`=localhost`). `GET /health/orleans` checks the silo is taking grain calls. Listing routes require identity (WP1.4): `GET /servers` and `GET /servers/events` need a player bearer (anonymous sees no list); `POST /servers` needs a server bearer (Verified) or, only with `ALLOW_UNVERIFIED_SERVERS=true`, none at all (Unverified) — see [[Verified Listing]].
- **Ubiquitous language:** identity/ranking terms (Player / Pilot / Match / Listing / Operator / Verified / Ban) are defined in `public-lobby/CONTEXT.md`; use those words for anything the service persists

### Admin Console
`/admin`: the public lobby's moderation surface — searchable game servers, players and matches, plus [[Ban]] and complete player deletion. Admin role comes from `LOBBY_ADMINS` at sign-in.
- **Frequency:** Occasional
- **Key Files:**
  - `public-lobby/Pages/Admin.cshtml(.cs)` — the three-tab console
  - `public-lobby/Pages/AdminServer.cshtml(.cs)`, `AdminPlayer.cshtml(.cs)`, `AdminMatch.cshtml(.cs)` — the detail pages
  - `public-lobby/Pages/AdminModeration.cs` — applying a ban and its side effects
  - `public-lobby/Grains/QueryGrain.cs` — every list and detail read
- **Related:** [[Ban]], [[Public Lobby]], [[Verified Listing]]
- **Notes:** Entirely server-rendered — tabs, filter chips and dialogs are query-string states of the same pages, so every state has a URL and every mutation is an antiforgery-protected form POST. Route table and what a ban stops: `public-lobby/README.md` "The admin console".

### Ban
A reversible bar on a player or a game server, with a reason and either an expiry or none; five columns on `players`/`game_servers`, read through `PublicLobby.Data.Bans.InForce`.
- **Frequency:** Occasional
- **Key Files:**
  - `public-lobby-data/Bans.cs` — the in-force rule (expiry is evaluated at read time; nothing sweeps)
  - `public-lobby/Auth/LobbyBearerAuthentication.cs` — where a player ban bites every bearer request
  - `public-lobby/PublicLobby.cs`, `public-lobby/Api/MatchEndpoints.cs` — where a server ban bites (403, never 401)
- **Related:** [[Admin Console]], [[Verified Listing]], [[Public Lobby]]
- **Notes:** A banned game server is refused with **403** everywhere, never 401 or `invalid_grant` — the sim server reads those as "refresh" and "re-pair", which would loop it instead of stopping it (`server/Net/LobbyRegistrar.cs`). Banning the **operator** is the durable lever: a banned game server can be re-paired under a fresh id, a banned account cannot. Defined in `public-lobby/CONTEXT.md`.

### ServerRegistry
Directory of active game servers: hostname, port, player count, faction mix, Verified/Unverified status.
- **Frequency:** Common
- **Key Files:**
  - `public-lobby/ServerRegistry.cs` — registry logic; `IServerRegistry.Register(req, publicEndpoint, ListingIdentity?)`, `ListingIdentity(GameServerId, OperatorName)`
  - `public-lobby/PublicLobby.cs` — registry queries; `POST /servers` resolves the caller's bearer into a `ListingIdentity` (server bearer) or `null` (Unverified, gated by `ALLOW_UNVERIFIED_SERVERS`)
- **Related:** [[Public Lobby]], [[Verified Listing]]
- **Notes:** Periodically probed for health; stale entries auto-removed. Still in-memory (plan §1.4 slice 1) — Verified/GameServerId/OperatorName are set once at registration from the caller's identity, never from the request body.

### Game Server
Durable, operator-owned server identity minted at the first device-code approval (`public-lobby/CONTEXT.md`); a Listing is its live registration.
- **Frequency:** Common
- **Key Files:**
  - `public-lobby/Grains/GameServerGrain.cs` — single writer of `game_servers` (ranked flag, last listed)
  - `server/Net/LobbyRegistrar.cs`, `server/Net/LobbyAuthSession.cs` — device-code pairing, `SIM_AUTH_FILE` credential
  - `public-lobby/Pages/ServerHistory.cshtml` — `/servers/{id}/history`
- **Related:** [[Verified Listing]], [[Ranked]], [[Public Lobby]]

### Ranked
Admin-granted standing (`/admin` toggle) that lets a game server's results move the global Ladder; the lobby's `RANKED_RESULTS` trust level (`flagged` default, `authenticated`) decides whether the flag matters.
- **Frequency:** Occasional
- **Key Files:**
  - `public-lobby/Grains/MatchGrain.cs` — counted/ranked snapshot at result acceptance
  - `public-lobby/Grains/PlayerGrain.cs` — `ApplyMatch` folds ranked matches into `players` aggregates
  - `public-lobby/Pages/Ladder.cshtml`, `public-lobby/Grains/QueryGrain.cs` — global + per-server ladders
- **Related:** [[Game Server]], [[Match Scoreboard]]

### Listing Game
What a listing says about its game, so that a player can judge it before joining: map, sectors and gates for the [[Star Chart]], when the match started, team names, and the rules (win condition, starting credits, fog, drones). The game server sends it, the lobby checks and caps it, and only signed-in game clients get it. Optional: a server that sends none is listed without it.
- **Frequency:** Occasional
- **Key Files:**
  - `shared/Lobby/LobbyContracts.cs` — `ListingGame`, `ListingSector`, `ListingRules`
  - `server/Net/LobbyStatus.cs` — builds it, `LobbyRegistrar.cs` sends it; `public-lobby/ListingGames.cs` — `Clean`
- **Related:** [[Public Lobby]], [[Match Browser]]

### Verified Listing
A Listing whose Game Server authenticated with the public lobby (WP1.1 device-code flow) when it
registered — see `public-lobby/CONTEXT.md`'s "Listing"/"Operator"/"Verified" entries for the
ubiquitous language. `ServerEntry.Verified` is bound to the Game Server id + the Operator's current
display name (`GameServerId`/`OperatorName`); an Unverified listing has neither, exists only when
`ALLOW_UNVERIFIED_SERVERS=true`, and can never receive join tokens or deliver results (plan §1.2).
- **Frequency:** Common
- **Key Files:**
  - `public-lobby/PublicLobby.cs` — `POST /servers` auth decision (server bearer → Verified + `GameServerGrain.OnListed`; player bearer → 403; no/invalid bearer → Unverified iff `ALLOW_UNVERIFIED_SERVERS`)
  - `public-lobby/ServerRegistry.cs` — `ListingIdentity`, `IServerRegistry.Register`
  - `public-lobby/Grains/GameServerGrain.cs` — `game_servers` row, `LastListedAt` (self-throttled to once/minute, refreshed on every `/servers/ws` ping/update from a Verified listing)
  - `tests/PublicLobbyTest/ListingTests.cs` — auth-decision coverage
- **Related:** [[Public Lobby]], [[ServerRegistry]]
- **Notes:** `GET /servers` and `GET /servers/events` require a player bearer (plan §1.5: anonymous accounts see no server list at all, verified or not).

### Listing Resume (resume grace)
A game server whose `/servers/ws` socket **drops** (no close frame) reconnects to the SAME listing
instead of registering a new one: the lobby holds a dropped listing for the resume grace
(`LOBBY_SERVER_RESUME_GRACE_SECONDS`, default 30 s) and accepts a new socket carrying the same
`sessionId` + `secret`. Same listing id (join tokens stay valid), no token refresh, no churn in the browser.
- **Frequency:** Occasional
- **Key Files:**
  - `server/Net/LobbyRegistrar.cs` — `HoldListingAsync` (jittered resume steps, then register afresh), `RunWsAsync` (`WsEnded`: Rejected / Failed / Dropped, with lifetime + reason), ping/pong keepalive timeout
  - `public-lobby/PublicLobby.cs` — `/servers/ws` teardown: goodbye removes, drop holds for the grace, a stopping lobby closes every socket "going away"
  - `public-lobby/ServerConnectionManager.cs` — `Connect` generations, supersede-on-resume, `IsLatest`
  - `tests/PublicLobbyTest/ServerSocketTests.cs` — drop/resume, double drop, grace expiry, goodbye, supersede, DELETE
- **Related:** [[ServerRegistry]], [[Verified Listing]], [[Game Server]]
- **Notes:** Only a goodbye (`NormalClosure`), a `DELETE`, or an expired grace removes the listing.
  A lobby restart refuses every resume (the new process never knew the session), so servers register
  afresh. Separately, a game server keeps its credential through anything short of an explicit
  `invalid_grant` (`LobbyAuthClient`/`LobbyAuthSession`): a PaaS edge's 502 during a deploy once burned
  one (2026-10-24).

### Signaling
WebRTC SDP offer/answer relay: matches peers for connection negotiation.
- **Frequency:** Common
- **Key Files:**
  - `public-lobby/Signaling.cs` — offer/answer routing
  - `server/Net/WebRtcListener.cs` — server-side SDP handler
  - `shared/Net/WebRtcSdp.cs` — SDP parsing
- **Related:** [[WebRTC]], [[DIRECT-FIRST]]
- **Notes:** Stateless relay; no TURN fallback in current design

---

## Testing & Validation

### Flight Model Determinism Test
Golden-file regression test: confirms server physics matches replayed client path deterministically.
- **Frequency:** Domain-specific
- **Key Files:**
  - `tests/FlightModelTest/` — test suite
  - `shared/FlightModel.cs` — golden reference
- **Related:** [[Flight Model]]
- **Notes:** All tests pass as of 2026-06-12; any failure is a real regression

### Missile Test
Validates missile mechanics: acceleration, seeker targeting, chaff substitution.
- **Frequency:** Domain-specific
- **Key Files:**
  - `tests/MissileTest/` — test cases
- **Related:** [[Missile]], [[Seeker]], [[Chaff]]

### Frame Probe (`--frame-probe`)
Opt-in recording of every client frame: where its time went (script / tweens and deferred / draw / waiting), pipelines compiled, garbage collections, and named marks from the code that ran. `--frame-probe=<csv>` writes them all; slow frames are also logged. `--frame-probe-fx` opens the hangar, launches, plays each blast twice and quits.
- **Frequency:** Occasional
- **Key Files:**
  - `client/scripts/FrameProbe.cs` — flags, CSV columns, `Mark`
- **Related:** [[Warm-Up (`RenderWarmup` / `MethodWarmup`)]]
- **Notes:** Put the flags BEFORE `--` and set `SA_DISPLAY_PREFS=1`, or the run measures without the default anti-aliasing. A second run is always "warm"; a true first-session run needs an empty Metal/driver cache.

### Garbage Pacing
The client collects its garbage 1 MB at a time (`GcPacer.Tick`, once a frame) instead of waiting for the runtime, which lets about 8 MB pile up and then stops a big fight for 10 to 20 ms.
- **Frequency:** Rare
- **Key Files:**
  - `client/scripts/GcPacer.cs` — called by `WorldRenderer._Process`
- **Related:** [[Frame Probe (`--frame-probe`)]]
- **Notes:** A pause lasts as long as what survives it, and everything that wraps an engine object survives once: a node looked up by name, a string turned into a `StringName`. Keep those out of code that runs per ship and per frame.

### Stress Run (`--stress`, `--tick-stats`, `--stress-cam`)
A scripted load for performance runs: the server puts a crowd of ships and stations in the first sector and makes them fly, shoot and die on a schedule (`--stress "ships=100,fire=1,kill=10@4"`), and the client looks at the middle of it. The ships never run dry and only die when told to, so two runs compare. `[tick-stats]` lines give the server's tick times.
- **Frequency:** Occasional
- **Key Files:**
  - `.claude/skills/stress-test/` — the runner (`stress.py`), the scenarios and the catalog of performance problems
  - `server/Sim/StressPlan.cs`, `server/Sim/Simulation.Stress.cs`, `server/TickStats.cs` — the load and the server's numbers
  - `client/scripts/StressCam.cs` — the camera
- **Related:** [[Frame Probe (`--frame-probe`)]]

### Content Validator
Ensures YAML content compiles consistently: no missing references, type safety.
- **Frequency:** Common
- **Key Files:**
  - `shared/ContentValidator.cs` — validation logic
  - `server/Content/ContentLoader.cs` — pre-boot checks
- **Related:** [[YAML Content Pipeline]], [[Def]]
- **Notes:** Runs at server startup; aborts boot on schema violations

---

## Distribution & Updates

### Game Launcher
The small themed **Avalonia** app (`launcher/`) that players actually start. It is the Velopack main executable on Windows/macOS/Linux: it owns the install/update hooks, the update UX (check → download → apply → restart) and crash recovery, then runs the Godot client as a **direct child process**. NOT a weapon launcher (that is [[Missile]] / `launchers.yaml`) — always say "Game Launcher". The game takes **no** Velopack dependency.
- **Frequency:** Domain-specific
- **Key Files:**
  - `launcher/Core/Flow/LauncherFlow.cs` — the UI-free state machine (`LauncherView` out, `LauncherCommand` in); `launcher/Core/Update/VelopackUpdateService.cs` — the only Velopack-shaped code; `launcher/Core/Game/GameLocator.cs` — where the game sits inside a package
  - `launcher/App/Program.cs` — the load-bearing `Main` order (hooks → single-instance lock → `VelopackApp` with auto-apply OFF → UI); `launcher/App/Views/MainWindow.cs` — a pure view of `LauncherFlow.View`
  - `launcher/README.md` (flags, layout), `docs/RELEASING.md`, `docs/adr/0004-game-launcher-fronts-velopack.md`
  - `tests/LauncherTest/` (flow + invariant fuzz + guards), `scripts/launcher-e2e.ps1` (real install → update → play), `tools/launcher-stubgame/`
- **Related:** [[Launcher Handoff]], [[Update Feed / Channel]], [[UI Design System]]
- **Notes:** THE invariant: **no update is downloaded or applied while a game is alive** (own child OR an adopted orphan) — a Velopack apply on Windows kills every process under the install root. The launcher stays resident-but-hidden while the game runs (required on Linux: the AppImage mount dies with it). Package layout: Windows `current\StellarLauncher.exe` + `current\game\…`; Linux the same inside the AppImage's `usr/bin`; macOS the pristine Godot `.app` nested at `Contents/Helpers/` of the launcher bundle. NativeAOT on Windows + macOS, self-contained JIT on Linux. Look = that of the game's menus, from its own `DesignTokens.cs` (see DESIGN.md → *Game Launcher*).

### Asteroid Textures
Not in the download: each computer makes them once, from the rocks' settings files (`RockCache`, `RockSkin`). The [[Game Launcher]] does it before Play unlocks; the game does it in the background when they are missing.
- **Key files:**
  - `asteroids/` — the generator; `RockCache.cs` names, saves and finds the files
  - `launcher/Core/Rocks/RockBaker.cs` + `LauncherState.MakingRocks` — the launcher's step
  - `client/scripts/world/RockSkins.cs` — puts them on the materials
- **Related:** [[Game Launcher]], [[Launcher Handoff]]
- **Notes:** The file names hash the settings and the generator's code: change either and every player's computer makes them again.

### Launcher Handoff
The two-way contract between the [[Game Launcher]] and the game, in ONE file compiled by both: `shared/LauncherContract.cs`. Launcher → game: env `SA_LAUNCHER=1` ("you run under the launcher") and `SA_LAUNCHER_UPDATE` (`<semver>` = that release is available · `none` = checked, nothing newer · absent = the launcher does not know). It also passes `SA_ROCKS`, the folder with the [[Asteroid Textures]]. Game → launcher: its **exit code** — `0` quit, **`85`** = the player pressed Update now in the server browser, anything else = crash notice.
- **Frequency:** Domain-specific
- **Key Files:**
  - `shared/LauncherContract.cs` — the constants (linked into `launcher/Core`, referenced by the client through `Shared.csproj`)
  - `client/scripts/LauncherHandoff.cs` — env detection + the "started without the launcher" redirect; `client/scripts/ServerLobbyOverlay.cs` (`CheckUpdateAsync` / `ShowUpdateBanner`) — Update now row; `ConnectionManager.QuitGracefully(int exitCode)`
  - `launcher/Core/Game/GameExitCodes.cs` — classification (SIGINT/SIGTERM/`STATUS_CONTROL_C_EXIT` are "told to stop", not crashes); `launcher/Core/Game/GameProcess.cs` — sets the env
- **Related:** [[Game Launcher]], [[Update Feed / Channel]]
- **Notes:** Without the env (dev run, editor, plain zip) the game keeps its notify-only "download" banner (`UpdateChecker`). Update now only exists in the server browser, so it can never fire mid-match. A Dock/taskbar pin on the packaged game binary would bypass the launcher forever — `LauncherHandoff.TryRedirectToLauncher` relaunches through it (`SA_NO_LAUNCHER_REDIRECT=1` opts out).

### Update Feed / Channel
Where installed clients and game servers find updates: the repo's **GitHub Releases**. Each release carries,
per desktop OS, a `releases.<win|osx|linux>.json` feed plus `-full.nupkg` / `-delta.nupkg` packages, and, per
server arch, `releases.server-linux-<x64|arm64>.json` plus its own full/delta packages and the
`.AppImage` itself (all Velopack). *Channel* has two meanings — Velopack's own channel (`win`/`osx`/`linux`
for the desktop client, `server-linux-x64`/`server-linux-arm64` for the game server, each fixed by the
package) and the launcher's **Stable / Beta** preference (Beta = also GitHub pre-releases, i.e. tags
containing `-`); a game server's equivalent is `SIM_UPDATE_PRERELEASE` (see [[Server Auto-Update]]).
- **Frequency:** Domain-specific
- **Key Files:**
  - `.github/workflows/release.yml` (`prepare → import → package ×3 + package-server ×2 → server-image → publish`; the client half is
    `package-clients.yml`),
    `scripts/package-clients.ps1` / `scripts/package-server.ps1` (the packaging entry points, CI and local),
    `.github/workflows/package-dryrun.yml` / `server-update-dryrun.yml`
  - `launcher/Core/Update/VelopackUpdateService.cs` — `GithubSource`, or `--launcher-feed=<dir|url>` for a
    folder feed; `server/Update/VelopackUpdateBackend.cs` — the server's twin, `SimpleWebSource` on
    `releases/latest/download` (no GitHub API quota) unless `SIM_UPDATE_PRERELEASE`/`SIM_UPDATE_FEED`
  - `docs/RELEASING.md` — assets, limits, signing, failure recovery
- **Related:** [[Game Launcher]], [[Server Auto-Update]], [[Release Advert]]
- **Notes:** One unauthenticated GitHub API call per check (60/h/IP) — failures are silent and never block PLAY.
  The server's own feed read is a plain CDN GET instead (no quota to share across a fleet behind one IP).
  Deltas chain up to 10 releases (desktop) and fall back to the full package. `vpk` (root `dotnet-tools.json`)
  and the `Velopack` NuGet must be the SAME version. No `zstd` on the build machine ⇒ vpk silently writes
  bsdiff deltas the updater rejects (the package script refuses to run). No single packaged file may reach
  1 GiB — on Linux the package *is* one file, so the limit applies to the whole AppImage.

### Server Auto-Update
A game server updating itself through Velopack once nobody would notice: no download or apply while a
player is connected, and the swap only after an idle window of zero connections, behind a closed
[[Update Drain]]. Gated by `SIM_AUTO_UPDATE` (`off`/`warn`/`on`, default `on` in a container else `warn`) —
`on` needs a packaged (Velopack) Linux install and degrades to `warn` otherwise, logged once at boot.
- **Frequency:** Domain-specific
- **Key Files:**
  - `server/Update/AutoUpdateOptions.cs` — flags/env, `Resolve`; `ServerUpdateCoordinator.cs` — the state
    machine (`Idle → Offered → Draining → Restarting`), `TimeProvider`-driven, one public `StepAsync` so
    tests drive it tick by tick instead of sleeping
  - `server/Update/VelopackUpdateBackend.cs` — the real backend (mirrors
    `launcher/Core/Update/VelopackUpdateService.cs`); `VelopackBootstrap.cs` — Linux/`$APPIMAGE` detection +
    auto-apply-on-startup OFF; `SimulatedUpdateBackend.cs` — the `SIM_UPDATE_SIMULATE` dev harness
  - `server/Update/UpdateAttemptStore.cs` — the restart-loop guard (2 failed attempts suspend a release)
  - `server/Logging/Log.Update.cs` — the `update-state <Name> …` line every transition emits (EventIds
    1801-1832; a stable grep target for `scripts/server-update-e2e.ps1` and operators alike)
  - `tests/ServerUpdateTest` — options/coordinator/hub-gate/state-path suites plus a 400-random-timeline
    invariant fuzz
- **Related:** [[Release Advert]], [[Update Drain]], [[Server Notice]], [[Game Launcher]],
  [[Update Feed / Channel]]
- **Notes:** The coordinator only ever reacts to a [[Release Advert]] or its own slow safety-net poll (first
  check 60 s after boot, then every 6 h, skipped while the lobby link is up and has advertised) — it never
  polls GitHub on its own while listed. Version identity, in order: installed (Velopack) → assembly `-p:Version` →
  `SIM_BUILD_VERSION` (`scripts/run-server.ps1` sets it from `git describe`) → unknown (never compares, never
  warns). `SIM_UPDATE_RESTART=exit` (the default in a container or under systemd) exits code `85` for a
  supervisor to relaunch; `relaunch` (a server started by hand) starts the new build itself once this
  process has exited — a few lines of `/bin/sh` outside the package (`server/Update/Relauncher.cs`), not
  Velopack's `UpdateNix start`, which ran the new build inside the old version's mount and never released
  it. Decision + rejected alternatives:
  `docs/adr/0005-game-servers-self-update-via-velopack.md`.

### Release Advert
The public lobby telling every connected game server and every player's server browser that a released
version exists — "the advert is a doorbell; Velopack is the truth": it names a version and nothing else, so
the receiving side still asks the real Velopack feed what to install and whether it's actually newer.
Delivered as a `release` frame on `/servers/ws` (right after `ok`, and again on a rise) and a `release` event
on `/servers/events` (after the `snapshot`, exempt from the `?protocol=` filter — a stale-protocol client
staring at an empty list is exactly who needs to hear it). `GET /release` answers the same numbers
anonymously.
- **Frequency:** Domain-specific
- **Key Files:**
  - `public-lobby/ReleaseAdverts/ReleaseState.cs` — `Baked` (`LOBBY_RELEASE_VERSION`) / `Confirmed` (polled) /
    `Latest` = max of both; `ReleaseWatcher.cs` — the one poller (`LOBBY_RELEASE_FEED_URL`,
    `LOBBY_RELEASE_POLL_SECONDS`); `ReleaseFeed.cs` — pure `releases.<channel>.json` parser
  - `public-lobby/ServerConnectionManager.cs` (`ReleasePush`, `BroadcastRelease`), `LobbyEventBus.cs`
    (`LobbyEventKind.Release`)
  - `shared/ReleaseVersion.cs` — the ONE semver comparison the lobby's max, the server's doorbell and the
    client's nudge all share (leading-`v` tolerant, pre-release ordered)
  - `apphost/Hosting/RailwayDeployer.cs` — stamps `LOBBY_RELEASE_VERSION` from `git describe --tags
    --abbrev=0 --exclude "*-*"` on a lobby deploy (an explicit value wins; no tag leaves Railway untouched)
  - `public-lobby/CONTEXT.md` — language
- **Related:** [[Server Auto-Update]], [[Update Feed / Channel]], [[Public Lobby]]
- **Notes:** Servers are told `Latest` (`max(baked, confirmed)`) — an early advert only costs a no-op check.
  Clients are told `Confirmed` only (never `Baked`) — an early "UPDATE READY" would send a player through the
  Game Launcher and straight back having installed nothing. A server the lobby can't reach (unlisted, an
  old lobby, or its link is down) gets no advert at all and relies on [[Server Auto-Update]]'s own safety-net
  poll instead.

### Update Drain
The closed front door a game server holds while it swaps its own package in: `IUpdateGate.TryBeginDrain()`
is one atomic "nobody is connected, and from now on nobody gets in" question, so a `Hello` can never land
between the coordinator seeing zero connections and the apply starting. A `Hello` arriving while draining is
refused with `RejectMessage.CodeUpdating` (3, "server updating") rather than a generic disconnect.
- **Frequency:** Domain-specific
- **Key Files:**
  - `server/Net/ClientHub.Update.cs` — `TryBeginDrain`/`EndDrain` (one `_gateLock`), `TryAdmit` (the Hello
    path's registration, made atomic against draining), `SendStandingNotice`
  - `server/Update/ServerUpdateCoordinator.cs` — `FinishDrainAsync` (bounded ~10 s wait for `IsQuiescent`,
    else `EndDrain` and retry later rather than refuse players indefinitely)
  - `shared/Net/Messages.cs` — `RejectMessage.CodeUpdating` / `ReasonUpdating`
  - `tests/ServerUpdateTest/HubGateTests.cs` — the parked-`Hello`-inside-a-blocking-JWKS-fetch race, against
    the real `ClientHub`
- **Related:** [[Server Auto-Update]], [[Reconnect Grace]], [[Join Token]]
- **Notes:** The race is real: a Verified listing awaits the join-token check between reading the `Hello` and
  registering the client, and during that wait the connection doesn't count toward `ConnectionCount` yet —
  one lock covers both the admit path and the drain check. The drain closing and the standing
  [[Server Notice]] changing share that same lock, so a joiner can never be handed a notice that was already
  withdrawn.

### Server Notice
A standing notice from the server itself, as opposed to a chat line that scrolls away: `ServerNoticeMessage`
(id 34, protocol 43), sent reliably to everyone when it changes and to every later joiner, surviving the
mid-session re-Welcomes a match start or a fog team change sends — cleared only on a fresh connection. Today
there is one kind, `KindUpdatePending`: the release the server will restart onto. Renders as a Game Lobby
banner (chrome `BarPanel` + `AlertBox` Warn tone) plus one ★ system chat line, so pilots already in flight
see it too.
- **Frequency:** Domain-specific
- **Key Files:**
  - `shared/Net/Messages.cs` — `ServerNoticeMessage` (`Kind`, `Version`; `KindNone`/`KindUpdatePending`)
  - `server/Net/ClientHub.Update.cs` — `SetServerNotice`/`AnnounceSystem`, the standing-notice send-on-join
  - `client/scripts/net/FrameApplier.cs` (case 34), `GameNetClient.cs` (`ServerNotice` property +
    `ServerNoticeChanged` event), `NetTypes.cs` (`ServerNotice` record struct), `client/scripts/Lobby.cs`
    (`BuildNoticeStrip` / `RefreshServerNotice`), `ConnectLinkModal.cs` ("⚠ SERVER UPDATING" on reject code 3)
- **Related:** [[Server Auto-Update]], [[Update Drain]], [[Protocol]]
- **Notes:** Cleared only in `BeginConnect()`/`ResetSession()`, never on a mid-session Welcome — a notice must
  not silently vanish just because a match started or fog reassigned a team. No new UI component: the Game
  Lobby's notice strip reuses `AlertBox`'s existing Warn tone (see DESIGN.md).

### Asset Verification (`--verify-assets`)
`<game> --headless --verify-assets=<report file>`: the game builds every base, ship and catalog asteroid model through the real loaders — imported scene present AND collision model built ([[Collision Model Fault]]) — writes a report whose first line is `ASSET_VERIFY: OK …` (with how many models came from collision sidecars vs raw `.glb` — all sidecars, in a package) or `ASSET_VERIFY: FAIL …` (one line per model, with the reason), and quits (exit 0 / 1) before any menu, account or network code matters (`AuthSession` stands down so an abandoned token rotation can never sign the developer out). It is the release gate: `scripts/verify-game-assets.ps1` (`Test-GameAssets`) runs the STAGED, already re-signed game with it, and `package-clients.ps1` / `export-clients.ps1` refuse to package a build that fails.
- **Frequency:** Domain-specific (packaging / CI)
- **Key Files:**
  - `client/scripts/AssetVerify.cs` — flag parsing, the check, the report
  - `scripts/verify-game-assets.ps1` — `Test-GameAssets`; the REPORT is the verdict, not the exit code (headless Godot .NET can die in shutdown after doing its job)
  - `scripts/package-clients.ps1` (step 3b), `scripts/export-clients.ps1` (`Assert-GameAssets`)
- **Related:** [[Collision Model Fault]], [[Game Launcher]], [[Update Feed / Channel]]
- **Notes:** It runs the ARTIFACT on purpose — this class of failure does not exist from source (res:// is the project folder, every raw file is on disk). `-FakeGame` packages skip it (a stub has no models). A game flag, so it goes before any `--`.

## Tools & Utilities

### ship-gen
YAML-to-GLB pipeline: converts modular hull part definitions into 3D models with baked PBR and HP (hardpoint) nodes.
- **Frequency:** Common
- **Key Files:**
  - `tools/ship-gen/` — generation logic
  - `server/Content/core/*.yaml` — hull part definitions
- **Related:** [[GLB]], [[Hull]], [[SimModel]]
- **Notes:** Canonical scout/fighter/bomber/pod wired into ShipModelLoader; output embeds textures

### Spatial Audio
3D sound positioning: plays effects anchored to world position, pans and attenuates based on listener.
- **Frequency:** Common
- **Key Files:**
  - `client/scripts/SfxManager.cs` — `SfxId` → `.ogg` contract; `PlayAt` (3D), `PlayCockpit` (own-hull, SFX bus), `PlayUi` (UI bus)
  - `SfxManager.PlayShot` — a gun's sound, by the file names in its def (`fire-sound`, `spin-up-sound` in weapons.yaml and expendables.yaml). The next shot of the same gun restarts it, so sustained fire repeats the attack and the tail is heard when it stops
  - `client/scripts/EngineGlow.cs` — a ship's engine, hum, turn thrusters and booster (`interior-sound`, `exterior-sound` in equipment.yaml), which change when we look out of its cockpit or a turret
  - `client/scripts/WorldLoop.cs`, `StationSounds.cs` — what hums in one place: gates, construction, stations
  - `client/scripts/CockpitCues.cs` — edge latches for cues read off per-frame levels (see Cockpit Cue)
  - `client/assets/audio/` — the streams, mostly Allegiance originals from `pick-assets/sound-effects`
  - `audio-index.md` — every Allegiance sound file → the engine event it played; a new cue uses the file Allegiance bound to that event, copied verbatim under our own name for it (see Notes)
- **Related:** [[VFX]], [[Client-Side Hit Sparks]]
- **Notes:** Only the 16 nearest ships that can be heard play their engines; blasts pick one of three sounds by radius (`SfxManager.BlastOf`); volume per bus (Master/SFX/Engines/Ambient/UI/Voice) in Settings → AUDIO. **File names** say what a sound is for in our game, never the original's file name: `<group>_<thing>[_<number>][_<event>].ogg`, snake_case, e.g. `weapon_gat_gun_1_fire`, `hit_hull_2`, `explosion_small`. Groups: `weapon`, `hit`, `explosion`, `ship`, `world`, `station`, `cockpit`, `ui`, `chat`, `voice` (see [[Voice Line]]). The number is a weapon's level, or one of several takes picked at random; `_loop` marks a sound that repeats. Guns that share a sound share one file

### Voice Line
What the ship's computer or a pilot on the radio says, in Allegiance's recordings. The computer warns about our own ship (hull critical, out of ammo, reloading), counts down a ripcord, and reads the side's alerts and what its drones have to say; the radio speaks the quick calls, our own too; a station's loudspeakers make announcements in the hangar. The computer and the radio each have a queue, so neither talks over itself: our ship's warnings go ahead of the alerts, a line already waiting isn't taken twice, and one that waited 10 seconds is dropped.
- **Frequency:** Common
- **Key Files:**
  - `client/scripts/Voice.cs` — the speakers on the "Voice" bus: `Ship`, `News`, `Radio`, `Count`, `InHangar`
  - `client/scripts/VoiceLines.cs` — which lines belong to an alert, a quick call or a `SpokenMessage`
  - `shared/SpokenLine.cs` — the lines the server asks for (message 58), to one pilot or a side: miners and constructors, "hold full", "no ripcord"
  - `client/scripts/VoiceQueue.cs` — the queue rules
  - `tests/VoiceTest/` — every line has its file and every file its use
- **Related:** [[Alert (`AlertWatch`)]], [[Quick Call]], [[Cockpit Cue]], [[Spatial Audio]]
- **Notes:** Files are `voice_ship_*`, `voice_alert_*`, `voice_drone_*`, `voice_call_*` and `voice_hangar_*`. An alert names a base type on the wire (`AlertMessage.About`), and its model picks the recording, so upgraded tiers share one. Without a recording (a captured Teleport Receiver, "Look at my target.") only the usual sound plays

### Cockpit Cue
A one-shot sound for something happening to the player's OWN hull or match — dock, launch, warp,
shield down/up, hull critical, payday, match start. Plays non-positionally (`SfxManager.PlayCockpit`
for hull events on the SFX bus, `PlayUi` for alerts), because the event has no stable world point: the
ship docks, teleports, or is the listener.
- **Frequency:** Occasional
- **Key Files:**
  - `client/scripts/CockpitCues.cs` — `HullCues` (fed by `SystemRing` from `HudSubject`, so a gunner hears the hull they ride), `MatchCues` (fed by `Hud`), `LowCue`, `LoadCue` and `RosterCue` (fed by `HudAlerts`, mostly for the voice)
  - `tests/CockpitCuesTest` — the latch rules: silent re-seed on a new hull or connection, once per edge, no alarm on the killing blow
- **Related:** [[Spatial Audio]]
- **Notes:** A cue whose trigger is a level (hull, shield, phase, credits) must be edge-detected there, or it replays every frame

### Aspire AppHost (`apphost/`)
The .NET Aspire distributed-application host that orchestrates the local dev stack and replaced
the PowerShell deploy scripts (`scripts/run-server.ps1` / `run-client.ps1` remain for running
against the HOSTED public lobby). `aspire run` (foreground, dashboard attached) or `aspire
start` (background, for agents/harnesses) brings up a Postgres container, applies the public
lobby's EF Core migrations, then starts `public-lobby` (`http://localhost:8091`) and `server`
(`ws://localhost:8090/game`). Aspire 17: the AppHost is a plain `Microsoft.NET.Sdk` project with NO
ProjectReference to the lobby or server; both are added by path (`AddDotnetProject`) and compiled by
Aspire's coordinated pre-start build, so a lobby/server compile error fails that resource (see its
console log) instead of the AppHost build.
- **Frequency:** Common
- **Key Files:**
  - `apphost/AppHost.cs` — resource graph (Postgres, `lobby`, `server`, `client`, `launcher`) + custom commands
  - `apphost/Hosting/GameLauncher.cs` — the [[Game Launcher]] as an explicit-start resource for UI review + its `show` command
  - `.env` / `.env.example` — read by both `docker compose` and the AppHost; every `KEY=VALUE`
    becomes a parameter in kebab-case (`SIM_AUTOSTART=1` → `sim-autostart`); every knob is an
    optional parameter (an explicit empty value such as `SIM_PUBLIC_NAME=` stays empty; unset ones
    are left out of the environment), so only `godot-path` can prompt in the dashboard, where it
    can be saved to user secrets
  - `apphost/.local/` — untracked per-workstation state: the server's `sim-cache/` and the paired
    `lobby-auth.json` device-code credential
- **Related:** [[Public Lobby]], [[Game Server]], [[Ranked]]
- **Notes:** The `client` resource builds the client C# then launches Godot, resolving the Godot
  binary the same way `scripts/godot-bin.ps1` did (GODOT env → `godot.executablePath` user secret →
  PATH → standard install dirs), prompting in the dashboard if none resolve. The server registers under `sim-public-name` but stays
  unlisted until `aspire resource lobby approve-device-code --user-code XXXX-XXXX` (dashboard button)
  approves the code printed in its log; approved = Verified, which refuses direct `--host` joins
  (`join token required`), so harness runs then use `--mode lobby --seed-dev-login --godot-args
  "--join-listing=<name> --autofly"` (`--seed-dev-login` mints a dev player and overwrites the
  client's `user://auth.json`). `aspire resource
  client launch --mode <direct|lobby|autofly> [--godot-args "..."] [--write-movie <path>]
  [--pilot-name <name>]` starts an extra/custom client (also a dashboard button); `--godot-args` is
  one quoted, space-split string that may itself contain the `--` separator before UI-harness
  flags. `aspire do deploy-lobby` / `aspire do deploy-server` (or the dashboard's Deploy to Railway
  button) push `public-lobby`/`server` to Railway using the `railway-lobby-project` /
  `railway-server-project` / `railway-environment` parameters; the one-time manual Railway steps
  (attach Postgres, pre-deploy `--migrate`, App Sleeping off, custom domain) are unchanged. Perf
  benchmarks still run the raw Release server directly (`dotnet run --project server -c Release`)
  since Aspire builds Debug. The `launcher` resource (explicit start) builds and opens the
  [[Game Launcher]] against the local lobby for UI review — it never needs to start the game — and
  `aspire resource launcher show --view <flow|showcase|fake state> [--shot <png>]` opens any one view
  in its own data dir (own single-instance lock) or renders it off-screen. A window needs an awake
  display; `--shot` does not.

---

## Common Pitfalls & Anti-Patterns

### Order-Independent Cache / Signature Hashes
When hashing a SET of rows into a cache key or status signature, aggregate COMMUTATIVELY (XOR/sum) so iteration order can't shift the key — never an order-dependent FNV or sequential fold, and fold each owned cap/base exactly ONCE. (Historical origin: the removed SpacetimeDB `sql` had no ORDER BY and `Iter()` order was unstable across runs; the trap now lives in the Godot UI catalog status signatures.)
- **Fix:** Fold each row commutatively (XOR/sum); never rely on sequential iteration order.
- **Key File:** `client/scripts/ui/CommandSidebar.cs`, `ui/ShipLoadout.cs`

### Client No Baked Tuning Fallback
Client reads tuning only from subscribed def tables; no compile-time constant fallback.
- **Fix:** Guard (hold authority) until a def loads; never hardcode gameplay values
- **Key File:** `client/scripts/DefRegistry.cs`

### WorldConfig Cube-Law Asteroid Bloat
Asteroid count balloons with `WorldConfig` cube-law; O(entities×asteroids) collision pass.
- **Fix:** Route through per-sector spatial grid; see [[Asteroid Grid Broad-Phase]]
- **Key File:** `server/Sim/World.cs`

### SubViewport UI Gotchas
SubViewport needs explicit `World3D` for raycasts; SetAnchorsAndOffsetsPreset for code-built overlays.
- **Fix:** Assign a new World3D to each SubViewport; use preset helpers
- **Key File:** `client/scripts/ui/ModalHost.cs`

### Godot GLB Import Cache
Godot 4.6 requires explicit import of .glb files or silently falls back to engine font/placeholder.
- **Fix:** Run `godot --headless --import` after pulling new assets or changing .glb
- **Key File:** Build/CI workflows

---

## Related Documentation

- **[CLAUDE.md](CLAUDE.md)** — project-specific architecture notes and gotchas
- **[DESIGN.md](DESIGN.md)** — UI component library and design-system reference
- **[server/Content/core/](server/Content/core/)** — YAML content definitions (gameplay values)
- **[tests/](tests/)** — determinism and integration tests
