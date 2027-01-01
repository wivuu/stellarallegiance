using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;
using StellarAllegiance.Ui;

// The narrow seam the frame appliers use to reach the connection owner (GameNetClient) — the
// connect-progress notifications the applied Welcome drives, the socket cancel a protocol mismatch
// needs, and the public events the UI subscribes to on GameNetClient. Implemented EXPLICITLY there so
// the raise helpers stay off its public surface; the appliers hold this, never the whole node.
public interface INetClientHost
{
    void NotifyStage(ConnectionManager.ConnectStage stage);
    void NotifyConnected();
    void NotifyFailed(string reason);

    // Kill the live link (a protocol-mismatch Welcome refuses the server outright).
    void CancelSocket();

    void RaiseConnected();
    void RaiseDefsReceived();
    void RaiseLobbyChanged();
    void RaiseMatchStatsChanged();
    void RaiseMapListChanged();
    void RaiseServerNoticeChanged();
    void RaiseChat(ChatLine line);
    void RaiseKill(KillMessage kill);
    void RaiseAlert(AlertMessage alert);
    void RaiseSpoken(SpokenMessage line);
    void RaisePong(uint nonce);
}

// FrameApplier — the client's FRAME APPLICATION layer, lifted whole out of GameNetClient (T6).
//
// GameNetClient still owns the connection: the socket/DataChannel I/O on its background tasks, the
// connect-progress plumbing, the outbound Send API, and the main-thread drain loop in _Process. Every
// decoded frame it drains is handed here, on the MAIN THREAD (Godot scene-tree access is not
// thread-safe), and this class does the per-message-type apply: each frame is parsed by the SHARED
// generated codec (shared/Net/Messages.cs — the same layout the server compiles) and its fields are
// handed to the WorldRenderer's collaborators, the DefRegistry (via DefsApplier), and the lobby/HUD
// state the UI reads. Nothing here knows a byte offset.
//
// It also OWNS the state those handlers mutate — the per-entity decode caches (ships/missiles/
// minefields/probes/salvage), the local ship's authoritative ammo + lock readouts, and the lobby roster /
// map catalog / team names. GameNetClient forwards its public properties here, so nothing else in
// the client had to move.
//
// It reaches back to the connection owner through ONE narrow seam (INetClientHost): the connect-stage
// notifications, the socket cancel a protocol mismatch needs, and the public events the UI subscribes
// to on GameNetClient.
public sealed class FrameApplier
{
    private readonly INetClientHost _host;

    private WorldRenderer _world = null!;
    private DefRegistry _defs = null!;
    private DefsApplier _defsApplier = null!;

    public FrameApplier(INetClientHost host)
    {
        _host = host;
    }

    // Bind the scene collaborators once the tree is ready. The applier itself is constructed with the
    // host in GameNetClient's constructor so its forwarded properties are safe to read from any node's
    // _Ready, whatever order the scene readies in; no frame can arrive before this runs (frames only
    // flow after a connect, which is post-_Ready).
    public void Bind(WorldRenderer world, DefRegistry defs, DefsApplier defsApplier)
    {
        _world = world;
        _defs = defs;
        _defsApplier = defsApplier;
    }

    // ---- Local player identity (from Welcome / YouAre / the lobby roster) --------------------

    public ulong LocalShipId { get; private set; }
    public int LocalClientId { get; private set; }
    public byte MyTeam { get; private set; }

    // Lobby roster (from MsgLobbyState). Read by the Lobby overlay; LobbyChanged fires on update.
    public IReadOnlyList<LobbyPlayer> LobbyPlayers { get; private set; } = Array.Empty<LobbyPlayer>();

    // Session-global lobby state, carried on MsgLobbyState. One row per team (index = team byte): the
    // display name (the design's defaults until the server streams the real ones) and the commander's
    // client id (-1 = side empty/unknown — the commander is the only pilot whose orders AI vessels
    // execute; everyone else's are advisory). The team COUNT is whatever the server streams. HostId
    // is the server-designated host (first pilot on the server), -1 when unknown; SelectedMap is the
    // current/"next" map name.
    public IReadOnlyList<TeamRowRecord> Teams { get; private set; } =
        new[]
        {
            new TeamRowRecord { Name = "Iron Coil", Commander = -1 },
            new TeamRowRecord { Name = "Ash Syndicate", Commander = -1 },
        };
    public int TeamCount => Teams.Count;

    public string TeamNameOf(byte team) => team < Teams.Count ? Teams[team].Name : "";

    public int CommanderIdOf(byte team) => team < Teams.Count ? Teams[team].Commander : -1;

    public int HostId { get; private set; } = -1;

    // What the server last told us about the ship we are on (its ShipId says which).
    public AwarenessMessage Awareness { get; private set; }
    public TeamLink Link { get; } = new();
    public ulong LandedAt { get; private set; } // when our ship last landed on a carrier (Time.GetTicksMsec), 0 = never
    public Dictionary<ulong, ulong> HitBy { get; } = new(); // ship → when it last hit ours (Time.GetTicksMsec)

    // The server's standing notice (MsgServerNotice). Per CONNECTION, not per Welcome: the server
    // re-Welcomes mid-session (match start, a fog team change) without re-sending it, so it must survive
    // those - it is cleared only when a new connection attempt starts or the session is torn down.
    public ServerNotice ServerNotice { get; private set; } = ServerNotice.None;
    public string SelectedMap { get; private set; } = "";
    public string PlayedMap { get; private set; } = ""; // of the match that is on or just ended; "" in the lobby
    public RulesRecord Rules { get; private set; }

    // The match clock and the countdown to the next match, run on from the last roster. Null = there is none.
    private double? _matchStartedAt,
        _matchStartsAt;
    public double? MatchSeconds => Time.GetTicksMsec() / 1000.0 - _matchStartedAt;
    public double? StartsInSeconds => _matchStartsAt is double at ? Math.Max(0.0, at - Time.GetTicksMsec() / 1000.0) : null;

    // Available maps (from MsgMapList, sent once after Defs). Read by the Lobby sector pane + map
    // picker; MapListChanged fires when it arrives.
    public IReadOnlyList<MapInfo> Maps { get; private set; } = Array.Empty<MapInfo>();

    // Reconnect token (hex) the server minted in our last Welcome. Re-presented in the next
    // Hello so a reconnect after an unexpected drop can reclaim the ship the server held for us.
    // Persists across BeginConnect (so an auto-reconnect carries it); cleared only on a voluntary
    // Disconnect, where we explicitly give the ship up.
    public string ReconnectToken { get; private set; } = "";

    // ---- Per-entity decode caches -------------------------------------------------------------

    // Last-applied row per ship so updates hand the renderer (oldRow, newRow) — the shape its
    // LastFireTick bolt-synthesis and warp detection key off.
    private readonly Dictionary<ulong, Ship> _rows = [];

    // The row each ship held BEFORE its current one, kept so the next snapshot can refill it instead
    // of allocating: a ship's two Ship objects just trade places every snapshot. Safe because nothing
    // holds a row across frames — _rows and ShipRenderer._lastRow keep the current one, and every
    // (oldRow, newRow) consumer reads both inside the NetUpdateShip call.
    private readonly Dictionary<ulong, Ship> _spareRows = [];

    // Whole-set-replace streams refill these in place rather than building a fresh collection per
    // frame. The receiving store keeps the reference (or copies out of it), so each one has a single
    // writer (the apply below) and is only ever read between applies, on the main thread.
    private readonly Dictionary<ulong, ulong> _minerTargets = [];
    private readonly List<ConstructionRenderer.ConstructorBuild> _constructorBuilds = [];
    private readonly List<TeamStateStore.ConstructorStatus> _constructorStates = [];
    private readonly List<FogStore.GhostContact> _ghostScratch = [];
    private readonly List<ulong> _radarScratch = [];
    private readonly HashSet<ulong> _seenThisSnapshot = [];

    // Ships that came into view and are not built yet (InsertWaiting), with the tick of their newest record.
    private readonly Dictionary<ulong, (Ship Row, uint Tick)> _waiting = [];
    private readonly List<(float Distance, ulong ShipId)> _waitingOrder = []; // scratch

