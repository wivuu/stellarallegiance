using System;
using System.IO;
using StellarAllegiance.Shared;

namespace SimServer.Content;

// The server's WORLD/SIM tuning file (content/core/world.yaml): world-scale map defaults (sector
// scale/radius, asteroid density), fog-of-war knobs, and the server-side ai/combat/mechanics/
// seeding tuning blocks. A STANDALONE YAML file, deliberately outside the faction/tech-tree
// bundle manifest — the tech tree tunes buyable gameplay/balance, a map defines the arena, and
// world.yaml tunes the server's world defaults + per-tick sim. Stock ships next to the binary
// (content/core/world.yaml); SIM_WORLD / --world points at a replacement file. Every tuning field
// is optional (kebab-case keys, YamlDotNet via ServerYaml, same as maps): an omitted key
// keeps its stock value (the shared World*Tuning field initializers).
public sealed class WorldDef
{
    /// <summary>Always 0 (singleton).</summary>
    public byte Id { get; set; }

    /// <summary>Multiplier on authored per-sector radii.</summary>
    public double SectorScale { get; set; }

    /// <summary>
    /// The single default sector radius (× SectorScale) for any sector that omits its own radius.
    /// One shared default for every sector (no per-sector-id defaults). 0/omitted -&gt; the sim's
    /// World.DefaultSectorRadius fallback; a map may override via its top-level `sector-radius`.
    /// </summary>
    public double SectorRadius { get; set; }

    /// <summary>Asteroids per unit of normalized sector volume.</summary>
    public double AsteroidDensity { get; set; }

    /// <summary>Skip the per-drone AI decision loop (benchmarking).</summary>
    public bool DebugFreezeBrain { get; set; }

    /// <summary>Force every ship's firing input false (benchmarking).</summary>
    public bool DebugNoFire { get; set; }

    /// <summary>
    /// Per-server fog-of-war toggle. Null/omitted -&gt; on at projection (default true); when off,
    /// behavior/bytes are identical to no-fog. Rides the wire (WorldConfig.FogOfWar).
    /// </summary>
    public bool? FogOfWar { get; set; }

    /// <summary>
    /// Outer "eyeball" tier multiplier on a ship's scanner range (mesh streams but isn't
    /// radar-detected). 0/omitted -&gt; 1.5 at projection. Server-side only — does NOT ride the wire.
    /// </summary>
    public double FogEyeballMultiplier { get; set; }

    /// <summary>
    /// Radar-signature multiplier applied to a ship the instant it fires (guns or missiles),
    /// decaying linearly back to 1x over <see cref="FireSignatureWindow"/>. 0/omitted -&gt; 1 at
    /// projection (off: the parts' own signatures make a firing ship louder). Server-side only — does NOT ride the wire.
    /// </summary>
    public double FireSignatureBoost { get; set; }

    /// <summary>
    /// Seconds a gun's own signature counts after a shot, and over which <see cref="FireSignatureBoost"/> decays
    /// back to 1x. 0/omitted -&gt; 0.5 at projection. Server-side only — does NOT ride the wire.
    /// </summary>
    public double FireSignatureWindow { get; set; }

    /// <summary>
    /// Radar-signature multiplier at full afterburner, ramped by the ship's live AbPower (0..1).
    /// Null/omitted -&gt; 1.0 (neutral). Server-side only — does NOT ride the wire.
    /// </summary>
    public double? BoostSignatureMult { get; set; }

    /// <summary>
    /// Radar-signature multiplier while a ship has a shield part EQUIPPED (effective capacity &gt; 0),
    /// regardless of the current pool. Null/omitted -&gt; 1.0 (neutral). Server-side only.
    /// </summary>
    public double? ShieldSignatureMult { get; set; }

    /// <summary>
    /// Radar-signature multiplier inside a dust cloud, scaled by local density (&lt;1 = hiding in
    /// dust makes a ship quieter; stacks with the sightline attenuation). Null/omitted -&gt; 1.0
    /// (neutral). Server-side only.
    /// </summary>
    public double? DustSignatureMult { get; set; }

    /// <summary>
    /// Clamp rails on the composed signature: the effective value never leaves
    /// [(base+bias)×min, (base+bias)×max]. Null/omitted -&gt; 0.1 / 8.0. Server-side only.
    /// </summary>
    public double? SignatureMinMult { get; set; }

    /// <summary>
    /// Clamp rails on the composed signature: the effective value never leaves
    /// [(base+bias)×min, (base+bias)×max]. Null/omitted -&gt; 0.1 / 8.0. Server-side only.
    /// </summary>
    public double? SignatureMaxMult { get; set; }

    /// <summary>
    /// Seconds a lost-contact ship ghost lingers before expiring on its own (re-scout / radar
    /// re-detection still clear it earlier; an eyeball glimpse re-stamps it). 0/omitted -&gt; 120 at
    /// projection. Server-side only — does NOT ride the wire.
    /// </summary>
    public double FogGhostTimeout { get; set; }

    /// <summary>
    /// Radar signature of a warp gate (aleph) for fog-of-war discovery. Null/omitted -&gt; 1.4 at
    /// projection. Server-side only — never streamed.
    /// </summary>
    public double? AlephRadarSignature { get; set; }

    /// <summary>
    /// Radar signature of an asteroid for fog-of-war discovery. Null/omitted -&gt; 2.0 at
    /// projection. Server-side only — never streamed.
    /// </summary>
    public double? RockRadarSignature { get; set; }

    /// <summary>PIG drone AI + server-side navigation/docking tuning (never streamed). Null -&gt; stock values.</summary>
    public WorldAiDef? Ai { get; set; }

    /// <summary>AI commander tuning: how a side with no pilots is run while PIGs are on (never streamed). Null -&gt; stock.</summary>
    public WorldAiCommanderDef? AiCommander { get; set; }

    /// <summary>Collision-damage / boundary-hazard tuning (server-side only). Null -&gt; stock.</summary>
    public WorldCombatDef? Combat { get; set; }

    /// <summary>Gate/docking/pod/economy/match-flow tuning (server-side only). Null -&gt; stock.</summary>
    public WorldMechanicsDef? Mechanics { get; set; }

    /// <summary>Wreck-salvage drop/physics/pickup tuning (server-side only). Null -&gt; stock.</summary>
    public WorldSalvageDef? Salvage { get; set; }

    /// <summary>Ripcord (emergency jump to a team receiver) tuning; only min-distance is streamed. Null -&gt; stock.</summary>
    public WorldRipcordDef? Ripcord { get; set; }

    /// <summary>Map-seeding shape tuning: asteroid fields/belts + base placement. Null -&gt; stock.</summary>
    public WorldSeedingDef? Seeding { get; set; }

    /// <summary>Mining/ore economy tuning (server-side only — never streamed). Null -&gt; stock.</summary>
    public WorldMiningDef? Mining { get; set; }

    /// <summary>Constructor/base-building tuning (server-side only — never streamed). Null -&gt; stock.</summary>
    public WorldConstructorDef? Constructor { get; set; }

    /// <summary>Build-pipeline tuning: the per-garrison order queue (parallel + queue limits). Null -&gt; stock.</summary>
    public WorldBuildDef? Build { get; set; }

    /// <summary>Per-pilot scoreboard weights (server-side only — never streamed). Null -&gt; stock.</summary>
    public WorldScoringDef? Scoring { get; set; }

    /// <summary>Station capture and the conquest win (only shield-down-fraction is streamed). Null -&gt; stock.</summary>
    public WorldStationsDef? Stations { get; set; }

    /// <summary>Crew-served turret tuning (feeds the streamed per-station slew). Null -&gt; stock.</summary>
    public WorldTurretDef? Turret { get; set; }
}

/// <summary>
/// Station capture and the conquest win, authored under <c>stations:</c>. What each station has (its shield, repair
/// rates and abilities) is in stations.yaml.
/// </summary>
public sealed class WorldStationsDef
{
    /// <summary>A station whose shield is below this fraction of its maximum can be captured; a ship's shield at or below it stops nothing. 0..1.</summary>
    public double? ShieldDownFraction { get; set; }

    /// <summary>The share of its hull a station keeps when it is captured. Above 0, at most 1.</summary>
    public double? CaptureHullFraction { get; set; }

    /// <summary>A captured station starts with this many seconds of its own shield regeneration. Must be &gt;= 0.</summary>
    public double? CaptureShieldSeconds { get; set; }

    /// <summary>
    /// A conquest game: a side also wins by holding this percentage of all major stations (those with the
    /// <c>flag</c> ability). 51..100, or 0 for off.
    /// </summary>
    public int? ConquestPercent { get; set; }
}

/// <summary>
/// Crew-served turret tuning, authored under <c>turret:</c>. The gunner's CLIENT applies a station's
/// slew limit, so this block is resolved at content projection into the streamed per-station
/// <c>HardpointDef.TurretSlewRad</c>; the block itself is never streamed.
/// </summary>
public sealed class WorldTurretDef
{
    /// <summary>
    /// Sustained slew rate, in degrees per second, of every turret station that authors no
    /// <c>slew-deg</c> of its own (hulls.yaml). Must be &gt;= 0; 0 leaves such stations unlimited. A
    /// motion smaller than ~0.15 s of traverse is never limited on any mount.
    /// </summary>
    public double? DefaultSlewDeg { get; set; }
}

