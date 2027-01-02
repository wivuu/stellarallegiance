using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SimServer.Assets;
using SimServer.Content;
using StellarAllegiance.Shared;
using static StellarAllegiance.Shared.Vec3;

namespace SimServer.Sim;

// The authoritative 30 Hz match simulation, ported from the module's SimulateTick
// (module/spacetimedb/Lib.cs) + TryFire/FirstEntryTime (Weapons.cs) onto plain process
// memory: no datastore, no transactions, no per-row serialization — Step() touches only
// arrays and dictionaries. Single-threaded by design (the sim thread owns all state);
// inputs/joins arrive through thread-safe queues drained at the top of each step.
//
// Scaffold scope (deliberately deferred, see plan): escape pods, rescue, docking,
// PIG drones, match phases/lobby. Death here is a simple timed respawn at the team base.
public sealed partial class Simulation
{
    public const uint TickHz = (uint)FlightModel.TickRate;
    private const int ShotRingSize = 128; // > max ProjectileLifeTicks, with every range upgrade researched

    public const byte PodClass = 255; // reserved "class" selecting the Pod flight profile

    // ---- Mechanics tuning — authored in world.yaml (`mechanics:` / `combat:`), resolved
    // once in the ctor from Content.World. Second-authored durations become ticks here. ----
    // From one payday to the next (the faction's pay interval). Public for tests.
    public readonly uint PaycheckTicks;
    private readonly float DockRadiusFrac; // dock when within this fraction of your OWN base radius
    private readonly float LaunchSpeed; // u/s catapult out of the docking-exit hardpoint on spawn
    private readonly float RescueRadius; // pod pickup distance (no need to directly intersect)
    private readonly float PodEjectSpeed; // u/s initial fling (decays to Pod.MaxSpeed)
    private readonly float PodEjectSpin; // rad/s initial tumble (decays via angular drag)
    private readonly WorldMechanicsTuning _mech; // gate/warp knobs read at their use sites
    private readonly WorldCombatTuning _combat; // collision damage + boundary hazard
    private readonly WorldScoringTuning _scoring; // scoreboard weights + credit window (Simulation.Scoring.cs)

    // Mining tuning reads through the LIVE World (not a ctor-cached copy): the world owns the knob
    // set it seeded ore with, and StartMatch may swap in a fresh World — harvest rate/standoff must
    // follow it (and a test world's custom knobs must actually drive the sim).
    private WorldMiningTuning _mining => World.Mining;

    // The resolved content this match runs on (GameContent defaults, optionally YAML-overlaid at
    // boot). ONE source of truth with the defs streamed to the client (Protocol.BuildDefs(Content)),
    // so server authority and client prediction can never drift. Exposed for the hub's def frame.
    public ContentSet Content { get; }

    // Instance lookups built from Content in the ctor (were static-from-GameContent before the
    // Stage-1 content pipeline). WeaponDefs is keyed by WeaponId (a muzzle's hardpoint names the
    // weapon it fires); ShipDefs by ClassId; _stats memoizes the flight profile per (class, equipped
    // afterburner, team multipliers) derived from the loaded defs, so a YAML-overridden ship flies the authored numbers
    // on BOTH sides.
    private readonly Dictionary<uint, WeaponDef> WeaponDefs;
    private readonly Dictionary<byte, ShipClassDef> ShipDefs;
    private readonly Dictionary<(byte cls, ushort afterburnerId, FlightBoost boost), ShipStats> _stats = new();

    // A weapon muzzle in LOCAL ship space — the offset the bolt spawns at and the forward it
    // fires along. Single-sourced from the authored ShipClassDef hardpoints so the server's
    // hit-detection muzzles match the bolts the client renders from the same defs.
    private readonly record struct Muzzle(Vec3 Off, Vec3 Dir, uint WeaponId);

    // Per-class weapon muzzles, indexed by ClassId. A class with several Weapon hardpoints
    // (the Fighter's twin cannons) fires one bolt from EACH muzzle every fire tick; the array
    // for a class is in hardpoint declaration order, which fixes each muzzle's barrel index so
    // the per-barrel spread seed (FlightModel.SpreadDirection) matches the client.
    private readonly Muzzle[][] ClassMuzzles;

    // Per-class AUTHORED turret-station guns, indexed by ClassId, in hardpoint declaration order —
    // the station order every crew seat index and ShipSim.TurretWeaponIds array uses. Only a BOUND
    // station counts (Kind == Turret && Mount == Gun); an appended, unauthored HP_Turret mesh node
    // projects NoWeapon + NonMountable and is a marker, not a seat. A hull with no stations gets
    // an empty array (shared, never mutated — hand it out, don't write through it).
    private readonly uint[][] ClassTurretGuns;

    private static uint[][] BuildTurretGuns(IReadOnlyList<ShipClassDef> defs, int length)
    {
        var table = new uint[length][];
        for (int i = 0; i < table.Length; i++)
            table[i] = System.Array.Empty<uint>();
        foreach (var d in defs)
        {
            if (d.ClassId >= table.Length)
                continue;
            List<uint>? guns = null;
            foreach (var h in d.Hardpoints)
                if (h.Kind == HardpointKind.Turret && h.Mount == WeaponMountKind.Gun)
                    (guns ??= new()).Add(h.WeaponId);
            if (guns is not null)
                table[d.ClassId] = guns.ToArray();
        }
        return table;
    }

    // The authored turret guns for a class — what a ship flying its default stations streams.
    public uint[] AuthoredTurretIds(byte cls) =>
        cls < ClassTurretGuns.Length ? ClassTurretGuns[cls] : System.Array.Empty<uint>();

    private static Muzzle[][] BuildMuzzles(IReadOnlyList<ShipClassDef> defs)
    {
        int max = 0;
        foreach (var d in defs)
            if (d.ClassId != GameContent.PodClassId && d.ClassId > max)
                max = d.ClassId;
        var table = new Muzzle[max + 1][];
        for (int i = 0; i < table.Length; i++)
            table[i] = System.Array.Empty<Muzzle>();
        foreach (var d in defs)
        {
            if (d.ClassId == GameContent.PodClassId)
                continue;
            var list = new List<Muzzle>();
            foreach (var h in d.Hardpoints)
                if (h.Kind == HardpointKind.Weapon)
                    list.Add(new Muzzle(new Vec3(h.OffX, h.OffY, h.OffZ), new Vec3(h.DirX, h.DirY, h.DirZ), h.WeaponId));
            table[d.ClassId] = list.ToArray();
        }
        return table;
    }

    // A ship's full hull: its def's (a pod's own; an unknown class reads as the Scout) × its team's MaxArmorShip.
    private float HullFor(ShipSim s) =>
        HullDefFor(s).MaxHull * TeamAttr(s.Team, Allegiance.Factions.Model.GameAttribute.MaxArmorShip);

    // The class def a ship's HULL stats come from — pools, vision, signature, default equipment, the
    // flight block. Unknown class falls back to the Scout def. A pod flies the Pod
    // def (no slots, no pools), so every hull rule resolves the SAME effective class. The per-ship
    // shield and afterburner come from the EQUIPPED parts instead (Simulation.Equipment.cs).
    private ShipClassDef HullDefFor(byte cls) => ShipDefs.TryGetValue(cls, out var d) ? d : ShipDefs[FlightModel.ClassScout];

    private ShipClassDef HullDefFor(ShipSim s) => HullDefFor(s.IsPod ? GameContent.PodClassId : s.Class);

    // The single damage seam: every ship-damage site routes through here so the shield rule
    // (WeaponRules.Hit) is applied ONCE and consistently. `by` is the weapon behind the hit: the damage
    // table scales it against the shield and the hull it meets. Null = no weapon (a collision, the sector
    // boundary), which does its plain damage to both. ShieldDamageTick stamps this tick so the recharge
    // sweep waits out the delay. Death is still resolved by the end-of-step Health<=0 pass, not here.
    //
    // attackerClientId is the PILOT behind the damage (-1 = nobody — a PIG, a collision, the sector
    // boundary, an ownerless mine), and it is the ONE place kill credit is stamped. Credit only
    // lands on damage that actually reached the HULL: a hit the shield fully absorbs returns early
    // and leaves the previous stamp alone, matching the agreed "damaged the hull" rule. Friendly
    // fire never reaches here (blasts/mines skip same-team, same-team bolts route to ApplyHeal) but for a gate
    // bomb's, which passes no attacker at all, so the self-hit guard below is the only ownership check needed.
    //
    // attackerShipId is the SHIP behind it, drones included (0 = none). It feeds the pilot's "who is hurting me
    // most" key and, unlike credit, counts what the shield took too.
    private void ApplyDamage(
        ShipSim s,
        float dmg,
        uint tick,
        WeaponDef? by = null,
        int attackerClientId = -1,
        ulong attackerShipId = 0
    )
    {
        if (dmg <= 0f)
            return;
        float shield = ShieldsEnabled && ShieldCapacityFor(s) > 0f ? s.Shield : 0f;
        float before = shield;
        float hullDmg = WeaponRules.Hit(
            dmg,
            by?.VsShield(s.ShieldPart) ?? 1f,
            by?.Against(HullDefFor(s).DefenseType) ?? 1f,
            ref shield,
            ShieldDownAt(s)
        );
        if (shield != before)
        {
            s.Shield = shield;
            s.ShieldDamageTick = tick;
        }
        float taken = before - shield + MathF.Max(hullDmg, 0f);
        if (attackerShipId != 0 && taken > 0f && s.OwnerClientId >= 0)
            (s.HurtBy ??= new DamageTrack()).Add(attackerShipId, taken, tick);
        if (taken > 0f && by is not null && !(_ships.TryGetValue(attackerShipId, out var from) && from.Team == s.Team))
            Alerts.ShipHit(s, tick);
        if (hullDmg <= 0f)
            return; // the shield held, or this weapon does nothing to this kind of armor
        if (attackerClientId >= 0 && attackerClientId != s.OwnerClientId)
        {
            s.LastHitByClient = attackerClientId;
            s.LastHitTick = tick;
        }
        if (attackerShipId != 0 && _ships.TryGetValue(attackerShipId, out var attacker))
            s.LastHitBy = (attacker.Team, attacker.IsPod ? GameContent.PodClassId : attacker.Class, tick);
        s.Health -= hullDmg;
    }

    // Nanite heal: a healing bolt hitting a same-team ship restores hull only. Shields are never
    // touched (no ShieldDamageTick stamp, no shield pool change) and the hull is clamped to the
    // hull's max (HullFor). The damage table scales a repair like a hit. The health stream carries the new
    // value to clients like any other change, so the HUD shows the bar rise naturally — no separate wire
    // event. Enemy hits never reach here (FireBolt only targets same-team ships for a healing weapon);
    // self-hits are excluded there too.
    private void ApplyHeal(ShipSim s, float power, WeaponDef by)
    {
        power *= by.Against(HullDefFor(s).DefenseType);
        if (power <= 0f)
            return;
        s.Health = MathF.Min(s.Health + power, HullFor(s));
    }

    // The EFFECTIVE weapon id at a ship's weapon-hardpoint barrel: the spawn-validated override
    // when one exists, else the authored class default. THE read seam for every armed-mount
    // consumer (TryFire, MissileMountFor(ship), the loadout wire table).
    private uint WeaponIdAt(ShipSim s, int barrel) =>
        s.MountWeaponIds is { } m && barrel < m.Length ? m[barrel] : ClassMuzzles[s.Class][barrel].WeaponId;

    // A class's AUTHORED primary gun — the first Bolt-kind muzzle, or the Scout gun if the hull
    // carries no bolt weapon (missile racks are ignored). Class-based by design: it only drives
    // the PIG threat heuristic (a rough per-class damage guess is fine for an enemy that may have
    // swapped guns or flown a researched tier).
    private WeaponDef PrimaryWeapon(byte cls)
    {
        var m = cls < ClassMuzzles.Length ? ClassMuzzles[cls] : System.Array.Empty<Muzzle>();
        foreach (var mz in m)
            if (WeaponDefs.TryGetValue(mz.WeaponId, out var wd) && wd.Kind.IsGun() && !wd.IsHealing)
                return wd; // a healing gun (ER Nanite) is never a threat weapon — skip it
        return WeaponDefs[GameContent.ScoutWeaponId];
    }

    // The first EFFECTIVE Missile-kind mount for this ship (per-ship loadout aware) + its def, or
    // null when the hull authors no rack / every rack slot was emptied. The returned Muzzle carries
    // the effective weapon id; its geometry is the class table's (overrides never move a mount).
    private (Muzzle mount, WeaponDef w)? MissileMountFor(ShipSim s)
    {
        var muzzles = s.Class < ClassMuzzles.Length ? ClassMuzzles[s.Class] : System.Array.Empty<Muzzle>();
        for (int barrel = 0; barrel < muzzles.Length; barrel++)
            if (WeaponDefs.TryGetValue(WeaponIdAt(s, barrel), out var wd) && wd.Kind == WeaponKind.Missile)
                return (new Muzzle(muzzles[barrel].Off, muzzles[barrel].Dir, wd.WeaponId), wd);
        return null;
    }

    // Flight stats for a hull + its EQUIPPED afterburner (null = none), derived from the LOADED defs
    // via the SAME path the client takes (ShipStats.FromDef(hull, afterburner, boost)) — so server authority
    // and client prediction integrate bit-identically. Memoized per (class, afterburner id, team
    // multipliers): a handful of combinations per match. Read through ShipSim.Stats (set by ApplyEquipment
    // and again when research changes the multipliers), so every consumer flies the ship's real booster,
    // never the class default.
    private ShipStats StatsFor(ShipClassDef hull, EquipmentDef? afterburner, byte team)
    {
        var boost = FlightBoostFor(team);
        var key = (hull.ClassId, afterburner?.EquipmentId ?? EquipmentDef.NoEquipment, boost);
        if (!_stats.TryGetValue(key, out var st))
            _stats[key] = st = ShipStats.FromDef(hull, afterburner, boost);
        return st;
    }

    // Everything this step reported to the hub (one-shot events, change flags, notices) — see
    // StepEvents.cs. Written during Step(), read by ClientHub.AfterStep(), cleared at the next Step().
    public readonly StepEvents Events = new();
    public readonly AlertWatch Alerts;
    public readonly Wallets Wallets;
    public readonly MoneyRequests MoneyRequests;

    public sealed class ShipSim
    {
        public ulong ShipId;
        public int OwnerClientId; // a connected client's id, or -1 for server-owned (PIGs / PIG pods)
        public byte Team;
        public byte Class;
        public uint SectorId;
        public ShipState State; // shared FlightModel state (pos/vel/rot/angvel/mass/ab)
        public float Health;

        // Regenerating energy shield layered over Health. Shield absorbs damage first (overflow spills
        // to hull); ShieldDamageTick stamps the last tick it took damage, gating the recharge delay.
        // The capacity is the EQUIPPED shield part's (ShieldPart, × team attributes); no part = no
        // shield. Set full at spawn (players); recharged in the Step sweep.
        public float Shield;
        public uint ShieldDamageTick;
        public uint PodEndTick; // an escape pod's life support runs out on this tick; 0 = never

        // Additive radar-signature bias (SignatureModel.Bias) — the per-ship ability seam. Seeded at spawn by
        // ApplyEquipment with the hull's projected SignatureBias; 0 = neutral. The parts add theirs live.
        public float SigBias;

        // ---- Equipment + resource pools (equipment PR; Simulation.Equipment.cs) ----
        // EquipmentIds[slot] = the EFFECTIVE part in each equipment slot (EquipmentDef.Slot*;
        // NoEquipment = deliberately empty), resolved at spawn by ResolveLoadout (validated + tier-
        // migrated); null = the class's DefaultEquipment — every drone and pod, and any pilot who
        // launched the defaults unmigrated (MountWeaponIds' "null = authored" fast path: no wire row).
        // ShieldPart / AfterburnerPart / CloakPart are the resolved defs (null =
        // empty slot) and Stats the per-ship flight profile, ShipStats.FromDef(hull, AfterburnerPart, the
        // team's multipliers) — all set by ApplyEquipment, so no consumer re-resolves the class default.
        // In flight the pilot may swap them (Simulation.Inventory.cs), and research moves Stats (ApplyTeamAttributes).
        public ushort[]? EquipmentIds;
        public EquipmentDef? ShieldPart;
        public EquipmentDef? AfterburnerPart;
        public EquipmentDef? CloakPart;
        public ShipStats Stats;

        // The live resource pools (energy, magazine, ammo-pack charges, cloak level), stepped in Pass A
        // by THE shared rule (shared/ShipResources.cs). PoolsAtFire is the snapshot taken right after
        // the tick's ammo step — the pools its fire phase started with — which ShipRecord.Pools
        // carries for LastInputTick. Filled at spawn (FillPools); a pod carries none.
        public ShipPools Pools;
        public ShipPools PoolsAtFire;

        // The cheapest AmmoPerShot over the effective barrels + turret stations (0 = no ammo gun, so
        // no pack ever loads). Cached: RefreshMinAmmoPerShot re-derives it wherever the mounts are
        // written (spawn, a salvaged gun).
        public ushort MinAmmoPerShot;

        // Tick the pending ammo-pack load completes on (0 = nothing loading) — FuelLoadEndTick's twin.
        // The charge is already spent (Pools.AmmoPacks decremented) and the ammo guns stay dry until
        // this tick. Never on the wire: each peer derives it from the same pools (the commit reads no
        // input — ShipResources.AmmoStep).
        public uint AmmoLoadEndTick;
        public uint LastInputTick;
        public uint LastFireTick;

        // ---- Per-ship weapon loadout (hangar mount overrides, validated at spawn) ----
        // MountWeaponIds[barrel] = the EFFECTIVE weapon id at that weapon-hardpoint barrel
        // (HardpointDef.NoWeapon = deliberately-empty slot); null = the authored class default
        // (pods/miners always null; a PIG only when research upgraded it). Geometry always comes from
        // ClassMuzzles — an override swaps WHAT a mount fires, never WHERE it sits. Read through
        // WeaponIdAt.
        public uint[]? MountWeaponIds;

        // TurretWeaponIds[station] = the EFFECTIVE gun at that crew-served TURRET station, in
        // hardpoint declaration order (the same order AuthoredTurretIds/ClassTurretStations use);
        // null = the class's authored stations, which is every ship with no captain swap (PIGs/
        // pods/miners always null). A station is manned by a riding gunner, not the pilot, and
        // costs no payload budget.
        public uint[]? TurretWeaponIds;

        // ---- Hangar crew (Simulation.Crew.cs) ----
        // CrewSeats[station] = the riding gunner's client id at that turret station (-1 open) — the
        // SAME array instance CrewShip.SeatGunnerIds holds, so a seat change needs no copy. Crew is
        // the record this ship flies for; BOTH are null on every ship with no crew (and the release
        // seam keys off Crew, never _byClient — a pod ejection rebinds _byClient under the captain).
        public int[]? CrewSeats;
        public CrewShip? Crew;

        // ---- Crew-served turret aim + fire (v42 crews slice 2; Simulation.Firing.TryFireTurrets) ----
        // TurretAim[slot] = that station's CURRENT ship-local aim — the aim its gunner sent, clamped
        // into the station's arc by the shared TurretAim rule (turret aim is client-authoritative:
        // the server trusts it and never traverses toward it); TurretLastFire[slot] = its OWN cadence
        // stamp, which is also the per-seat stamp MsgTurrets carries. Both are sized to the class's
        // station count at spawn for EVERY hull that authors stations — crewed or not, since a PIG
        // bomber simply never has a gunner holding fire — and seeded to TurretAim.Rest(zenith).
        // LastTurretFireTick is the ship-wide "a station fired this tick" stamp radar signature and
        // PIG aggro read BESIDE LastFireTick. A turret NEVER touches LastFireTick / MountLastFire:
        // those drive the client's PILOT-bolt rebuild, and a turret bolt is rebuilt from its own
        // TurretRecord along the streamed aim instead.
        public Vec3[]? TurretAim;
        public uint[]? TurretLastFire;
        public uint LastTurretFireTick;

        // "This ship's turret state changed this tick" — an aim that moved, a station that fired, a
        // seat that went back to rest. Collected into StepEvents.TurretUpdates (and cleared) at the
        // end of Step, where it becomes this tick's MsgTurrets frames.
        public bool TurretDirty;

        // Per-mount gun cadence gates (FireCadence.MountFires), lazily sized to the class muzzle
        // array in TryFire. LastFireTick stays the wire stamp "some gun fired this tick"; clients
        // derive WHICH mounts from the same shared rule, so these never go on the wire.
        public uint[]? MountLastFire;

        // The cargo HOLD: spares and what this hull picked up but could not equip
        // (Simulation.Salvage.cs) or unmounted (Simulation.Inventory.cs). One entry per slot
        // (ShipClassDef.CargoCapacity slots): a gun or a piece of equipment is one part (Count 1, never merged), a
        // Missiles/Cargo entry is one stack (same ItemId merges, capped at 255). It costs NO payload
        // but weighs as much as it does mounted, re-drops on death and is emptied on dock. Kinds are
        // ItemKind's. null = empty (the common case).
        public List<(byte Kind, uint ItemId, byte Count)>? Hold;

        // ---- In flight (Simulation.Inventory.cs) ----
        public uint[]? ReadyTicks; // the tick each part is armed at (MountReady's layout); null = nothing was mounted in flight
        public uint BoosterArmTick; // when Stats takes in a newly mounted afterburner; 0 = it has
        public byte[]? GunsOff; // the barrels the pilot has switched off; null = none
        public byte[]? GunsOffInput; // the input list GunsOff was made from

        public ShipInputState HeldInput; // replayed on ticks with no exact-stamped input
        public bool Alive;
        public uint RespawnAtTick; // when !Alive

