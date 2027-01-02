// =====================================================================
//  Defs.cs — RUNTIME CONTENT TYPES (ships, weapons, bases, world)
//
//  These are the record types for the game's authored content: per-class flight stats,
//  weapon stats, base stats, world-scale knobs, and the HARDPOINT geometry (engine-nozzle /
//  weapon-muzzle / nav-light / docking offsets) the client renders from. They live in the
//  shared library so the native sim server and the Godot client compile the SAME types.
//
//  The VALUES are NOT here: all content is authored in the server's YAML content bundle and
//  loaded at boot (server/Content/ContentLoader), then SENT to the client over the wire
//  (Protocol.MsgDefs) — there is no compile-time content in code (and no client fallback). This
//  file holds only the type definitions plus a few stable content IDENTIFIERS the engine branches
//  on (GameContent below).
//
//  Determinism: every flight number is authored once (in YAML) and reaches both sides as the same
//  ShipClassDef; the server's authority and the client's prediction both derive ShipStats from it
//  via ShipStats.FromDef, so they integrate bit-identically by construction. The client keeps NO
//  compile-time tuning fallback: until the MsgDefs frame arrives it guards rather than flying.
// =====================================================================

using System.Collections.Generic;
using StellarAllegiance.Shared.Net;

namespace StellarAllegiance.Shared
{
    // A mount point on a ship/base, in LOCAL space. Carries everything a loader needs to attach a
    // weapon muzzle, engine nozzle, light, turret or docking marker without any hard-coded offsets.
    // Declaration order fixes the byte values, so it is APPEND-ONLY (the wire encodes Kind as a byte).
    public enum HardpointKind : byte
    {
        Weapon, // a gun muzzle; WeaponId names which WeaponDef fires from here
        MainEngine, // primary thruster nozzle (engine glow + team trail anchor)
        Booster, // afterburner / secondary nozzle
        Thruster, // maneuvering thruster (RCS-style; cosmetic for now)
        Turret, // a CREW-SERVED gun station: WeaponId names the gun a riding gunner mans. Its Dir

        // is the station's ZENITH (outward normal); the gunner aims freely inside the hemisphere
        // around it (TurretAim — the one shared arc rule). An UNAUTHORED mesh HP_Turret node stays
        // a marker (NoWeapon + NonMountable) — a real station must be authored in hulls.yaml.
        Light, // a blinking nav light
        DockingEntrance, // where a ship docks in (marker only)
        DockingExit, // where a ship spawns back out (marker only)
        Cockpit, // eye point for the first-person camera (client-only; the sim never reads it)
    }

    // What weapon category a Weapon (or Turret) hardpoint accepts in the hangar. Resolved
    // server-side at projection (authored `mount:` in hulls.yaml, else derived from the bound
    // weapon: rack -> Missile, gun -> Gun; an UNAUTHORED empty mesh mount -> NonMountable; an
    // authored Turret station is always Gun) and streamed on the HardpointDef, so the hangar
    // filter and the server's ResolveLoadout gate read the SAME value.
    // Declaration order fixes the wire byte, so it is APPEND-ONLY.
    public enum WeaponMountKind : byte
    {
        Any, // unrestricted: accepts any hardpoint-mountable weapon (gun or missile rack)
        Gun, // guns (Bolt) only
        Missile, // missile racks only
        NonMountable, // not a loadout slot: accepts nothing, HIDDEN in the hangar. The default a
        // mesh HP_Weapon node gets when hulls.yaml doesn't author it — an empty,
        // ASSIGNABLE mount requires an authored entry (`mount: any|gun|missile`).
    }

    // Off* is the local offset from the hull origin; Dir* is the local forward (e.g. +Z
    // muzzle, −Z nozzle in this codebase's +Z-forward convention). WeaponId/Mount are meaningful
    // for Kind == Weapon (a barrel the pilot fires) and Kind == Turret (a crew-served station a
    // gunner mans); every other kind carries the inert placeholders 0 / Any.
    [WireRecord]
    public sealed partial class HardpointDef
    {
        // Sentinel WeaponId for an EMPTY weapon mount (exists on the hull, fires nothing,
        // assignable via loadout). Never resolves in WeaponDefs, so every TryGetValue-guarded
        // consumer skips it. 0 cannot mean "empty" — weapon-id 0 is a real weapon.
        public const uint NoWeapon = uint.MaxValue;

        public HardpointKind Kind;
        public byte Index; // disambiguates multiples of one kind (e.g. two Boosters)
        public float OffX,
            OffY,
            OffZ;
        public float DirX,
            DirY,
            DirZ;
        public uint WeaponId; // Weapon + Turret hardpoints; NoWeapon = empty mount/marker; 0 otherwise
        public WeaponMountKind Mount; // Weapon + Turret hardpoints; which weapon category fits here

        // Turret stations only (0 on every other kind): the "weight" of the mount — how fast the
        // gunner's look, and so the gun, may turn (rad/s). Authored per station in hulls.yaml
        // (`slew-deg`, default in TurretAim) and streamed because the CLIENT is the one that applies
        // it: turret aim is client-authoritative, the server only arc-clamps what it is sent.
        public float TurretSlewRad;

        // Turret stations only (0 on every other kind): visual size multiplier on the gun the client
        // draws here (`turret-size` in hulls.yaml, default 1). The barrel AND the visible start of its
        // bolts scale with it (client TurretBarrelView.LengthFor); the sim never reads it.
        public float TurretSize;

        // Weapon + Turret hardpoints: the part families this mount takes, one WeaponDef.FamilyBit each
        // (`accepts:` in hulls.yaml). 0 = no restriction: anything of the right category fits.
        public uint AcceptMask;

        // THE mount rule. Everything that puts a weapon on a mount asks here, so the hangar never offers what
        // the server would refuse: the hangar, the spawn loadout, turret stations, salvage pickup and the
        // content validator. The part must be of the mount's category, and of a family the mount takes.
        // Dispensers never mount (they ride cargo), and a NonMountable mount takes nothing.
        public bool Takes(WeaponDef w) =>
            (w.Kind.IsGun() || w.Kind == WeaponKind.Missile)
            && Mount switch
            {
                WeaponMountKind.Gun => w.Kind.IsGun(),
                WeaponMountKind.Missile => w.Kind == WeaponKind.Missile,
                WeaponMountKind.NonMountable => false,
                _ => true,
            }
            && (AcceptMask == 0 || (AcceptMask & w.FamilyBit) != 0);
    }

    // One per ship class. ClassId is a raw byte (independent of the ShipClass enum) so new
    // hulls are data-only additions. The flight block is the authoring schema from
    // ShipStats (the "nine knobs + afterburner"); both sides derive thrust/torques/drag
    // from these identical f32s.
    [WireRecord]
    public sealed partial class ShipClassDef
    {
        public byte ClassId;
        public string Name = "";

        // Presentation flavor authored per-hull (streamed, not baked): the hangar's icon glyph,
        // role tag, and blurb. Empty = the client falls back to a generic cosmetic default.
        public string Glyph = "";
        public string Role = "";
        public string Description = "";

        // GLB the client loads for this hull (res://assets/ships/<ModelName>.glb). Empty = the
        // procedural placeholder silhouette. Authored, so a new hull ships its own mesh patchless.
        public string ModelName = "";

        // Longest local axis (world units) the loaded hull is uniform-scaled to — the silhouette
        // length the client normalizes the GLB to and sizes the engine glow / loadout camera off.
        public float ModelLength;

        // --- authoring schema (mirrors FlightModel.ShipStats authored block) ---
        public float Mass;
        public float MaxSpeed;
        public float Accel;
        public float RateYawDeg,
            RatePitchDeg,
            RateRollDeg;
        public float DriftYawDeg,
            DriftPitchDeg;
        public float SideMult,
            BackMult;

        // The afterburner's tank (IGC maxFuel): > 0 exactly when the hull has an afterburner slot.
        // The boost itself (AbThrust / on-off rates / FuelDrain) comes from the EQUIPPED afterburner
        // part (EquipmentDef) via ShipStats.FromDef(hull, afterburner); the shield likewise comes from
        // the equipped shield part. 0 recharge = dock-only (relaunch refills) — the stock value everywhere.
        public float MaxFuel;
        public float AbFuelRecharge;

        public float MaxHull; // starting/spawn hull

        // How far this ship sees on radar (server Scanner): ScannerRange ahead and to the sides, a quarter of it
        // straight behind, hidden by asteroids. RadarSignature scales every viewer's range against THIS ship
        // (0 authored -> 1.0 resolved at projection, never streamed as 0).
        public float ScannerRange;
        public float RadarSignature;

        // Additive radar-signature bias of the HULL alone (Hull.Signature), in RadarSignature units
        // (default 0 = neutral). The server adds each mounted part's own; the hangar shows the sum.
        public float SignatureBias;

        // What the time a missile needs to lock onto this hull is multiplied by (0 authored -> 1 at projection).
        public float Ecm;

        public int Cost; // credits to build this hull (Buildable.Price); default 0 = free
        public float PayloadCapacity; // payload budget: mounted weapon Mass + cargo hold; 0 = no hold
        public float OreCapacity; // mining ore hold (He3 units) a miner fills + offloads; 0 = not a miner. Streamed in Protocol.BuildDefs (after PayloadCapacity).
        public int OrderTimeSeconds; // miner production delay: seconds from ORDERING this hull to it launching (constructor-Producing analogue); 0 = instant. Streamed after OreCapacity.
        public uint FactionId; // reserved (per-team content); default 0
        public List<HardpointDef> Hardpoints = new();

        // Default consumable hold this hull spawns with (authored order). The hangar seeds its
        // stepper counts from this; MsgSpawn rides the chosen counts back to the server.
        public List<CargoLoadDef> DefaultCargo = new();
        public bool IsConstructor; // v37: a constructor drone chassis (builds bases); streamed so the hangar can hide the chassis. Projected from HullAbility.IsBuilder.

        // Techs (indices into the streamed tech catalog) a team must own before this hull may be
        // built — mirrors WeaponDef.RequiredTechIdx. Server-authoritative gating lives in
        // BuildableResolver; this is streamed purely so the hangar's locked hull card + the Research
        // UNLOCKS list can NAME the gate ("REQUIRES SUPREMACY FIELDED") instead of a bare boolean.
        // Streamed at the tail of the ship block in Protocol.BuildDefs (v43).
        public ushort[] RequiredTechIdx = System.Array.Empty<ushort>();

        // Station-class launch/dock restriction (2026-07-21): one bit per allowed station class
        // (1 << StationClassId). 0 = unrestricted (launch from / dock at any friendly base). A
        // restricted hull may only launch from bases of a listed class, bounces off every other
        // friendly base like an enemy one, and docks only through the base's LARGEST door
        // (DockRules). Streamed LAST in the ship block.
        public ushort LaunchClassMask;

        // Cargo hold (2026-09-12, salvage): how many LOOSE items this hull can carry — spares and salvage
        // it flew over but could not equip (a gun with no free mount, rounds for a rack it doesn't
        // fly, a fuel pack with no tank, anything past the payload budget). One slot per part or per
        // consumable stack; slot contents cost NO payload (they are not equipped). 0 = no hold
        // (pod/miner/constructor): such a hull ricochets whatever it can't use. Streamed LAST in the
        // ship block (u8) after LaunchClassMask, mirrored by DefsApplier.
        [Wire(WireEnc.U8)]
        public int CargoCapacity;

        // ---- Equipment, energy and ammo (equipment PR), streamed after CargoCapacity ----------------
        // The energy pool energy guns (WeaponDef.EnergyPerShot) and the cloak draw from, and its
        // regen per second — IGC values, untranslated, scaled by the team MaxEnergy attribute. 0 =
        // no pool.
        public float MaxEnergy;
        public float EnergyRecharge;

        // The magazine shared by every ammo-costing gun (WeaponDef.AmmoPerShot); refilled at dock and
        // by ammo packs (CargoItemDef.AmmoPerCharge). 0 = no magazine.
        public ushort MaxAmmo;

        // Every EquipmentDef id this hull may carry (listed parts + their successor chains), SORTED
        // ascending so AllowsEquipment can binary-search. A slot exists only if some id of that
        // slot is here. u8 count (<= 255 entries, ContentValidator enforces).
        public ushort[] AllowedEquipment = System.Array.Empty<ushort>();

        // The part the hull launches with in each slot, indexed by slot byte (EquipmentDef.Slot*):
        // length 0 (a hull with no equipment slots) or EquipmentDef.SlotCount; NoEquipment = the slot
        // starts empty. Always buildable whenever the hull is (the projection's default rule);
        // research tier succession upgrades it at runtime.
        public ushort[] DefaultEquipment = System.Array.Empty<ushort>();

