using System;
using System.Collections.Generic;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;

// Live ship nodes + their per-ship view state (shield, loadout mirror, cadence shadow, pilot names,
// death-cam) and the spawn/update/despawn lifecycle. The single most-connected renderer: it PRODUCES the
// ship nodes that bolts/collision/mining/construction/fog/HUD all read (via IShipQuery), and it drives the
// warp/sector orchestration (which stays in the coordinator) through IWarpDriver on the local ship's
// spawn/warp/death. Owns scene nodes; a plain class driven by the coordinator's Net* routing + fan-out.
public sealed class ShipRenderer : IShipQuery, IShipObstacleSource
{
    // One MsgShipLoadout row, decoded (FrameApplier.ApplyShipLoadout): the ship's effective per-barrel
    // weapon ids, its hold, the gun at each crew-served turret station, its effective
    // equipment by slot (EquipmentDef.Slot*; NoEquipment = an empty slot) and the cargo lines in its
    // probe, mine and chaff bays (0 = none).
    public readonly record struct LoadoutRow(
        ulong ShipId,
        uint[] WeaponIds,
        (byte Kind, uint ItemId, byte Count)[] Hold,
        uint[] TurretGuns,
        ushort[] EquipmentIds,
        uint ProbeCargoId,
        uint MineCargoId,
        uint ChaffCargoId,
        uint[]? ReadyTicks,
        byte[]? GunsOff
    );

    // Ship id -> the cargo lines in its probe, mine and chaff bays, rebuilt from every loadout table.
    private readonly Dictionary<ulong, (uint Probe, uint Mine, uint Chaff)> _bays = new();

    // Likewise: when the parts a ship mounted in flight are armed, and which of its guns are switched off.
    private readonly Dictionary<ulong, (uint[]? ReadyTicks, byte[]? GunsOff)> _gunState = new();

    private readonly Node3D _container;
    private readonly DefRegistry _defs;
    private readonly TeamStateStore _teams;
    private readonly Func<byte, bool, StandardMaterial3D> _shipMaterial;
    private readonly SectorView _sectors;
    private readonly PlayerContext _player;
    private readonly CollisionWorld _collision;
    private readonly MatchClock _clock;
    private readonly BaseRenderer _bases;
    private readonly IWarpDriver _warp;
    private readonly IBoltSource _bolts;
    private readonly IEffectSink _effects;
    private readonly IContactLostSink _contactLost;
    private readonly IRadarVisibility _radar;
    private readonly IAlephQuery _alephs;
    private readonly Action<ulong> _forgetCollidingShip;

    public ShipRenderer(
        Node3D container,
        DefRegistry defs,
        TeamStateStore teams,
        Func<byte, bool, StandardMaterial3D> shipMaterial,
        SectorView sectors,
        PlayerContext player,
        CollisionWorld collision,
        MatchClock clock,
        BaseRenderer bases,
        IWarpDriver warp,
        IBoltSource bolts,
        IEffectSink effects,
        IContactLostSink contactLost,
        IRadarVisibility radar,
        IAlephQuery alephs,
        Action<ulong> forgetCollidingShip
    )
    {
        _container = container;
        _defs = defs;
        _teams = teams;
        _shipMaterial = shipMaterial;
        _sectors = sectors;
        _player = player;
        _collision = collision;
        _clock = clock;
        _bases = bases;
        _warp = warp;
        _bolts = bolts;
        _effects = effects;
        _contactLost = contactLost;
        _radar = radar;
        _alephs = alephs;
        _forgetCollidingShip = forgetCollidingShip;
    }

    // ---- State ----------------------------------------------------------------------------------

    private readonly Dictionary<ulong, Node3D> _nodes = new();

    // Latest authoritative shield charge per ship, fed from the snapshot rows, and whether that shield counts
    // as broken. TryHitShield reads both to pick the shield-vs-hull hit VFX + sound (predicted/cosmetic — a
    // one-frame lag as a shield pops is fine). Kept beside _nodes and torn down with it.
    private readonly Dictionary<ulong, (float Charge, ShieldLatch Latch)> _shield = new();

    // Effective per-barrel weapon ids for every ship flying a NON-authored loadout (absent = authored
    // class loadout). Fed whole by GameNetClient.ApplyShipLoadout each frame.
    private readonly Dictionary<ulong, uint[]> _mounts = new();

    // The EFFECTIVE gun at each crew-served turret station (station order), from the same
    // MsgShipLoadout row. Absent = authored guns. TurretGun reads it for ships the team crew roster
    // doesn't cover (enemies), so a captain's re-assigned station draws the right bolt; the local
    // predictor reads it for the cheapest ammo gun (the stations share the pilot's magazine).
    private readonly Dictionary<ulong, uint[]> _turretGuns = new();

    // The EFFECTIVE equipment by slot for every ship with a MsgShipLoadout row (absent = the hull's
    // DefaultEquipment — the wire's omission rule), from the same row. Pushed to the local predictor
    // (flight stats, resource rule, shield max) and to each RemoteShip (boost plume, shield max).
    private readonly Dictionary<ulong, ushort[]> _equipment = new();

    // The omission-race fix: the LOCAL ship id a loadout table processed after its YouAre left OUT —
    // the server's positive word that it flies the authored loadout and its DefaultEquipment. The
    // local insert prefers it over the hangar's expectation, so a rejected pick can't be predicted.
    private ulong _localDefaultsConfirmed;

    // Per-remote-ship derived MountLastFire shadow (FireCadence): which tick each gun barrel last fired,
    // reconstructed from observed LastFireTick changes so SpawnBoltFor knows WHICH mounts fired a given
    // volley. Pruned with the ship.
    private readonly Dictionary<ulong, uint[]> _mountShadow = new();
    private static readonly List<ulong> _loadoutScratch = new(); // stale-key sweep, reused

    // What each ship has in its hold, from the same MsgShipLoadout row. Only the LOCAL
    // ship's copy is consumed (the owner's hold readout), but the mirror is kept per ship so the
    // "did this row's stowed set change?" test is a plain compare against the previous frame.
    private readonly Dictionary<ulong, (byte kind, uint itemId, byte count)[]> _hold = new();

    // Pilot nameplate per ship id (roster-sourced; snapshots carry no identity). PIG/pod ships with no
    // roster row simply aren't in the map -> no nameplate.
    private readonly Dictionary<ulong, string> _pilotNames = new();

    // Newest authoritative snapshot row per ship. The decoder mints a fresh (never mutated) Ship per
    // record, so holding the reference costs nothing — and a turret's bolt rebuild needs the ship's
    // authoritative pose/velocity/sector at its own fire tick, which MsgTurrets does not carry.
    private readonly Dictionary<ulong, Ship> _lastRow = new();

    // Set by NetPromoteLocal ONLY when a reconnect reclaims an already-mid-flight ship (that inner
    // re-insert skips the launch cinematic).
    private ulong? _reclaimedShipId;

    // CAPTAIN PROMOTION (v42 crews): a YouAre names a hull as ours, but LocalShip only exists once
    // that hull's first SNAPSHOT lands — a different (lossy) stream, so it can be a frame or two
    // behind the reliable YouAre. In that gap the client is neither flying nor riding, and every
    // "shipless" rule — the mandatory spawn hangar, the pull-back to the home overview, handing the
    // cursor back to a menu, the pre-launch re-home — would fire for those frames and blink the
    // screen. It matters most for a GUNNER promoted to captain when their captain leaves: they were
    // riding the very hull they are about to fly, so the ride ends on the YouAre and NOTHING else
    // covers the gap (on a normal launch the hangar is still up and papers over it). Everything that
    // reads "shipless" holds still while this is true. Deadline-bounded so a YouAre whose snapshot
    // never arrives (the hull died in the same breath) can't wedge the hangar shut for good.
    private const double AwaitingShipSec = 2.0;
    private ulong _awaitingShipId;
    private double _awaitingUntil;

    public bool AwaitingLocalShip =>
        _awaitingShipId != 0 && LocalShip == null && Time.GetTicksMsec() / 1000.0 < _awaitingUntil;

    // Scratch reused by EnemyShips()/FriendlyShips()/ShipObstacles() so the per-frame passes allocate none.
    private readonly List<RemoteShip> _enemyScratch = new();
    private readonly List<RemoteShip> _friendlyScratch = new();
    private readonly List<Collide.MovingShip> _shipObstacleScratch = new();

    // Parallel to _shipObstacleScratch (same order): each obstacle's RENDERED position + bound, stashed
    // ONLY under InterpStats.Enabled for the [predict-stats] sep_at_hit probe (NearestRenderedSep) — how
    // far the visibly-rendered ship sits from where the predictor resolved a time-aligned contact.
    private readonly List<(Vector3 Pos, float Bound)> _shipObstacleRendered = new();

    // Death-cam: on local death the chase camera holds on the death point for a beat (DeathCamSec) so the
    // player watches their own blast up close; the home-overview reset is deferred to the coordinator's
    // _Process (see NeedsHomeReset) so the death sector — and the blast — stay visible through the hold.
    private const double DeathCamSec = 1.2;
    private double _deathCamUntil = -1.0;
    private bool _pendingHomeReset;
    public bool DeathCamActive => Time.GetTicksMsec() / 1000.0 < _deathCamUntil;
    public Transform3D DeathCamShipTransform { get; private set; }

    // The local player's predicted ship, or null when not flying. Read by ShipController (prediction),
    // CameraRig (chase target), and Hud.
    public PredictionController? LocalShip { get; private set; }