/// <summary>
/// AI commander tuning, authored under <c>ai-commander:</c> — the server-side stand-in that buys,
/// builds, researches and gives orders for a side with no pilots while PIGs are on. Every field is
/// optional; null falls back to the stock value (the shared <c>WorldAiCommanderTuning</c>
/// initializers). Durations are authored in SECONDS.
/// </summary>
public sealed class WorldAiCommanderDef
{
    /// <summary>Seconds between decisions; it makes at most one purchase per decision. Must be &gt; 0.</summary>
    public double? ThinkSeconds { get; set; }

    /// <summary>Seconds a side must stay empty before the AI runs it, so a brief disconnect keeps its credits.</summary>
    public double? TakeoverSeconds { get; set; }

    /// <summary>Miners it works up to (<c>mining.max-miners-per-team</c> still caps the fleet).</summary>
    public int? TargetMiners { get; set; }

    /// <summary>Forward bases (garrison-class stations a constructor can build) it raises. 0 = none.</summary>
    public int? MaxOutposts { get; set; }

    /// <summary>Seconds before a lost drone relaunches on an AI-run side.</summary>
    public double? ReinforceSeconds { get; set; }

    /// <summary>Match time in seconds before its first attack wave; its bomber stays home until then.</summary>
    public double? AttackAfterSeconds { get; set; }

    /// <summary>Live scouts and fighters needed to start an attack wave.</summary>
    public int? AttackMinDrones { get; set; }

    /// <summary>Seconds it regroups after a wave loses its bomber.</summary>
    public double? AttackCooldownSeconds { get; set; }
}

/// <summary>
/// PIG drone AI tuning — plus the server-side navigation/docking knobs the player autopilot and the
/// miner/constructor drone legs share — authored under <c>ai:</c>. Every field is optional: a null
/// falls back to the stock value at projection (the shared <c>WorldAiTuning</c> initializers), so an
/// author only writes the knobs they sweep, and an omitted <c>ai:</c> block means "all stock".
/// Durations are authored in SECONDS (the sim converts to ticks); the PIG knobs mirror the constants
/// ported verbatim from the module's PigAI. Cross-knob invariants are checked in
/// <c>WorldLoader.ValidateAi</c> (a bad sweep refuses boot, never wedges a dock mid-match).
/// </summary>
public sealed class WorldAiDef
{
    /// <summary>AI decisions per second (steering still re-runs every sim tick).</summary>
    public double? BrainHz { get; set; }

    /// <summary>Maximum number of PIG drones alive per team at once.</summary>
    public int? MaxPigsPerTeam { get; set; }

    /// <summary>Seconds after a squad wipe before the next squad launches.</summary>
    public double? SquadDelaySeconds { get; set; }

    /// <summary>Aggression memory, seconds.</summary>
    public double? AggroWindowSeconds { get; set; }

    /// <summary>Gap between squad-mate launches, seconds.</summary>
    public double? SpawnStaggerSeconds { get; set; }

    /// <summary>Patrol waypoints stay within this fraction of the sector radius.</summary>
    public double? PatrolReachFrac { get; set; }

    /// <summary>Re-roll a patrol waypoint once within this distance of it.</summary>
    public double? PatrolArrive { get; set; }

    /// <summary>Detection range at which a pig acquires targets, world units.</summary>
    public double? RadarRange { get; set; }

    /// <summary>Maximum distance at which a pig opens fire, world units.</summary>
    public double? FireRange { get; set; }

    /// <summary>Preferred stand-off distance from a bombing target, world units.</summary>
    public double? Standoff { get; set; }

    /// <summary>Half-angle aim cone (degrees) inside which a pig opens fire.</summary>
    public double? AimDeg { get; set; }

    /// <summary>Baseline steering turn-rate gain, before the per-slot aiming-skill spread.</summary>
    public double? TurnGain { get; set; }

    /// <summary>Lookahead distance used by obstacle-avoidance steering, world units.</summary>
    public double? AvoidLookahead { get; set; }

    /// <summary>Extra clearance margin kept around obstacles during avoidance, world units.</summary>
    public double? AvoidMargin { get; set; }

    // Threat-scoring weights (target priority).
    /// <summary>Weight on aim-cone alignment in the target-priority threat score.</summary>
    public double? ThreatAimWeight { get; set; }

    /// <summary>Weight on proximity in the target-priority threat score.</summary>
    public double? ThreatCloseWeight { get; set; }

    /// <summary>Weight on incoming damage dealt in the target-priority threat score.</summary>
    public double? ThreatDmgWeight { get; set; }

    /// <summary>Score margin a new target must beat the current one by before a pig switches.</summary>
    public double? ThreatSwitchMargin { get; set; }

    /// <summary>Weight on threat to the home base in the target-priority threat score.</summary>
    public double? ThreatBaseWeight { get; set; }

    /// <summary>Radius around the base within which an enemy counts as threatening it, world units.</summary>
    public double? BaseThreatRadius { get; set; }

    /// <summary>Extra threat score added for Bomber-class enemies.</summary>
    public double? ThreatBomberBonus { get; set; }

    /// <summary>Seconds before a pig re-rolls its wander sector.</summary>
    public double? WanderPeriodSeconds { get; set; }

    /// <summary>Cooldown before a team's bomber relaunches, seconds.</summary>
    public double? BomberRespawnSeconds { get; set; }

    /// <summary>A chasing drone holds its afterburner while reaching gun range would take longer than this, seconds. Lower = it burns harder and later, and overshoots more.</summary>
    public double? BoostCloseSeconds { get; set; }

    /// <summary>How far from every gate a scout drone must be before it drops its probe, world units.</summary>
    public double? ProbeGateClearance { get; set; }

    // Per-slot aiming skill spread: lead accuracy, turn snappiness, residual wobble.
    /// <summary>Minimum per-pig turn-rate gain in the aiming-skill spread.</summary>
    public double? TurnGainMin { get; set; }

    /// <summary>Maximum per-pig turn-rate gain in the aiming-skill spread.</summary>
    public double? TurnGainMax { get; set; }

    /// <summary>Minimum fraction of full firing-solution lead a pig applies, in the aiming-skill spread.</summary>
    public double? LeadFracMin { get; set; }

    /// <summary>Maximum fraction of full firing-solution lead a pig applies, in the aiming-skill spread.</summary>
    public double? LeadFracMax { get; set; }

    /// <summary>Maximum random aim-wobble amplitude, radians.</summary>
    public double? AimWobbleMaxRad { get; set; }

    /// <summary>Rate at which the aim-wobble oscillates.</summary>
    public double? AimWobbleRate { get; set; }

    /// <summary>Extra spacing between a pig's missile launches (on top of the rack), seconds.</summary>
    public double? MissileHoldSeconds { get; set; }

    // Evasive side-thruster "juking".
    /// <summary>Enemy distance within which a pig starts evasive juking, world units.</summary>
    public double? JukeRange { get; set; }

    /// <summary>Seconds between juke direction changes.</summary>
    public double? JukePeriodSeconds { get; set; }

    /// <summary>Minimum juke side-thrust amplitude fraction.</summary>
    public double? JukeAmpMin { get; set; }

    /// <summary>Maximum juke side-thrust amplitude fraction.</summary>
    public double? JukeAmpMax { get; set; }

    // Server-side navigation tuning: the shared approach-braking cushions (player autopilot AND the
    // miner/constructor drone legs) plus the friendly-base docking maneuver (DockApproach).
    /// <summary>Cushion between the flight model's stopping distance and the brake commit point, world units.</summary>
    public double? BrakeMargin { get; set; }

    /// <summary>Arrival-band generosity multiplier applied to a point destination's standoff distance.</summary>
    public double? ArrivalBandMult { get; set; }

    /// <summary>Standoff-point distance outside a docking door's plane, world units.</summary>
    public double? DockStandoff { get; set; }

    /// <summary>Detour ring radius past BaseRadius when routing around the base to a far-side door.</summary>
    public double? DockClearance { get; set; }

    /// <summary>Throttle fraction while creeping down the docking corridor.</summary>
    public double? DockCreepThrottle { get; set; }

    /// <summary>Padding added to the base radius for the docking line-of-sight / detour sphere, world units.</summary>
    public double? DockHullMargin { get; set; }

    /// <summary>Trailing slack excused by the docking line-of-sight test (the terminal door pocket), world units.</summary>
    public double? DockLosSlack { get; set; }

    /// <summary>Per-tick azimuth advance of the detour orbit carrot, radians.</summary>
    public double? DockDetourStepRad { get; set; }

    /// <summary>Capture radius around the standoff point that promotes Transit to Align — must exceed brake-margin.</summary>
    public double? DockCapture { get; set; }

    /// <summary>Outer axis-acquire distance outside the door plane — must exceed dock-standoff.</summary>
    public double? DockOuterStandoff { get; set; }

    /// <summary>Lateral slack past the door half-extents still counted as "on the corridor axis", world units.</summary>
    public double? DockAxisSlop { get; set; }

    /// <summary>Arrest cushion on the on-axis docking descent, world units.</summary>
    public double? DockDescentMargin { get; set; }

    /// <summary>Cap on the docking descent throttle, as a fraction of max speed (0..1].</summary>
    public double? DockDescentMaxThrottle { get; set; }

    /// <summary>Squared speed below which a ship at the standoff point counts as settled, (world units/s)².</summary>
    public double? DockCaptureSpeedSq { get; set; }

    /// <summary>Proportional roll gain used by the docking face-and-roll steering.</summary>
    public double? DockRollGain { get; set; }

    /// <summary>Nose-onto-door facing dot required to promote Align to Creep (0..1].</summary>
    public double? DockFacingDot { get; set; }