        // AI combat drone — server-driven via the PIG brain (Simulation.Pig.cs), not client input.
        // Orthogonal to Kind: a PIG escape pod is BOTH IsPig and Kind.Pod (IsPig = AI-controlled, Kind
        // = role/form). A player pod carries IsPig=false; MakePod carries the dead ship's IsPig over.
        public bool IsPig;

        // One of a performance run's scripted ships (Simulation.Stress.cs).
        public bool IsStress;

        // The ship's mutually-exclusive ROLE (combat hull / ejected pod / ore miner / constructor).
        // Replaces the old IsPod/IsMiner bools — Kind == ShipKind.Pod is an ejected pod (slow, unarmed,
        // flown by its owner or auto-flown home by PodThink), Kind == ShipKind.Miner is an AI ore
        // harvester. The PIG brain skips miner ships. See shared/ShipKind.cs for the full axis notes.
        public ShipKind Kind;

        // Derived role accessors — Kind is the single source of truth, so these can never drift from
        // it. Reads only; to change a ship's role, assign Kind. Keeps the many pod/miner read sites
        // (incl. negations like !s.IsPod) terse without a second stored flag.
        public bool IsPod => Kind == ShipKind.Pod;
        public bool IsMiner => Kind == ShipKind.Miner;

        // AI ore miner (Kind == ShipKind.Miner) live hold: He3 units, 0..the class def's OreCapacity.
        // HarvestStep fills it, an offload drains it.
        public float Ore;

        // True on the ticks a miner actually moved ore this step (drives ShipFlagMining on the wire so
        // clients can tag the drone as actively harvesting). Set/cleared per tick in MinerExecute.
        public bool IsHarvesting;

        // Tick of the most recent resolved physical contact (ship, asteroid, or base bounce) —
        // stamped by every bounce seam, damaging or not. Consumed by DisruptCollidedMiners: a
        // Harvesting miner bumped this tick drops its beam and re-approaches the rock.
        public uint LastCollisionTick;

        // Kill credit (scoreboard): the last ENEMY PILOT whose damage reached this ship's HULL, and
        // the tick it landed. Stamped in the single ApplyDamage seam; -1 = nobody holds credit.
        // Unowned damage (PIG / collision / boundary / ownerless mine) deliberately does NOT clear
        // the stamp — shoving a wounded foe into a rock still credits the shooter; the stamp simply
        // ages out after Scoring.CreditWindowSeconds. Never serialized.
        public int LastHitByClient = -1;
        public uint LastHitTick;

        // The last enemy ship whose damage reached the hull, with or without a pilot. Only the kill lines read it.
        public (byte Team, byte Class, uint Tick)? LastHitBy;

        // What its own pilot is told about being noticed (AwarenessMessage): who has hurt it lately (null = nobody
        // yet; only kept for a player's ship), and its signature as the last vision sweep measured it (0 = no sweep
        // yet, or no fog of war).
        public DamageTrack? HurtBy;
        public float RadarSignature;
        public ulong LastMissileId; // 0 = none fired yet

        // Server-side autopilot engaged on this ship (player-requested navigation, WP1). While set,
        // InputFor synthesizes steering instead of using the client's held input, and WriteShip raises
        // ShipFlagAutopilot so the owning client suspends its own-ship prediction. The target is one of
        // {ship, base, rock, waypoint} — resolved each tick in AutopilotStep by ApKind.
        public bool ApEngaged;

        // Engaged with a control still held (the held throttle): it doesn't count as taking over until the
        // controls have gone neutral once.
        public bool ApAwaitNeutral;
        public byte ApKind; // 0 ship, 1 base, 2 rock, 3 waypoint (matches MsgSetAutopilot kind)
        public ulong ApTargetId; // target entity id (ship / base / rock); 0 for waypoint
        public uint ApWaypointSector; // waypoint's sector (ApKind==3); 0 / ignored for entity kinds
        public Vec3 ApWaypointPos; // waypoint position (ApKind==3); ignored for entity kinds

        // ---- Friendly-base docking maneuver (server-only, NEVER serialized) — the 3-phase state
        // machine in DockApproach. Reset on every autopilot engage; recomputed live each tick with
        // per-tick demotion guards (a hull bounce / drift / bad alignment self-heals to Transit). ----
        public byte ApDockPhase; // 0 Transit, 1 Align, 2 Creep — friendly-base dock leg only
        public int ApDockDoor = -1; // sticky BaseDockFaces index for this engagement (-1 = unchosen)
        public uint ApDockPhaseTick; // tick of the last phase change (align/creep timeouts)

        // ---- Ripcord (Simulation.Ripcord.cs) ----
        public byte RipAskMode; // the request waiting for neutral controls (RipcordMessage.Mode*)...
        public uint RipAskSector;
        public uint RipAskUntil; // ...refused at this tick; 0 = no request waiting
        public uint RipStartTick;
        public uint RipEndTick; // the tick the ship jumps; 0 = not ripcording
        public uint RipHelmTick; // miners and constructors: the last tick their brain wanted the countdown
        public RipcordReceiver RipTargetKind; // the receiver: whose id it is
        public ulong RipTargetId;
        public uint RipTargetSector; // where a replacement is looked for if it is lost
        public byte RipcordLeft; // the ship record's countdown, 0.2 s steps
        public uint RipArriveTick; // when it last came out of a jump; 0 = never this sortie

        // ---- Guided-missile launcher state (0 / false on hulls with no missile mount) ----
        public byte MissileAmmo; // rounds left in the rack (init = mount MagazineSize at spawn)
        public uint LastMissileTick; // last tick a missile launched (fire-cadence gate)
        public ulong LockTargetId; // the ship this ship is trying to lock (from input)
        public float Lock; // how far the lock has got, 0..1: how well a missile fired now would lead its target
        public bool Locked => Lock >= 1f;
        public byte LockState; // wire byte: bit7 = Locked, bits0-6 = progress 0..100 (computed in UpdateLock)

        // ---- Chaff / mine dispenser state (0 on hulls carrying no matching cargo) ----
        // Ammo comes from the validated spawn cargo (D6), NOT a rack MagazineSize; the weapon ids are
        // the class's chaff/mine dispenser WeaponDefs (resolved at spawn). Last*Tick are the
        // authoritative cadence gates for held-input replay (mirror LastMissileTick).
        public byte ChaffAmmo;
        public byte MineAmmo;
        public uint LastChaffTick;
        public uint LastMineTick;
        public uint ChaffWeaponId;
        public uint MineWeaponId;
        public uint MineCargoId; // the cargo line in the one mine bay (Prox Mine or Mine Pack), like ProbeCargoId
        public uint ChaffCargoId; // and in the one chaff dispenser (Counter or Hvy Counter)

        // ---- Recon-probe dispenser state (0 on hulls carrying no probe cargo) — same D6/D9 seam
        // as the chaff/mine ammo above (Simulation.Probes.cs). ----
        public byte ProbeAmmo;
        public uint LastProbeTick;
        public uint ProbeWeaponId;

        // The cargo line those probes came from. Several probe lines share the ONE bay (EWS, ripcord), and
        // a researched tier's def carries no CargoId, so the ship has to remember it.
        public uint ProbeCargoId;

        // ---- Fuel-pod reserve (0 on hulls carrying no fuel cargo). No dispenser/weapon and no
        // input: a charge auto-consumes in Pass A when the tank empties while boost is held. ----
        public byte FuelPodAmmo; // charges left (packs × ChargesPerPack, capped 255)
        public float FuelPodFuelPerCharge; // tank refill per consumed charge (clamped to MaxFuel)
        public uint FuelPodReloadTicks; // ticks a charge takes to load out of the hold (0 = instant)

        // Tick the in-progress pod load completes on, or 0 when no load is pending. The pod is
        // already spent (FuelPodAmmo decremented) — the tank stays EMPTY until this tick, so the
        // afterburner really does die while the charge is loading. Mirrored client-side by
        // PredictionController.ConsumeFuelPod. (Tick 0 never runs a Step, so 0 is a safe sentinel.)
        public uint FuelLoadEndTick;

        // Last tick this ship spawned a minefield hit-FX ping (rate-limits the client's small
        // explosion + pop while it sits inside a lethal field — StepMines throttles off this).
        public uint LastMineFxTick;

        // Being-locked warning: 0 = no enemy locking me, 1 = a lock is progressing, 2 = a lock
        // completed. Reset to 0 every tick before Pass A, raised by UpdateLock on the TARGET; the
        // wire flags byte carries it to the client (ShipFlagLockingMe/LockedMe).
        public byte ThreatLockState;

        // ---- Carriers (Simulation.Carriers.cs) ----
        public bool ShieldLowered; // the pilot of a carrier has switched its shield off
        public bool BayOpen; // a carrier other ships can fly into: its shield is down, or not up again yet
        public ulong LandedOnShip; // the carrier that refitted this ship and that it hasn't left behind yet; 0 = none
        public (uint cargoId, byte count)[]? LaunchHold; // the packs it launched with, for a refit; null = the hull's own

        // What a dock pays back (D7): the hull's price, and that of the missiles and probes of PaidLoad still aboard.
        // 0 for PIGs/pods (they pay nothing).
        public int PaidCost;
        public List<PaidItem>? PaidLoad; // the priced missiles and probes it launched with; null = none (Simulation.Pay.cs)
        public int PaidFromWallet; // the part of PaidCost the pilot paid themselves (Wallets)

        // Why this ship left the world, carried on its ShipGone so the client renders the right FX
        // instead of guessing (GoneDestroyed = fiery blast, GoneClean = silent despawn for a
        // voluntary dock / pod rescue). Default 0 = destroyed; DockShip flips it to clean.
        public byte GoneReason;

        // Tick-stamped input ring (module ShipInput buffer equivalent): an input stamped
        // for tick T is applied exactly AT tick T, so the server replays the same input
        // sequence the client predicted with — the contract client prediction relies on.
        public readonly ShipInputState[] InputRing = new ShipInputState[InputRingSize];
        public readonly uint[] InputRingTick = new uint[InputRingSize]; // 0 = empty slot
    }

    public const int InputRingSize = 96;

    // An in-flight guided missile. A separate entity from ShipSim (own list, no flight-model
    // integration): flown by MissileGuidance in StepMissiles, direct-Power damage on impact.
    // Ids come from the shared _nextShipId counter (unique across ships + missiles).
    public sealed class MissileSim
    {
        public ulong MissileId;
        public ulong OwnerShipId; // launching ship (never a valid sweep target)

        // Kill credit for the warhead (direct hit, base hit and splash all inherit it). Carried on
        // the missile rather than looked up from OwnerShipId at detonation: a torpedo outlives its
        // launcher routinely, and the ledger is keyed by client id. -1 = a PIG's missile.
        public int OwnerClientId = -1;
        public byte Team; // owner team (friendlies are not swept)
        public uint WeaponId; // missile-kind WeaponDef (ballistics + model/trail)
        public uint SectorId;
        public Vec3 Pos;
        public Vec3 Vel;
        public Vec3 Nose; // where it points and its engine pushes; Vel is where it is going
        public float Lead; // the lock it was fired with, 0..1 (MissileGuidance.Fly)
        public float TImpact; // seconds to its target, by the last step's reckoning
        public float CoastLeft; // seconds before it steers and its engine lights
        public ulong TargetShipId; // the ship the seeker homes on (0 / invalid → flies on straight)
        public uint ExpireAtTick; // launch tick + ProjectileLifeTicks

        public float Health; // damage it still takes before it blows up (WeaponDef.HitPoints; 0 = can't be shot)
        public bool Gone; // blew up earlier this step; StepMissiles takes it off the list at its end

        // The puff that drew it off the ship it was after (TargetShipId is then 0). 0 = not decoyed.
        public ulong DecoyChaffId;
    }

    // Live missiles (appended by TryFireMissile in Pass A, stepped in StepMissiles). Exposed to the
    // hub for AOI-filtered MsgMissiles fan-out.
    private readonly List<MissileSim> _missiles = new();
    public IReadOnlyList<MissileSim> Missiles => _missiles;

    // Live minefields (deployed by TryDeployMine, stepped in StepMines). The hub streams the client's
    // anchor-sector fields on change + coarse keepalive (a lethal static hazard must not AOI-pop).
    public IReadOnlyList<MineFieldSim> Minefields => _minefields;

    // AttackerClientId rides the queued bolt so kill credit survives the flight time: the shooter may
    // have died, docked or reconnected by the tick the shot resolves, and the ledger is keyed by
    // client id, not by a live ShipSim. -1 = nobody (a PIG's bolt).
    private readonly record struct PendingShot(
        ShotHit Hit,
        ulong TargetId, // of the ship, probe, missile or rock; a base's index
        float Damage, // to what it hits, blast included
        WeaponDef Weapon,
        float Scale, // the shooter's team damage upgrades, for the blast
        byte Team,
        uint Sector,
        Vec3 Pos, // where it ends
        int AttackerClientId,
        ulong AttackerShipId // 0 = not fired by a ship
    );

    private enum ShotHit : byte
    {
        Nothing, // reached the end of its flight
        Wall, // stopped by something it does nothing to: a gate, or a base it can't hurt
        Ship,
        Base,
        Probe,
        Missile,
        Rock,
    }

    // Settable (not readonly) so a map switch can swap in a fresh arena at match start (StartMatch,
    // sim thread). Reads across the sim keep working — it's a reference field, reassignment is atomic.
    public World World { get; private set; }
    private readonly ILogger _log;
    private readonly Dictionary<ulong, ShipSim> _ships = new();
    private readonly List<ShipSim> _order = new(); // stable iteration order
    private ulong _nextShipId = 1;
    private uint _tick;

    // Server-only RNG for non-deterministic gameplay effects whose result is baked into
    // ship state (warp exit jitter, pod eject impulse/tumble, PIG patrol waypoints, launch-exit
    // pick) — clients read the result from snapshots, they never reproduce the draw, so plain
    // Random is fine. Time-seeded in production; a console suite (or SIM_RNG_SEED) can pin it so
    // PIG behaviour repeats run to run — see the ctor's rngSeed parameter.
    private readonly Random _rng;

    // Inputs/joins from socket threads, drained by the sim thread each step.
    private readonly Queue<(int clientId, uint tick, ShipInputState input)> _inputQueue = new();

    // Player autopilot engage/disengage requests (MsgSetAutopilot), drained alongside the input queue.
    private readonly Queue<(int clientId, byte mode, byte kind, ulong id, uint sector, Vec3 pos)> _autopilotQueue = new();
    private readonly Queue<(
        int clientId,
        byte team,
        byte cls,
        (uint cargoId, byte count)[] cargo,
        ulong launchBaseId,
        (byte hpIndex, uint weaponId)[] mounts,
        (byte slot, ushort equipmentId)[] equipment,
        (byte kind, uint itemId, byte count)[] spares
    )> _joinQueue = new();
    private readonly Queue<int> _leaveQueue = new();

    // Unexpected-drop detach (park the ship for the grace window) and reconnect reclaim (hand it
    // back to the returning connection), both keyed by the connection's reconnect token.
    private readonly Queue<(int clientId, string token)> _detachQueue = new();
    private readonly Queue<(int clientId, string token)> _reclaimQueue = new();
    private readonly object _qLock = new();

    // How long a disconnected player's ship is held in the sim before it's reaped — the window a
    // reconnecting client has to reclaim it (world.yaml `reconnect-grace-seconds`, stock 5s).
    // The ship stays simulated and vulnerable.
    private readonly uint GraceTicks;

    // Ships held alive after an unexpected drop, keyed by the connection's reconnect token (hex).
    // Value is the still-bound OLD client id (the ship is still in _byClient[oldClientId]) plus
    // the tick at which the hold expires. Keyed by old client id rather than ShipSim so a
    // death->escape-pod swap during the grace window is followed transparently. Sim-thread only.
    private readonly Dictionary<string, (int oldClientId, uint expiryTick)> _heldOrphans = new();

    // The ship a client currently controls — a combat ship, OR (after death) the escape pod
    // it's flying. Absent while the client is dead and waiting on a respawn. ShipId changes
    // across combat->pod->respawn, so the hub re-sends YouAre whenever this ship flips.
    private readonly Dictionary<int, ShipSim> _byClient = new();

    // Remembered join class/team/cargo/mounts/equipment/spares per connected client, so a respawn re-creates
    // the same ship with the same validated consumable hold, weapon-slot AND equipment overrides.
    private readonly Dictionary<
        int,
        (
            byte team,
            byte cls,
            (uint cargoId, byte count)[] cargo,
            ulong launchBaseId,
            (byte hpIndex, uint weaponId)[] mounts,
            (byte slot, ushort equipmentId)[] equipment,
            (byte kind, uint itemId, byte count)[] spares
        )
    > _clientInfo = new();

    // Chaff/mine dispenser WeaponDefs keyed by the cargo id they consume (D8 — dispensers are not
    // hardpoint-mounted; a spawn's cargo id names which dispenser its ammo feeds). Cargo item mass
    // by id, for the spawn-time payload validation. Built once from Content in the ctor.
    private readonly Dictionary<uint, WeaponDef> _dispenserByCargo = new();
    private readonly Dictionary<uint, float> _cargoMass = new();
    private readonly Dictionary<uint, byte> _chargesPerPack = new(); // dispenser ammo = packs × this
    private readonly Dictionary<uint, float> _fuelPerCharge = new(); // fuel cargo: tank refill per charge
    private readonly Dictionary<uint, uint> _cargoReloadTicks = new(); // ticks a charge takes to load out of the hold

    // Ammo cargo — the fuel pod's twin — is indexed beside the equipment lookups
    // (Simulation.Equipment.cs: _ammoCargoIds, _ammoPackItem).

    // Clients with no live ship and a scheduled respawn tick (set when a player pod resolves).
    private readonly Dictionary<int, uint> _clientRespawn = new();

    // Deferred structural mutations within a Step (you can't add/remove ships mid-pass while
    // iterating _order): collected during the collision/death/dock pass, applied after it.
    private readonly List<ShipSim> _toRemove = new();
    private readonly List<ShipSim> _toAdd = new();

    // Shots whose analytic outcome lands on a future tick (ring keyed by tick % size) —
    // the in-memory equivalent of the module's ShotResolution table.
    private readonly List<PendingShot>[] _shotRing;

    // Reused across CellsAlongRay calls (hot path per bolt) to avoid per-call allocation.
    private readonly HashSet<(int, int, int)> _rayCells = new();

    // Per-tick ship spatial grid for shot broad-phase (module ShipGridForSector).
    private readonly Dictionary<uint, Dictionary<(int, int, int), List<ShipSim>>> _shipGrid = new();

    // ShipGone reason codes (mirrored on the client in ShipRenderer). Default 0 = a real death.
    // 2 is the hub's fog lost-contact fade (ClientHub, per team). GoneMatchEnd is the match teardown
    // (DespawnMatchEntities): a silent removal the client treats as neither a dock nor a death. GoneSideOut is a
    // death without a pod: the ship's side is out of the match (SweepSidesOut).
    public const byte GoneDestroyed = 0;
    public const byte GoneClean = 1;
    public const byte GoneMatchEnd = 3;
    public const byte GoneSideOut = 4;

    // Match lifecycle. The server is now the lobby host: it starts in Lobby, the matchmaker
    // (ShouldStartMatch hook, polled each step) flips it to Active, a destroyed base flips it
    // to Ended, and a few seconds later it returns to Lobby for the next match. Phase values
    // match the snapshot wire byte (0 Lobby, 1 Active, 2 Ended).
    public const byte PhaseLobby = 0;
    public const byte PhaseActive = 1;
    public const byte PhaseEnded = 2;
    public const byte NoWinner = 255;
    public byte Phase { get; private set; } = PhaseLobby;
    public byte Winner { get; private set; } = NoWinner;

    // AI drones spawn only while this is true. Default OFF; SIM_PIGS=1|true flips the
    // server default to ON. Toggled live by the /pigs chat command (set on a network
    // thread, read on the sim thread) — volatile for cross-thread visibility.
    public volatile bool PigsEnabled;

    // Regenerating shields are active when true (the default). Turned off, ships spawn with no shield
    // and every hit lands on the hull — used by the damage-mechanic tests (missile/mine/collision) to
    // isolate raw damage from shield absorption. The shield mechanic itself is covered by ShieldTest.
    public bool ShieldsEnabled = true;

    // How long the Ended result lingers before the server returns to the lobby for the next match
    // (world.yaml `ended-to-lobby-seconds`, stock 6s).
    private readonly uint EndedToLobbyTicks;
    private uint _returnToLobbyAtTick;

    // Raised at the Ended latch (ApplyBaseDamage, mid-pass — too late in the step to mutate _order
    // safely) and consumed at the top of the NEXT Step, which takes the finished match out of the
    // world with DespawnMatchEntities. The Ended hold then shows only the board, never a live world.
    private bool _endTeardownPending;

    // Lobby integration hooks (set by Program/ClientHub; null in unit tests). ShouldStartMatch
    // is polled every step while in Lobby — it consults the live lobby roster + the matchmaker
    // on the calling (sim) thread, reading thread-safe lobby state, so all sim mutation stays
    // on the sim thread. OnReturnToLobby lets the hub clear ready flags for the next match.
    public Func<bool>? ShouldStartMatch;
    public Action? OnReturnToLobby;

    // Map switch: BuildMatchWorld yields a fresh World for the lobby-selected map (null = keep the
    // current arena); StartMatch swaps it in so the arena the players play is built from the picked
    // map, not the boot default. OnMatchStart lets the hub re-Welcome every client onto the new world
    // and drop its world-derived caches. Both fire on the sim thread inside StartMatch.
    public Func<World?>? BuildMatchWorld;
    public Action? OnMatchStart;

    // Fires from ClearMatchResult (sim thread) so the hub drops its name/team memo and rebuilds the
    // cached board it hands every joiner, in step with the sim's wiped ledger.
    public Action? OnMatchResultCleared;

    // True only on the single step the match ends — Program.cs reads it to fire the
    // one-shot result writeback (IMatchResultSink).
    public bool JustEnded { get; private set; }