    // RIDE-ALONG (v41 crews): the captain's ship we are crewing a turret station on, 0 = not riding.
    // Driven from the crew stream (FrameApplier.ApplyCrew → SetRiding). A seated gunner has no ship of
    // their own, so the client borrows the captain's: the camera chases that node and the VIEW follows
    // it across sectors through the same IWarpDriver seam our own ship uses (EnterSector on the way in,
    // BeginWarp on a sector change, so the gunner gets the warp flash too).
    private ulong _ridingShipId;

    public ulong RidingShipId => _ridingShipId;

    // Riding is strictly a NO-SHIP state: the moment we launch our own hull it stops (the server also
    // vacates the seat), so every gate can read this single flag.
    public bool Riding => LocalShip == null && _ridingShipId != 0;

    // The ridden ship's live node, or null while the crew frame is ahead of its first snapshot (or
    // once it despawns). CameraRig chases its MatchClock-interpolated transform — no new timeline.
    public Node3D? RidingNode => _ridingShipId != 0 && _nodes.TryGetValue(_ridingShipId, out var n) ? n : null;

    // ShipGone reason codes (mirror server Simulation.GoneDestroyed/GoneClean/GoneMatchEnd). A clean
    // removal is a voluntary dock or a pod rescue; lost-contact (2) is fog information loss; match-end
    // (3) is the server sweeping the finished match out of the world — all despawn without a blast.
    // Duration of the fog lost-contact mesh fade — brief, so the ship visibly slips out of sight.
    private const byte GoneClean = 1;
    public const byte GoneLostContact = 2;
    private const byte GoneMatchEnd = 3;
    private const byte GoneSideOut = 4; // blown up with its whole side, and no pod
    private const float ContactFadeSec = 0.5f;

    // ---- IShipQuery + coordinator handshakes ----------------------------------------------------

    public Dictionary<ulong, Node3D> Nodes => _nodes;

    // A shot passing through `at` along `direction` struck this ship: if its shield is up, ripple it there and
    // return true. False = the hit lands on the hull.
    public bool TryHitShield(ulong shipId, Vector3 at, Vector3 direction)
    {
        if (!_shield.TryGetValue(shipId, out var shield) || shield.Charge <= 0f || shield.Latch.Broken)
            return false;
        if (!_nodes.TryGetValue(shipId, out var node))
            return false;
        float max = MaxShieldOf(node);
        SkinOf(node)?.Hit(at, direction, max > 0f ? shield.Charge / max : 1f);
        return true;
    }

    // A shot passing through `at` along `direction` struck this ship's bare hull: show it there. Returns the spot
    // on the surface, or null if the ship has no model to show it on.
    public Vector3? HitHull(ulong shipId, WeaponDef? weapon, Vector3 at, Vector3 direction) =>
        _nodes.TryGetValue(shipId, out var node)
            ? HullDamage.Of(node, shipId, make: true)?.Hit(node, at, direction, weapon?.Damage ?? 0f)
            : null;

    // Take in a snapshot's hull for how damaged the ship looks. Pods only show the hits themselves.
    private void ObserveHull(Ship row, bool firstSight)
    {
        if (row.IsPod || !_nodes.TryGetValue(row.ShipId, out var node))
            return;
        float max = _defs.MaxHull(row.Team, (byte)row.Class, isPod: false, _teams);
        if (max <= 0f)
            return;
        float hull = Mathf.Clamp(row.Health / max, 0f, 1f);
        HullDamage.Of(node, row.ShipId, make: HullDamage.Shows(hull))?.Observe(hull, firstSight);
    }

    // Will one shot of `weapon` from `team`, with this much of its power left, destroy this ship, by its newest hull and shield?
    public bool WouldKill(ulong shipId, WeaponDef weapon, int team, float power) =>
        !weapon.IsHealing
        && team >= 0
        && _nodes.TryGetValue(shipId, out var node)
        && node is RemoteShip target
        && _defs.TryGetShipDef(target.IsPod ? GameContent.PodClassId : (byte)target.Class, out var hull)
        && weapon.Kills(
            weapon.Damage * power * _teams.TeamAttr((byte)team, TeamStateStore.AttrGunDamage),
            target.Equipment.Shield,
            _shield.TryGetValue(shipId, out var shield) ? shield.Charge : 0f,
            _defs.StationShieldDown * target.MaxShield,
            hull,
            target.Health
        );

    // The collision hull of a ship that reaches further from its centre than `hitRadius`, or null.
    public ConvexHull? BigHull(ulong shipId, float hitRadius) =>
        _lastRow.TryGetValue(shipId, out var row)
        && _collision.ShipHull(_defs, (byte)row.Class, row.IsPod) is { } hull
        && hull.Bound > hitRadius
            ? hull.Hull
            : null;

    private static float MaxShieldOf(Node3D node) =>
        node switch
        {
            PredictionController pc => pc.MaxShield,
            RemoteShip rs => rs.MaxShield,
            _ => 0f,
        };

    // The ship's shield skin, built the first time it is needed. It hangs on the ship and not on
    // "ShipModel", which first person hides: the pilot sees their own shield take hits too.
    private static ShieldSkin? SkinOf(Node3D node)
    {
        if (node.GetNodeOrNull<ShieldSkin>("ShieldSkin") is { } existing)
            return existing;
        if (node.GetNodeOrNull<Node3D>("ShipModel") is not { } model || !model.HasMeta(ShipModelLoader.ModelBoxMeta))
            return null;
        if (ShipModelLoader.HullOf(model) is not { } hull)
            return null;
        var skin = new ShieldSkin(hull, model.GetMeta(ShipModelLoader.ModelBoxMeta).AsAabb());
        node.AddChild(skin);
        return skin;
    }

    // ---- Ripcord effects (RipcordFx) ----
    // A ship seen at both ends is followed by its rows. An enemy whose other end is fogged is only lost or found,
    // and there the server's flash message (NetRipcordFx) tells a jump from ordinary contact.
    private const double RipcordFxWindow = 1.0; // s, for a ship's message and its rows to find each other
    private readonly Dictionary<ulong, double> _ripcordLeft = new(); // when a ship was last said or seen to leave
    private readonly Dictionary<ulong, double> _ripcordCame = new();
    private readonly Dictionary<ulong, double> _firstSeen = new();
    private bool _ripcordReveal; // the ship our view rides on has jumped, and the flash still covers it

    private static double Now => Time.GetTicksMsec() / 1000.0;

    private static bool Recent(Dictionary<ulong, double> when, ulong shipId) =>
        when.TryGetValue(shipId, out double at) && Now - at < RipcordFxWindow;

    private static RipcordCharge? ChargeOf(Node3D node, bool create)
    {
        var existing = RipcordCharge.On(node);
        if (existing != null || !create || HullIn(node) is not var (model, hull, box))
            return existing;
        var charge = new RipcordCharge(model, hull, box);
        node.AddChild(charge);
        return charge;
    }

    private static (Node3D Model, Node3D Hull, Aabb Box)? HullIn(Node3D node) =>
        node.GetNodeOrNull<Node3D>("ShipModel") is { } model
        && model.HasMeta(ShipModelLoader.ModelBoxMeta)
        && ShipModelLoader.HullOf(model) is { } hull
            ? (model, hull, model.GetMeta(ShipModelLoader.ModelBoxMeta).AsAabb())
            : null;

    // The countdown on the ship our view rides on, for JumpWarp.
    public RipcordCharge? ViewedRipcord() =>
        !SectorOverview.Active && ViewedShip is { } node ? ChargeOf(node, create: false) : null;

    private void ShowRipcordCountdown(Node3D node, byte left, bool ours)
    {
        if (ChargeOf(node, create: left > 0) is not { } charge)
            return;
        charge.FoldsItself = ours;
        charge.SetLeft(left);
    }

    // `node` still stands where the ship left from.
    private void PlayRipcordExit(Node3D node, ulong shipId, uint sector)
    {
        _ripcordLeft[shipId] = Now;
        if (HullIn(node) is not var (_, hull, box))
            return;
        _effects.SpawnEffect(RipcordExit.Create(node, hull, box), node.GlobalPosition, sector);
        Log.Print($"[WorldRenderer] ship {shipId} ripcorded out of sector {sector}");
        PlayRipcordSound(node.GlobalPosition, sector);
    }

    // `node` stands where the ship came out. Thrown out of a station it is already moving; at a probe it rests.
    private void PlayRipcordArrival(Node3D node, ulong shipId, uint sector, float speed)
    {
        _ripcordCame[shipId] = Now;
        if (HullIn(node) is not var (_, _, box))
            return;
        _effects.SpawnEffect(RipcordBurst.Create(box.Size.Z, bay: speed > 20f), node.GlobalPosition, sector);
        ChargeOf(node, create: true)?.Arrive();
        Log.Print($"[WorldRenderer] ship {shipId} ripcorded into sector {sector}");
        if (node != ViewedShip)
            PlayRipcordSound(node.GlobalPosition, sector);
    }

    // The ship our view rides on: our own, or the one we crew.
    private Node3D? ViewedShip => LocalShip ?? RidingNode;

    private void PlayRipcordSound(Vector3 at, uint sector)
    {
        if (sector == _sectors.LocalSector)
            SfxManager.Instance?.PlayAt(SfxManager.SfxId.RipcordJump, at);
    }

