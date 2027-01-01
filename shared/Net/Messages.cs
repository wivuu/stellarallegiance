using System;
using System.Collections.Generic;

namespace StellarAllegiance.Shared.Net;

// =====================================================================
//  Messages.cs — every frame on the wire, both directions
//
//  A [WireMessage(id)] type's leading byte is its id; the public fields, in declaration order,
//  are the body (WireAttributes.cs has the encoding rules; tools/wire-gen emits the codec).
//  Ids are per direction: client→server and server→client each number from 1.
//
//  Delivery tiers (server/Net/OutboundChannel.cs) and cadences are NOT encoded here — a frame
//  is just bytes; the hub decides reliable vs lossy per send site. Layouts are byte-identical
//  to the pre-generator hand-written writers (tests/WireTest pins the goldens); a layout change
//  bumps Wire.ProtocolVersion.
// =====================================================================

// ---- client -> server -------------------------------------------------------------------------

// Every field is optional so an older client's shorter Hello still parses (the fields it did not
// send stay ""); the server decides what a missing token means for THIS listing.
[WireMessage(1)]
public partial struct HelloMessage
{
    [Wire(WireEnc.StrU8), WireOptional]
    public string Secret;

    [Wire(WireEnc.StrU8), WireOptional]
    public string Name;

    [Wire(WireEnc.StrU8), WireOptional]
    public string ReconnectToken;

    [WireOptional]
    public string JoinToken; // lobby-issued ES256 JWT (u16 length — it is ~300-400 B)

    public const int MaxJoinTokenBytes = 4096;
}

// 39 bytes with every gun on. Tick-stamped stick state; the server replays the held input on ticks without one.
[WireMessage(2)]
public partial struct InputMessage
{
    public uint Tick;
    public float Thrust;
    public float StrafeX;
    public float StrafeY;
    public float Yaw;
    public float Pitch;
    public float Roll;
    public byte Flags; // InputFlags bits
    public ulong LockTargetId; // Tab-target for server-authoritative missile lock
    public byte[] GunsOff; // the barrels whose guns are switched off

    public static InputMessage From(uint tick, in ShipInputState s) =>
        new()
        {
            Tick = tick,
            Thrust = s.Thrust,
            StrafeX = s.StrafeX,
            StrafeY = s.StrafeY,
            Yaw = s.Yaw,
            Pitch = s.Pitch,
            Roll = s.Roll,
            Flags = (byte)(
                (s.Firing ? InputFlags.Firing : 0)
                | (s.Boost ? InputFlags.Boost : 0)
                | (s.Firing2 ? InputFlags.Firing2 : 0)
                | (s.DropChaff ? InputFlags.DropChaff : 0)
                | (s.DropMine ? InputFlags.DropMine : 0)
                | (s.DropProbe ? InputFlags.DropProbe : 0)
                | (s.Cloak ? InputFlags.Cloak : 0)
                | (s.VectorLock ? InputFlags.VectorLock : 0)
            ),
            LockTargetId = s.LockTargetId,
            GunsOff = s.GunsOff ?? System.Array.Empty<byte>(),
        };

    public ShipInputState ToInput() =>
        new()
        {
            Thrust = Thrust,
            StrafeX = StrafeX,
            StrafeY = StrafeY,
            Yaw = Yaw,
            Pitch = Pitch,
            Roll = Roll,
            Firing = (Flags & InputFlags.Firing) != 0,
            Boost = (Flags & InputFlags.Boost) != 0,
            Firing2 = (Flags & InputFlags.Firing2) != 0,
            DropChaff = (Flags & InputFlags.DropChaff) != 0,
            DropMine = (Flags & InputFlags.DropMine) != 0,
            DropProbe = (Flags & InputFlags.DropProbe) != 0,
            Cloak = (Flags & InputFlags.Cloak) != 0,
            VectorLock = (Flags & InputFlags.VectorLock) != 0,
            LockTargetId = LockTargetId,
            GunsOff = GunsOff is { Length: > 0 } ? GunsOff : null,
        };
}

