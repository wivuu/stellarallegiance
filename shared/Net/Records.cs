using System;
using System.Collections.Generic;

namespace StellarAllegiance.Shared.Net;

// =====================================================================
//  Records.cs — the entity / static / row records embedded in wire frames
//
//  Every type here is a [WireRecord]: its public fields, in declaration order, ARE the byte
//  layout (see WireAttributes.cs for the encoding rules) and tools/wire-gen emits the
//  Measure/Write/Read codec both ends compile. Server code FILLS these from its sim types
//  (Simulation.ShipSim → ShipRecord, ...); the Godot client READS them. Fixed-size records
//  expose a compile-time Size the hub strides its per-tick scratch buffers by.
//
//  Layouts are byte-for-byte the pre-generator hand-written ones (tests/WireTest pins them
//  against goldens), so this file is the single place a layout lives — bump
//  Wire.ProtocolVersion when one changes.
// =====================================================================

// Ship-record flags (ShipRecord.Flags). Role bits are mutually exclusive: Combat sets none.
public static class ShipFlags
{
    public const ushort Pig = 1; // AI combat drone (orthogonal to the role bits: a PIG pod is Pig | Pod)
    public const ushort Pod = 2; // ejected escape pod (ShipKind.Pod)
    public const ushort LockingMe = 4; // a missile-armed enemy is locking THIS ship
    public const ushort LockedMe = 8; // that lock completed — a launch can come any moment
    public const ushort Autopilot = 16; // server-steered autopilot engaged (owner follows authority)
    public const ushort Miner = 32; // AI mining ship (ShipKind.Miner)
    public const ushort Mining = 64; // that miner is actively moving ore this tick
    public const ushort Constructor = 128; // AI base-builder drone (ShipKind.Constructor)
    public const ushort Carrier = 256; // AI carrier drone (ShipKind.Carrier)
    public const ushort BayOpen = 512; // a carrier whose flight bay is open: its shield is down (Simulation.Carriers.cs)
}

// MsgInput flags byte (InputMessage.Flags).
public static class InputFlags
{
    public const byte Firing = 1;
    public const byte Boost = 2;
    public const byte Firing2 = 4; // secondary fire (missile launch)
    public const byte DropChaff = 8;
    public const byte DropMine = 16;
    public const byte DropProbe = 32;
    public const byte Cloak = 64; // cloak engaged: a held LEVEL (the toggle latch), sent every tick
    public const byte VectorLock = 128; // vector lock: a held LEVEL too. The byte is now full
}

// One ship snapshot record (82 bytes). Position is raw f32 and rotation a 20-bit smallest-three
// quaternion (exact enough to render a remote hull off directly — see the Pos comment below);
// rates/power/health are f16 (WireQuant), whose budget only feeds interpolation tangents and HUD;
// the resource pools are exact (see Pools).
[WireRecord]
public partial struct ShipRecord
{
    public ulong ShipId;
    public byte Team;
    public byte Class;
    public ushort Flags; // ShipFlags bits
    public ushort Sector;

    // Pose is carried at FULL precision: raw f32 position (the server's exact float) and a 20-bit
    // smallest-three quaternion. The older sector-local i16 position (0.25 u step) and 10-bit quat
    // (~0.17° step) were sized for the own-ship reconcile tolerances, but a REMOTE ship is rendered
    // straight off these samples: each sample's rounding error becomes a per-segment velocity/turn-rate
    // wobble at 20 Hz (~0.1 u/frame and ~0.05°/frame at 60 fps — tests/InterpTest 'quant' arm), plainly
    // visible up close and unacceptable on a hull a camera rides. +10 bytes per record.
    public Vec3 Pos;

    [Wire(WireEnc.QuatFine)]
    public Quat Rot;

    [Wire(WireEnc.Half)]
    public Vec3 Vel;

    [Wire(WireEnc.Half)]
    public Vec3 AngVel;

    [Wire(WireEnc.Half)]
    public float AbPower;

