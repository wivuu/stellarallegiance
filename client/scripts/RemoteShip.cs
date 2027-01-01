using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;
using StellarAllegiance.Ui;

// Other players' ships (T6). The client cannot predict a remote ship (it doesn't
// have that player's input), so it renders authoritative snapshots behind an
// adaptive delay via the shared MotionInterpolator: Hermite interpolation between
// samples on the wire velocities, bounded velocity dead-reckoning past the newest
// sample, and error-blend (no snap) when a late authoritative sample lands. All
// smoothing mechanics (tick-stamped samples, adaptive gap-sized delay, corrupt-
// sample guards) live in MotionInterpolator; the playback CLOCK is the client-wide
// MatchClock render timeline (ServerNowMs — delta-accumulated, never a raw wall
// read: see MatchClock). This node is just the ship-flavored consumer (flags, HUD
// state, engine glow, mining roll).
public partial class RemoteShip : Node3D
{
    private readonly MotionInterpolator _interp = new(MotionInterpolator.Tunables.Default);

    // The server tick of the first row this ship came with.
    public uint FirstTick { get; private set; }

    // The moment on the server's tick timeline (ms) this ship is drawn at: a little in the past.
    public double DrawnMs => _clock.ServerNowMs - _interp.DelayMs;

    // How fast the smoothed Velocity eases toward the latest authoritative value, as
    // an exponential rate (1/s). ~16 → ~60 ms time constant: fast enough to feel
    // responsive, slow enough to bridge the gaps between snapshots smoothly.
    private const float VelSmoothRate = 16f;

    public ulong ShipId { get; private set; }
    public byte Team { get; private set; }

    // Hull class (Scout/Fighter/Bomber) straight off the row. TargetMarkers uses it to pick
    // the per-class HUD glyph; a pod (IsPod) overrides this with the pod symbol.
    public ShipClass Class { get; private set; }

    // AI combat drone (PIG) rather than a player ship — read straight off the row. Orthogonal to
    // Kind (a PIG pod is IsPig && Kind.Pod). TargetMarkers uses it to highlight drones distinctly.
    public bool IsPig { get; private set; }

    // The ship's ROLE (Ship.Kind): Combat / Pod / Miner / Constructor / Carrier. Single source of truth for the
    // derived reads below; TargetMarkers switches on it to pick the HUD glyph.
    public ShipKind Kind { get; private set; }

    // Escape pod (Kind.Pod): harmless, unarmed. Excluded from the enemy target set (no marker, no Tab
    // focus) so you don't waste a lock on a drifting opponent's pod.
    public bool IsPod => Kind == ShipKind.Pod;

    // AI mining ship (Kind.Miner): a non-combat harvester. TargetMarkers tags a focused one "MINER".
    public bool IsMiner => Kind == ShipKind.Miner;
    public bool IsConstructor => Kind == ShipKind.Constructor;

    // A carrier whose shield is down (Ship.BayOpen): ships collide with its walls and fly through its bay.
    public bool BayOpen { get; private set; }

    // A constructor drone that has sunk into its target rock and is now BUILDING: the opaque build
    // sphere fully envelops it, so WorldRenderer hides the mesh to stop it poking through. Once set it
    // stays hidden until the drone despawns (Building is terminal), so the per-snapshot sector-visibility
    // pass must NOT re-show it — SetNodeSector/RefreshSectorVisibility honor this flag. Without it the
    // frame-rate hide and the snapshot-rate re-show fought and the drone blinked at the snapshot rate.
    public bool HideForBuild { get; set; }

    // Actively transferring ore (Ship.IsMining / ShipFlagMining): toggles per tick as the server's
    // miner grinds a rock. WorldRenderer reads this to attach/detach the mining beam; _Process rolls
    // the cosmetic ship model while it's set. Updated in Push (NOT Initialize — it's per-tick state).
    public bool IsMining { get; private set; }

    // Smoothed authoritative velocity (u/s, Godot space) for the target-lead indicator
    // (TargetMarkers). The value comes straight from the Ship row (`Ship.Vel`) rather
    // than being finite-differenced from positions — differencing 30 Hz snapshots over
    // their jittery arrival-time delta was noisy enough to make the lead reticle jump
    // even in straight-line flight. The row velocity is exact but still arrives in
    // ~18.7 Hz steps at irregular times, so _Process eases Velocity toward the latest
    // row value (_velTarget) each frame to tween out the steps.
    public Vector3 Velocity { get; private set; }
    private Vector3 _velTarget;