// Echoed straight back (PongMessage), so the client can time the round trip. It also tells the server what
// only the client knows about its pilot, for the roster.
[WireMessage(3)]
public partial struct PingMessage
{
    public uint Nonce;
    public ushort RoundTripMs; // as measured so far; 0 = not yet
    public bool Away; // no key, mouse or stick for a while
}

// Request to spawn a hull (honored only while Active). All tails are optional: a bare frame
// carries the hull default hold, the authored loadout and the hull's default equipment; a malformed
// tail parses as absent.
[WireMessage(4)]
public partial struct SpawnMessage
{
    public byte ShipClass;
    public ulong LaunchBaseId; // 0 = server default base

    [WireOptional]
    public CargoLoadDef[] Cargo;

    [WireOptional]
    public MountOverrideRecord[] Mounts; // only OVERRIDDEN slots

    [WireOptional]
    public EquipmentOverrideRecord[] Equipment; // only OVERRIDDEN equipment slots; absent = the hull default

    [WireOptional]
    public HoldItemRecord[] Spares; // packed in the hold, one a slot: Count is 1, a rack or a pack comes full
}

[WireMessage(5)]
public partial struct SetTeamMessage
{
    public byte Team;
}

[WireMessage(6)]
public partial struct SetReadyMessage
{
    public bool Ready;
}

[WireMessage(7)]
public partial struct ChatMessage
{
    public byte Scope; // ChatScope
    public int To; // the pilot a whisper is for; otherwise 0
    public string Text;
}

[WireMessage(8)]
public partial struct ByeMessage { }

[WireMessage(9)]
public partial struct SetTeamNameMessage
{
    public byte Team;
    public string Name;
}

[WireMessage(10)]
public partial struct SetMapMessage
{
    public string MapName;
}

// 27 bytes. Engage (mode 1) / disengage (mode 0) server-side autopilot toward a target.
[WireMessage(11)]
public partial struct SetAutopilotMessage
{
    public byte Mode;
    public byte Kind; // 0 ship, 1 base, 2 rock, 3 waypoint
    public ulong Id; // unencoded entity id; 0 for a waypoint
    public uint Sector; // waypoint sector
    public Vec3 Pos; // waypoint position
}

// 35 bytes. Command a friendly ship (F3 map right-click).
[WireMessage(12)]
public partial struct OrderMessage
{
    public ulong SubjectShipId;
    public byte TargetKind; // 0 ship, 1 base, 2 rock, 3 point, 4 sector, 255 clear
    public ulong TargetId;
    public uint Sector;
    public Vec3 Pos;
    public byte Verb; // OrderVerb; Auto = the one that suits the target
}

// 12 bytes. Commander research order at a friendly base.
[WireMessage(13)]
public partial struct ResearchMessage
{
    public byte Op; // 0 start-or-queue, 1 cancel-active, 2 cancel-on-deck
    public ulong BaseId;
    public ushort DevIndex;
}

// 10 bytes. Commander buys a constructor bound to a station type.
[WireMessage(14)]
public partial struct BuildConstructorMessage
{
    public byte StationTypeId;
    public ulong LaunchBaseId; // 0 = team default garrison
}

// 9 bytes. Commander cancels a still-producing constructor.
[WireMessage(15)]
public partial struct ConstructorCancelMessage
{
    public ulong ConstructorId;
}

// 9 bytes. Commander buys a mining drone at a garrison.
[WireMessage(16)]
public partial struct BuyMinerMessage
{
    public ulong LaunchBaseId; // 0 = team default garrison
}

// 10 bytes. Commander buys a drone of the DroneDef catalog.
[WireMessage(46)]
public partial struct BuyDroneMessage
{
    public byte DroneIndex;
    public ulong LaunchBaseId; // 0 = the first base it can launch from
}

// A docked captain advertises the hull they intend to launch, so teammates can claim one of its
// crew-served turret stations before it flies. Turrets is the FULL pick list (one entry per
// station, HpIndex = the station's hardpoint index), never a delta — the server re-resolves every
// pick against the team's tech and falls back to the authored gun per station. ClassId 0xFF
// retracts the intent and dissolves the crew.
[WireMessage(17)]
public partial struct HangarIntentMessage
{
    public byte ClassId; // 0xFF = clear
    public MountOverrideRecord[] Turrets;
}

