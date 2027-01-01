// =====================================================================
//  NetTypes.cs — CLIENT-SIDE RENDER ROW DTOs
//
//  Plain replacements for the SpacetimeDB-generated row types the renderer used to
//  consume (formerly SpacetimeDB.Types.Ship/Base/Asteroid/Aleph/Sector). The native
//  wire client (GameNetClient) decodes the server's authoritative frames into these,
//  and the rendering / prediction / interpolation stack reads them — exactly the shape
//  it already keyed off, so the transport swap leaves that stack untouched.
//
//  These are CLIENT-render DTOs only: the server holds its own authoritative state
//  (server/Sim/*). The client never invents these — every field is filled from a
//  frame the authoritative server sent.
//
//  Content DEFINITIONS (ShipClassDef/WeaponDef/BaseDef/HardpointDef/HardpointKind/
//  WorldConfig) live in the shared library (StellarAllegiance.Shared, shared/Defs.cs)
//  since the server and client compile the same source for them.
// =====================================================================

using StellarAllegiance.Shared;

namespace StellarAllegiance.Net
{
    // Ship class id. Order fixes the byte values on the wire: Scout=0, Fighter=1, Bomber=2.
    public enum ShipClass : byte
    {
        Scout,
        Fighter,
        Bomber,
    }

    // Match lifecycle phase (mirrors the snapshot phase byte: 0=Lobby, 1=Active, 2=Ended).
    public enum MatchPhase : byte
    {
        Lobby,
        Active,
        Ended,
    }

    // One live ship, as decoded from a snapshot record (server/Net/Protocol.cs WriteShip).
    public sealed class Ship
    {
        public ulong ShipId;
        public byte Team;
        public uint SectorId;
        public ShipClass Class;
        public float PosX,
            PosY,
            PosZ;
        public float VelX,
            VelY,
            VelZ;
        public float RotX,
            RotY,
            RotZ,
            RotW;
        public float AngVelX,
            AngVelY,
            AngVelZ;
        public float AbPower;
        public float Fuel;
        public float Health;
        public float Shield; // current energy-shield charge (0 if this hull has no shield)
        public float Mass;
        public uint LastInputTick;
        public uint LastFireTick;
        public byte MissileAmmo; // rounds left in the missile rack (0 if this hull has none)
        public byte LockState; // bit7 = locked, bits0-6 = lock progress 0..100
        public byte ChaffAmmo; // chaff puffs left in the dispenser
        public byte MineAmmo; // mine fields left in the dispenser
        public byte ProbeAmmo; // recon probes left in the dispenser
        public byte FuelPodAmmo; // reserve fuel pods in the hold (auto-consumed when the tank empties mid-boost)
        public byte RipcordLeft; // ripcord countdown left in 0.2 s steps (0 = not ripcording)

        // Energy / magazine / ammo-pack charges / cloak level (equipment PR), EXACT off the wire — the
        // pools the fire phase of LastInputTick STARTED with (after that tick's ammo step), not the
        // end-of-tick pools. The owner reconciles its ResourceMirror against them; a remote ship's bolt
        // rebuild replays that tick's fire gate on them (BoltRenderer.SpawnBoltFor).
        public ShipPools Pools;
        public byte ThreatLock; // being-locked warning: 0 none, 1 an enemy is locking me, 2 locked
        public bool IsPig; // AI combat drone (orthogonal to Kind — a PIG pod is IsPig && Kind.Pod)
        public bool Autopilot; // server-steered autopilot engaged (ShipFlagAutopilot) — owning client follows authority
        public ShipKind Kind; // the ship's ROLE (Combat/Pod/Miner/Constructor/Carrier), decoded from the flags byte
        public bool IsMining; // actively transferring ore (ShipFlagMining) — toggles per tick, drives the mining beam/roll VFX

        public bool BayOpen; // a carrier whose shield is down: ships fly through its bay

        // Derived role reads — Kind is the single source of truth, so the many pod/miner-aware call
        // sites keep working and can never disagree with it.
        public bool IsPod => Kind == ShipKind.Pod; // ejected escape pod
        public bool IsMiner => Kind == ShipKind.Miner; // AI mining ship — HUD tags it MINER