    [Wire(WireEnc.Half)]
    public float Fuel;

    // Flight mass: the hull plus what it carries. The server rounds its own value to a half first, so
    // the owner's prediction integrates the exact mass the server does.
    [Wire(WireEnc.Half)]
    public float Mass;

    [Wire(WireEnc.Half)]
    public float Health;

    [Wire(WireEnc.Half)]
    public float Shield;

    public uint LastInputTick;
    public uint LastFireTick;
    public byte MissileAmmo;
    public byte LockState; // bit7 = locked, bits0-6 = lock progress 0..100
    public byte ChaffAmmo;
    public byte MineAmmo;
    public byte ProbeAmmo;
    public byte FuelPodAmmo;
    public byte RipcordLeft; // ripcord countdown left, in 0.2 s steps (rounded up); 0 = not ripcording

    // The pools the FIRE PHASE of LastInputTick started with (after that tick's ammo step) — not the
    // end-of-tick pools (ShipResources' tick order). The owner reconciles its prediction ring against
    // them, and a remote row with LastFireTick == LastInputTick replays that tick's fire gate on them
    // to know exactly which mounts fired. Exact on the wire: f32 energy, u16 ammo, u8 packs, u16 cloak,
    // u16 ticks left on the pending ammo-pack load.
    public ShipPools Pools;

    // ---- Flag decoders shared by every reader (client rows, tests, bots) ----
    public bool IsPig => (Flags & ShipFlags.Pig) != 0;
    public bool Autopilot => (Flags & ShipFlags.Autopilot) != 0;
    public bool IsMining => (Flags & ShipFlags.Mining) != 0;
    public bool BayOpen => (Flags & ShipFlags.BayOpen) != 0;

    // 0 none, 1 an enemy is locking me, 2 locked.
    public byte ThreatLock =>
        (Flags & ShipFlags.LockedMe) != 0 ? (byte)2
        : (Flags & ShipFlags.LockingMe) != 0 ? (byte)1
        : (byte)0;

    // Role bits are mutually exclusive; Combat (no bit) is the default.
    public ShipKind Kind =>
        (Flags & ShipFlags.Carrier) != 0 ? ShipKind.Carrier
        : (Flags & ShipFlags.Constructor) != 0 ? ShipKind.Constructor
        : (Flags & ShipFlags.Miner) != 0 ? ShipKind.Miner
        : (Flags & ShipFlags.Pod) != 0 ? ShipKind.Pod
        : ShipKind.Combat;

    // The flags for a ship in the given state — the one rule both the writer and any test
    // that fabricates a record use.
    public static ushort FlagsFor(
        bool isPig,
        ShipKind kind,
        byte threatLockState,
        bool autopilot,
        bool harvesting,
        bool bayOpen = false
    )
    {
        ushort f = 0;
        if (isPig)
            f |= ShipFlags.Pig;
        f |= kind switch
        {
            ShipKind.Pod => ShipFlags.Pod,
            ShipKind.Miner => ShipFlags.Miner,
            ShipKind.Constructor => ShipFlags.Constructor,
            ShipKind.Carrier => ShipFlags.Carrier,
            _ => (ushort)0,
        };
        if (threatLockState >= 1)
            f |= ShipFlags.LockingMe;
        if (threatLockState >= 2)
            f |= ShipFlags.LockedMe;
        if (autopilot)
            f |= ShipFlags.Autopilot;
        if (harvesting)
            f |= ShipFlags.Mining;
        if (bayOpen)
            f |= ShipFlags.BayOpen;
        return f;
    }
}

// One in-flight guided missile (41 bytes).
[WireRecord]
public partial struct MissileRecord
{
    public ulong MissileId;
    public uint WeaponId;
    public byte Team;
    public ushort Sector;

    [Wire(WireEnc.Pos)]
    public Vec3 Pos;

    [Wire(WireEnc.Half)]
    public Vec3 Vel;