        // Paint layer the client blends over the hull GLB's base color
        // (res://assets/ships/paint/<Paint>.png, same UVs as the mesh), so two hulls can share one
        // ModelName. Empty = the mesh's own materials. Display only.
        public string Paint = "";

        // The gun the client draws at a MANNED turret station (res://assets/parts/<TurretModel>.glb),
        // sized per station by HardpointDef.TurretSize. Empty = a hull without stations. Display only.
        public string TurretModel = "";

        // How slowly this hull ripcords (WorldRipcordTuning.DelaySeconds): 1 = the world's base delay, 2 =
        // twice as long. 0 = it can't ripcord at all (HullAbility.NoRipcord — the interceptor and the escape pod).
        public float RipcordMult = 1f;

        // Energy this hull takes out of a probe it ripcords to (WeaponDef.ProbeRipcordEnergy). Bases need none, and a
        // ship pays WorldRipcordTuning.ShipEnergyPerCost times this.
        public float RipcordCost;

        // What kind of armor this hull has: an index into every WeaponDef.DamageVs row.
        public byte DefenseType = WeaponRules.PlainDefense;

        // HullRoles bits: which of the pilot's target keys pick this hull, and its part in the carrier rules.
        public byte Roles;

        // Which ModelPoses entry the client poses the hull GLB with. Empty = as modelled. Display only.
        public string ModelPose = "";

        // The room in this hull's missile rack, in WeaponDef.RoundSize units; 0 = a rack holds its own MagazineSize.
        public float MagazineCapacity;

        // How many full racks of its default missile the hull launches with in its hold, when nobody packed it.
        public byte SpareRacks;

        // The rounds a full rack of this kind holds on this hull.
        // At least one, however big it is, as in Allegiance (launchertypeigc.h GetAmount).
        public byte MagazineOf(WeaponDef rack) =>
            MagazineCapacity > 0f && rack.RoundSize > 0f
                ? (byte)System.Math.Clamp((int)(MagazineCapacity / rack.RoundSize), 1, 255)
                : rack.MagazineSize;

        // The missile the hull launches with unless its pilot picks another; NoWeapon = none.
        public uint DefaultRack =>
            Hardpoints.Find(h =>
                h is { Kind: HardpointKind.Weapon, Mount: WeaponMountKind.Missile } && h.WeaponId != HardpointDef.NoWeapon
            )
                is { } h
                ? h.WeaponId
                : HardpointDef.NoWeapon;

        // The families in the hull's own `accepts` list, one WeaponDef.FamilyBit each. Mounts have their own
        // (HardpointDef.AcceptMask); this one is for what is carried in the hold: TakesDispenser.
        public uint AcceptMask;

        // Can this hull carry the cargo a dispenser (chaff / mine / probe) deploys? Unlike a mount, every hull takes
        // one with no family, and one with a family needs a hull that lists it.
        public bool TakesDispenser(WeaponDef w) => w.FamilyBit == 0 || (AcceptMask & w.FamilyBit) != 0;

        // The model that takes this one's place once the team can build it (Simulation.BestHullOf); -1 = none.
        public short SuccessorClassId = -1;
        public const int MaxSuccessors = 8; // the validator refuses a longer chain, and so a loop

        // The default part in `slot`, or EquipmentDef.NoEquipment (no default / no such slot).
        public ushort DefaultEquipmentFor(byte slot) =>
            slot < DefaultEquipment.Length ? DefaultEquipment[slot] : EquipmentDef.NoEquipment;

        // Whether this hull may carry equipment `id` (AllowedEquipment is sorted).
        public bool AllowsEquipment(ushort id) => System.Array.BinarySearch(AllowedEquipment, id) >= 0;
    }

    // ShipClassDef.Roles bits, from the hull's authored abilities.
    public static class HullRoles
    {
        public const byte Fighter = 1; // HullAbility.IsFighter: everything but capital ships, bombers included
        public const byte ThreatToStation = 2; // HullAbility.ThreatToStation: bombers and base-killing capitals
        public const byte Carrier = 4; // HullAbility.IsCarrier: has a flight bay other ships land in (ShipBay)
        public const byte LandsOnCarrier = 8; // HullAbility.CanLandOnCarrier
        public const byte RipcordTarget = 16; // HullAbility.IsRipcordTarget: every ship can ripcord to it
        public const byte LightRipcordTarget = 32; // HullAbility.IsLightRipcordTarget: only the light ships below can
        public const byte LightRipcord = 64; // HullAbility.CanLightRipcord
        public const byte Capture = 128; // HullAbility.CanCapture: takes an enemy station by docking with its shield down

        // Can a ship with these roles ripcord to a ship with those? (Whether it can ripcord at all is RipcordMult.)
        public static bool CanRipcordTo(byte jumper, byte receiver) =>
            (receiver & RipcordTarget) != 0 || (receiver & LightRipcordTarget) != 0 && (jumper & LightRipcord) != 0;
    }

    // How a weapon behaves when fired. A byte (wire-safe) and APPEND-ONLY, like HardpointKind.
    public enum WeaponKind : byte
    {
        Bolt, // instant analytic ray-cast bolt
        Missile, // guided homing missile (projected from a Launcher + its missile expendable)
        Mine, // proximity mine dispenser (projected from a Launcher + its mine expendable)
        Chaff, // decoy dispenser (projected from a Launcher + its chaff expendable)
        Probe, // deployable sensor-buoy dispenser (projected from a Launcher + its probe expendable)
        Beam, // gun whose shot arrives at once: a straight ray, never moved by the ship's own speed. APPEND-ONLY, never reorder
    }

    public static class WeaponRules
    {
        // Guns share mounts, cadence, the ship's energy and ammo, turrets and salvage. Bolt and Beam differ only
        // in how a shot travels.
        public static bool IsGun(this WeaponKind kind) => kind is WeaponKind.Bolt or WeaponKind.Beam;

        // The defense type of a target that names none: every weapon does its plain damage to it.
        public const byte PlainDefense = byte.MaxValue;

        // What this weapon's damage is multiplied by against a target of this defense type: the damage table
        // (damage.yaml). 1 for a target or a weapon the table doesn't cover. A healing gun's repairs scale too.
        public static float Against(this WeaponDef w, byte defenseType) =>
            defenseType < w.DamageVs.Length ? w.DamageVs[defenseType] : 1f;

        // One hit on a shielded hull, as in Allegiance: the shield takes what it can, and what is left of the
        // damage goes on to the hull. Each layer has its own multiplier; a shield one of 0 stops the hit dead.
        // Only the charge above `down` stops anything (a ship's shield is down below a tenth of its strength),
        // but the whole hit comes off the shield, so fire on a shield that is down keeps it there.
        // Takes the damage out of `shield` and returns what the hull loses.
        public static float Hit(float damage, float vsShield, float vsHull, ref float shield, float down = 0f)
        {
            float onShield = damage * vsShield,
                useful = shield - down;
            if (useful > 0f)
            {
                if (onShield <= useful)
                {
                    shield -= onShield;
                    return 0f;
                }
                damage -= useful / vsShield;
            }
            shield = MathF.Max(0f, shield - onShield);
            return damage * vsHull;
        }

        // Would a hit of `damage` by this weapon destroy a ship with this much shield and hull left?
        public static bool Kills(
            this WeaponDef w,
            float damage,
            EquipmentDef? shieldPart,
            float shield,
            float shieldDown,
            ShipClassDef hull,
            float health
        ) => Hit(damage, w.VsShield(shieldPart), w.Against(hull.DefenseType), ref shield, shieldDown) >= health;

        // The multiplier against a ship's shield: the table's, times the weapon's own.
        public static float VsShield(this WeaponDef w, EquipmentDef? shieldPart) =>
            w.ShieldMult * w.Against(shieldPart?.DefenseType ?? PlainDefense);

        // What is left of a beam's damage (0..1) this far from the gun: all of it up to BeamFullRange, then evenly
        // less down to nothing at BeamRange. BeamView's shader dims the light by the same rule.
        public static float BeamPower(this WeaponDef w, float distance) =>
            distance <= w.BeamFullRange ? 1f
            : distance >= w.BeamRange ? 0f
            : (w.BeamRange - distance) / (w.BeamRange - w.BeamFullRange);

        // How a gun's shot moves: along its aim, carrying the shooter's own motion unless it ignores that.
        public static Vec3 ShotVelocity(this WeaponDef w, Vec3 dir, Vec3 shooterVel) =>
            w.IgnoreShipVelocity ? dir * w.ProjectileSpeed : dir * w.ProjectileSpeed + shooterVel;

        // The part of the shooter's motion its shots carry: what a lead computation measures the target against.
        public static Vec3 CarriedVelocity(this WeaponDef w, Vec3 shooterVel) => w.IgnoreShipVelocity ? default : shooterVel;

        // Does this gun's shot explode where it ends?
        public static bool Explodes(this WeaponDef w) => w.BlastRadius > 0f;

        // What is left (0..1) of an exploding shot's splash this far from it: all of it at a target's own surface,
        // nothing at the edge of the blast, as in Allegiance.
        public static float BlastLeft(float distance, float radius)
        {
            float left = 1f - distance / radius;
            return left <= 0f ? 0f
                : left >= 1f ? 1f
                : left * left;
        }

        // What this weapon's damage is multiplied by against an asteroid. Unlike Against, a weapon the table
        // doesn't cover does nothing: only a row that names rocks breaks them.
        public static float AgainstRock(this WeaponDef w, byte defenseType) =>
            defenseType < w.DamageVs.Length ? w.DamageVs[defenseType] : 0f;

        // Does the probe this dispenser drops have a gun?
        public static bool IsArmedProbe(this WeaponDef w) => w.Kind == WeaponKind.Probe && w.ProjectileSpeed > 0f;

        // How long a deployed probe lives, in sim ticks.
        public static uint ProbeLifeTicks(this WeaponDef w) =>
            (uint)System.MathF.Round(w.ProbeLifespanSec * FlightModel.TickRate);

        // How far a gun's shot gets, u (a bolt's own travel; its ship's speed comes on top).
        public static float Reach(this WeaponDef w) =>
            w.Kind == WeaponKind.Beam ? w.BeamRange : w.ProjectileSpeed * w.ProjectileLifeTicks * FlightModel.Dt;

        // The gun as a team with these range multipliers fires it (GameAttribute AmmoSpeed / EnergyLifespan):
        // ammo guns shoot faster bolts, energy guns longer-lived ones (a beam reaches further), and a gun that
        // uses neither gains nothing, as in Allegiance. A probe's gun counts as an ammo gun. Returns `w` itself
        // when nothing changes, so callers that boost every shot should cache the result.
        public static WeaponDef Boosted(this WeaponDef w, float ammoSpeed, float energyLifespan)
        {
            float speed = w.AmmoPerShot > 0 || w.IsArmedProbe() ? ammoSpeed : 1f;
            float life = w.EnergyPerShot > 0f ? energyLifespan : 1f;
            return speed == 1f && life == 1f ? w : w.WithRange(speed, life);
        }
    }

    // One kind of armor or shield (damage.yaml), for the words the hangar uses: see DamageWords.
    [WireRecord]
    public sealed partial class DefenseTypeDef
    {
        public string Name = ""; // on its own: "Heavy"
        public string Targets = ""; // in a sentence: "heavy ships"
        public string Group = ""; // all of its kind: "ships"; "" = only said by weapons that are good against it
        public bool Shield; // a ship's or a station's shield has it
        public bool Station; // a station's hull or shield has it
    }

    // What an armed probe shoots at (WeaponDef.ProbeTargets).
    [System.Flags]
    public enum ProbeTargets : byte
    {
        None = 0,
        Ships = 1,
        Missiles = 2,
        Bases = 4,
        OnlyItsTarget = 8, // nothing but what its layer had targeted when it was dropped
    }

    // The kinds of shot a gun can draw. Values are wire-significant: append only.
    public enum BoltShape : byte
    {
        Bolt = 0, // smooth tracer: hot core, thin tail, soft glow
        Twist = 1, // thin core with Count glowing strands wound around it
        Drill = 2, // solid round with Count twisted ridges
        Rings = 3, // Count thin rings in a row, largest in front, nothing inside them
        Star = 4, // short star with Count points around the line of flight, hardly any tail
        Beam = 5, // straight line of light from the gun to whatever it hit; beam guns only
    }