        // Pool reads for the HUD (a gunner's view of the captain's hull, a friendly target's cloak).
        public float Energy => Pools.Energy;
        public int Ammo => Pools.Ammo;
        public int AmmoPacks => Pools.AmmoPacks;
        public float CloakLevel => ShipResources.CloakFraction(Pools.Cloak); // fraction of signature hidden (0 = visible)
    }

    // One deployed minefield, decoded from MsgMinefields (server/Net/Protocol.cs WriteMinefield). The
    // client regenerates the mine cloud offsets from Seed via shared MinefieldLayout + Center; AliveMask
    // (CloudCount capped at 64) tracks which mines are still live. Streamed per anchor sector.
    public sealed class Minefield
    {
        public ulong FieldId;
        public uint WeaponId; // which WeaponDef (mine-kind) laid it — cloud/blast come from here
        public byte Team;
        public uint SectorId;
        public float CenterX,
            CenterY,
            CenterZ;
        public uint Seed;
        public uint ArmAtTick;
        public uint ExpireAtTick;
        public ulong AliveMask;
    }

    // One in-flight guided missile, decoded from MsgMissiles (server/Net/Protocol.cs WriteMissile).
    // Server-simulated + AOI-streamed; the client dead-reckons between updates and ages it out on
    // the matching MsgMissileGone.
    public sealed class Missile
    {
        public ulong MissileId;
        public uint WeaponId; // which WeaponDef (missile-kind) launched it — model/trail come from here
        public byte Team;
        public uint SectorId;
        public float PosX,
            PosY,
            PosZ;
        public float VelX,
            VelY,
            VelZ;
        public Vec3 Nose; // where it points: not where it is going while it turns or drifts
        public ulong TargetShipId; // the ship it is homing on (0 = coasting); HUD incoming-warning key
    }

    // One deployed recon probe, decoded from MsgProbes (server/Net/Protocol.cs WriteProbe). Streamed
    // to the owning team only; the server never moves a probe once dropped (no vel field — ProbeView
    // is stationary). Removed on the matching MsgProbeGone (reason 0 = expired).
    public sealed class Probe
    {
        public ulong ProbeId;
        public byte Team;
        public uint WeaponId; // probe-kind WeaponDef — model/sight-radius come from here
        public uint SectorId;
        public float PosX,
            PosY,
            PosZ;
        public uint TicksLeft; // remaining lifespan at the time this frame was sent
        public byte RipcordCharge; // ripcord energy left, percent
    }

    // One dropped wreck-salvage item, decoded from MsgSalvage (server/Net/Protocol.cs WriteSalvage).
    // Streamed per ANCHOR SECTOR on the minefield cadence, so the frame is always the full visible
    // set for that sector and anything missing from it is gone (see FrameApplier.ApplySalvage).
    // Unlike a probe an item drifts, so it carries a velocity the view dead-reckons between frames.
    public sealed class Salvage
    {
        public ulong SalvageId;
        public byte Kind; // 0 part (gun WeaponDef), 1 cargo (CargoItemDef), 2 loose rounds (rack WeaponDef)
        public uint ItemId; // WeaponDef id (kinds 0/2) or CargoItemDef id (kind 1) — selects mesh + label
        public byte Count; // charges (kind 1) / rounds (kind 2); 0 for a part
        public byte Team; // the WRECK's team — HUD tint only, both teams may collect
        public uint SectorId;
        public float PosX,
            PosY,
            PosZ;
        public float VelX,
            VelY,
            VelZ;
        public ushort TicksLeft; // remaining lifespan at the time this frame was sent (drives the expiry blink)
    }

    // A team base (from Welcome + streamed health frames).
    public sealed class Base
    {
        public ulong BaseId;
        public byte Team;
        public uint SectorId;
        public float PosX,
            PosY,
            PosZ;
        public float Health;
        public byte BaseTypeId; // v37: which base type (selects mesh/def)
        public Quat Rot; // turned in place (a teleport receiver); identity for every station with doors
    }