    /// <summary>Roll-alignment tolerance required to promote Align to Creep — must be positive.</summary>
    public double? DockRollTol { get; set; }
}

/// <summary>
/// Collision-damage + sector-boundary-hazard tuning, authored under <c>combat:</c>.
/// Optional fields fall back to stock values at projection.
/// </summary>
public sealed class WorldCombatDef
{
    /// <summary>Crash damage per (u/s)² of the speed a collision takes off or adds. A ship takes twice this off a rock or a station.</summary>
    public double? CollisionDamageScale { get; set; }

    /// <summary>How hard a crash counts as bouncing back: the speed it changes is (1 + this) × the closing speed. Damage only; the bounce itself is fixed.</summary>
    public double? CollisionElasticity { get; set; }

    /// <summary>Below this closing speed a collision is a harmless kiss (bounce, no damage).</summary>
    public double? CollisionDamageMinSpeed { get; set; }

    // Outside-the-sector-boundary erosion damage: base DPS + ramp per unit beyond, capped.
    /// <summary>Base damage-per-second applied to a ship outside the sector boundary.</summary>
    public double? BoundaryBaseDps { get; set; }

    /// <summary>Additional damage-per-second added per world unit beyond the sector boundary.</summary>
    public double? BoundaryRampDps { get; set; }

    /// <summary>Maximum damage-per-second the boundary erosion can ever deal.</summary>
    public double? BoundaryMaxDps { get; set; }

    /// <summary>Speed (u/s) at which a minefield deals its authored power a second to a ship of mine-ship-length-ref. Damage goes with the square of the speed.</summary>
    public double? MineSpeedRef { get; set; }

    /// <summary>Length (u) of the ship a minefield's power is stated for. Damage goes with the square of the ship's length.</summary>
    public double? MineShipLengthRef { get; set; }

    /// <summary>Radius (u) of the field a mine's power is stated for. A wider one is thinner: damage goes with this ÷ its cloud-radius.</summary>
    public double? MineRadiusRef { get; set; }

    /// <summary>The most a pilot's kills can add to the damage and repairs they do (0.5 = half again). 0 = no kill bonus.</summary>
    public double? KillBonusMax { get; set; }

    /// <summary>Kills since the pilot's last death that earn half of kill-bonus-max.</summary>
    public double? KillBonusHalfKills { get; set; }

    /// <summary>The defense-type (damage.yaml) asteroids take weapon damage by. A weapon with no damage type never hurts one.</summary>
    public string? RockDefenseType { get; set; }

    /// <summary>Damage an asteroid takes before it breaks up, per unit of its spawn radius.</summary>
    public double? RockHitPoints { get; set; }

    /// <summary>The same for a helium-3 asteroid, which is worth more to both sides.</summary>
    public double? He3RockHitPoints { get; set; }
}

/// <summary>
/// Gate / docking / pod / economy / match-flow tuning, authored under <c>mechanics:</c>.
/// Optional fields fall back to stock values at projection. Durations are authored in SECONDS.
/// </summary>
public sealed class WorldMechanicsDef
{
    /// <summary>Radius of a gate's middle, which absorbs bolts and missiles. A warping ship appears this far out from the other gate, plus warp-exit-offset. Ships warp at the plane of the mouth, whatever this is.</summary>
    public double? AlephTriggerRadius { get; set; }

    /// <summary>How far beyond the destination mouth a warping ship exits.</summary>
    public double? WarpExitOffset { get; set; }

    /// <summary>Per-axis random spread on the warp-exit cone.</summary>
    public double? WarpExitJitter { get; set; }

    /// <summary>Dock when within this fraction of your OWN base radius.</summary>
    public double? DockRadiusFrac { get; set; }

    /// <summary>
    /// How much a ship's load weighs in flight: the authored mass of its guns, missiles, equipment and cargo
    /// packs × this, added to the hull's mass. 0 = every ship flies at its bare hull mass.
    /// </summary>
    public double? LoadMassScale { get; set; }

    /// <summary>Seconds a part mounted or reloaded in flight takes to arm. 0 = at once.</summary>
    public double? MountSeconds { get; set; }

    /// <summary>Catapult speed out of the docking-exit hardpoint on spawn, u/s.</summary>
    public double? LaunchSpeed { get; set; }

    /// <summary>Pod pickup distance as a multiple of the ship collision radius.</summary>
    public double? RescueRadiusMult { get; set; }

    /// <summary>Escape-pod initial fling speed, u/s.</summary>
    public double? PodEjectSpeed { get; set; }

    /// <summary>Escape-pod initial tumble, rad/s.</summary>
    public double? PodEjectSpin { get; set; }

    /// <summary>Seconds an escape pod keeps its pilot alive after the ejection. 0 = forever.</summary>
    public double? PodLifetimeSeconds { get; set; }

    /// <summary>Chaff puff eject distance aft of the hull, world units.</summary>
    public double? ChaffEjectOffset { get; set; }

    /// <summary>Fraction of the ejecting ship's velocity a chaff puff inherits.</summary>
    public double? ChaffEjectVelInherit { get; set; }

    /// <summary>Extra aft kick given to an ejected chaff puff, u/s.</summary>
    public double? ChaffEjectKick { get; set; }

    /// <summary>Clearance past the field's cloud-radius where a minefield centre is laid, world units.</summary>
    public double? MineEjectClearance { get; set; }

    /// <summary>Clearance past (ship radius + probe hit radius) where a probe is dropped, world units.</summary>
    public double? ProbeEjectClearance { get; set; }

    /// <summary>Seconds a dropped client's ship is held for reconnect reclaim.</summary>
    public double? ReconnectGraceSeconds { get; set; }

    /// <summary>Seconds after match end before the server returns to the lobby.</summary>
    public double? EndedToLobbySeconds { get; set; }
}

/// <summary>
/// Wreck-salvage tuning, authored under <c>salvage:</c> — what a destroyed combat hull leaves
/// behind, how the dropped items fly and settle, and how a passing ship collects them. Optional
/// fields fall back to stock values at projection (the shared <c>WorldSalvageTuning</c>
/// initializers), so an omitted <c>salvage:</c> block means "all stock". Durations are authored in
/// SECONDS. Cross-knob invariants are checked in <c>WorldLoader.ValidateSalvage</c> — a bad sweep
/// refuses boot rather than producing items no ship can ever reach.
/// </summary>
public sealed class WorldSalvageDef
{
    /// <summary>Chance (0..1) each individual item survives the wreck — every gun, the magazine and each cargo kind rolls on its own.</summary>
    public double? DropChance { get; set; }

    /// <summary>Whether PIG (AI) combat hulls drop salvage too; false = player wrecks only.</summary>
    public bool? DropFromDrones { get; set; }

    /// <summary>Eject speed (u/s) added to the wreck's velocity along a random unit vector — must be positive.</summary>
    public double? EjectSpeed { get; set; }

    /// <summary>Random ± spread (u/s) on the eject speed, so a kill scatters its loot.</summary>
    public double? EjectSpeedJitter { get; set; }

    /// <summary>Velocity FRACTION an item retains per second — must be in (0, 1); lower parks it sooner.</summary>
    public double? DragPerSecond { get; set; }

    /// <summary>Speed (u/s) below which a drifting item parks and stops integrating — must be positive.</summary>
    public double? RestSpeed { get; set; }

    /// <summary>Item collision-sphere radius (world units) against asteroids and bases — must be positive.</summary>
    public double? ItemRadius { get; set; }

    /// <summary>Item contact-sphere radius (world units) against ships — must be positive and at least item-radius.</summary>
    public double? PickupRadius { get; set; }

    /// <summary>Bounciness (0..1-ish) of an item off rocks, bases and ships that can't carry it.</summary>
    public double? Restitution { get; set; }

    /// <summary>Seconds an uncollected item survives before it expires — must be positive.</summary>
    public double? LifetimeSeconds { get; set; }

    /// <summary>Speed (u/s) an item dropped out of the hold leaves astern with.</summary>
    public double? DropSpeed { get; set; }

    /// <summary>Seconds a dropped item survives before it expires — must be positive.</summary>
    public double? DropLifetimeSeconds { get; set; }

    /// <summary>Seconds before the ship that dropped an item can pick it up again.</summary>
    public double? DropPickupDelaySeconds { get; set; }

    /// <summary>Per-sector item cap (1..255); the oldest item in a full sector expires to make room.</summary>
    public int? MaxItemsPerSector { get; set; }
}

/// <summary>
/// Ripcord tuning, authored under <c>ripcord:</c> — the countdown before a ship jumps to a team
/// receiver (a base or probe with the <c>ripcord</c> ability) and where it arrives. Optional fields
/// fall back to stock values at projection (the shared <c>WorldRipcordTuning</c> initializers).
/// Checked in <c>WorldLoader.ValidateRipcord</c>.
/// </summary>
public sealed class WorldRipcordDef
{
    /// <summary>Whether ships can ripcord at all; false refuses every request.</summary>
    public bool? Enabled { get; set; }

    /// <summary>Countdown in seconds, before the target's multiplier and the team's ripcord-time attribute — must be positive.</summary>
    public double? BaseDelaySeconds { get; set; }

    /// <summary>Countdown multiplier for a receiver station that authors no ripcord-multiplier — must be positive.</summary>
    public double? StationMultiplier { get; set; }

    /// <summary>Countdown multiplier for a receiver probe that authors no ripcord-multiplier — must be positive.</summary>
    public double? ProbeMultiplier { get; set; }