    // Ghost-ship heal deadline (0 = disarmed). Armed when a lobby roster claims we have NO ship
    // while a local ship row still exists — the normal explanation is a ShipGone still in flight
    // (roster broadcasts can race ahead of the per-tick gone drain), so wait a grace beat before
    // treating the local ship as a ghost and despawning it. A YouAre or a has-ship roster disarms.
    private double _ghostShipDeadline;
    private const double GhostShipGraceSec = 1.0;

    // Last-decoded in-flight missile per id (from MsgMissiles). Maintained by ApplyMissiles /
    // ApplyMissileGone and read by the HUD (incoming-missile warning) and render layer. Cleared
    // wherever _rows resets (reconnect / world rebuild / voluntary leave).
    private readonly Dictionary<ulong, Missile> _missileRows = [];

    // The three reconcile-by-omission set streams (the frame IS the complete visible set; anything
    // absent from it is gone): last-decoded row per id + the prune bookkeeping, one SetReconciler each.
    // Minefields: per anchor sector. Probes: the team's complete set across all sectors. Salvage: per
    // anchor sector, arriving every tick while items drift. All cleared wherever the other
    // per-connection caches reset (reconnect / world rebuild / leave).
    private readonly SetReconciler<Minefield> _minefields = new();
    private readonly SetReconciler<Probe> _probes = new();
    private readonly SetReconciler<Salvage> _salvage = new();

    // Last logged salvage row count, so ApplySalvage can log only when the set actually changes
    // size (a per-tick line would drown the log during a drift burst). -1 = nothing logged yet.
    private int _lastSalvageLogCount = -1;

    // Read by the missile render/HUD agent: the live missile set + the local ship's authoritative
    // missile ammo / lock state (decoded straight from its snapshot ShipRecord, not predicted).
    public IReadOnlyDictionary<ulong, Missile> MissileRows => _missileRows;
    public byte LocalMissileAmmo { get; private set; }
    public byte LocalLockState { get; private set; } // bit7 = locked, bits0-6 = lock progress 0..100

    // The local ship's authoritative chaff/mine dispenser ammo + being-locked threat state, decoded
    // from its snapshot ShipRecord (not predicted). Read by the HUD (WeaponsPanel / TargetMarkers).
    public byte LocalChaffAmmo { get; private set; }
    public byte LocalMineAmmo { get; private set; }
    public byte LocalProbeAmmo { get; private set; }
    public byte LocalFuelPodAmmo { get; private set; } // reserve fuel pods (auto-consumed on empty tank mid-boost)
    public byte LocalThreatLock { get; private set; } // 0 none, 1 being locked, 2 locked

    // Server tick the local ship last SPENT a charge of each cargo-fed launcher/dispenser, derived
    // from the ammo-byte edge in ApplySnapshot (0 = not since this ship launched). The HUD turns
    // these into the RELOADING readout via FireCadence.LoadIntervalTicks + the weapon's streamed
    // ReloadTicks; nothing gameplay-facing reads them (the server owns the gate).
    private uint _localMissileLoadTick;
    private uint _localChaffLoadTick;
    private uint _localMineLoadTick;
    private uint _localProbeLoadTick;
    public uint LocalMissileLoadTick => _localMissileLoadTick;
    public uint LocalChaffLoadTick => _localChaffLoadTick;
    public uint LocalMineLoadTick => _localMineLoadTick;
    public uint LocalProbeLoadTick => _localProbeLoadTick;

    // A drop stamps the spend tick; a rise (rearm on relaunch) clears the clock. Equal = untouched.
    private static void StampLoadTick(ref uint stamp, byte was, byte now, uint tick)
    {
        if (now < was)
            stamp = tick;
        else if (now > was)
            stamp = 0;
    }

    // True once a Welcome has populated the rendered world. A later Welcome arriving while this is
    // set is a reconnect, so ApplyWelcome rebuilds the world from server authority (see there).
    private bool _worldLoaded;

    // ---- Connection-lifecycle resets (called by GameNetClient) ---------------------------------

    // Clear all five per-entity render caches (ships, missiles, minefields, probes, salvage). Used by
    // the full connection resets (BeginConnect/Abort/Disconnect/GiveUpShip). The ApplyWelcome
    // reconnect path deliberately clears only four of these itself — see there.
    public void ClearEntityCaches()
    {
        _rows.Clear();
        _spareRows.Clear();
        _waiting.Clear();
        _missileRows.Clear();
        _minefields.Clear();
        _probes.Clear();
        _salvage.Clear();
        _lastSalvageLogCount = -1;
        _localMissileLoadTick = _localChaffLoadTick = _localMineLoadTick = _localProbeLoadTick = 0;
        Awareness = default;
        Link.Clear();
        HitBy.Clear();
    }

    // A fresh connect attempt (BeginConnect): forget the ship binding and the decode caches, but KEEP
    // the reconnect token so an auto-reconnect can still reclaim the ship the server is holding.
    public void BeginConnect()
    {
        LocalShipId = 0;
        ClearEntityCaches();
        ClearServerNotice(); // a reconnect to the same server is told again right after it joins
    }

    // Shared teardown for Abort/Disconnect: drop every per-connection value, including the roster,
    // host and map catalog. The caller raises LobbyChanged and resets the world afterwards.
    public void ResetSession()
    {
        LocalShipId = 0;
        LocalClientId = 0;
        ReconnectToken = "";
        _worldLoaded = false;
        ClearEntityCaches();
        _world.TeamState.Purse = TeamStateStore.NoWallet;
        LobbyPlayers = Array.Empty<LobbyPlayer>();
        HostId = -1;
        PlayedMap = "";
        _matchStartedAt = _matchStartsAt = null;
        Maps = Array.Empty<MapInfo>();
        ClearServerNotice();
    }

    private void ClearServerNotice()
    {
        if (ServerNotice == ServerNotice.None)
            return;
        ServerNotice = ServerNotice.None;
        _host.RaiseServerNoticeChanged();
    }

    // Abandon the ship the server may still be holding for us (clear the reconnect token) and drop the
    // stale world state, WITHOUT tearing the connection down. The caller resets the world afterwards.
    public void GiveUpShip()
    {
        ReconnectToken = "";
        _worldLoaded = false;
        LocalShipId = 0;
        ClearEntityCaches();
    }

    // Ghost-ship heal, run by GameNetClient's main-thread drain right after the frame batch: the
    // roster said we have no ship, the grace beat elapsed, and no ShipGone/YouAre arrived to resolve
    // it — drop the ghost like a clean despawn so the spawn hangar reopens instead of the client
    // being stuck "IN FLIGHT" forever.
    public void TickGhostHeal()
    {
        if (_ghostShipDeadline > 0 && Time.GetTicksMsec() / 1000.0 >= _ghostShipDeadline)
        {
            _ghostShipDeadline = 0;
            if (LocalShipId != 0 && _rows.ContainsKey(LocalShipId))
            {
                Log.Print($"[GameNet] dropping ghost local ship {LocalShipId} (roster says no ship; ShipGone missed?)");
                ApplyShipGone(LocalShipId, 1);
                LocalShipId = 0;
            }
        }
    }

    // ---- Frame dispatch (main thread) ----------------------------------------------------------