// 7 bytes. Claim (Mode 1) or give up (Mode 0) a turret station on a teammate's docked ship. A join
// while already seated is a MOVE (the server vacates the old seat first); on Mode 0 the captain +
// seat fields are ignored.
[WireMessage(18)]
public partial struct CrewSeatMessage
{
    public byte Mode; // 0 leave, 1 join/move
    public int CaptainId;
    public byte SeatIndex;
}

// 18 bytes. A riding gunner's turret input (v42 crews slice 2): the ship-local ACTUAL aim — turret
// aim is CLIENT-AUTHORITATIVE, so this is where the gun IS, not a request the server traverses
// toward (the client caps its own look at the station's slew SPEED) — and the fire flag, sent at
// input rate while seated on a LAUNCHED ship. Held-input semantics — the server keeps the latest per
// gunner and fires on its own cadence while Flags carries Firing; the only thing it does to the aim
// is clamp it into the station's arc (TurretAim.Clamp), so a stale/forged aim can never fire through
// the hull. Tick is the sender's prediction tick (diagnostics only — turret fire never joins
// the deterministic flight step).
[WireMessage(19)]
public partial struct TurretInputMessage
{
    public uint Tick;
    public float AimX,
        AimY,
        AimZ;
    public byte Flags; // TurretAim.FlagFiring
}

// Start or cancel a ripcord (the emergency jump to a team receiver). The server picks the target, runs
// the countdown (ShipRecord.RipcordLeft) and moves the ship; it refuses with a chat notice.
[WireMessage(20)]
public partial struct RipcordMessage
{
    public byte Mode;
    public uint Sector; // ModeSector: the sector to arrive in; otherwise 0

    public const byte ModeCancel = 0;
    public const byte ModeSector = 1; // the best receiver in Sector
    public const byte ModeNearest = 2; // the nearest receiver by route
}

// Switch the shield of the carrier this pilot flies off or on (Simulation.Carriers.cs). Off opens the flight bay to
// other ships; on again starts from nothing, and waits until friends are out of the bay. Ignored on any other ship.
[WireMessage(51)]
public partial struct ShieldSwitchMessage
{
    public bool Down;
}

// Work the inventory in flight (Simulation.Inventory.cs). The server checks everything and answers a refusal with a
// pilot notice; the ship's loadout row shows the outcome.
[WireMessage(23)]
public partial struct LoadoutActionMessage
{
    public byte Action;
    public byte Mount; // ActionSwap, ActionLoadPack: a MountKind...
    public byte Index; // ...and which one of it
    public byte HoldIndex; // ActionSwap, ActionDrop: the selected hold item; Inventory.NoHoldItem = none
    public uint ItemId; // what the pilot saw there. If it is something else by now, nothing happens

    public const byte ActionSwap = 0; // with the selected item or the next that fits; else into the hold
    public const byte ActionDrop = 1;
    public const byte ActionReload = 2; // the rack and every bay
    public const byte ActionLoadPack = 3;
}

// Hand command of a side to another pilot on it: from its commander or the host.
[WireMessage(21)]
public partial struct MakeCommanderMessage
{
    public int ClientId;
}

// Take a pilot who isn't flying off their side: from its commander or the host. They may pick a side again.
[WireMessage(22)]
public partial struct RemovePilotMessage
{
    public int ClientId;
}

// A call from the quick chat menu (QuickCalls), and what it points at.
[WireMessage(28)]
public partial struct QuickCallMessage
{
    public byte Scope; // ChatScope: everyone, the team or the wing
    public ushort Call;
    public byte TargetKind; // PilotOrderMessage.Kind*: ship, base or rock; KindClear = at nothing
    public ulong TargetId;
}

// This pilot's answer to the order they were given (PilotOrderMessage.OrderId).
[WireMessage(24)]
public partial struct OrderReplyMessage
{
    public ushort OrderId;
    public byte Reply;