    // Match identity for reporting (plan §1.3): minted at StartMatch, frozen through Ended/Lobby.
    public Guid MatchId { get; private set; }
    public DateTimeOffset MatchStartedAt { get; private set; }

    // Set by the host (Program.cs) from the lobby's selected map when BuildMatchWorld runs.
    public string MatchMapName { get; set; } = "";

    // One-step flags mirroring JustEnded: Lobby→Active this step; Active→Lobby WITHOUT a winner
    // this step (reset / empty-server recycle — reported as a non-counting "reset" ending).
    public bool JustStarted { get; private set; }
    public bool JustReset { get; private set; }

    // Latches once a match has been touched (base damaged / ended); cleared when a match
    // (re)starts or returns to the lobby. IsIdle reads it so the empty-server reset knows
    // whether the sim still has a live/finished match to tear down.
    private bool _matchDirty;

    // True when the sim is already a clean idle lobby — no match running, no ships left, and no
    // finished match's result still on the board (HasMatchResult). The sim loop resets an emptied-out
    // server to this state after a grace window, then the server sits idle here (matchmaker won't
    // start a match until players rejoin and ready up). Reading it keeps that reset idempotent: it
    // fires once per empty spell, not every tick — and still fires after a clean win, so the result
    // the lobby kept up for its players is wiped before a newcomer can be shown it (issue #110).
    public bool IsIdle => Phase == PhaseLobby && _order.Count == 0 && !_matchDirty && !HasMatchResult;

    public uint Tick => _tick;
    public int ShipCount => _order.Count;
    public IReadOnlyList<ShipSim> Ships => _order;

    // The hub gates spawn requests (MsgSpawn) on this — ships only spawn during a live match.
    public bool IsActive => Phase == PhaseActive;

    // rngSeed pins the server-only _rng stream (PIG patrol waypoints, launch-exit pick, warp-exit
    // jitter, pod eject impulse) so a headless run repeats exactly. Production passes nothing and
    // stays time-seeded, as it always was; the SIM_RNG_SEED env knob is the same escape hatch for
    // the shipped binary (mirrors SIM_SEED, which pins the WORLD generator instead).
    public Simulation(World world, ContentSet content, ILogger? log = null, int? rngSeed = null)
    {
        _log = log ?? NullLogger.Instance;
        World = world;
        Content = content;
        Alerts = new AlertWatch(this);
        Wallets = new Wallets(this);
        MoneyRequests = new MoneyRequests(this);
        _rng = ResolveRng(rngSeed);

        static Random ResolveRng(int? seed)
        {
            if (seed is { } s)
                return new Random(s);
            return int.TryParse(Environment.GetEnvironmentVariable("SIM_RNG_SEED"), out var env)
                ? new Random(env)
                : new Random(); // production: time-seeded, one fresh stream per Simulation
        }

        // Resolve the authored server-side tuning blocks (world.yaml) once. Stock values
        // come from the shared classes' initializers when a block/knob is unauthored.
        _mech = content.World.Mechanics;
        _combat = content.World.Combat;
        int rockDefense = content.Catalog.DefenseTypes.FindIndex(t => t.Id == _combat.RockDefenseType);
        _rockDefense = rockDefense < 0 ? WeaponRules.PlainDefense : (byte)rockDefense;
        _scoring = content.World.Scoring;
        _stations = content.World.Stations;
        ConquestPercent = _stations.ConquestPercent;
        // Salvage: hold the tuning block by REFERENCE (a console suite mutates content.World.Salvage
        // before constructing the sim), and precompute the per-tick forms the item loop needs —
        // lifetime in ticks and the per-TICK velocity retention (the knob authors per-SECOND decay).
        _salvageCfg = content.World.Salvage;
        _salvageLifetimeTicks = (uint)MathF.Round(_salvageCfg.LifetimeSeconds * TickHz);
        _salvageDragPerTick = MathF.Pow(_salvageCfg.DragPerSecond, FlightModel.Dt);
        PaycheckTicks = System.Math.Max(1u, (uint)MathF.Round(content.Start.PaySeconds * TickHz));
        DockRadiusFrac = _mech.DockRadiusFrac;
        LaunchSpeed = _mech.LaunchSpeed;
        RescueRadius = World.ShipRadius * _mech.RescueRadiusMult;
        PodEjectSpeed = _mech.PodEjectSpeed;
        PodEjectSpin = _mech.PodEjectSpin;
        GraceTicks = (uint)MathF.Round(_mech.ReconnectGraceSeconds * TickHz);
        EndedToLobbyTicks = (uint)MathF.Round(_mech.EndedToLobbySeconds * TickHz);
        InitPigTuning(content.World.Ai);

        // Resolve the per-match def lookups ONCE from the loaded content (defaults, or YAML-overlaid).
        WeaponDefs = content.Weapons.ToDictionary(w => w.WeaponId);
        ShipDefs = content.Ships.ToDictionary(d => d.ClassId);
        ClassMuzzles = BuildMuzzles(content.Ships);
        ClassTurretGuns = BuildTurretGuns(content.Ships, ClassMuzzles.Length);
        ClassTurretStations = BuildTurretStations(content.Ships, ClassMuzzles.Length); // Simulation.Crew.cs
        _equipDefs = BuildEquipmentTable(content.Equipment); // Simulation.Equipment.cs

        // BaseTypeId -> StationClassId byte, from the station catalog (which streams EVERY authored
        // station, tech-gated or not, so the map is complete on both peers). Unknown types (raw
        // test-world bases) stay 255 = a restricted hull never launches from / docks at them.
        System.Array.Fill(_stationClassByBaseType, DockRules.UnknownStationClass);
        foreach (var sc in content.StationCatalog)
            if (sc.BaseTypeId >= 0 && sc.BaseTypeId <= byte.MaxValue)
                _stationClassByBaseType[(byte)sc.BaseTypeId] = sc.StationClass;
        foreach (var bd in content.Bases)
            _ripcordMultByBaseType[bd.BaseTypeId] = bd.RipcordMult;

        // Dispenser (chaff/mine/probe) WeaponDefs indexed by the cargo item they consume, + cargo
        // masses for the spawn-time payload check. Dispensers aren't mounted on hardpoints (D8).
        foreach (var w in content.Weapons)
            if ((w.Kind == WeaponKind.Chaff || w.Kind == WeaponKind.Mine || w.Kind == WeaponKind.Probe) && w.CargoId != 0)
                _dispenserByCargo[w.CargoId] = w;
        foreach (var c in content.CargoItems)
        {
            _cargoMass[c.CargoId] = c.Mass;
            _chargesPerPack[c.CargoId] = System.Math.Max((byte)1, c.ChargesPerPack);
            _cargoReloadTicks[c.CargoId] = c.ReloadTicks;
            if (c.FuelPerCharge > 0f)
                _fuelPerCharge[c.CargoId] = c.FuelPerCharge; // fuel cargo — no dispenser WeaponDef
            if (c.AmmoPerCharge > 0)
            {
                _ammoCargoIds.Add(c.CargoId); // ammo cargo — no dispenser WeaponDef either
                _ammoPackItem ??= c; // THE ammo-pack line the resource rule loads from (ContentValidator: only one)
            }
        }

        // Salvage's reverse indexes (dispenser KIND -> tier-neutral cargo id, the fuel cargo id,
        // cargo display names). Must run AFTER the two loops above, which it reads.
        _fuelCargoId = InitSalvageIndexes(content);

        // PIG lead prediction off the scout gun (all server weapons share these today).
        _pigGun = WeaponDefs[GameContent.ScoutWeaponId];

        PigsEnabled = (System.Environment.GetEnvironmentVariable("SIM_PIGS") ?? "") is "1" or "true";
        _shotRing = new List<PendingShot>[ShotRingSize];
        for (int i = 0; i < ShotRingSize; i++)
            _shotRing[i] = new List<PendingShot>();

        InitVision(); // fog-of-war switch + per-team vision state (Simulation.Vision.cs)
    }

    // ---- Thread-safe intake (called from socket tasks) -------------------

    // Join with an explicit consumable hold (chaff/mine counts from MsgSpawn). Empty cargo ⇒ the
    // hull's authored DefaultCargo is seeded at spawn. launchBaseId picks the friendly base to
    // launch from (v36 hangar sidebar); TryResolveLaunchSite validates it at spawn time — 0 or an
    // unrestricted hull's stale/dead pick falls back to the first launch-capable team base, while
    // a pick that can't serve the hull (launch-station-classes / exitless model) DROPS the join
    // pre-charge (2026-07-21). `mounts` = the hangar's weapon-slot overrides ((hardpoint Index,
    // weaponId) pairs; weaponId HardpointDef.NoWeapon = deliberately empty); empty ⇒ the authored
    // class loadout. `equipment` = the hangar's equipment-slot overrides ((EquipmentDef.Slot*, part
    // id) pairs, overridden slots only; EquipmentDef.NoEquipment = launch with the slot empty); empty
    // ⇒ the hull's DefaultEquipment (tier-migrated). `spares` go into the hold as they are (TryResolveSpares).
    public void EnqueueJoin(
        int clientId,
        byte team,
        byte cls,
        (uint cargoId, byte count)[] cargo,
        ulong launchBaseId = 0,
        (byte hpIndex, uint weaponId)[]? mounts = null,
        (byte slot, ushort equipmentId)[]? equipment = null,
        (byte kind, uint itemId, byte count)[]? spares = null
    )
    {
        lock (_qLock)
            _joinQueue.Enqueue(
                (
                    clientId,
                    team,
                    cls,
                    cargo ?? System.Array.Empty<(uint, byte)>(),
                    launchBaseId,
                    mounts ?? System.Array.Empty<(byte, uint)>(),
                    equipment ?? System.Array.Empty<(byte, ushort)>(),
                    spares ?? System.Array.Empty<(byte, uint, byte)>()
                )
            );
    }

    // Compat overload (no cargo): the hull's DefaultCargo is used. Kept for tests / callers that
    // don't carry a hold.
    public void EnqueueJoin(int clientId, byte team, byte cls) =>
        EnqueueJoin(clientId, team, cls, System.Array.Empty<(uint, byte)>());

    public void EnqueueLeave(int clientId)
    {
        lock (_qLock)
            _leaveQueue.Enqueue(clientId);
    }

    // Unexpected drop of a flying client: park its ship for the grace window instead of removing
    // it, so the player can reconnect and reclaim it. Token is the connection's reconnect token.
    public void EnqueueDetach(int clientId, string token)
    {
        lock (_qLock)
            _detachQueue.Enqueue((clientId, token));
    }

    // A reconnecting client re-presented a token: hand it back the ship still held under that
    // token, rebinding it to this new connection's id.
    public void EnqueueReclaim(int newClientId, string token)
    {
        lock (_qLock)
            _reclaimQueue.Enqueue((newClientId, token));
    }

    public void EnqueueInput(int clientId, uint tick, ShipInputState input)
    {
        lock (_qLock)
            _inputQueue.Enqueue((clientId, tick, input));
    }

    // Player autopilot engage (mode=1) / disengage (mode=0) request. Mirrors EnqueueInput: the socket
    // thread queues it, the sim thread applies it in DrainQueues (owner-validated there). kind selects
    // the target flavour (0 ship, 1 base, 2 rock, 3 waypoint); id/sector/pos carry the target.
    public void EnqueueSetAutopilot(int clientId, byte mode, byte kind, ulong id, uint sector, Vec3 pos)
    {
        lock (_qLock)
            _autopilotQueue.Enqueue((clientId, mode, kind, id, sector, pos));
    }

    public ulong ShipIdOf(int clientId)
    {
        lock (_qLock)
            return _byClient.TryGetValue(clientId, out var s) ? s.ShipId : 0;
    }

    // ---- One fixed-dt authoritative step ---------------------------------

    public void Step()
    {
        uint tick = ++_tick;
        float dt = FlightModel.Dt;
        // Accumulate the prior step's completed deaths for the fog witnessed-death rule BEFORE the
        // drain list is cleared (consumed + reset at the next vision apply, Simulation.Vision.cs).
        if (FogEnabled)
            foreach (var d in Events.Deaths)
                _visionDeaths.Add(d.id);
        Events.Clear();
        JustEnded = false;
        JustStarted = false;
        JustReset = false;
        // Live rock shrink deltas accumulate on World across a step; clear alongside the other
        // change flags so a later wire stream drains only this step's changed rocks (nothing yet).
        World.RocksChangedThisStep.Clear();
        World.RocksRemovedThisStep.Clear(); // rock despawns (constructor completions, broken rocks) drained by the hub
        World.RocksBrokenThisStep.Clear();

        DrainQueues(tick);
        ExpireHeldOrphans(tick);

        // Lobby host: poll the matchmaker while waiting in the lobby, and return to the lobby
        // a few seconds after a match ends so the next one can be readied up. The step right after
        // the Ended latch takes the finished match out of the world (before Pass A, so removing
        // ships here is safe); the hold that follows is board-only.
        if (Phase == PhaseLobby)
        {
            if (ShouldStartMatch?.Invoke() == true)
                StartMatch();
        }
        else if (Phase == PhaseEnded)
        {
            if (_endTeardownPending)
            {
                _endTeardownPending = false;
                DespawnMatchEntities();
            }
            if (tick >= _returnToLobbyAtTick)
                ReturnToLobby();
        }

        if (Phase == PhaseActive)
        {
            // Ships spawn only into a live match. The hub already refuses a MsgSpawn outside Active;
            // this also stops a join or respawn queued just before the latch landing in the Ended hold.
            SweepSidesOut();
            ProcessRespawns(tick);
            StressStep(tick); // performance runs only (Simulation.Stress.cs)
            AiCommanderStep(tick); // runs a side with no pilots while PIGs are on (Simulation.AiCommander.cs)
            PigBrainStep(tick); // 5 Hz AI decisions + squad lifecycle (Simulation.Pig.cs)
            if (tick % OreRegrowthEvery == 0)
                World.RegrowOre(OreRegrowthEvery * FlightModel.Dt);
            MinerBrainStep(tick); // 5 Hz miner lifecycle + rock/base targeting (Simulation.Mining.cs)
            ConstructorBrainStep(tick); // 5 Hz constructor build lifecycle (Simulation.Constructors.cs)
            PayDayStep(tick); // every side's income, split among its pilots (Wallets)
            StationStep(tick, FlightModel.Dt); // stations mend and recharge (Simulation.Stations.cs)
            ResearchStep(tick); // Stage-4: per-base research progress + on-deck promotion (Simulation.Research.cs)
            // Fog of war: 2 Hz per-team vision (apply previous kick + kick next, Simulation.Vision.cs).
            // Off the sim tick's critical path — only ever delays the NEXT vision result, never a tick.
            if (FogEnabled && tick % VisionEvery == 0)
                VisionStep(tick); // commits deferred rock removals at its worker join
            else if (!FogEnabled)
                CommitPendingRockRemovals(); // no vision worker → safe to mutate the rock grid now
            if (tick % VisionEvery == 0)
                Alerts.Step(tick);
            ResignStep(tick);
        }
        RebuildShipGrid(); // before the shots: an exploding one looks for ships around it
        ResolveDueShots(tick);

        // Being-locked warning is recomputed from scratch each tick: clear every ship's threat
        // state, then Pass A's UpdateLock raises it on whatever ships are currently being locked.
        foreach (var s in _order)
            s.ThreatLockState = 0;

        // Pass A: integrate + fire + warp (mirrors module Pass A). Every ship in _order is
        // live (dead ships were removed at the end of the step that killed them); PIGs are
        // server-driven, players (incl. their pods) replay their held/exact-tick input.
        //
        // Resources follow THE shared tick order (shared/ShipResources.cs), which the owner's client
        // replays identically: (a) the ammo step, (b) the PoolsAtFire snapshot the ship record
        // carries, (c) fuel pod + Integrate, (d) the fire phase — pilot barrels, then turret
        // stations — each shot gated by TrySpendShot, (e) the energy step (recharge, then the cloak).
        // Nothing else in the loop reads or writes the pools.
        foreach (var s in _order)
        {
            var input = InputFor(s, tick);
            UpdateGunsOff(s);
            StepArming(s, tick);
            var stats = s.Stats; // per-ship: the hull + its EQUIPPED afterburner (ApplyEquipment)
            var rs = ResourceStatsFor(s);
            // (a) Ammo step: land a finished pack load, then commit the next one if the magazine can't
            // afford the cheapest ammo gun — input-independent, so the owner's client predicts it
            // even while a gunner is the one draining the magazine. (b) Snapshot what the fire phase
            // starts with: the ship record's Pools for this LastInputTick.
            ShipResources.AmmoStep(ref s.Pools, ref s.AmmoLoadEndTick, tick, in rs, AmmoEnabled);
            s.PoolsAtFire = s.Pools;
            // Fuel-pod auto-load, resolved BETWEEN InputFor and Integrate: Integrate's afterburner
            // gate reads PRE-tick fuel (the tick that empties the tank still burns), so the tank is
            // topped up here rather than inside the flight model — FlightModel.Integrate stays
            // untouched (PIG determinism). The client mirrors this rule in PredictionController.
            // A pod does NOT arrive instantly: it takes FuelPodReloadTicks to come out of the hold,
            // and the tank stays at 0 for the whole load, so the afterburner really does die while
            // the charge is loading. An authored load time of 0 completes in this same tick —
            // byte-identical to the pre-reload "no gap, no AbPower decay" behavior.
            if (!s.IsPod && stats.MaxFuel > 0f && stats.AbThrust != 0f)
            {
                if (
                    s.FuelLoadEndTick == 0
                    && s.FuelPodAmmo > 0
                    && input.Boost
                    && s.State.Fuel <= 0f
                    && s.FuelPodFuelPerCharge > 0f
                )
                {
                    s.FuelPodAmmo--; // committed to the loader the moment the tank runs dry
                    s.FuelLoadEndTick = tick + s.FuelPodReloadTicks;
                }
                if (s.FuelLoadEndTick != 0 && tick >= s.FuelLoadEndTick)
                {
                    s.State.Fuel = MathF.Min(stats.MaxFuel, s.State.Fuel + s.FuelPodFuelPerCharge);
                    s.FuelLoadEndTick = 0;
                }
            }
            s.State = FlightModel.Integrate(s.State, input, stats);
            s.LastInputTick = tick;
            // Pods are unarmed — only an armed combat ship fires / locks / dispenses.
            if (!s.IsPod)
            {
                var loaded = (s.MissileAmmo, s.ChaffAmmo, s.MineAmmo, s.ProbeAmmo);
                UpdateLock(s, input, tick); // missile lock timer (no-op on hulls with no rack)
                if (input.Firing)
                    TryFire(s, tick);
                // Crew-served turrets fire off their GUNNERS' held input, not the captain's — so
                // this runs unconditionally beside the pilot's own trigger (Simulation.Firing.cs).
                // After the pilot's barrels: the stations draw on whatever the pilot left.
                TryFireTurrets(s, tick);
                if (input.Firing2)
                    TryFireMissile(s, tick);
                if (input.DropChaff)
                    TryDropChaff(s, tick); // dispenser cadence-gated (Simulation.Chaff.cs)
                if (input.DropMine)
                    TryDeployMine(s, tick); // dispenser cadence-gated (Simulation.Mines.cs)
                if (input.DropProbe)
                    TryDeployProbe(s, tick); // dispenser cadence-gated (Simulation.Probes.cs)
                ReloadEmptied(s, loaded, tick); // out of the hold (Simulation.Inventory.cs)
                WriteOffSpent(s); // before StepSalvage, or a round picked up would pass for the one just fired
            }
            // (e) Energy step LAST: the pools leaving this tick are the pools entering the next. The
            // cloak reads the held input LEVEL (a toggle latch the client sends every tick).
            ShipResources.EnergyStep(ref s.Pools, in rs, input.Cloak, EnergyEnabled);
            // What this tick fired or dropped makes the ship lighter from the next one. The record sends
            // this value, so the owner's prediction integrates that tick with the same mass.
            s.State.Mass = FlightMass(s);
            if (TryWarp(s))
                CancelRipcord(s, "Ripcord cancelled: you went through a gate.");
            else
                TryRipcordJump(s, tick);
        }

        // Chaff drifts (drag + expiry) before missiles resolve their aim, so a puff ejected this
        // tick is a candidate decoy this tick. StepMines runs after missiles (mines are static).
        StepChaff(tick); // Simulation.Chaff.cs

        // Guided missiles: steer + sweep + damage, between Pass A (which may have launched some this
        // tick) and Pass C. A missile launched this tick coasts its first partial segment next tick.
        StepMissiles(tick, dt);
        StepGateBlasts(tick); // Simulation.Missiles.cs

        // Mines: expire/deplete fields + proximity-trigger armed mines against the ship grid.
        StepMines(tick); // Simulation.Mines.cs

        // Recon probes: expire past their lifespan (passive — no per-tick effect otherwise).
        StepProbes(tick); // Simulation.Probes.cs

        // Wreck salvage: expire, drift + bounce off rocks/bases/build shells, and resolve ship
        // contact (pickup or ricochet). Before Pass C, so a collected item is gone by the time the
        // ship-vs-ship pass runs; items dropped later THIS tick (ResolveDeath) first move next tick.
        StepSalvage(tick); // Simulation.Salvage.cs

        StepCarriers(tick); // open bays and the ships landing in them (Simulation.Carriers.cs)

        // Pass C: ship-vs-ship collisions between ALL ships regardless of team (mass-weighted
        // impulse, module-identical), O(n²) over live ships — 200 ships = 20k pairs, trivial natively.
        for (int i = 0; i < _order.Count; i++)
        {
            var a = _order[i];
            for (int j = i + 1; j < _order.Count; j++)
            {
                var b = _order[j];
                if (a.SectorId != b.SectorId)
                    continue;
                CollideShips(a, b);
            }
        }

        // Boundary erosion, asteroid/base bounces, docking, death resolution. Structural
        // changes (pod ejection, despawn, dock) are deferred via _toRemove/_toAdd so we
        // don't mutate _order while iterating it.
        foreach (var s in _order)
            ResolveBoundaryCollisionsAndDocking(s, tick, dt);
        ApplyStructural();

        // Miner beam disruption: runs after Pass C and the structural loop so every bounce seam
        // has stamped LastCollisionTick, and after ApplyStructural so killed miners' slots are gone.
        DisruptCollidedMiners(tick);

        // Rescue pass: a pod in DIRECT hull contact with a friendly non-pod ship (same
        // sector) is rescued — same resolution as docking. Runs over the post-death set.
        foreach (var pod in _order)
        {
            if (!pod.IsPod)
                continue;
            foreach (var friend in _order)
            {
                if (friend.IsPod || friend.Team != pod.Team || friend.SectorId != pod.SectorId)
                    continue;
                if ((pod.State.Pos - friend.State.Pos).LengthSquared() <= RescueRadius * RescueRadius)
                {
                    DockShip(pod, tick);
                    break;
                }
            }
        }
        // The same for a pod that reaches one of its team's rescue probes.
        foreach (var probe in _probes)
        {
            if (!WeaponDefs[probe.WeaponId].RescuesPods)
                continue;
            float reach = RescueRadius + WeaponDefs[probe.WeaponId].HitRadius;
            foreach (var pod in _order)
                if (
                    pod.IsPod
                    && pod.Alive
                    && pod.Team == probe.Team
                    && pod.SectorId == probe.SectorId
                    && (pod.State.Pos - probe.Pos).LengthSquared() <= reach * reach
                )
                    DockShip(pod, tick);
        }
        ApplyStructural();

        // Shield recharge sweep (end-of-tick so every damage phase this tick has already stamped
        // ShieldDamageTick). A shielded ship refills at its equipped part's rate (× the team's
        // ShieldRegenerationShip) once the part's quiet delay since the last shield hit has elapsed
        // (a part that authors none regenerates continuously, even on the tick of a hit). The
        // maximum is read live: a pool a smaller MaxShieldShip no longer covers clamps DOWN here.
        foreach (var s in _order)
        {
            if (!ShieldsEnabled || !s.Alive || s.BayOpen)
                continue;
            float cap = ShieldCapacityFor(s);
            if (s.Shield > cap)
            {
                s.Shield = cap;
                continue;
            }
            if (cap <= 0f || s.Shield >= cap)
                continue;
            if (tick - s.ShieldDamageTick < ShieldDelayTicksFor(s))
                continue;
            if (!IsArmed(s, MountKind.Equipment, EquipmentDef.SlotShield, tick))
                continue;
            s.Shield = MathF.Min(cap, s.Shield + ShieldRechargeFor(s) * dt);
        }

        // Crew turrets: collect the ships whose aim moved / whose stations fired this step into the
        // hub's read-side list (StepEvents.TurretUpdates -> the per-client MsgTurrets frames). Last
        // thing in the step, so a turret that fired in Pass A and a seat vacated by the structural
        // pass both land in the same tick's frame. A ship that left the world this step is no longer
        // in _order, so its flag simply dies with it (the client drops its turrets with the hull).
        foreach (var s in _order)
            if (s.TurretDirty)
            {
                s.TurretDirty = false;
                Events.TurretUpdates.Add(s);
            }
    }