    // One whole frame per call. The leading byte is the message id (shared/Net/Messages.cs); each
    // case parses with the generated codec, which throws WireFormatException on a malformed frame —
    // the server is trusted, so a bad frame here is a bug, not an input to tolerate.
    public void Apply(ReadOnlySpan<byte> f)
    {
        if (f.Length == 0)
            return;
        switch (f[0])
        {
            case WelcomeMessage.MsgId:
                ApplyWelcome(WelcomeMessage.Parse(f));
                break;
            case YouAreMessage.MsgId:
                ApplyYouAre(YouAreMessage.Parse(f).ShipId);
                break;
            case SnapshotMessage.MsgId:
                ApplySnapshot(f);
                break;
            case ShipGoneMessage.MsgId:
            {
                var m = ShipGoneMessage.Parse(f);
                ApplyShipGone(m.ShipId, m.Reason);
                break;
            }
            case BasesMessage.MsgId:
                foreach (var b in BasesMessage.Parse(f).Bases)
                    _world.Bases.NetUpdateBaseHealth(b.BaseId, b.Health, b.Shield);
                break;
            case PongMessage.MsgId:
                _host.RaisePong(PongMessage.Parse(f).Nonce);
                break;
            case DefsMessage.MsgId:
                _defsApplier.Apply(DefsMessage.Parse(f));
                break;
            case LobbyStateMessage.MsgId:
                ApplyLobbyState(LobbyStateMessage.Parse(f));
                break;
            case AwarenessMessage.MsgId:
                Awareness = AwarenessMessage.Parse(f);
                break;
            case PilotOrderMessage.MsgId:
                Link.Take(PilotOrderMessage.Parse(f));
                break;
            case BallotMessage.MsgId:
                Link.Take(BallotMessage.Parse(f));
                break;
            case WalletMessage.MsgId:
            {
                var m = WalletMessage.Parse(f);
                _world.TeamState.Purse = new TeamStateStore.Wallet(m.Balance, m.Donates, m.MayKeep, m.MostOfAMate);
                break;
            }
            case MoneyRequestMessage.MsgId:
                Link.Take(MoneyRequestMessage.Parse(f));
                break;
            case AlertMessage.MsgId:
            {
                var m = AlertMessage.Parse(f);
                Link.Take(m);
                _host.RaiseAlert(m);
                break;
            }
            case SpokenMessage.MsgId:
                _host.RaiseSpoken(SpokenMessage.Parse(f));
                break;
            case CallRelayMessage.MsgId:
                ApplyCall(CallRelayMessage.Parse(f));
                break;
            case HitByMessage.MsgId:
                HitBy[HitByMessage.Parse(f).AttackerId] = Time.GetTicksMsec();
                break;
            case CarrierLandingMessage.MsgId:
                LandedAt = Time.GetTicksMsec();
                break;
            case ServerNoticeMessage.MsgId:
            {
                var m = ServerNoticeMessage.Parse(f);
                ServerNotice = new ServerNotice(m.Kind, m.Version ?? "");
                _host.RaiseServerNoticeChanged();
                break;
            }
            case ChatRelayMessage.MsgId:
                ApplyChat(ChatRelayMessage.Parse(f));
                break;
            case TeamStateMessage.MsgId:
                ApplyTeamState(TeamStateMessage.Parse(f));
                break;
            case MissilesMessage.MsgId:
                ApplyMissiles(MissilesMessage.Parse(f));
                break;
            case MissileGoneMessage.MsgId:
            {
                var m = MissileGoneMessage.Parse(f);
                _missileRows.Remove(m.Id);
                _world.Missiles.NetGone(m.Id, m.Reason, m.Sector, m.Pos);
                break;
            }
            case MinefieldsMessage.MsgId:
                ApplyMinefields(MinefieldsMessage.Parse(f));
                break;
            case MineGoneMessage.MsgId:
            {
                var m = MineGoneMessage.Parse(f);
                if (_minefields.TryGet(m.FieldId, out var mf))
                    mf.AliveMask &= ~(1UL << m.MineIndex);
                _world.Minefields.NetMineGone(m.FieldId, m.MineIndex, m.Reason, m.Sector, m.Pos);
                break;
            }
            case KillMessage.MsgId:
                _host.RaiseKill(KillMessage.Parse(f));
                break;
            case MatchDecidedMessage.MsgId:
            {
                var m = MatchDecidedMessage.Parse(f);
                _world.NetMatchDecided(m);
                break;
            }
            case GateBlastMessage.MsgId:
            {
                var m = GateBlastMessage.Parse(f);
                _world.Alephs.NetBlast(m.Sector, new Vector3(m.Pos.X, m.Pos.Y, m.Pos.Z), m.Radius, m.SecondsLeft);
                break;
            }
            case ChaffMessage.MsgId:
            {
                // A one-shot chaff spawn: the renderer animates the puff and ages it out locally from
                // the weapon's ProjectileLifeTicks — there is no gone-message.
                var m = ChaffMessage.Parse(f);
                _world.Minefields.NetSpawnChaff(m.Id, m.Team, m.Sector, m.Pos, m.Vel, m.WeaponId);
                break;
            }
            case RipcordFxMessage.MsgId:
            {
                var m = RipcordFxMessage.Parse(f);
                var at = new Vector3(m.Pos.X, m.Pos.Y, m.Pos.Z);
                _world.Ships.NetRipcordFx(m.ShipId, m.Sector, at, m.Phase == RipcordFxMessage.PhaseArrive);
                break;
            }
            case RevealMessage.MsgId:
                ApplyReveal(RevealMessage.Parse(f));
                break;
            case ContactsMessage.MsgId:
                ApplyContacts(ContactsMessage.Parse(f));
                break;
            case ProbesMessage.MsgId:
                ApplyProbes(ProbesMessage.Parse(f));
                break;
            case ProbeGoneMessage.MsgId:
            {
                // reason 0 expired, 1 cleanup, 2 destroyed by enemy fire (renderer plays an explosion).
                // Broadcast, so an unknown id is a harmless no-op.
                var m = ProbeGoneMessage.Parse(f);
                _probes.Remove(m.Id);
                _world.Probes.NetGone(m.Id, m.Reason, m.Sector, m.Pos);
                break;
            }
            case MapListMessage.MsgId:
                ApplyMapList(MapListMessage.Parse(f));
                break;
            case RockUpdateMessage.MsgId:
                // Live rock shrink deltas — the renderer eases each rock's mesh + collision toward the
                // new radius and refreshes its stored orePct. Fog on: server-filtered to discovered rocks.
                foreach (var r in RockUpdateMessage.Parse(f).Rocks)
                    _world.Asteroids.NetUpdateRock(r.RockId, r.CurrentRadius, r.OrePct);
                break;
            case MinerTargetsMessage.MsgId:
            {
                // The exact rock each actively-mining miner is harvesting. Whole-set replace; the
                // renderer only draws a beam for a ship+rock it can see, so an unknown id is harmless.
                var m = MinerTargetsMessage.Parse(f);
                _minerTargets.Clear();
                foreach (var t in m.Targets)
                    _minerTargets[t.ShipId] = t.RockId;
                _world.Mining.NetUpdateMinerTargets(_minerTargets);
                break;
            }
            case ResearchStateMessage.MsgId:
                ApplyResearchState(ResearchStateMessage.Parse(f));
                break;
            case ConstructorBuildsMessage.MsgId:
            {
                // Each constructor drone aligning/sinking/building on a rock, driving the build-sphere
                // VFX. Whole-set replace each frame (a finished/cancelled build drops out).
                var m = ConstructorBuildsMessage.Parse(f);
                _constructorBuilds.Clear();
                foreach (var b in m.Builds)
                    _constructorBuilds.Add(
                        new ConstructionRenderer.ConstructorBuild
                        {
                            ShipId = b.ShipId,
                            RockId = b.RockId,
                            Phase = b.Phase,
                            Progress = b.Progress,
                            BaseTypeId = b.BaseTypeId,
                        }
                    );
                _world.Construction.NetUpdateConstructorBuilds(_constructorBuilds);
                break;
            }
            case ConstructorStateMessage.MsgId:
                ApplyConstructorState(ConstructorStateMessage.Parse(f));
                break;
            case RockGoneMessage.MsgId:
            {
                // Rocks a finished constructor base consumed, and those shot apart. Unknown ids (still fogged) are
                // a no-op.
                var m = RockGoneMessage.Parse(f);
                foreach (ulong id in m.RockIds)
                    _world.Asteroids.NetRemoveRock(id);
                foreach (ulong id in m.BrokenIds)
                    _world.Asteroids.NetRemoveRock(id, broken: true);
                break;
            }
            case ShipLoadoutMessage.MsgId:
                ApplyShipLoadout(ShipLoadoutMessage.Parse(f));
                break;
            case MatchStatsMessage.MsgId:
                ApplyMatchStats(MatchStatsMessage.Parse(f));
                break;
            case CrewMessage.MsgId:
                ApplyCrew(CrewMessage.Parse(f));
                break;
            case TurretsMessage.MsgId:
                _world.Ships.ApplyTurrets(TurretsMessage.Parse(f));
                break;
            case ProbeShotsMessage.MsgId:
            {
                var m = ProbeShotsMessage.Parse(f);
                foreach (var shot in m.Shots)
                    _world.Bolts.SpawnProbeBolt(shot, m.Tick, m.Sector);
                break;
            }
            case SalvageMessage.MsgId:
                ApplySalvage(SalvageMessage.Parse(f));
                break;
            case SalvageGoneMessage.MsgId:
            {
                // reason 0 expired, 1 match cleanup, 2 picked up by ByShipId (the renderer pops the collect
                // FX and, when the collector is US, raises the pickup banner). Unknown id = no-op.
                var m = SalvageGoneMessage.Parse(f);
                _salvage.Remove(m.Id);
                _world.Salvage.NetGone(m.Id, m.Reason, m.Sector, m.Pos, m.ByShipId);
                break;
            }
        }
    }