    // Authoritative hull + shield, straight off the Ship row each snapshot, so the HUD can draw a
    // health indicator around a Tab-focused target (TargetMarkers.DrawTargetHealthArc). Latest-value
    // assignment — a HUD arc needs no interpolation, and Push already drops out-of-order frames.
    // Max values come LIVE from the defs (not from spawn health): a target can already be damaged
    // when it enters our AOI, so its cur/max must derive from the def, not the first row. 0 until the
    // def streams in (client-no-baked-tuning-fallback) — the arc simply holds off until then.
    // MaxShield is the EQUIPPED shield part × the team's MaxShieldShip attribute (equipment PR) — 0
    // for a ship flying no shield part (a shieldless hull, an emptied slot, every pod), so no shield
    // band is drawn.
    public float Health { get; private set; }
    public float Shield { get; private set; }

    // Authoritative instance mass off the Ship row — the local ship's ship-ship collision
    // prediction weights its impulse share by it, matching the server's ResolveShipImpulse.
    public float Mass { get; private set; }
    public float MaxHealth => _defs != null && _teams != null ? _defs.MaxHull(Team, (byte)Class, IsPod, _teams) : 0f;
    public float MaxShield =>
        _defs != null && _teams != null ? _defs.MaxShield(Team, (byte)Class, IsPod, _equipIds, _teams) : 0f;
    private DefRegistry _defs = null!;
    private TeamStateStore? _teams; // team attribute vector (shield / energy maxima)
    private MatchClock _clock = null!; // render timeline (ServerNowMs) + the snapshot tick samples are stamped with

    // ---- Equipment + pools (equipment PR) ----
    // The ship's effective equipment by slot, pushed by ShipRenderer from its MsgShipLoadout row (null
    // = the hull's DefaultEquipment, the omission rule). Drives the boost plume gate and MaxShield.
    private ushort[]? _equipIds;
    public ushort[]? EquipmentIds => _equipIds;
    public EquipmentSet Equipment => _defs != null ? _defs.EffectiveEquipment((byte)Class, IsPod, _equipIds) : default;
    public bool HasCloak => Equipment.Cloak is not null;

    // Latest authoritative pools off the row (energy / magazine / pack charges / cloak level) — exact,
    // the pools LastInputTick's fire phase began with. The cloak level drives the shimmer for EVERY
    // viewer (fog decides whether an enemy is streamed at all); a friendly target's readouts use it.
    public ShipPools Pools { get; private set; }
    public float CloakLevel => ShipResources.CloakFraction(Pools.Cloak);
    public float MaxEnergy => _defs != null && _teams != null ? _defs.MaxEnergy(Team, (byte)Class, IsPod, _teams) : 0f;
    public int MaxAmmo => _defs != null ? _defs.MaxAmmo((byte)Class, IsPod) : 0;

    // The shimmer actually shown: eased toward the row's level (30 Hz steps of the u16 ramp) so the
    // hull fades smoothly; re-applied now and then while cloaked so a node added under the model
    // later (a turret barrel) joins the effect. Stopped for good once the ship is fading out.
    private const float CloakEaseRate = 10f; // 1/s
    private const double CloakReapplySec = 0.5;
    private float _cloakShown;
    private float _cloakApplied;
    private double _cloakReapplyAcc;
    private bool _fadingOut;

    // Whether the shown level has left 0 for the current cloak run (equipment PR audio) — the edge
    // this ship's own PlayAt cue fires on, distinct from the pilot's own hull (which cues off the
    // toggle LATCH in Hud.cs, not the level: nothing streams a latch bit for a hull that isn't ours).
    private bool _cloakAudible;

    // Swap the ship's effective equipment (a loadout row landed / was dropped). What the parts drive on
    // this node (the throttle proxy, the shield maximum) is derived from it live.
    public void SetEquipment(ushort[]? ids) => _equipIds = ids;