    // The arrival of the ship our view rides on waits until the flash clears, or we would never see it.
    public void RevealRipcordArrival()
    {
        if (!_ripcordReveal)
            return;
        _ripcordReveal = false;
        if (LocalShip is { } pc)
            PlayRipcordArrival(pc, pc.ShipId, _sectors.LocalSector, pc.Speed);
        else if (RidingNode is RemoteShip rs)
            PlayRipcordArrival(rs, rs.ShipId, _sectors.LocalSector, rs.Velocity.Length());
    }

    // One end of a jump, from the server. It may come before or after the rows that show the same thing, so the
    // plain flash waits a moment to see whether they do.
    public void NetRipcordFx(ulong shipId, uint sector, Vector3 pos, bool arriving)
    {
        var told = arriving ? _ripcordCame : _ripcordLeft;
        if (Recent(told, shipId))
            return;
        if (_nodes.TryGetValue(shipId, out var node) && node == ViewedShip)
            return;
        if (arriving && node is RemoteShip && Recent(_firstSeen, shipId))
        {
            PlayRipcordArrival(node, shipId, sector, _lastRow.TryGetValue(shipId, out var row) ? RowSpeed(row) : 0f);
            return;
        }
        if (arriving)
            _ripcordExpected[shipId] = Now;
        _container.GetTree().CreateTimer(0.2).Timeout += () =>
        {
            if (Recent(told, shipId))
                return;
            told[shipId] = Now;
            _effects.SpawnEffect(RipcordBurst.Create(ShipModelLoader.DefaultModelLength, bay: false), pos, sector);
            PlayRipcordSound(pos, sector);
        };
    }

    private readonly Dictionary<ulong, double> _ripcordExpected = new(); // announced, but not yet in our rows

    private static float RowSpeed(Ship row) => new Vector3(row.VelX, row.VelY, row.VelZ).Length();

    // Take in a snapshot's shield charge, and burn it away when it runs out.
    private void ObserveShield(Ship row)
    {
        _shield.TryGetValue(row.ShipId, out var shield);
        shield.Charge = row.Shield;
        if (_nodes.TryGetValue(row.ShipId, out var node) && shield.Latch.Observe(row.Shield, MaxShieldOf(node)))
        {
            SkinOf(node)?.Break();
            // Our own hull, or the one we ride, has the cockpit cue for this (SystemRing).
            if (node != LocalShip && _ridingShipId != row.ShipId && node.Visible)
                SfxManager.Instance?.PlayAt(SfxManager.SfxId.ShieldDown, node.GlobalPosition);
        }
        _shield[row.ShipId] = shield;
    }

    public int Count => _nodes.Count;

    // Death-cam home-reset handshake: the coordinator's _Process pulls the view back to the home overview
    // once the hold expires (deferred from DeleteShip so the death sector stays visible), then clears it.
    // AwaitingLocalShip: a hull of ours is one snapshot away (the promoted gunner's ride ended on the
    // YouAre and armed this), so the pull-back would land — and be undone — inside a frame or two.
    public bool NeedsHomeReset =>
        _pendingHomeReset && LocalShip == null && !DeathCamActive && _ridingShipId == 0 && !AwaitingLocalShip;

    public void ClearPendingHomeReset() => _pendingHomeReset = false;

    // Start (shipId != 0) or end (0) riding a captain's turret station. Entering mid-match is the same
    // view move a spawn makes — abandon any deferred warp and settle into the ridden ship's sector with
    // no flash — because the gunner didn't travel, their viewpoint was reassigned. Ending while still
    // shipless arms the deferred pull-back to the home overview, exactly like losing a pod.
    public void SetRiding(ulong shipId)
    {
        if (_ridingShipId == shipId)
            return;
        bool wasRiding = _ridingShipId != 0;
        _ridingShipId = shipId;
        SetRiddenHullHidden(false); // a new (or no) ride always starts with the hull drawn
        if (shipId != 0)
        {
            _deathCamUntil = -1.0; // taking a seat supersedes a death-cam hold
            _pendingHomeReset = false;
            // The crew frame can land BEFORE the captain's first snapshot; InsertShip re-runs this.
            if (_nodes.TryGetValue(shipId, out var node) && !SectorView.InSector(node, _sectors.LocalSector))
                EnterRiddenSector(SectorView.SectorOf(node, _sectors.LocalSector));
            return;
        }
        if (wasRiding && LocalShip == null)
            _pendingHomeReset = _sectors.LocalSector != _warp.HomeSector;
    }

    // Follow the ridden ship into `sector` without a warp flash — the spawn seam (AbandonWarp +
    // EnterSector), not BeginWarp: nothing moved, the viewpoint was (re)assigned.
    private void EnterRiddenSector(uint sector)
    {
        _warp.AbandonWarp();
        _warp.EnterSector(sector);
        Log.Print($"[WorldRenderer] riding ship {_ridingShipId} → sector {sector}");
    }

    // ---- HUD queries ----------------------------------------------------------------------------

    // Live enemy ship nodes (team != local team) with HUD presence. Shared scratch — read immediately.
    // Fog eyeball tier: an enemy NOT in the radar-visible set is streamed for its MESH only (no HUD/
    // targeting presence), so it's excluded here; the 3D mesh keeps rendering because it lives in _nodes.
    public List<RemoteShip> EnemyShips()
    {
        _enemyScratch.Clear();
        if (_player.MarkerTeam is byte lt)
        {
            bool fog = _defs.FogOfWar;
            foreach (var node in _nodes.Values)
                if (
                    node is RemoteShip rs
                    && rs.Team != lt
                    && !rs.IsPod
                    && rs.Visible
                    && (!fog || _radar.IsRadarVisible(rs.ShipId))
                )
                    _enemyScratch.Add(rs);
        }
        return _enemyScratch;
    }

    // Live friendly ship nodes (team == local team, including allied pods). The local ship is a
    // PredictionController (not in _nodes) so it's naturally excluded.
    public List<RemoteShip> FriendlyShips()
    {
        _friendlyScratch.Clear();
        if (_player.MarkerTeam is byte lt)
            foreach (var node in _nodes.Values)
                if (node is RemoteShip rs && rs.Team == lt && rs.Visible)
                    _friendlyScratch.Add(rs);
        return _friendlyScratch;
    }

    // The same in every sector, for picking the whole team on the F3 map.
    public IEnumerable<RemoteShip> Teammates()
    {
        foreach (var node in _nodes.Values)
            if (node is RemoteShip rs && rs.Team == _player.MarkerTeam)
                yield return rs;
    }

    // A live friendly ship by id, IGNORING the view-sector visibility filter — the F3 map keeps units
    // selected while the commander views OTHER sectors. Null once despawned.
    public RemoteShip? FriendlyShipById(ulong shipId) =>
        _player.MarkerTeam is byte team
        && _nodes.TryGetValue(shipId, out var node)
        && node is RemoteShip rs
        && rs.Team == team
            ? rs
            : null;

    // Team of a ship node (for the own-base dock-disc carve-out). -1 if unknown.
    public static int ShipTeamOf(Node3D ship) =>
        ship switch
        {
            PredictionController pc => pc.Team,
            RemoteShip rs => rs.Team,
            _ => -1,
        };

    public static (byte Cls, bool IsPod) ShipClassOf(Node3D ship) =>
        ship switch
        {
            PredictionController pc => ((byte)pc.Class, pc.IsPod),
            RemoteShip rs => ((byte)rs.Class, rs.IsPod),
            _ => ((byte)0, false),
        };

    // Velocity of a ship node, for the dock angle-of-attack gate in the thud test. The local
    // predicted ship reports its exact predicted velocity; remote ships report the interpolator's
    // smoothed velocity (close enough for a cosmetic thud).
    public static Vector3 ShipVelocityOf(Node3D ship) =>
        ship switch
        {
            PredictionController pc => pc.Velocity,
            RemoteShip rs => rs.Velocity,
            _ => Vector3.Zero,
        };

    // The newest authoritative row for a ship, for the few HUD readouts RemoteShip doesn't mirror
    // (the fuel tank, the afterburner ramp): a crew gunner's system ring reads the captain's from here
    // rather than growing a second copy of them on the node.
    public bool TryLastRow(ulong shipId, out Ship row) => _lastRow.TryGetValue(shipId, out row!);