    private void ApplyYouAre(ulong shipId)
    {
        LocalShipId = shipId;
        HitBy.Clear();
        _ghostShipDeadline = 0; // a fresh binding supersedes any armed ghost heal
        // Make this YouAre authoritative about which node is local: forget any prior row
        // and drop a stale remote node for the same id (possible on a reconnect reclaim
        // where a snapshot raced ahead of the YouAre) so the next snapshot re-inserts it
        // as the predicted local ship rather than leaving it an un-predicted remote.
        _rows.Remove(LocalShipId);
        _spareRows.Remove(LocalShipId);
        _waiting.Remove(LocalShipId);
        // Our own hull ends any ride-along: the server vacates a spawning gunner's seat, so the crew
        // frame will confirm it — but a YouAre is the earliest, most authoritative "you're flying now".
        // Run this BEFORE NetPromoteLocal for the CAPTAIN-PROMOTION case (the captain left and the
        // server handed us the hull we were riding): the ride ends against a node that is still in the
        // tree, so a gunner sitting INSIDE the turret gets the hull un-hidden on a live node — and
        // NetPromoteLocal's "we own a hull now" bookkeeping (which clears the deferred pull-back to the
        // home overview that ending a ride arms) then gets the last word.
        _world.Ships.SetRiding(0);
        _world.Ships.NetPromoteLocal(LocalShipId);
        // A fresh hull launches with every slot loaded: drop the previous ship's spend ticks
        // so a smaller hold on the new loadout can't read as a reload in progress.
        _localMissileLoadTick = _localChaffLoadTick = _localMineLoadTick = _localProbeLoadTick = 0;
        Log.Print($"[GameNet] assigned ship {LocalShipId}");
    }

    // MsgCrew: our team's FULL crew roster — every captain advertising (or flying) a crewable hull with
    // all of its turret stations. Reconcile-by-omission; decode into the store's records and re-derive
    // whether WE are riding a captain's ship (seated + shipless ⇒ the camera and the sector view follow
    // that hull).
    private void ApplyCrew(CrewMessage m)
    {
        var list = new List<CrewStore.CrewShip>(m.Ships.Length);
        foreach (var s in m.Ships)
        {
            var seats = new CrewStore.CrewSeat[s.Seats.Length];
            for (int i = 0; i < s.Seats.Length; i++)
                seats[i] = new CrewStore.CrewSeat(s.Seats[i].SeatIndex, s.Seats[i].WeaponId, s.Seats[i].GunnerId);
            list.Add(new CrewStore.CrewShip(s.CaptainId, s.ClassId, s.ShipId, seats));
        }
        _world.Crew.Apply(list);
        // The roster is what opens and closes seats, so it is also what raises and drops turret
        // barrels and forgets a vacated station's last aim (v42 crews slice 2).
        _world.Ships.OnCrewChanged(_world.Crew, LocalClientId);
        _world.Ships.SetRiding(
            _world.Ships.LocalShip == null && _world.Crew.SeatOf(LocalClientId) is { } seat ? seat.ShipId : 0
        );
    }

    // MsgMatchStats: the whole match scoreboard ledger — one row per pilot who has flown this match
    // (leavers included, which is why name+team ride on the frame rather than being joined against the
    // lobby roster) plus each side's garrison/outpost demolition tally. Full reconcile; decode straight
    // into the store's DTOs and forward whole to WorldRenderer, then fire the change event for the
    // Scoreboard overlay + the Lobby roster cells.
    private void ApplyMatchStats(MatchStatsMessage m)
    {
        var pilots = new List<MatchStatsStore.PilotStat>(m.Pilots.Length);
        foreach (var p in m.Pilots)
            pilots.Add(
                new MatchStatsStore.PilotStat(
                    p.ClientId,
                    p.Name,
                    p.Team,
                    p.Connected,
                    (ushort)p.Kills,
                    (ushort)p.Deaths,
                    (ushort)p.Ejects,
                    p.Points
                )
            );
        var teams = new List<MatchStatsStore.TeamTally>(m.Teams.Length);
        foreach (var t in m.Teams)
            teams.Add(new MatchStatsStore.TeamTally(t.Team, t.Garrisons, t.Outposts, t.Captures));
        _world.NetApplyMatchStats(pilots, teams);
        _host.RaiseMatchStatsChanged();
    }

    // MsgShipLoadout: the full per-ship loadout table — effective per-barrel weapon ids (hardpoint
    // declaration order; uint.MaxValue = emptied slot), the ship's cargo hold (salvage kind byte
    // 0 part / 1 cargo / 2 missiles, item def id, count), its turret station guns and its effective
    // EQUIPMENT by slot, for every ship flying anything non-authored (reconcile-by-omission: a ship
    // absent from the frame flies its authored class loadout, default equipment and an empty hold).
    // Forward whole to ShipRenderer, which owns the render-side mirror (remote bolt mounts + boost
    // plume, own-ship prediction loadout/equipment + the owner's HOLD readout). The local ship id
    // rides along: a table that leaves OUR ship out is the server's word that it flies the defaults.
    private void ApplyShipLoadout(ShipLoadoutMessage m)
    {
        var table = new List<ShipRenderer.LoadoutRow>(m.Ships.Length);
        foreach (var s in m.Ships)
        {
            var hold =
                s.Hold.Length == 0
                    ? Array.Empty<(byte, uint, byte)>()
                    : new (byte kind, uint itemId, byte count)[s.Hold.Length];
            for (int i = 0; i < s.Hold.Length; i++)
                hold[i] = (s.Hold[i].Kind, s.Hold[i].ItemId, s.Hold[i].Count);
            table.Add(
                new ShipRenderer.LoadoutRow(
                    s.ShipId,
                    s.WeaponIds,
                    hold,
                    s.TurretWeaponIds,
                    s.EquipmentIds,
                    s.ProbeCargoId,
                    s.MineCargoId,
                    s.ChaffCargoId,
                    s.ReadyTicks.Length == 0 ? null : s.ReadyTicks,
                    s.GunsOff.Length == 0 ? null : s.GunsOff
                )
            );
        }
        _world.Ships.NetShipLoadouts(table, LocalShipId);
    }

    // MsgConstructorState: PER-TEAM constructor roster (producing + launched) for the Build tab.
    // Whole-set replace each frame — a retired constructor drops out (reconcile by omission).
    private void ApplyConstructorState(ConstructorStateMessage m)
    {
        _constructorStates.Clear();
        foreach (var c in m.Constructors)
            _constructorStates.Add(
                new TeamStateStore.ConstructorStatus
                {
                    Id = c.Id,
                    ShipId = c.ShipId,
                    StationTypeId = c.StationTypeId,
                    State = c.State,
                    StartTick = c.StartTick,
                    DurationTicks = c.DurationTicks,
                    TargetId = c.TargetId,
                    Product = c.Product,
                    LaunchBaseId = c.LaunchBaseId,
                }
            );
        _world.TeamState.ApplyConstructorState(_constructorStates);
    }