    [Wire(WireEnc.Half)]
    public Vec3 Nose; // where it points and its engine pushes: not where it is going while it turns or drifts

    public ulong TargetShipId; // the ship it is homing on (0 = coasting)
}

// One deployed minefield (41 bytes). The client regenerates the cloud from Seed + Center
// (shared MinefieldLayout); AliveMask (CloudCount <= 64) self-heals a missed MsgMineGone.
[WireRecord]
public partial struct MinefieldRecord
{
    public ulong FieldId;
    public uint WeaponId;
    public byte Team;
    public ushort Sector;

    [Wire(WireEnc.Pos)]
    public Vec3 Center;

    public uint Seed;
    public uint ArmAtTick;
    public uint ExpireAtTick;
    public ulong AliveMask;
}

// One deployed recon probe (32 bytes). Full-precision position: probes are stationary and rare.
[WireRecord]
public partial struct ProbeRecord
{
    public ulong ProbeId;
    public byte Team;
    public uint WeaponId;
    public ushort Sector;
    public Vec3 Pos;
    public uint TicksLeft; // an EWS Probe's hour doesn't fit 16 bits
    public byte RipcordCharge; // ripcord energy left, in whole percent (100 = full, or a probe that needs none; 0 while it warms up)
}

// One shot of an armed probe (37 bytes).
[WireRecord]
public partial struct ProbeShotRecord
{
    public ulong ProbeId;
    public byte Team;
    public uint WeaponId; // the probe's own def, which is its gun's too
    public Vec3 Pos;
    public Vec3 Aim; // unit vector, before the shot's scatter
}

// One wreck-salvage item (29 bytes). It drifts, so it rides the cheap ship encodings.
[WireRecord]
public partial struct SalvageRecord
{
    public ulong Id;
    public byte Kind; // ItemKind
    public uint ItemId;
    public byte Count; // charges (kind 1) / rounds (kind 2); 0 for a part
    public byte Team; // the WRECK's team — HUD tint only

    [Wire(WireEnc.Pos)]
    public Vec3 Pos;

    [Wire(WireEnc.Half)]
    public Vec3 Vel;

    public ushort TicksLeft;
}

// One fog ghost contact (28 bytes): a last-known enemy position frozen at the last stream.
[WireRecord]
public partial struct ContactRecord
{
    public ulong ShipId;
    public byte Team;
    public byte Cls;
    public ushort Sector;
    public Vec3 Pos;

    [Wire(WireEnc.Angle, Range = MathF.PI)]
    public float Yaw;

    [Wire(WireEnc.Angle, Range = MathF.PI / 2f)]
    public float Pitch;
}

// One live rock-shrink delta (13 bytes).
[WireRecord]
public partial struct RockUpdateRecord
{
    public ulong RockId;
    public float CurrentRadius;
    public byte OrePct;
}

// Which rock an actively-mining miner is harvesting (16 bytes).
[WireRecord]
public partial struct MinerTargetRecord
{
    public ulong ShipId;
    public ulong RockId;
}

// One constructor drone aligning/sinking/building on a rock (20 bytes).
[WireRecord]
public partial struct ConstructorBuildRecord
{
    public ulong ShipId;
    public ulong RockId;
    public byte Phase; // 0 align, 1 sink, 2 build

    [Wire(WireEnc.Half)]
    public float Progress; // 0..1
    public byte BaseTypeId; // what it builds
}

// Streamed base hull and shield (16 bytes).
[WireRecord]
public partial struct BaseHealthRecord
{
    public ulong BaseId;
    public float Health;
    public float Shield;
}

// One row of a team's constructor roster (43 bytes).
[WireRecord]
public partial struct ConstructorStateRecord
{
    public ulong Id; // slot ordinal (what a cancel names)
    public byte StationTypeId; // Product Carrier / Layer: the drone index instead
    public byte State; // 0 producing/1 idle/2 to-rock/3 move/4 align/5 sink/6 build/8 queued
    public uint StartTick;
    public uint DurationTicks;
    public ulong TargetId;
    public BuildProduct Product;
    public ulong LaunchBaseId;
    public ulong ShipId; // launched drone's ship id (0 while queued/producing)
}