    // A field asteroid (static, from Welcome). Variant is the GLB mesh name (cosmetic). Radius is the
    // immutable SPAWN radius; CurrentRadius is the live (mined-down) size — the renderer/collision use
    // CurrentRadius so a shrunk rock reads at its actual size. RockClass mirrors Shared.RockClass;
    // OrePct is 0-100 (He3 fill) and 0 for every non-He3 rock. Live shrink arrives via MsgRockUpdate.
    public sealed class Asteroid
    {
        public ulong AsteroidId;
        public uint SectorId;
        public float PosX,
            PosY,
            PosZ;
        public float Radius;
        public string Variant = "";
        public float RotX,
            RotY,
            RotZ;
        public byte RockClass;
        public float CurrentRadius;
        public int OrePct;

        // Total He3 ore this rock can yield (server-authored capacity). Remaining ore =
        // round(OrePct/100 × OreCapacity). ≤ 0 means "no readout" (non-He3 rock).
        public float OreCapacity;
    }

    // An aleph warp gate (static, from Welcome).
    public sealed class Aleph
    {
        public ulong AlephId;
        public uint SectorId;
        public uint DestSectorId;
        public float PosX,
            PosY,
            PosZ;
    }

    // A sector (static, from Welcome). Sectors are origin-centered today (Center* = 0).
    public sealed class Sector
    {
        public uint SectorId;
        public string Name = "";
        public float CenterX,
            CenterY,
            CenterZ;
        public float Radius;

        // Authored 2D map-diagram position (minimap layout). Valid only when HasMapPos; otherwise the
        // minimap falls back to its deterministic ring layout.
        public bool HasMapPos;
        public float MapPosX,
            MapPosY;

        // Per-sector environment (sun/god-rays, nebula override, dust clouds), decoded from the sector
        // static. Null when the server sent no environment for this sector (legacy backdrop).
        public SectorEnv? Env;
    }

    // Client mirror of the server's streamed per-sector environment (Protocol.WriteSectorEnv). Raw
    // floats like the rest of these DTOs; the render driver (SectorEnvironment.cs) turns them into a
    // sun light (+ screen-space god rays keyed off GodRays), ray-marched dust, and a
    // nebula override (owned by Starscape). Sentinels from the wire: a zero sun direction = "keep the
    // static sun"; any color component < 0 = "use the client default".
    public sealed class SectorEnv
    {
        // Sun / god rays
        public bool HasSun;
        public float GodRays;
        public float SunDirX,
            SunDirY,
            SunDirZ; // origin→sun; (0,0,0) → keep static
        public bool HasSunColor;
        public float SunColorR,
            SunColorG,
            SunColorB;
        public float SunEnergy; // < 0 → default
        public float SunAmbient; // sector ambient/fill light energy; < 0 → client default
        public float PlanetLight; // how much the planets add to it, in their color; 0 = nothing, 1 = natural
        public float SunSize; // visible disc world-space width; < 0 → client default (Sun.DefaultSize)
        public float Bloom = 1f; // multiplier on the scene's authored glow intensity
        public float SunSpecular = -1f; // strength of the sun's highlights; < 0 → client default

        // Nebula override
        public bool HasNebula;
        public bool HasNebulaColorA;
        public float NebulaColorAR,
            NebulaColorAG,
            NebulaColorAB;
        public bool HasNebulaColorB;
        public float NebulaColorBR,
            NebulaColorBG,
            NebulaColorBB;
        public float NebulaIntensity; // < 0 → default
        public bool HasNebulaSeed;
        public uint NebulaSeed;
        public NebulaStyle NebulaStyle;
        public float NebulaDirX,
            NebulaDirY,
            NebulaDirZ; // main cloud direction; (0,0,0) → the seed decides
        public float NebulaSize = 1f;
        public float NebulaStars = 1f;

        // Background only; the server has settled every value.
        public SkyPlanet[] Planets = System.Array.Empty<SkyPlanet>();

        // Dust
        public bool HasDust;
        public bool HasDustColor;
        public float DustColorR,
            DustColorG,
            DustColorB;