    /// <summary>Countdown multiplier for a receiver ship (a hull with the <c>is-ripcord-target</c> or <c>is-light-ripcord-target</c> ability) — must be positive.</summary>
    public double? ShipMultiplier { get; set; }

    /// <summary>Energy a receiver ship pays for each point of the jumping hull's <c>ripcord-cost</c> — at least 0.</summary>
    public double? ShipEnergyPerCost { get; set; }

    /// <summary>A same-sector receiver nearer than this (world units) is not a target; 0 = no limit.</summary>
    public double? MinDistance { get; set; }

    /// <summary>Distance (world units) from a receiver probe at which the ship appears — must be positive.</summary>
    public double? ArrivalStandoff { get; set; }

    /// <summary>Room (world units) an arrival point needs around it, clear of rocks, bases and ships.</summary>
    public double? ArrivalClearance { get; set; }

    /// <summary>Arrival points tried before the least-bad one is taken (1..64).</summary>
    public int? ArrivalCandidates { get; set; }

    /// <summary>Radar-signature multiplier on a ship that has just arrived, for the half second of one vision sweep (1 = no spike; signature-max-mult caps it) — at least 1.</summary>
    public double? ArrivalSignatureMult { get; set; }

    /// <summary>Yaw stick input (-1..1) forced on the ship during the countdown.</summary>
    public double? SpinYaw { get; set; }

    /// <summary>Roll stick input (-1..1) forced on the ship during the countdown.</summary>
    public double? SpinRoll { get; set; }
}

/// <summary>
/// Map-seeding shape tuning, authored under <c>seeding:</c> — the ONE shared default set per
/// asteroid shape (field = shallow disc, belt = flattened ring) applied to any sector by its
/// declared <c>asteroids</c> kind, plus team-base placement. Optional fields fall back to stock
/// values at projection. Counts derive from filled area, so density (spacing) is invariant to
/// sector size.
/// </summary>
public sealed class WorldSeedingDef
{
    /// <summary>Field disc radius as a fraction of the sector radius.</summary>
    public double? FieldFillFrac { get; set; }

    /// <summary>Field disc half-thickness as a fraction of its radius (shallow).</summary>
    public double? FieldFlatten { get; set; }

    /// <summary>Field rocks per unit² of disc footprint (at asteroid-density 1).</summary>
    public double? FieldAreaDensity { get; set; }

    /// <summary>Minimum size of a field asteroid, world units.</summary>
    public double? FieldRockMin { get; set; }

    /// <summary>Maximum size of a field asteroid, world units.</summary>
    public double? FieldRockMax { get; set; }

    /// <summary>Belt inner radius / sector radius.</summary>
    public double? BeltInnerFrac { get; set; }

    /// <summary>Belt outer radius / sector radius.</summary>
    public double? BeltOuterFrac { get; set; }

    /// <summary>Belt half-thickness / sector radius (shallow).</summary>
    public double? BeltFlatten { get; set; }

    /// <summary>Belt rocks per unit² of annulus (at asteroid-density 1).</summary>
    public double? BeltAreaDensity { get; set; }

    /// <summary>Minimum size of a belt asteroid, world units.</summary>
    public double? BeltRockMin { get; set; }

    /// <summary>Maximum size of a belt asteroid, world units.</summary>
    public double? BeltRockMax { get; set; }

    /// <summary>Rock size power-law skew (&gt; 1 biases toward the small end).</summary>
    public double? RockSizeSkew { get; set; }

    // Team garrison (home base) placement as a fraction of its sector's radius, + vertical jitter.
    /// <summary>Inner radius of the garrison placement band, as a fraction of the sector radius.</summary>
    public double? BaseInnerFrac { get; set; }

    /// <summary>Outer radius of the garrison placement band, as a fraction of the sector radius.</summary>
    public double? BaseOuterFrac { get; set; }

    /// <summary>Vertical (Y-axis) random jitter applied to garrison placement, world units.</summary>
    public double? BaseYJitter { get; set; }

    // Minimum spawn spacing, enforced by rejection sampling at world-gen (unplaceable rocks drop).
    /// <summary>Minimum surface-to-surface gap between any two rocks, world units (0 = allow overlap).</summary>
    public double? RockMinGap { get; set; }

    /// <summary>Minimum gap between a rock's surface and a base's collision sphere, world units (0 = off).</summary>
    public double? BaseClearance { get; set; }

    /// <summary>Minimum centre-to-centre gap between two aleph gate mouths in the same sector, world units (0 = allow overlap).</summary>
    public double? AlephMinGap { get; set; }

    /// <summary>Minimum gap between a rock's surface and an aleph gate mouth, world units (0 = off).</summary>
    public double? AlephRockClearance { get; set; }

    // Rock-class seeding: which rocks become He3 / special at world-gen.
    /// <summary>Guaranteed He3 rocks per ordinary sector (clamped to the sector's actual rock count). A map's per-sector he3-count override wins.</summary>
    public int? He3PerSector { get; set; }

    /// <summary>Guaranteed He3 rocks in a team's HOME sector (garrison sector); stamped by MapLoader onto garrison sectors that omit their own he3-count, so home fields stay leaner than contested space.</summary>
    public int? He3PerHomeSector { get; set; }

    /// <summary>Count of RARE special rocks (Carbonaceous/Silicon/Uranium) per sector; the rest are common Regolith.</summary>
    public int? SpecialPerSector { get; set; }

    /// <summary>Chance (0..1) that a HOME (garrison) sector receives its special rocks at all; default 0 = home fields hold none. Deterministic per world seed; a map-authored per-sector special-count bypasses the roll.</summary>
    public double? HomeSpecialChance { get; set; }

    /// <summary>Default relative weights for which special CLASS (carbonaceous/silicon/uranium) each special rock becomes; omitted → uniform. A map may override per sector. See <c>SpecialWeightsDef</c>.</summary>
    public SpecialWeightsDef? SpecialWeights { get; set; }

    /// <summary>Radius multiplier for the rare special rocks (Carbonaceous/Silicon/Uranium); 1 = no change, 1.6 = 60% bigger.</summary>
    public double? SpecialRockRadiusMult { get; set; }

    /// <summary>Minimum clearance (world units) between a special rock's oversized surface and the sector boundary; 0 = specials may land anywhere. Keeps landmark rocks from spawning half-outside a sector.</summary>
    public double? SpecialEdgeMargin { get; set; }
}

/// <summary>
/// Relative weights for which special CLASS a seeded special rock becomes. Authored as a small map of
/// class name → non-negative share, e.g. <c>{ carbonaceous: 0.5, silicon: 0.25, uranium: 0.25 }</c>.
/// An omitted class defaults to 0 (excluded); at least one share must be positive. Shared by the
/// world seeding default (<c>seeding.special-weights</c>) and the per-sector map override
/// (<c>sectors[].special-weights</c>). Projected + validated by <c>ParseSpecialWeights</c>.
/// </summary>
public sealed class SpecialWeightsDef
{
    /// <summary>Relative share for the Carbonaceous class (default 0 when the block is authored but this key omitted).</summary>
    public double? Carbonaceous { get; set; }

    /// <summary>Relative share for the Silicon class.</summary>
    public double? Silicon { get; set; }

    /// <summary>Relative share for the Uranium class.</summary>
    public double? Uranium { get; set; }
}

/// <summary>
/// Mining / ore economy tuning, authored under <c>mining:</c> — harvest/economy mechanics and the
/// per-rock capacity knobs (the rock-CLASS seeding knobs live under <c>seeding:</c>). Every field
/// is optional; a null falls back to the stock value at projection (the shared
/// <c>WorldMiningTuning</c> initializers), so an author only writes the knobs they sweep.
/// Server-side only — never streamed. Durations are authored in SECONDS.
/// </summary>
public sealed class WorldMiningDef
{
    /// <summary>Cap on live AI miners a team may field at once.</summary>
    public int? MaxMinersPerTeam { get; set; }

    /// <summary>Ore units a miner pulls from a rock per second.</summary>
    public double? HarvestRatePerSecond { get; set; }

    /// <summary>Team credits granted per ore unit offloaded at a base.</summary>
    public double? CreditsPerOreUnit { get; set; }

    /// <summary>He3 on the map for every team it seats, shared out over the He3 rocks (0 = no total, the capacity band is the ore itself).</summary>
    public double? OrePerTeam { get; set; }

    /// <summary>Part of the ore missing from a rock that grows back each minute (0 = never).</summary>
    public double? OreRegrowthPerMinute { get; set; }

    /// <summary>Dwell after an offload before the miner relaunches, seconds.</summary>
    public double? OffloadDelaySeconds { get; set; }

    /// <summary>Minimum per-He3-rock ore capacity, before the radius/richness scaling.</summary>
    public double? OreCapacityMin { get; set; }

    /// <summary>Maximum per-He3-rock ore capacity, before the radius/richness scaling.</summary>
    public double? OreCapacityMax { get; set; }

    /// <summary>Fraction of its spawn radius a fully-mined rock shrinks toward (never below).</summary>
    public double? ShrinkFloorFrac { get; set; }

    /// <summary>Distance from a target rock's surface within which a miner harvests, world units.</summary>
    public double? MinerStandoff { get; set; }

    /// <summary>Hull fraction below which a miner abandons mining and returns to base (0 disables).</summary>
    public double? RetreatHealthFrac { get; set; }
}