// One in-flight research order (10 bytes).
[WireRecord]
public partial struct ResearchActiveRecord
{
    public ushort DevIndex;
    public uint StartTick;
    public uint DurationTicks;
}

// Research orders at one base: active slots + the optional on-deck queue slot.
[WireRecord]
public partial struct BaseResearchRecord
{
    public ulong BaseId;
    public ResearchActiveRecord[] Active;
    public ushort? OnDeck;
}

// One item in a ship's cargo hold (6 bytes).
[WireRecord]
public partial struct HoldItemRecord
{
    public byte Kind; // ItemKind
    public uint ItemId;
    public byte Count;
}

// One ship's effective loadout: per-barrel weapon ids in hardpoint declaration order + hold +
// the crew-served turret guns + the equipment in each slot.
[WireRecord]
public partial struct ShipLoadoutRecord
{
    public ulong ShipId;
    public uint[] WeaponIds; // uint.MaxValue = emptied slot
    public HoldItemRecord[] Hold;

    // The gun at each crew-served TURRET STATION, in hardpoint declaration order (empty = the hull
    // has no stations). REQUIRED, not [WireOptional]: an optional tail reads "absent" as
    // "nothing left in the reader", which inside an array element would swallow the rows after it.
    public uint[] TurretWeaponIds;

    // The EFFECTIVE equipment, indexed by slot (EquipmentDef.Slot*: shield, afterburner, cloak) —
    // EquipmentDef.SlotCount entries; NoEquipment = the slot is empty. REQUIRED for the same reason
    // as TurretWeaponIds.
    public ushort[] EquipmentIds;

    // The cargo line in the ship's one probe bay (EWS, ripcord or rescue probe); 0 = never carried any. The
    // snapshot's ProbeAmmo is only a count, so this is what tells the owner's HUD which probe it is.
    public uint ProbeCargoId;

    // The same for its one mine bay (Prox Mine or Mine Pack).
    public uint MineCargoId;

    // And for its one chaff dispenser (Counter or Hvy Counter).
    public uint ChaffCargoId;

    // The sim tick each part is armed at, laid out as MountReady says; empty = nothing was mounted in flight.
    public uint[] ReadyTicks;

    // The barrels whose guns the pilot has switched off.
    public byte[] GunsOff;
}

// One team's low-rate economy / research state.
[WireRecord]
public partial struct TeamStateRecord
{
    public byte Team;
    public int Credits;
    public int Score;
    public byte[] UnlockedClasses; // ClassIds this team may build (sorted)

    [WireCount(WireWidth.U16)]
    public ushort[] OwnedTechs; // indices into the streamed tech catalog (sorted)

    public byte[] OwnedCaps; // CapabilityId bytes (sorted)

    // Developments the team has finished, as indices into the streamed development catalog (sorted). A stat
    // upgrade may grant no tech, so OwnedTechs alone can't tell a finished one from an available one.
    [WireCount(WireWidth.U16)]
    public ushort[] CompletedDevs;
    public byte DiscoveredRockClasses; // RockClass bitmask; 0xFF when fog is off
    public byte MinerCount;
    public byte MinerCap;
    public byte BuildQueueLimit;
    public byte MajorStations; // that it holds: a side without one is out, and enough of them win a conquest game

    // The team's resolved team-wide stat multipliers (faction base × completed developments): only
    // the NON-NEUTRAL entries (!= 1.0), sorted by attribute byte, exact f32 as the sim stores them —
    // so the client resolves every effective maximum (MaxEnergy, ship shields) from the sim's bits.
    // Empty until the match seeds them. REQUIRED, not [WireOptional]: this record is an array element.
    public AttrMod[] Attributes;
}