    // In-flight guided missiles. Each record upserts the local _missileRows cache and hands the decoded
    // row to the renderer. AOI-filtered server-side, so a missile simply stops updating (and is aged
    // out by its MsgMissileGone) when it leaves view.
    private void ApplyMissiles(MissilesMessage m)
    {
        foreach (var rec in m.Missiles)
        {
            // One row per missile, refilled: nothing compares it with the last one.
            if (!_missileRows.TryGetValue(rec.MissileId, out var row))
                _missileRows[rec.MissileId] = row = new Missile { MissileId = rec.MissileId };
            row.WeaponId = rec.WeaponId;
            row.Team = rec.Team;
            row.SectorId = rec.Sector;
            row.PosX = rec.Pos.X;
            row.PosY = rec.Pos.Y;
            row.PosZ = rec.Pos.Z;
            row.VelX = rec.Vel.X;
            row.VelY = rec.Vel.Y;
            row.VelZ = rec.Vel.Z;
            row.Nose = rec.Nose;
            row.TargetShipId = rec.TargetShipId;
            _world.Missiles.NetUpsert(row);
        }
    }

    // Recon probes visible to our team: our own probes always, plus any enemy probe we can currently
    // radar-detect. The frame is the COMPLETE visible set across all sectors, so it reconciles by
    // omission — an enemy probe that fogs out simply stops appearing (no gone-message), so any cached
    // probe absent from this frame is dropped silently. An explicit MsgProbeGone still drives
    // expiry/destruction FX when the server sends one.
    private void ApplyProbes(ProbesMessage m)
    {
        _probes.Begin();
        foreach (var rec in m.Probes)
        {
            var row = new Probe
            {
                ProbeId = rec.ProbeId,
                Team = rec.Team,
                WeaponId = rec.WeaponId,
                SectorId = rec.Sector,
                PosX = rec.Pos.X,
                PosY = rec.Pos.Y,
                PosZ = rec.Pos.Z,
                TicksLeft = rec.TicksLeft,
                RipcordCharge = rec.RipcordCharge,
            };
            _probes.Rows[rec.ProbeId] = row;
            _probes.Mark(rec.ProbeId);
            _world.Probes.NetUpsert(row);
        }
        // Prune any cached probe the frame no longer lists (fogged-out enemy probe). Reason 255 =
        // silent local reconcile — the renderer just frees the node, no FX.
        foreach (var (id, g) in _probes.Prune())
            _world.Probes.NetGone(id, 255, g.SectorId, new Vec3(g.PosX, g.PosY, g.PosZ));
    }

    // MsgSalvage: the wreck items lying in our ANCHOR SECTOR — the complete visible set for that
    // sector, so it reconciles by omission. Sent on change, on the coarse keepalive, and whenever the
    // anchor sector changes (a warp). The u16 anchor header IS every record's sector (items stream
    // ONLY for the anchor). A cached item the frame no longer lists (expired, collected, or left
    // behind in the old sector) drops with reason 255 = silent local reconcile, so the renderer just
    // frees the node; the reliable MsgSalvageGone carries the FX authority.
    private void ApplySalvage(SalvageMessage m)
    {
        _salvage.Begin();
        foreach (var rec in m.Items)
        {
            // Reuse the cached row object when we already have this id, so a per-tick drift frame
            // allocates nothing.
            if (!_salvage.TryGet(rec.Id, out var row))
                _salvage.Rows[rec.Id] = row = new Salvage { SalvageId = rec.Id };
            row.Kind = rec.Kind;
            row.ItemId = rec.ItemId;
            row.Count = rec.Count;
            row.Team = rec.Team;
            row.SectorId = m.AnchorSector;
            row.PosX = rec.Pos.X;
            row.PosY = rec.Pos.Y;
            row.PosZ = rec.Pos.Z;
            row.VelX = rec.Vel.X;
            row.VelY = rec.Vel.Y;
            row.VelZ = rec.Vel.Z;
            row.TicksLeft = rec.TicksLeft;
            _salvage.Mark(rec.Id);
            _world.Salvage.NetUpsert(row);
        }
        // Prune every cached id the frame no longer lists (reason 255 = silent local reconcile).
        foreach (var (id, g) in _salvage.Prune())
            _world.Salvage.NetGone(id, 255, g.SectorId, new Vec3(g.PosX, g.PosY, g.PosZ), 0);

        // Smoke aid: one line whenever the visible item COUNT moves (a per-frame line would drown
        // the log — this frame arrives every tick for the seconds a drift burst lasts).
        if (_salvage.Count != _lastSalvageLogCount)
        {
            _lastSalvageLogCount = _salvage.Count;
            Log.Print($"[GameNet] salvage rows={_salvage.Count}");
        }
    }

    // MsgMinefields: the complete field set for our anchor sector: (re)sent on change, on the coarse
    // keepalive, AND whenever the anchor sector changes (a warp). Reconcile against the authoritative
    // full set: any cached field the frame no longer lists has been removed (expired, cleared, or is
    // in a sector we just warped out of) — drop it and tell the renderer to free its cloud, so mines
    // never linger across a sector change. An empty frame purges everything not currently visible.
    private void ApplyMinefields(MinefieldsMessage m)
    {
        _minefields.Begin();
        foreach (var rec in m.Fields)
        {
            var row = new Minefield
            {
                FieldId = rec.FieldId,
                WeaponId = rec.WeaponId,
                Team = rec.Team,
                SectorId = rec.Sector,
                CenterX = rec.Center.X,
                CenterY = rec.Center.Y,
                CenterZ = rec.Center.Z,
                Seed = rec.Seed,
                ArmAtTick = rec.ArmAtTick,
                ExpireAtTick = rec.ExpireAtTick,
                AliveMask = rec.AliveMask,
            };
            _minefields.Rows[rec.FieldId] = row;
            _minefields.Mark(rec.FieldId);
            _world.Minefields.NetUpsertMinefield(row);
        }
        foreach (var (id, _) in _minefields.Prune())
            _world.Minefields.NetMinefieldGone(id);
    }

    // Per-team economy (credits/score) + owned techs/caps + finished research + the resolved stat multipliers. Low-rate —
    // the renderer holds the latest snapshot for the HUD, the chat slash-commands and the own-ship
    // resource predictor (which derives its energy maximum from the exact attribute bits) to read.
    private void ApplyTeamState(TeamStateMessage m)
    {
        foreach (var t in m.Teams)
        {
            var attrs = new (byte Attr, float Mult)[t.Attributes.Length];
            for (int i = 0; i < attrs.Length; i++)
                attrs[i] = (t.Attributes[i].Attr, t.Attributes[i].Mult);
            _world.TeamState.Apply(
                new TeamStateStore.TeamStateSnapshot(
                    t.Team,
                    t.Credits,
                    t.Score,
                    t.UnlockedClasses,
                    t.OwnedTechs,
                    t.OwnedCaps,
                    t.DiscoveredRockClasses,
                    t.MinerCount,
                    t.MinerCap,
                    t.BuildQueueLimit,
                    attrs,
                    t.CompletedDevs,
                    t.MajorStations
                )
            );
        }
    }

    // MsgResearchState: PER-TEAM research orders at our team's bases. Bases absent from the frame are
    // idle — reconcile by omission (replace the whole map each frame).
    private void ApplyResearchState(ResearchStateMessage m)
    {
        var map = new Dictionary<ulong, TeamStateStore.BaseResearch>();
        foreach (var b in m.Bases)
        {
            var active = new (ushort DevIndex, uint StartTick, uint DurationTicks)[b.Active.Length];
            for (int a = 0; a < active.Length; a++)
                active[a] = (b.Active[a].DevIndex, b.Active[a].StartTick, b.Active[a].DurationTicks);
            map[b.BaseId] = new TeamStateStore.BaseResearch(active, b.OnDeck);
        }
        _world.TeamState.ApplyResearch(map);
    }