/// <summary>
/// Constructor / base-building tuning, authored under <c>constructor:</c> — the drone-wide beats of
/// the build sequence (production dwell, creep speeds, standoff, embed depth). The PER-STATION beats
/// (<c>align-time-seconds</c>, <c>build-time-seconds</c>) are authored on each station in
/// stations.yaml instead. Every field is optional; null falls back to the stock value (the shared
/// <c>WorldConstructorTuning</c> initializers). Server-side only — never streamed. Durations are
/// SECONDS, speeds world-units/second.
/// </summary>
public sealed class WorldConstructorDef
{
    /// <summary>Garrison production dwell after purchase, before the drone launches, seconds.</summary>
    public double? ProductionSeconds { get; set; }

    /// <summary>Creep speed from the standoff shell to surface contact, world units/second.</summary>
    public double? ApproachSpeed { get; set; }

    /// <summary>Creep speed from surface contact to the embed depth, world units/second.</summary>
    public double? SinkSpeed { get; set; }

    /// <summary>Extra reach past the rock surface where the travel leg "arrives" (the align shell), world units.</summary>
    public double? Standoff { get; set; }

    /// <summary>How deep the drone embeds: fraction of the rock radius it descends below the surface.</summary>
    public double? SinkDepthFrac { get; set; }

    /// <summary>Backstop: force the build to start after this long in the Sinking phase, seconds.</summary>
    public double? SinkBackstopSeconds { get; set; }
}

/// <summary>
/// Build-pipeline tuning, authored under <c>build:</c> — the per-garrison order queue shared by
/// constructor AND miner purchases from the docked Build tab. Every field is optional; null falls
/// back to the stock value (the shared <c>WorldBuildTuning</c> initializers, 4/4). Replaces the old
/// <c>constructor.max-constructors-per-base</c> cap; the live-drone fleet cap
/// (<c>mining.max-miners-per-team</c>) is a SEPARATE gate. <c>queue-limit</c> is streamed to the
/// client (Build-tab gray-out); <c>parallel-limit</c> is server-only.
/// </summary>
public sealed class WorldBuildDef
{
    /// <summary>Ordered items a garrison builds at once (1 = strictly one at a time).</summary>
    public int? ParallelLimit { get; set; }

    /// <summary>Total ordered (building + queued) a garrison may hold before the Build tab locks.</summary>
    public int? QueueLimit { get; set; }
}

/// <summary>
/// Per-pilot scoring weights, authored under <c>scoring:</c> — what the match scoreboard's PTS
/// column is made of. Every field is optional; null falls back to the stock value (the shared
/// <c>WorldScoringTuning</c> initializers). Server-side only — never streamed; clients only see the
/// resulting K/D/EJ/PTS rows on MsgMatchStats, so these are safe to sweep per server. A TEAM's score
/// is exactly the sum of its pilots' points. Kill credit goes to the LAST ENEMY PILOT whose damage
/// reached a HULL within <c>credit-window-seconds</c>; unowned damage (PIG, collision, boundary,
/// ownerless mine) credits nobody. Allegiance semantics: losing your COMBAT SHIP is an EJECTION,
/// losing the POD is a DEATH. Authoring 0 for a weight switches that award off.
/// </summary>
public sealed class WorldScoringDef
{
    /// <summary>Seconds a hull hit keeps kill credit alive; past this the death credits nobody.</summary>
    public double? CreditWindowSeconds { get; set; }

    /// <summary>Points for destroying an enemy player's combat hull.</summary>
    public int? KillShip { get; set; }

    /// <summary>Points for destroying an enemy escape pod (player or PIG).</summary>
    public int? KillPod { get; set; }

    /// <summary>Points for destroying an enemy miner / constructor drone.</summary>
    public int? KillDrone { get; set; }

    /// <summary>Points for destroying an enemy AI combat drone (PIG).</summary>
    public int? KillPig { get; set; }

    /// <summary>Points for the killing blow on an enemy garrison.</summary>
    public int? KillGarrison { get; set; }

    /// <summary>Points for the killing blow on an enemy forward base (outpost).</summary>
    public int? KillOutpost { get; set; }

    /// <summary>Points for capturing an enemy base.</summary>
    public int? CaptureBase { get; set; }

    /// <summary>Points awarded when YOUR combat ship is destroyed and you eject (negative = penalty).</summary>
    public int? Ejection { get; set; }

    /// <summary>Points awarded when YOUR escape pod is destroyed (negative = penalty).</summary>
    public int? Death { get; set; }
}