// One lobby roster row.
[WireRecord]
public partial struct LobbyRowRecord
{
    public int Id; // server-assigned connection id
    public string Name;
    public byte Team;
    public bool Ready;
    public bool HasShip;
    public ulong ShipId; // controlled ship (0 = not flying)
    public ushort PingMs; // round trip; 0 = not measured yet
    public bool Away; // no key, mouse or stick for a while
    public int LadderPoints; // from the public lobby's ladder; NoPoints = joined without an account
    public byte Wing; // Wings; Wings.None = in none

    public const int NoPoints = int.MinValue;
}

// What this server plays by, for the lobby screen. The host's settings and chat commands decide it.
[WireRecord]
public partial struct RulesRecord
{
    public int StartingCredits;
    public byte ConquestPercent; // share of the major stations that wins; 0 = off
    public bool Fog;
    public bool Drones;
    public bool AiCommanders; // the AI commands every side
}

// One team's lobby row (index = team byte): display name + the commander's client id (-1 = side empty).
[WireRecord]
public partial struct TeamRowRecord
{
    public string Name;
    public int Commander;
}

// One pilot's scoreboard row.
[WireRecord]
public partial struct PilotStatsRecord
{
    public int ClientId;
    public string Name;
    public byte Team;
    public byte Flags; // bit0 = still connected

    [Wire(WireEnc.U16)]
    public int Kills;

    [Wire(WireEnc.U16)]
    public int Deaths;

    [Wire(WireEnc.U16)]
    public int Ejects;

    public int Points; // signed — a penalty can push a pilot negative

    public bool Connected => (Flags & 1) != 0;
}

// One team's tally of enemy bases destroyed and captured.
[WireRecord]
public partial struct TeamTallyRecord
{
    public byte Team;

    [Wire(WireEnc.U8)]
    public int Garrisons;

    [Wire(WireEnc.U8)]
    public int Outposts;

    [Wire(WireEnc.U8)]
    public int Captures; // enemy bases taken
}

// Authored 2D map-diagram position (minimap / lobby preview); absent → client auto layout.
[WireRecord]
public partial struct MapPosRecord
{
    public float X;
    public float Y;
}

// One sector of the lobby's map catalog thumbnail.
[WireRecord]
public partial struct MapSectorRecord
{
    public uint Id;
    public float Radius;
    public string Name;
    public MapPosRecord? MapPos;
    public byte[] BaseTeams; // one owning team per garrison; the position is deliberately secret
    public byte Asteroids; // AsteroidKind: how the rocks lie in the sector

    [Wire(WireEnc.U16)]
    public int Rocks; // how many there are

    public float Dust; // 0..1, SectorDust.Amount; 0 = clear
    public uint SunColor; // 0xRRGGBB, as are the colors below
    public uint SkyColor;
    public uint DustColor;
    public byte Planet; // the planet that fills the most sky, as PlanetType + 1; 0 = none
    public uint PlanetColor;
}

[WireRecord]
public partial struct MapLinkRecord
{
    public uint A;
    public uint B;
}

// One available map (name + metadata + thumbnail layout).
[WireRecord]
public partial struct MapCatalogRecord
{
    public string Name;
    public string Mode;
    public string SizeLabel;
    public string SectorLabel;

    [Wire(WireEnc.U8)]
    public int GarrisonCount;

    public MapSectorRecord[] Sectors;
    public MapLinkRecord[] Links;
}

// One hangar weapon-slot override on MsgSpawn (5 bytes).
[WireRecord]
public partial struct MountOverrideRecord
{
    public byte HpIndex;
    public uint WeaponId; // uint.MaxValue = leave the slot empty
}

// One hangar equipment-slot override on MsgSpawn (3 bytes): the part picked for one slot.
[WireRecord]
public partial struct EquipmentOverrideRecord
{
    public byte Slot; // EquipmentDef.Slot* (shield, afterburner, cloak)
    public ushort EquipmentId; // EquipmentDef.NoEquipment (0xFFFF) = launch with the slot explicitly EMPTY
}