    // The other ships the LOCAL predicted ship can bump into: every visible remote ship in the local
    // sector, as shared MovingShip obstacles. Fogged / other-sector ships aren't included — a small
    // predict-miss the server reconciles. One reusable buffer; PredictionController consumes it each tick.
    //
    // TIME-ALIGNMENT (ram fix): the local ship predicts `targetTick` (a few ticks AHEAD of authority),
    // so an obstacle must be where the remote ship IS at that tick — not its rendered pose (interp-
    // delayed ~100 ms BEHIND authority) paired with a differently-lagged eased velocity. Take the newest
    // authoritative sample and dead-reckon it forward by dt = (targetTick − sampleTick) on the shared
    // server-tick timeline (MotionInterpolator.MsPerTick), clamped [0, 300] ms so a stale coarse sample
    // can't be flung far; ram targets are near ⇒ full-rate ⇒ the cap rarely binds. Position advances at
    // the raw wire velocity, attitude by the local angular velocity (same convention the interpolator
    // extrapolates with), and vel = the SAME wire velocity — so pos and vel come from one instant. When
    // the sample is missing, fall back to today's rendered pose + eased velocity.
    public List<Collide.MovingShip> ShipObstacles(uint targetTick)
    {
        _shipObstacleScratch.Clear();
        _shipObstacleRendered.Clear();
        double targetMs = targetTick * MotionInterpolator.MsPerTick;
        foreach (var node in _nodes.Values)
        {
            if (node is not RemoteShip rs || !rs.Visible)
                continue;
            if (!SectorView.InSector(rs, _sectors.LocalSector))
                continue;
            var hull = _collision.ShipHull(_defs, (byte)rs.Class, rs.IsPod);
            float bound = hull?.Bound ?? CollisionConfig.ShipRadius;

            Vector3 p,
                v;
            Quaternion q;
            if (rs.TryGetLatestSample(out double sampleMs, out var lp, out var lrot, out var lvel, out var lang))
            {
                float dt = (float)(System.Math.Clamp(targetMs - sampleMs, 0.0, 300.0) / 1000.0);
                p = lp + lvel * dt;
                q = MotionInterpolator.AdvanceRot(lrot, lang, dt);
                v = lvel;
            }
            else
            {
                p = rs.Position;
                q = rs.Quaternion;
                v = rs.Velocity;
            }
            _shipObstacleScratch.Add(
                new Collide.MovingShip(
                    new Vec3(p.X, p.Y, p.Z),
                    new Quat(q.X, q.Y, q.Z, q.W),
                    new Vec3(v.X, v.Y, v.Z),
                    rs.Mass,
                    hull?.Hull,
                    bound,
                    rs.BayOpen ? hull?.Bay?.Parts : null
                )
            );
            // Rendered pose stash for the sep_at_hit probe (measurement only). rs.Position is the pose
            // actually on screen this frame — the visible obstacle the predicted contact should be
            // compared against.
            if (InterpStats.Enabled)
                _shipObstacleRendered.Add((rs.Position, bound));
        }
        return _shipObstacleScratch;
    }

    // [predict-stats] sep_at_hit probe: surface separation from `predictedPos` (the local ship's
    // predicted position, Godot space — identical to sim space, ShipMath.ToGodot is identity) to the
    // NEAREST remote obstacle's RENDERED position, minus both bounding radii. Reads the rendered poses
    // stashed by the ShipObstacles pass that ran this same tick (no re-scan, no allocation). Only called
    // on a LIVE prediction contact under InterpStats.Enabled; a big sentinel when no obstacles exist.
    public float NearestRenderedSep(Vector3 predictedPos)
    {
        float best = float.MaxValue;
        foreach (var (pos, bound) in _shipObstacleRendered)
        {
            float sep = predictedPos.DistanceTo(pos) - bound - CollisionConfig.ShipRadius;
            if (sep < best)
                best = sep;
        }
        return best;
    }

    // ---- Network entry points -------------------------------------------------------------------

    // Whether this frame can take another ship, when building them may take `budgetMs`. It always can take one.
    public bool HasTimeToInsert(float budgetMs) => _insertFrame != Engine.GetProcessFrames() || _insertMs < budgetMs;

    private ulong _insertFrame = ulong.MaxValue;
    private double _insertMs;

    public void NetInsertShip(Ship row, bool local)
    {
        ulong frame = Engine.GetProcessFrames();
        if (frame != _insertFrame)
            (_insertFrame, _insertMs) = (frame, 0);
        ulong began = Time.GetTicksUsec();
        _lastRow[row.ShipId] = row;
        InsertShip(row, local);
        ObserveShield(row);
        ObserveHull(row, firstSight: true);
        RebuildTurretBarrels(); // the crew frame may have landed before this hull's first snapshot
        _insertMs += (Time.GetTicksUsec() - began) / 1000.0;
    }

    // Hulls that are gone. Freeing one takes close to a millisecond, so when a crowd goes at once they are only hidden,
    // and freed a few per frame.
    private const int WrecksPerFrame = 3;
    private readonly Queue<Node3D> _wrecks = new();

    private void Discard(Node3D node)
    {
        node.RemoveMeta(SectorView.SectorMeta); // or the next look at the sector would show it again
        node.Visible = false;
        node.ProcessMode = Node.ProcessModeEnum.Disabled;
        _wrecks.Enqueue(node);
    }

    public void FreeWrecks()
    {
        for (int i = 0; i < WrecksPerFrame && _wrecks.TryDequeue(out var node); i++)
            if (GodotObject.IsInstanceValid(node)) // a world rebuild may have been quicker
                node.QueueFree();
    }

    public void NetUpdateShip(Ship oldRow, Ship newRow)
    {
        _lastRow[newRow.ShipId] = newRow;
        UpdateShip(oldRow, newRow);
        ObserveShield(newRow);
        ObserveHull(newRow, firstSight: false);
    }

    public void NetDeleteShip(Ship row, byte reason)
    {
        _shield.Remove(row.ShipId);
        _mounts.Remove(row.ShipId); // immediate prune; the next MsgShipLoadout omits it anyway
        _turretGuns.Remove(row.ShipId);
        _equipment.Remove(row.ShipId);
        _mountShadow.Remove(row.ShipId);
        _hold.Remove(row.ShipId);
        _lastRow.Remove(row.ShipId);
        _turrets.Remove(row.ShipId);
        _turretBarrels.Remove(row.ShipId); // the views are children of the node DeleteShip frees
        DeleteShip(row, reason);
    }

    // Reconcile the loadout mirror to the streamed table (replace-whole, reconcile-by-omission). Only ids that
    // ACTUALLY changed re-seed the local predictor (the frame also arrives as a ~0.5s keepalive). The v40 hold tail, the turret guns and the equipment ride the same row but
    // are tracked SEPARATELY. `localShipId` is FrameApplier's current binding (0 = none).
    public void NetShipLoadouts(List<LoadoutRow> table, ulong localShipId)
    {
        _loadoutScratch.Clear();
        foreach (var id in _mounts.Keys)
            _loadoutScratch.Add(id);
        bool localListed = false;
        _bays.Clear();
        _gunState.Clear();
        foreach (var row in table)
        {
            _bays[row.ShipId] = (row.ProbeCargoId, row.MineCargoId, row.ChaffCargoId);
            _gunState[row.ShipId] = (row.ReadyTicks, row.GunsOff);
            _loadoutScratch.Remove(row.ShipId);
            localListed |= row.ShipId == localShipId;
            PushHold(row.ShipId, row.Hold);
            PushTurretGuns(row.ShipId, row.TurretGuns);
            PushEquipment(row.ShipId, row.EquipmentIds);
            if (_mounts.TryGetValue(row.ShipId, out var old) && old.AsSpan().SequenceEqual(row.WeaponIds))
                continue; // unchanged keepalive row
            _mounts[row.ShipId] = row.WeaponIds; // a swapped gun keeps its mount's cadence, as on the server
            if (LocalShip is { } pc && pc.ShipId == row.ShipId)
                pc.SetLoadout(row.WeaponIds); // the authoritative echo of what the server accepted
        }
        foreach (var shipId in _loadoutScratch) // omitted = back on the authored loadout + default equipment
        {
            _mounts.Remove(shipId);
            PushTurretGuns(shipId, System.Array.Empty<uint>());
            PushEquipment(shipId, null);
            PushHold(shipId, System.Array.Empty<(byte, uint, byte)>()); // omitted ⇒ the hold is empty too
            if (LocalShip is { } pc && pc.ShipId == shipId)
                pc.SetLoadout(null);
        }

        // THE OMISSION-RACE FIX. A table that leaves OUR ship out is the server's positive word that it
        // flies the authored loadout and its DefaultEquipment: YouAre and this stream are both reliable
        // and ordered, YouAre goes out first (ClientHub.SendPerClientFrames), and the snapshot that
        // inserts the ship comes after both. The prune loop above can't see it — it only prunes ids
        // that once HAD a row — so a hangar pick the server rejected used to be predicted for the whole
        // sortie; with the afterburner a part, that is a reconcile on every boost. Push the defaults
        // now if the ship already exists, and remember the id so InsertShip prefers them over the
        // hangar's expectation. (A table that lists the ship clears the mark: its row is the truth.)
        if (localListed)
            _localDefaultsConfirmed = 0;
        else if (localShipId != 0 && _localDefaultsConfirmed != localShipId)
        {
            _localDefaultsConfirmed = localShipId;
            if (LocalShip is { } local && local.ShipId == localShipId)
            {
                local.SetLoadout(null);
                local.SetEquipment(null);
                local.SetTurretGuns(null);
            }
        }
        if (LocalShip is { } own)
            own.ReadyTicks = ReadyTicksOf(own.ShipId);
    }

    // Adopt one ship's turret station guns, pushing a change to the local predictor (its cheapest
    // ammo gun spans the stations). An empty list prunes the entry — the authored guns stand.
    private void PushTurretGuns(ulong shipId, uint[] turretGuns)
    {
        bool had = _turretGuns.TryGetValue(shipId, out var old);
        if (turretGuns.Length == 0)
        {
            if (!had)
                return;
            _turretGuns.Remove(shipId);
        }
        else if (had && old.AsSpan().SequenceEqual(turretGuns))
            return; // unchanged keepalive
        else
            _turretGuns[shipId] = turretGuns;
        if (LocalShip is { } pc && pc.ShipId == shipId)
            pc.SetTurretGuns(turretGuns.Length == 0 ? null : turretGuns);
    }