    // Stop driving the cloak shimmer: the node is being faded out (fog lost contact) and the fade owns
    // every mesh's transparency from here.
    public void BeginFadeOut() => _fadingOut = true;

    // Cosmetic throttle-proxy inputs (engine glow) from the ship's flight stats — its EQUIPPED
    // afterburner decides whether the synthesized plume may light. A missing def just leaves the
    // harmless defaults until it lands — no baked tuning on the client. Run each frame: the team's
    // multipliers can arrive, or change with research, at any time.
    private void RefreshFlightProxy()
    {
        if (_defs != null && _teams != null && _defs.TryGetStats(Team, (byte)Class, IsPod, _equipIds, _teams, out var s))
        {
            _maxSpeed = s.MaxSpeed;
            _canBoost = s.AbThrust > 0f;
        }
    }

    // Dynamic engine glow. A remote ship has no input to read, so its throttle is
    // approximated from forward speed as a fraction of the class max — fast forward
    // flight lights the engines, drifting/turning lets them idle.
    private EngineGlow? _engine;
    private float _maxSpeed = 1f;
    private bool _canBoost; // the ship carries an afterburner part (AbThrust > 0); gates the synthesized plume

    // PIG afterburner: drones have no input to read, so we synthesize occasional
    // afterburner bursts when one swings onto a new heading (added realism — a
    // drone gunning it out of a turn). Purely cosmetic, mirrors a player's key.
    private const float PigTurnThreshold = 0.7f; // rad/s of heading change that counts as "turning"
    private float _burnTimer; // remaining burst seconds
    private float _burnCooldown; // seconds until the next burst roll
    private Vector3 _prevHeading; // last travel direction (for turn detection)
    private bool _hasHeading;

    // Cosmetic mining roll: while IsMining, the ShipModel child gently barrel-rolls about the hull's
    // forward axis (a "beam grinding" flourish); it eases back to upright when the flag drops. The
    // ship's LOGICAL transform stays server-true — only the model child spins, the same local-VFX
    // precedent as the synthesized afterburner. The applied roll = _rollPhase × _rollBlend, so
    // dropping the flag (blend → 0) unwinds the roll smoothly to 0 without snapping.
    private const float MiningRollRate = 25f * Mathf.Pi / 180f; // ~25°/s barrel roll (rad/s)
    private const float MiningRollEase = 6f; // blend ease rate (1/s) in/out of the roll
    private Node3D? _shipModel; // cached ShipModel child (lazy)
    private bool _lookedUpShipModel;
    private float _rollPhase; // accumulated roll angle (rad) while mining
    private float _rollBlend; // 0..1 eased presence of the roll

    // Hand over the engine glow built by WorldRenderer; driven from _Process.
    public void AttachEngine(EngineGlow engine) => _engine = engine;

    // Floating pilot nameplate (other players only — the local ship is a PredictionController and
    // never gets one). Created lazily the first time a non-empty name resolves; PIGs/pods that never
    // resolve a name never allocate one. Billboarded + fixed screen size so it stays readable at any
    // range and orientation, no depth test so the hull never clips it.
    private Label3D? _nameplate;
    private bool _nameplateHidden; // the local gunner sits inside this hull's turret (no floating captain name)

    // Set by ShipRenderer while the local gunner looks out of one of its turrets: it sounds like the inside of a ship
    // then, and its nameplate hides (the hull is hidden too; a name floating in the gun sight would be the only thing
    // left of it). Survives a later rename.
    public void SetInside(bool inside)
    {
        _nameplateHidden = inside;
        _engine?.SetInside(inside);
    }

    private string _pilotName = "";

    // The resolved pilot name ("" for a PIG/pod or before the roster lands) — read by the TargetPane.
    public string PilotName => _pilotName;

    public void SetPilotName(string name) => Nameplate.SetText(ref _nameplate, ref _pilotName, name, Team, this);

    private IAlephQuery? _alephs;

    // On its way into a gate on screen (used to tell a warp from an ordinary loss of contact).
    public bool EnteringAleph =>
        Visible
        && _alephs?.NearestShown(Position, AlephSwallow.EntryRange) is { } gate
        && AlephSwallow.Entering(gate, Position, Velocity);