    // How a gun's shots are drawn. Visual only: the sim never reads it. Being a value, it is also the key the
    // client shares one mesh and material under.
    [WireRecord]
    public partial record struct BoltLookDef
    {
        public BoltShape Shape;
        public float Radius; // of the body, u (rings: of the largest ring)
        public float Length; // tail to nose, u (rings: last ring to first)
        public uint Color; // glow, strands and ridges, 0xRRGGBBAA
        public uint CoreColor; // the hot middle of the body, 0xRRGGBBAA
        public float Glow; // brightness multiplier
        public float Halo; // radius of the soft glow, in body radii (rings: in ring thicknesses)
        public float Opacity; // 1 = hides what is behind it, 0 = pure light
        public float Spin; // turns per second around the line of flight
        public byte Count; // strands, ridges, rings or points
        public float Thickness; // of a strand or ring, as a fraction of Radius
        public float AfterImage; // beam: seconds it stays where it was fired, fading out
    }

    // One per weapon. WeaponId is referenced by a Weapon hardpoint's WeaponId.
    [WireRecord]
    public sealed partial class WeaponDef
    {
        public uint WeaponId;
        public string Name = "";
        public float Damage;
        public uint FireIntervalTicks; // min sim ticks between shots
        public float ProjectileSpeed; // u/s muzzle speed (added to ship velocity unless IgnoreShipVelocity)
        public uint ProjectileLifeTicks; // ticks before the bolt is culled (armed probe: before its shot is)
        public float ProjectileRadius; // projectile hit sphere
        public float SpreadRad; // cone half-angle (rad); 0 = pinpoint
        public float Mass; // payload units this weapon occupies when mounted (Part.Mass)
        public bool CanDamageBase; // this weapon's shots/warheads apply damage to bases

        // Radar signature it adds to the ship's: a gun while it fires, a rack or dispenser while mounted.
        public float Signature;

        // Behavior dispatch, consumed SERVER-SIDE (Simulation.TryFire) and — now that missiles render
        // differently — sent over the wire (Protocol.MsgDefs) so the client can tell a missile launcher
        // from a bolt gun. Defaults to Bolt.
        public WeaponKind Kind;

        // --- Missile-kind fields (all zero/empty for Bolt weapons) ---
        // Authored on the missile expendable + its launcher and projected here
        // (FactionsContentProjection.ProjectLauncher); the missile sim + client render read them.
        public byte MagazineSize; // rounds the rack holds on a hull without a MagazineCapacity (Launcher.Amount)
        public float LockTime; // seconds a full lock takes, target dead ahead and its Ecm 1; 0 = needs no lock
        public float LockAngleRad; // half-angle of the lock cone, radians
        public float MaxLock; // how much of a moving target's speed a full lock leads, 0..1; 0 = needs no lock, never leads
        public float LockRange; // how far it locks from, u: what it flies from a standstill
        public float MissileReadyTime; // seconds it coasts after the launch, before it steers and its engine lights
        public float MissileAccel; // u/s^2 along its nose for as long as it lives: it has no top speed
        public float MissileTurnRateRad; // guidance turn-rate limit, rad/s (authored deg/s -> rad/s)

        // A missile's or an exploding gun shot's splash (WeaponRules.BlastLeft; 0 = none); for a mine dispenser, the field's damage per second.
        public float BlastPower;
        public float BlastRadius; // splash cutoff radius, u; ships beyond it take nothing
        public string ModelName = ""; // GLB basename, no extension (kind-relative dir: missiles/mines/chaff)
        public float TrailLifetime; // client smoke-trail plume lifetime, s
        public float TrailScale; // client smoke-trail plume size scale
        public uint TrailColor; // client smoke-trail tint, 0xRRGGBBAA

        // --- Chaff / Mine dispenser fields (all zero for Bolt/Missile weapons) ---
        // Appended AFTER TrailColor and streamed last in BuildDefs so the missile-kind block above
        // stays byte-stable. Omit-when-default on the library side keeps sample-data unaffected.
        public float ChaffResistance; // missile: how strongly it shrugs off chaff (vs chaff ChaffStrength)
        public float ChaffStrength; // chaff: how strongly this puff decoys a missile lock
        public float MineCloudRadius; // mine: u radius the field scatters its cloud of mines within
        public byte MineCloudCount; // mine: mines scattered per deploy (<= 64, seed-based aliveMask)
        public uint MineArmTicks; // mine: sim ticks before the field arms (round(arm-delay*TickRate))
        public float MineTriggerRadius; // mine: u proximity radius each armed mine triggers within

        // Radar signature of the deployed field (0 authored -> 1.0 at projection). The client only shows it.
        public float MineSignature;
        public uint CargoId; // dispenser: the cargo item (Chaff/Mine/Probe expendable) this launcher consumes

        // --- Probe dispenser fields (all zero for other weapon kinds); streamed after the
        // Chaff/Mine block above so it stays byte-stable.
        public float ProbeSightRadius; // probe: how far the deployed probe sees for its team, u, all round
        public float ProbeLifespanSec; // probe: seconds before the deployed probe expires

        // Extra multiplier on this weapon's damage to shields, on top of the damage table's (DamageVs).
        // Streamed after the probe block so the blocks above stay byte-stable.
        public float ShieldMult = 1f;

        // What this gun's shots look like (visual only), authored as the projectile's `bolt:` block
        // (projectiles.yaml). All zero for every kind but the guns.
        public BoltLookDef Look;

        // --- What this launcher releases, as a target: a missile or a deployed probe (zero for other kinds) ---
        // The client only shows HitPoints and ProbeSignature.
        public float HitPoints; // damage it takes before it dies; 0 = can't be shot
        public float ProbeSignature; // radar signature of the deployed probe (0 authored -> 1.0 at projection)
        public float HitRadius; // the sphere shots and blasts hit it by, u
        public float ModelSize; // client visual normalization length, u (0 = client guard default)

        // Techs (indices into the streamed tech catalog) a team must own before this weapon may be
        // equipped/bought — the hangar arsenal's lock state (Stage-4 tech paths). Streamed LAST
        // (after ModelSize) so every block above stays byte-stable (v36).
        public ushort[] RequiredTechIdx = System.Array.Empty<ushort>();

        // True = this gun HEALS instead of damages: a bolt hitting a same-team ship restores hull
        // (clamped to max; shields untouched), an enemy hit is a no-op. The ER Nanite line. Drives
        // the sim heal branch (ResolveDueShots) and the client's impact spark. Streamed LAST
        // (after RequiredTechIdx) so every block above stays byte-stable (v40).
        public bool IsHealing;

        // Techs whose ownership OBSOLETES this weapon tier — once the team owns any of them the tier
        // is superseded, so the hangar hides it from the arsenal and loadouts referencing it migrate
        // to SucceededByWeaponId. Empty = a top-tier (never obsoleted) weapon. Streamed after
        // IsHealing so every block above stays byte-stable (v43).
        public ushort[] ObsoletedByTechIdx = System.Array.Empty<ushort>();

        // The next-tier weapon this one upgrades into when obsoleted (ObsoletedByTechIdx owned).
        // uint.MaxValue (NoWeapon) = no successor. Both peers walk the chain (Simulation.ResolveLoadout
        // server-side, ShipLoadout client-side) so a saved Gat Gun 1 becomes Gat Gun 2 once gat-2 is
        // owned. Streamed after ObsoletedByTechIdx (v43).
        public uint SucceededByWeaponId = uint.MaxValue;

        // Sim ticks to LOAD the next charge out of the hold after this launcher/dispenser is used
        // (round(expendable load-time * TickRate)); 0 = instant (legacy). Cargo-fed kinds only — a Bolt gun
        // feeds from no hold and always projects 0. The usable-again gate is
        // FireCadence.LoadIntervalTicks(FireIntervalTicks, ReloadTicks) — ONE rule, read by the
        // server gates and the HUD's RELOADING readout. Streamed after SucceededByWeaponId so every
        // block above stays byte-stable (v36).
        public uint ReloadTicks;

        // What ONE round of this rack weighs, mounted or in the hold, off its missile expendable (0 for a gun or
        // dispenser). In flight a rack weighs as much as the rounds left in it; its own Mass is only the payload it costs.
        public float RoundMass;

        // The room one round takes in a hull's MagazineCapacity; 0 = the rack holds MagazineSize on every hull.
        public float RoundSize;

        // Credits one round of this rack, or one probe out of this dispenser, costs at launch; 0 = free.
        public int RoundPrice;

        // Per-shot resource costs (equipment PR), streamed after RoundMass. A shot fires only if the
        // ship's energy pool (ShipClassDef.MaxEnergy) and magazine (ShipClassDef.MaxAmmo) cover them.
        // Bolt guns only — every other kind projects 0. Authored so the drain per SECOND matches
        // Allegiance at our cadence: IGC cost × FireIntervalTicks ÷ (30 × IGC dtimeBurst).
        public float EnergyPerShot;
        public ushort AmmoPerShot;

        // Beam guns only (0 for every other kind): how far the ray reaches, and how far it keeps full power, u.
        public float BeamRange;
        public float BeamFullRange;

        // A copy of this gun with its shot speed and shot life multiplied: WeaponRules.Boosted's other half.
        internal WeaponDef WithRange(float speed, float life)
        {
            var gun = (WeaponDef)MemberwiseClone();
            gun.ProjectileSpeed *= speed;
            gun.ProjectileLifeTicks = (uint)System.MathF.Round(gun.ProjectileLifeTicks * life);
            gun.BeamRange *= life;
            gun.BeamFullRange *= life;
            return gun;
        }

        // Probe dispensers only: the ripcord-time multiplier of the deployed probe (1 = the world's base
        // delay). 0 = this probe is not a ripcord destination.
        public float ProbeRipcordMult;

        // ... and the energy it holds: each arrival takes the hull's ShipClassDef.RipcordCost, and it refills by
        // ProbeRipcordRecharge a second. 0 = it never runs out.
        public float ProbeRipcordEnergy;

        [WireIgnore]
        public float ProbeRipcordRecharge;

        // The one bit of this part's mount family (HardpointDef.AcceptMask). 0 = it names none, so it only fits
        // mounts that take anything.
        public uint FamilyBit;

        // This weapon's row of the damage table (damage.yaml), indexed by the target's defense type; read it
        // through WeaponRules.Against. Empty = plain damage, the same against everything.
        public float[] DamageVs = System.Array.Empty<float>();

        // The defense type of what this launcher releases (see HitPoints).
        [WireIgnore]
        public byte DefenseType = WeaponRules.PlainDefense;

        // A gun's sounds, as file names in client/assets/audio: a shot ("" = the plain gunshot), and the trigger being
        // pulled ("" = nothing).
        public string FireSound = "";
        public string SpinUpSound = "";

        // Guns and armed probes: the shot flies at its own speed along the aim, without its shooter's motion.
        public bool IgnoreShipVelocity;

        // Missile racks: rounds one pull of the trigger fires, side by side across SpreadRad.
        [WireIgnore]
        public byte LaunchCount = 1;

        // Mine dispensers: the damage a field can give before it is used up; every bit it gives weakens the rest.
        // 0 = it never wears out.
        public float MineEndurance;

        // Armed probe dispensers (WeaponRules.IsArmedProbe). The gun's shot is this def's own Damage,
        // ProjectileSpeed, ProjectileLifeTicks, SpreadRad, Blast*, Look and DamageVs, as if it were a gun.
        [WireIgnore]
        public uint ProbeFireTicks; // sim ticks between its shots

        [WireIgnore]
        public uint ProbeArmTicks; // sim ticks after deployment before it may shoot, or ships may ripcord to it

        [WireIgnore]
        public float ProbeAccuracy; // how much of a target's motion it leads by, 0..1

        [WireIgnore]
        public int ProbeAmmo; // shots it carries, and it dies with the last one; -1 = endless

        [WireIgnore]
        public ProbeTargets ProbeTargets;

        // Gate bombs (the Aleph Resonators): sim ticks from flying into a gate to the blast at its mouths, with
        // this def's BlastPower and BlastRadius. It harms nothing else it hits, and locks onto gates only. 0 = an
        // ordinary missile.
        public uint GateFuseTicks;

        // ... and whether only the far mouth blows up (the 1-Side Resonator), not the one it flew into.
        [WireIgnore]
        public bool GateFarOnly;

        // Probe dispensers: the probe takes in its own team's escape pods.
        [WireIgnore]
        public bool RescuesPods;
    }

    // One entry in a hull's default consumable hold — an item id + a count. Mirrors the authored
    // Hull.default-cargo list, streamed after each ship's hardpoints (Protocol.BuildDefs).
    [WireRecord]
    public partial struct CargoLoadDef
    {
        public uint CargoId;
        public byte Count;
    }