    // Adopt one ship's effective equipment (null = back on its DefaultEquipment), pushing a change to
    // the ship's node: the local predictor (flight stats, pools, shield max) or a RemoteShip (boost
    // plume, shield max). The frame is also a keepalive, so an unchanged row pushes nothing.
    private void PushEquipment(ulong shipId, ushort[]? ids)
    {
        bool had = _equipment.TryGetValue(shipId, out var old);
        if (ids is null ? !had : had && old.AsSpan().SequenceEqual(ids))
            return;
        if (ids is null)
            _equipment.Remove(shipId);
        else
            _equipment[shipId] = ids;
        switch (_nodes.TryGetValue(shipId, out var node) ? node : null)
        {
            case PredictionController pc:
                pc.SetEquipment(ids);
                break;
            case RemoteShip rs:
                rs.SetEquipment(ids);
                break;
        }
    }

    // A ship's effective equipment by slot as the loadout table streams it — null = its hull's
    // DefaultEquipment (resolve through DefRegistry.EffectiveEquipment either way). The HUD's read
    // seam for a hull it has no node-level copy of (a gunner's captain).
    public ushort[]? EquipmentOf(ulong shipId) => _equipment.TryGetValue(shipId, out var e) ? e : null;

    // The cargo line in a ship's probe bay; 0 = no row says, so any probes aboard are the first line.
    public (uint Probe, uint Mine, uint Chaff) BaysOf(ulong shipId) =>
        _bays.TryGetValue(shipId, out var bays) ? bays : default;

    // A ship's effective turret station guns (null = the authored stations).
    public uint[]? TurretGunsOf(ulong shipId) => _turretGuns.TryGetValue(shipId, out var g) ? g : null;

    // Adopt one ship's hold, pushing it to the local predictor only when it actually moved (the
    // frame is also a ~0.5 s keepalive). An empty hold prunes the mirror entry, so a hull that
    // dropped its cargo stops carrying a stale row.
    private void PushHold(ulong shipId, (byte kind, uint itemId, byte count)[] hold)
    {
        bool had = _hold.TryGetValue(shipId, out var old);
        if (had && old.AsSpan().SequenceEqual(hold))
            return;
        if (hold.Length == 0)
        {
            if (!had)
                return; // nothing cached and nothing carried: no change to push
            _hold.Remove(shipId);
        }
        else
            _hold[shipId] = hold;
        if (LocalShip is { } pc && pc.ShipId == shipId)
            pc.SetHold(hold.Length == 0 ? null : hold);
    }

    // Apply the latest roster to live ship nodes. Called whenever the roster lands — which may be a frame
    // after a ship's first snapshot and again across respawns (the pilot's ShipId changes).
    public void NetApplyPilotNames(IReadOnlyList<LobbyPlayer> roster)
    {
        _pilotNames.Clear();
        foreach (var p in roster)
            if (p.ShipId != 0 && !string.IsNullOrEmpty(p.Name))
                _pilotNames[p.ShipId] = p.Name;

        foreach (var (shipId, node) in _nodes)
        {
            string nm = _pilotNames.TryGetValue(shipId, out var n) ? n : "";
            if (node is RemoteShip rs)
                rs.SetPilotName(nm);
            else if (node is PredictionController pc)
                pc.SetPilotName(nm);
        }
    }

    // Bolt synthesis (the coordinator's SpawnBoltFor, → BoltRenderer in C2) reads a firing ship's effective
    // mounts and maintains its per-barrel FireCadence shadow. Exposed here because the mount mirror lives
    // with the ship; the bolt renderer drives the replay against it.
    public uint[]? MountsFor(ulong shipId) => _mounts.TryGetValue(shipId, out var m) ? m : null;

    public uint[]? ReadyTicksOf(ulong shipId) => _gunState.GetValueOrDefault(shipId).ReadyTicks;

    public byte[]? GunsOffOf(ulong shipId) => _gunState.GetValueOrDefault(shipId).GunsOff;

    public uint[] MountShadow(ulong shipId, int slotCount)
    {
        if (!_mountShadow.TryGetValue(shipId, out var shadow) || shadow.Length < slotCount)
            _mountShadow[shipId] = shadow = new uint[slotCount];
        return shadow;
    }

    // A YouAre named shipId as OUR ship. On a reconnect reclaim the ship already existed and a snapshot may
    // have rendered it as a remote ship; drop that stale node so the next snapshot re-inserts it as a
    // predicted LOCAL ship. No-op when missing or already the local ship (the normal first-spawn case).
    public void NetPromoteLocal(ulong shipId)
    {
        // A YouAre names a hull that is ours — so the deferred pull-back to the home overview is moot,
        // whatever armed it. This matters for the crew GUNNER's escape pod (v42 slice 2b): the captain
        // dying ends the ride (SetRiding(0) arms the reset) and the server hands the gunner their own
        // pod, but MsgCrew and YouAre are not ordered against each other. The pod's own InsertShip
        // clears it too; doing it here as well closes the window either arrival order opens, so the
        // view never blinks back to the home battlefield for a frame on the way into the pod.
        _pendingHomeReset = false;
        if (LocalShip is not null && LocalShip.ShipId == shipId)
            return;
        // This hull is ours from now on, but LocalShip only exists once its snapshot lands. Hold every
        // shipless rule still until then (see AwaitingLocalShip) — for a PROMOTED GUNNER the ride has
        // just ended under them and nothing else is covering the screen.
        _awaitingShipId = shipId;
        _awaitingUntil = Time.GetTicksMsec() / 1000.0 + AwaitingShipSec;
        if (_nodes.TryGetValue(shipId, out var node) && node is RemoteShip)
        {
            // Two paths land here: a reconnect reclaim of an in-flight ship, and a crew gunner promoted
            // to CAPTAIN of the hull they were riding (already rendered as a RemoteShip). Mark it so the
            // re-insert as a local ship skips the launch cinematic — neither is "launching".
            _reclaimedShipId = shipId;
            _nodes.Remove(shipId);
            _forgetCollidingShip(shipId);
            node.QueueFree();
        }
    }

    // ---- Crew-served turrets (v42 crews slice 2) ------------------------------------------------

    // One MANNED station's last known state. Indexed by STATION SLOT (TurretStations order), which is
    // NOT the wire's SeatIndex — the frame carries HardpointDef.Index and TurretStations.SlotOf maps
    // it, so a hull that ever authors its turret indices out of order still lands on the right slot.
    private struct TurretState
    {
        public Vec3 Aim;
        public uint LastFireTick;
        public bool Manned;
    }

    private readonly Dictionary<ulong, TurretState[]> _turrets = new();
    private readonly Dictionary<ulong, TurretBarrelView?[]> _turretBarrels = new();

    // --crew-demo harness readout: what this client currently believes about a hull's stations, plus
    // how many remote turret bolts it has rebuilt so far (the captain's side of the fire round trip).
    public int TurretBoltsSeen { get; private set; }

    // How old (in ticks, against TurretsMessage.Tick) a station's fire stamp may be and still draw a
    // bolt — the same window BoltRenderer.SpawnTurretBolt rewinds the muzzle over. uint
    // subtraction: a stamp "ahead" of the frame wraps huge and is rejected too.
    private const uint StaleTurretFireTicks = BoltRenderer.MaxFireRewindTicks;

    public string TurretDebug(ulong shipId)
    {
        if (!_turrets.TryGetValue(shipId, out var state))
            return $"ship {shipId}: no turret state (bolts seen {TurretBoltsSeen})";
        var sb = new System.Text.StringBuilder($"ship {shipId}: bolts seen {TurretBoltsSeen};");
        for (int i = 0; i < state.Length; i++)
            sb.Append(
                $" slot{i} manned={state[i].Manned} aim=({state[i].Aim.X:0.00},{state[i].Aim.Y:0.00},{state[i].Aim.Z:0.00}) fire={state[i].LastFireTick}"
            );
        return sb.ToString();
    }

    // The crew roster + our own client id, handed over on every MsgCrew (ShipRenderer is built before
    // the connection exists, so this can't be a ctor dependency). The roster is authoritative for
    // WHICH gun each station mounts — a captain re-assigns them in the hangar, so the authored
    // hardpoint gun is only the fallback for a ship whose crew record we haven't seen.
    private CrewStore? _crew;
    private int _localClientId = -1;

    // The ridden hull's model container while the gunner sits INSIDE their turret (CameraRig.
    // TurretFirstPerson): one Visible flip on "ShipModel" hides the hull, its cosmetics and the barrel
    // views (the same seam the pilot's cockpit uses on their own hull). Restored on every exit path —
    // view change, ride end, node loss — so a hull never stays invisible for the next rider.
    private Node3D? _hiddenRideModel;

    public void SetRiddenHullHidden(bool hide)
    {
        Node3D? model = hide ? RidingNode?.GetNodeOrNull<Node3D>("ShipModel") : null;
        if (ReferenceEquals(model, _hiddenRideModel))
            return;
        if (_hiddenRideModel is { } old && GodotObject.IsInstanceValid(old))
        {
            old.Visible = true;
            (old.GetParent() as RemoteShip)?.SetInside(false);
        }
        _hiddenRideModel = model;
        if (model is not null)
        {
            model.Visible = false;
            (model.GetParent() as RemoteShip)?.SetInside(true);
        }
    }