    private const float PodWarningSeconds = 60f;

    // An escape pod nobody has picked up in time is lost with its pilot, who hears of it a minute ahead.
    private void StepLifeSupport(ShipSim pod, uint tick)
    {
        if (tick >= pod.PodEndTick)
        {
            pod.Health = 0f; // the death pass does the rest
            Notify("Your escape pod's life support ran out.");
        }
        else if (pod.PodEndTick - tick == SecondsToTicks(PodWarningSeconds))
            Notify($"Your escape pod has {PodWarningSeconds:0} seconds of life support left.");

        void Notify(string text)
        {
            if (pod.OwnerClientId >= 0)
                Events.PilotNotices.Add((pod.OwnerClientId, text));
        }
    }

    // Per-ship boundary erosion, asteroid/base-sphere/deployable collisions, and enemy-bounce /
    // own-base dock-face-or-solid-shell resolution — the Pass-C-adjacent structural pass in Step().
    // Structural changes (pod ejection, despawn, dock) are deferred via _toRemove/_toAdd so the
    // caller's foreach over _order is safe; ApplyStructural() runs once after the whole pass.
    private void ResolveBoundaryCollisionsAndDocking(ShipSim s, uint tick, float dt)
    {
        float over = s.State.Pos.Length() - World.SectorRadius(s.SectorId);
        if (over > 0f)
            ApplyDamage(
                s,
                MathF.Min(_combat.BoundaryBaseDps + over * _combat.BoundaryRampDps, _combat.BoundaryMaxDps) * dt,
                tick
            );

        if (s.PodEndTick != 0)
            StepLifeSupport(s, tick);

        ResolveAsteroidCollisions(s);
        ResolveBuildSphereCollisions(s); // solid, growing base-construction shells
        ResolveDeployableCollisions(s, tick); // solid deployables (recon probes today)

        // Bases in this ship's sector: solid (bounce), but for the doors of one that lets the ship in
        // (DoorsOpenTo) — your OWN base, or an enemy one you can capture. Fly into its core and the
        // ship/pod resolves (player ship/pod -> scheduled respawn; PIG pod -> slot freed). Docking ends
        // this ship's tick.
        bool docked = false;
        for (int i = 0; i < World.Bases.Count; i++)
        {
            var b = World.Bases[i];
            if (b.SectorId != s.SectorId)
                continue;
            if (!DoorsOpenTo(s, i))
            {
                ResolveBaseCollision(s, b); // fully solid hull
                continue;
            }
            if (ResolveOpenBaseDock(s, i, tick))
            {
                docked = true;
                break;
            }
        }
        if (docked)
            return;

        if (s.Health <= 0f)
            ResolveDeath(s, tick);
    }

    // Open-base branch of ResolveBoundaryCollisionsAndDocking: with a loaded hull you dock ONLY by
    // flying your ship AT a rectangular docking door (a bounded face authored as a group of 5
    // HP_DockingEntrance markers) with velocity closing inside the shared angle-of-attack cone
    // (Collide.IntersectsDockFace vel overload) — the rest of the base, door apertures included,
    // is a solid hull that bounces you. Without a model, fall back to the legacy core-sphere dock
    // so docking can't break. Returns true when the ship docked (or a miner offloaded) this tick.
    private bool ResolveOpenBaseDock(ShipSim s, int baseIndex, uint tick)
    {
        var b = World.Bases[baseIndex];
        ushort mask = DockMaskOf(s);
        Vec3 d = s.State.Pos - b.Pos;
        if (World.BaseHullOf(b.BaseTypeId) is not null)
        {
            if (
                Collide.IntersectsDockFace(
                    d,
                    s.State.Vel,
                    World.BaseDockFacesOf(b.BaseTypeId),
                    World.DockFaceDepth,
                    World.ShipRadius,
                    // Restricted hull at an allowed base: only the LARGEST door admits it — the
                    // side doors act as solid shell (small-ship-only).
                    DockRules.AllowedFace(mask, World.BaseLargestDockFaceOf(b.BaseTypeId))
                )
            )
            {
                EnterBase(); // intersected a rectangular docking door
                return true;
            }
            // Solid shell everywhere else: the DEEPEST contact across the authored compound
            // sub-hulls, resolved through the shared Collide.SphereVsBody kernel so the client
            // predicts the identical bounce (same contact-selection rule — deepest wins). A
            // partless base collapses to the single merged hull, matching the old behaviour.
            if (Collide.SphereVsBody(s.State.Pos, World.ShipRadius, BaseBody(b), out Vec3 bn, out float bpen))
                BounceShip(s, bn, bpen);
            return false;
        }
        else
        {
            float dockR = World.BaseRadiusOf(b.BaseTypeId) * DockRadiusFrac;
            if (d.LengthSquared() <= dockR * dockR)
            {
                EnterBase();
                return true;
            }
            return false;
        }

        // Miners never enter DockShip (it refunds PaidCost + rebinds the client) — they offload instead.
        void EnterBase()
        {
            if (b.Team != s.Team)
                CaptureBase(baseIndex, s, tick); // then it docks, like any ship at its own base
            if (s.IsMiner)
                OffloadMiner(s, b, tick);
            else if (s.Kind == ShipKind.Carrier)
                DockCarrierDrone(s, b, tick);
            else
                DockShip(s, tick);
        }
    }

    private void DrainQueues(uint tick)
    {
        lock (_qLock)
        {
            // Crew intake FIRST: a seat claim must resolve against the roster as it stood before
            // this tick's joins/leaves, and the join drain below relies on the seats being current.
            DrainCrewQueues(tick); // Simulation.Crew.cs
            DrainPay();
            while (_joinQueue.Count > 0)
            {
                var (cid, team, cls, cargo, launchBase, mounts, equipment, spares) = _joinQueue.Dequeue();
                // A gunner who asks for their own hull gives up their seat — a spawn is never
                // rejected for it (the crew decision: MsgSpawn always wins over a claimed station).
                VacateSeat(cid, null);
                // Remember the slot (team/cls/hold/launch base/mount + equipment overrides) and spawn
                // this very step (ProcessRespawns, tick now).
                _clientInfo[cid] = (team, cls, cargo, launchBase, mounts, equipment, spares);
                _clientRespawn[cid] = tick;
            }
            while (_leaveQueue.Count > 0)
            {
                int cid = _leaveQueue.Dequeue();
                LeaveSide(cid);
                VacateSeat(cid, null); // a station they manned as a GUNNER is always freed
                _byClient.Remove(cid, out var ship);
                // A launched crewed hull outlives its captain: the lowest-slot gunner is promoted
                // and flies it on, the rest stay seated (Simulation.Crew.cs). Only when nobody is
                // aboard does the ship leave the world and the crew they captained dissolve.
                if (ship is null || !TryPromoteGunner(ship, cid))
                {
                    DissolveCrewCaptainedBy(cid);
                    if (ship is not null)
                        RemoveShipNow(ship);
                }
                _clientInfo.Remove(cid);
                _clientRespawn.Remove(cid);
            }
            // Detach: keep the dropped client's ship in _byClient/_ships/_order (still simulated
            // and vulnerable) but zero its input so it coasts — no thrust, no fire — and record
            // the held orphan with its expiry. _clientInfo/_clientRespawn are deliberately kept so
            // a death->pod->respawn during the window still resolves and stays reclaimable.
            while (_detachQueue.Count > 0)
            {
                var (cid, token) = _detachQueue.Dequeue();
                if (_byClient.TryGetValue(cid, out var ship))
                {
                    ship.HeldInput = default;
                    Array.Clear(ship.InputRingTick, 0, ship.InputRingTick.Length);
                    _heldOrphans[token] = (cid, tick + GraceTicks);
                }
                else
                {
                    // The ship the hub saw at disconnect is gone by the time this drains (it DOCKED
                    // in the gap): nothing to hold, no orphan to expire, and no leave will ever be
                    // queued for this id. Take the leave path here, or the crew they captained stays
                    // on the roster — joinable, its gunners stranded — until the match ends.
                    LeaveSide(cid);
                    VacateSeat(cid, null);
                    DissolveCrewCaptainedBy(cid);
                    _clientInfo.Remove(cid);
                    _clientRespawn.Remove(cid);
                }
            }
            DrainMoneyRequests();
            // Reclaim: a returning client re-presented a held token — rebind that ship (or its
            // current pod) from the old client id to the new connection. ShipIdOf(newCid) then
            // returns it and AfterStep re-issues MsgYouAre next tick, so the client resumes.
            while (_reclaimQueue.Count > 0)
            {
                var (newCid, token) = _reclaimQueue.Dequeue();
                if (!_heldOrphans.Remove(token, out var orphan))
                    continue;
                if (!_byClient.Remove(orphan.oldClientId, out var ship))
                {
                    // It docked or was lost meanwhile, so they come back as a new pilot without a side. What they had
                    // goes to the pool, as it does when nobody comes back.
                    _clientInfo.Remove(orphan.oldClientId);
                    _clientRespawn.Remove(orphan.oldClientId);
                    LeaveSide(orphan.oldClientId);
                }
                else
                {
                    ship.OwnerClientId = newCid;
                    _byClient[newCid] = ship;
                    if (_clientInfo.Remove(orphan.oldClientId, out var info))
                        _clientInfo[newCid] = info;
                    if (_clientRespawn.Remove(orphan.oldClientId, out var rt))
                        _clientRespawn[newCid] = rt;
                    // The crew follows the ship across the reconnect too: only the CAPTAIN's key
                    // changes (the gunner index points at the record, not at a client id), so the
                    // riders stay seated under the reclaimed captain.
                    if (_crewByCaptain.Remove(orphan.oldClientId, out var crew))
                    {
                        crew.CaptainClientId = newCid;
                        _crewByCaptain[newCid] = crew;
                        Events.CrewChanged = true;
                    }
                    // The scoreboard row (and any in-flight attribution naming the old id) follows
                    // the ship across the reconnect (Simulation.Scoring.cs).
                    MigrateStats(orphan.oldClientId, newCid);
                }
            }
            while (_inputQueue.Count > 0)
            {
                var (cid, stamp, input) = _inputQueue.Dequeue();
                if (!_byClient.TryGetValue(cid, out var ship))
                    continue;
                if (stamp == 0 || stamp <= tick)
                {
                    // Unstamped (bots) or LATE (its tick was already simulated): hold it
                    // from now on — the module's dirty/re-derive fallback semantics.
                    ship.HeldInput = input;
                }
                else
                {
                    // Future-stamped: park it in the ring; Pass A applies it exactly at
                    // its tick (and promotes it to the held input from then on).
                    ship.InputRing[stamp % InputRingSize] = input;
                    ship.InputRingTick[stamp % InputRingSize] = stamp;
                }
            }
            // Autopilot engage/disengage (player navigation). Only a client that owns a live,
            // non-pod, non-PIG ship may drive it — everything else is ignored. mode=0 clears; mode=1
            // arms + records the target. kind>3 is malformed → ignored.
            while (_autopilotQueue.Count > 0)
            {
                var (cid, mode, kind, id, sector, pos) = _autopilotQueue.Dequeue();
                if (!_byClient.TryGetValue(cid, out var ship))
                    continue;
                if (ship.IsPod || ship.IsPig || !ship.Alive)
                    continue;
                CancelRipcord(ship, "Ripcord cancelled.");
                if (mode == 0)
                {
                    ship.ApEngaged = false;
                    continue;
                }
                if (kind > 3)
                    continue;
                if (!ship.ApEngaged)
                    ship.ApAwaitNeutral = ManualOverride(ship.HeldInput);
                ship.ApEngaged = true;
                ship.ApKind = kind;
                ship.ApTargetId = id;
                ship.ApWaypointSector = sector;
                ship.ApWaypointPos = pos;
                // Fresh dock state per engagement: unchosen door, start in Transit (see DockApproach).
                ship.ApDockPhase = 0;
                ship.ApDockDoor = -1;
                ship.ApDockPhaseTick = tick;
            }
            DrainRipcordQueue(tick); // Simulation.Ripcord.cs
            DrainShieldSwitchQueue(); // Simulation.Carriers.cs
            DrainLoadoutActions(tick); // Simulation.Inventory.cs
            DrainMinerQueues(tick); // miner buys (Simulation.Mining.cs)
            DrainConstructorQueues(tick); // constructor buys (Simulation.Constructors.cs)
            DrainCommandOrders(); // commander orders for AI vessels (Simulation.Orders.cs)
            DrainResearchOps(tick); // commander research start/cancel/queue (Simulation.Research.cs)
        }
    }

    // Restore a fresh lobby on an empty server (called from the sim loop a grace period after
    // the last client leaves). Tears the match down to a clean idle Lobby so the next handoff
    // readies up afresh, and the server sits idle until then. A live match cut short this way
    // gets its "match ended" log here — the normal win path logs via the result sink instead.
    // The RESULT is left readable on purpose: the sim loop reports a cut-short match off the ledger
    // first, then wipes it with ClearMatchResult (Simulation.Scoring.cs).
    public void ResetMatch()
    {
        if (Phase == PhaseActive)
            Log.MatchEnded(_log);
        ReturnToLobby();
    }

    // Every side earns its faction's authored income each payday of an active match (gated by the caller).
    private void PayDayStep(uint tick)
    {
        if (tick % PaycheckTicks != 0)
            return;
        foreach (byte team in World.TeamStates.Keys)
            Wallets.PayDay(team, Content.Start.IncomePerPaycheck);
    }

    // Lobby -> Active. Refills bases, clears the win state and any in-flight shot so a stale
    // resolution can't bleed into the new match. Players spawn on demand (MsgSpawn) once Active.
    public void StartMatch()
    {
        if (Phase == PhaseActive)
            return;
        // Build the arena from the lobby-selected map. A fresh World brings its own sectors/bases/
        // asteroids/rock grid and full BaseHealth, so the resets below all operate on the new world.
        var nextWorld = BuildMatchWorld?.Invoke();
        if (nextWorld != null)
            World = nextWorld;
        Phase = PhaseActive;
        MatchId = Guid.NewGuid();
        MatchStartedAt = DateTimeOffset.UtcNow;
        JustStarted = true;
        Winner = NoWinner; // the ONLY reset — the last result stays readable through the lobby wait
        ResetSidesOut();
        _matchDirty = false;
        foreach (var ring in _shotRing)
            ring.Clear();
        // Fresh economy each match: reset every team to its starting credits + base unlocks. SEEDED
        // BEFORE ResetMatchBases (v41): the team attr cache resolves off the freshly cleared CompletedDevs,
        // so ResetMatchBases stamps base health with the correct Iron ×1.15 station-armor factor.
        World.SeedEconomy(Content.Start);
        // Fresh scoreboard too — StartMatch is the ONLY place the ledger clears, so a finished
        // match stays readable all the way through the lobby wait (Simulation.Scoring.cs).
        ResetMatchStats();
        Alerts.Reset();
        Wallets.Reset();
        RecomputeTeamAttributes();
        World.ResetMatchBases();
        Events.BasesChanged = true;
        // Fresh research slate too. A map swap already brought a fresh World (fresh ResearchByBase),
        // but StartMatch may REUSE the world (BuildMatchWorld null / same map in tests) — clear
        // explicitly so a previous match's in-flight research never bleeds into the new one.
        foreach (var rs in World.ResearchByBase)
        {
            rs.Active.Clear();
            rs.OnDeck = null;
        }
        Events.ResearchChanged = true;
        ResolveTeamUnlocks();
        SeedMinerSlots(Tick); // one free miner slot per team, on the fresh economy + world
        DespawnAllConstructors(); // constructors are bought, never seeded — clear any from a prior match
        ResetAiCommanders(Tick);
        ClearAllCrew(); // no hangar crew survives a match start (Simulation.Crew.cs)
        ResetVision(); // clear/reseed per-team fog vision, drain any in-flight compute (Simulation.Vision.cs)
        Events.TeamStateChanged = true;
        Log.MatchStarted(_log);
        // World may have just been swapped to a new map — let the hub re-Welcome every client onto it
        // and invalidate its world-derived caches. Runs on the sim thread; Welcome frames are queued
        // before AfterStep streams the first Active snapshot, so clients rebuild geometry in order.
        OnMatchStart?.Invoke();
    }

    // Resolve each team's buildable hulls from its owned techs/capabilities (the Stage-2 unlock hook,
    // riding the library's forward-closure). Runs at match start AND whenever research completes
    // (Simulation.Research.CompleteResearch) — teams DO gain techs mid-match now (Stage 4).
    // The spawn gate (TryReserveSpawn) and the wire snapshot both read the resulting set.
    private void ResolveTeamUnlocks()
    {
        foreach (var ts in World.TeamStates.Values)
            ts.UnlockedClasses = Allegiance
                .Factions.Resolution.BuildableResolver.GetBuildables(Content.Catalog, ts.OwnedTechs, ts.OwnedCapabilities)
                .OfType<Allegiance.Factions.Model.Hull>()
                .Where(h => h.ClassId is not null)
                .Select(h => h.ClassId!.Value)
                .ToHashSet();
    }

    // ---- Faction-level team-wide stat multipliers (v41) --------------------------------------------
    // Test kill-switch (mirrors ShieldsEnabled/MinersEnabled): default on so real matches carry the Iron
    // Coalition GAS. Suites that assert absolute pre-multiplier damage/health/mining numbers flip it off
    // before StartMatch to run through the neutral ×1.0 path (RecomputeTeamAttributes clears the World
    // cache). AttributesEnabledDefault lets a suite that builds many sims neutralize them all with one
    // top-of-file line instead of per-sim; production never touches either (stays true).
    public static bool AttributesEnabledDefault = true;
    public bool AttributesEnabled = AttributesEnabledDefault;

    private static readonly int AttrCount = System.Enum.GetValues<Allegiance.Factions.Model.GameAttribute>().Length;

    // The team's resolved multiplier for one attribute (1.0 when unseeded/disabled). ALL consumption
    // goes through this single accessor.
    private float TeamAttr(byte team, Allegiance.Factions.Model.GameAttribute a) => World.TeamAttr(team, (int)a);

    // The team's flight multipliers, for ShipStats.FromDef. The client builds the same value from the
    // streamed vector (TeamStateStore.FlightBoostOf).
    private FlightBoost FlightBoostFor(byte team) =>
        new(
            TeamAttr(team, Allegiance.Factions.Model.GameAttribute.MaxSpeed),
            TeamAttr(team, Allegiance.Factions.Model.GameAttribute.Thrust),
            TeamAttr(team, Allegiance.Factions.Model.GameAttribute.TurnRate),
            TeamAttr(team, Allegiance.Factions.Model.GameAttribute.TurnTorque)
        );