    public void Initialize(Ship row, DefRegistry defs, MatchClock clock, TeamStateStore teams, IAlephQuery? alephs = null)
    {
        _clock = clock;
        _alephs = alephs;
        ShipId = row.ShipId;
        Team = row.Team;
        Class = row.Class;
        IsPig = row.IsPig;
        Kind = row.Kind;
        _defs = defs; // kept so MaxHealth/MaxShield can resolve the defs live (they may stream in later)
        _teams = teams;
        // Cosmetic throttle-proxy denominator only (engine glow), so a missing def just
        // leaves the harmless 1f default until the row lands — no baked tuning on the
        // client. Pod-aware so a pod's proxy reads against its slow cap. Starts on the hull's
        // default equipment; ShipRenderer pushes a loadout row's parts via SetEquipment.
        _equipIds = null;
        _burnCooldown = (float)GD.RandRange(1.0, 3.0); // stagger drones' first burst roll
        _interp.StatsId = row.ShipId; // fidelity-instrumentation bucket key (no-op unless InterpStats.Enabled)
        Push(row, clock.ServerTick);
        // A ship first seen (or back in AOI) already cloaked appears at its level with no fade-in and
        // no CloakOn cue: only a level change watched on THIS node is an audible edge.
        _cloakShown = ShipResources.CloakFraction(row.Pools.Cloak);
        _cloakAudible = _cloakShown > 0f;
    }

    public void OnAuthoritative(Ship row, uint serverTick) => Push(row, serverTick);

    // Forget the motion so far, so the next row places the ship instead of gliding it there (a ripcord jump).
    public void ResetInterpolation() => _interp.Reset();

    // Newest raw authoritative sample (server instant + pose + wire velocity + local ang-velocity),
    // for the local predictor's TIME-ALIGNED ram obstacles. Delegates to the interpolator; returns
    // false before the first sample. See MotionInterpolator.TryGetLatest / ShipRenderer.ShipObstacles.
    public bool TryGetLatestSample(
        out double serverMs,
        out Vector3 pos,
        out Quaternion rot,
        out Vector3 vel,
        out Vector3 angVelLocal
    ) => _interp.TryGetLatest(out serverMs, out pos, out rot, out vel, out angVelLocal);

    private void Push(Ship row, uint serverTick)
    {
        bool first = !_interp.HasSamples;
        bool accepted = _interp.Push(
            serverTick,
            new Vector3(row.PosX, row.PosY, row.PosZ),
            new Quaternion(row.RotX, row.RotY, row.RotZ, row.RotW),
            new Vector3(row.VelX, row.VelY, row.VelZ),
            new Vector3(row.AngVelX, row.AngVelY, row.AngVelZ),
            hasVel: true
        );
        if (!accepted)
            return; // stale/out-of-order frame — per-tick state below would regress too

        _velTarget = _interp.LatestVelocity;

        // Latest authoritative hull/shield for the focused-target HP arc (no interpolation needed).
        Health = row.Health;
        Shield = row.Shield;
        Mass = row.Mass;
        Pools = row.Pools;
        BayOpen = row.BayOpen;
        IsMining = row.IsMining; // per-tick mining flag → drives the beam (WorldRenderer) + model roll (_Process)

        if (first)
        {
            FirstTick = serverTick;
            // First sample: render at it until a pair exists to interpolate, and seed the
            // velocity so it eases from the real value rather than ramping from zero.
            _interp.Evaluate(_clock.ServerNowMs, out var p, out var q);
            Position = p;
            Quaternion = q;
            Velocity = _velTarget;
        }
    }