    // MsgCrew landed: seats opened/closed, so re-derive the barrel views and forget the state of any
    // seat the roster now shows OPEN (a stale aim would leave a ghost barrel tracking nothing).
    public void OnCrewChanged(CrewStore crew, int localClientId)
    {
        _crew = crew;
        _localClientId = localClientId;
        foreach (var (shipId, state) in _turrets)
        {
            // MsgCrew is a PER-TEAM roster: an ENEMY crewed ship is never in it, so its absence says
            // nothing about that ship's seats — its state lives on MsgTurrets alone (and dies with
            // the ship). Clearing it here would wipe every enemy barrel on each ~0.5 s keepalive.
            if (!RosterCovers(shipId))
                continue;
            var stations = StationsFor(shipId);
            if (crew.ShipByShipId(shipId) is not { } ship)
            {
                System.Array.Clear(state);
                continue;
            }
            for (int slot = 0; slot < state.Length && slot < stations.Count; slot++)
                if (CrewStore.MannedGunAt(ship, stations[slot].Index) is null)
                    state[slot] = default;
        }
        RebuildTurretBarrels();
    }

    // MsgTurrets: live aim + fire for every manned station this client can see. A seat missing from the
    // frame simply keeps its last state (the stream is lossy and on-change); OnCrewChanged is what
    // drops a seat, on the MsgCrew that shows it open.
    public void ApplyTurrets(StellarAllegiance.Shared.Net.TurretsMessage m)
    {
        foreach (var rec in m.Turrets)
        {
            if (!_lastRow.TryGetValue(rec.ShipId, out var row))
                continue; // the turret frame outran this hull's first snapshot; the next one lands it
            // Our OWN seat is predicted locally (aim and bolts both) — adopting the server's echo
            // would snap the reticle back a round trip and double every shot.
            if (IsLocalSeat(rec.ShipId, rec.SeatIndex))
                continue;

            var stations = StationsFor(rec.ShipId);
            int slot = TurretStations.SlotOf(stations, rec.SeatIndex);
            if (slot < 0)
                continue;
            if (!_turrets.TryGetValue(rec.ShipId, out var state) || state.Length != stations.Count)
                _turrets[rec.ShipId] = state = new TurretState[stations.Count];

            uint wasFire = state[slot].Manned ? state[slot].LastFireTick : 0u;
            state[slot].Aim = new Vec3(rec.AimX, rec.AimY, rec.AimZ);
            state[slot].LastFireTick = rec.LastFireTick;
            state[slot].Manned = true;

            // This station's OWN fire stamp advanced ⇒ exactly one shot left it since we last looked.
            // (A pod carries no crew; the guard mirrors the pilot-bolt path.) The stamp must also be
            // FRESH against the frame's tick: the first record we ever see for a station (it just
            // entered our AOI, or the world was rebuilt) carries whatever the station last fired,
            // possibly minutes ago — an aim-only update must not replay that as a phantom bolt.
            if (
                rec.LastFireTick != wasFire
                && rec.LastFireTick != 0
                && m.Tick - rec.LastFireTick <= StaleTurretFireTicks
                && !row.IsPod
                && TurretGun(row, stations[slot], slot) is { } w
            )
            {
                _bolts.SpawnTurretBolt(row, stations[slot], w, state[slot].Aim, rec.LastFireTick);
                TurretBoltsSeen++;
            }

            EnsureBarrel(rec.ShipId, row, stations, slot)?.SetAim(ShipMath.ToGodot(state[slot].Aim));
        }
    }

    // The LOCAL gunner's own aim, pushed every frame by TurretController — their barrel follows the
    // live gimbal rather than the server echo they deliberately ignore.
    public void SetLocalTurretAim(ulong shipId, byte seatIndex, Vector3 aim)
    {
        if (!_lastRow.TryGetValue(shipId, out var row))
            return;
        var stations = StationsFor(shipId);
        int slot = TurretStations.SlotOf(stations, seatIndex);
        if (slot >= 0)
            EnsureBarrel(shipId, row, stations, slot)?.SetAim(aim);
    }

    // Barrel length (pivot → muzzle) of the turret view this station of the ship gets, 0 when the ship has
    // no node yet. The bolt spawns push a turret tracer's start out by this much along the aim.
    public float TurretBarrelLength(ulong shipId, HardpointDef station) =>
        _nodes.TryGetValue(shipId, out var node) && node.GetNodeOrNull<Node3D>("ShipModel") is { } model
            ? TurretBarrelView.LengthFor(model.GetMeta("ModelLength", 0f).AsSingle(), station.TurretSize)
            : 0f;

    // Is this ship one the team crew roster (MsgCrew, per team) is authoritative for? Only our own
    // team's ships are; for anything else "not in the roster" carries no information.
    private bool RosterCovers(ulong shipId) =>
        _lastRow.TryGetValue(shipId, out var row) && _player.MarkerTeam is byte team && row.Team == team;

    // Is (ship, seat) the station WE man? Only ever true for one seat at a time.
    private bool IsLocalSeat(ulong shipId, byte seatIndex) =>
        _localClientId >= 0
        && _crew?.SeatOf(_localClientId) is { } mine
        && mine.ShipId == shipId
        && mine.SeatIndex == seatIndex;

    // A hull's station list, cached per class: the local gunner's barrel asks for it every frame, and
    // the answer only changes when the def stream is rebuilt (Reset drops the cache). A class whose def
    // hasn't arrived yet is NOT cached — the miss must resolve once it does.
    private readonly Dictionary<byte, List<HardpointDef>> _stationsByClass = new();
    private static readonly List<HardpointDef> _noStations = new();

    private List<HardpointDef> StationsFor(ulong shipId)
    {
        if (!_lastRow.TryGetValue(shipId, out var row))
            return _noStations;
        byte cls = (byte)row.Class;
        if (_stationsByClass.TryGetValue(cls, out var cached))
            return cached;
        if (_defs.GetHardpoints(cls) is not { } hps)
            return _noStations;
        return _stationsByClass[cls] = TurretStations.Of(hps);
    }

    // The gun a station actually fires: the captain's assignment from the crew roster (authoritative —
    // it is what the server bound at launch), else the authored hardpoint gun. Null when neither
    // resolves to a bolt weapon, in which case there is no bolt to rebuild.
    private WeaponDef? TurretGun(Ship row, HardpointDef hp, int slot)
    {
        // Roster first (own team), then the MsgShipLoadout turret tail — the only source for an ENEMY
        // ship, whose crew record we never see — and the authored gun last.
        uint id = (_crew?.ShipByShipId(row.ShipId) is { } ship ? CrewStore.MannedGunAt(ship, hp.Index) : null)
            ?? (_turretGuns.TryGetValue(row.ShipId, out var guns) && slot < guns.Length ? guns[slot] : (uint?)null)
            ?? hp.WeaponId;
        var w = _defs.GetWeapon(id);
        return w is not null && w.Kind.IsGun() ? w : null;
    }

    // Re-derive every crewed ship's barrel views from the roster: one per MANNED station, nothing at an
    // open one. Idempotent and cheap (a handful of crewed ships), so it runs on each MsgCrew and on a
    // fresh ship insert rather than being driven from a per-frame pass.
    private void RebuildTurretBarrels()
    {
        if (_crew is null)
            return;
        foreach (var ship in _crew.Ships)
        {
            if (ship.ShipId == 0 || !_lastRow.TryGetValue(ship.ShipId, out var row))
                continue;
            var stations = StationsFor(ship.ShipId);
            for (int slot = 0; slot < stations.Count; slot++)
            {
                if (CrewStore.MannedGunAt(ship, stations[slot].Index) is not null)
                    EnsureBarrel(ship.ShipId, row, stations, slot);
                else
                    DropBarrel(ship.ShipId, slot);
            }
        }
        // Crews that vanished from the roster entirely (captain docked/left): their ships may still be
        // in view, so the barrels have to come down explicitly.
        // (Own team only — the roster never lists an enemy crew, see RosterCovers.)
        foreach (var (shipId, views) in _turretBarrels)
            if (RosterCovers(shipId) && _crew.ShipByShipId(shipId) is null)
                for (int slot = 0; slot < views.Length; slot++)
                    DropBarrel(shipId, slot);
    }

    private TurretBarrelView? EnsureBarrel(ulong shipId, Ship row, List<HardpointDef> stations, int slot)
    {
        if (slot < 0 || slot >= stations.Count)
            return null;
        if (!_turretBarrels.TryGetValue(shipId, out var views) || views.Length != stations.Count)
            _turretBarrels[shipId] = views = new TurretBarrelView?[stations.Count];
        if (views[slot] is { } live && Godot.GodotObject.IsInstanceValid(live))
            return live;
        if (!_nodes.TryGetValue(shipId, out var node) || node.GetNodeOrNull<Node3D>("ShipModel") is not { } model)
            return null;

        if (!_defs.TryGetShipDef((byte)row.Class, out var def))
            return null;

        var hp = stations[slot];
        var view = TurretBarrelView.Create(
            def.TurretModel,
            new Vector3(hp.OffX, hp.OffY, hp.OffZ),
            new Vector3(hp.DirX, hp.DirY, hp.DirZ),
            model.GetMeta("ModelLength", 0f).AsSingle(),
            hp.TurretSize,
            row.Team
        );
        model.AddChild(view);
        views[slot] = view;
        return view;
    }

    private void DropBarrel(ulong shipId, int slot)
    {
        if (!_turretBarrels.TryGetValue(shipId, out var views) || slot >= views.Length)
            return;
        if (views[slot] is { } view)
        {
            if (Godot.GodotObject.IsInstanceValid(view))
                view.QueueFree();
            views[slot] = null;
        }
    }

    // ---- Lifecycle ------------------------------------------------------------------------------