    // Rebuild every team's resolved multiplier cache = faction base-attributes × each COMPLETED
    // development (TeamState.CompletedDevs). Uses the library AttributeResolver so the multiplicative
    // combine has ONE implementation. Called at match start (nothing completed yet ⇒ the faction's own) and
    // on research completion. Almost everything reads the cache live, so a change reaches flying ships on
    // the next tick; the values that are stored instead are brought up to date by ApplyTeamAttributes.
    // Frames.TeamState streams the cache so clients resolve the same numbers.
    // NOTHING READS THESE YET: DevelopmentCost / DevelopmentTime.
    private void RecomputeTeamAttributes()
    {
        if (!AttributesEnabled)
        {
            World.ClearTeamAttributes();
            return;
        }
        var faction = Content.Catalog.Factions.Single();
        var devs = Content.Catalog.Developments; // same order as Content.Developments, which CompletedDevs indexes
        foreach (var (team, ts) in World.TeamStates)
        {
            var resolved = Allegiance.Factions.Resolution.AttributeResolver.Resolve(
                faction,
                devs.Where((_, i) => ts.CompletedDevs.Contains((ushort)i))
            );
            var arr = new float[AttrCount];
            for (int i = 0; i < arr.Length; i++)
                arr[i] = (float)resolved.Get((Allegiance.Factions.Model.GameAttribute)i);
            float shipArmor = TeamAttr(team, Allegiance.Factions.Model.GameAttribute.MaxArmorShip);
            float stationArmor = TeamAttr(team, Allegiance.Factions.Model.GameAttribute.MaxArmorStation);
            float stationShield = TeamAttr(team, Allegiance.Factions.Model.GameAttribute.MaxShieldStation);
            World.SetTeamAttributes(team, arr);
            ApplyTeamAttributes(team, shipArmor, stationArmor, stationShield);
        }
    }

    // Bring what is already in play up to a team's new multipliers: each ship's flight profile, the hull
    // of its ships and stations, and the stations' shields. They keep their FRACTION, as in Allegiance: an
    // undamaged ship stays undamaged, a half-dead one stays half dead. The `old...` values are the multipliers
    // the current ones were scaled with.
    private void ApplyTeamAttributes(byte team, float oldShipArmor, float oldStationArmor, float oldStationShield)
    {
        static float Rescale(float health, float oldMax, float newMax) =>
            oldMax > 0f ? MathF.Min(health / oldMax, 1f) * newMax : health;

        foreach (var s in _order)
        {
            if (s.Team != team)
                continue;
            var hull = HullDefFor(s);
            s.Stats = StatsFor(hull, Armed(s, s.AfterburnerPart), team);
            if (TeamAttr(team, Allegiance.Factions.Model.GameAttribute.MaxArmorShip) != oldShipArmor)
                s.Health = Rescale(s.Health, hull.MaxHull * oldShipArmor, HullFor(s));
        }

        float stationShield = TeamAttr(team, Allegiance.Factions.Model.GameAttribute.MaxShieldStation);
        if (
            TeamAttr(team, Allegiance.Factions.Model.GameAttribute.MaxArmorStation) == oldStationArmor
            && stationShield == oldStationShield
        )
            return;
        float shieldGrowth = oldStationShield > 0f ? stationShield / oldStationShield : 1f;
        for (int i = 0; i < World.Bases.Count; i++)
        {
            var b = World.Bases[i];
            if (b.Team != team)
                continue;
            float oldMax = World.BaseMaxHealthOf(b.BaseTypeId) * oldStationArmor;
            float newMax = World.BaseMaxHealthOf(b.BaseTypeId, team);
            World.BaseHealth[i] = Rescale(World.BaseHealth[i], oldMax, newMax);
            World.BaseShield[i] *= shieldGrowth;
            // What each team last saw scales too, or a station nobody has hit would look damaged to an enemy.
            foreach (var tv in _teamVisions.Values)
                lock (tv.DiscoverLock)
                {
                    if (tv.LastKnownBaseHealth.TryGetValue(b.Id, out float known))
                        tv.LastKnownBaseHealth[b.Id] = Rescale(known, oldMax, newMax);
                    if (tv.LastKnownBaseShield.TryGetValue(b.Id, out float shield))
                        tv.LastKnownBaseShield[b.Id] = shield * shieldGrowth;
                }
        }
        Events.BasesChanged = true;
    }

    // -> Lobby. Tears down every match entity (DespawnMatchEntities — already done at the Ended latch
    // after a win, so on that path this finds nothing left), refills bases, clears the shot ring, and
    // lets the hub clear ready flags. Called a few seconds after a match ends and whenever the server
    // empties out.
    public void ReturnToLobby()
    {
        if (Phase == PhaseActive)
            JustReset = true; // leaving a live match with no winner: reported as "reset"
        _endTeardownPending = false; // a reset inside the latch step: the sweep below covers it
        DespawnMatchEntities();
        World.ResetMatchBases();
        Events.BasesChanged = true;
        Phase = PhaseLobby;
        // Winner is deliberately NOT cleared here. It is match RESULT, not match state: the
        // post-match scoreboard stays up over the lobby (and can be reopened there), so the winning
        // side has to survive the Ended -> Lobby flip exactly the way the ledger above does.
        // StartMatch is the only place it resets.
        _matchDirty = false;
        foreach (var ring in _shotRing)
            ring.Clear();
        ResetVision(); // drain any in-flight vision compute + clear fog state (Simulation.Vision.cs)
        OnReturnToLobby?.Invoke();
    }

    // Take the finished (or abandoned) match out of the world: every ship, player and drone alike,
    // plus missiles, chaff, minefields, probes, salvage, crews and held orphans. Every ship leaves with
    // GoneMatchEnd — a silent removal the client renders as neither a dock nor a death — so the end of
    // a match never reads as a wave of explosions. Runs one step after the Ended latch (Step, via
    // _endTeardownPending) and again from ReturnToLobby, where it is a no-op if the latch already ran.
    // Bases stay: ReturnToLobby refills them.
    private void DespawnMatchEntities()
    {
        DespawnAllPigs(GoneMatchEnd);
        DespawnAllMiners(GoneMatchEnd);
        // Tear down any in-flight missiles too (emit gone so live clients don't keep ghosts).
        foreach (var mis in _missiles)
            Events.MissileGone.Add((mis.MissileId, 0, mis.SectorId, mis.Pos));
        _missiles.Clear();
        _gateBlasts.Clear();
        // Tear down chaff + minefields too (a fresh match starts with none). Flag the change so the
        // hub streams an empty minefield frame and live clients drop any lingering field.
        _chaff.Clear();
        _minefields.Clear();
        Events.MinefieldsChanged = true;
        // Tear down probes too (match reseed clears them). MsgProbes has NO reconcile-by-omission (a
        // probe is only ever removed by an explicit MsgProbeGone — client ApplyProbes never drops on
        // absence), so emit a ProbeGone (reason 1 = cleanup/despawn, rendered as a silent removal — no
        // FX) for every live probe BEFORE clearing, or the client would keep phantom probes (F7).
        foreach (var p in _probes)
            Events.ProbeGone.Add((p.ProbeId, 1, p.Team, p.SectorId, p.Pos));
        _probes.Clear();
        Events.ProbesChanged = true;
        // Tear down dropped salvage the same way, and for the same reason: MsgSalvage reconciles by
        // omission per SECTOR, so a client whose anchor sector never gets another frame would keep
        // phantom items. ClearSalvage emits gone reason 1 (silent removal) for every live item.
        ClearSalvage(); // Simulation.Salvage.cs
        foreach (var s in _order)
        {
            _ships.Remove(s.ShipId);
            Events.Deaths.Add((s.ShipId, GoneMatchEnd));
        }
        _order.Clear();
        _byClient.Clear();
        _clientRespawn.Clear();
        _docked.Clear();
        ClearAllCrew(); // every crew dissolves with the ships (Simulation.Crew.cs)
        // Held orphans' ships were just torn down by the _order loop above; drop the stale tokens
        // so a reconnect mid-grace can't try to reclaim a ship that no longer exists.
        foreach (var (oldClientId, _) in _heldOrphans.Values)
            LeaveSide(oldClientId);
        _heldOrphans.Clear();
    }

    // ---- Player ship lifecycle (spawn / respawn / death -> pod -> dock/rescue) ----

    // Spawn a combat ship for a connected client at its team base, facing the sector center
    // and launched clear of the base sphere (mirrors the module's SpawnShip).
    // Null = the pilot and the team can't pay for it, or the hull is locked: nothing is charged and nothing launches.
    private ShipSim? SpawnCombatShip(
        int clientId,
        byte team,
        byte cls,
        uint tick,
        (uint cargoId, byte count)[] cargo,
        World.BaseSite? launchSite = null,
        (byte hpIndex, uint weaponId)[]? mounts = null,
        (byte slot, ushort equipmentId)[]? equipment = null,
        (byte kind, uint itemId, byte count)[]? spares = null
    )
    {
        var s = new ShipSim
        {
            OwnerClientId = clientId,
            Team = team,
            Class = cls,
            Alive = true,
        };
        // Loaded before it is paid for: the price is that of what really launches.
        // What the pilot can't have is left out first, and its slot gets what the hull comes with: one part less must not
        // cost them the rest. The parts they docked with are counted down from the guns to the hold.
        World.TeamStates.TryGetValue(team, out var ts);
        var docked = DockedParts(clientId, team);
        uint capturedRack = HardpointDef.NoWeapon;
        int capturedRounds = 0;
        var capturedPacks = new List<(uint CargoId, int Charges)>();
        mounts = mounts?.Where(m => MayMount(m.weaponId)).ToArray();
        equipment = equipment
            ?.Where(e =>
                e.equipmentId == EquipmentDef.NoEquipment
                || MayLaunchWith(ts, docked, ItemKind.Equipment, e.equipmentId, 1) > 0
            )
            .ToArray();
        var packsAboard = new List<(uint cargoId, byte count)>();
        foreach (var (cargoId, packs) in cargo)
        {
            byte got = packs == 0 ? packs : MayLoad(cargoId, packs);
            if (got > 0 || packs == 0)
                packsAboard.Add((cargoId, got));
        }
        cargo = [.. packsAboard];
        // Validate the hangar's weapon-slot overrides + consumable hold + equipment picks as ONE
        // loadout (the first two share PayloadCapacity); any invalid piece, a spare too, reverts ALL of
        // them to the authored defaults (logged).
        if (!TryResolveSpares(team, cls, spares, docked, out s.Hold))
            (mounts, cargo, equipment, spares) = (null, [], null, null);
        var (mountIds, hold, equipIds) = ResolveLoadout(team, cls, mounts, cargo, equipment, spares is { Length: > 0 });
        s.MountWeaponIds = mountIds;
        if (MissileMountFor(s) is (_, WeaponDef mw)) // full magazine at spawn (no rearm yet); an emptied rack seeds 0
            s.MissileAmmo = mw.WeaponId == capturedRack ? (byte)Math.Min(capturedRounds, MagazineOf(s, mw)) : MagazineOf(s, mw);
        if (mounts is not { Length: > 0 } && cargo is not { Length: > 0 } && spares is not { Length: > 0 })
            s.Hold = DefaultSpares(s);
        // D6/D9: seed the chaff/mine dispenser ammo from the validated spawn cargo (empty ⇒ hull default).
        SeedDispenserAmmo(s, hold);
        foreach (var (cargoId, charges) in capturedPacks) // no more than there were: packs are loaded whole
            for (int bay = 0; bay < MountKind.BayCount; bay++)
                if (Bay(s, bay) is var (ammo, loaded) && loaded == cargoId && ammo > charges)
                    LoadBay(s, bay, cargoId, (byte)charges);
        s.LaunchHold = hold;
        s.PaidLoad = PricedLoad(s);
        // Stage-2 economy gate: a locked or unaffordable buy is dropped (no ship, no charge,
        // no reschedule). The client's spawn-pending retry times out and its pre-check stops it
        // re-spamming a request it can predict will fail.
        if (TryReserveSpawn(team, cls, PriceOf(s.PaidLoad), clientId, out s.PaidFromWallet) != SpawnDecision.Allowed)
            return null;
        _docked.Remove(clientId); // they fly again, or are left behind
        s.PaidCost = (ShipDefs.TryGetValue(cls, out var cd) ? cd.Cost : 0) + PriceOf(s.PaidLoad);

        s.ShipId = _nextShipId++;
        PlaceAtBase(s, World.ShipRadius, tick, launchSite);
        // Equipment FIRST: the parts decide the flight stats (the afterburner), the shield and the
        // signature bias every line below reads.
        ApplyEquipment(s, equipIds);
        s.State.Mass = s.Stats.Mass;
        s.State.Fuel = s.Stats.MaxFuel; // dock-refill: dock despawns, relaunch = full tank
        s.Health = HullFor(s);
        s.Shield = ShieldsEnabled ? ShieldCapacityFor(s) : 0f; // full shield at spawn; relaunch = full recharge
        s.ShieldDamageTick = 0;
        // EVERY spawn re-sends the MsgShipLoadout table this step, row or not: the spawn-tick frame is
        // the owner's authoritative loadout echo, and a ship WITHOUT a row (its defaults, or a hangar
        // pick ResolveLoadout just rejected) needs it as much — the omission is what corrects the
        // owner's prediction (ShipRenderer's omission-race fix) before the coarse keepalive would.
        Events.LoadoutsChanged = true;

        s.State.Mass = FlightMass(s); // now that the racks and the hold are full
        // Crew-served turret aim/fire state (v42): allocated for EVERY hull that authors stations,
        // crewed or not — a PIG bomber simply never has a gunner holding fire — so Pass A never has
        // to test for them. Each station starts at its rest pose (TurretAim.Rest of its zenith).
        int stations = TurretStationCount(cls);
        if (stations > 0)
        {
            s.TurretAim = new Vec3[stations];
            s.TurretLastFire = new uint[stations];
            for (int i = 0; i < stations; i++)
                s.TurretAim[i] = TurretAim.Rest(TurretZenithOf(cls, i));
        }
        _ships[s.ShipId] = s;
        _order.Add(s);
        if (clientId >= 0)
        {
            _byClient[clientId] = s;
            // Hangar crew (Simulation.Crew.cs). A stale advertisement — the captain launched a
            // DIFFERENT hull than the one the crew claimed seats on — dissolves before anything
            // binds; the stations of the hull actually launching are then resolved from whatever
            // record survives (null = the class's authored guns, re-migrated for the team's tier).
            if (_crewByCaptain.TryGetValue(clientId, out var stale) && stale.ClassId != cls)
                ClearCrewOf(clientId, "Your captain launched a different hull — the crew was dissolved.");
            _crewByCaptain.TryGetValue(clientId, out var crew);
            s.TurretWeaponIds = ResolveTurretLoadout(team, cls, crew?.SeatWeaponIds); // rides this step's table
            if (crew is not null)
            {
                crew.Ship = s;
                s.Crew = crew;
                s.CrewSeats = crew.SeatGunnerIds;
                // A watcher's FIRST MsgTurrets for this ship shows its manned seats at rest.
                s.TurretDirty = true;
                Events.CrewChanged = true; // the roster flips from "joinable" to "in flight"
            }
        }
        // Pools LAST: they read the hold's ammo-pack charges (SeedDispenserAmmo) and the effective
        // barrels + turret stations resolved above (the cheapest ammo gun decides when a pack loads).
        RefreshMinAmmoPerShot(s);
        FillPools(s);
        return s;

        bool MayMount(uint weaponId)
        {
            if (weaponId == HardpointDef.NoWeapon || WeaponDefOrNull(weaponId) is not { } w)
                return true; // emptied, or ResolveLoadout's to refuse
            if (w.Kind != WeaponKind.Missile)
                return MayLaunchWith(ts, docked, ItemKind.Gun, weaponId, 1) > 0;
            int full = ShipDefs.TryGetValue(cls, out var hull) ? hull.MagazineOf(w) : w.MagazineSize;
            int got = MayLaunchWith(ts, docked, ItemKind.Missiles, weaponId, full);
            if (got > 0 && got < full)
                (capturedRack, capturedRounds) = (weaponId, got);
            return got > 0;
        }

        byte MayLoad(uint cargoId, byte packs)
        {
            int pack = ChargesInPack(cargoId);
            int want = packs * pack;
            int got = MayLaunchWith(ts, docked, ItemKind.Cargo, cargoId, want);
            if (got > 0 && got < want)
                capturedPacks.Add((cargoId, got));
            return (byte)((got + pack - 1) / pack);
        }
    }

    // THE gate every cargo-fed weapon shares — the missile rack and all three dispensers (chaff /
    // mines / probes). Only the deploy geometry differs between them, so only that stays per-site.
    //
    // Two rules live here, and both are load-bearing:
    //   - The cadence window is the SERVER's ONLY drop/fire-input debounce. Held input replays
    //     Firing2 / DropChaff / DropMine / DropProbe every tick, so the client must never
    //     edge-detect one; the server decides what counts as a new charge.
    //   - Cadence and reload are ONE window, not two (FireCadence.LoadIntervalTicks: longest wins),
    //     so an authored load-time of 0 is exactly the legacy cadence-only behavior.
    //
    // COMMITS on success: the charge is spent and the slot stamped, so a true return means the
    // caller has already paid and must deploy.
    private static bool ConsumeCargoCharge(ref byte ammo, ref uint lastTick, uint tick, WeaponDef w)
    {
        if (ammo == 0)
            return false;
        if (!FireCadence.MountFires(tick, lastTick, FireCadence.LoadIntervalTicks(w.FireIntervalTicks, w.ReloadTicks)))
            return false;
        ammo--;
        lastTick = tick;
        return true;
    }

    // The dispenser flavor of the gate above: resolves the cargo-fed WeaponDef the ship is carrying
    // (already tier-migrated at spawn by SeedDispenserAmmo) and spends one charge from it. Returns
    // the def that just deployed, or null when this hull carries none, is spent, or is still
    // cycling/reloading.
    private WeaponDef? ConsumeDispenserCharge(ref byte ammo, uint weaponId, ref uint lastTick, uint tick)
    {
        if (weaponId == 0 || !WeaponDefs.TryGetValue(weaponId, out var w))
            return null; // no dispenser cargo of this kind on the hull
        return ConsumeCargoCharge(ref ammo, ref lastTick, tick, w) ? w : null;
    }

    // What a hull spawns holding when nobody customized it: the class's authored `default-cargo`,
    // boot-validated to fit PayloadCapacity. THE one answer to that question — ResolveLoadout falls
    // back to it for players, and SpawnPigShip seeds drones straight from it, so `default-cargo`
    // means the same thing on both spawn paths.
    private (uint, byte)[] DefaultCargoFor(byte cls) =>
        ShipDefs.TryGetValue(cls, out var def)
            ? def.DefaultCargo.Select(c => (c.CargoId, c.Count)).ToArray()
            : System.Array.Empty<(uint, byte)>();

    // Seed the ship's dispenser ammo/weapon-ids from an ALREADY-VALIDATED hold (ResolveLoadout, or
    // DefaultCargoFor for a drone).
    private void SeedDispenserAmmo(ShipSim s, (uint cargoId, byte count)[] chosen)
    {
        World.TeamStates.TryGetValue(s.Team, out var teamState);
        foreach (var (cargoId, count) in chosen)
        {
            // Fuel cargo has no dispenser WeaponDef and no tier chain — it seeds the auto-load
            // reserve directly (consumed in Pass A when the tank empties mid-boost).
            if (_fuelPerCharge.TryGetValue(cargoId, out float perCharge))
            {
                byte fuelPackSize = _chargesPerPack.TryGetValue(cargoId, out var fpk) ? fpk : (byte)1;
                s.FuelPodAmmo = (byte)System.Math.Min(255, s.FuelPodAmmo + count * fuelPackSize);
                s.FuelPodFuelPerCharge = perCharge;
                // Cached on the ship so Pass A stays a dictionary-free hot loop (like the yield).
                s.FuelPodReloadTicks = _cargoReloadTicks.TryGetValue(cargoId, out uint rt) ? rt : 0u;
                continue;
            }
            // Ammo packs are the fuel pod's twin: pure cargo seeding the pool's pack charges, loaded
            // into the magazine by the resource rule's ammo step (per-charge refill + load time come
            // from THE ammo-pack line, _ammoPackItem — the rule input both peers resolve alike).
            if (_ammoCargoIds.Contains(cargoId))
            {
                byte ammoPackSize = _chargesPerPack.TryGetValue(cargoId, out var apk) ? apk : (byte)1;
                s.Pools.AmmoPacks = (byte)System.Math.Min(255, s.Pools.AmmoPacks + count * ammoPackSize);
                continue;
            }
            if (!_dispenserByCargo.TryGetValue(cargoId, out var w))
                continue;
            // Cargo stays one tier-neutral item per line (ids never change); the FIRED tier is the
            // team's researched successor — walk the same chain mounted racks migrate through.
            uint upgraded = MigrateWeaponTier(teamState, w.WeaponId);
            if (upgraded != w.WeaponId && WeaponDefs.TryGetValue(upgraded, out var uw))
                w = uw;
            // `count` is the loaded PACK count; each pack holds ChargesPerPack charges and one charge
            // is spent per gated press. Total charges = packs × pack-size, clamped to the wire byte.
            byte packSize = _chargesPerPack.TryGetValue(cargoId, out var pk) ? pk : (byte)1;
            byte charges = (byte)System.Math.Min(255, count * packSize);
            if (w.Kind == WeaponKind.Chaff && charges > 0) // like the probes below
            {
                s.ChaffAmmo = charges;
                s.ChaffWeaponId = w.WeaponId;
                s.ChaffCargoId = cargoId;
            }
            else if (w.Kind == WeaponKind.Mine && charges > 0)
            {
                s.MineAmmo = charges;
                s.MineWeaponId = w.WeaponId;
                s.MineCargoId = cargoId;
            }
            else if (w.Kind == WeaponKind.Probe && charges > 0) // an empty line must not unseat the other probe line
            {
                s.ProbeAmmo = charges;
                s.ProbeWeaponId = w.WeaponId;
                s.ProbeCargoId = cargoId;
            }
        }
    }