    private void ApplyWelcome(WelcomeMessage w)
    {
        if (w.Version != GameNetClient.ProtocolVersion)
        {
            Log.Err(
                $"[GameNet] protocol mismatch: server v{w.Version}, client v{GameNetClient.ProtocolVersion}. "
                    + "Restart the sim server with the current build."
            );
            _host.CancelSocket();
            _host.NotifyFailed($"server protocol v{w.Version} ≠ client v{GameNetClient.ProtocolVersion}");
            return;
        }
        _host.NotifyStage(ConnectionManager.ConnectStage.Sync); // authenticated — applying the world
        LocalClientId = w.ClientId;
        MyTeam = w.Team;

        // Reconnect token: store it (each Welcome rotates it) so the next Hello can reclaim our
        // ship if this connection drops.
        ReconnectToken = Convert.ToHexString(w.ReconnectToken);

        // Reconnect: a Welcome arriving while a world is already rendered means we just
        // re-established the link. Tear the stale world down and rebuild from this authoritative
        // Welcome (+ the snapshots that follow), so the local ship is re-seeded at the server's
        // position instead of continuing from where the client predicted during the dead window —
        // and any ships that died/left while we were away (whose ShipGone we missed) don't linger
        // as ghosts. During the dead window itself no Welcome arrives, so the frozen world stays
        // up behind the reconnecting overlay. The first connect has nothing to reset.
        Link.ForgetNews();
        Link.EndOrder(); // it named things in the world this Welcome replaces
        if (_worldLoaded)
        {
            _world.Reset();
            // NOTE: _rows (ships) is deliberately NOT cleared here, unlike the full-reset
            // ClearEntityCaches() used by BeginConnect/Abort/Disconnect/GiveUpShip — ship rows
            // are reconciled by the spawn/update frames that follow this Welcome.
            _waiting.Clear();
            _missileRows.Clear(); // stale missiles from the pre-drop world must not linger
            _minefields.Clear();
            _probes.Clear();
            _salvage.Clear(); // the next anchor-sector frame re-streams whatever still lies there
            _lastSalvageLogCount = -1;
        }
        _worldLoaded = true;

        foreach (var s in w.Sectors)
            _world.NetAddSector(SectorOf(s));
        foreach (var b in w.Bases)
            _world.Bases.NetAdd(BaseOf(b));
        foreach (var a in w.Rocks)
            _world.Asteroids.NetAdd(AsteroidOf(a));
        foreach (var g in w.Alephs)
            _world.Alephs.NetAdd(AlephOf(g));
        Log.Print(
            $"[GameNet] world received — {w.Sectors.Length} sectors, {w.Bases.Length} bases, {w.Rocks.Length} asteroids"
        );
        _host.NotifyConnected();
        _host.RaiseConnected();
    }

    // ---- Static → render-row conversions (Welcome + MsgReveal share these, so the two paths can
    // never drift: a fog reveal decodes a record identically to the initial world dump) ----

    private static Sector SectorOf(in SectorStatic s) =>
        new()
        {
            SectorId = s.Id,
            Radius = s.Radius,
            Name = s.Name,
            HasMapPos = s.MapPos.HasValue,
            MapPosX = s.MapPos?.X ?? 0f,
            MapPosY = s.MapPos?.Y ?? 0f,
            Env = EnvOf(s.Env),
        };

    // The wire carries three optional blocks with sentinel colors (any component < 0 = "client
    // default"); the render DTO keeps explicit Has* flags. Null when the sector carries no
    // environment at all (legacy backdrop).
    private static SectorEnv? EnvOf(SectorEnvWire e)
    {
        if (!e.Any)
            return null;
        var env = new SectorEnv { Aleph = (AlephStyle)e.Aleph, Planets = Array.ConvertAll(e.Planets ?? [], PlanetOf) };
        if (e.Sun is { } sun)
        {
            env.HasSun = true;
            env.GodRays = sun.GodRays;
            env.SunDirX = sun.Dir.X;
            env.SunDirY = sun.Dir.Y;
            env.SunDirZ = sun.Dir.Z;
            env.HasSunColor = sun.Color.X >= 0f;
            env.SunColorR = sun.Color.X;
            env.SunColorG = sun.Color.Y;
            env.SunColorB = sun.Color.Z;
            env.SunEnergy = sun.Energy;
            env.SunAmbient = sun.Ambient;
            env.SunSize = sun.DiscSize;
            env.Bloom = sun.Bloom;
            env.SunSpecular = sun.Specular;
            env.PlanetLight = sun.PlanetLight;
        }
        if (e.Nebula is { } neb)
        {
            env.HasNebula = true;
            env.HasNebulaColorA = neb.ColorA.X >= 0f;
            env.NebulaColorAR = neb.ColorA.X;
            env.NebulaColorAG = neb.ColorA.Y;
            env.NebulaColorAB = neb.ColorA.Z;
            env.HasNebulaColorB = neb.ColorB.X >= 0f;
            env.NebulaColorBR = neb.ColorB.X;
            env.NebulaColorBG = neb.ColorB.Y;
            env.NebulaColorBB = neb.ColorB.Z;
            env.NebulaIntensity = neb.Intensity;
            env.HasNebulaSeed = neb.Seed.HasValue;
            env.NebulaSeed = neb.Seed ?? 0u;
            env.NebulaStyle = (NebulaStyle)neb.Style;
            env.NebulaDirX = neb.Dir.X;
            env.NebulaDirY = neb.Dir.Y;
            env.NebulaDirZ = neb.Dir.Z;
            env.NebulaSize = neb.Size;
            env.NebulaStars = neb.Stars;
        }
        if (e.Dust is { } dust)
        {
            env.HasDust = true;
            env.HasDustColor = dust.Color.X >= 0f;
            env.DustColorR = dust.Color.X;
            env.DustColorG = dust.Color.Y;
            env.DustColorB = dust.Color.Z;
            env.DustOpacity = dust.Opacity;
            env.DustDensity = dust.Density;
            env.DustBrightness = dust.Brightness;
            var clouds = new DustCloud[dust.Clouds.Length];
            for (int i = 0; i < clouds.Length; i++)
                clouds[i] = new DustCloud
                {
                    PosX = dust.Clouds[i].Pos.X,
                    PosY = dust.Clouds[i].Pos.Y,
                    PosZ = dust.Clouds[i].Pos.Z,
                    Radius = dust.Clouds[i].Radius,
                    Density = dust.Clouds[i].Density,
                };
            env.DustClouds = clouds;
        }
        return env;
    }

    private static SkyPlanet PlanetOf(PlanetEnvWire p) =>
        new(
            (PlanetType)p.Type,
            p.Style,
            p.Seed,
            new Vector3(p.Dir.X, p.Dir.Y, p.Dir.Z).Normalized(),
            p.Distance,
            p.Radius,
            ColorOf(p.ColorA),
            ColorOf(p.ColorB),
            p.Atmosphere,
            p.Rings is not null,
            p.Rings?.Tilt ?? 0f,
            ColorOf(p.Rings?.Color ?? default)
        );

    private static Color ColorOf(Vec3 c) => new(c.X, c.Y, c.Z);

    // Radius is not kept (the client renders from BaseDef by type).
    private static Base BaseOf(in BaseStatic b) =>
        new()
        {
            BaseId = b.Id,
            Team = b.Team,
            SectorId = b.Sector,
            PosX = b.Pos.X,
            PosY = b.Pos.Y,
            PosZ = b.Pos.Z,
            Health = b.Health,
            BaseTypeId = b.BaseTypeId,
            Rot = new Quat(b.RotX, b.RotY, b.RotZ, b.RotW),
        };