    public const byte Decline = 0;
    public const byte Accept = 1;
    public const byte Drop = 2; // accepted it first
}

// Call a vote on this pilot's side, or vote in the one that is on.
[WireMessage(25)]
public partial struct VoteMessage
{
    public byte Op;
    public ushort BallotId; // for a vote; otherwise 0

    public const byte ProposeMutiny = 0;
    public const byte ProposeResign = 1;
    public const byte Yes = 2;
    public const byte No = 3;
}

// Put a pilot in a wing: yourself, or as commander anyone on your side.
[WireMessage(26)]
public partial struct SetWingMessage
{
    public int ClientId;
    public byte Wing; // Wings
}

// A pilot's own money (WalletMessage).
[WireMessage(27)]
public partial struct PayMessage
{
    public byte Op;
    public int To; // OpGive, OpPayForShip: the teammate it is for, or Team
    public int Amount; // credits; for OpDonate 1 = my pay goes to the team, 0 = I keep it
    public byte ClassId; // OpAskForShip: the ship

    public const byte OpDonate = 0;
    public const byte OpGive = 1;
    public const byte OpAsk = 2; // a line in the team's chat
    public const byte OpAskForShip = 3; // Amount is all that is missing for it (MoneyRequestMessage)
    public const byte OpPayForShip = 4; // what To asks for; nothing unless they still ask for exactly Amount

    public const int Team = -1;
}

// ---- server -> client -------------------------------------------------------------------------

// The handshake: version + identity + reconnect token + the world statics this client may see
// (everything when fog is off; the team's discovered set under fog; nothing for a NoTeam joiner).
[WireMessage(1)]
public partial struct WelcomeMessage
{
    public byte Version; // Wire.ProtocolVersion — the client refuses a skewed server
    public int ClientId;
    public byte Team; // Wire.NoTeam until the pilot picks a side
    public uint Tick;
    public float Dt;
    public byte[] ReconnectToken; // rotated every Welcome; re-presented in the next Hello

    [WireCount(WireWidth.U16)]
    public SectorStatic[] Sectors;

    [WireCount(WireWidth.U16)]
    public BaseStatic[] Bases;

    [WireCount(WireWidth.U32)]
    public RockStatic[] Rocks;

    [WireCount(WireWidth.U16)]
    public AlephStatic[] Alephs;
}

[WireMessage(2)]
public partial struct YouAreMessage
{
    public ulong ShipId;
}

// The per-tick ship snapshot. The hub assembles the body from pre-serialized ShipRecord slices
// (one memcpy per AOI pick), so it writes this header by hand; the client reads the whole frame.
[WireMessage(3)]
public partial struct SnapshotMessage
{
    public uint Tick;
    public byte Phase; // 0 lobby, 1 active, 2 ended
    public byte Winner;

    [WireCount(WireWidth.U16)]
    public ShipRecord[] Ships;

    // id + tick + phase + winner + u16 count
    public const int HeaderSize = 9;
}

[WireMessage(4)]
public partial struct ShipGoneMessage
{
    public ulong ShipId;
    public byte Reason; // 0 destroyed/blast, 1 clean despawn, 2 fog lost-contact quiet fade, 3 match-end teardown (silent)
}

[WireMessage(5)]
public partial struct BasesMessage
{
    public BaseHealthRecord[] Bases;
}

[WireMessage(6)]
public partial struct PongMessage
{
    public uint Nonce;
}

// The full content defs, sent once after Welcome. The client keeps no compile-time fallback.
[WireMessage(7)]
public partial struct DefsMessage
{
    public IReadOnlyList<ShipClassDef> Ships;
    public IReadOnlyList<WeaponDef> Weapons;
    public IReadOnlyList<CargoItemDef> CargoItems;
    public IReadOnlyList<BaseDef> Bases;
    public WorldConfigWire World;

    // Techs stream FIRST among the catalogs and fix the u16 index space every TechList references.
    [WireCount(WireWidth.U16)]
    public IReadOnlyList<TechDef> Techs;