    // Resolve a spawn request's weapon-slot overrides + consumable hold + equipment picks into the
    // loadout to seed. Mounts and hold share PayloadCapacity, so they validate as ONE request: every
    // override must name a real Weapon-kind hardpoint and either empty it (NoWeapon) or mount a
    // weapon that fits the mount (HardpointDef.Takes: its category and its family;
    // dispensers never mount); every cargo id must be dispenser (on a hull that takes it, and only ONE probe,
    // ONE mine and ONE chaff line: each shares a bay), fuel or ammo cargo; and the EFFECTIVE mount mass + hold mass must
    // fit PayloadCapacity. Equipment costs no payload but joins the same all-or-nothing policy
    // (TryResolveEquipment). Any failure rejects the whole request (logged) back to the authored
    // loadout (null mounts = class default guns, null equipment = the hull's DefaultEquipment) — only
    // a hacked/buggy client hits this, the hangar UI gates mount type, capacity and part before
    // sending. What the pilot can't have, researched or captured, is out already (MayLaunchWith).
    private (uint[]? mountIds, (uint cargoId, byte count)[] cargo, ushort[]? equipIds) ResolveLoadout(
        byte team,
        byte cls,
        (byte hpIndex, uint weaponId)[]? mounts,
        (uint cargoId, byte count)[] requested,
        (byte slot, ushort equipmentId)[]? equipment = null,
        bool withSpares = false
    )
    {
        ShipDefs.TryGetValue(cls, out var def);
        (uint, byte)[] fallbackCargo = DefaultCargoFor(cls);
        bool wantMounts = mounts is { Length: > 0 } && def is not null;
        bool wantCargo = requested is { Length: > 0 };
        bool wantEquip = equipment is { Length: > 0 } && def is not null;

        World.TeamStates.TryGetValue(team, out var ts);

        // Equipment (Simulation.Equipment.cs): validated first, then tier-migrated per slot — the
        // default too, so a quick-launch also flies the researched tier. equipIds null = exactly the
        // hull's DefaultEquipment (no MsgShipLoadout row needed for it).
        if (!TryResolveEquipment(cls, def, ts, wantEquip ? equipment : null, out ushort[]? equipIds))
            return (null, fallbackCargo, null);

        // Effective per-barrel weapon ids: authored muzzles, then overrides applied by hardpoint Index
        // (mapped to barrel = position among the class's Weapon-kind hardpoints — the same declaration
        // order ClassMuzzles/the client's slot list use; Index is NOT assumed to equal position), then
        // a team-wide TIER MIGRATION (a researched gun tier auto-replaces the ones it obsoletes). The
        // migration runs even on a pure authored spawn, so a quick-launch also flies the current tier.
        var muzzles = cls < ClassMuzzles.Length ? ClassMuzzles[cls] : System.Array.Empty<Muzzle>();
        uint[] effective = new uint[muzzles.Length];
        // A default gun or rack the team hasn't researched stays on the ground (WeaponTier.DefaultLocked): the mount
        // launches empty, and fills by itself once it is.
        bool migrated = false;
        for (int i = 0; i < muzzles.Length; i++)
        {
            effective[i] = muzzles[i].WeaponId;
            if (def is not null && WeaponTier.DefaultLocked(WeaponDefOrNull(effective[i]), def, t => OwnsTechIdx(ts, t)))
            {
                effective[i] = HardpointDef.NoWeapon;
                migrated = true;
            }
        }

        if (wantMounts)
        {
            var barrelByIndex = new Dictionary<byte, int>();
            var mountByIndex = new Dictionary<byte, HardpointDef>();
            int barrel = 0;
            foreach (var h in def!.Hardpoints)
                if (h.Kind == HardpointKind.Weapon)
                {
                    barrelByIndex[h.Index] = barrel++;
                    mountByIndex[h.Index] = h;
                }
            foreach (var (hpIndex, weaponId) in mounts!)
            {
                if (!barrelByIndex.TryGetValue(hpIndex, out int b))
                {
                    Log.SpawnMountInvalid(_log, hpIndex, weaponId, cls);
                    return (null, fallbackCargo, null);
                }
                if (weaponId == HardpointDef.NoWeapon)
                {
                    effective[b] = HardpointDef.NoWeapon; // deliberately-empty slot
                    continue;
                }
                if (!WeaponDefs.TryGetValue(weaponId, out var w) || !mountByIndex[hpIndex].Takes(w))
                {
                    // Unknown, a dispenser (D8: not mountable), or it doesn't fit this mount: the wrong
                    // category (a missile on a gun mount), or a family this hull doesn't take.
                    Log.SpawnMountInvalid(_log, hpIndex, weaponId, cls);
                    return (null, fallbackCargo, null);
                }
                effective[b] = weaponId;
            }
        }

        // Weapon-tier migration (server-authoritative twin of ShipLoadout.MigrateTier): advance each
        // barrel up its successor chain while an owned tech obsoletes it. A researched gat-2 upgrades a
        // Gat Gun 1 mount — authored default OR saved override — to Gat Gun 2 at spawn. `migrated` flags
        // a pure authored spawn that changed, so it still gets a MsgShipLoadout row (others see tier-2).
        for (int i = 0; i < effective.Length; i++)
        {
            if (effective[i] == HardpointDef.NoWeapon)
                continue;
            uint up = MigrateWeaponTier(ts, effective[i]);
            if (up != effective[i])
            {
                effective[i] = up;
                migrated = true;
            }
        }

        // Cargo: an empty request normally means "hull default" (legacy quick-launch, no hangar
        // visit) — but WITH mount or equipment overrides or spares it means a deliberately EMPTY hold: overrides
        // only come from the hangar, which always ships its real (possibly zero) hold counts, and
        // silently re-adding the default cargo could push a legal gun swap over PayloadCapacity.
        var cargo =
            wantCargo ? requested
            : wantMounts || wantEquip || withSpares ? System.Array.Empty<(uint, byte)>()
            : fallbackCargo;

        // Nothing customized AND no gun tier migrated AND default cargo ⇒ the pure authored spawn
        // (already boot-validated to fit capacity): keep the null fast path so it flies ClassMuzzles
        // with no mount row. Equipment rides along untouched — a research-migrated default still
        // returns its ids (and so a row).
        if (!wantMounts && !wantCargo && !wantEquip && !withSpares && !migrated)
            return (null, fallbackCargo, equipIds);

        float used = 0f;
        for (int i = 0; i < effective.Length; i++)
            if (WeaponDefs.TryGetValue(effective[i], out var wm))
                used += wm.Mass;
        uint probeCargo = 0; // the probe line this request loads: a ship has one probe bay
        uint mineCargo = 0; // one mine bay
        uint chaffCargo = 0; // and one chaff dispenser
        foreach (var (cargoId, count) in cargo)
        {
            bool isFuel = _fuelPerCharge.ContainsKey(cargoId);
            bool isAmmo = _ammoCargoIds.Contains(cargoId);
            if (wantCargo && !isFuel && !isAmmo && !_dispenserByCargo.ContainsKey(cargoId))
            {
                Log.SpawnCargoNotDispenser(_log, cargoId);
                return (null, fallbackCargo, null);
            }
            // Fuel pods on a hull with no fuel model would be dead cargo — reject like any other
            // invalid request (the hangar hides the row, so only a hacked/buggy client sends this).
            if (isFuel && count > 0 && (def is null || def.MaxFuel <= 0f))
            {
                Log.SpawnFuelCargoOnFuellessHull(_log, cargoId, cls);
                return (null, fallbackCargo, null);
            }
            // Ammo packs likewise need a magazine to load into (the hangar hides the row on a
            // MaxAmmo 0 hull).
            if (isAmmo && count > 0 && (def is null || def.MaxAmmo == 0))
            {
                Log.SpawnAmmoCargoOnAmmolessHull(_log, cargoId, cls);
                return (null, fallbackCargo, null);
            }
            if (wantCargo && count > 0 && _dispenserByCargo.TryGetValue(cargoId, out var disp))
            {
                if (def?.TakesDispenser(disp) != true)
                {
                    Log.SpawnCargoNotAccepted(_log, cargoId, cls);
                    return (null, fallbackCargo, null);
                }
                if (disp.Kind == WeaponKind.Chaff)
                {
                    if (chaffCargo != 0 && chaffCargo != cargoId)
                    {
                        Log.SpawnTwoChaffCargoes(_log, chaffCargo, cargoId);
                        return (null, fallbackCargo, null);
                    }
                    chaffCargo = cargoId;
                }
                if (disp.Kind == WeaponKind.Probe)
                {
                    if (probeCargo != 0 && probeCargo != cargoId)
                    {
                        Log.SpawnTwoProbeCargoes(_log, probeCargo, cargoId);
                        return (null, fallbackCargo, null);
                    }
                    probeCargo = cargoId;
                }
                if (disp.Kind == WeaponKind.Mine)
                {
                    if (mineCargo != 0 && mineCargo != cargoId)
                    {
                        Log.SpawnTwoMineCargoes(_log, mineCargo, cargoId);
                        return (null, fallbackCargo, null);
                    }
                    mineCargo = cargoId;
                }
            }
            used += count * (_cargoMass.TryGetValue(cargoId, out var m) ? m : 0f);
        }
        float cap = def?.PayloadCapacity ?? 0f;
        if (used > cap)
        {
            Log.SpawnLoadoutPayloadExceeds(_log, used, cap);
            return (null, fallbackCargo, null);
        }
        return (effective, cargo, equipIds);
    }

    // The AUTHORITATIVE application of the shared weapon-tier succession rule (shared/WeaponTier.cs):
    // a researched tier auto-replaces the guns/dispensers it obsoletes at spawn. The client's
    // DefRegistry.MigrateWeaponTier feeds the same rule its own lookups so the hangar and the HUD
    // name exactly what this hands the ship. A team with no state yet owns nothing, so it migrates
    // nothing.
    private uint MigrateWeaponTier(World.TeamState? ts, uint weaponId)
    {
        if (ts is null)
            return weaponId;

        return WeaponTier.Migrate(weaponId, WeaponDefOrNull, t => OwnsTechIdx(ts, t));
    }

    // Does the team own the tech at this catalog index (how defs name techs)? A team with no state owns nothing.
    private bool OwnsTechIdx(World.TeamState? ts, ushort techIdx) =>
        ts is not null && techIdx < Content.Techs.Count && ts.OwnedTechs.Contains(Content.Techs[techIdx].Id);

    // Position a ship just outside its team base, launched out of one of the base's DOCKING-EXIT
    // hardpoints (World.BaseExits, from the GLB; random pick when a base authors several).
    // Without a loaded model it falls back to the pre-hull behavior: outward toward the sector
    // center. `clearance` is added past the base radius so the spawn sits clear of the solid
    // shell (won't instantly re-dock). `at` pins the launch to a specific base (miners relaunch
    // from the base they offloaded at); null keeps the first-team-base pick.
    private void PlaceAtBase(ShipSim s, float clearance, uint tick, World.BaseSite? at = null)
    {
        Vec3 basePos = default;
        uint sector = World.DefaultSector;
        byte baseType = 0;
        if (at is World.BaseSite site)
        {
            basePos = site.Pos;
            sector = site.SectorId;
            baseType = site.BaseTypeId;
        }
        else
            foreach (var b in World.Bases)
                if (b.Team == s.Team && HasBay(b) && BaseIsAlive(b.Id))
                {
                    basePos = b.Pos;
                    sector = b.SectorId;
                    baseType = b.BaseTypeId;
                    break;
                }

        Vec3 outward;
        Quat rot;
        Vec3 spawnPos;
        var exits = World.BaseExitsOf(baseType);
        if (World.BaseHullOf(baseType) is not null && exits.Length > 0)
        {
            // Catapult out of a docking bay picked at random among the base's DockingExit
            // hardpoints: the ship first appears at the hardpoint pushed warp-exit-offset (plus
            // `clearance`) along the launch axis — the opposite of the node's inward-pointing
            // forward. (Any residual overlap with the bay is a benign outward pop — ApplyBounce
            // never damages a ship already moving outward.)
            var exit = exits[_rng.Next(exits.Length)];
            outward = exit.Dir;
            rot = LookRotationZ(outward);
            spawnPos = basePos + exit.Pos + outward * (clearance + _mech.WarpExitOffset);
        }
        else
        {
            float dirLen = basePos.Length();
            outward = dirLen > 1e-3f ? basePos * (-1f / dirLen) : new Vec3(0f, 0f, 1f);
            float yaw = MathF.Atan2(-basePos.X, -basePos.Z);
            rot = new Quat(0f, MathF.Sin(yaw * 0.5f), 0f, MathF.Cos(yaw * 0.5f));
            spawnPos = basePos + outward * (World.BaseRadiusOf(baseType) + clearance);
        }

        s.SectorId = sector;
        s.State = new ShipState
        {
            Pos = spawnPos,
            Vel = outward * LaunchSpeed, // catapult out of the bay instead of drifting
            Rot = rot,
            AngVel = default,
            Mass = s.State.Mass,
            AbPower = 0f,
        };
        s.LastFireTick = 0;
        s.RipArriveTick = 0;
        s.MountLastFire = null; // per-mount cadence gates restart with the fresh LastFireTick
        s.FuelLoadEndTick = 0; // a pod half-loaded at the old sortie's end is not still loading
        s.AmmoLoadEndTick = 0; // nor an ammo pack (FillPools resets it too; a fresh hull starts idle)
        s.LastInputTick = tick;
        s.Alive = true;
    }

    // Spawn fresh combat ships for clients whose scheduled respawn tick has arrived (and who
    // are still connected with no live ship). The first spawn at join goes through here too.
    private void ProcessRespawns(uint tick)
    {
        if (_clientRespawn.Count == 0)
            return;
        List<int>? due = null;
        foreach (var kv in _clientRespawn)
            if (tick >= kv.Value)
                (due ??= new()).Add(kv.Key);
        if (due is null)
            return;
        foreach (int cid in due)
        {
            _clientRespawn.Remove(cid);
            if (!_clientInfo.TryGetValue(cid, out var info))
                continue; // disconnected
            if (_byClient.ContainsKey(cid))
                continue; // already flying
            // A miner hull is a team drone, never a player ship: a MsgSpawn asking for it is
            // dropped like a locked class (buy one from the Build tab instead). Guards the sim even
            // when a client fails to hide ore hulls from its hangar.
            if (IsMinerClass(info.cls))
                continue;
            // Launch-base gate FIRST (2026-07-21): a hull restricted to certain station classes
            // must resolve a legal launch site before any credits move; a doomed pick is dropped
            // exactly like a locked class below.
            if (!TryResolveLaunchSite(info.team, info.cls, info.launchBaseId, out var launchSite))
                continue; // rejected: wrong-class / dead / exitless launch base — no ship, no charge
            SpawnCombatShip(
                cid,
                info.team,
                info.cls,
                tick,
                info.cargo,
                launchSite,
                info.mounts,
                info.equipment,
                info.spares
            );
        }
    }

    // BaseTypeId -> StationClassId byte, filled in the ctor from the station catalog (255 = no
    // catalog entry). The launch/dock class gate for restricted hulls reads through these.
    private readonly byte[] _stationClassByBaseType = new byte[256];

    private byte StationClassOfBaseType(byte typeId) => _stationClassByBaseType[typeId];

    // Can an unrestricted hull launch from and dock at this base? False only for a ripcord receiver.
    private bool HasBay(in World.BaseSite b) => DockRules.ClassAllowed(0, StationClassOfBaseType(b.BaseTypeId));

    // The hull's authored launch/dock restriction (ShipClassDef.LaunchClassMask); 0 = unrestricted.
    // Unknown classes (pods, raw test hulls) resolve 0, so every non-player path stays untouched.
    private ushort LaunchClassMaskFor(byte cls) => ShipDefs.TryGetValue(cls, out var d) ? d.LaunchClassMask : (ushort)0;

    // Resolve where this class launches (2026-07-21 launch-station-classes; replaced the old
    // ResolveLaunchBase). TRUE + site = spawn there; TRUE + null = legacy "team has no bases"
    // sector default (unrestricted hulls only); FALSE = REJECT the join (no ship, no charge).
    // A base can serve a launch when it is friendly + alive, its model has a launch bay
    // (BaseLaunchCapableOf — exitless stations can't launch anything), and its station class is
    // allowed for the hull. An explicit pick that fails those rejects for restricted hulls and
    // exitless picks; an unrestricted hull with a merely stale/dead/enemy pick keeps the legacy
    // silent fall-back scan so reconnect races don't strand pilots in the hangar.
    private bool TryResolveLaunchSite(byte team, byte cls, ulong requestedBaseId, out World.BaseSite? site)
    {
        site = null;
        if (IsOut(team))
            return false;
        ushort mask = LaunchClassMaskFor(cls);
        bool CanLaunchFrom(int i)
        {
            var b = World.Bases[i];
            return b.Team == team
                && World.BaseHealth[i] > 0f
                && World.BaseLaunchCapableOf(b.BaseTypeId)
                && DockRules.ClassAllowed(mask, StationClassOfBaseType(b.BaseTypeId));
        }
        bool teamHasAnyBase = false;
        if (requestedBaseId != 0)
            for (int i = 0; i < World.Bases.Count; i++)
                if (World.Bases[i].Id == requestedBaseId)
                {
                    if (CanLaunchFrom(i))
                    {
                        site = World.Bases[i];
                        return true;
                    }
                    // The pick can't serve this hull. Restricted hulls always reject (never
                    // silently launch a capital from an illegal base); an alive friendly pick that
                    // still failed must be exitless — reject that too (mirrors the greyed LAUNCH).
                    bool aliveFriendly = World.Bases[i].Team == team && World.BaseHealth[i] > 0f;
                    if (mask != 0 || aliveFriendly)
                        return false;
                    break; // unrestricted + stale/dead/enemy pick: legacy silent fallback below
                }
        for (int i = 0; i < World.Bases.Count; i++)
        {
            if (CanLaunchFrom(i))
            {
                site = World.Bases[i];
                return true;
            }
            teamHasAnyBase |= World.Bases[i].Team == team;
        }
        // No launchable base at all: unrestricted hulls keep the legacy sector-default spawn only
        // when the team has NO bases (PlaceAtBase(null)); with bases that all failed (exitless /
        // dead) — or any restricted hull — the join is rejected.
        return mask == 0 && !teamHasAnyBase;
    }

    // A class id a PLAYER may request via MsgSpawn: a known hull def that isn't the pod or a miner
    // drone. Replaces the hub's old hardcoded `cls > 2 -> scout` clamp (v36), so researched hulls
    // with any class id can spawn once unlocked (TryReserveSpawn still gates lock/cost).
    public bool IsPlayerSpawnableClass(byte cls) =>
        cls != GameContent.PodClassId
        && !IsMinerClass(cls)
        && !IsConstructorClass(cls)
        && !IsDroneClass(cls)
        && ShipDefs.ContainsKey(cls);

    // A constructor drone chassis (HullAbility.IsBuilder projected to ShipClassDef.IsConstructor):
    // AI-owned, bought from the Build tab, never a personal spawn.
    public bool IsConstructorClass(byte cls) => ShipDefs.TryGetValue(cls, out var d) && d.IsConstructor;

    public enum SpawnDecision
    {
        Allowed,
        Locked,
        TooPoor,
    }

    // Authoritative spawn gate + charge (the buy seam): reject if the requested hull is locked for
    // this team or it can't afford the cost, otherwise deduct the cost and allow. Deduct and check
    // happen at the same authoritative moment (spawn time), so credits checked == credits charged.
    // Authority for a PLAYER's own hull stays any-player-spends; team-drone buys (MsgBuyMiner) are
    // commander-gated upstream at the hub (ClientHub.CommanderOrWarn) before they reach this seam.
    public SpawnDecision TryReserveSpawn(byte team, byte cls) => TryReserveSpawn(team, cls, 0, -1, out _);

    // For a pilot's own ship (clientId >= 0) their wallet pays first. `load` = what it carries costs on top of the hull.
    private SpawnDecision TryReserveSpawn(byte team, byte cls, int load, int clientId, out int fromWallet)
    {
        fromWallet = 0;
        if (!World.TeamStates.TryGetValue(team, out var ts))
            return SpawnDecision.Locked;
        if (!ts.UnlockedClasses.Contains(cls))
            return SpawnDecision.Locked;
        int cost = (ShipDefs.TryGetValue(cls, out var d) ? d.Cost : 0) + load;
        if (!Wallets.TryBuy(clientId, team, cost, out fromWallet))
            return SpawnDecision.TooPoor;
        Events.TeamStateChanged = true;
        return SpawnDecision.Allowed;
    }