    // One per runtime cargo item (an expendable the hangar can stock in a ship's hold).
    // CargoId is the stable wire id an authored expendable carries (Expendable.CargoId).
    // Dispenser items are consumed through the per-kind ammo bytes (SeedDispenserAmmo); the two
    // pure-cargo packs auto-load from the hold: fuel (FuelPerCharge > 0) when the tank empties
    // mid-boost, ammo (AmmoPerCharge > 0) when the magazine runs below a shot.
    [WireRecord]
    public sealed partial class CargoItemDef
    {
        public uint CargoId;
        public string Name = "";
        public string Glyph = ""; // single-character UI glyph
        public float Mass; // payload units per PACK carried (one hangar count = one pack)
        public byte ChargesPerPack = 1; // charges dispensed per loaded pack (one per press); >=1
        public string Description = "";
        public float FuelPerCharge; // afterburner fuel restored per consumed charge; 0 = not a fuel item

        // Sim ticks a charge takes to LOAD out of the hold (round(load-time * TickRate)); 0 = instant
        // (legacy). Only fuel items read it today — a dispenser's load time rides its WeaponDef
        // (WeaponDef.ReloadTicks), since that is where its cadence already lives. Streamed after
        // FuelPerCharge (v36).
        public uint ReloadTicks;

        // The GLB the client instances when this item is loose in space as dropped salvage
        // (res://assets/parts/<ModelName>.glb) — mirrors WeaponDef.ModelName. A DISPENSER item takes
        // its mesh from the dispenser's WeaponDef instead, so this field carries the pure-cargo kinds
        // (the fuel pod) that own no launcher. Empty => the client shows a placeholder puff.
        // Server-side today; it starts streaming (appended LAST in the cargo record) in protocol 39
        // (salvage phase 3).
        public string ModelName = "";

        // Ammo restored per consumed charge, clamped to the hull's MaxAmmo (equipment PR); 0 = not
        // an ammo item. Streamed after ModelName.
        public ushort AmmoPerCharge;
    }

    // One per EQUIPMENT part (equipment PR): a shield, afterburner or cloak — the per-ship slots.
    // EquipmentId is the part's position in the streamed list (projection order: shields, then
    // afterburners, then cloaks, each in authored order), so it is only stable within one content
    // bundle; loadouts are chosen per match. Only the block for this part's Slot is populated —
    // the others stay 0.
    [WireRecord]
    public sealed partial class EquipmentDef
    {
        // Sentinel for "no part": an empty slot in ShipClassDef.DefaultEquipment / a loadout, and a
        // top tier's SucceededById.
        public const ushort NoEquipment = ushort.MaxValue;

        // Slot bytes (EquipmentDef.Slot, the index into ShipClassDef.DefaultEquipment).
        public const byte SlotShield = 0;
        public const byte SlotAfterburner = 1;
        public const byte SlotCloak = 2;
        public const int SlotCount = 3;

        public ushort EquipmentId;
        public byte Slot;
        public string Name = "";
        public string Description = "";
        public string ModelName = ""; // part GLB basename (assets/parts/<name>.glb); display only
        public float Mass; // flight mass only: equipment costs no payload

        // Tech gating + succession, same shape as WeaponDef: RequiredTechIdx locks the part until
        // owned, owning any ObsoletedByTechIdx retires it and a loadout migrates to SucceededById
        // (same slot; NoEquipment = top tier).
        public ushort[] RequiredTechIdx = System.Array.Empty<ushort>();
        public ushort[] ObsoletedByTechIdx = System.Array.Empty<ushort>();
        public ushort SucceededById = NoEquipment;

        // --- Shield (SlotShield): the ship's shield IS the equipped part. Strength and regen are
        // scaled by the team MaxShieldShip / ShieldRegenerationShip attributes; regen resumes
        // RechargeDelaySec after the last shield hit (0 = continuous, Allegiance).
        public float MaxStrength;
        public float RegenRate; // points per second
        public float RechargeDelaySec;
        public byte DefenseType = WeaponRules.PlainDefense; // the shield's own index into WeaponDef.DamageVs

        // --- Afterburner (SlotAfterburner): extra forward force at full power, in hull mass × accel units
        // (boosted top speed = MaxSpeed × (1 + AbThrust / (Mass × Accel))), the power ramps per second, and the
        // fuel burned per second while engaged, from the hull's MaxFuel tank.
        public float AbThrust;
        public float AbOnRate;
        public float AbOffRate;
        public float FuelDrain;

        // Its sound in the cockpit and from outside, as file names in client/assets/audio ("" = silent).
        public string InteriorSound = "";
        public string ExteriorSound = "";

        // --- Cloak (SlotCloak): energy per second while engaged (or still ramping down), the
        // fraction of signature hidden at full cloak (0 < MaxCloaking < 1) and the level ramps.
        public float EnergyDrain;
        public float MaxCloaking;
        public float OnRate;
        public float OffRate;

        // Radar signature it adds to the ship's while equipped; an afterburner's goes with how hard it burns.
        public float Signature;
    }

    // One per base type.
    [WireRecord]
    public sealed partial class BaseDef
    {
        public byte BaseTypeId;
        public string Name = "";
        public float Radius;
        public float MaxHealth;

        // How far this base sees on radar, all round, for its team (server Scanner). RadarSignature scales every
        // viewer's range against this base (0 authored -> 1.0 resolved at projection, never streamed as 0).
        public float ScannerRange;
        public float RadarSignature;

        public List<HardpointDef> Hardpoints = new();

        // Concurrent research orders a base of this type can run at once (Stage-4 tech paths).
        // Authored per station (`research-slots`), resolved to >= 1 at projection. Streamed LAST
        // in the BaseDef block (after Hardpoints) so the fields above stay byte-stable (v36).
        public byte ResearchSlots = 1;

        // ---- Base building (v37), streamed after ResearchSlots (append-only convention) ----------
        // The GLB the client loads for this base type (res://assets/bases/<ModelName>.glb) and the
        // server reads for collision — mirrors ShipClassDef.ModelName. Empty => procedural sphere.
        public string ModelName = "";

        // The home base a team starts the match with (the station's `start` ability, garrisons only):
        // constructors and miners launch from here. Losing it does not lose the match, see Major.
        public bool Headquarters;

        // The asteroid class a constructor may build this base on (RockClass byte). Only meaningful
        // for constructor-built forward bases; the garrison authors none (built at match start).
        // 255 = unset (not constructor-buildable).
        public byte BuildRockClass = 255;

        // ---- Station upgrades (v39) -------------------------------------------------------------
        // The base type this base UPGRADES INTO (its successor tier); -1 = no successor. Resolved at
        // projection from the station's `successor-station-id`. A station-upgrade development whose
        // granted tech unlocks the successor tier swaps a hosting base's type to this id (in place).
        // Streamed after BuildRockClass (append-only).
        public short SuccessorBaseTypeId = -1;

        // Paint layer over the base GLB (res://assets/bases/paint/<Paint>.png) — mirrors
        // ShipClassDef.Paint, so upgrade tiers can share a mesh and still look different. Empty = the
        // mesh's own materials. Display only.
        public string Paint = "";

        // Ripcord-time multiplier when a ship ripcords to this base (1 = the world's base delay).
        // 0 = this base is not a ripcord destination.
        public float RipcordMult;

        // What kind of armor this base has: an index into every WeaponDef.DamageVs row. Server-only: the
        // client sees the damage, never works it out.
        [WireIgnore]
        public byte DefenseType = WeaponRules.PlainDefense;

        // ---- Station shields and capture (rules: Simulation.Stations.cs) -------------------------
        public float MaxShield; // 0 = no shield, which counts as one that is down

        public bool Major; // `flag` ability: a team without one is out, and a share of them wins a conquest game
        public bool Capturable; // `capture` ability: a hull with HullRoles.Capture can take it

        [WireIgnore]
        public byte ShieldDefenseType = WeaponRules.PlainDefense;

        // Points per second. A station mends its hull first; the shield charges once the hull is whole.
        [WireIgnore]
        public float HullRegen;

        [WireIgnore]
        public float ShieldRegen;
    }

    // ---- Tech-path catalog defs (Stage-4 research), streamed in MsgDefs after the world config ----
    //
    // Techs are referenced BY INDEX into the streamed tech list (u16), not by string id, everywhere
    // a requirement/grant list rides the wire (defs, team state, research state). The index order is
    // the authored Core.Techs list order — deterministic on both peers by construction.

    // Mirror of the factions library's closed Capability enum (Allegiance.Factions.Model.Capability),
    // as the wire byte. APPEND-ONLY and must match the library's declaration order — the projection
    // casts between them (shared/ deliberately does not reference the authoring library).
    public enum CapabilityId : byte
    {
        Base = 0,
        ShipyardAllowed = 1,
        ExpansionAllowed = 2,
        TacticalAllowed = 3,
        SupremacyAllowed = 4,
    }

    // Mirror of the factions library's StationClass enum (Allegiance.Factions.Model.StationClass),
    // as the wire byte carried by StationCatalogDef.StationClass and ShipClassDef.LaunchClassMask
    // bits. APPEND-ONLY and must match the library's declaration order — the projection casts
    // between them (shared/ deliberately does not reference the authoring library).
    public enum StationClassId : byte
    {
        Starbase = 0,
        Garrison = 1,
        Shipyard = 2,
        Ripcord = 3,
        Mining = 4,
        Research = 5,
        Ordnance = 6,
        Electronics = 7,
    }

    // One team-wide stat multiplier: (GameAttribute byte, multiplier). Mirrors the factions library's
    // GameAttribute enum id (append-only, wire byte) × its double multiplier carried as f32. Neutral at
    // 1.0; a faction's base-attributes and a development's attributes stream as sorted AttrMod[] arrays.
    [WireRecord]
    public readonly partial record struct AttrMod(byte Attr, float Mult);

    // One research-tree tech node (a pure catalog identity techs/developments reference).
    [WireRecord]
    public sealed partial class TechDef
    {
        public string Id = ""; // stable authored id ("heavy-ordnance")
        public string Name = "";
        public string Description = "";
    }

    // One researchable development (the research-tree PURCHASE: price + wall-clock time + grants).
    [WireRecord]
    public sealed partial class DevelopmentDef
    {
        public string Id = "";
        public string Name = "";
        public string Description = "";
        public string Group = ""; // research-tab cluster label ("WEAPONS"); empty = client bucket fallback
        public int Price; // credits, deducted when research starts (or is queued — reservation)
        public int BuildTimeSeconds; // wall seconds to complete (sim runs it in ticks)
        public bool TechOnly; // obsolete once its grants are owned (never shows as "done" inventory)
        public ushort[] RequiredTechIdx = System.Array.Empty<ushort>();
        public ushort[] GrantedTechIdx = System.Array.Empty<ushort>();
        public ushort[] ObsoletedByTechIdx = System.Array.Empty<ushort>();
        public byte[] RequiredCaps = System.Array.Empty<byte>(); // CapabilityId bytes
        public byte[] GrantedCaps = System.Array.Empty<byte>();

        // Station upgrade (v39): which of the team's matching bases this development physically upgrades
        // on completion — 0 = all (default), 1 = single (only the hosting base). Mirrors the library
        // UpgradeScope enum byte. Meaningful only for a development that grants a station-tier tech.
        public byte UpgradeScope;
        public const byte UpgradeScopeAll = 0;
        public const byte UpgradeScopeSingle = 1;

        // Team-wide stat multipliers this development grants once completed. Sorted by attr byte for
        // deterministic wire bytes. Empty for a tech-only development; the client renders the entries as
        // readable effect lines ("Gun damage +10%").
        public AttrMod[] Attributes = System.Array.Empty<AttrMod>();
    }

    // One station CATALOG entry — every authored station, including future structures that have no
    // runtime base projection yet (BaseTypeId -1). The Build tab renders these; the Research tab
    // reads their grants for "what unlocks this" displays. Distinct from BaseDef (the runtime
    // sim/wire base model): a catalog entry is presentation + gating data only.
    [WireRecord]
    public sealed partial class StationCatalogDef
    {
        public string Id = "";
        public string Name = "";
        public string Description = "";
        public int Price;
        public int BuildTimeSeconds;
        public byte StationClass; // factions StationClass enum byte (Starbase=0, Garrison=1, Shipyard=2, ...)
        public short BaseTypeId = -1; // runtime wire base-type id; -1 = catalog-only (not buildable/spawnable)
        public byte ResearchSlots; // resolved (>= 1) for runtime bases; authored raw otherwise
        public byte BuildRockClass = 255; // RockClass a constructor builds this on; 255 = unset (v37)