    [WireCount(WireWidth.U16)]
    public IReadOnlyList<DevelopmentDef> Developments;

    [WireCount(WireWidth.U16)]
    public IReadOnlyList<StationCatalogDef> Stations;

    public string FactionName;
    public AttrMod[] FactionAttributes; // sorted by attr byte

    // The equipment catalog (shields, afterburners, cloaks); an entry's list position is its
    // EquipmentId — what ShipClassDef.AllowedEquipment / DefaultEquipment reference. u16 count: the
    // default u8 would silently cap the list.
    [WireCount(WireWidth.U16)]
    public IReadOnlyList<EquipmentDef> Equipment;

    public IReadOnlyList<DroneDef> Drones; // an entry's list position is its drone index
    public IReadOnlyList<DefenseTypeDef> DefenseTypes; // the columns of WeaponDef.DamageVs, in its order
}

[WireMessage(8)]
public partial struct LobbyStateMessage
{
    public byte Phase;
    public byte Winner;
    public LobbyRowRecord[] Players;
    public TeamRowRecord[] Teams; // one per team (index = team byte): name + commander id; the count IS the team count
    public int HostId; // -1 when the server is empty
    public string SelectedMap;
    public string PlayedMap; // the map of the match that is on or just ended; "" in the lobby
    public int MatchSeconds; // how long the match has been on; -1 = none is
    public byte StartsIn; // seconds until the match starts; NotStarting = nothing is counting down
    public RulesRecord Rules;

    public const byte NotStarting = 255;
}

[WireMessage(9)]
public partial struct ChatRelayMessage
{
    public byte Scope; // ChatScope
    public byte FromTeam;
    public int From; // the pilot who said it; Server = nobody did
    public int To; // who a whisper is for (its sender gets a copy too); otherwise 0
    public string Name;
    public string Text;

    public const int Server = -1;
}

[WireMessage(10)]
public partial struct TeamStateMessage
{
    public TeamStateRecord[] Teams;
}

[WireMessage(11)]
public partial struct MissilesMessage
{
    public uint Tick;
    public MissileRecord[] Missiles;
}

// 18 bytes. Reason 0 expired, 1 impact.
[WireMessage(12)]
public partial struct MissileGoneMessage
{
    public ulong Id;
    public byte Reason;
    public ushort Sector;

    [Wire(WireEnc.Pos)]
    public Vec3 Pos;
}

// The client's anchor sector's fields; the u16 header lets an EMPTY frame prune stale fields.
[WireMessage(13)]
public partial struct MinefieldsMessage
{
    public ushort AnchorSector;
    public MinefieldRecord[] Fields;
}

// 19 bytes. One mine popped.
[WireMessage(14)]
public partial struct MineGoneMessage
{
    public ulong FieldId;
    public byte MineIndex;
    public byte Reason;
    public ushort Sector;

    [Wire(WireEnc.Pos)]
    public Vec3 Pos;
}

// 28 bytes. One-shot chaff spawn; the client expires it locally (no gone message).
[WireMessage(15)]
public partial struct ChaffMessage
{
    public ulong Id;
    public byte Team;
    public ushort Sector;

    [Wire(WireEnc.Pos)]
    public Vec3 Pos;

    [Wire(WireEnc.Half)]
    public Vec3 Vel;

    public uint WeaponId;
}

// Newly-scouted statics (fog), same record encodings as Welcome.
[WireMessage(16)]
public partial struct RevealMessage
{
    public BaseStatic[] Bases;

    [WireCount(WireWidth.U16)]
    public RockStatic[] Rocks;

    public AlephStatic[] Alephs;
    public SectorStatic[] Sectors;
}

// The team's last-known ghost set + radar-detected id list, both full-reconcile per frame.
[WireMessage(17)]
public partial struct ContactsMessage
{
    public ContactRecord[] Ghosts;
    public ulong[] Radar;
}

// The team's COMPLETE visible probe set (reconcile-by-omission).
[WireMessage(18)]
public partial struct ProbesMessage
{
    public ProbeRecord[] Probes;
}