    private void InsertShip(Ship row, bool local)
    {
        if (_nodes.ContainsKey(row.ShipId))
            return;

        Node3D node;
        long probe = FrameProbe.Now();
        if (local)
        {
            var pc = new PredictionController { Name = $"Ship_{row.ShipId}" };
            node = pc;
            _container.AddChild(pc);
            pc.AddChild(ShipModelLoader.Build(_defs, row.Class, row.IsPod, _shipMaterial(row.Team, row.IsPig)));
            FrameProbe.Mark("..build", probe);
            ShipModelLoader.AttachEngineGlow(pc, _defs, row.Class, row.IsPod, row.Team);
            FrameProbe.Mark("..glow", probe);
            pc.Initialize(row, _defs, _teams);
            FrameProbe.Mark("..init", probe);
            // Seed the loadout + equipment prediction flies with, in priority order: the authoritative
            // MsgShipLoadout row when it already landed (reliable, sent the spawn tick right after
            // YouAre — it normally precedes this insert); the defaults when a table since YouAre
            // positively LEFT the ship out (the omission-race fix: the server rejected or never needed
            // the hangar's picks); else the hangar's optimistic expectation (corrected by the next
            // table either way). Pods fly no guns and no parts — skip.
            if (!row.IsPod)
            {
                bool confirmedDefaults = _localDefaultsConfirmed == row.ShipId;
                pc.SetLoadout(
                    _mounts.TryGetValue(row.ShipId, out var mountIds) ? mountIds
                    : confirmedDefaults ? null
                    : _defs.GetHardpoints((byte)row.Class) is { } hps
                        ? StellarAllegiance.Ui.LoadoutState.Shared.ExpectedEffectiveIds((byte)row.Class, hps)
                    : null
                );
                pc.SetEquipment(
                    _equipment.TryGetValue(row.ShipId, out var equipIds) ? equipIds
                    : confirmedDefaults ? null
                    : ExpectedEquipment(row)
                );
                pc.SetTurretGuns(_turretGuns.TryGetValue(row.ShipId, out var turretGuns) ? turretGuns : null);
                pc.ReadyTicks = ReadyTicksOf(row.ShipId);
                pc.SetHold(_hold.GetValueOrDefault(row.ShipId));
            }
            // Fresh launch gets the establishing cinematic; a reconnect reclaim of a ship already in flight
            // does not (NetPromoteLocal tagged it). A hull leaving the bay also gets the launch cue — but
            // not an escape pod, which is flung from a wreck, not launched.
            if (_reclaimedShipId == row.ShipId)
                _reclaimedShipId = null;
            else
            {
                pc.SetMeta("Launched", true);
                if (!row.IsPod)
                    SfxManager.Instance?.PlayCockpit(SfxManager.SfxId.Launch);
            }
            // Predict collisions against the local sector's hulls (sector follows the ship on warp) ...
            pc.SetCollisionProvider(() => _collision.BodiesIn(_sectors.LocalSector, _clock.Seconds));
            // ... and against the other SHIPS in the local sector (interpolated remote poses), with this
            // hull's own collision hull for the hull-aware contact — mirroring server Pass C.
            pc.SetShipCollisionProvider(
                ShipObstacles,
                () =>
                    _collision.ShipHull(_defs, (byte)pc.Class, pc.IsPod) is { } own
                        ? (own.Hull, own.Bound, pc.BayOpen ? own.Bay?.Parts : null)
                        : null,
                NearestRenderedSep
            );
            if (_pilotNames.TryGetValue(row.ShipId, out var localPilot))
                pc.SetPilotName(localPilot);
            LocalShip = pc;
            _player.LocalTeam = row.Team;
            // Our own hull supersedes any ride (the server vacated the seat too). Route the end of the
            // ride through the hull-hide seam rather than just zeroing the id: a gunner PROMOTED to
            // captain of this very hull may have been sitting INSIDE its turret, and the mirror must not
            // keep pointing at the model of the node this insert replaces.
            SetRiddenHullHidden(false);
            _ridingShipId = 0;
            _awaitingShipId = 0; // the snapshot every shipless rule was holding still for just landed
            // Respawn cancels any in-flight death-cam: the camera follows the new ship at once.
            _deathCamUntil = -1.0;
            _pendingHomeReset = false;
            _warp.AbandonWarp(); // a spawn/respawn supersedes any deferred warp swap
            _nodes[row.ShipId] = node;
            _sectors.SetNodeSector(node, row.SectorId);
            // Follow the local ship's sector and re-show that sector's world.
            FrameProbe.Mark("localShip", probe);
            _warp.EnterSector(row.SectorId);
            Log.Print($"[WorldRenderer] local ship {row.ShipId} spawned (team {row.Team}, sector {row.SectorId})");
            return;
        }

        ulong perfT0 = Time.GetTicksUsec();
        var rs = new RemoteShip { Name = $"Ship_{row.ShipId}" };
        node = rs;
        _container.AddChild(rs);
        rs.AddChild(ShipModelLoader.Build(_defs, row.Class, row.IsPod, _shipMaterial(row.Team, row.IsPig)));
        ShipModelLoader.AttachEngineGlow(rs, _defs, row.Class, row.IsPod, row.Team);
        rs.Initialize(row, _defs, _clock, _teams, _alephs);
        // The loadout table can precede a remote ship's first snapshot: hand over the equipment it
        // already streamed (absent = the hull's defaults, which Initialize resolved).
        if (_equipment.TryGetValue(row.ShipId, out var remoteEquip))
            rs.SetEquipment(remoteEquip);
        if (_pilotNames.TryGetValue(row.ShipId, out var pilot))
            rs.SetPilotName(pilot);
        _nodes[row.ShipId] = node;
        _sectors.SetNodeSector(node, row.SectorId);
        _firstSeen[row.ShipId] = Now;
        if (Recent(_ripcordExpected, row.ShipId))
            PlayRipcordArrival(node, row.ShipId, row.SectorId, RowSpeed(row));
        else if (row.RipcordLeft > 0)
            ShowRipcordCountdown(rs, row.RipcordLeft, ours: false);
        // The crew frame that seated us can precede the captain's first snapshot, so the ride's sector
        // follow lands HERE on that ordering (SetRiding found no node to read a sector off).
        if (_ridingShipId == row.ShipId && LocalShip == null && row.SectorId != _sectors.LocalSector)
            EnterRiddenSector(row.SectorId);
        FrameProbe.Mark("remoteShip", probe);
        ulong perfMs = (Time.GetTicksUsec() - perfT0) / 1000;
        if (perfMs > 2)
            Log.Print($"[perf] remote ship {row.ShipId} (class {row.Class}) insert {perfMs}ms");
    }

    // Whether the ship ripcorded between these two rows. The countdown must have been all but over: a ship that
    // drifts through a gate mid-countdown changes sector too. Far beyond any ship's travel between rows.
    private const byte RipcordLastSteps = 5; // 1 s, slack for lost snapshots
    private const float RipcordJumpDist = 300f;

    private static bool Ripcorded(Ship from, Ship to)
    {
        if (from.RipcordLeft is 0 or > RipcordLastSteps || to.RipcordLeft != 0)
            return false;
        var move = new Vector3(to.PosX - from.PosX, to.PosY - from.PosY, to.PosZ - from.PosZ);
        return to.SectorId != from.SectorId || move.LengthSquared() > RipcordJumpDist * RipcordJumpDist;
    }

    private void UpdateShip(Ship oldRow, Ship newRow)
    {
        if (!_nodes.TryGetValue(newRow.ShipId, out var node))
            return;
        bool ripcorded = Ripcorded(oldRow, newRow);
        switch (node)
        {
            case PredictionController pc:
                // Follow-authority autopilot: the server raises ShipFlagAutopilot while it's steering our
                // ship. Switch prediction into/out of follow-authority mode on the edges and sync the HUD.
                // A ripcord countdown is flown by the server too, so it follows authority the same way.
                bool counting = ShipController.SyncRipcord(newRow.RipcordLeft, ripcorded);
                ShowRipcordCountdown(pc, counting ? newRow.RipcordLeft : (byte)0, ours: true);
                if (newRow.Autopilot != pc.ServerAutopilot)
                {
                    pc.ServerAutopilot = newRow.Autopilot;
                    ShipController.SyncApEngaged(newRow.Autopilot);
                }
                bool steered = newRow.Autopilot || counting;
                if (steered != pc.AutopilotActive)
                    pc.SetAutopilot(steered);
                // A sector change on the LOCAL ship is a warp: hard-snap prediction to the new position (no
                // spring easing across the discontinuity) and hand the cover→swap→reveal to the coordinator.
                bool warped = newRow.SectorId != _sectors.LocalSector;
                pc.OnAuthoritative(newRow, warped || ripcorded);
                pc.SetMeta(SectorView.SectorMeta, (int)newRow.SectorId);
                _ripcordReveal |= ripcorded;
                if (warped)
                    _warp.BeginWarp(newRow.SectorId, ripcorded);
                else if (ripcorded)
                    _warp.PulseWarpFlash();
                break;
            case RemoteShip rs:
                // LastFireTick advanced → this ship fired since the last update we saw. Synthesize the bolt
                // locally (no Projectile rows are replicated).
                if (newRow.LastFireTick != oldRow.LastFireTick && newRow.LastFireTick != 0 && !newRow.IsPod)
                    _bolts.SpawnBoltFor(newRow);
                // A sector change on the ship we're RIDING is our warp too: reuse the local ship's
                // cover→swap→reveal pipeline so the gunner gets the same flash + deferred repaint.
                // Tested before SetNodeSector so the compare is against the still-current local sector.
                bool ridingWarp =
                    _ridingShipId == newRow.ShipId && LocalShip == null && newRow.SectorId != _sectors.LocalSector;
                // Seen from outside, a ship going through a gate is drawn down its throat.
                if (
                    newRow.SectorId != oldRow.SectorId
                    && !ripcorded
                    && _ridingShipId != newRow.ShipId
                    && rs.SwallowedBy() is { } swallowed
                )
                    _effects.SpawnEffect(swallowed, swallowed.Position, oldRow.SectorId);
                bool ridden = _ridingShipId == newRow.ShipId && LocalShip == null;
                if (ripcorded)
                {
                    if (!ridden)
                        PlayRipcordExit(rs, newRow.ShipId, oldRow.SectorId);
                    rs.ResetInterpolation();
                }
                ShowRipcordCountdown(rs, newRow.RipcordLeft, ridden);
                rs.OnAuthoritative(newRow, _clock.ServerTick);
                _sectors.SetNodeSector(rs, newRow.SectorId); // a remote ship may have warped in/out
                if (ridden)
                    _ripcordReveal |= ripcorded;
                else if (ripcorded)
                    PlayRipcordArrival(rs, newRow.ShipId, newRow.SectorId, RowSpeed(newRow));
                if (ridingWarp)
                    _warp.BeginWarp(newRow.SectorId, ripcorded);
                else if (ripcorded && _ridingShipId == newRow.ShipId && LocalShip == null)
                    _warp.PulseWarpFlash();
                break;
        }
    }