// Loads content/core/world.yaml and projects it onto the shared runtime WorldConfig the sim runs on and
// the wire streams (the streamed subset: id/scale/density/debug/fog-of-war — Protocol.BuildDefs).
// Fail-fast like ContentLoader/MapLoader: a missing or malformed world file throws at boot (the
// world file is the single source of the world defaults, so there is no fallback).
public static class WorldLoader
{
    // Load a world tuning file. Throws FileNotFoundException / InvalidDataException so the caller
    // fails fast at boot.
    public static WorldConfig Load(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"world tuning file not found: {path}");
        WorldDef def;
        try
        {
            def = ServerYaml.Deserialize<WorldDef>(File.ReadAllText(path));
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"world file '{path}' failed to parse: {ex.Message}");
        }
        return Project(def);
    }

    // Project the authored world file onto the shared runtime WorldConfig. The shared classes'
    // field initializers ARE the stock values for the tuning blocks; only knobs the author actually
    // wrote (non-null on the DTO) override them, so authoring 0 is meaningful (e.g.
    // collision-damage-min-speed: 0) and an omitted block or field always means "stock".
    public static WorldConfig Project(WorldDef w)
    {
        var cfg = new WorldConfig
        {
            Id = w.Id,
            SectorScale = (float)w.SectorScale,
            // The single default sector radius (× scale) for sectors that omit `radius`. 0/omitted
            // → World.DefaultSectorRadius fallback. A map may override via its `sector-radius`.
            SectorRadius = (float)w.SectorRadius,
            AsteroidDensity = (float)w.AsteroidDensity,
            DebugFreezeBrain = w.DebugFreezeBrain,
            DebugNoFire = w.DebugNoFire,
            // Fog-of-war: default ON. EyeballMultiplier is server-side only (never streamed —
            // Protocol.BuildDefs deliberately skips it).
            FogOfWar = w.FogOfWar ?? true,
            FogEyeballMultiplier = w.FogEyeballMultiplier <= 0 ? 1.5f : (float)w.FogEyeballMultiplier,
            // Fire-boost knobs are server-side only too (never streamed).
            FireSignatureBoost = w.FireSignatureBoost <= 0 ? 1f : (float)w.FireSignatureBoost,
            FireSignatureWindow = w.FireSignatureWindow <= 0 ? 0.5f : (float)w.FireSignatureWindow,
            // Ghost lifetime is server-side only too. 0/omitted -> stock 120 s.
            FogGhostTimeout = w.FogGhostTimeout <= 0 ? 120f : (float)w.FogGhostTimeout,
        };

        // Server-side tuning blocks (none of these ride the wire). The signature-pipeline knobs
        // resolve like the other nullable knobs: an authored value wins, an omitted one keeps the
        // WorldConfig initializer (the neutral/stock value).
        cfg.AlephRadarSignature = F(w.AlephRadarSignature, cfg.AlephRadarSignature);
        cfg.RockRadarSignature = F(w.RockRadarSignature, cfg.RockRadarSignature);
        cfg.BoostSignatureMult = F(w.BoostSignatureMult, cfg.BoostSignatureMult);
        cfg.ShieldSignatureMult = F(w.ShieldSignatureMult, cfg.ShieldSignatureMult);
        cfg.DustSignatureMult = F(w.DustSignatureMult, cfg.DustSignatureMult);
        cfg.SignatureMinMult = F(w.SignatureMinMult, cfg.SignatureMinMult);
        cfg.SignatureMaxMult = F(w.SignatureMaxMult, cfg.SignatureMaxMult);
        if (w.Ai is { } ai)
        {
            var t = cfg.Ai;
            t.BrainHz = F(ai.BrainHz, t.BrainHz);
            t.MaxPigsPerTeam = ai.MaxPigsPerTeam ?? t.MaxPigsPerTeam;
            t.SquadDelaySeconds = F(ai.SquadDelaySeconds, t.SquadDelaySeconds);
            t.AggroWindowSeconds = F(ai.AggroWindowSeconds, t.AggroWindowSeconds);
            t.SpawnStaggerSeconds = F(ai.SpawnStaggerSeconds, t.SpawnStaggerSeconds);
            t.PatrolReachFrac = F(ai.PatrolReachFrac, t.PatrolReachFrac);
            t.PatrolArrive = F(ai.PatrolArrive, t.PatrolArrive);
            t.RadarRange = F(ai.RadarRange, t.RadarRange);
            t.FireRange = F(ai.FireRange, t.FireRange);
            t.Standoff = F(ai.Standoff, t.Standoff);
            t.AimDeg = F(ai.AimDeg, t.AimDeg);
            t.TurnGain = F(ai.TurnGain, t.TurnGain);
            t.AvoidLookahead = F(ai.AvoidLookahead, t.AvoidLookahead);
            t.AvoidMargin = F(ai.AvoidMargin, t.AvoidMargin);
            t.ThreatAimWeight = F(ai.ThreatAimWeight, t.ThreatAimWeight);
            t.ThreatCloseWeight = F(ai.ThreatCloseWeight, t.ThreatCloseWeight);
            t.ThreatDmgWeight = F(ai.ThreatDmgWeight, t.ThreatDmgWeight);
            t.ThreatSwitchMargin = F(ai.ThreatSwitchMargin, t.ThreatSwitchMargin);
            t.ThreatBaseWeight = F(ai.ThreatBaseWeight, t.ThreatBaseWeight);
            t.BaseThreatRadius = F(ai.BaseThreatRadius, t.BaseThreatRadius);
            t.ThreatBomberBonus = F(ai.ThreatBomberBonus, t.ThreatBomberBonus);
            t.WanderPeriodSeconds = F(ai.WanderPeriodSeconds, t.WanderPeriodSeconds);
            t.BomberRespawnSeconds = F(ai.BomberRespawnSeconds, t.BomberRespawnSeconds);
            t.TurnGainMin = F(ai.TurnGainMin, t.TurnGainMin);
            t.TurnGainMax = F(ai.TurnGainMax, t.TurnGainMax);
            t.LeadFracMin = F(ai.LeadFracMin, t.LeadFracMin);
            t.LeadFracMax = F(ai.LeadFracMax, t.LeadFracMax);
            t.AimWobbleMaxRad = F(ai.AimWobbleMaxRad, t.AimWobbleMaxRad);
            t.AimWobbleRate = F(ai.AimWobbleRate, t.AimWobbleRate);
            t.BoostCloseSeconds = F(ai.BoostCloseSeconds, t.BoostCloseSeconds);
            t.ProbeGateClearance = F(ai.ProbeGateClearance, t.ProbeGateClearance);
            t.MissileHoldSeconds = F(ai.MissileHoldSeconds, t.MissileHoldSeconds);
            t.JukeRange = F(ai.JukeRange, t.JukeRange);
            t.JukePeriodSeconds = F(ai.JukePeriodSeconds, t.JukePeriodSeconds);
            t.JukeAmpMin = F(ai.JukeAmpMin, t.JukeAmpMin);
            t.JukeAmpMax = F(ai.JukeAmpMax, t.JukeAmpMax);
            t.BrakeMargin = F(ai.BrakeMargin, t.BrakeMargin);
            t.ArrivalBandMult = F(ai.ArrivalBandMult, t.ArrivalBandMult);
            t.DockStandoff = F(ai.DockStandoff, t.DockStandoff);
            t.DockClearance = F(ai.DockClearance, t.DockClearance);
            t.DockCreepThrottle = F(ai.DockCreepThrottle, t.DockCreepThrottle);
            t.DockHullMargin = F(ai.DockHullMargin, t.DockHullMargin);
            t.DockLosSlack = F(ai.DockLosSlack, t.DockLosSlack);
            t.DockDetourStepRad = F(ai.DockDetourStepRad, t.DockDetourStepRad);
            t.DockCapture = F(ai.DockCapture, t.DockCapture);
            t.DockOuterStandoff = F(ai.DockOuterStandoff, t.DockOuterStandoff);
            t.DockAxisSlop = F(ai.DockAxisSlop, t.DockAxisSlop);
            t.DockDescentMargin = F(ai.DockDescentMargin, t.DockDescentMargin);
            t.DockDescentMaxThrottle = F(ai.DockDescentMaxThrottle, t.DockDescentMaxThrottle);
            t.DockCaptureSpeedSq = F(ai.DockCaptureSpeedSq, t.DockCaptureSpeedSq);
            t.DockRollGain = F(ai.DockRollGain, t.DockRollGain);
            t.DockFacingDot = F(ai.DockFacingDot, t.DockFacingDot);
            t.DockRollTol = F(ai.DockRollTol, t.DockRollTol);
        }
        // Unconditional: the stock initializers satisfy every rule, so this costs nothing on an
        // omitted `ai:` block and still refuses boot on a bad sweep.
        ValidateAi(cfg.Ai);
        if (w.AiCommander is { } ac)
        {
            var t = cfg.AiCommander;
            t.ThinkSeconds = F(ac.ThinkSeconds, t.ThinkSeconds);
            t.TakeoverSeconds = F(ac.TakeoverSeconds, t.TakeoverSeconds);
            t.TargetMiners = ac.TargetMiners ?? t.TargetMiners;
            t.MaxOutposts = ac.MaxOutposts ?? t.MaxOutposts;
            t.ReinforceSeconds = F(ac.ReinforceSeconds, t.ReinforceSeconds);
            t.AttackAfterSeconds = F(ac.AttackAfterSeconds, t.AttackAfterSeconds);
            t.AttackMinDrones = ac.AttackMinDrones ?? t.AttackMinDrones;
            t.AttackCooldownSeconds = F(ac.AttackCooldownSeconds, t.AttackCooldownSeconds);
            ValidateAiCommander(t);
        }
        if (w.Combat is { } co)
        {
            var t = cfg.Combat;
            t.CollisionDamageScale = F(co.CollisionDamageScale, t.CollisionDamageScale);
            t.CollisionElasticity = F(co.CollisionElasticity, t.CollisionElasticity);
            t.CollisionDamageMinSpeed = F(co.CollisionDamageMinSpeed, t.CollisionDamageMinSpeed);
            t.BoundaryBaseDps = F(co.BoundaryBaseDps, t.BoundaryBaseDps);
            t.BoundaryRampDps = F(co.BoundaryRampDps, t.BoundaryRampDps);
            t.BoundaryMaxDps = F(co.BoundaryMaxDps, t.BoundaryMaxDps);
            t.MineSpeedRef = F(co.MineSpeedRef, t.MineSpeedRef);
            t.MineShipLengthRef = F(co.MineShipLengthRef, t.MineShipLengthRef);
            t.MineRadiusRef = F(co.MineRadiusRef, t.MineRadiusRef);
            t.KillBonusMax = F(co.KillBonusMax, t.KillBonusMax);
            t.KillBonusHalfKills = F(co.KillBonusHalfKills, t.KillBonusHalfKills);
            t.RockDefenseType = co.RockDefenseType ?? t.RockDefenseType;
            t.RockHitPoints = F(co.RockHitPoints, t.RockHitPoints);
            t.He3RockHitPoints = F(co.He3RockHitPoints, t.He3RockHitPoints);
            if (!(t.MineSpeedRef > 0f && t.MineShipLengthRef > 0f && t.MineRadiusRef > 0f))
                throw new InvalidDataException(
                    $"combat.mine-speed-ref, mine-ship-length-ref and mine-radius-ref: must be > 0 (got {t.MineSpeedRef}, {t.MineShipLengthRef}, {t.MineRadiusRef})."
                );
            if (!(t.KillBonusMax >= 0f && t.KillBonusHalfKills > 0f))
                throw new InvalidDataException(
                    $"combat.kill-bonus-max must be >= 0 and kill-bonus-half-kills > 0 (got {t.KillBonusMax}, {t.KillBonusHalfKills})."
                );
            if (!(t.RockHitPoints > 0f && t.He3RockHitPoints > 0f))
                throw new InvalidDataException(
                    $"combat.rock-hit-points and combat.he3-rock-hit-points: must be > 0 (got {t.RockHitPoints}, {t.He3RockHitPoints})."
                );
        }
        if (w.Mechanics is { } me)
        {
            var t = cfg.Mechanics;
            t.AlephTriggerRadius = F(me.AlephTriggerRadius, t.AlephTriggerRadius);
            t.WarpExitOffset = F(me.WarpExitOffset, t.WarpExitOffset);
            t.WarpExitJitter = F(me.WarpExitJitter, t.WarpExitJitter);
            t.DockRadiusFrac = F(me.DockRadiusFrac, t.DockRadiusFrac);
            t.LoadMassScale = F(me.LoadMassScale, t.LoadMassScale);
            t.MountSeconds = MathF.Max(0f, F(me.MountSeconds, t.MountSeconds));
            t.LaunchSpeed = F(me.LaunchSpeed, t.LaunchSpeed);
            t.RescueRadiusMult = F(me.RescueRadiusMult, t.RescueRadiusMult);
            t.PodEjectSpeed = F(me.PodEjectSpeed, t.PodEjectSpeed);
            t.PodEjectSpin = F(me.PodEjectSpin, t.PodEjectSpin);
            t.PodLifetimeSeconds = F(me.PodLifetimeSeconds, t.PodLifetimeSeconds);
            t.ChaffEjectOffset = F(me.ChaffEjectOffset, t.ChaffEjectOffset);
            t.ChaffEjectVelInherit = F(me.ChaffEjectVelInherit, t.ChaffEjectVelInherit);
            t.ChaffEjectKick = F(me.ChaffEjectKick, t.ChaffEjectKick);
            t.MineEjectClearance = F(me.MineEjectClearance, t.MineEjectClearance);
            t.ProbeEjectClearance = F(me.ProbeEjectClearance, t.ProbeEjectClearance);
            t.ReconnectGraceSeconds = F(me.ReconnectGraceSeconds, t.ReconnectGraceSeconds);
            t.EndedToLobbySeconds = F(me.EndedToLobbySeconds, t.EndedToLobbySeconds);
        }
        if (w.Salvage is { } sv)
        {
            var t = cfg.Salvage;
            t.DropChance = F(sv.DropChance, t.DropChance);
            t.DropFromDrones = sv.DropFromDrones ?? t.DropFromDrones;
            t.EjectSpeed = F(sv.EjectSpeed, t.EjectSpeed);
            t.EjectSpeedJitter = F(sv.EjectSpeedJitter, t.EjectSpeedJitter);
            t.DragPerSecond = F(sv.DragPerSecond, t.DragPerSecond);
            t.RestSpeed = F(sv.RestSpeed, t.RestSpeed);
            t.ItemRadius = F(sv.ItemRadius, t.ItemRadius);
            t.PickupRadius = F(sv.PickupRadius, t.PickupRadius);
            t.Restitution = F(sv.Restitution, t.Restitution);
            t.LifetimeSeconds = F(sv.LifetimeSeconds, t.LifetimeSeconds);
            t.DropSpeed = F(sv.DropSpeed, t.DropSpeed);
            t.DropLifetimeSeconds = F(sv.DropLifetimeSeconds, t.DropLifetimeSeconds);
            t.DropPickupDelaySeconds = F(sv.DropPickupDelaySeconds, t.DropPickupDelaySeconds);
            t.MaxItemsPerSector = sv.MaxItemsPerSector ?? t.MaxItemsPerSector;
        }
        // Unconditional, like ValidateAi: the stock initializers satisfy every rule, so an omitted
        // `salvage:` block costs nothing and a bad sweep still refuses boot.
        ValidateSalvage(cfg.Salvage);
        if (w.Ripcord is { } rc)
        {
            var t = cfg.Ripcord;
            t.Enabled = rc.Enabled ?? t.Enabled;
            t.BaseDelaySeconds = F(rc.BaseDelaySeconds, t.BaseDelaySeconds);
            t.StationMultiplier = F(rc.StationMultiplier, t.StationMultiplier);
            t.ProbeMultiplier = F(rc.ProbeMultiplier, t.ProbeMultiplier);
            t.ShipMultiplier = F(rc.ShipMultiplier, t.ShipMultiplier);
            t.ShipEnergyPerCost = F(rc.ShipEnergyPerCost, t.ShipEnergyPerCost);
            t.MinDistance = F(rc.MinDistance, t.MinDistance);
            t.ArrivalStandoff = F(rc.ArrivalStandoff, t.ArrivalStandoff);
            t.ArrivalClearance = F(rc.ArrivalClearance, t.ArrivalClearance);
            t.ArrivalCandidates = rc.ArrivalCandidates ?? t.ArrivalCandidates;
            t.ArrivalSignatureMult = F(rc.ArrivalSignatureMult, t.ArrivalSignatureMult);
            t.SpinYaw = F(rc.SpinYaw, t.SpinYaw);
            t.SpinRoll = F(rc.SpinRoll, t.SpinRoll);
        }
        ValidateRipcord(cfg.Ripcord);
        if (w.Seeding is { } se)
        {
            var t = cfg.Seeding;
            t.FieldFillFrac = F(se.FieldFillFrac, t.FieldFillFrac);
            t.FieldFlatten = F(se.FieldFlatten, t.FieldFlatten);
            t.FieldAreaDensity = F(se.FieldAreaDensity, t.FieldAreaDensity);
            t.FieldRockMin = F(se.FieldRockMin, t.FieldRockMin);
            t.FieldRockMax = F(se.FieldRockMax, t.FieldRockMax);
            t.BeltInnerFrac = F(se.BeltInnerFrac, t.BeltInnerFrac);
            t.BeltOuterFrac = F(se.BeltOuterFrac, t.BeltOuterFrac);
            t.BeltFlatten = F(se.BeltFlatten, t.BeltFlatten);
            t.BeltAreaDensity = F(se.BeltAreaDensity, t.BeltAreaDensity);
            t.BeltRockMin = F(se.BeltRockMin, t.BeltRockMin);
            t.BeltRockMax = F(se.BeltRockMax, t.BeltRockMax);
            t.RockSizeSkew = F(se.RockSizeSkew, t.RockSizeSkew);
            t.BaseInnerFrac = F(se.BaseInnerFrac, t.BaseInnerFrac);
            t.BaseOuterFrac = F(se.BaseOuterFrac, t.BaseOuterFrac);
            t.BaseYJitter = F(se.BaseYJitter, t.BaseYJitter);
            t.RockMinGap = F(se.RockMinGap, t.RockMinGap);
            t.BaseClearance = F(se.BaseClearance, t.BaseClearance);
            t.AlephMinGap = F(se.AlephMinGap, t.AlephMinGap);
            t.AlephRockClearance = F(se.AlephRockClearance, t.AlephRockClearance);
            t.He3PerSector = se.He3PerSector ?? t.He3PerSector;
            t.He3PerHomeSector = se.He3PerHomeSector ?? t.He3PerHomeSector;
            t.SpecialPerSector = se.SpecialPerSector ?? t.SpecialPerSector;
            t.HomeSpecialChance = F(se.HomeSpecialChance, t.HomeSpecialChance);
            if (ParseSpecialWeights(se.SpecialWeights, "seeding.special-weights") is { } sw)
                t.SpecialWeights = sw;
            t.SpecialRockRadiusMult = F(se.SpecialRockRadiusMult, t.SpecialRockRadiusMult);
            t.SpecialEdgeMargin = F(se.SpecialEdgeMargin, t.SpecialEdgeMargin);
            float biggest = MathF.Max(t.FieldRockMax, t.BeltRockMax) * MathF.Max(1f, t.SpecialRockRadiusMult);
            if (!(biggest <= Sim.World.MaxRockRadius))
                throw new InvalidDataException(
                    $"seeding: the biggest rock (field-rock-max or belt-rock-max, x special-rock-radius-mult) has radius {biggest}; "
                        + $"past {Sim.World.MaxRockRadius} ships and shots would pass through its edges."
                );
        }
        if (w.Mining is { } mi)
        {
            var t = cfg.Mining;
            t.MaxMinersPerTeam = mi.MaxMinersPerTeam ?? t.MaxMinersPerTeam;
            t.HarvestRatePerSecond = F(mi.HarvestRatePerSecond, t.HarvestRatePerSecond);
            t.CreditsPerOreUnit = F(mi.CreditsPerOreUnit, t.CreditsPerOreUnit);
            t.OrePerTeam = F(mi.OrePerTeam, t.OrePerTeam);
            t.OreRegrowthPerMinute = F(mi.OreRegrowthPerMinute, t.OreRegrowthPerMinute);
            t.OffloadDelaySeconds = F(mi.OffloadDelaySeconds, t.OffloadDelaySeconds);
            t.OreCapacityMin = F(mi.OreCapacityMin, t.OreCapacityMin);
            t.OreCapacityMax = F(mi.OreCapacityMax, t.OreCapacityMax);
            t.ShrinkFloorFrac = F(mi.ShrinkFloorFrac, t.ShrinkFloorFrac);
            t.MinerStandoff = F(mi.MinerStandoff, t.MinerStandoff);
            t.RetreatHealthFrac = F(mi.RetreatHealthFrac, t.RetreatHealthFrac);
        }
        if (w.Constructor is { } ct)
        {
            var t = cfg.Constructor;
            t.ProductionSeconds = F(ct.ProductionSeconds, t.ProductionSeconds);
            t.ApproachSpeed = F(ct.ApproachSpeed, t.ApproachSpeed);
            t.SinkSpeed = F(ct.SinkSpeed, t.SinkSpeed);
            t.Standoff = F(ct.Standoff, t.Standoff);
            t.SinkDepthFrac = F(ct.SinkDepthFrac, t.SinkDepthFrac);
            t.SinkBackstopSeconds = F(ct.SinkBackstopSeconds, t.SinkBackstopSeconds);
        }
        if (w.Build is { } bd)
        {
            var t = cfg.Build;
            t.ParallelLimit = bd.ParallelLimit ?? t.ParallelLimit;
            t.QueueLimit = bd.QueueLimit ?? t.QueueLimit;
        }
        if (w.Scoring is { } sc)
        {
            var t = cfg.Scoring;
            t.CreditWindowSeconds = F(sc.CreditWindowSeconds, t.CreditWindowSeconds);
            t.KillShip = sc.KillShip ?? t.KillShip;
            t.KillPod = sc.KillPod ?? t.KillPod;
            t.KillDrone = sc.KillDrone ?? t.KillDrone;
            t.KillPig = sc.KillPig ?? t.KillPig;
            t.KillGarrison = sc.KillGarrison ?? t.KillGarrison;
            t.KillOutpost = sc.KillOutpost ?? t.KillOutpost;
            t.CaptureBase = sc.CaptureBase ?? t.CaptureBase;
            t.Ejection = sc.Ejection ?? t.Ejection;
            t.Death = sc.Death ?? t.Death;
        }
        if (w.Stations is { } st)
        {
            var t = cfg.Stations;
            t.ShieldDownFraction = F(st.ShieldDownFraction, t.ShieldDownFraction);
            t.CaptureHullFraction = F(st.CaptureHullFraction, t.CaptureHullFraction);
            t.CaptureShieldSeconds = F(st.CaptureShieldSeconds, t.CaptureShieldSeconds);
            t.ConquestPercent = st.ConquestPercent ?? t.ConquestPercent;
            if (t.ShieldDownFraction is not (>= 0f and <= 1f))
                throw new InvalidDataException($"stations.shield-down-fraction: must be 0..1 (got {t.ShieldDownFraction}).");
            // 0 would hand over a wreck.
            if (t.CaptureHullFraction is not (> 0f and <= 1f))
                throw new InvalidDataException(
                    $"stations.capture-hull-fraction: must be above 0 and at most 1 (got {t.CaptureHullFraction})."
                );
            if (!(t.CaptureShieldSeconds >= 0f))
                throw new InvalidDataException(
                    $"stations.capture-shield-seconds: must be >= 0 (got {t.CaptureShieldSeconds})."
                );
            // Half or less could be won by both sides at once.
            if (t.ConquestPercent is not (0 or (> 50 and <= 100)))
                throw new InvalidDataException(
                    $"stations.conquest-percent: must be 0 (off) or 51..100 (got {t.ConquestPercent})."
                );
        }
        if (w.Turret is { } tu)
        {
            var t = cfg.Turret;
            t.DefaultSlewDeg = F(tu.DefaultSlewDeg, t.DefaultSlewDeg);
            if (!(t.DefaultSlewDeg >= 0f))
                throw new InvalidDataException($"turret.default-slew-deg: must be >= 0 (got {t.DefaultSlewDeg}).");
        }
        return cfg;
    }

    // Authored-override resolve: a knob the author wrote wins; null keeps the stock default.
    private static float F(double? authored, float stock) => authored is { } v ? (float)v : stock;

    // A zero think interval would divide by zero in the cadence test, and a negative duration or count
    // has no meaning. Refuse boot with the offending key named.
    private static void ValidateAiCommander(WorldAiCommanderTuning t)
    {
        void AtLeastZero(float v, string key)
        {
            if (!(v >= 0f))
                throw new InvalidDataException($"ai-commander.{key}: must be >= 0 (got {v}).");
        }

        if (!(t.ThinkSeconds > 0f))
            throw new InvalidDataException($"ai-commander.think-seconds: must be > 0 (got {t.ThinkSeconds}).");
        AtLeastZero(t.TakeoverSeconds, "takeover-seconds");
        AtLeastZero(t.TargetMiners, "target-miners");
        AtLeastZero(t.MaxOutposts, "max-outposts");
        AtLeastZero(t.ReinforceSeconds, "reinforce-seconds");
        AtLeastZero(t.AttackAfterSeconds, "attack-after-seconds");
        AtLeastZero(t.AttackMinDrones, "attack-min-drones");
        AtLeastZero(t.AttackCooldownSeconds, "attack-cooldown-seconds");
    }

    // Cross-knob invariants on the resolved `ai:` navigation/docking tuning. These are the rules the
    // DockApproach state machine's comments document: break one and the maneuver doesn't misbehave
    // visibly, it silently stops working (a capture radius inside the brake cushion is a dead zone the
    // ship can never enter, so it only ever docks by sliding through the door in Transit). Fail fast at
    // boot with the offending YAML key named, like the rest of content loading — never mid-match.
    private static void ValidateAi(WorldAiTuning t)
    {
        void Positive(float v, string key)
        {
            if (!(v > 0f))
                throw new InvalidDataException($"ai.{key}: must be > 0 (got {v}).");
        }

        void Fraction(float v, string key)
        {
            if (!(v > 0f) || v > 1f)
                throw new InvalidDataException($"ai.{key}: must be in (0, 1] (got {v}).");
        }

        Positive(t.BrakeMargin, "brake-margin");
        Positive(t.ArrivalBandMult, "arrival-band-mult");
        Positive(t.DockStandoff, "dock-standoff");
        Positive(t.DockCapture, "dock-capture");
        Positive(t.DockOuterStandoff, "dock-outer-standoff");
        Fraction(t.DockCreepThrottle, "dock-creep-throttle");
        Fraction(t.DockDescentMaxThrottle, "dock-descent-max-throttle");
        Fraction(t.DockFacingDot, "dock-facing-dot");
        Positive(t.DockRollTol, "dock-roll-tol");

        if (t.DockCapture <= t.BrakeMargin)
            throw new InvalidDataException(
                $"ai.dock-capture ({t.DockCapture}) MUST exceed ai.brake-margin ({t.BrakeMargin}): Transit brakes to "
                    + "rest ~brake-margin short of the standoff point, so a smaller capture radius is a dead zone the "
                    + "ship can never enter — it would never promote to Align/Creep."
            );

        if (t.DockOuterStandoff <= t.DockStandoff)
            throw new InvalidDataException(
                $"ai.dock-outer-standoff ({t.DockOuterStandoff}) MUST exceed ai.dock-standoff ({t.DockStandoff}): the "
                    + "outer axis-acquire point has to clear the padded base sphere that the standoff point may sit "
                    + "inside (a recessed door pocket), or the straight-in leg's line-of-sight test flaps on drift."
            );
    }

    // Cross-knob invariants on the resolved `salvage:` tuning. Same fail-fast posture as ValidateAi:
    // a bad sweep here doesn't misbehave visibly, it produces loot nobody can ever pick up (a pickup
    // sphere smaller than the collision sphere means the item bounces off a hull it never touched
    // "closely enough"), items that never park (drag >= 1) or never exist (chance out of range).
    // Boot refuses with the offending YAML key named, never mid-match.
    private static void ValidateSalvage(WorldSalvageTuning t)
    {
        void Positive(float v, string key)
        {
            if (!(v > 0f))
                throw new InvalidDataException($"salvage.{key}: must be > 0 (got {v}).");
        }

        if (!(t.DropChance >= 0f) || t.DropChance > 1f)
            throw new InvalidDataException($"salvage.drop-chance: must be in [0, 1] (got {t.DropChance}).");

        Positive(t.EjectSpeed, "eject-speed");
        Positive(t.ItemRadius, "item-radius");
        Positive(t.PickupRadius, "pickup-radius");
        Positive(t.LifetimeSeconds, "lifetime-seconds");
        Positive(t.DropLifetimeSeconds, "drop-lifetime-seconds");
        Positive(t.RestSpeed, "rest-speed");

        // Drag is the fraction of velocity KEPT per second: 0 would freeze an item the tick it
        // spawns (no scatter at all) and >= 1 would let it coast forever past the sector edge.
        if (!(t.DragPerSecond > 0f) || t.DragPerSecond >= 1f)
            throw new InvalidDataException($"salvage.drag-per-second: must be in (0, 1) (got {t.DragPerSecond}).");

        if (t.PickupRadius < t.ItemRadius)
            throw new InvalidDataException(
                $"salvage.pickup-radius ({t.PickupRadius}) MUST be >= salvage.item-radius ({t.ItemRadius}): the pickup "
                    + "sphere is what a ship's hull tests against, so a smaller one lets an item ricochet off a ship it "
                    + "was never close enough to be collected by."
            );

        // The per-sector frame carries a u8 item count, so the cap has to stay addressable in a byte.
        if (t.MaxItemsPerSector < 1 || t.MaxItemsPerSector > 255)
            throw new InvalidDataException(
                $"salvage.max-items-per-sector: must be in [1, 255] (got {t.MaxItemsPerSector})."
            );
    }

    // Same fail-fast posture as ValidateSalvage. A zero multiplier must not get through: on the
    // projected defs 0 means "not a receiver", so it would silently switch the target off.
    private static void ValidateRipcord(WorldRipcordTuning t)
    {
        void Positive(float v, string key)
        {
            if (!(v > 0f) || !float.IsFinite(v))
                throw new InvalidDataException($"ripcord.{key}: must be > 0 (got {v}).");
        }
        void NotNegative(float v, string key)
        {
            if (!(v >= 0f) || !float.IsFinite(v))
                throw new InvalidDataException($"ripcord.{key}: must be >= 0 (got {v}).");
        }
        void Stick(float v, string key)
        {
            if (!(MathF.Abs(v) <= 1f))
                throw new InvalidDataException($"ripcord.{key}: must be in [-1, 1] (got {v}).");
        }

        Positive(t.BaseDelaySeconds, "base-delay-seconds");
        Positive(t.StationMultiplier, "station-multiplier");
        Positive(t.ProbeMultiplier, "probe-multiplier");
        Positive(t.ShipMultiplier, "ship-multiplier");
        NotNegative(t.ShipEnergyPerCost, "ship-energy-per-cost");
        Positive(t.ArrivalStandoff, "arrival-standoff");
        NotNegative(t.MinDistance, "min-distance");
        NotNegative(t.ArrivalClearance, "arrival-clearance");
        if (!(t.ArrivalSignatureMult >= 1f) || !float.IsFinite(t.ArrivalSignatureMult))
            throw new InvalidDataException($"ripcord.arrival-signature-mult: must be >= 1 (got {t.ArrivalSignatureMult}).");
        Stick(t.SpinYaw, "spin-yaw");
        Stick(t.SpinRoll, "spin-roll");
        if (t.ArrivalCandidates < 1 || t.ArrivalCandidates > 64)
            throw new InvalidDataException($"ripcord.arrival-candidates: must be in [1, 64] (got {t.ArrivalCandidates}).");
    }

    // Project + validate an authored special-class weight block into the runtime SpecialWeights.
    // Null in → null out (caller keeps its default). Fail-fast (like the rest of content loading) on
    // a negative share or an all-zero block: a distribution the seeder could never draw from is an
    // authoring bug, not a silently-tolerated one. Shared by the world seeding default and the
    // per-sector map override so both validate identically. `ctx` names the offending block.
    public static SpecialWeights? ParseSpecialWeights(SpecialWeightsDef? d, string ctx)
    {
        if (d is null)
            return null;
        float c = (float)(d.Carbonaceous ?? 0);
        float s = (float)(d.Silicon ?? 0);
        float u = (float)(d.Uranium ?? 0);
        if (c < 0 || s < 0 || u < 0)
            throw new InvalidDataException(
                $"{ctx}: special-weights must be non-negative (got carbonaceous={c}, silicon={s}, uranium={u})."
            );
        var w = new SpecialWeights
        {
            Carbonaceous = c,
            Silicon = s,
            Uranium = u,
        };
        if (!w.AnyPositive)
            throw new InvalidDataException(
                $"{ctx}: special-weights has no positive share — at least one of carbonaceous/silicon/uranium must be > 0."
            );
        return w;
    }
}