// 18 bytes. Reason 0 expired, 1 cleanup, 2 destroyed.
[WireMessage(19)]
public partial struct ProbeGoneMessage
{
    public ulong Id;
    public byte Reason;
    public ushort Sector;

    [Wire(WireEnc.Pos)]
    public Vec3 Pos;
}

// The server's available maps + thumbnail layouts, sent once after Defs.
[WireMessage(20)]
public partial struct MapListMessage
{
    public MapCatalogRecord[] Maps;
}

// Join refused (sent right before the transport closes). The Code is what survives a WebRTC
// DataChannel close (which carries no reason); a WebSocket close ALSO carries the reason text, and the
// client prefers that text when it has it - so the strings below are part of the contract too. Both
// peers take them from here: they used to be typed out separately and had drifted ("join token
// required" on the server, "join token rejected" on the client), which hid the sign-in prompt.
[WireMessage(21)]
public partial struct RejectMessage
{
    public byte Code;

    public const byte CodeBadSecret = 1; // the shared-secret password was wrong / missing
    public const byte CodeJoinToken = 2; // a Verified listing wanted a lobby join token: none, or a bad one
    public const byte CodeUpdating = 3; // the server is restarting onto a new release (seconds) - retry

    public const string ReasonBadSecret = "bad secret";
    public const string ReasonJoinTokenRequired = "join token required";
    public const string ReasonJoinTokenRejected = "join token rejected";
    public const string ReasonUpdating = "server updating";
}

[WireMessage(22)]
public partial struct RockUpdateMessage
{
    public RockUpdateRecord[] Rocks;
}

[WireMessage(23)]
public partial struct MinerTargetsMessage
{
    public MinerTargetRecord[] Targets;
}

// PER-TEAM research orders; an omitted base is idle.
[WireMessage(24)]
public partial struct ResearchStateMessage
{
    public BaseResearchRecord[] Bases;
}

[WireMessage(25)]
public partial struct ConstructorBuildsMessage
{
    public ConstructorBuildRecord[] Builds;
}

// PER-TEAM constructor roster (producing + launched).
[WireMessage(26)]
public partial struct ConstructorStateMessage
{
    public ConstructorStateRecord[] Constructors;
}

[WireMessage(27)]
public partial struct RockGoneMessage
{
    public ulong[] RockIds; // used up by a finished base: they fade out under it
    public ulong[] BrokenIds; // shot apart: they blow up
}

// Full per-ship loadout table, reconcile-by-omission (an absent ship flies its authored loadout and
// its hull's DefaultEquipment).
[WireMessage(28)]
public partial struct ShipLoadoutMessage
{
    public ShipLoadoutRecord[] Ships;
}

// The match scoreboard ledger — a full replace on every send.
[WireMessage(29)]
public partial struct MatchStatsMessage
{
    public PilotStatsRecord[] Pilots;
    public TeamTallyRecord[] Teams;
}

// The wreck items in the client's anchor sector (reconcile-by-omission, minefield cadence).
[WireMessage(30)]
public partial struct SalvageMessage
{
    public ushort AnchorSector;
    public SalvageRecord[] Items;
}

// 26 bytes. Reason 0 expired, 1 match cleanup, 2 picked up by ByShipId.
[WireMessage(31)]
public partial struct SalvageGoneMessage
{
    public ulong Id;
    public byte Reason;
    public ushort Sector;

    [Wire(WireEnc.Pos)]
    public Vec3 Pos;

    public ulong ByShipId;
}

// PER-TEAM crew roster: every captain who advertised a crewable hull (docked) or is flying one,
// with all of its turret stations. A full reconcile — an omitted captain has no crew any more.
[WireMessage(32)]
public partial struct CrewMessage
{
    public CrewShipRecord[] Ships;
}

// Live turret state for the crewed ships this client can see (v42 crews slice 2): every MANNED
// station of every crewed ship in the client's sector within full-rate range of its AOI anchor, or
// that the client rides. Sent lossy on the ticks a turret's aim or fire changed; a seat missing from
// the frame keeps its last state client-side and resets to rest on the next MsgCrew that shows it
// open. The gunner's own seat is included (the client ignores it — it predicts its own aim/bolts).
[WireMessage(33)]
public partial struct TurretsMessage
{
    public uint Tick;
    public TurretRecord[] Turrets;
}