        // Constructor align dwell for THIS station (seconds at the standoff shell before creeping in),
        // resolved (> 0) at projection from stations.yaml `align-time-seconds` (v38). Pairs with
        // BuildTimeSeconds = how long the build sphere runs once the drone is embedded.
        public int AlignTimeSeconds = 5;
        public ushort[] RequiredTechIdx = System.Array.Empty<ushort>();
        public ushort[] GrantedTechIdx = System.Array.Empty<ushort>();
        public ushort[] ObsoletedByTechIdx = System.Array.Empty<ushort>();
        public byte[] RequiredCaps = System.Array.Empty<byte>();
        public byte[] GrantedCaps = System.Array.Empty<byte>();

        // Station upgrades (v39): the base type this station upgrades into (its successor tier); -1 =
        // no successor. Resolved at projection from `successor-station-id`. Streamed after GrantedCaps.
        public short SuccessorBaseTypeId = -1;
    }

    // What an order in a base's build queue turns into (ConstructorStateRecord.Product). Wire byte, APPEND-ONLY.
    public enum BuildProduct : byte
    {
        Base = 0, // a constructor, bound to a station type
        Miner = 1,
        Carrier = 2, // a DroneDef of this kind
        Layer = 3, // likewise: lays one minefield or tower drone and is used up
    }

    // A team drone the commander buys in the Build tab, besides the miner and the constructor (drones.yaml). Its
    // list position is what BuyDroneMessage and the build queue call it by.
    [WireRecord]
    public sealed partial class DroneDef
    {
        public string Id = "";
        public string Name = "";
        public string Description = "";
        public BuildProduct Product; // Carrier or Layer
        public byte ClassId; // the hull it flies; no pilot can launch that hull
        public int Price;
        public int BuildTimeSeconds; // from the front of the build queue to launch
        public uint WeaponId = HardpointDef.NoWeapon; // layers: the dispenser whose mine or probe it lays
        public ushort[] RequiredTechIdx = System.Array.Empty<ushort>();
        public ushort[] ObsoletedByTechIdx = System.Array.Empty<ushort>();
        public byte[] RequiredCaps = System.Array.Empty<byte>();
    }

    // How a sector's asteroids are distributed. Field = shallow disc filling toward the edge;
    // Belt = annular ring; None = no rocks. Replaces the old per-sector-id field/belt hardcoding.
    public enum AsteroidKind
    {
        None,
        Field,
        Belt,
    }

    // Resource class assigned to each asteroid at world-gen (World.RockOre). Only Helium3 is
    // harvestable today (miners fill their ore hold from He3 rocks). Regolith is the COMMON class —
    // the overwhelming majority of a sector's rocks — while Carbonaceous/Silicon/Uranium are the RARE
    // "special" cosmetic classes (≤1 per sector by default), reserved for future refinery/shipyard
    // uses. APPEND-ONLY — the byte value is a stable identity the sim keys on (and streamed on the
    // wire), so never reorder or remove a member; new classes append after the highest value.
    public enum RockClass : byte
    {
        Carbonaceous = 0,
        Silicon = 1,
        Uranium = 2,
        Helium3 = 3,
        Regolith = 4,
    }

    // Relative weights for which SPECIAL class (Carbonaceous/Silicon/Uranium) a seeded special rock
    // becomes. A weight is a relative share, not a probability — [1,1,1] and [2,2,2] both mean "equal
    // thirds". A zero weight excludes that class entirely; at least one must be positive (enforced at
    // content load). Authorable as the world seeding default (world.yaml `seeding.special-weights`)
    // and overridable per sector in a map (`sectors[].special-weights`), so an author can guarantee a
    // class (e.g. carbonaceous 1 / silicon 0 / uranium 0) or bias the mix. Server-side only — the
    // resolved class byte is what streams, never these weights.
    public sealed class SpecialWeights
    {
        public float Carbonaceous = 1f;
        public float Silicon = 1f;
        public float Uranium = 1f;

        // A distribution is usable iff some class carries a positive share.
        public bool AnyPositive => Carbonaceous > 0f || Silicon > 0f || Uranium > 0f;

        // Equal positive shares reproduce the historical `hash % 3` draw EXACTLY, so an un-authored
        // (default) world/sector keeps every existing pinned seed's rock classes — and thus their
        // class-derived mesh variants / oversize radius — byte-identical.
        private bool IsLegacyUniform => Carbonaceous == Silicon && Silicon == Uranium && Carbonaceous > 0f;

        // Pick a special class deterministically from a rock's per-rock hash. Uniform → legacy hash%3.
        // Otherwise a cumulative-weight draw over a fixed integer quantization: pure integer math from
        // the hash (no floating-point non-determinism, no shared-RNG draw), so the layout stays
        // byte-identical for a seed. A zero-weight class gets a zero-width bucket and is never chosen.
        public RockClass Pick(ulong hash)
        {
            if (IsLegacyUniform)
                return (RockClass)(byte)(hash % 3);
            const long Scale = 1_000_000;
            long wc = (long)(Carbonaceous * Scale);
            long ws = (long)(Silicon * Scale);
            long wu = (long)(Uranium * Scale);
            long sum = wc + ws + wu; // > 0 guaranteed by AnyPositive validation at load
            long r = (long)(hash % (ulong)sum);
            return r < wc ? RockClass.Carbonaceous
                : r < wc + ws ? RockClass.Silicon
                : RockClass.Uranium;
        }

        // The classes of one sector's special rocks, one hash per rock: every class with a weight comes up
        // once before any comes up twice, so a sector with three specials at equal weights holds all three.
        // The first rock draws exactly as Pick does.
        public RockClass[] Deal(IReadOnlyList<ulong> hashes)
        {
            var dealt = new RockClass[hashes.Count];
            var left = new SpecialWeights();
            for (int i = 0; i < dealt.Length; i++)
            {
                if (i == 0 || !left.AnyPositive)
                    (left.Carbonaceous, left.Silicon, left.Uranium) = (Carbonaceous, Silicon, Uranium);
                dealt[i] = left.Pick(hashes[i]);
                if (dealt[i] == RockClass.Carbonaceous)
                    left.Carbonaceous = 0f;
                else if (dealt[i] == RockClass.Silicon)
                    left.Silicon = 0f;
                else
                    left.Uranium = 0f;
            }
            return dealt;
        }
    }

    // How likely each special class is to spawn in one sector, 0 (never) to 1 (every match). Each class rolls
    // on its own and brings one rock when it passes, so a sector can hold none, some or all three, and a class
    // can be missing from a whole map. Authored per sector in a map (`sectors[].special-spawn-chance`).
    // Server-side only.
    public sealed class SpecialSpawnChance
    {
        public float Carbonaceous;
        public float Silicon;
        public float Uranium;

        // The classes that turn up this match, from three draws in 0..1 (1 excluded).
        public RockClass[] Roll(double carbonaceous, double silicon, double uranium)
        {
            var spawned = new List<RockClass>(3);
            if (carbonaceous < Carbonaceous)
                spawned.Add(RockClass.Carbonaceous);
            if (silicon < Silicon)
                spawned.Add(RockClass.Silicon);
            if (uranium < Uranium)
                spawned.Add(RockClass.Uranium);
            return spawned.ToArray();
        }
    }

    // A team's home base (garrison) in a sector. The SET of garrisons across a map's sectors
    // determines how many teams the map supports (one home per team).
    public sealed class SectorGarrison
    {
        public byte Team;
    }

    // A gate (aleph) edge between two sector ids. Becomes a bidirectional aleph pair in the World ctor.
    public readonly record struct SectorLink(uint A, uint B);

    // One sector's authored config carried on WorldConfig, resolved from map YAML. All geometry is
    // data-driven here: radius, garrison (→ team base), asteroid shape, 2D map-diagram position, and
    // the visual environment. Radius nullable: null → WorldConfig.SectorRadius × SectorScale (ONE
    // shared default for every sector — no per-sector-id special-casing). Server-consumed for World
    // seeding; the client learns radius/name/env/map-pos from the per-sector statics, not this object.
    public sealed class WorldSectorConfig
    {
        public uint Id;
        public float? Radius;
        public string? Name; // optional display name for the sector (streamed per-sector static)

        // Optional team garrison (home base) hosted in this sector. Null → no base here.
        public SectorGarrison? Garrison;

        // Asteroid distribution shape for this sector (default Field). Optional per-sector density
        // multiplier on WorldConfig.AsteroidDensity (null → 1×) is the only granular rock knob left.
        public AsteroidKind Asteroids = AsteroidKind.Field;
        public float? AsteroidDensityMult;

        // Optional per-sector rock-class overrides (null → the world-level WorldSeedingTuning
        // default). He3Count pins this sector's guaranteed He3 rock count exactly; SpecialCount
        // overrides how many RARE special rocks (Carbonaceous/Silicon/Uranium) this sector gets
        // (0 → none — an authored value also bypasses the home-special-chance roll); SpecialWeights
        // overrides which special CLASS each of those rocks becomes (null → world default);
        // OreRichnessMult scales the per-rock He3 capacity here.
        // OreCapacityMin/Max override the per-He3-rock capacity band this sector clamps to (null →
        // the map/world-level WorldMiningTuning bound). Server-side only — resolved during World's
        // ore-assignment pass.
        public int? He3Count;
        public int? SpecialCount;

        // Optional per-sector override of the special-class weights (which class each special rock
        // becomes). Null → the world seeding default (WorldSeedingTuning.SpecialWeights). Composes
        // with SpecialCount: count = how many special rocks, weights = which class each is.
        public SpecialWeights? SpecialWeights;

        // Optional: roll each special class on its own instead. Replaces SpecialCount and SpecialWeights
        // (the map loader refuses a sector that authors both), in home sectors too.
        public SpecialSpawnChance? SpecialSpawnChance;
        public float? OreRichnessMult;
        public float? OreCapacityMin;
        public float? OreCapacityMax;

        // 2D LAYOUT coordinate for the map diagram (minimap + lobby preview), normalized ~[-1,1].
        // Distinct from 3D geometry — purely where this sector's node is drawn. Both-null → the
        // client falls back to its auto ring layout. STREAMED (per-sector static + lobby catalog).
        public float? MapPosX;
        public float? MapPosY;

        // Optional per-sector environment authored in map YAML (`sectors[].environment`). Null → legacy
        // behavior. The Sun/Nebula/Planets/Dust-VISUAL parts are streamed to the client per-sector static; the
        // dust ATTENUATION is server-only (the vision sim). Consumed by the World ctor (which resolves
        // these into World.Sector.Env + World.DustClouds); the config object is never written as-is.
        public SectorEnvironment? Env;
    }

    // Per-sector visual + gameplay environment. Every field is optional so any omitted sub-block leaves
    // that concern at its legacy default (procedural client nebula, static sun, no fog/dust, stock belt).
    public sealed class SectorEnvironment
    {
        public SectorSun? Sun;
        public SectorNebula? Nebula;
        public SectorDust? Dust;
        public SectorPlanet[] Planets = System.Array.Empty<SectorPlanet>(); // background only, see Planets
        public AlephStyle Aleph; // colour of the warp gates standing in this sector; visual only
    }

    // The looks a warp gate can have. Values are wire-significant: append only.
    public enum AlephStyle : byte
    {
        Blue = 0, // the default
        Brown = 1, // dull amber star, dark rust and umber dust
    }

    // Streamed. Drives the client's directional sun light + volumetric god-ray shafts.
    public sealed class SectorSun
    {
        public float? Azimuth; // degrees around +Y; null → client keeps its static light direction
        public float? Elevation; // degrees above the sector plane
        public Vec3? Color; // linear rgb; null → client default warm tint
        public float? Energy; // directional-light energy; null → client default
        public float? Ambient; // ambient (fill) light energy for the whole sector; null → client default
        public float PlanetLight; // how much the sector's planets add to it, in their color; 0 = nothing, 1 = natural
        public float Bloom = 1f; // multiplier on the client's glow strength for the whole sector
        public float? Specular; // 0..1 strength of the sun's highlights on hulls; null → client default
        public float? Size; // visible sun disc's world-space quad width; null → client default (900)
        public float GodRays; // 0..1 screen-space light-shaft strength (0 = no god rays)
    }

    // Streamed. Optional override of the client's sector-id-seeded nebula backdrop.
    public sealed class SectorNebula
    {
        public Vec3? ColorA;
        public Vec3? ColorB;
        public float? Intensity;
        public uint? Seed; // null → client seeds nebula shape from the sector id
        public NebulaStyle Style; // which kind of sky is generated
        public float? Azimuth; // degrees; where the main cloud sits (same convention as the sun); null → seeded
        public float? Elevation; // degrees above the sector plane
        public float Size = 1f; // multiplier on the clouds' angular size (no effect on DarkCloud)
        public float Stars = 1f; // multiplier on star brightness; 0 = no stars
    }