    // A rock seen for the first time already carries its shrunk size, so the renderer/collision spawn
    // it at CurrentRadius rather than the spawn Radius.
    private static Asteroid AsteroidOf(in RockStatic a) =>
        new()
        {
            AsteroidId = a.Id,
            SectorId = a.Sector,
            PosX = a.Pos.X,
            PosY = a.Pos.Y,
            PosZ = a.Pos.Z,
            Radius = a.Radius,
            Variant = AsteroidShapes.NameForIndex(a.Variant),
            RotX = a.RotX,
            RotY = a.RotY,
            RotZ = a.RotZ,
            RockClass = a.RockClass,
            CurrentRadius = a.CurrentRadius,
            OrePct = a.OrePct,
            OreCapacity = a.OreCapacity,
        };

    private static Aleph AlephOf(in AlephStatic g) =>
        new()
        {
            AlephId = g.Id,
            SectorId = g.Sector,
            DestSectorId = g.DestSector,
            PosX = g.Pos.X,
            PosY = g.Pos.Y,
            PosZ = g.Pos.Z,
        };

    // MsgReveal (fog): statics this team just scouted for the first time. Same record layout as
    // Welcome (shared conversions above). The renderer's Insert* paths are idempotent and also feed the
    // Minimap source caches, so revealing a base/aleph updates Bases.Teams/Alephs.Links the same way
    // Welcome does — no extra refresh.
    private void ApplyReveal(RevealMessage r)
    {
        ulong perfT0 = Time.GetTicksUsec();
        // Sectors this team just reached (via a discovered aleph or a warp) go first, as in the Welcome: a
        // gate takes its colour and facing from its sector's row. NetAddSector is an idempotent upsert, so
        // re-revealing a known sector is safe.
        foreach (var s in r.Sectors)
            _world.NetAddSector(SectorOf(s));
        foreach (var b in r.Bases)
            _world.Bases.NetAdd(BaseOf(b));
        foreach (var a in r.Rocks)
            _world.Asteroids.NetAdd(AsteroidOf(a));
        foreach (var g in r.Alephs)
            _world.Alephs.NetAdd(AlephOf(g));
        ulong perfMs = (Time.GetTicksUsec() - perfT0) / 1000;
        if (perfMs > 1)
            Log.Print(
                $"[perf] reveal: {r.Bases.Length} bases, {r.Rocks.Length} rocks, {r.Alephs.Length} alephs in {perfMs}ms"
            );
    }

    // MsgContacts (fog): the team's full last-known enemy ghost set + its radar-detected id list,
    // both reconciled wholesale (the renderer replaces its stores each frame — no gone-message). A
    // ghost is a HUD/radar glyph only (never a 3D node); a streamed enemy whose id is absent from the
    // radar list is eyeball-tier (mesh renders, but WP4 suppresses its marker).
    private void ApplyContacts(ContactsMessage m)
    {
        _ghostScratch.Clear();
        foreach (var g in m.Ghosts)
            _ghostScratch.Add(
                new FogStore.GhostContact
                {
                    ShipId = g.ShipId,
                    Team = g.Team,
                    Cls = g.Cls,
                    Sector = g.Sector,
                    Pos = new Vector3(g.Pos.X, g.Pos.Y, g.Pos.Z),
                    Yaw = g.Yaw,
                    Pitch = g.Pitch,
                }
            );
        _radarScratch.Clear();
        _radarScratch.AddRange(m.Radar);
        _world.Fog.NetSetContacts(_ghostScratch, _radarScratch);
    }

    private void ApplyChat(in ChatRelayMessage m)
    {
        if (m.Scope != ChatScope.Whisper || m.From != LocalClientId)
        {
            var line = new ChatLine(m.Scope, m.FromTeam, m.Name, m.Text, m.From);
            if (m.Scope == ChatScope.Whisper && !ChatMutes.Mutes(line, MyTeam))
                Link.LastWhisperer = m.From;
            _host.RaiseChat(line);
            return;
        }
        foreach (var p in LobbyPlayers)
            if (p.Id == m.To)
                _host.RaiseChat(new ChatLine(m.Scope, p.Team, p.Name, m.Text, m.From, sent: true));
    }

    private void ApplyCall(in CallRelayMessage m)
    {
        if (QuickCalls.Find(m.Call) is not { } call)
            return;
        var line = new ChatLine(m.Scope, m.FromTeam, m.Name, call.Text, m.From, call: m.Call);
        if (m.From != LocalClientId && !ChatMutes.Mutes(line, MyTeam))
            Link.Take(m);
        _host.RaiseChat(line);
    }

    private void ApplyLobbyState(LobbyStateMessage m)
    {
        // Phase/winner ride the frame too, but the snapshot clock drives WorldRenderer.Phase.
        var list = new List<LobbyPlayer>(m.Players.Length);
        foreach (var p in m.Players)
            list.Add(
                new LobbyPlayer(
                    p.Id,
                    p.Name,
                    p.Team,
                    p.Ready,
                    p.HasShip,
                    p.ShipId,
                    p.PingMs,
                    p.Away,
                    p.LadderPoints == LobbyRowRecord.NoPoints ? null : p.LadderPoints,
                    p.Wing
                )
            );
        Teams = m.Teams;
        HostId = m.HostId;
        SelectedMap = m.SelectedMap;
        PlayedMap = m.PlayedMap;
        Rules = m.Rules;
        double now = Time.GetTicksMsec() / 1000.0;
        _matchStartedAt = m.MatchSeconds >= 0 ? now - m.MatchSeconds : null;
        _matchStartsAt = m.StartsIn != LobbyStateMessage.NotStarting ? now + m.StartsIn : null;
        LobbyPlayers = list;
        // Push the fresh roster's ship -> name map into the renderer so nameplates resolve / refresh
        // (covers a ship snapshot that arrived before its roster row, and respawns under a new id).
        _world.Ships.NetApplyPilotNames(list);
        // Tell the renderer which side WE picked so the pre-launch home-sector view / F3 peek frames
        // our garrison (a fresh joiner is NoTeam → null until they pick a side).
        // A pick sends no new Welcome while fog is off, so MyTeam follows the roster too.
        byte? myTeam = null;
        foreach (var p in list)
            if (p.Id == LocalClientId)
            {
                if (MyTeam != p.Team)
                    Link.ForgetNews();
                MyTeam = p.Team;
                if (p.Team != GameNetClient.NoTeam)
                    myTeam = p.Team;
                break;
            }
        _world.NetSetLobbyTeam(myTeam);
        // Self-heal the local-ship binding from the roster (belt-and-braces for a lost one-shot
        // YouAre/ShipGone — either strands the relaunch flow): the roster carries the server's
        // authoritative pilot→ship map and is re-broadcast on every flip.
        foreach (var p in list)
        {
            if (p.Id != LocalClientId)
                continue;
            if (p.HasShip && p.ShipId != 0)
            {
                _ghostShipDeadline = 0;
                if (p.ShipId != LocalShipId)
                {
                    // Missed YouAre: adopt exactly as the YouAre handler would. Idempotent when the
                    // real YouAre is merely still in flight behind this roster frame.
                    LocalShipId = p.ShipId;
                    _rows.Remove(LocalShipId);
                    _spareRows.Remove(LocalShipId);
                    _waiting.Remove(LocalShipId);
                    _world.Ships.NetPromoteLocal(LocalShipId);
                    Log.Print($"[GameNet] adopted ship {LocalShipId} from lobby roster (YouAre missed?)");
                }
            }
            else if (LocalShipId != 0 && _rows.ContainsKey(LocalShipId))
            {
                // Roster says we fly nothing but a local ship row lives on — likely a ShipGone still
                // in flight; arm the grace-delayed ghost heal (fires in _Process if no gone lands).
                if (_ghostShipDeadline == 0)
                    _ghostShipDeadline = Time.GetTicksMsec() / 1000.0 + GhostShipGraceSec;
            }
            else
            {
                _ghostShipDeadline = 0;
            }
            break;
        }
        _host.RaiseLobbyChanged();
    }