    // The input that drives a ship this tick: PIGs are server-brained, players (incl. their
    // pods) replay their exact-tick / held stick state (auth == client prediction).
    private ShipInputState InputFor(ShipSim s, uint tick)
    {
        if (s.IsStress)
            return StressInput(s, tick);
        if (s.IsPig && s.IsPod)
            return PodThink(s, tick);
        if (s.IsPig)
        {
            var fly = PigExecute(s, tick);
            fly.DropProbe = PigWantsProbe(s);
            return fly;
        }
        if (s.IsMiner)
            return EndUnwantedRipcord(s, tick, MinerExecute(s, tick)); // server-driven drone: no input ring, no autopilot flags
        if (s.Kind == ShipKind.Constructor)
            return EndUnwantedRipcord(s, tick, ConstructorExecute(s, tick)); // server-driven build drone (Simulation.Constructors.cs)
        if (s.Kind == ShipKind.Carrier)
            return CarrierExecute(s, tick); // Simulation.Carriers.cs

        int slot = (int)(tick % InputRingSize);
        if (s.InputRingTick[slot] == tick)
            s.HeldInput = s.InputRing[slot];

        if (s.RipAskUntil != 0)
            TryStartRipcord(s, tick);
        if (s.RipEndTick != 0)
            return RipcordInput(s, tick); // Simulation.Ripcord.cs

        // Player autopilot: byte-identical to the pre-autopilot path when disengaged. Cruise-control
        // style — a significant manual flight input on the CURRENT held stick disengages instantly and
        // hands control back. Otherwise the ship flies itself, but the pilot may still fire/lock/dispense
        // and keep the cloak engaged (those flags copy through from the held input; firing never
        // disengages).
        if (!s.ApEngaged)
            return s.HeldInput;
        if (!ManualOverride(s.HeldInput))
            s.ApAwaitNeutral = false;
        else if (!s.ApAwaitNeutral)
        {
            s.ApEngaged = false;
            return s.HeldInput;
        }
        var ap = AutopilotStep(s, tick);
        ap.Firing = s.HeldInput.Firing;
        ap.Firing2 = s.HeldInput.Firing2;
        ap.LockTargetId = s.HeldInput.LockTargetId;
        ap.DropChaff = s.HeldInput.DropChaff;
        ap.DropMine = s.HeldInput.DropMine;
        ap.DropProbe = s.HeldInput.DropProbe;
        ap.Cloak = s.HeldInput.Cloak; // the cloak latch is a held level — autopilot must not drop it
        return ap;
    }

    // A "significant" manual flight input that disengages autopilot (cruise control). Autopilot owns
    // throttle, so Thrust counts as an override axis too; Boost held is always an override.
    private static bool ManualOverride(in ShipInputState i) =>
        MathF.Abs(i.Yaw) > 0.25f
        || MathF.Abs(i.Pitch) > 0.25f
        || MathF.Abs(i.Roll) > 0.25f
        || MathF.Abs(i.StrafeX) > 0.25f
        || MathF.Abs(i.StrafeY) > 0.25f
        || MathF.Abs(i.Thrust) > 0.25f
        || i.Boost;

    // One tick of synthesized autopilot steering for a player ship. Resolves the destination by
    // ApKind and reuses the shared AutoSteer geometry (same avoidance delegate the PIGs use).
    // Returns steering/thrust only — the caller copies the player's fire/lock/dispense flags through.
    // Disengages (clears ApEngaged and coasts) when the target is gone / unreachable / arrived.
    // Extra distance (world units) kept between the model's computed stopping distance and the point
    // the autopilot commits to braking — a discretization cushion so the ship settles at/just short of
    // the arrival shell rather than overshooting it. The arrival bands are standoff-generous, so a small
    // early stop still counts as "arrived"; only the friendly-base dock (which needs the door window)
    // opts out of this by aiming its stop shell just inside the door.
    private float ApBrakeMargin = 16f;

    // Arrival-band generosity multiplier applied to a point-destination's standoff distance when
    // testing Arrived (see ArriveAt) — the ship counts as "arrived" a bit outside its brake target.
    private float ApArrivalBandMult = 1.2f;

    // ---- Friendly-base docking maneuver tuning (server-only; see DockApproach) ----
    // Every knob in this section is world.yaml-overridable under `ai:` (the kebab-case key is the
    // field name minus the Ap prefix — ApDockCapture = ai.dock-capture) and resolved once in
    // InitPigTuning from WorldAiTuning; the initializers here mirror the stock defaults so the shape
    // of the maneuver is readable in place. Cross-knob invariants are enforced at load
    // (WorldLoader.ValidateAi) — a sweep that breaks one refuses boot rather than wedging a dock.
    private float ApDockHullMargin = 10f; // padding added to BaseRadius for the LOS/detour sphere
    private float ApDockLosSlack = 35f; // endSlack in the LOS test — excuses the terminal door pocket
    private float ApDockDetourStepRad = 0.6f; // per-tick azimuth advance of the orbit carrot (rad)

    // MUST exceed ApBrakeMargin (enforced at load): the Transit clear-line ApproachPoint brakes to rest ~ApBrakeMargin
    // short of the standoff point, so a capture radius below that margin is a dead zone the ship can
    // never enter — Transit would park just outside it and never promote to Align/Creep (the maneuver
    // would only ever dock by sliding into the door during Transit, never via the intended align+creep).
    private float ApDockCapture = 20f; // within this of the standoff point promotes Transit -> Align

    // Outer axis-acquire point for Transit: far enough out that (unlike the standoff point, which may
    // sit inside a recessed door pocket WITHIN the padded sphere) it clears the padded base sphere with
    // margin, so the straight-in leg's LOS test doesn't flap on small lateral drift. MUST exceed
    // ApDockStandoff.
    private float ApDockOuterStandoff = 60f;
    private float ApDockAxisSlop = 12f; // lateral slack past the door half-extents that counts as "on the corridor axis"
    private float ApDockDescentMargin = 8f; // arrest cushion on the on-axis descent (speeds are low; ApBrakeMargin would park short)
    private float ApDockDescentMaxThrottle = 0.3f; // descent speed cap (fraction of MaxSpeed) — dock-pattern pace, not cruise
    private float ApDockCaptureSpeedSq = 9f; // ...and speed^2 below this (~3 u/s) so the ship has settled
    private float ApDockRollGain = 3f; // FaceAndRoll roll proportional gain
    private float ApDockFacingDot = 0.995f; // Align -> Creep: nose-onto-door facing threshold
    private float ApDockRollTol = 0.10f; // Align -> Creep: |localUp.X| roll-alignment tolerance
    private float ApDockStandoff = 25f; // standoff point distance outside the door plane
    private float ApDockClearance = 40f; // detour ring radius = BaseRadius + this
    private float ApDockCreepThrottle = 0.12f; // creep throttle fraction (~19 u/s for a Scout)

    // Still compile-time: phase-demotion backstops, not geometry (nothing about a re-baked base mesh
    // or a per-server sweep changes what "faced away" or "stuck too long" should mean).
    private const float ApDockCreepFacingDot = 0.9f; // Creep demotes below this facing dot
    private const float ApDockThrustFacingDot = 0.9f; // Transit thrusts only with the nose this close (~26 deg) to its aim
    private const uint ApDockAlignTimeout = 300; // ticks in Align before demoting to Transit
    private const uint ApDockCreepTimeout = 200; // ticks in Creep before demoting to Transit

    private ShipInputState AutopilotStep(ShipSim s, uint tick)
    {
        Vec3 myPos = s.State.Pos;
        Quat myRot = s.State.Rot;
        Vec3 myVel = s.State.Vel;
        var stats = s.Stats;
        // Rocks + base hulls (bases are solid to every ship — see AvoidObstacles). avoidBaseId is set
        // by the base leg (ApKind 1) below so avoidance never steers the nose off the very base being
        // flown at — the dock maneuver / arrival stop shell owns that base's clearance.
        ulong avoidBaseId = 0;
        Vec3 Avoid(Vec3 p, Vec3 d) => AvoidObstacles(s.SectorId, p, d, excludeBaseId: avoidBaseId);

        // Physics-based approach steer to `point`, coming to rest `stopDistance` from it (see
        // AutoSteer.ApproachPoint / StoppingDistance). Replaces the PIG combat schedule (AttackPoint),
        // whose coast/reverse thresholds overshot a max-speed approach and rammed the target.
        ShipInputState Approach(Vec3 point, float stopDistance, float margin) =>
            AutoSteer.ApproachPoint(
                myPos,
                myRot,
                myVel,
                point,
                stopDistance,
                stats.MaxSpeed,
                AccelNow(s),
                stats.BackMult,
                PigTurnGain,
                margin,
                Avoid
            );

        // Fly to a point that lives in `destSector`: if it's another sector, steer to the next-hop aleph
        // on the shortest route its team knows (RoutesFor — multi-hop capable, so a destination several
        // sectors away is reached one gate at a time; full-thrust steer to the gate mouth, TryWarp handles
        // transit). No route → give up. Returns true and fills `input` when it handled a cross-sector leg;
        // false = point is in-sector.
        bool CrossSector(uint destSector, out ShipInputState input)
        {
            input = default;
            if (destSector == s.SectorId)
                return false;
            if (RoutesFor(s.Team).NextGateTo(s.SectorId, destSector) is World.Gate gate)
            {
                input = AutoSteer.SteerToPoint(myPos, myRot, gate.Pos, PigTurnGain, 1f, Avoid);
                return true;
            }
            s.ApEngaged = false; // no route the team knows to the destination sector — disengage
            Events.PilotNotices.Add((s.OwnerClientId, "Autopilot off: no known route to that sector."));
            return true;
        }

        // Approach `point` (see Approach) and disengage once Arrived within `band` of it — shared
        // by the point-destination autopilot kinds (enemy-base standoff, rock standoff, waypoint).
        ShipInputState ArriveAt(Vec3 point, float approachStop, float band)
        {
            var input = Approach(point, approachStop, ApBrakeMargin);
            if (Arrived(myPos, s.State.Vel, point, band))
                s.ApEngaged = false;
            return input;
        }

        switch (s.ApKind)
        {
            case 0: // ship — follow at standoff indefinitely; never auto-fire
            {
                if (
                    !_ships.TryGetValue(s.ApTargetId, out var tgt)
                    || !tgt.Alive
                    || tgt.ShipId == s.ShipId
                    || (FogEnabled && !TeamRadarSees(s.Team, tgt.ShipId))
                )
                {
                    s.ApEngaged = false;
                    return default;
                }
                if (tgt.SectorId != s.SectorId)
                {
                    if (CrossSector(tgt.SectorId, out var xin))
                        return xin;
                }
                // Brake to the standoff shell and station-keep there (never disengages, never auto-fires);
                // a static/slow target is braked short of, not rammed.
                return Approach(tgt.State.Pos, PigStandoff, ApBrakeMargin);
            }
            case 1: // base — friendly: fly to the docking door (auto-docks); enemy: standoff then arrive
            {
                if (World.BaseById(s.ApTargetId) is not World.BaseSite eb)
                {
                    s.ApEngaged = false;
                    return default;
                }
                avoidBaseId = eb.Id; // the destination base — its clearance belongs to the dock/arrival logic
                if (eb.SectorId != s.SectorId)
                {
                    if (CrossSector(eb.SectorId, out var xin))
                        return xin;
                }
                if (DoorsOpenTo(s, World.Bases.IndexOf(eb)))
                {
                    // Friendly base, or one this ship can capture: proper 3-phase docking maneuver (decelerate to a standoff point
                    // outside the door, align + roll to the door, creep down the corridor until the
                    // collision-pass dock trigger fires). Needs the parsed door geometry AND a base hull;
                    // without either (modelless base / no doors) keep the legacy full-thrust SteerToPoint
                    // at the aggregate door centre (or the base centre for a modelless base) — it bounces/
                    // slides into the door and still docks, just crudely. Preserved EXACTLY as before.
                    // Geometry MUST be per-base-type: a newly-built outpost is a different BaseTypeId than
                    // the home garrison, and the dock trigger (see IntersectsDockFace ~L775) tests the
                    // OUTPOST's own door face. Reading the global (garrison-only) door/hull here aimed the
                    // ship at a phantom door pinned at the outpost's position, so the capture never fired.
                    if (World.BaseDockFacesOf(eb.BaseTypeId).Length == 0 || World.BaseHullOf(eb.BaseTypeId) is null)
                    {
                        Vec3 aim = World.BaseHullOf(eb.BaseTypeId) is not null
                            ? eb.Pos + World.BaseDoorCenterOf(eb.BaseTypeId)
                            : eb.Pos;
                        return AutoSteer.SteerToPoint(myPos, myRot, aim, PigTurnGain, 1f, Avoid);
                    }
                    return DockApproach(s, tick, eb, stats, Avoid);
                }
                // Enemy base, a wreck, or a FRIENDLY base this hull's launch-station-classes forbids
                // docking at (fully solid for the ship): park at a standoff instead of
                // grinding the shell with the dock maneuver.
                float hostileR = World.BaseRadiusOf(eb.BaseTypeId); // per-type — enemy base need not be a garrison
                return ArriveAt(eb.Pos, hostileR + PigStandoff, hostileR + PigStandoff * ApArrivalBandMult);
            }
            case 2: // rock — approach to standoff, then arrive + disengage
            {
                if (World.RockById(s.ApTargetId) is not World.Rock rock || rock.SectorId != s.SectorId)
                {
                    s.ApEngaged = false;
                    return default;
                }
                // Standoff off the rock's CURRENT (possibly mined-down) surface, so a player autopilot
                // to a shrunk rock stops at the live shell rather than the stale spawn radius.
                float rockR = World.RockCurrentRadius(rock.Id);
                return ArriveAt(rock.Pos, rockR + PigStandoff, rockR + PigStandoff * ApArrivalBandMult);
            }
            default: // 3 waypoint — fly to a free point, then arrive + disengage
            {
                if (CrossSector(s.ApWaypointSector, out var xin))
                    return xin;
                return ArriveAt(s.ApWaypointPos, 0f, PigStandoff * ApArrivalBandMult);
            }
        }
    }

    // One tick of the friendly-base docking maneuver — a server-only Transit -> Align -> Creep state
    // machine over the sticky ShipSim.ApDock* fields. INVARIANT: bases are identity-oriented (World.cs
    // bakes the base hull untransformed; the collision pass tests `s.Pos - b.Pos`), so a door's world
    // geometry is simply `eb.Pos + face.Center` with `Normal/U/V` used as-is. If bases ever gain a
    // rotation this method must transform the face by it.
    //
    // Guards re-validate geometry EVERY tick and demote back to Transit on drift / bad alignment /
    // timeout, so a hull bounce or overshoot self-heals rather than wedging a phase. Preconditions
    // (checked by the caller): same sector as `eb`, BaseDockFaces non-empty, BaseHull present.
    private ShipInputState DockApproach(
        ShipSim s,
        uint tick,
        World.BaseSite eb,
        ShipStats stats,
        Func<Vec3, Vec3, Vec3> avoid
    )
    {
        Vec3 myPos = s.State.Pos;
        Quat myRot = s.State.Rot;
        Vec3 myVel = s.State.Vel;
        Vec3 angVel = s.State.AngVel; // ship-local turn rates (X=pitch,Y=yaw,Z=roll) — the frame FaceAndRollAnticipated expects
        // Per-base-type geometry: `eb` may be an outpost/refinery, NOT the home garrison (typeId 0), and
        // every consumer below (door faces, hull-clearance radius) must match the type the dock trigger
        // tests. The global World.BaseDockFaces/BaseRadius are garrison-only aliases — using them here
        // parked non-garrison bases at a phantom door.
        byte baseType = eb.BaseTypeId;
        DockFace[] faces = World.BaseDockFacesOf(baseType);
        float baseRadius = World.BaseRadiusOf(baseType);

        // Conservative per-axis angular-accel budgets for the anticipation profile: the at-rest
        // TorqueMultiplier (0.5) times turnTorque/mass — i.e. the slew cap FlightModel.Integrate applies
        // while docking (speed ~ 0). Targeting this floor means the integrator can always out-decelerate
        // the sqrt profile, so the actual angular velocity is arrested AT the null, never past it.
        float angAccelPitch = 0.5f * stats.TorquePitchRad / s.State.Mass;
        float angAccelYaw = 0.5f * stats.TorqueYawRad / s.State.Mass;
        float angAccelRoll = 0.5f * stats.TorqueRollRad / s.State.Mass;

        DockFace f = faces[SelectDockDoor(s, eb, faces)];
        Vec3 doorW = eb.Pos + f.Center; // door face plane, world space (identity-oriented base)
        Vec3 pstand = doorW - f.Normal * ApDockStandoff; // arrival point `standoff` outside the door mouth

        switch (s.ApDockPhase)
        {
            case 1: // ALIGN — hold at the standoff point (throttle 0 = active brake) and turn+roll onto the door
                return DockAlign(
                    s,
                    tick,
                    myPos,
                    myRot,
                    angVel,
                    f,
                    doorW,
                    pstand,
                    stats,
                    angAccelPitch,
                    angAccelYaw,
                    angAccelRoll
                );
            case 2: // CREEP — slow throttle down the corridor; the collision-pass dock trigger ends the run
                return DockCreep(s, tick, myPos, myRot, angVel, f, doorW, stats, angAccelPitch, angAccelYaw, angAccelRoll);
            default: // 0 TRANSIT — acquire the corridor axis outside the door, then descend it governed
                return DockTransit(
                    s,
                    tick,
                    myPos,
                    myRot,
                    myVel,
                    angVel,
                    f,
                    doorW,
                    pstand,
                    eb,
                    baseRadius,
                    stats,
                    avoid,
                    angAccelPitch,
                    angAccelYaw,
                    angAccelRoll
                );
        }
    }

    // ALIGN phase (ApDockPhase 1): hold at the standoff point (throttle 0 = active brake) and
    // turn+roll onto the door. Promotes to CREEP once nose-on-door facing + roll settle within
    // tolerance; demotes back to TRANSIT on drift off the standoff point or an align timeout.
    private ShipInputState DockAlign(
        ShipSim s,
        uint tick,
        Vec3 myPos,
        Quat myRot,
        Vec3 angVel,
        DockFace f,
        Vec3 doorW,
        Vec3 pstand,
        ShipStats stats,
        float angAccelPitch,
        float angAccelYaw,
        float angAccelRoll
    )
    {
        Vec3 up = DockUpAxis(f, myRot);
        var input = AutoSteer.FaceAndRollAnticipated(
            myPos,
            myRot,
            angVel,
            doorW,
            up,
            stats.MaxRatePitchRad,
            stats.MaxRateYawRad,
            stats.MaxRateRollRad,
            angAccelPitch,
            angAccelYaw,
            angAccelRoll,
            ApDockRollGain,
            0f
        );

        // Facing = nose (local +Z) alignment with the direction to the door; roll error read from
        // the door up-axis in ship-local space (localUp.Y > 0 = right way up, |localUp.X| = roll off).
        Vec3 fwd = myRot.Rotate(new Vec3(0f, 0f, 1f)); // unit
        Vec3 toDoor = doorW - myPos;
        float td = toDoor.Length();
        float facingDot = td > 1e-4f ? (toDoor.X * fwd.X + toDoor.Y * fwd.Y + toDoor.Z * fwd.Z) / td : 1f;
        Vec3 localUp = myRot.Conjugate().Rotate(up);

        if (facingDot >= ApDockFacingDot && localUp.Y > 0f && MathF.Abs(localUp.X) < ApDockRollTol)
        {
            s.ApDockPhase = 2; // aligned — creep in
            s.ApDockPhaseTick = tick;
        }
        else if (
            (pstand - myPos).LengthSquared() > (2f * ApDockCapture) * (2f * ApDockCapture)
            || tick - s.ApDockPhaseTick > ApDockAlignTimeout
        )
        {
            s.ApDockPhase = 0; // drifted off the standoff point or stuck oscillating — re-approach
            s.ApDockPhaseTick = tick;
        }
        return input;
    }

    // CREEP phase (ApDockPhase 2): slow throttle down the corridor; the collision-pass dock
    // trigger ends the run. Demotes back to TRANSIT on falling out of the corridor, facing away,
    // drifting, or a creep timeout.
    private ShipInputState DockCreep(
        ShipSim s,
        uint tick,
        Vec3 myPos,
        Quat myRot,
        Vec3 angVel,
        DockFace f,
        Vec3 doorW,
        ShipStats stats,
        float angAccelPitch,
        float angAccelYaw,
        float angAccelRoll
    )
    {
        Vec3 up = DockUpAxis(f, myRot);
        // Aim PAST the plane (doorW + Normal*DockFaceDepth) so the aim direction never degenerates
        // as the nose reaches the door — the ship keeps a valid heading right up to the trigger.
        Vec3 creepAim = doorW + f.Normal * World.DockFaceDepth;
        var input = AutoSteer.FaceAndRollAnticipated(
            myPos,
            myRot,
            angVel,
            creepAim,
            up,
            stats.MaxRatePitchRad,
            stats.MaxRateYawRad,
            stats.MaxRateRollRad,
            angAccelPitch,
            angAccelYaw,
            angAccelRoll,
            ApDockRollGain,
            ApDockCreepThrottle
        );

        Vec3 fwd = myRot.Rotate(new Vec3(0f, 0f, 1f));
        Vec3 toAim = creepAim - myPos;
        float ta = toAim.Length();
        float facingDot = ta > 1e-4f ? (toAim.X * fwd.X + toAim.Y * fwd.Y + toAim.Z * fwd.Z) / ta : 1f;

        // Lateral offset from the door's corridor axis (project ship->door onto the U/V plane).
        Vec3 rel = myPos - doorW;
        float alongN = rel.X * f.Normal.X + rel.Y * f.Normal.Y + rel.Z * f.Normal.Z;
        Vec3 lateral = rel - f.Normal * alongN;
        float latU = MathF.Abs(lateral.X * f.U.X + lateral.Y * f.U.Y + lateral.Z * f.U.Z);
        float latV = MathF.Abs(lateral.X * f.V.X + lateral.Y * f.V.Y + lateral.Z * f.V.Z);
        bool outsideCorridor = latU > f.Eu + World.ShipRadius || latV > f.Ev + World.ShipRadius;

        if (
            outsideCorridor
            || facingDot < ApDockCreepFacingDot
            || (doorW - myPos).Length() > 2f * ApDockStandoff
            || tick - s.ApDockPhaseTick > ApDockCreepTimeout
        )
        {
            s.ApDockPhase = 0; // fell out of the corridor / faced away / drifted / timed out — re-approach
            s.ApDockPhaseTick = tick;
        }
        return input;
    }