    // The kinds of procedural sky a sector can have. Values are wire-significant: append only.
    public enum NebulaStyle : byte
    {
        Emission = 0, // glowing cloud with a lit cavity and dark dust lanes; the default
        Reflection = 1, // thin combed dust, bright only near a few stars
        DarkCloud = 2, // black dust in front of a band of dense starlight
    }

    // Dust — a high-level "feel" block, not granular knobs. The server seeds the actual clouds
    // deterministically (World.SeedDustClouds) RELATIVE to sector size, so an identical block reads
    // identically in any-sized sector. Amount drives cloud coverage/count/thickness AND the radar/
    // vision attenuation (dustier = less sightline); the seeded cloud list + color stream to the
    // client, and the attenuation is derived server-side.
    public sealed class SectorDust
    {
        public float Amount = 0.6f; // 0..1 "how dusty" — coverage/count/thickness/vision, all relative

        // 0..1 how heavily the dust attenuates RADAR/vision, decoupled from the visual `Amount`: it
        // scales the sightline shortening (0 = dust you can see straight through, 1 = full attenuation
        // for this Amount). Default 1 = the legacy behaviour where Amount alone drove radar impact.
        public float Opacity = 1f;
        public float Density = 1f; // visual thickness multiplier; the sim and radar never read it
        public float Brightness = 1f; // multiplier on how brightly the dust is lit; visual only
        public Vec3? Color; // dust albedo; null → client default
        public uint? Seed; // optional; null → derived from world seed ^ sector id
    }

    // World-scale knobs consumed by MAP SEEDING, not the per-tick sim. SectorScale
    // multiplies the authored per-sector radii; AsteroidDensity scales asteroid counts.
    public sealed class WorldConfig
    {
        public byte Id; // always 0 (singleton)
        public float SectorScale; // multiplier on authored sector radii
        public float AsteroidDensity; // asteroids per unit of normalized sector volume

        // The SINGLE default sector radius (× SectorScale) for any sector whose YAML omits `radius`.
        // Replaces the old per-sector-id CoreRadius/VergeRadius constants. A map may override it via
        // its top-level `sector-radius`; <= 0 falls back to World.DefaultSectorRadius.
        public float SectorRadius;

        // Per-sector config resolved from the authored `world.sectors` / map YAML: radius, garrison,
        // asteroid shape, map-pos, environment. Consumed by World map seeding (server) only; the parts
        // the client needs ride the per-sector statics, not this object.
        public List<WorldSectorConfig> Sectors = new();

        // Gate (aleph) topology as sector-id EDGES. Empty → the World ctor links sectors in a ring by
        // id. Each entry becomes a bidirectional aleph pair. Authored at the map level (`links:`).
        public List<SectorLink> Links = new();
        public bool DebugFreezeBrain; // skip the per-drone AI decision loop (benchmarking)
        public bool DebugNoFire; // force every ship's Firing input false (benchmarking)

        // Per-server fog-of-war toggle (default true at projection); when off, behavior/bytes are
        // identical to no-fog. Rides the wire.
        public bool FogOfWar;

        // Outer "eyeball" tier multiplier on a ship's scanner range (mesh streams but isn't
        // radar-detected); default 1.5 at projection. Server-side only — deliberately NOT written
        // to the wire (Protocol.BuildDefs skips it; the client learns eyeball state from the
        // per-team radar-id list instead, added by a later WP).
        public float FogEyeballMultiplier;

        // Radar-signature multiplier applied to a ship the instant it fires (guns or missiles),
        // decaying linearly back to 1x over FireSignatureWindow seconds, which is also how long a gun's own
        // Signature counts after a shot. Defaults at projection: boost 1 (off), window 0.5. Server-side only — deliberately
        // NOT written to the wire (FogEyeballMultiplier precedent).
        public float FireSignatureBoost;
        public float FireSignatureWindow;

        // Remaining terms of the composable per-tick signature pipeline (SignatureModel — the fire
        // knobs above are the decaying fireMult term). All server-side only, never streamed, and
        // NEUTRAL at 1.0 (the field initializers ARE the stock values, so an omitted knob keeps
        // fog behavior byte-identical to fire-boost-only):
        //  - BoostSignatureMult: full-afterburner loudness, ramped by AbPower (0..1).
        //  - ShieldSignatureMult: applied while the ship has a shield part EQUIPPED (its effective
        //    capacity > 0), regardless of the current pool.
        //  - DustSignatureMult: applied scaled by dust coverage at the ship's position (<1 = hiding
        //    in a cloud makes you quieter; stacks with the DustVisionMult sightline attenuation).
        public float BoostSignatureMult = 1f;
        public float ShieldSignatureMult = 1f;
        public float DustSignatureMult = 1f;

        // Safety rails on the multiplicative stack: the effective signature is clamped to
        // [sum×Min, sum×Max] so extreme knob stacking can't make a ship invisible
        // or beacon-loud beyond tuning intent.
        public float SignatureMinMult = 0.1f;
        public float SignatureMaxMult = 8f;

        // Seconds a lost-contact ship GHOST lingers before it expires on its own (in addition to
        // being cleared early by re-scout or radar re-detection). Refreshed whenever contact is
        // re-established (an eyeball glimpse re-stamps it), so the clock counts time with NO contact.
        // Default 120s at projection (<= 0 -> stock). Server-side only — ghost lifetime is resolved
        // entirely in the sim's vision state; the client just renders whatever ghosts it's sent.
        public float FogGhostTimeout;

        // Fog-of-war radar signatures of the static landmarks (peers of the ship/base signatures
        // that live on their defs). Server-side only — never streamed.
        public float AlephRadarSignature = 1.4f;
        public float RockRadarSignature = 2f;

        // Server-side sim tuning blocks (world.yaml `ai:` / `combat:` / `mechanics:` / `salvage:` /
        // `seeding:` / `mining:` / `constructor:`). NONE of these ride the wire — Protocol.BuildDefs
        // deliberately skips them (drones/damage/seeding/mining are server-authoritative; the client
        // only sees their results). The field initializers below ARE the stock values: projection only
        // overrides the knobs an author actually wrote, so an omitted block or field means "stock".
        public WorldAiTuning Ai = new();
        public WorldAiCommanderTuning AiCommander = new();
        public WorldCombatTuning Combat = new();
        public WorldMechanicsTuning Mechanics = new();
        public WorldSalvageTuning Salvage = new();
        public WorldRipcordTuning Ripcord = new(); // MinDistance and ShipEnergyPerCost alone stream (WorldConfigWire)
        public WorldSeedingTuning Seeding = new();
        public WorldMiningTuning Mining = new();
        public WorldConstructorTuning Constructor = new();
        public WorldBuildTuning Build = new();
        public WorldScoringTuning Scoring = new();
        public WorldTurretTuning Turret = new();
        public WorldStationTuning Stations = new(); // ShieldDownFraction alone streams (WorldConfigWire)
    }

    // Station capture and winning (world.yaml `stations:`).
    public sealed class WorldStationTuning
    {
        public float ShieldDownFraction = 0.1f; // at this share of its full strength a ship's shield stops nothing, and below it a station can be captured
        public float CaptureHullFraction = 0.5f; // of its hull a captured station keeps
        public float CaptureShieldSeconds = 7f; // of its own shield regeneration a captured station starts with
        public int ConquestPercent; // share of all major bases that wins the match; 0 = not a conquest game
    }

    // AI commander tuning (world.yaml `ai-commander:`): the server-side stand-in that runs a side with
    // no pilots while PIGs are on (Simulation.AiCommander.cs). Server-side only — never streamed. The
    // initializers ARE the stock values; durations are seconds (the sim converts to ticks).
    public sealed class WorldAiCommanderTuning
    {
        public float ThinkSeconds = 2f; // between decisions; at most one purchase per decision
        public float TakeoverSeconds = 15f; // a side must stay empty this long before the AI runs it
        public int TargetMiners = 3; // miners it works up to (mining.max-miners-per-team still caps it)
        public int MaxOutposts = 2; // forward bases it builds
        public float ReinforceSeconds = 30f; // before a lost drone relaunches on an AI-run side
        public float AttackAfterSeconds = 480f; // match time before its first attack wave
        public int AttackMinDrones = 3; // live scouts + fighters needed to start a wave
        public float AttackCooldownSeconds = 120f; // regroup time after a wave loses its bomber
    }

    // PIG drone AI tuning (world.yaml `ai:`). Server-side only — clients never simulate
    // drones. Initializers = the stock values ported verbatim from the module's PigAI; durations
    // are seconds (the sim converts to ticks at its own TickHz).
    public sealed class WorldAiTuning
    {
        public float BrainHz = 5f; // AI decisions per second (steering still re-runs every tick)
        public int MaxPigsPerTeam = 5;
        public float SquadDelaySeconds = 10f; // after a squad wipe before the next squad
        public float AggroWindowSeconds = 3f; // aggression memory
        public float SpawnStaggerSeconds = 1.5f; // gap between squad-mate launches
        public float PatrolReachFrac = 0.7f; // patrol waypoints stay within this of the sector radius
        public float PatrolArrive = 120f; // re-roll a patrol waypoint once within this distance
        public float RadarRange = 1200f;
        public float FireRange = 360f;
        public float Standoff = 90f;
        public float AimDeg = 6f; // half-angle aim cone inside which a pig opens fire
        public float TurnGain = 3.2f;
        public float AvoidLookahead = 160f;
        public float AvoidMargin = 14f;

        // Threat-scoring weights — the target-priority formula.
        public float ThreatAimWeight = 1f;
        public float ThreatCloseWeight = 0.7f;
        public float ThreatDmgWeight = 0.4f;
        public float ThreatSwitchMargin = 1.3f;
        public float ThreatBaseWeight = 2.5f;
        public float BaseThreatRadius = 700f;
        public float ThreatBomberBonus = 2f; // extra threat score for Bomber-class enemies

        public float WanderPeriodSeconds = 60f; // before a pig re-rolls its wander sector
        public float BomberRespawnSeconds = 15f; // cooldown before a team's bomber relaunches

        // Per-slot aiming skill spread: lead accuracy, turn snappiness, residual wobble.
        public float TurnGainMin = 2.2f;
        public float TurnGainMax = 4.4f;
        public float LeadFracMin = 0.55f;
        public float LeadFracMax = 1f;
        public float AimWobbleMaxRad = 0.05f;
        public float AimWobbleRate = 0.11f;

        public float BoostCloseSeconds = 2f; // a chasing drone afterburns while reaching gun range would take longer than this
        public float ProbeGateClearance = 300f; // how far from a gate a scout drone drops its probe

        public float MissileHoldSeconds = 4f; // extra spacing between missile launches, on top of the rack

        // Evasive side-thruster "juking".
        public float JukeRange = 300f;
        public float JukePeriodSeconds = 0.65f;
        public float JukeAmpMin = 0.45f;
        public float JukeAmpMax = 1f;

        // ---- Server-side NAVIGATION tuning (player autopilot + the miner/constructor drone legs).
        // Not PIG behaviour, but authored in the same `ai:` block so every server-side steering knob
        // has ONE home. Consumed by Simulation's Ap* fields (InitPigTuning); never streamed.

        // Extra distance (world units) kept between the flight model's computed stopping distance and
        // the point an approach commits to braking — a discretization cushion so a ship settles at or
        // just short of its arrival shell instead of overshooting it. Shared by every server
        // AutoSteer.ApproachPoint caller (autopilot, miner, constructor).
        public float BrakeMargin = 16f;

        // Arrival-band generosity multiplier on a point destination's standoff distance when testing
        // "arrived" — a ship counts as arrived a bit outside its brake target.
        public float ArrivalBandMult = 1.2f;

        // Player-autopilot friendly-base docking maneuver (the DockApproach Transit->Align->Creep
        // state machine). The maneuver's feel is stable, so these are rarely swept — but they are
        // geometry, and a server running re-baked base meshes may need to.
        public float DockStandoff = 25f; // standoff-point distance outside the door plane, world units
        public float DockClearance = 40f; // detour ring radius past BaseRadius when routing around the base
        public float DockCreepThrottle = 0.12f; // throttle fraction while creeping down the door corridor
        public float DockHullMargin = 10f; // padding added to BaseRadius for the LOS/detour sphere
        public float DockLosSlack = 35f; // endSlack in the LOS test — excuses the terminal door pocket
        public float DockDetourStepRad = 0.6f; // per-tick azimuth advance of the orbit carrot, radians