// One crew-served TURRET STATION on a captain's ship (9 bytes): which gun it mounts and who mans
// it. SeatIndex is the station's HardpointDef.Index — the SAME index HangarIntentMessage's pick
// list and CrewSeatMessage speak, so one "station index" travels the whole round trip (the client
// labels it "T{SeatIndex+1}"). Stock hulls author turret indices 0..N-1 in declaration order, so it
// reads as the station ordinal too; the server maps index <-> slot (Simulation.TurretSlotOf /
// TurretStationIndex) so a hull that ever authors them out of order still resolves.
[WireRecord]
public partial struct CrewSeatRecord
{
    public byte SeatIndex;
    public uint WeaponId; // the gun this station fires (never NoWeapon — every station binds a gun)
    public int GunnerId; // the seated pilot's client id; -1 = open
}

// One crewable ship in the team's crew roster: the captain, the hull they intend to fly (or are
// flying), and every station. ShipId is 0 while the captain is still in the hangar and becomes the
// live ship id at launch — that is also the "can still be joined" flag (boarding is docked-only).
[WireRecord]
public partial struct CrewShipRecord
{
    public int CaptainId;
    public byte ClassId;
    public ulong ShipId; // 0 = docked (joinable); non-zero = in flight
    public CrewSeatRecord[] Seats;
}

// One MANNED turret station's live state (25 bytes, v42 crews slice 2): where the gunner aims and
// the last tick that gun fired. Aim is the gun's ship-local unit vector (stable under the captain's
// turns): the aim the gunner's client sent, after the server's arc clamp (TurretAim.Clamp) — turret
// aim is client-authoritative, so there is no lag between the two. LastFireTick is this station's
// own stamp — a remote client rebuilds the turret's bolt from (aim, ship pose, gun) exactly as
// BoltRenderer rebuilds a pilot's from ShipRecord.LastFireTick. Streamed per client in MsgTurrets
// (AOI-filtered, lossy) only for manned seats; an omitted seat means "unmanned, at rest".
[WireRecord]
public partial struct TurretRecord
{
    public ulong ShipId;
    public byte SeatIndex; // the station's HardpointDef.Index (the same index CrewSeatRecord speaks)
    public float AimX,
        AimY,
        AimZ;
    public uint LastFireTick; // 0 = never fired
}

// ---- World statics (Welcome + MsgReveal share these encodings — byte-identical, load-bearing) ----

// One base (50 bytes).
[WireRecord]
public partial struct BaseStatic
{
    public ulong Id;
    public byte Team;
    public uint Sector;
    public Vec3 Pos;
    public float Radius; // per-type radius
    public float Health; // live, or the team's remembered value under fog
    public byte BaseTypeId;

    // How the station is turned in place, exact (both peers collide with the turned hull).
    public float RotX;
    public float RotY;
    public float RotZ;
    public float RotW;
}

// One asteroid (51 bytes). Radius is the immutable SPAWN radius; CurrentRadius the mined-down size.
[WireRecord]
public partial struct RockStatic
{
    public ulong Id;
    public uint Sector;
    public Vec3 Pos;
    public float Radius;
    public byte Variant; // index into AsteroidShapes.Variants
    public float RotX;
    public float RotY;
    public float RotZ;
    public byte RockClass;
    public float CurrentRadius;
    public byte OrePct; // 0-100 for a He3 rock, else 0
    public float OreCapacity; // <= 0 = no readout
}

// One aleph warp gate (28 bytes).
[WireRecord]
public partial struct AlephStatic
{
    public ulong Id;
    public uint Sector;
    public uint DestSector;
    public Vec3 Pos;
}

// One sector: id, radius, display name, optional 2D map position, environment.
[WireRecord]
public partial struct SectorStatic
{
    public uint Id;
    public float Radius;