    // TRANSIT phase (ApDockPhase 0, the default): acquire the corridor axis outside the door, then
    // descend it governed. Two-stage: OFF the axis, fly/detour to an outer axis point; ON the axis,
    // governed descent to the standoff point. Promotes to ALIGN once captured (close + settled).
    private ShipInputState DockTransit(
        ShipSim s,
        uint tick,
        Vec3 myPos,
        Quat myRot,
        Vec3 myVel,
        Vec3 angVel,
        DockFace f,
        Vec3 doorW,
        Vec3 pstand,
        World.BaseSite eb,
        float baseRadius,
        ShipStats stats,
        Func<Vec3, Vec3, Vec3> avoid,
        float angAccelPitch,
        float angAccelYaw,
        float angAccelRoll
    )
    {
        // Two-stage transit. The standoff point can sit INSIDE the padded base sphere (a
        // recessed door pocket — true for the stock base), so a direct bang-bang run at it
        // flaps the blocked test on any lateral drift and hands the terminal approach over
        // tangentially, sliding the ship sideways through the dock trigger before it ever
        // aligns. Instead:
        //  - OFF the corridor axis: fly to an outer axis point (`ApDockOuterStandoff` out —
        //    beyond the padded sphere, so the LOS geometry has real margin), detouring around
        //    the clearance ring while the straight line is hull-blocked.
        //  - ON the axis: governed descent to the standoff point — speed-command the highest
        //    arrestable speed for the room that remains (capped), FaceAndRoll pre-aligning
        //    nose and roll on the door. Overshoot is impossible by construction: at every
        //    tick the commanded speed can be arrested inside the remaining distance.
        Vec3 relT = myPos - doorW;
        float alongT = relT.X * f.Normal.X + relT.Y * f.Normal.Y + relT.Z * f.Normal.Z;
        Vec3 latT = relT - f.Normal * alongT;
        float gap = -alongT; // distance OUTSIDE the door plane (negative = past/inside it)
        // "On the corridor axis" must never be LOOSER than the capture sphere the promotion test at the
        // bottom uses (ApDockCapture around the standoff point). The descent aims at the door plane, so
        // a run begun from further off-axis than the capture radius still has that much lateral error at
        // the standoff point and can never promote — it just rides the corridor down and slides through
        // the dock trigger still in Transit, skipping Align/Creep entirely. The door half-extents are
        // the other bound, and taking the MAX of them made a strongly rectangular door (the stock
        // garrison authors ~32x12 ones) count a ship 44 u off its SHORT axis as "on the axis", which is
        // exactly that dead zone. Off-axis instead falls through to the outer-axis-point approach below,
        // which converges the lateral error to ~0 before the descent starts.
        float axisSlop = MathF.Min(MathF.Max(f.Eu, f.Ev) + ApDockAxisSlop, ApDockCapture);
        bool onAxis = gap > ApDockStandoff * 0.8f && latT.Length() < axisSlop;

        ShipInputState input;
        if (onAxis)
        {
            // Aim at the door plane (not the standoff point) so the heading stays defined
            // through the stop; the arrest-governed throttle is what actually parks the ship
            // at the standoff point. No avoidance delegate — the corridor is base clearance.
            float distP = (pstand - myPos).Length();
            float vAllow = AutoSteer.MaxArrestableSpeed(
                MathF.Max(0f, distP - ApDockDescentMargin),
                stats.MaxSpeed,
                AccelNow(s),
                stats.BackMult
            );
            float throttle = MathF.Min(ApDockDescentMaxThrottle, vAllow / stats.MaxSpeed);
            // Turn first, then thrust: a slow-turning hull (Bomber, Devastator) enters the corridor
            // side-on and would otherwise drive straight out of its far side before the nose comes round.
            if (!NoseWithin(myRot, doorW - myPos, ApDockThrustFacingDot))
                throttle = 0f;
            input = AutoSteer.FaceAndRollAnticipated(
                myPos,
                myRot,
                angVel,
                doorW,
                DockUpAxis(f, myRot),
                stats.MaxRatePitchRad,
                stats.MaxRateYawRad,
                stats.MaxRateRollRad,
                angAccelPitch,
                angAccelYaw,
                angAccelRoll,
                ApDockRollGain,
                throttle
            );
        }
        else
        {
            Vec3 goal = doorW - f.Normal * ApDockOuterStandoff;
            float sphereR = baseRadius + ApDockHullMargin;
            if (AutoSteer.SegmentEntersSphere(myPos, goal, eb.Pos, sphereR, ApDockLosSlack))
            {
                // Goal is behind the base hull: steer a live-recomputed carrot around the
                // clearance ring instead of driving straight through the structure.
                float ring = baseRadius + ApDockClearance;
                Vec3 carrot = AutoSteer.OrbitWaypoint(
                    myPos,
                    goal,
                    eb.Pos,
                    ring,
                    ApDockDetourStepRad,
                    new Vec3(0f, 1f, 0f),
                    new Vec3(1f, 0f, 0f)
                );
                carrot = ClampInsideSector(carrot, s.SectorId); // bases hug the sector edge — keep the arc off the eroding boundary
                // Speed governor on the arc: command the highest speed the brake model can
                // still arrest within the straight-line (<= actual arc) distance to the goal,
                // so however late on the arc LOS clears, the handoff never carries more speed
                // than the room that remains can stop. (A threshold cut — "brake once inside
                // the envelope" — fires when the envelope is already reached, i.e. by
                // construction too late, and overshoots the goal.)
                float distToGoal = (goal - myPos).Length();
                float vAllow = AutoSteer.MaxArrestableSpeed(
                    MathF.Max(0f, distToGoal - ApBrakeMargin),
                    stats.MaxSpeed,
                    AccelNow(s),
                    stats.BackMult
                );
                float throttle = MathF.Min(1f, vAllow / stats.MaxSpeed);
                input = AutoSteer.SteerToPoint(myPos, myRot, carrot, PigTurnGain, throttle, avoid);
            }
            else
            {
                // Clear line to the axis point: physics-braked approach (avoidance included).
                input = AutoSteer.ApproachPoint(
                    myPos,
                    myRot,
                    myVel,
                    goal,
                    0f,
                    stats.MaxSpeed,
                    AccelNow(s),
                    stats.BackMult,
                    PigTurnGain,
                    ApBrakeMargin,
                    avoid
                );
                // ApproachPoint thrusts up to ~72 deg off target, which makes a slow turner orbit the
                // axis point. Measured against the direction it actually steers (avoidance included), so
                // a ship bending around a rock keeps its thrust.
                if (!NoseWithin(myRot, avoid(myPos, NormalizeOr(goal - myPos, f.Normal)), ApDockThrustFacingDot))
                    input.Thrust = 0f;
            }
        }

        if (
            (pstand - myPos).LengthSquared() <= ApDockCapture * ApDockCapture
            && myVel.LengthSquared() < ApDockCaptureSpeedSq
        )
        {
            s.ApDockPhase = 1; // arrived + settled at the standoff point — align to the door
            s.ApDockPhaseTick = tick;
        }
        return input;
    }

    // Is the ship's nose within the cone (given as a cosine) around `dir`? A zero `dir` counts as facing.
    private static bool NoseWithin(Quat rot, Vec3 dir, float minDot)
    {
        Vec3 nose = rot.Rotate(new Vec3(0f, 0f, 1f));
        return Dot(nose, NormalizeOr(dir, nose)) >= minDot;
    }

    // Pick (once per engagement, then sticky) which docking door to use: argmin over |P - pstand_i|
    // plus a half-ring detour penalty when the straight line to that standoff point is blocked by the
    // base sphere, so a reachable door beats a nearer one hidden behind the hull. Stock content is
    // multi-door (the garrison authors two, on opposing faces), so this really does choose.
    private int SelectDockDoor(ShipSim s, World.BaseSite eb, DockFace[] faces)
    {
        if (s.ApDockDoor >= 0 && s.ApDockDoor < faces.Length)
            return s.ApDockDoor; // already chosen — keep it for the whole engagement

        // A restricted hull (launch-station-classes) may only enter through the base's LARGEST
        // door — the collision pass keeps every other door solid for it, so steering at a nearer
        // side door would just bounce. Pin the choice before the argmin.
        int forced = DockRules.AllowedFace(
            LaunchClassMaskFor(s.IsPod ? GameContent.PodClassId : s.Class),
            World.BaseLargestDockFaceOf(eb.BaseTypeId)
        );
        if (forced >= 0 && forced < faces.Length)
        {
            s.ApDockDoor = forced;
            return forced;
        }

        Vec3 myPos = s.State.Pos;
        float baseRadius = World.BaseRadiusOf(eb.BaseTypeId); // per-type — eb may be a non-garrison base
        float sphereR = baseRadius + ApDockHullMargin;
        float detourPenalty = MathF.PI * (baseRadius + ApDockClearance); // ~half-ring arc cost
        int best = 0;
        float bestCost = float.MaxValue;
        for (int i = 0; i < faces.Length; i++)
        {
            Vec3 doorW = eb.Pos + faces[i].Center;
            Vec3 pstand = doorW - faces[i].Normal * ApDockStandoff;
            float cost = (pstand - myPos).Length();
            if (AutoSteer.SegmentEntersSphere(myPos, pstand, eb.Pos, sphereR, ApDockLosSlack))
                cost += detourPenalty;
            if (cost < bestCost)
            {
                bestCost = cost;
                best = i;
            }
        }
        s.ApDockDoor = best;
        return best;
    }

    // The door's "up" axis for roll alignment: whichever in-plane axis (U or V) is more aligned with
    // world +Y (tie -> V), sign-flipped toward the ship's current up so FaceAndRoll rolls the short way.
    private static Vec3 DockUpAxis(DockFace f, Quat shipRot)
    {
        // dot(axis, worldY) is just the axis's Y component (U/V are unit).
        Vec3 axis = MathF.Abs(f.U.Y) > MathF.Abs(f.V.Y) ? f.U : f.V; // strict > ⇒ tie falls to V
        Vec3 shipUp = shipRot.Rotate(new Vec3(0f, 1f, 0f));
        float d = axis.X * shipUp.X + axis.Y * shipUp.Y + axis.Z * shipUp.Z;
        return d >= 0f ? axis : axis * -1f;
    }

    // Clamp a point to stay inside the sector's sphere (origin-centered — the boundary-erosion pass
    // damages by `Pos.Length() - SectorRadius`), leaving a 30 u margin off the eroding boundary. Used to
    // keep the detour carrot from routing an edge-hugging base's arc out into the boundary hazard.
    private Vec3 ClampInsideSector(Vec3 p, uint sector)
    {
        float limit = World.SectorRadius(sector) - 30f;
        if (limit <= 0f)
            return p;
        float len = p.Length();
        return len > limit ? p * (limit / len) : p;
    }

    // Arrival test shared by the point-destination autopilot kinds: within `band` of the point AND
    // nearly stopped (speed < 2 u/s) so the ship has actually settled, not just passed through.
    private static bool Arrived(Vec3 pos, Vec3 vel, Vec3 point, float band) =>
        (point - pos).LengthSquared() <= band * band && vel.LengthSquared() < 4f;

    // Dispatch a ship that reached 0 health: a pod just vanishes (player pod -> respawn
    // scheduled; PIG pod -> slot freed), a PIG combat drone ejects a PIG pod, a player combat
    // ship ejects a player-flown escape pod. All deferred (collected in _toRemove/_toAdd).
    private void ResolveDeath(ShipSim s, uint tick)
    {
        s.ApEngaged = false; // autopilot never survives the ship it was flying
        if (s.IsStress)
        {
            if (Stress!.Ordnance)
                DropSalvage(s, tick);
            _toRemove.Add(s); // no pod
            return;
        }
        ScoreDeath(s, tick); // one scoring seam for every death form (Simulation.Scoring.cs)
        // Wreck salvage: scatter what the hull still carried BEFORE the kind dispatch, so the escape
        // pod MakePod builds from this same wreck inherits nothing. Combat hulls only (a pod/miner/
        // constructor carries no loadout worth dropping), and only during a live match — teardown
        // deaths must not litter the next one.
        if (Phase == PhaseActive && !s.IsPod && s.Kind == ShipKind.Combat && (!s.IsPig || _salvageCfg.DropFromDrones))
            DropSalvage(s, tick);
        if (s.IsMiner)
            KillMiner(s, tick); // slot dies with the drone — no pod, repurchase only
        else if (s.Kind is ShipKind.Constructor or ShipKind.Carrier)
            KillConstructor(s, tick); // slot dies with the drone — no pod, repurchase only
        else if (s.IsPod)
            KillPod(s, tick);
        else if (s.IsPig)
            KillPigCombat(s, tick);
        else
            EjectPlayerPod(s, tick);
    }

    // A player combat ship died: replace it with a player-flown escape pod at the wreck,
    // flung clear on a random high-speed tumbling trajectory (decays via drag). The client
    // keeps flying — its controlled ship flips to the pod (the hub re-sends YouAre).
    private void EjectPlayerPod(ShipSim dead, uint tick)
    {
        _toRemove.Add(dead); // ShipGone -> client plays the death FX
        var pod = MakePod(dead, tick);
        pod.OwnerClientId = dead.OwnerClientId;
        if (dead.OwnerClientId >= 0)
            _byClient[dead.OwnerClientId] = pod; // client now flies the pod
        _docked.Remove(dead.OwnerClientId);
        _toAdd.Add(pod);
        // The CREW punches out too — one pod each, at the same wreck, owned by the gunner. This must
        // run here and not in ApplyStructural: the seats are still bound to this hull right now, and
        // the release seam that unbinds them only runs once the removal is applied.
        EjectCrewPods(dead, tick); // Simulation.Crew.cs
    }

    // Build an escape pod ShipSim at a wreck's pose, inheriting team/owner with a random
    // eject impulse + tumble. Shared by player (EjectPlayerPod) and PIG (KillPigCombat) death.
    // The kill-credit stamp (LastHitByClient/LastHitTick) is deliberately NOT carried over: the pod
    // is a fresh hull that must be shot down on its own to score a D, so whoever killed the combat
    // ship does not automatically inherit credit for the pod as well.
    private ShipSim MakePod(ShipSim dead, uint tick)
    {
        Vec3 dir = RandomUnitVec();
        Vec3 spin = RandomUnitVec();
        var pod = new ShipSim
        {
            ShipId = _nextShipId++,
            OwnerClientId = -1,
            Team = dead.Team,
            Class = dead.Class,
            SectorId = dead.SectorId,
            Kind = ShipKind.Pod,
            IsPig = dead.IsPig,
            Alive = true,
            LastInputTick = tick,
            PodEndTick = _mech.PodLifetimeSeconds > 0f ? tick + SecondsToTicks(_mech.PodLifetimeSeconds) : 0,
            State = new ShipState
            {
                Pos = dead.State.Pos,
                Vel = dead.State.Vel + dir * PodEjectSpeed,
                Rot = dead.State.Rot,
                AngVel = spin * PodEjectSpin,
                AbPower = 0f,
            },
        };
        // The Pod def's equipment (none — it has no slots): no shield, no booster, the Pod def's own
        // signature bias and flight profile. Its pools are the Pod def's too — empty (no energy, no
        // magazine, no packs: the wreck's hold never rides the pod).
        ApplyEquipment(pod, null);
        pod.Health = HullFor(pod);
        pod.State.Mass = pod.Stats.Mass;
        pod.State.Fuel = pod.Stats.MaxFuel; // 0 today; content-driven if pods ever get boost
        pod.Shield = ShieldCapacityFor(pod); // 0: the pod def carries no shield part
        FillPools(pod);
        return pod;
    }

    // A pod resolved by reaching 0 health: a player pod returns its owner to the spawn menu; a
    // PIG pod frees its slot. Pods never eject pods.
    private void KillPod(ShipSim pod, uint tick)
    {
        _toRemove.Add(pod);
        if (pod.IsPig)
            FreePigPodSlot(pod, 0u, tick); // destroyed: slot rejoins the next squad wave
        else if (pod.OwnerClientId >= 0)
            ClearClientShip(pod.OwnerClientId); // player: wait for a manual relaunch (spawn menu)
    }

    // A ship/pod reached its OWN base (voluntary dock, pod flew home, rearm run, or rescue): a clean
    // resolution — no pod ejection. A player is returned to the spawn menu and relaunches on
    // demand (no auto-respawn); a PIG pod or a PIG drone home to rearm frees its slot with an
    // immediate respawn so a fresh, fully-stocked drone rejoins the wave.
    private void DockShip(ShipSim s, uint tick)
    {
        s.ApEngaged = false; // arriving home ends any autopilot leg
        // Dock refund (D7): a voluntary dock returns the paid cost, so dock→relaunch is a net-free full
        // rearm/repair but for the priced rounds it used (WriteOffSpent). Only real player hulls that actually paid (PaidCost>0)
        // refund — pods never inherit PaidCost via MakePod and PIGs pay nothing, so death refunds
        // nothing. Capped at exactly what was paid (zeroed after) → no exploit.
        if (!s.IsPod && !s.IsPig && s.OwnerClientId >= 0 && s.PaidCost > 0)
        {
            Wallets.Refund(s.OwnerClientId, s.Team, s.PaidCost, Math.Min(s.PaidFromWallet, s.PaidCost));
            s.PaidCost = s.PaidFromWallet = 0;
        }
        if (!s.IsPod && !s.IsPig && s.OwnerClientId >= 0)
            RememberDocked(s);
        // Clean exit (flew home / rescued) — the client despawns it silently, no death blast.
        s.GoneReason = GoneClean;
        _toRemove.Add(s);
        // EVERY AI drone frees its slot for an immediate relaunch: a PIG pod that flew home, and a PIG
        // combat drone back from a rearm run (PigKindRearm) — the relaunch is a fresh hull with full
        // pools. The bomber slot takes its relaunch cooldown instead (FreePigPodSlot). (A combat drone
        // docking used to leave slot.Ship pointing at a removed hull.)
        if (s.IsPig)
            FreePigPodSlot(s, tick + 1u, tick);
        else if (s.OwnerClientId >= 0)
            ClearClientShip(s.OwnerClientId); // player: wait for a manual relaunch (spawn menu)
    }

    // A player lost their live ship (docked safely, or their escape pod was destroyed). Drop the
    // ship binding so the client's spawn menu reopens, but DON'T schedule a respawn: the player
    // chooses when (and which class) to relaunch by sending MsgSpawn. Replaces the old timed
    // auto-respawn so a dock no longer flings you straight back out.
    private void ClearClientShip(int clientId)
    {
        _byClient.Remove(clientId);
        _clientRespawn.Remove(clientId);
    }

    // Remove a ship from the world immediately (used at join-drain time, before the step's
    // passes iterate _order). Emits a ShipGone via Events.Deaths with `reason` (a blast by default).
    private void RemoveShipNow(ShipSim s, byte reason = GoneDestroyed)
    {
        ReleaseCrewOfShip(s); // riding gunners go back to the hangar (Simulation.Crew.cs)
        _ships.Remove(s.ShipId);
        _order.Remove(s);
        Events.Deaths.Add((s.ShipId, reason));
        if (HasLoadoutRow(s))
            Events.LoadoutsChanged = true; // MsgShipLoadout table shrinks — reconcile-by-omission
    }

    // Reap held orphans whose reconnect window has elapsed: the player never came back, so the
    // ship is removed exactly as a leave would (ShipGone emitted) and its slot cleared. Runs on
    // the sim thread right after DrainQueues; collect-then-remove to avoid mutating mid-enumerate.
    private void ExpireHeldOrphans(uint tick)
    {
        if (_heldOrphans.Count == 0)
            return;
        List<string>? due = null;
        foreach (var kv in _heldOrphans)
            if (tick >= kv.Value.expiryTick)
                (due ??= new()).Add(kv.Key);
        if (due == null)
            return;
        foreach (var token in due)
        {
            var orphan = _heldOrphans[token];
            _heldOrphans.Remove(token);
            // As with a clean leave, a crewed hull whose captain never came back is HANDED OVER to
            // its lowest-slot gunner instead of removed (Simulation.Crew.cs). A reclaim inside the
            // window still wins — this only runs once the grace has run out.
            if (_byClient.Remove(orphan.oldClientId, out var ship) && !TryPromoteGunner(ship, orphan.oldClientId))
                RemoveShipNow(ship);
            _clientInfo.Remove(orphan.oldClientId);
            _clientRespawn.Remove(orphan.oldClientId);
            LeaveSide(orphan.oldClientId);
        }
    }

    // Apply the structural changes collected during a pass: remove dead/docked ships (each a
    // ShipGone) and add freshly-ejected pods. O(removed × n) on _order — deaths are rare.
    private void ApplyStructural()
    {
        if (_toRemove.Count > 0)
        {
            foreach (var s in _toRemove)
            {
                // Dock, death (the wreck, before its pod is added), leave, orphan expiry — every way
                // a crewed hull leaves the world funnels here. A clean DOCK keeps the crew seated
                // (the record goes back to "joinable" under the captain's key); every other exit
                // dissolves it. The gunners' escape pods were already spawned by EjectPlayerPod,
                // which also vacated their seats, so a death finds the stations empty here.
                if (s.GoneReason == GoneClean && s.Crew is not null)
                    UnbindCrewOfShip(s); // Simulation.Crew.cs
                else
                    ReleaseCrewOfShip(s); // Simulation.Crew.cs
                _ships.Remove(s.ShipId);
                _order.Remove(s);
                Events.Deaths.Add((s.ShipId, s.GoneReason));
                if (HasLoadoutRow(s))
                    Events.LoadoutsChanged = true; // MsgShipLoadout table shrinks — reconcile-by-omission
            }
            _toRemove.Clear();
        }
        if (_toAdd.Count > 0)
        {
            foreach (var s in _toAdd)
            {
                _ships[s.ShipId] = s;
                _order.Add(s);
            }
            _toAdd.Clear();
        }
    }

    // A uniformly-distributed unit vector (server-only RNG; baked into the spawned pod state).
    private Vec3 RandomUnitVec()
    {
        float z = (float)(_rng.NextDouble() * 2.0 - 1.0);
        float phi = (float)(_rng.NextDouble() * 2.0 * Math.PI);
        float r = MathF.Sqrt(MathF.Max(0f, 1f - z * z));
        return new Vec3(r * MathF.Cos(phi), r * MathF.Sin(phi), z);
    }
}