        // 0..1 how opaque the dust renders (scales its extinction); the server also uses it to scale radar
        // attenuation. 1 = fully opaque for the authored amount (legacy look). Decoupled from cloud count.
        public float DustOpacity = 1f;
        public float DustDensity = 1f; // multiplier on the drawn thickness; radar ignores it
        public float DustBrightness = 1f; // multiplier on the light the dust throws back
        public DustCloud[] DustClouds = System.Array.Empty<DustCloud>();

        public AlephStyle Aleph; // look of the warp gates standing in this sector
    }

    // One seeded dust cloud (server-authoritative position; the sim attenuates radar/vision through it).
    public struct DustCloud
    {
        public float PosX,
            PosY,
            PosZ;
        public float Radius;
        public float Density;
    }

    // One lobby roster row, decoded from MsgLobbyState. Id is the server-assigned connection id
    // (matches the local player's id from Welcome, so the UI can mark "me"). HasShip = currently
    // flying.
    public readonly struct LobbyPlayer
    {
        public readonly int Id;
        public readonly string Name;
        public readonly byte Team;
        public readonly bool Ready;
        public readonly bool HasShip;

        // The player's currently-controlled ship id (0 = not flying). Lets the renderer map a
        // snapshot ship back to this pilot for the in-world nameplate.
        public readonly ulong ShipId;

        public readonly int PingMs; // round trip; 0 = not measured yet
        public readonly bool Away; // no key, mouse or stick for a while
        public readonly int? LadderPoints; // null = joined without an account
        public readonly byte Wing; // Wings; Wings.None = in none

        public LobbyPlayer(
            int id,
            string name,
            byte team,
            bool ready,
            bool hasShip,
            ulong shipId,
            int pingMs = 0,
            bool away = false,
            int? ladderPoints = null,
            byte wing = StellarAllegiance.Shared.Wings.None
        )
        {
            Wing = wing;
            PingMs = pingMs;
            Away = away;
            LadderPoints = ladderPoints;
            Id = id;
            Name = name;
            Team = team;
            Ready = ready;
            HasShip = hasShip;
            ShipId = shipId;
        }
    }

    // One available map, decoded from MsgMapList (sent once after Defs). Layout is what a StarChart draws.
    public sealed record MapInfo(
        string Name,
        string Mode,
        string SizeLabel,
        string SectorLabel,
        int GarrisonCount,
        StellarAllegiance.Ui.ChartMap Layout
    );

    // The server's standing notice (MsgServerNotice, v43). Today: "a newer release is staged and this
    // server will restart onto it once everyone has left" - the Game Lobby shows it as a banner. None
    // (the default) = nothing to show.
    public readonly record struct ServerNotice(byte Kind, string Version)
    {
        public static readonly ServerNotice None = new(ServerNoticeMessageKinds.None, "");

        public bool IsUpdatePending => Kind == ServerNoticeMessageKinds.UpdatePending;
    }

    // Aliases of the shared wire constants (StellarAllegiance.Shared.Net.ServerNoticeMessage), so UI code
    // reading a ServerNotice does not need the wire namespace.
    public static class ServerNoticeMessageKinds
    {
        public const byte None = StellarAllegiance.Shared.Net.ServerNoticeMessage.KindNone;
        public const byte UpdatePending = StellarAllegiance.Shared.Net.ServerNoticeMessage.KindUpdatePending;
    }

    // One chat line, decoded from MsgChatRelay. Scope is a ChatScope.
    public readonly struct ChatLine
    {
        public readonly byte Scope;
        public readonly byte FromTeam;
        public readonly string Name;
        public readonly string Text;
        public readonly int From; // the pilot who said it; ChatRelayMessage.Server = nobody did

        // Our own whisper come back to us: Name and FromTeam are then those of the pilot it went to.
        public readonly bool Sent;
        public readonly ushort Call; // a quick call (QuickCalls), which has a voice; 0 = typed

        public ChatLine(
            byte scope,
            byte fromTeam,
            string name,
            string text,
            int from = StellarAllegiance.Shared.Net.ChatRelayMessage.Server,
            bool sent = false,
            ushort call = 0
        )
        {
            Call = call;
            From = from;
            Sent = sent;
            Scope = scope;
            FromTeam = fromTeam;
            Name = name;
            Text = text;
        }
    }
}