// A standing notice from the server itself (v43), as opposed to a chat line that scrolls away. Sent
// reliably to everyone when it changes and to every joiner after the lobby state, and it SURVIVES the
// mid-session re-Welcomes (match start, fog team change): the client clears it only on a new connection.
// Today there is one: the server has a newer release staged and will restart onto it as soon as it has
// been empty for a while (server/Update) - the Game Lobby shows that as a banner, so the players who
// are keeping the server alive know why they might want to move on. Kind 0 withdraws it.
[WireMessage(34)]
public partial struct ServerNoticeMessage
{
    public byte Kind;

    [Wire(WireEnc.StrU8)]
    public string Version; // KindUpdatePending: the release it will restart onto; otherwise ""

    public const byte KindNone = 0;
    public const byte KindUpdatePending = 1;
}

// One-shot ripcord flash: sent once where the ship leaves and once where it arrives. Lossy and fog-gated
// like MsgChaff — a missed one costs only the effect.
[WireMessage(35)]
public partial struct RipcordFxMessage
{
    public ulong ShipId;
    public byte Team;
    public ushort Sector;

    [Wire(WireEnc.Pos)]
    public Vec3 Pos;

    public byte Phase;

    public const byte PhaseDepart = 0;
    public const byte PhaseArrive = 1;
}

// The shots armed probes near this client fired this tick, all in the sector it is in. Lossy and sent whether or
// not it can see the probe: fire coming in is no secret. The client draws each one with the spread seed the server
// rolled it from (the probe's id, this tick, barrel 0).
[WireMessage(36)]
public partial struct ProbeShotsMessage
{
    public uint Tick;
    public ushort Sector;
    public ProbeShotRecord[] Shots;
}

// What a pilot (or the gunner riding with them) is told about the ship they are on, and nobody else is: whether
// the enemy sees it, who is hurting it, and its last missile. Reliable, sent when something in it changed (the
// radar half only moves on a vision sweep, twice a second).
[WireMessage(37)]
public partial struct AwarenessMessage
{
    public ulong ShipId; // the ship this is about
    public byte Flags;

    [Wire(WireEnc.Half)]
    public float Signature; // how far off it is seen, 1 = the listed ranges; 0 = not measured yet, or no fog of war

    public ulong WorstAttacker; // the ships that did it the most damage lately, 0 = none
    public ulong NextAttacker;
    public ulong LastMissile; // the last missile it fired, for the missile camera; 0 = none yet

    public const byte FlagSeen = 1; // an enemy team has it on radar
}

// An order given to this pilot (MsgOrder with their ship as its subject), so the client can target what it is
// about. Advice, like the chat line that goes with it. Reliable.
[WireMessage(38)]
public partial struct PilotOrderMessage
{
    public byte TargetKind; // as OrderMessage: 0 ship, 1 base, 2 rock, 3 point, 4 sector, 255 clear
    public ulong TargetId;
    public uint Sector; // where that is; 0 for a ship, which moves
    public Vec3 Pos;
    public string Text; // the order in words, as in the chat line
    public byte Verb; // OrderVerb
    public ushort OrderId; // for the answer (OrderReplyMessage)
    public string From; // the pilot who gave it

    public const byte KindShip = 0;
    public const byte KindBase = 1;
    public const byte KindRock = 2;
    public const byte KindPoint = 3;
    public const byte KindSector = 4;
    public const byte KindClear = 255;
}

// A ship just hit the one this pilot (or gunner) is on, shields included: at most twice a second per attacker
// (DamageTrack.HitTicks). The client marks that ship when it can see it. Reliable.
[WireMessage(39)]
public partial struct HitByMessage
{
    public ulong AttackerId;
}

// This pilot's ship just flew through a friendly carrier's bay and was repaired, refuelled and rearmed. Reliable.
[WireMessage(52)]
public partial struct CarrierLandingMessage
{
    public ulong CarrierId;
}