        // Within this of the standoff point promotes Transit -> Align. MUST exceed BrakeMargin: the
        // Transit clear-line approach brakes to rest ~BrakeMargin short of the standoff point, so a
        // capture radius below that margin is a dead zone the ship can never enter (validated in
        // WorldLoader).
        public float DockCapture = 20f;

        // Outer axis-acquire point for Transit. MUST exceed DockStandoff: unlike the standoff point
        // (which may sit inside a recessed door pocket WITHIN the padded hull sphere) this one has to
        // clear that sphere with margin, or the straight-in leg's LOS test flaps on lateral drift.
        public float DockOuterStandoff = 60f;

        public float DockAxisSlop = 12f; // lateral slack past the door half-extents that counts as "on the corridor axis"
        public float DockDescentMargin = 8f; // arrest cushion on the on-axis descent (speeds are low; BrakeMargin would park short)
        public float DockDescentMaxThrottle = 0.3f; // descent speed cap (fraction of MaxSpeed) — dock-pattern pace, not cruise
        public float DockCaptureSpeedSq = 9f; // ...and speed² below this (~3 u/s) so the ship has settled
        public float DockRollGain = 3f; // FaceAndRoll roll proportional gain
        public float DockFacingDot = 0.995f; // Align -> Creep: nose-onto-door facing threshold
        public float DockRollTol = 0.10f; // Align -> Creep: |localUp.X| roll-alignment tolerance
    }

    // Collision-damage + sector-boundary-hazard tuning (world.yaml `combat:`). Server-side
    // only — collision KINEMATICS stay in the shared CollisionConfig (the client predicts bounces),
    // but damage is applied by the server alone.
    public sealed class WorldCombatTuning
    {
        // A crash, as in Allegiance (shipIGC.cpp, HandleCollision): CollisionDamageScale × the square of how much a
        // body's speed changes, which is (1 + CollisionElasticity) × the closing speed against something that
        // doesn't move. A ship takes twice that off a rock or station. Between ships each takes twice its own share
        // and once the other's, so the light one comes off worse. Nothing takes more than what it hits could
        // withstand (Simulation.Cushioned).
        public float CollisionDamageScale = 0.003857f;
        public float CollisionElasticity = 0.75f;

        // Below this closing normal speed (m/s) a collision is a harmless kiss: bounce, no damage.
        public float CollisionDamageMinSpeed = 4f;

        // Outside-the-boundary erosion: base DPS + ramp per unit beyond the sector radius, capped.
        public float BoundaryBaseDps = 0.8f;
        public float BoundaryRampDps = 0.012f;
        public float BoundaryMaxDps = 6f;

        // What a minefield does, as in Allegiance (mineigc.h): a field of radius MineRadiusRef deals its power a
        // second to a ship MineShipLengthRef long that flies through it at MineSpeedRef. It goes with the square of
        // the ship's speed and of its length, and a wider field is that much thinner.
        public float MineSpeedRef = 41.667f;
        public float MineShipLengthRef = 5.5f;
        public float MineRadiusRef = 27.75f;

        // What a pilot's kills since their last death add to the damage and repairs they do: KillBonusMax × kills ÷
        // (kills + KillBonusHalfKills), Allegiance's experience multiplier.
        public float KillBonusMax = 0.5f;
        public float KillBonusHalfKills = 4f;

        // Asteroids that can be shot apart: the damage-table column they take damage by (a weapon whose row says
        // 0 there, or that names no row, never hurts one) and what they take, per unit of the radius they were
        // seeded with. Allegiance's rocks are bigger, so per unit ours are tougher: about as many hits each.
        public string RockDefenseType = "asteroid";
        public float RockHitPoints = 11f;
        public float He3RockHitPoints = 22f;
    }

    // Gate / docking / pod / economy / match-flow tuning (world.yaml `mechanics:`).
    // Server-side only; durations are seconds.
    public sealed class WorldMechanicsTuning
    {
        public float AlephTriggerRadius = 18f; // size of a gate's middle: absorbs bolts and missiles, and sets how far out a warping ship appears (where ships warp: AlephShape)

        // (also the radius of the solid gate-mouth sphere that absorbs bolts/missiles — see FireBolt)
        public float WarpExitOffset = 60f; // how far beyond the destination mouth a ship exits
        public float WarpExitJitter = 0.12f; // per-axis random spread on the exit cone
        public float DockRadiusFrac = 0.9f; // dock when within this fraction of your OWN base radius
        public float LoadMassScale = 1.2f; // flight mass per unit of authored part/missile/pack mass; 0 = bare hull
        public float MountSeconds = 5f; // how long a part mounted in flight takes to arm
        public float LaunchSpeed = 80f; // u/s catapult out of the docking-exit hardpoint on spawn
        public float RescueRadiusMult = 4f; // pod pickup distance, × ship collision radius
        public float PodEjectSpeed = 90f; // u/s initial fling (decays to Pod.MaxSpeed)
        public float PodEjectSpin = 5f; // rad/s initial tumble (decays via angular drag)
        public float PodLifetimeSeconds = 200f; // how long a pod keeps its pilot alive; 0 = forever

        // Dispenser eject geometry — where a charge leaves the ship. Server-only like the rest of
        // this block: the RESULTING position is what streams, so the client never mirrors these.
        public float ChaffEjectOffset = 4f; // u aft of the hull the puff appears
        public float ChaffEjectVelInherit = 0.5f; // fraction of the ship's velocity the puff keeps
        public float ChaffEjectKick = 10f; // u/s extra aft kick so the puff lags behind
        public float MineEjectClearance = 4f; // u past the field's cloud-radius the cluster centre sits
        public float ProbeEjectClearance = 2f; // u past (ship radius + probe hit radius) — no self-kick
        public float ReconnectGraceSeconds = 5f; // dropped ship held for reconnect reclaim
        public float EndedToLobbySeconds = 6f; // after match end before returning to the lobby
    }

    // Wreck-salvage tuning (world.yaml `salvage:`): what a destroyed combat hull leaves behind, how
    // the dropped items fly/settle, and how a passing ship collects them. Server-side only — items
    // are server-authoritative entities (the client renders the streamed rows, it never simulates
    // them), so like ai/combat/mechanics this block never rides the wire. The initializers below ARE
    // the stock values, so an omitted block or field always means "stock".
    public sealed class WorldSalvageTuning
    {
        public float DropChance = 0.5f; // per ITEM (each gun, the magazine, each cargo kind rolls alone)
        public bool DropFromDrones = true; // PIG combat hulls drop too; off = player wrecks only

        // Eject impulse added to the wreck's own velocity along a random unit vector, so a kill
        // scatters its loot instead of stacking it on one point.
        public float EjectSpeed = 30f; // u/s
        public float EjectSpeedJitter = 10f; // ± u/s spread on that speed

        public float DragPerSecond = 0.4f; // velocity FRACTION retained per second (→ ~33 u scatter, rest in ~3.5 s)
        public float RestSpeed = 1.0f; // u/s below which an item parks (stops integrating)
        public float ItemRadius = 1.5f; // u, the item's collision sphere vs rocks/bases
        public float PickupRadius = 3.0f; // u, its contact sphere vs ships (>= ItemRadius)
        public float Restitution = 0.6f; // bounciness off rocks/bases/ships
        public float LifetimeSeconds = 180f; // sortie-scale litter: an uncollected item expires

        // What a pilot drops out of the hold leaves astern, and isn't picked up again at once.
        public float DropSpeed = 25f; // u/s
        public float DropLifetimeSeconds = 120f;
        public float DropPickupDelaySeconds = 2f; // for the ship that dropped it

        // Per-sector item cap; the OLDEST item in a full sector expires to make room. Keeps a
        // massacre from flooding one sector and keeps the frame's u8 count honest.
        public int MaxItemsPerSector = 64;
    }

    // Ripcord tuning (world.yaml `ripcord:`): the emergency jump to a team receiver — a base or a
    // deployed probe whose def carries a ripcord multiplier. Server-side only except MinDistance and
    // ShipEnergyPerCost, which the client needs to offer the same targets. Durations stay in SECONDS; the sim converts to ticks.
    public sealed class WorldRipcordTuning
    {
        public bool Enabled = true; // off = every ripcord request is refused
        public float BaseDelaySeconds = 10f; // countdown before the multipliers (see DelaySeconds)
        public float StationMultiplier = 1f; // a receiver base that authors no ripcord-multiplier
        public float ProbeMultiplier = 1.5f; // a receiver probe that authors none
        public float ShipMultiplier = 1f; // a receiver ship (HullRoles.CanRipcordTo)
        public float ShipEnergyPerCost = 40f; // energy a receiver ship pays per point of the jumper's RipcordCost
        public float MinDistance = 1500f; // u, a same-sector target nearer than this is not offered
        public float ArrivalStandoff = 60f; // u from a probe (or a base without an exit) the ship appears at
        public float ArrivalClearance = 25f; // u free of rocks, bases and ships an arrival point needs
        public int ArrivalCandidates = 12; // arrival points tried before taking the least-bad one
        public float ArrivalSignatureMult = 8f; // radar-signature spike as a ship arrives, seen by one vision sweep (1 = none)
        public float SpinYaw = 0.12f; // the countdown's slow involuntary turn, as a stick input 0..1
        public float SpinRoll = 0.08f;

        // THE countdown length: base delay × hull (ShipClassDef.RipcordMult) × target (BaseDef.RipcordMult or
        // WeaponDef.ProbeRipcordMult) ÷ the team's ripcord-time attribute, which Allegiance uses as a speed:
        // 1.15 = 15% faster.
        public float DelaySeconds(float hullMult, float targetMult, float teamMult) =>
            BaseDelaySeconds * hullMult * targetMult / teamMult;
    }

    // Map-seeding tuning (world.yaml `seeding:`): the ONE shared default set per asteroid shape
    // (field = shallow disc, belt = flattened ring), applied to any sector by its declared
    // `asteroids` kind, team-base placement, and the ROCK-CLASS seeding knobs (how many He3 /
    // special rocks a sector gets at world-gen). Server-side only — never streamed. The
    // initializers below ARE the stock values (must match the stock world.yaml), so an omitted
    // block or field always means "stock". Consumed by World map seeding + its ore-assignment pass.
    public sealed class WorldSeedingTuning
    {
        public float FieldFillFrac = 0.9f; // disc radius as a fraction of sector radius
        public float FieldFlatten = 0.1f; // disc half-thickness as a fraction of its radius
        public float FieldAreaDensity = 2.6e-6f; // rocks per unit² of disc footprint (at density 1)
        public float FieldRockMin = 40f;
        public float FieldRockMax = 100f;
        public float BeltInnerFrac = 0.25f; // belt inner radius / sector radius
        public float BeltOuterFrac = 0.95f; // belt outer radius / sector radius
        public float BeltFlatten = 0.13f; // belt half-thickness / sector radius
        public float BeltAreaDensity = 1.4e-5f; // rocks per unit² of annulus (at density 1)
        public float BeltRockMin = 40f;
        public float BeltRockMax = 100f;
        public float RockSizeSkew = 1.8f; // power-law size skew (> 1 biases toward small rocks)

        // Team garrison (home base) placement: radial band as a fraction of the sector radius,
        // plus total vertical jitter (position y is drawn in ±BaseYJitter/2).
        public float BaseInnerFrac = 0.14f;
        public float BaseOuterFrac = 0.3f;
        public float BaseYJitter = 80f;

        // ---- Minimum spawn spacing (enforced by rejection sampling at world-gen; a rock that
        // can't fit after a fixed number of attempts is dropped, so layouts stay per-seed
        // deterministic) ----

        // Minimum surface-to-surface gap between any two rocks, world units (0 = allow overlap).
        public float RockMinGap = 60f;

        // Minimum gap between a rock's surface and a base's collision sphere, world units (0 = off).
        public float BaseClearance = 250f;

        // Minimum centre-to-centre gap between two aleph gate mouths in the SAME sector, world units
        // (0 = allow them to land anywhere). Enforced by deterministic rejection sampling at world-gen
        // so two gates in one sector never overlap by chance. Unlike a rock, a gate is REQUIRED for
        // connectivity and is NEVER dropped — if no roll clears the gap the best-separated one is kept.
        public float AlephMinGap = 1800f;

        // Minimum gap between a rock's surface and a gate mouth, world units (0 = off), so a ship never comes
        // out of a gate into a rock. Best effort in a crowded sector, like AlephMinGap.
        public float AlephRockClearance = 150f;

        // ---- Rock-class seeding (which rocks become He3 / special at world-gen) ----

        // Guaranteed He3 rocks per ordinary sector (clamped to the sector's actual rock count).
        // Maps pin a sector's exact count via its per-sector `he3-count` — an authored override wins.
        public int He3PerSector = 4;