    // The server's available maps, decoded once, right after Defs, with each map's chart ready to draw.
    private void ApplyMapList(MapListMessage m)
    {
        var maps = new List<MapInfo>(m.Maps.Length);
        foreach (var map in m.Maps)
        {
            var sectors = new List<ChartSector>(map.Sectors.Length);
            foreach (var s in map.Sectors)
                sectors.Add(
                    new ChartSector(
                        s.Id,
                        string.IsNullOrEmpty(s.Name) ? $"Sector {s.Id}" : s.Name,
                        s.Radius,
                        s.MapPos is { } pos ? new Vector2(pos.X, pos.Y) : null,
                        ChartMap.HomeOf(s.BaseTeams.Select(team => (int)team)),
                        (AsteroidKind)s.Asteroids,
                        s.Rocks,
                        s.Dust,
                        ChartMap.Rgb(s.SunColor),
                        ChartMap.Rgb(s.SkyColor),
                        ChartMap.Rgb(s.DustColor),
                        ChartMap.PlanetOf(s.Planet),
                        ChartMap.Rgb(s.PlanetColor)
                    )
                );
            var links = new List<(uint A, uint B)>(map.Links.Length);
            foreach (var l in map.Links)
                links.Add((l.A, l.B));
            maps.Add(
                new MapInfo(
                    map.Name,
                    map.Mode,
                    map.SizeLabel,
                    map.SectorLabel,
                    map.GarrisonCount,
                    new ChartMap(sectors, links)
                )
            );
        }
        Maps = maps;
        _host.RaiseMapListChanged();
    }

    // The per-tick ship snapshot. Read straight off the frame with the shared reader (no per-frame
    // record array): header, then one ShipRecord per streamed ship, each turned into the render row
    // the renderer/prediction/interpolation stack keys off.
    private void ApplySnapshot(ReadOnlySpan<byte> f)
    {
        var r = new WireReader(f);
        r.U8(); // message id (dispatched on already)
        uint tick = r.U32();
        byte phase = r.U8();
        byte winner = r.U8();
        _world.NetSetMatch(tick, phase, winner);

        ushort count = r.U16();
        _seenThisSnapshot.Clear();
        for (int i = 0; i < count; i++)
        {
            var rec = ShipRecord.Read(ref r);
            if (r.Failed)
                throw new WireFormatException("SnapshotMessage");

            _rows.TryGetValue(rec.ShipId, out var prev);
            // Refill the row this ship held two snapshots ago (see _spareRows). EVERY field is
            // assigned below (Mass just after), so nothing stale survives the reuse — a field added
            // to Ship must be set here too.
            if (!_spareRows.TryGetValue(rec.ShipId, out var row))
                row = new Ship();
            row.ShipId = rec.ShipId;
            row.Team = rec.Team;
            row.Class = (ShipClass)rec.Class;
            row.IsPig = rec.IsPig;
            row.Autopilot = rec.Autopilot; // server is steering this ship
            row.Kind = rec.Kind;
            row.IsMining = rec.IsMining; // actively transferring ore (drives beam/roll VFX)
            row.BayOpen = rec.BayOpen;
            row.ChaffAmmo = rec.ChaffAmmo;
            row.MineAmmo = rec.MineAmmo;
            row.ProbeAmmo = rec.ProbeAmmo;
            row.FuelPodAmmo = rec.FuelPodAmmo;
            row.RipcordLeft = rec.RipcordLeft;
            row.ThreatLock = rec.ThreatLock;
            row.SectorId = rec.Sector;
            row.PosX = rec.Pos.X;
            row.PosY = rec.Pos.Y;
            row.PosZ = rec.Pos.Z;
            row.RotX = rec.Rot.X;
            row.RotY = rec.Rot.Y;
            row.RotZ = rec.Rot.Z;
            row.RotW = rec.Rot.W;
            row.VelX = rec.Vel.X;
            row.VelY = rec.Vel.Y;
            row.VelZ = rec.Vel.Z;
            row.AngVelX = rec.AngVel.X;
            row.AngVelY = rec.AngVel.Y;
            row.AngVelZ = rec.AngVel.Z;
            row.AbPower = rec.AbPower;
            row.Fuel = rec.Fuel;
            row.Health = rec.Health;
            row.Shield = rec.Shield;
            row.LastInputTick = rec.LastInputTick;
            row.LastFireTick = rec.LastFireTick;
            row.MissileAmmo = rec.MissileAmmo;
            row.LockState = rec.LockState;
            row.Pools = rec.Pools; // exact: the pools LastInputTick's fire phase started with
            // Surface the LOCAL ship's authoritative missile/chaff/mine ammo + lock/threat state for the HUD.
            if (rec.ShipId == LocalShipId)
            {
                // Reload clock: a DROP in one of these counts is the server spending that charge, so
                // this snapshot's tick IS the sim's LastMissileTick/LastChaffTick/… — the local ship
                // always rides the nearest AOI tier, so its record ships every tick. That makes the
                // load window derivable without a single extra wire byte (same "derive, don't stream"
                // trade as per-mount gun cadence). A RISE is a rearm (relaunch) — clear the clock.
                StampLoadTick(ref _localMissileLoadTick, LocalMissileAmmo, rec.MissileAmmo, tick);
                StampLoadTick(ref _localChaffLoadTick, LocalChaffAmmo, rec.ChaffAmmo, tick);
                StampLoadTick(ref _localMineLoadTick, LocalMineAmmo, rec.MineAmmo, tick);
                StampLoadTick(ref _localProbeLoadTick, LocalProbeAmmo, rec.ProbeAmmo, tick);
                LocalMissileAmmo = rec.MissileAmmo;
                LocalLockState = rec.LockState;
                LocalChaffAmmo = rec.ChaffAmmo;
                LocalMineAmmo = rec.MineAmmo;
                LocalProbeAmmo = rec.ProbeAmmo;
                LocalFuelPodAmmo = rec.FuelPodAmmo;
                LocalThreatLock = rec.ThreatLock;
            }
            row.Mass = rec.Mass; // hull plus load, as the server flies it

            _seenThisSnapshot.Add(rec.ShipId);
            if (prev is null && rec.ShipId != LocalShipId)
            {
                _waiting[rec.ShipId] = (row, tick);
                continue;
            }
            if (prev is null)
                _world.Ships.NetInsertShip(row, local: true);
            else
                _world.Ships.NetUpdateShip(prev, row);
            _rows[rec.ShipId] = row;
            if (prev is not null)
                _spareRows[rec.ShipId] = prev;
        }
    }

    // Building a ship takes about a millisecond, so a crowd that comes into view at once is built over several frames,
    // the nearest first. Run by GameNetClient after each frame's messages.
    public void InsertWaiting()
    {
        if (_waiting.Count == 0)
            return;
        var viewer = _world.ViewerPosition;
        _waitingOrder.Clear();
        foreach (var (id, (row, _)) in _waiting)
            _waitingOrder.Add((viewer.DistanceSquaredTo(new Vector3(row.PosX, row.PosY, row.PosZ)), id));
        _waitingOrder.Sort();
        uint now = _world.ServerTick;
        foreach (var (_, id) in _waitingOrder)
        {
            if (!_world.Ships.HasTimeToInsert(_world.InsertBudgetMs))
                break;
            _waiting.Remove(id, out var ship);
            var row = ship.Row;
            // The server updates distant ships seldom, so this may be a while old, and it is taken as current.
            float flown = now > ship.Tick ? (now - ship.Tick) * FlightModel.Dt : 0f;
            row.PosX += row.VelX * flown;
            row.PosY += row.VelY * flown;
            row.PosZ += row.VelZ * flown;
            _world.Ships.NetInsertShip(row, local: false);
            _rows[id] = row;
        }
    }

    // reason: 0 = destroyed (fiery blast), 1 = clean despawn (voluntary dock / pod rescue).
    private void ApplyShipGone(ulong shipId, byte reason)
    {
        if (reason != ShipRenderer.GoneLostContact)
        {
            HitBy.Remove(shipId);
            if (Link.Order is { TargetKind: PilotOrderMessage.KindShip } order && order.TargetId == shipId)
                Link.EndOrder();
        }
        _spareRows.Remove(shipId);
        _waiting.Remove(shipId);
        if (_rows.Remove(shipId, out var row))
            _world.Ships.NetDeleteShip(row, reason);
    }
}