    public override void _Process(double delta)
    {
        var t0 = PerfBuckets.Now();
        // Ease the smoothed velocity toward the latest authoritative value (frame-rate
        // independent), tweening out the snapshot-rate steps the lead reticle reads.
        Velocity = Velocity.Lerp(_velTarget, 1f - Mathf.Exp(-VelSmoothRate * (float)delta));

        // Hold the nameplate at a constant on-screen size across the flight / F3 camera FOVs.
        if (_nameplate is not null)
        {
            // The target's name stands under its bracket.
            _nameplate.Visible =
                _pilotName.Length > 0 && !_nameplateHidden && TargetMarkers.FocusedId != ShipId && TargetMarkers.Marks(this);
            Nameplate.UpdateScale(_nameplate, SectorOverview.ActiveCamera);
        }

        // Throttle proxy: forward speed (local +Z) as a fraction of the class max.
        // Uses last frame's orientation, which is imperceptible for a glow. Afterburner
        // has no networked signal, so players approximate it from near-top-speed flight
        // and PIGs get synthesized turn-bursts.
        if (_engine != null)
        {
            RefreshFlightProxy();
            Vector3 fwd = (Quaternion * Vector3.Back).Normalized(); // ship-local +Z forward
            float throttle = Velocity.Dot(fwd) / _maxSpeed;
            // Boost-less hulls (Scout/Bomber/Pod) never light an afterburner, even at top
            // speed or out of a hard turn — keeps remote VFX consistent with the flight model.
            float boost =
                !_canBoost ? 0f
                : IsPig ? PigBoost((float)delta)
                : Mathf.SmoothStep(0.92f, 1f, throttle);
            _engine.SetThrottle(throttle, boost);
            if (boost > 0f)
                _engine.SetBooster(_defs?.EffectiveEquipment((byte)Class, IsPod, _equipIds).Afterburner);
        }

        UpdateCloak(delta);
        UpdateMiningRoll((float)delta);

        // The shared interpolator owns the whole pose pipeline: adaptive delay, Hermite
        // interpolation on the wire velocities, bounded dead-reckoning, error-blend correction.
        // Evaluated on the client-wide render timeline (MatchClock.ServerNowMs), the same
        // delta-accumulated clock the own ship and the bolts advance on.
        if (_interp.HasSamples && _clock.HasServerTime)
        {
            _interp.Evaluate(_clock.ServerNowMs, out var p, out var q);
            Position = p;
            Quaternion = q;
        }
        PerfBuckets.Add(PerfBuckets.RShip, t0);
    }

    // The cloak shimmer (equipment PR): every viewer who receives this ship sees it go translucent by
    // its cloak level (capped at CloakFx.OtherMaxTransparency) with a faction-tinted rim shimmer —
    // an enemy is only streamed at all while fog lets us see it. Eased toward the row's level, and
    // pushed to the meshes only when the shown level moves (plus the periodic re-apply).
    private void UpdateCloak(double delta)
    {
        if (_fadingOut)
            return;
        float target = CloakLevel;
        _cloakShown =
            Mathf.Abs(target - _cloakShown) < 0.001f
                ? target
                : Mathf.Lerp(_cloakShown, target, 1f - Mathf.Exp(-CloakEaseRate * (float)delta));

        // Audible cloak edges for every OTHER viewer: the eased level leaving 0 (engaging) or settling
        // back on it (fully decloaked), positional at the hull — there is no latch bit to edge on.
        if (_cloakShown > 0f && !_cloakAudible)
        {
            _cloakAudible = true;
            SfxManager.Instance?.PlayAt(SfxManager.SfxId.CloakOn, GlobalPosition);
        }
        else if (_cloakShown <= 0f && _cloakAudible)
        {
            _cloakAudible = false;
            SfxManager.Instance?.PlayAt(SfxManager.SfxId.CloakOff, GlobalPosition);
        }

        _engine?.SetCloak(_cloakShown);
        if (ResolveShipModel() is not { } model)
            return;
        _cloakReapplyAcc += delta;
        bool reapply = _cloakShown > 0f && _cloakReapplyAcc >= CloakReapplySec;
        if (_cloakShown == _cloakApplied && !reapply)
            return;
        _cloakReapplyAcc = 0;
        CloakFx.Apply(model, _cloakShown, CloakFx.OtherMaxTransparency, DesignTokens.Faction(Team));
        _cloakApplied = _cloakShown;
    }