    // Historically written with BinaryWriter.Write(string) — 7-bit length prefix, not the u16 form.
    [Wire(WireEnc.Str7Bit)]
    public string Name;

    public MapPosRecord? MapPos;
    public SectorEnvWire Env;
}

// The streamed slice of a sector's environment: three optional blocks, each behind a presence byte, then
// the gate style and the planets.
// Colors use the (-1,-1,-1) sentinel for "client default"; a zero sun direction = "keep the static sun".
[WireRecord]
public partial struct SectorEnvWire
{
    public SunEnvWire? Sun;
    public NebulaEnvWire? Nebula;
    public DustEnvWire? Dust;
    public byte Aleph; // AlephStyle of the gates standing in this sector
    public PlanetEnvWire[] Planets; // null writes as none

    public bool Any => Sun is not null || Nebula is not null || Dust is not null || Aleph != 0 || Planets is { Length: > 0 };

    public static readonly Vec3 NoColor = new(-1f, -1f, -1f);
}

[WireRecord]
public sealed partial class SunEnvWire
{
    public float GodRays;
    public Vec3 Dir; // origin → sun; zero = keep static
    public Vec3 Color; // NoColor sentinel = client default
    public float Energy = -1f; // -1 = client default
    public float Ambient = -1f;
    public float DiscSize = -1f; // visible disc world-space width
    public float Bloom = 1f; // multiplier on the client's glow strength
    public float Specular = -1f; // strength of the sun's highlights; -1 = client default
    public float PlanetLight; // how much the sector's planets add to the ambient light; 0 = nothing, 1 = natural
}

[WireRecord]
public sealed partial class NebulaEnvWire
{
    public Vec3 ColorA;
    public Vec3 ColorB;
    public float Intensity = -1f;
    public uint? Seed;
    public byte Style; // NebulaStyle
    public Vec3 Dir; // unit direction of the main cloud; zero = the seed decides
    public float Size = 1f;
    public float Stars = 1f;
}

// One planet in the sky. The server settles whatever the map left out, so nothing here means "your default".
[WireRecord]
public sealed partial class PlanetEnvWire
{
    public byte Type; // PlanetType
    public byte Style; // index into Planets.StylesOf
    public uint Seed;
    public Vec3 Dir; // unit direction
    public float Distance;
    public float Radius;
    public Vec3 ColorA;
    public Vec3 ColorB;
    public float Atmosphere;
    public PlanetRingsWire? Rings;
}

[WireRecord]
public sealed partial class PlanetRingsWire
{
    public float Tilt; // degrees: 0 = edge-on, 90 = face-on
    public Vec3 Color;
}

[WireRecord]
public sealed partial class DustEnvWire
{
    public Vec3 Color;
    public float Opacity = 1f;
    public float Density = 1f; // multiplier on the drawn thickness only; radar ignores it
    public float Brightness = 1f; // multiplier on how brightly the dust is lit

    [WireCount(WireWidth.U16)]
    public DustCloudWire[] Clouds = Array.Empty<DustCloudWire>();
}

// One seeded dust cloud (20 bytes).
[WireRecord]
public partial struct DustCloudWire
{
    public Vec3 Pos;
    public float Radius;
    public float Density;
}

// The slice of WorldConfig the client receives (the rest is server-only tuning).
[WireRecord]
public partial struct WorldConfigWire
{
    public byte Id;
    public float SectorScale;
    public float AsteroidDensity;
    public bool DebugFreezeBrain;
    public bool DebugNoFire;
    public bool FogOfWar;
    public float RipcordMinDistance; // u, WorldRipcordTuning.MinDistance; negative = ripcord is off on this server
    public float RipcordShipEnergyPerCost; // WorldRipcordTuning.ShipEnergyPerCost
    public float StationShieldDown; // WorldStationTuning.ShieldDownFraction: below it a station can be captured
    public float LoadMassScale; // MechanicsTuning.LoadMassScale
}