    // The hangar's expected equipment for our freshly launched hull (tier-migrated through the team's
    // techs, exactly as the server resolves it), or null when that is the hull's defaults.
    private ushort[]? ExpectedEquipment(Ship row)
    {
        if (!_defs.TryGetShipDef((byte)row.Class, out var def))
            return null;
        byte team = row.Team;
        bool Owns(ushort techIdx) => _teams.OwnsTech(team, techIdx);

        return StellarAllegiance.Ui.LoadoutState.Shared.ExpectedEquipment((byte)row.Class, def, Owns, _defs.GetEquipment);
    }

    // reason: 0 = destroyed (blast + death-cam), 1 = clean despawn (voluntary dock / pod rescue),
    // 2 = fog lost-contact (quiet fade, no blast), 3 = match-end teardown (gone, nothing else).
    private void DeleteShip(Ship row, byte reason)
    {
        // The hull a YouAre promised us died before its first snapshot: stop holding the shipless rules
        // still (the deadline would, eventually — this makes the spawn hangar reopen at once).
        if (_awaitingShipId == row.ShipId)
            _awaitingShipId = 0;
        if (!_nodes.Remove(row.ShipId, out var node))
            return;

        bool local = LocalShip == node;

        // A clean removal (rescue or home dock) is not a death — it vanishes, no blast. Reason 2 (fog
        // lost-contact) removes quietly like a clean despawn — no blast, no death-cam.
        bool clean = reason == GoneClean || reason == GoneLostContact;
        bool rescued = row.IsPod && reason == GoneClean;

        // Fog lost-contact: information loss, not a kill. Coast the mesh out with a short quiet fade, flash
        // the "CONTACT LOST" note, and let the dim ghost glyph take over. Reason 2 only ever targets an
        // ENEMY ship (you always see your own), so LocalShip is untouched here.
        if (reason == GoneLostContact)
        {
            if (local)
                LocalShip = null; // defensive: reason 2 shouldn't hit the local ship
            _contactLost.OpenContactLostWindow();
            // An enemy that ripcorded out of sight folds away like any other.
            if (row.RipcordLeft is 1 or 2 && node is RemoteShip)
            {
                PlayRipcordExit(node, row.ShipId, row.SectorId);
                Discard(node);
                return;
            }
            // An enemy that went through a gate is usually lost by leaving the sector: into the throat, not a fade.
            if (node is RemoteShip { EnteringAleph: true } leaving && leaving.SwallowedBy() is { } swallowed)
            {
                _effects.SpawnEffect(swallowed, swallowed.Position, row.SectorId);
                Discard(node);
                return;
            }
            (node as RemoteShip)?.BeginFadeOut(); // its cloak shimmer must not fight the fade's transparency
            NodeFx.QuietFade(node, ContactFadeSec);
            return;
        }

        // Match-end teardown: the server swept the finished match out of the world. Not a dock and not a
        // death — no blast, no sound, no death-cam, no hangar defaults; the ship is simply gone. It also
        // arrives (reliable) ahead of the lossy snapshot that carries Ended, so latch MatchOver here: the
        // mandatory spawn hangar must not open over the post-match board in between.
        if (reason == GoneMatchEnd)
        {
            if (local)
                LocalShip = null;
            if (_ridingShipId == row.ShipId)
                SetRiding(0);
            WorldRenderer.LatchMatchOver();
            Discard(node);
            return;
        }

        if (!clean)
        {
            // A fiery blast at the death point. For the local ship place it at the predicted node position
            // the player was watching (not the lagging authoritative row coords) so the blast — and the
            // death-cam framed on it below — line up. Remote ships have no prediction; use row coords.
            Vector3 deathPos = local ? node.GlobalPosition : new Vector3(row.PosX, row.PosY, row.PosZ);
            float length = ShipModelLoader.TargetLength(_defs, row.Class, row.IsPod);
            var boom = ExplosionEffect.CreateShipDeath(length, new Vector3(row.VelX, row.VelY, row.VelZ));
            _effects.SpawnEffect(boom, deathPos, row.SectorId);
            SfxManager.Instance?.PlayAt(SfxManager.BlastOf(length * 0.5f), deathPos, pitch: 0.95f + GD.Randf() * 0.1f);
        }

        // Home: our hull docked, our pod was rescued (which lands us back at base just the same), or the
        // captain's hull we ride docked with its crew still seated.
        if (reason == GoneClean && (local || _ridingShipId == row.ShipId))
        {
            SfxManager.Instance?.PlayCockpit(SfxManager.SfxId.Dock);
            Voice.Ship("welcome_home");
        }

        if (local)
        {
            LocalShip = null;
            // A local COMBAT ship going clean can only mean it docked. Remember the base + hull so the
            // hangar defaults the next relaunch to them.
            var captured = StellarAllegiance.Ui.LoadoutState.Shared.Captured;
            if (reason == GoneClean && !row.IsPod)
            {
                captured?.Dock((PredictionController)node, row, BaysOf(row.ShipId));
                _bases.RememberDockedBase(node.GlobalPosition, row.SectorId, row.Team);
                UserPrefs.SetLastShip((byte)row.Class);
            }
            else
                captured?.Forget();
            // Death-cam ONLY when the local POD is DESTROYED, or our side is out — the real death (spawn menu reopens). A local
            // COMBAT ship's death instead ejects an escape pod the SAME tick (its OnShipInsert re-points
            // LocalShip), so skip the death-cam there and only fire it for the pod.
            if (reason == GoneSideOut || (row.IsPod && !rescued))
            {
                // Hold the chase camera on the death point for a beat; the return to the home overview is
                // deferred until the hold expires (see NeedsHomeReset), keeping the death sector on screen.
                DeathCamShipTransform = node.GlobalTransform;
                _deathCamUntil = Time.GetTicksMsec() / 1000.0 + DeathCamSec;
                _pendingHomeReset = _sectors.LocalSector != _warp.HomeSector;
            }
            else if (row.IsPod)
            {
                // Local pod rescued: no blast to hold on, but still return the view to the home overview.
                _pendingHomeReset = _sectors.LocalSector != _warp.HomeSector;
            }
        }
        // The ship we were riding just went away (the captain docked, died, or left) — the crew record
        // is dissolved server-side and the next MsgCrew confirms it, but end the ride now so the camera
        // doesn't chase a freed node for a frame. Runs AFTER the blast so the explosion still spawns in
        // the (still local) ridden sector.
        if (_ridingShipId == row.ShipId)
            SetRiding(0);
        Discard(node);
    }

    // World rebuild (reconnect / leave): blank the ship state. Mirrors the coordinator's old Reset — mounts
    // and the reclaim tag are intentionally NOT cleared (the next loadout frame / promote reconciles them).
    public void Reset()
    {
        _nodes.Clear();
        _shield.Clear();
        _hold.Clear(); // a rebuilt world re-pushes every hold from the next MsgShipLoadout
        _pilotNames.Clear();
        _lastRow.Clear();
        _ripcordLeft.Clear();
        _ripcordCame.Clear();
        _ripcordExpected.Clear();
        _firstSeen.Clear();
        _ripcordReveal = false;
        _turrets.Clear(); // re-seeded by the next MsgCrew + MsgTurrets
        _turretBarrels.Clear(); // the views went with the freed ship nodes
        _hiddenRideModel = null; // went with its node
        _stationsByClass.Clear(); // a rebuilt world re-streams the defs the cache was derived from
        _localDefaultsConfirmed = 0; // a rebuilt world re-binds our ship from the next YouAre + table
        StellarAllegiance.Ui.LoadoutState.Shared.Captured?.Forget(); // another side, or a new pilot to the server
        LocalShip = null;
        _deathCamUntil = -1.0;
        _pendingHomeReset = false;
        _ridingShipId = 0; // the rebuilt world re-seats us from the next MsgCrew
        _awaitingShipId = 0; // a rebuilt world re-binds our ship from the next YouAre
    }
}