        // Guaranteed He3 count for a team's HOME sector (one that hosts a garrison). Home fields are
        // deliberately leaner than contested space so teams must push out to mine. MapLoader.ApplyTo
        // stamps this onto every garrison sector (as He3Count) that doesn't author its own
        // he3-count, so it is enforced uniformly across all maps without per-map authoring.
        public int He3PerHomeSector = 2;

        // RARE "special" rocks: after He3 selection, this many of the sector's remaining (top-ranked)
        // rocks become one of the cosmetic special classes (Carbonaceous/Silicon/Uranium); EVERY other
        // rock is common Regolith. Default 1 — a sector is overwhelmingly common rock sprinkled
        // with a handful of He3 and at most one special. Per-sector override: SectorConfig.SpecialCount.
        public int SpecialPerSector = 1;

        // Chance (0..1) that a HOME (garrison) sector receives its special rocks at all. Default 0 —
        // home fields hold no landmark rock; teams find them in contested space. Rolled once per
        // garrison sector from a deterministic per-sector sub-RNG (same world seed → same outcome).
        // A map-authored per-sector special-count bypasses the roll entirely.
        public float HomeSpecialChance = 0f;

        // Relative weights deciding which special CLASS each seeded special rock becomes
        // (Carbonaceous/Silicon/Uranium). Default is uniform (equal thirds) — the historical behavior.
        // A map may override this per sector (WorldSectorConfig.SpecialWeights). world.yaml
        // `seeding.special-weights` sets this default. Independent of SpecialPerSector (how MANY).
        public SpecialWeights SpecialWeights = new();

        // The rare special rocks (Carbonaceous/Silicon/Uranium — NOT He3) are landmark-sized: their spawn
        // radius (collision + visual) is multiplied by this so they stand out from the common field. 1 =
        // no change; 1.6 = 60% bigger. He3 and common Regolith keep their rolled size.
        public float SpecialRockRadiusMult = 1.6f;

        // Keep a special rock's OVERSIZED surface at least this many world units inside the sector
        // boundary, so a landmark rock never spawns half-outside the sector. World-gen picks each special
        // from rocks whose pos.Length() + rockRadius·SpecialRockRadiusMult + margin <= sectorRadius,
        // preferring rank order; if too few qualify the most-interior of the rest fill in, so the
        // guaranteed special count is never reduced. Decided from per-rock positions only (never the
        // shared world-gen RNG), so the rock/aleph layout for a pinned seed is unaffected. 0 = off
        // (specials may land anywhere — the pre-margin behavior).
        public float SpecialEdgeMargin = 200f;
    }

    // Mining + ore economy tuning (world.yaml `mining:`) — harvest/economy mechanics only; the
    // rock-CLASS seeding knobs (He3/special counts) live in WorldSeedingTuning. Server-side only —
    // like ai/combat/mechanics/seeding, Protocol.BuildDefs deliberately does NOT stream this (ore
    // state and the miner economy are server-authoritative; the client only sees the results). The
    // initializers below ARE the stock values (starting tunes), so an omitted block or field always
    // means "stock". Durations are seconds. Consumed by World's ore-assignment pass + the miner sim.
    public sealed class WorldMiningTuning
    {
        public int MaxMinersPerTeam = 4; // cap on live AI miners a team may field at once
        public float HarvestRatePerSecond = 1f; // ore units a miner pulls from a rock per second
        public float CreditsPerOreUnit = 80f; // team credits granted per ore unit offloaded at base

        // He3 on the map for every team it seats, shared out over the He3 rocks in proportion to the band
        // below. 0 = no total: the band is then each rock's ore as it stands.
        public float OrePerTeam = 1400f;
        public float OreRegrowthPerMinute = 0.01f; // part of a rock's MISSING ore that grows back each minute
        public float OffloadDelaySeconds = 5f; // dwell after an offload before the miner relaunches

        // Per-He3-rock ore capacity BAND. A rock's capacity scales with its size: the volume fraction
        // of its radius across the field rock-size range picks a point in [min, max] (a min-size rock
        // → min, a max-size rock → max), the sector's OreRichnessMult scales that, and the result is
        // CLAMPED hard back into [min, max] — so a tiny rock can never fall below the floor nor a giant
        // exceed the ceiling. A map or sector may override either bound (map-level ore-capacity-min/max
        // replace these defaults; a sector's own values win over the map).
        // With OrePerTeam set, these are shares of that total, not ore.
        public float OreCapacityMin = 80f;
        public float OreCapacityMax = 220f;

        // As a rock is mined its radius shrinks toward this fraction of its spawn radius (never below,
        // never vanishing); the CurrentRadius shrink is volume-proportional (see World.SetOreRemaining).
        public float ShrinkFloorFrac = 0.4f;

        // Distance from a target rock's surface within which a miner harvests, world units.
        public float MinerStandoff = 60f;

        // A miner whose hull drops below this fraction of its max abandons mining and returns to
        // base (it relaunches at full health after docking). 0 disables the retreat.
        public float RetreatHealthFrac = 0.8f;
    }

    // Constructor / base-building tuning (world.yaml `constructor:`) — the drone-wide beats of the
    // build sequence. Server-side only, never streamed (same contract as ai/combat/mechanics/mining).
    // The initializers ARE the stock values; an omitted block/field means "stock". Durations are
    // seconds, speeds world-units/second. The PER-STATION beats live on StationCatalogDef instead:
    // AlignTimeSeconds (dwell at the standoff shell) and BuildTimeSeconds (build-sphere duration).
    public sealed class WorldConstructorTuning
    {
        public float ProductionSeconds = 20f; // garrison production dwell after purchase, before launch

        // Creep speeds for the two slow legs of the build approach. These COMMAND a speed (throttle =
        // speed/hull-max), so they tune the visual pace directly — the travel legs (ToRock/MoveTo) still
        // fly at full hull speed.
        public float ApproachSpeed = 8f; // standoff shell -> surface contact (meshes touching)
        public float SinkSpeed = 3f; // surface contact -> embedded at SinkDepthFrac

        public float Standoff = 60f; // extra reach past the rock surface where ToRock "arrives" (align shell)

        // How deep the drone embeds, as the fraction of the rock radius it descends BELOW the surface
        // (stop shell at radius x (1 - frac) from center). Deep enough that the hull slips fully under
        // the surface and the rock itself occludes it.
        public float SinkDepthFrac = 0.3f;

        // Backstop: if the embed creep stalls (wedged on a weird hull, avoidance fighting the creep),
        // force the build to start after this long in the Sinking phase anyway.
        public float SinkBackstopSeconds = 30f;
    }

    // Build-pipeline tuning (world.yaml `build:`) — the per-garrison order queue shared by constructor
    // AND miner purchases from the docked Build tab. Ordered items sit QUEUED at 0% until a build slot
    // frees, then count down (Producing) and launch. Replaces the old per-base constructor cap; the
    // live-drone fleet cap (mining.max-miners-per-team) is a SEPARATE gate. QueueLimit is streamed to
    // the client (Build-tab gray-out); ParallelLimit is server-only (drives promotion). Defaults 4/4
    // preserve the prior constructor throughput. The initializers ARE the stock values.
    public sealed class WorldBuildTuning
    {
        public int ParallelLimit = 4; // ordered items a garrison BUILDS at once (1 = strictly one at a time)
        public int QueueLimit = 4; // total ordered (building + queued) a garrison may hold before the Build tab locks
    }

    // Per-pilot scoring tuning (world.yaml `scoring:`) — the weights behind the match scoreboard.
    // Server-side only and never streamed: the client only ever sees the RESULTING K/D/EJ/PTS rows
    // on MsgMatchStats, so a server may retune the weights with no client redeploy. A pilot's PTS is
    // the weighted sum below and a TEAM's score is exactly the sum of its pilots' points (this is
    // the only thing that feeds TeamState.Score). Kill credit goes to the LAST ENEMY PILOT whose
    // damage reached a HULL within CreditWindowSeconds — a PIG, a collision, the sector boundary or
    // an ownerless mine credits nobody (the loss still counts against the victim). Allegiance
    // semantics: losing your COMBAT SHIP is an EJECTION (you fly out in a pod), losing the POD is a
    // DEATH — so EJ >= D, and a pod that docks or is rescued is neither. The initializers ARE the
    // stock values; authoring 0 for a weight switches that award off without any code branch.
    public sealed class WorldScoringTuning
    {
        // How long a hull hit keeps kill credit alive. Age past this and the victim's death credits
        // nobody (the shooter left the fight long enough that the kill isn't theirs).
        public float CreditWindowSeconds = 10f;

        public int KillShip = 100; // enemy player's combat hull
        public int KillPod = 25; // enemy escape pod (player or PIG)
        public int KillDrone = 50; // enemy miner / constructor
        public int KillPig = 50; // enemy AI combat drone
        public int KillGarrison = 500; // killing blow on an enemy garrison
        public int KillOutpost = 250; // killing blow on an enemy forward base
        public int CaptureBase = 100; // taking an enemy base

        // Victim-side awards. Negative = a penalty; 0 = the loss is tracked (the EJ/D counters always
        // tick) but costs no points.
        public int Ejection = 0; // when YOUR combat ship is destroyed and you eject
        public int Death = -25; // when YOUR escape pod is destroyed
    }

    // Crew-served turret tuning (world.yaml `turret:`). Server-side: it only feeds the content
    // projection, which resolves it into the streamed HardpointDef.TurretSlewRad — the client never
    // sees this block, only the per-station result.
    public sealed class WorldTurretTuning
    {
        // Sustained slew rate (deg/s) of a turret station that authors no `slew-deg` of its own.
        // 0 = such stations are unlimited. Small motions are never limited either way
        // (TurretAim.SlewLimit's token bucket).
        public float DefaultSlewDeg = (float)TurretAim.DefaultSlewDeg;
    }

    // Stable content IDENTIFIERS the engine branches on. These are NOT tunable content — the actual
    // stat values (ships/weapons/bases/world) are authored in the YAML content bundle and loaded at
    // boot (server/Content/ContentLoader), never hardcoded here. These ids are reserved conventions
    // the sim references directly.
    public static class GameContent
    {
        // Reserved ClassId for the escape pod's def. Pods are selected at runtime via the IsPod flag
        // (not a ShipClass), so this sits clear of real-hull ids (0,1,2,…).
        public const byte PodClassId = 255;

        // Weapon id for the stock scout gun (referenced by a ship's Weapon hardpoint). The sim
        // uses ScoutWeaponId as the PIG's representative gun for lead prediction.
        public const uint ScoutWeaponId = 0;

        // Ship/missile ids are monotonic from 1 (Simulation._nextShipId); base ids come from
        // World.Bases / the Welcome frame and are small (1/2). The top bit is otherwise unused by
        // either id space, so it marks a lock/target id as a BASE rather than a ship/missile — lets
        // LockTargetId / MissileSim.TargetShipId carry a base reference through the existing u64 wire
        // fields with no new message fields.
        public const ulong BaseLockFlag = 1UL << 63;

        public static bool IsBaseLock(ulong id) => (id & BaseLockFlag) != 0;

        public static ulong BaseLockId(ulong baseId) => BaseLockFlag | baseId;

        public static ulong BaseIdOf(ulong lockId) => lockId & ~BaseLockFlag;

        // The same marker one bit further down for a GATE: what a gate bomb locks onto. Server-made, never a client's
        // request.
        public const ulong GateLockFlag = 1UL << 61;

        public static bool IsGateLock(ulong id) => (id & (BaseLockFlag | AsteroidFocusFlag | GateLockFlag)) == GateLockFlag;

        public static ulong GateLockId(ulong gateId) => GateLockFlag | gateId;

        public static ulong GateIdOf(ulong lockId) => lockId & ~GateLockFlag;

        // Asteroid focus id encoding — mirrors the BaseLock scheme one bit down. Rock ids and
        // ship/missile ids come from independent counters and can collide numerically, so an
        // autopilot/focus reference to an ASTEROID sets bit 62 to disambiguate the kind. This is a
        // navigation-only marker (asteroids are never missile-lock targets); the focus->LockTargetId
        // path strips a rock-encoded id to 0 so it never reaches the missile lock system.
        public const ulong AsteroidFocusFlag = 1UL << 62;

        public static bool IsAsteroidFocus(ulong id) => (id & AsteroidFocusFlag) != 0;

        public static ulong AsteroidFocusId(ulong asteroidId) => AsteroidFocusFlag | asteroidId;

        public static ulong AsteroidIdOf(ulong focusId) => focusId & ~AsteroidFocusFlag;
    }
}