    // Cosmetic barrel-roll of the ShipModel child while mining, eased in/out on the IsMining flag.
    // Rolls about the hull's forward axis (local +Z), leaving the logical Node3D transform untouched
    // so prediction/interp/collision stay server-true. Once fully unwound (blend ≈ 0) the model's
    // roll is reset to identity so it never drifts.
    private void UpdateMiningRoll(float dt)
    {
        // Ease the roll presence toward on/off. The applied angle is phase × blend, so a dropped flag
        // fades the whole roll back to upright rather than freezing at an arbitrary angle.
        _rollBlend = Mathf.Lerp(_rollBlend, IsMining ? 1f : 0f, 1f - Mathf.Exp(-MiningRollEase * dt));
        if (_rollBlend < 0.001f && !IsMining)
        {
            if (_rollPhase != 0f)
            {
                _rollPhase = 0f;
                _rollBlend = 0f;
                if (ResolveShipModel() is { } m0)
                    m0.Rotation = m0.Rotation with { Z = 0f };
            }
            return;
        }
        // Wrap the accumulated phase to one turn WHILE mining (blend is saturated at 1 there, so the
        // 2π→0 wrap is seamless) — this bounds the unwind on the falling edge to at most one rotation
        // rather than spinning back through every turn of a long mining session.
        if (IsMining)
            _rollPhase = (_rollPhase + MiningRollRate * dt) % Mathf.Tau;

        if (ResolveShipModel() is { } m)
            m.Rotation = m.Rotation with { Z = _rollPhase * _rollBlend };
    }

    // The ship just left through a gate on screen: what to leave behind in its place, or null when it was
    // not near one (a fog loss in open space, say). Call while this node still shows its last pose there.
    public AlephSwallow? SwallowedBy()
    {
        if (!Visible || _alephs?.NearestShown(Position, AlephSwallow.EntryRange) is not { } gate)
            return null;
        if (ResolveShipModel() is not { } model || ShipModelLoader.HullOf(model) is not { } hull)
            return null;
        return AlephSwallow.Create(this, hull, _engine, hull.Transform * GlbLoader.MeshLocalAabb(hull), Velocity, gate);
    }

    // Lazily resolve (and cache) the ShipModel child WorldRenderer attaches. Cached even when null
    // so the lookup runs at most once (a pod/ship whose model failed to build never re-walks).
    private Node3D? ResolveShipModel()
    {
        if (!_lookedUpShipModel)
        {
            _shipModel = GetNodeOrNull<Node3D>("ShipModel");
            _lookedUpShipModel = true;
        }
        return _shipModel;
    }

    // The mining muzzle: the ship's first weapon hardpoint (HP_Weapon_0). The miner hull is unarmed
    // in YAML, but its GLB still carries an HP_Weapon_0 node (merged as an empty mount), so the beam
    // can emanate from the actual muzzle geometry instead of the hull origin. The node lives under the
    // (barrel-rolling) ShipModel, so its GlobalPosition already tracks the cosmetic mining roll.
    // Resolved once and cached (even when absent → fall back to the hull centre).
    private Node3D? _miningMuzzle;
    private bool _lookedUpMuzzle;

    public Vector3 MiningMuzzleWorld()
    {
        if (!_lookedUpMuzzle)
        {
            _lookedUpMuzzle = true;
            _miningMuzzle = ResolveShipModel()?.FindChild("HP_Weapon_*", recursive: true, owned: false) as Node3D;
        }
        return _miningMuzzle is { } m ? m.GlobalPosition : GlobalPosition;
    }

    // Synthesized PIG afterburner. Tracks the drone's travel direction (from the
    // smoothed velocity) and, on a periodic roll, fires a short burst when it's
    // actually swinging onto a new heading — so drones occasionally light the
    // burners coming out of a turn rather than glowing in lockstep with speed.
    private float PigBoost(float dt)
    {
        float turnRate = 0f;
        if (Velocity.LengthSquared() > 4f) // only judge heading while genuinely moving
        {
            Vector3 heading = Velocity.Normalized();
            if (_hasHeading && dt > 0f)
                turnRate = Mathf.Acos(Mathf.Clamp(_prevHeading.Dot(heading), -1f, 1f)) / dt;
            _prevHeading = heading;
            _hasHeading = true;
        }

        if (_burnTimer > 0f)
        {
            _burnTimer -= dt;
            return 1f;
        }

        _burnCooldown -= dt;
        if (_burnCooldown <= 0f)
        {
            _burnCooldown = (float)GD.RandRange(1.5, 3.5); // next decision window
            if (turnRate > PigTurnThreshold && GD.Randf() < 0.5f)
            {
                _burnTimer = (float)GD.RandRange(0.4, 0.9); // burst length
                return 1f;
            }
        }
        return 0f;
    }
}