// A gate mouth that a resonator is going to blow up: sent once a second until it does. To everyone, since the
// charge is in plain view and a pilot may arrive in the middle of it. Reliable.
[WireMessage(40)]
public partial struct GateBlastMessage
{
    public ushort Sector;

    [Wire(WireEnc.Pos)]
    public Vec3 Pos; // the gate's
    public ushort Radius; // of the blast, u
    public byte SecondsLeft; // 0 = it goes off now
}

// The base that decided the match, sent once as it ends: the client closes on it (MatchFinale). Its team may never
// have scouted that base, and base health (MsgBases) is lossy, so neither can tell the client. Reliable.
[WireMessage(41)]
public partial struct MatchDecidedMessage
{
    public ulong BaseId;
    public bool Destroyed; // else it was captured, or raised in a conquest game
    public bool Conquest; // won by share of the major stations, the loser still has bases
    public bool Resigned; // the losing side gave up: the base still stands
}

// Somebody shot down a pilot, or a pilot shot something down: one line on everybody's screen. AI ships among themselves
// aren't told. Reliable.
[WireMessage(53)]
public partial struct KillMessage
{
    public int Victim; // connection id, or Nobody for a ship without a pilot
    public byte VictimTeam;
    public byte VictimClass; // the pod's for an escape pod
    public int Killer; // connection id, or Nobody: see KillerTeam
    public byte KillerTeam; // NoTeam = no ship did it: a collision, or the sector's edge
    public byte KillerClass;

    public const int Nobody = -1;
}

// Something a side should know about, wherever its pilots are. A chat line says the same. Reliable.
[WireMessage(54)]
public partial struct AlertMessage
{
    public byte Kind; // AlertKind
    public ushort Sector;
    public byte TargetKind; // PilotOrderMessage.KindShip or KindBase, or KindClear = nothing to point at
    public ulong TargetId;

    // For the spoken line: the base type this is about (a constructor's is the base it builds), or NoBase. A threat's is
    // its AlertThreat.
    public byte About;
    public bool Captured; // a base lost: taken, not destroyed
    public string Text;

    public const byte NoBase = byte.MaxValue;
}

// A line for the client to say aloud, to a whole side or one pilot. Reliable.
[WireMessage(58)]
public partial struct SpokenMessage
{
    public byte Line; // SpokenLine, which says what About is
    public byte About;

    public const byte AnyRock = byte.MaxValue;
}

// Somebody's quick call. Names its target only to pilots on the caller's own side. Reliable.
[WireMessage(55)]
public partial struct CallRelayMessage
{
    public byte Scope; // ChatScope
    public byte FromTeam;
    public int From;
    public string Name;
    public ushort Call; // QuickCalls
    public byte TargetKind; // as in QuickCallMessage
    public ulong TargetId;
    public ushort Sector; // where the target is; 0 = nothing to point at
}

// The vote on this pilot's side: sent when it starts, when somebody votes and when it is over. A commander who is to be
// replaced isn't shown it. Reliable.
[WireMessage(56)]
public partial struct BallotMessage
{
    public ushort Id; // 0 = no vote is on
    public byte Kind;
    public string Proposer;
    public byte SecondsLeft;
    public byte Yes;
    public byte No;
    public byte Waiting; // pilots who haven't voted
    public bool Voted; // this pilot has

    public const byte KindMutiny = 0;
    public const byte KindResign = 1;
}

// This pilot's own money, told to nobody else. Reliable, sent when something in it changed.
[WireMessage(57)]
public partial struct WalletMessage
{
    public int Balance;
    public bool Donates; // their share of a payday goes to the team
    public bool MayKeep; // the faction lets its pilots keep their pay
    public int MostOfAMate; // the most that one teammate could give them, without saying who
}

// A teammate, or this pilot, is short for a ship and asks the side for it. Reliable, to the whole side.
[WireMessage(59)]
public partial struct MoneyRequestMessage
{
    public int Pilot; // who asks; one request each
    public byte ClassId;
    public int Amount; // 0 = it is over: paid, launched, left or too old
}
