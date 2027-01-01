using System.Collections.Generic;
using System.Linq;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;
using StellarAllegiance.Ui;

// Local-ship prediction + rollback reconciliation (.PLAN/07).
// Attached as the scene node for the player's own ship.
//
// Rendering: prediction advances at the fixed sim dt (driven by ShipController);
// the visual INTERPOLATES between the previous and current predicted states by
// the within-tick fraction, so motion is uniform at any display rate.
//
// When a reconcile re-bases the predicted state onto authority, the visible
// discontinuity in BOTH position and rotation is absorbed into offsets that are
// eased out by a CRITICALLY-DAMPED SPRING so the rendered transform never snaps.
// A spring (2nd order) is used rather than a plain exponential decay (1st order)
// because exponential decay is position-continuous but NOT velocity-continuous:
// the moment a correction appears its decay velocity jumps to -rate*offset, which
// — on the rigidly-attached chase camera — reads as a jerk on every reconcile.
// The spring carries the offset velocity across reconciles, so the rendered
// motion is C1 (no velocity step) and corrections blend in/out smoothly.
public partial class PredictionController : Node3D
{
    // With server-tick alignment + deterministic MathDet trig, the client and
    // server integrate bit-identically, so steady flight agrees exactly. The only
    // residual is the latest-input server model: while INPUT is changing (active
    // steering) the server applies it a tick off from what the client predicted,
    // giving a BOUNDED, self-correcting transient — ~1 tick of rotation (≈0.06 rad
    // ≈ one tick of motion in position). That's imperceptible and the local player
    // sees smooth self-consistent prediction, so tolerances sit ABOVE it: fighting
    // it is what caused the steering jerk. Reconcile only on real divergence
    // (gross mispredict / injection). (.PLAN/07, /99)
    private const float PosTolerance = 0.5f; // units
    private const float RotTolerance = 0.05f; // radians
    private const int BufferLen = 2 * (int)FlightModel.TickRate; // ~2 s
    private const float SmoothFreq = 14f; // reconcile-ease spring natural frequency (rad/s)

    // A shot the prediction step just fired, in Godot space, for the renderer to
    // spawn an immediate ghost projectile.
    public struct PredictedShot
    {
        public Vector3 Pos;
        public Vector3 Vel;
        public Vector3 Dir;
        public WeaponDef Weapon; // the gun that fired it: flight life and look
    }

    private struct Entry
    {
        public uint Tick;
        public ShipInputState Input;
        public ShipState Predicted;
        public byte PredictedPods; // fuel-pod reserve AFTER this tick's auto-load (reconcile resync anchor)
        public uint PredictedLoadEnd; // pending pod-load completion tick AFTER this tick (0 = none)
    }

    // Dynamic engine glow, fed the local input's forward throttle each prediction
    // step (the player's real throttle, so the glow tracks their hand exactly).
    private EngineGlow? _engine;
    private float _throttle;
    private float _afterburner; // afterburner glow intensity (0/1); see ShipController

    // Follow-authority (autopilot) mode. While the SERVER is steering this ship (ShipFlagAutopilot,
    // synced by WorldRenderer), the client STOPS predicting its own ship: Step() is skipped by
    // ShipController and each authoritative snapshot is eased onto server truth through the same
    // RebaseTo spring the reconcile path uses, so the rigidly-attached chase camera stays smooth
    // (exactly a remote ship's interpolation, reusing this class's smoothing). No input replay runs,
    // so ReconcileCount never climbs. Enter/exit both go through RebaseTo for a C1-continuous handoff.
    private bool _autopilot;
    public bool AutopilotActive => _autopilot;

    private ShipState _state; // latest predicted state (tick N)
    private ShipState _prevState; // previous predicted state (tick N-1)
    private ShipStats _stats;
    private bool _hasStats; // false until this class's def arrives (then guard, don't bake)
    private DefRegistry _defs = null!; // runtime ship/weapon defs (M3); wired at Initialize
    private ShipClass _class; // class id for def/weapon lookups
    private uint _lastFireTick; // mirrors server Ship.LastFireTick (0 = ready): latest gun fire across mounts

    // Per-mount gun cadence (mixed loadouts): _mountLastFire[barrel] mirrors the server's
    // ShipSim.MountLastFire, gated by the SAME shared FireCadence rule, so predicted volleys
    // match the authoritative ones mount-for-mount. Sized to the class's positional slot list.
    private uint[] _mountLastFire = System.Array.Empty<uint>();

    // The local ship's EFFECTIVE per-barrel weapon ids (null = authored class loadout). Seeded
    // optimistically from the hangar's expectation at spawn (matches the server unless it
    // rejected the request) and replaced by the authoritative MsgShipLoadout echo — both pushed
    // in by WorldRenderer via SetLoadout.
    private uint[]? _loadoutIds;

    // Swap the effective loadout prediction fires from. Cadence stamps are kept (the slots
    // didn't move; what they fire changed) — the next Step simply gates against the new defs.
    public void SetLoadout(uint[]? effectiveIds) => _loadoutIds = effectiveIds;

    // The local ship's effective per-barrel weapon ids (null = authored class loadout) — the
    // HUD's read seam (weapons panel, lead reticle, aim range, missile counter) so every local
    // readout reflects what THIS ship actually mounts, via DefRegistry's loadout-aware helpers.
    public uint[]? LoadoutIds => _loadoutIds;

    // The cargo HOLD: spares, what the pilot unmounted and salvage that wasn't mounted. Kind = an
    // ItemKind, Count = 1 for a part. Server-authoritative — pushed in by WorldRenderer from the
    // MsgShipLoadout row; nothing predicted reads it, only the inventory panel. Empty (never null) so
    // a caller can foreach it unguarded.
    private (byte Kind, uint ItemId, byte Count)[]? _hold;

    public void SetHold((byte Kind, uint ItemId, byte Count)[]? hold) => _hold = hold;

    public IReadOnlyList<(byte Kind, uint ItemId, byte Count)> Hold =>
        _hold ?? System.Array.Empty<(byte Kind, uint ItemId, byte Count)>();

    // ---- Equipment + resource pools (equipment PR) ----

    // The local ship's EFFECTIVE equipment by slot (EquipmentDef.Slot*; null = the hull's
    // DefaultEquipment — the wire's omission rule). Seeded at spawn from the hangar's expectation
    // (LoadoutState.ExpectedEquipment) and replaced by the authoritative MsgShipLoadout row — or by
    // null when a table leaves the ship out (ShipRenderer's omission-race fix). The equipped
    // afterburner changes the flight stats (TryGetStats re-pulls them every Step), the cloak part the
    // resource rule, the shield part MaxShield.
    private ushort[]? _equipIds;

    public void SetEquipment(ushort[]? ids) => _equipIds = ids;

    public ushort[]? EquipmentIds => _equipIds;

    // When each part mounted in flight is armed (MountReady's layout; null = all are), off the same row.
    public uint[]? ReadyTicks
    {
        get => _mirror.ReadyTicks;
        set
        {
            if (ReferenceEquals(value, _mirror.ReadyTicks))
                return;
            var since = new uint[value?.Length ?? 0];
            for (int i = 0; i < since.Length; i++)
                since[i] =
                    MountReady.TickOf(_mirror.ReadyTicks, i) == value![i] ? MountReady.TickOf(_armingSince, i) : _clientTick;
            _armingSince = since;
            _mirror.ReadyTicks = value;
        }
    }

    private uint[] _armingSince = []; // when each was first seen arming, for the bars

    private int BarrelCount => _defs.WeaponSlots((byte)_class).Count;

    // Ticks until a part is armed; 0 = it is.
    public uint ArmingTicks(byte mount, int index)
    {
        uint at = MountReady.TickOf(ReadyTicks, MountReady.Index(BarrelCount, mount, index));
        return at > _clientTick ? at - _clientTick : 0;
    }

    // How far the arming of a part has come, 0..1.
    public float ArmingFrac(byte mount, int index)
    {
        int i = MountReady.Index(BarrelCount, mount, index);
        uint since = MountReady.TickOf(_armingSince, i),
            at = MountReady.TickOf(ReadyTicks, i);
        return at <= since ? 1f : Mathf.Clamp((_clientTick - (float)since) / (at - since), 0f, 1f);
    }

    // The equipment that works at `tick`: what the flight stats and the resource rule go by.
    private ushort[]? ArmedEquipment(uint tick) =>
        ReadyTicks is null ? _equipIds : MountReady.ArmedEquipment(_equipIds, ReadyTicks, BarrelCount, tick);

    // The barrels whose guns the pilot has switched off (null = none). Rides every input; replaced, never written to.
    public byte[]? GunsOff { get; private set; }

    public void ToggleGun(int barrel)
    {
        bool on = FireCadence.SwitchedOn(GunsOff, barrel);
        var off = (GunsOff ?? []).Where(b => b != barrel).ToList();
        if (on)
            off.Add((byte)barrel);
        GunsOff = off.Count == 0 ? null : off.ToArray();
    }

    public void AllGunsOn() => GunsOff = null;

    // The effective gun at each crew-served turret station (null = authored), from the same row: the
    // stations draw on the pilot's magazine, so they count toward the cheapest ammo gun that decides
    // when an ammo pack loads.
    private uint[]? _turretIds;

    public void SetTurretGuns(uint[]? ids) => _turretIds = ids;

    public uint[]? TurretGuns => _turretIds;

    // Team attribute vector (MaxEnergy / MaxShieldShip), handed over at Initialize.
    private TeamStateStore? _teams;

    // THE own-ship resource prediction (ResourceMirror.cs): energy, magazine, ammo-pack charges and the
    // cloak level, stepped in the server's exact Pass A order and reconciled per authoritative row.
    // Ready only once the defs AND the team's attribute vector are known (_resReady); until then no
    // fire is predicted at all.
    private readonly ResourceMirror _mirror = new();
    private bool _resReady;
    private readonly List<byte> _firedBarrels = new(); // reused per-Step fire-phase output

    // The newest authoritative pools + their tick — what the mirror seeds from once it becomes ready.
    private ShipPools _lastAuthPools;
    private uint _lastAuthTick;

    // [predict-stats] res_resync: resource replays across all local ships (static like
    // LocalContactTicks, so a respawn doesn't restart the window count).
    public static int ResourceResyncs;

    // The cloak shimmer currently applied to the own model (CloakFx), and the re-apply clock that lets
    // a node added under the model later (a turret barrel) join the effect.
    private float _cloakApplied;
    private double _cloakReapplyAcc;
    private const double CloakReapplySec = 0.5;

    // ---- Resource HUD seams: the PREDICTED pools, so every readout moves on the tick the pilot acts.
    // All 0 / false until the mirror is ready. ----
    public bool ResourcesReady => _resReady;
    public ShipResourceStats ResourceStats => _mirror.Stats;
    public float Energy => _mirror.Pools.Energy;
    public float MaxEnergy => _mirror.Stats.MaxEnergy;
    public int Ammo => _mirror.Pools.Ammo;
    public int MaxAmmo => _mirror.Stats.MaxAmmo;
    public int AmmoPacks => _mirror.Pools.AmmoPacks; // ammo-pack charges left in the hold
    public bool AmmoLoading => _mirror.LoadEndTick != 0; // a pack charge is loading into the magazine

    // Load progress 0..1 of the pack loading into the magazine (0 when none) — FuelLoadFrac's twin,
    // derived from the predicted end tick so the sweep starts on the tick the magazine runs dry.
    public float AmmoLoadFrac =>
        _mirror.LoadEndTick == 0 || _mirror.Stats.AmmoReloadTicks == 0
            ? 0f
            : Mathf.Clamp(1f - (float)(_mirror.LoadEndTick - (double)_clientTick) / _mirror.Stats.AmmoReloadTicks, 0f, 1f);

    // Cloaked fraction of the signature (0 = visible, up to the part's MaxCloaking) — predicted, so it
    // starts moving on the very tick the pilot toggles.
    public float CloakLevel => ShipResources.CloakFraction(_mirror.Pools.Cloak);

    // The cloak latch this ship is flying with (ShipController's toggle, sent as the input LEVEL).
    public bool CloakEngaged { get; set; }

    public bool BayOpen { get; private set; } // a carrier with its shield down: its walls collide, its bay doesn't
    private const float RefuelMargin = 0.05f; // of a full tank: more than the prediction's own rounding

    public EquipmentSet Equipment => _defs.EffectiveEquipment((byte)_class, IsPod, _equipIds);
    public bool HasCloak => !IsPod && Equipment.Cloak is not null;
    public bool HasAfterburner => _hasStats && _stats.AbThrust != 0f;

    // Why the trigger's last cadence-ready shot was refused (None while firing freely / released).
    public GateBlock LastGateBlock => _mirror.LastBlock;

    // Why a shot of `w` would be refused right now — the per-gun readout seam (NO ENRG / NO AMMO / LOADING).
    public GateBlock GateBlockFor(WeaponDef w) => ResourceMirror.BlockFor(_mirror.Pools, AmmoLoading, w);

    // Diagnostics ([cloak-test]): the newest authoritative pools, their tick, and what the mirror had
    // predicted for that tick (false once it fell out of the history / before the mirror ran).
    public ShipPools LastAuthPools => _lastAuthPools;
    public uint LastAuthTick => _lastAuthTick;

    public bool TryGetPredictedPools(uint tick, out ShipPools pools) => _mirror.TryGetPredicted(tick, out pools);

    private uint _clientTick; // tick last passed to Step (HUD cooldown readout keys off it)
    public uint PredictedTick { get; private set; } // the last tick Step ran, in server ticks
    private readonly List<PredictedShot> _shotsOut = new(); // reused per-Step fire output (0, 1, or twin bolts)
    private readonly List<Entry> _buffer = new();

    // Fraction [0,1) of the way from _prevState's tick to _state's tick to render at, pushed by
    // ShipController every frame from its prediction-tick accumulator (_acc / Dt) AFTER stepping.
    // That accumulator is the authoritative tick phase — deriving alpha from it (instead of a
    // self-timed "seconds since last Step" clock) keeps the rendered ship advancing continuously
    // through tick boundaries. The old clock restarted at 0 each Step and clamped at 1, so
    // whenever the slewed tick generator drifted against the frame clock the visual stalled a
    // frame at alpha=1 then double-stepped — the camera is rigid to this ship, so every stall
    // read as the whole world (bolts especially) jerking sideways while strafing.
    public float RenderAlpha { get; set; } = 1f;

    // Supplies the local sector's static collision bodies (set by WorldRenderer). After each
    // Integrate — in live prediction AND in reconcile replay — the predicted ship is resolved
    // against these with the SAME shared kernel the server uses, so it bounces/stops at the surface
    // immediately instead of sinking in until the authoritative push-out snaps it back.
    private System.Func<List<Collide.StaticBody>>? _bodies;

    public void SetCollisionProvider(System.Func<List<Collide.StaticBody>> bodies) => _bodies = bodies;

    // Supplies the other ships in the local sector (interpolated remote poses) plus this hull's own
    // collision hull, so the predicted ship also bounces off SHIPS with the local share of the
    // server's mass-weighted Pass C impulse — instead of flying through a hull until the
    // authoritative push-out snaps it back. The remote poses are the client's best estimate
    // (interp delay ≈ a few ticks behind authority), so a hard bump may still reconcile — the
    // spring absorbs that; the win is never visibly interpenetrating another ship.
    // The ship obstacles are TIME-ALIGNED to the tick being resolved: the provider takes the predicted
    // server tick and returns each remote ship dead-reckoned to where it IS at that tick (see
    // ShipRenderer.ShipObstacles), so a contact is tested against pose+velocity from the SAME instant
    // the local ship is predicting — not the rendered (interp-delayed) pose. Reconcile replay passes each
    // replayed entry's own tick, so replay is time-aligned too.
    private System.Func<uint, IReadOnlyList<Collide.MovingShip>>? _shipObstacles;
    private System.Func<(ConvexHull Hull, float Bound, ConvexHull[]? Bay)?>? _localHull;

    // [predict-stats] sep_at_hit probe (measurement only): given the local ship's predicted position
    // (Godot space) returns the surface separation to the nearest remote ship's RENDERED pose. Invoked
    // only on a live contact under InterpStats.Enabled; null in normal play.
    private System.Func<Vector3, float>? _renderedSep;

    public void SetShipCollisionProvider(
        System.Func<uint, IReadOnlyList<Collide.MovingShip>> ships,
        System.Func<(ConvexHull Hull, float Bound, ConvexHull[]? Bay)?> localHull,
        System.Func<Vector3, float>? renderedSep = null
    )
    {
        _shipObstacles = ships;
        _localHull = localHull;
        _renderedSep = renderedSep;
    }

    // [predict-stats] instrumentation: count of LIVE prediction ticks that resolved a genuine
    // ship-vs-ship contact — the ram-recipe frequency signal. Static + only incremented under
    // InterpStats.Enabled (zero behavior change); the Hud windows it into local_hits. Reconcile
    // replay ticks (live:false) are excluded so a reconcile storm can't inflate the count.
    public static int LocalContactTicks;

    private void ResolveCollisions(ref ShipState st, uint predTick, bool live = true)
    {
        // Ships first, then statics — the server's per-tick order (Pass C, then the asteroid/base pass).
        // Obstacles are time-aligned to predTick (the tick `st` was integrated for), so the contact
        // tests pose+velocity from the same instant the prediction is at.
        var ships = _shipObstacles?.Invoke(predTick);
        if (ships is { Count: > 0 })
        {
            var lh = _localHull?.Invoke();
            Vec3 prePos = st.Pos; // pre-push-out predicted position, for the sep_at_hit metric
            bool shipHit = Collide.ResolveShipsLocal(
                ref st,
                CollisionConfig.ShipRadius,
                lh?.Hull,
                lh?.Bound ?? CollisionConfig.ShipRadius,
                ships,
                CollisionConfig.CollisionRestitution,
                out _,
                lh?.Bay
            );
            if (live && shipHit && InterpStats.Enabled)
            {
                LocalContactTicks++;
                // sep_at_hit: how far the visibly-rendered obstacle sits from where the predictor just
                // resolved a (time-aligned) contact — feeds the Phase-5 forward-rendering design note.
                if (_renderedSep is not null)
                    InterpStats.OnLocalHitSep(_renderedSep(new Vector3(prePos.X, prePos.Y, prePos.Z)));
            }
        }

        if (_bodies is null)
            return;
        var bodies = _bodies();
        if (bodies.Count == 0)
            return;
        // Dock-pending latch: the tick the dock predicate passes, the SERVER consumes the ship —
        // but ShipGone is an RTT away, so we keep predicting ghost ticks that would fly on into
        // the now-solid station interior and bounce (and thud — CollisionSystem mutes the static
        // thud while DockPending). Latch a short TTL, refreshed while the predicate holds, and
        // skip statics entirely under it; if the server didn't dock after all, the TTL expires and
        // normal collision resumes (the reconcile spring corrects any drift long before that).
        if (
            Collide.InOwnDockWindow(
                st.Pos,
                st.Vel,
                bodies,
                Team,
                _launchClassMask,
                CollisionConfig.DockFaceDepth,
                CollisionConfig.ShipRadius,
                _captures
            )
        )
            _dockPendingTicks = DockPendingTtlTicks;
        if (_dockPendingTicks > 0)
        {
            _dockPendingTicks--;
            return;
        }
        Collide.ResolveStatics(
            ref st,
            CollisionConfig.ShipRadius,
            bodies,
            Team,
            _launchClassMask,
            CollisionConfig.CollisionRestitution,
            CollisionConfig.DockFaceDepth,
            out _,
            _captures
        );
    }

    // Dock-pending latch state (see ResolveCollisions). TTL ~0.5 s: ShipGone lands well within it.
    private const int DockPendingTtlTicks = (int)FlightModel.TickRate / 2;
    private int _dockPendingTicks;

    // True while the local ship has hit its own base's dock window and the despawn is in flight —
    // the ghost-tick grace during which static collision (and its thud) is suppressed.
    public bool DockPending => _dockPendingTicks > 0;

    // The local hull's ShipClassDef.LaunchClassMask (0 = unrestricted; pods always 0), set at
    // Initialize. Feeds ResolveStatics so a restricted hull predicts the same solid-wall bounce
    // at disallowed friendly bases / side doors the server resolves (no rubber-banding).
    private ushort _launchClassMask;
    private bool _captures; // our hull flies into an enemy station whose shield is down (HullRoles.Capture)

    // Spring-eased corrections so a reconcile re-base never snaps the rendered
    // transform. Each is a visual offset (render = predicted + offset) driven to
    // zero by a critically-damped spring; the matching *velocity* is carried
    // across reconciles so the rendered motion stays C1 (no jerk). The rotation
    // offset is integrated in rotation-vector (axis*angle) space and rebuilt as a
    // unit quaternion each frame, so it never drifts off unit length.
    private Vector3 _posErr = Vector3.Zero; // position offset (units)
    private Vector3 _posErrVel = Vector3.Zero; // d/dt of _posErr
    private Quaternion _rotErr = Quaternion.Identity; // rotation offset
    private Vector3 _rotErrVel = Vector3.Zero; // d/dt of the rot offset, rotation-vector space

    // What we actually rendered last frame (interpolation + corrections).
    private Vector3 _renderedPos;
    private Quaternion _renderedRot = Quaternion.Identity;

    // Reconciliation instrumentation (T5).
    public int ReconcileCount { get; private set; }
    public float LastReconcileError { get; private set; } // posErr at the most recent correction

    // [predict-stats]: peak reconcile position-error since the Hud last sampled it. Only written under
    // InterpStats.Enabled (zero behavior change); the Hud reads and zeroes it each 2s report, so it
    // reports the window max rather than just the last correction (which the 2s poll would alias).
    public static float WindowMaxReconcileErr;

    public ulong ShipId { get; private set; }
    public byte Team { get; private set; }

    // The local ship's ROLE (Ship.Kind) — only ever Combat or Pod for a player. Single source of
    // truth for the pod check below.
    public ShipKind Kind { get; private set; }

    // Escape pod (Kind.Pod): slow, unarmed lifeboat. Drives pod-aware flight stats and lets
    // ShipController suppress firing (a pod can't shoot).
    public bool IsPod => Kind == ShipKind.Pod;

    // Hull class (for the HUD's missile-mount / ammo lookup). Set from the authoritative row.
    public ShipClass Class => _class;
    public float Speed => _state.Vel.Length();
    public float Mass => _state.Mass;
    public float MaxSpeed => _hasStats ? _stats.MaxSpeed : 0f;

    // Predicted velocity (u/s, Godot space). Read by TargetMarkers so the lead
    // indicator solves the intercept in the shooter's frame (the muzzle inherits
    // ship velocity, per Step's mv = fwd*ProjectileSpeed + Vel).
    public Vector3 Velocity => ShipMath.ToGodot(_state.Vel);

    // Authoritative hull (T8). MaxHealth is the class's hull × the team's MaxArmorShip attribute.
    public float Health { get; private set; }
    public float MaxHealth => _teams is not null ? _defs.MaxHull(Team, (byte)_class, IsPod, _teams) : 0f;

    // Regenerating energy shield, synced from the authoritative snapshot each tick. MaxShield is the
    // EQUIPPED shield part's strength × the team's MaxShieldShip attribute (equipment PR; a pod flies
    // the Pod def, which has no slots) — 0 until the defs arrive OR when the ship carries no shield
    // part, so the HUD only draws the arc when there's one.
    public float Shield { get; private set; }
    public float MaxShield => _teams is not null ? _defs.MaxShield(Team, (byte)_class, IsPod, _equipIds, _teams) : 0f;

    // Afterburner power ramp, 0..1 (synced each snapshot into _state.AbPower; rises while
    // boosting, decays otherwise — it's a ramp, not a depleting reserve). Read by the HUD
    // SystemRing to draw the BOOST gauge.
    public float AbPower => _state.AbPower;

    // Fuel reserve (T14). MaxFuel is 0 until this class's def arrives — NEVER a baked
    // fallback (see _hasStats) — and also 0 for hulls where fuel is unmodeled, so the HUD
    // gauge only appears once there's a real tank to draw.
    public float Fuel => _state.Fuel;
    public float MaxFuel => _hasStats ? _stats.MaxFuel : 0f;

    // Predicted fuel-pod reserve, mirroring the server's Pass A auto-load (a pod is consumed
    // the tick the tank sits empty while boost is held) so the HUD count drops the instant it
    // happens instead of a round-trip later. Seeded/resynced from the snapshot fuelPodAmmo byte.
    private byte _predFuelPods;
    private float _fuelPodYield; // streamed CargoItemDef.FuelPerCharge (re-pulled each Step)
    private uint _fuelPodReloadTicks; // streamed CargoItemDef.ReloadTicks (re-pulled each Step)
    public int FuelPods => _predFuelPods;

    // Predicted completion tick of the pod load in progress (0 = none). The pod is already spent and
    // the tank stays EMPTY until this tick — the mirror of ShipSim.FuelLoadEndTick. Client-only
    // state (nothing streams it), so it is replayed through the input buffer like _predFuelPods and
    // is deliberately PRESERVED across the good-prediction resync: clearing it there would restart
    // the load every snapshot and eat the whole reserve.
    private uint _predFuelLoadEnd;

    // Load progress 0..1 for the HUD's POD readout; 0 when nothing is loading. Derived from the
    // predicted stamps (no round-trip), so the sweep starts on the same tick the tank dies.
    public float FuelLoadFrac =>
        _predFuelLoadEnd == 0 || _fuelPodReloadTicks == 0
            ? 0f
            : Mathf.Clamp(1f - (float)(_predFuelLoadEnd - (double)_clientTick) / _fuelPodReloadTicks, 0f, 1f);
    public bool FuelLoading => _predFuelLoadEnd != 0;

    // The server's Pass A fuel-pod rule, applied to a state about to Integrate under `input` at
    // `tick`. Kept as the single client mirror so live Step and reconcile replay can't drift apart.
    // Two-phase, exactly like Simulation.Step: the empty tank COMMITS a pod to the loader, and the
    // tank refills only when the load completes (a 0-tick load completes in the same tick, the
    // pre-reload behavior). The yield>0 guard also keeps a defs gap from burning pods into a
    // 0-fuel refill.
    private void ConsumeFuelPod(ref ShipState st, in ShipInputState input, ref byte pods, ref uint loadEnd, uint tick)
    {
        if (IsPod || _stats.MaxFuel <= 0f || _stats.AbThrust == 0f)
            return;
        if (loadEnd == 0 && pods > 0 && input.Boost && st.Fuel <= 0f && _fuelPodYield > 0f)
        {
            pods--;
            loadEnd = tick + _fuelPodReloadTicks;
        }
        if (loadEnd != 0 && tick >= loadEnd)
        {
            st.Fuel = System.MathF.Min(_stats.MaxFuel, st.Fuel + _fuelPodYield);
            loadEnd = 0;
        }
    }

    // The pilot asked for a fuel pod early (LoadoutActionMessage.ActionLoadPack): show it loading. The server's fuel and
    // pod count correct this if it starts a tick off.
    public void PredictFuelLoad()
    {
        if (_predFuelLoadEnd != 0 || _stats.MaxFuel <= 0f || _state.Fuel >= _stats.MaxFuel)
            return;
        if (_predFuelPods > 0)
            _predFuelPods--;
        _predFuelLoadEnd = _clientTick + _fuelPodReloadTicks;
    }

    // Gun fire cadence, surfaced for the HUD weapons readout. LastFireTick mirrors the server's
    // Ship.LastFireTick (0 = never fired / ready; latest fire across mounts); ClientTick is the
    // tick the predictor last stepped. A weapon is READY once ClientTick - LastFireTickFor(id)
    // >= its FireIntervalTicks — the SAME per-mount gate Step() uses to spawn a predicted bolt
    // (kept in the predictor so the readout reads the identical tick space the sim fires on).
    public uint LastFireTick => _lastFireTick;
    public uint ClientTick => _clientTick;

    // Latest predicted fire tick across the mounts carrying this weapon (mixed loadouts: two
    // different guns cool down independently, so the HUD reads each weapon's own gate).
    public uint LastFireTickFor(uint weaponId)
    {
        var slots = _defs.SlotsForShip((byte)_class, _loadoutIds);
        uint last = 0;
        for (int i = 0; i < slots.Count && i < _mountLastFire.Length; i++)
            if (slots[i].weapon?.WeaponId == weaponId && _mountLastFire[i] > last)
                last = _mountLastFire[i];
        return last;
    }

    // Adopt an authoritative fire stamp (follow-authority / hard snap — paths where Step isn't
    // predicting fire): derive WHICH mounts fired at row.LastFireTick with the same shared
    // FireCadence rule the server gated them by, and stamp those. The exact derivation remote
    // renderers use (WorldRenderer.SpawnBoltFor), so all three mirrors stay in lockstep.
    private void ReconcileFire(Ship row)
    {
        if (row.LastFireTick == 0)
        {
            System.Array.Clear(_mountLastFire, 0, _mountLastFire.Length);
            _lastFireTick = 0;
            return;
        }
        if (row.LastFireTick == _lastFireTick)
            return; // stamp already known/predicted
        var slots = _defs.SlotsForShip((byte)_class, _loadoutIds);
        if (_mountLastFire.Length < slots.Count)
            System.Array.Resize(ref _mountLastFire, slots.Count);
        for (int i = 0; i < slots.Count; i++)
            if (
                slots[i].weapon is { } w
                && w.Kind.IsGun()
                && FireCadence.GunLive(ReadyTicks, GunsOff, i, row.LastFireTick)
                && FireCadence.MountFires(row.LastFireTick, _mountLastFire[i], w.FireIntervalTicks)
            )
                _mountLastFire[i] = row.LastFireTick;
        _lastFireTick = row.LastFireTick;
    }

    // Hand over the engine glow built by WorldRenderer; driven from _Process.
    public void AttachEngine(EngineGlow engine) => _engine = engine;

    // The own hull's whole external appearance: the "ShipModel" container Build() attaches, which
    // AttachEngineGlow parents the team trail / nav beacons / engine glow under too. Toggled off in
    // first person so the camera, parked at the cockpit, doesn't stare through the inside of the
    // hull — or at the nose nav light, which sits directly ahead of and below the cockpit eye on
    // every hull.
    private Node3D? _shipModel;

    // Hide the own hull when the local camera is actually inside the cockpit — one Visible flip on
    // the container covers every cosmetic (§ ShipModelLoader.AttachEngineGlow). Idempotent per
    // frame, so a respawn's brand-new nodes are handled automatically. FirstPersonActive only
    // flips once the view transition completes, so the hull stays drawn while the camera dollies
    // in/out and hides only at the very end (§ CameraRig). The F3 sector overview un-hides it (you
    // watch your own ship from outside there).
    private bool ApplyViewMode()
    {
        bool fp = CameraRig.FirstPersonActive && !SectorOverview.Active;
        if (_shipModel is not null)
            _shipModel.Visible = !fp;
        return fp;
    }

    // When true, the local player's own nameplate is shown in normal chase flight too (like remote
    // ships). When false it reverts to the original behavior — visible ONLY in the F3 sector overview,
    // so your own name doesn't float in front of you while flying. A simple static toggle for now;
    // wire it to a settings/UserPrefs entry later if it needs to be user-facing.
    public static bool ShowOwnNameplate = true;

    // The local player's own nameplate. Created lazily once a name resolves; _Process toggles its
    // visibility from ShowOwnNameplate / SectorOverview.Active.
    private Label3D? _nameplate;
    private string _pilotName = "";

    // Visibility is driven each frame in _Process (ShowOwnNameplate / SectorOverview.Active /
    // first-person), so a (re)assigned name always sets Visible = false here and lets that block
    // take over on the next frame.
    public void SetPilotName(string name) => Nameplate.SetText(ref _nameplate, ref _pilotName, name, Team, this);

    // Engine-glow intensity for the afterburner. The boost's FLIGHT effect now rides
    // in the networked ShipInput (FlightModel reads input.Boost), so this only drives
    // the visual exhaust; ShipController sets it from the same Shift key each frame.
    // Gated on the hull actually HAVING an afterburner (AbThrust > 0) so a boost-less
    // class (Bomber/Pod) shows no plume even while Shift is held, and neither does a Retro
    // Booster, which pushes the other way. Also
    // dies on an empty tank (MaxFuel > 0 && Fuel <= 0) exactly like FlightModel.Integrate's
    // `afterburning` gate, so the exhaust plume cuts out the instant the server's does. A pod being
    // loaded is NOT a reason to keep it lit: the tank stays empty for the whole load, so the plume
    // dies with it and relights when the charge lands (the visual tell that a reload is happening).
    // An instant (0-tick) load still shows no flicker — the tank refills in the same tick.
    public void SetAfterburner(float boost) =>
        _afterburner =
            _hasStats && _stats.AbThrust > 0f && (_stats.MaxFuel <= 0f || _state.Fuel > 0f)
                ? Mathf.Clamp(boost, 0f, 1f)
                : 0f;

    public void Initialize(Ship row, DefRegistry defs, TeamStateStore teams)
    {
        ShipId = row.ShipId;
        Team = row.Team;
        Kind = row.Kind;
        Health = row.Health;
        Shield = row.Shield;
        BayOpen = row.BayOpen;
        _class = row.Class;
        _defs = defs;
        _teams = teams;
        _lastFireTick = 0;
        _loadoutIds = null; // WorldRenderer pushes the expected/echoed loadout right after Initialize
        _equipIds = null; // … and the equipment + turret guns alongside it
        _turretIds = null;
        ReadyTicks = null;
        GunsOff = null;
        _mountLastFire = new uint[defs.WeaponSlots((byte)row.Class).Count];
        // Resources start unknown: the first Step with the mirror ready seeds it from this row's pools
        // (the launch pools: full energy + magazine, the hold's pack charges, the cloak off).
        _mirror.Reset();
        _resReady = false;
        _lastAuthPools = row.Pools;
        _lastAuthTick = row.LastInputTick;
        CloakEngaged = false;
        _cloakApplied = 0f;
        // Stats come purely from the runtime defs (M3): a pod flies the slow, boost-less Pod
        // profile, combat ships their hull + EQUIPPED afterburner (the default part until the
        // loadout row is pushed — Step re-pulls every tick). DefRegistry rebuilds the SAME shared
        // ShipStats the server derives, so prediction stays bit-identical to authority. No baked-in
        // fallback: until the def lands _hasStats is false and Step holds authority instead of
        // flying stale numbers (defs arrive in the initial snapshot, before spawn, so this is
        // effectively always ready here).
        _hasStats = defs.TryGetStats(row.Team, (byte)row.Class, row.IsPod, null, teams, out _stats);
        _launchClassMask = defs.LaunchClassMask(row.IsPod ? DefRegistry.PodClassId : (byte)row.Class);
        _captures = !row.IsPod && defs.HullCaptures((byte)row.Class);
        _predFuelPods = row.FuelPodAmmo;
        _predFuelLoadEnd = 0; // a fresh ship launches with a loaded tank, nothing in the loader
        _state = ShipMath.StateFromRow(row);
        _prevState = _state;
        _buffer.Clear();
        _posErr = Vector3.Zero;
        _posErrVel = Vector3.Zero;
        _rotErr = Quaternion.Identity;
        _rotErrVel = Vector3.Zero;
        _renderedPos = ShipMath.ToGodot(_state.Pos);
        _renderedRot = ShipMath.ToGodot(_state.Rot).Normalized();
        // Cache the hull visuals for the first-person hide seam (built before Initialize runs) and
        // apply the current view mode once, so a ship spawning straight into first person shows no
        // one-frame hull flash.
        _shipModel = GetNodeOrNull<Node3D>("ShipModel");
        ApplyViewMode();
        ApplyVisual(1f);
    }

    // One fixed-dt prediction step for the given input + client tick. Returns the shots the
    // fire gate produced this tick — empty when it didn't fire, one per weapon hardpoint when it
    // did (the Fighter's twin cannons fire two) — so the renderer can spawn them immediately. The
    // gate mirrors the server's exactly (same tick space, FireInterval, per-muzzle math), so the
    // local bolts match the shots the server resolves — there's no authoritative Projectile row to
    // wait for. The returned list is reused between calls; consume it before the next Step.
    public IReadOnlyList<PredictedShot> Step(ShipInputState input, uint clientTick)
    {
        PredictedTick = clientTick;
        _shotsOut.Clear();
        _clientTick = clientTick;
        _prevState = _state;
        // Re-pull stats from the registry each tick (a cheap cached lookup) so finished research, a
        // runtime retune of this class's ShipClassDef or a swapped afterburner part flows into
        // prediction with no respawn, and stays in step with the server, which reads the same
        // defs. If a def hasn't loaded yet, don't predict on missing data: hold the last
        // authoritative state until it arrives (no baked-tuning fallback).
        RefreshStats(clientTick);
        if (!_hasStats)
            return _shotsOut;
        // Fuel-pod yield rides the streamed cargo defs — re-pulled like _stats so a live YAML
        // retune flows in (no baked fallback: 0 until the defs arrive disables the mirror).
        var fuelItem = _defs.FuelCargoItem();
        _fuelPodYield = fuelItem?.FuelPerCharge ?? 0f;
        _fuelPodReloadTicks = fuelItem?.ReloadTicks ?? 0u;
        _throttle = Mathf.Clamp(input.Thrust, 0f, 1f); // forward thrust drives the engine glow
        int slotCount = _defs.WeaponSlots((byte)_class).Count;
        if (_mountLastFire.Length < slotCount)
            System.Array.Resize(ref _mountLastFire, slotCount);

        // RESOURCES follow THE shared tick order — the server's Pass A, step for step
        // (shared/ShipResources.cs): (a) the ammo step and (b) the pre-fire snapshot here, (c) fuel pod
        // + Integrate below (they read no pool), then (d) the fire phase and (e) the energy step. The
        // rule's inputs are re-resolved every tick (a research change applies live); until the defs
        // AND the team's attribute vector are known nothing is stepped — and no fire is predicted.
        _resReady = RefreshResourceStats();
        if (_resReady)
        {
            if (!_mirror.Seeded)
                _mirror.Seed(_lastAuthPools, _lastAuthTick);
            _mirror.BeginTick(clientTick, input.Firing, input.Cloak, _mountLastFire, input.GunsOff);
        }

        // Mirror of the server's pre-Integrate auto-load (commit a pod on empty, fill when loaded).
        ConsumeFuelPod(ref _state, input, ref _predFuelPods, ref _predFuelLoadEnd, clientTick);
        _state = FlightModel.Integrate(_state, input, _stats);
        ResolveCollisions(ref _state, clientTick);
        _buffer.Add(
            new Entry
            {
                Tick = clientTick,
                Input = input,
                Predicted = _state,
                PredictedPods = _predFuelPods,
                PredictedLoadEnd = _predFuelLoadEnd,
            }
        );
        if (_buffer.Count > BufferLen)
            _buffer.RemoveRange(0, _buffer.Count - BufferLen);

        // (d) FIRE PHASE. Slots + weapons come from data (M3): every Weapon hardpoint on this class —
        // POSITIONAL, empties included, with this ship's effective loadout overlaid — the SAME
        // resolution the server's TryFire reads (ClassMuzzles + MountWeaponIds), so the local bolts
        // match the shots the server resolves. No def / no weapon hardpoint (e.g. a pod) ⇒ the server
        // won't fire either, so we predict nothing. Each gun mount is gated by THE shared rule
        // (ResourceMirror.SelectBarrels): its OWN cadence (FireCadence, mixed loadouts) AND the
        // resource gate (TrySpendShot, in barrel order; a blocked mount doesn't stamp) — the exact
        // mirror of Simulation.TryFire.
        var slots = input.Firing && _resReady ? _defs.SlotsForShip((byte)_class, _loadoutIds) : EmptySlots;
        _firedBarrels.Clear();
        if (_resReady)
            _mirror.FireStep(slots, _mountLastFire, clientTick, _firedBarrels);
        // Anchor each muzzle to the RENDERED transform (_renderedPos/_renderedRot), not the
        // raw post-integration _state. _state.Pos is up to one tick of motion AHEAD of what's
        // on screen (the visual interpolates toward it over the next tick, plus any reconcile
        // _posErr offset), so spawning from it made the ghost's exit point drift off the hull
        // by an amount proportional to the ship's speed. The rendered transform is exactly
        // where the ship appears right now, so each muzzle stays pinned to its hardpoint
        // regardless of thrust/velocity. The local hardpoint offset/forward are rotated by the
        // rendered attitude (the twin Fighter cannons sit at ±X, the single Scout/Bomber gun on
        // the nose, reproducing the old `pos + fwd*NoseOffset`). The barrel index is the slot's
        // position (empties and racks consumed their index), so the spread seed stays aligned with
        // the server's TryFire loop (same in BoltRenderer.SpawnBoltFor for remote ships).
        foreach (byte barrel in _firedBarrels)
        {
            var (hp, weapon) = slots[barrel];
            if (weapon is null)
                continue; // (the gate only ever fires a bolt gun — this just narrows the nullable)
            weapon = _defs.TeamGun(Team, weapon, _teams!);
            _lastFireTick = clientTick;
            Vector3 fwdG = _renderedRot * new Vector3(hp.DirX, hp.DirY, hp.DirZ);
            Vector3 offG = _renderedRot * new Vector3(hp.OffX, hp.OffY, hp.OffZ);
            Vec3 fwd = new Vec3(fwdG.X, fwdG.Y, fwdG.Z);
            Vec3 shotDir = FlightModel.SpreadDirection(fwd, weapon.SpreadRad, ShipId, clientTick, barrel);
            Vec3 mp = new Vec3(_renderedPos.X + offG.X, _renderedPos.Y + offG.Y, _renderedPos.Z + offG.Z);
            Vec3 mv = weapon.ShotVelocity(shotDir, _state.Vel);
            _shotsOut.Add(
                new PredictedShot
                {
                    Pos = ShipMath.ToGodot(mp),
                    Vel = ShipMath.ToGodot(mv),
                    Dir = ShipMath.ToGodot(shotDir), // fired direction, for tracer orientation (not skewed by strafe)
                    Weapon = weapon,
                }
            );
        }

        // (e) ENERGY STEP last: recharge, then the cloak on the input's latched LEVEL. The pools
        // leaving this tick are the pools entering the next.
        if (_resReady)
            _mirror.EndTick();
        return _shotsOut;
    }

    private static readonly List<(HardpointDef hp, WeaponDef? weapon)> EmptySlots = new();

    private void RefreshStats(uint tick)
    {
        if (_teams is null || !_defs.TryGetStats(Team, (byte)_class, IsPod, ArmedEquipment(tick), _teams, out var st))
            return;
        _stats = st;
        _hasStats = true;
    }

    // Re-resolve this ship's resource-rule inputs (DefRegistry.TryResourceStats — the same shared
    // resolver the server's ResourceStatsFor feeds): false until the defs and the team's attribute
    // vector are both known.
    private bool RefreshResourceStats()
    {
        if (
            _teams is null
            || !_defs.TryResourceStats(
                Team,
                (byte)_class,
                IsPod,
                _loadoutIds,
                _turretIds,
                ArmedEquipment(_clientTick),
                _teams,
                out var rs
            )
        )
            return false;
        _mirror.Stats = rs;
        return true;
    }

    // Reconcile the resource prediction against one authoritative row: the ring entry for its
    // LastInputTick vs its Pools (exact) and whether a pilot mount fired that tick. Resources are
    // independent of flight, so this runs on every non-autopilot path whatever the flight reconcile
    // decided; a replay re-derives the cadence stamps too, so the HUD's LastFireTick follows.
    private void ResyncResources(Ship row)
    {
        if (!_resReady || !_mirror.Seeded)
            return; // not stepping yet — Step seeds from the newest row the moment the mirror is ready
        RefreshResourceStats();
        var slots = IsPod ? EmptySlots : _defs.SlotsForShip((byte)_class, _loadoutIds);
        if (_mountLastFire.Length < slots.Count)
            System.Array.Resize(ref _mountLastFire, slots.Count);
        bool fired = row.LastFireTick != 0 && row.LastFireTick == row.LastInputTick;
        if (!_mirror.Resync(row.LastInputTick, row.Pools, fired, slots, _mountLastFire))
            return;
        ResourceResyncs++;
        uint last = 0;
        foreach (uint t in _mountLastFire)
            if (t > last)
                last = t;
        _lastFireTick = last;
    }

    // T5 test hook: artificially diverge the predicted path from authority by
    // offsetting the current state AND every unacknowledged buffered prediction.
    // The next authoritative update then exceeds tolerance and exercises the full
    // snap + re-simulate recovery path — standing in for "nudge the server state".
    public void InjectDivergence(Vector3 offset)
    {
        Vec3 o = new Vec3(offset.X, offset.Y, offset.Z);
        _state.Pos += o;
        _prevState.Pos += o;
        for (int i = 0; i < _buffer.Count; i++)
        {
            var e = _buffer[i];
            e.Predicted.Pos += o;
            _buffer[i] = e;
        }
        Log.Print($"[Predict] injected divergence {offset.Length():0.0}u; expect a reconcile + recovery");
    }

    // Authoritative Ship row arrived: compare against what we predicted for its
    // LastInputTick and reconcile only if we genuinely diverged. `warped` forces a
    // hard relocation (aleph warp) — the position discontinuity is intentional, so we
    // snap instantly instead of easing it in like an ordinary reconcile.
    public void OnAuthoritative(Ship row, bool warped = false)
    {
        _lastAuthPools = row.Pools;
        _lastAuthTick = row.LastInputTick;
        if (warped)
        {
            HardSnapTo(row);
            return;
        }

        Health = row.Health;
        Shield = row.Shield;
        BayOpen = row.BayOpen;
        var authState = ShipMath.StateFromRow(row);

        // Follow-authority: while the server steers us, don't reconcile-replay our (neutral) input
        // against the server's autopilot steering — that would rubber-band every tick. Instead ease
        // the rendered ship straight onto authority via the RebaseTo spring, like a remote ship.
        // ReconcileCount is deliberately left untouched (no divergence math runs here).
        if (_autopilot)
        {
            ReconcileFire(row);
            _predFuelPods = row.FuelPodAmmo; // no prediction running — adopt authority
            // Nor for resources: the pools follow each row (the pilot may still fire / cloak).
            _resReady = RefreshResourceStats();
            if (_resReady)
                _mirror.Seed(row.Pools, row.LastInputTick);
            // Keep the exhaust alive: local input.Thrust isn't driving _throttle while Step is
            // skipped, so feed the glow from the authoritative forward speed / afterburner ramp.
            _throttle =
                _hasStats && _stats.MaxSpeed > 0f
                    ? Mathf.Clamp((float)(authState.Vel.Length() / _stats.MaxSpeed), 0f, 1f)
                    : 0f;
            _afterburner = _hasStats && _stats.AbThrust > 0f ? Mathf.Clamp(authState.AbPower, 0f, 1f) : 0f;
            RebaseTo(authState);
            return;
        }

        // Resources ride their own history (ResourceMirror), independent of the flight buffer below:
        // resync them against the acked tick whatever the flight reconcile decides.
        ResyncResources(row);

        uint n = row.LastInputTick;
        var auth = authState;

        int idx = _buffer.FindIndex(e => e.Tick == n);
        if (idx < 0)
        {
            // No prediction for tick N (just spawned, or N older than the buffer):
            // adopt authority, easing the visible discontinuity.
            _predFuelPods = row.FuelPodAmmo;
            RebaseTo(auth);
            _buffer.RemoveAll(e => e.Tick <= n);
            return;
        }

        float posErr = ShipMath.Distance(auth.Pos, _buffer[idx].Predicted.Pos);
        float rotErr = ShipMath.AngleBetween(auth.Rot, _buffer[idx].Predicted.Rot);

        // The server saw this ship get lighter (a missile or a mine gone) at tick N: the ticks predicted
        // since flew the old mass, so replay them even though the pose at N agrees. Not a misprediction.
        bool massChanged = row.Mass != _buffer[idx].Predicted.Mass;
        // It landed on a carrier at or before tick N: the tank is fuller than any prediction makes it.
        bool refuelled = _hasStats && row.Fuel - _buffer[idx].Predicted.Fuel > RefuelMargin * _stats.MaxFuel;
        bool poseGood = posErr <= PosTolerance && rotErr <= RotTolerance;
        if (poseGood && !massChanged && !refuelled)
        {
            // Prediction good — retire acknowledged history, and resync the pod reserve against the
            // acked tick so a server-side disagreement can't persist: the delta between the count
            // predicted AT tick N and the authoritative one shifts the current count AND every
            // buffered prediction after N (a no-op when prediction matched). Shifting the buffer too
            // is what keeps the correction from re-applying at the next ack: that entry still held
            // the uncorrected count, so the old "burned since N" re-derivation counted it twice.
            int delta = row.FuelPodAmmo - _buffer[idx].PredictedPods;
            if (delta != 0)
            {
                _predFuelPods = ShiftPods(_predFuelPods, delta);
                for (int i = idx + 1; i < _buffer.Count; i++)
                {
                    var e = _buffer[i];
                    e.PredictedPods = ShiftPods(e.PredictedPods, delta);
                    _buffer[i] = e;
                }
            }
            _buffer.RemoveRange(0, idx + 1);
            return;
        }

        // Diverged: re-base onto authority at N, then replay buffered inputs after N — pod
        // consumption re-derives from the authoritative count + fuel exactly like the live path.
        if (!poseGood)
        {
            ReconcileCount++;
            LastReconcileError = posErr;
        }
        if (InterpStats.Enabled && !poseGood && posErr > WindowMaxReconcileErr)
            WindowMaxReconcileErr = posErr; // window peak for [predict-stats] (zeroed by the Hud each report)

        var replay = _buffer.GetRange(idx + 1, _buffer.Count - (idx + 1));
        // The pending pod load is client-only state (nothing streams it): resume it from what was
        // predicted AT tick N — read BEFORE the buffer is dropped — and let the replay carry it
        // forward tick by tick, exactly like the pod count.
        uint loadEnd = _buffer[idx].PredictedLoadEnd;
        _buffer.Clear();
        var s = auth;
        byte pods = row.FuelPodAmmo;
        for (int i = 0; i < replay.Count; i++)
        {
            if (ReadyTicks is not null)
                RefreshStats(replay[i].Tick); // an afterburner may have armed in between
            ConsumeFuelPod(ref s, replay[i].Input, ref pods, ref loadEnd, replay[i].Tick);
            s = FlightModel.Integrate(s, replay[i].Input, _stats);
            // Replay: time-align obstacles to each replayed entry's own tick (this fixes the
            // present-time-pose replay flaw too); excluded from the local_hits contact count.
            ResolveCollisions(ref s, replay[i].Tick, live: false);
            var e = replay[i];
            e.Predicted = s;
            e.PredictedPods = pods;
            e.PredictedLoadEnd = loadEnd;
            replay[i] = e;
            _buffer.Add(e);
        }
        _predFuelPods = pods;
        _predFuelLoadEnd = loadEnd;
        RebaseTo(s);
    }

    private static byte ShiftPods(byte pods, int delta) => (byte)System.Math.Clamp(pods + delta, 0, byte.MaxValue);

    // The server's autopilot bit as last seen. Follow-authority also runs during a ripcord countdown, so
    // AutopilotActive alone can't tell the HUD which of the two is flying.
    public bool ServerAutopilot;

    // Enter/leave follow-authority (autopilot or ripcord countdown) mode. Idempotent. On BOTH transitions the stale input
    // buffer is dropped and the render is re-anchored via RebaseTo so the handoff is C1-continuous
    // (no snap): entering, we stop predicting and coast on interpolated snapshots; exiting, prediction
    // resumes from the latest authoritative state (ShipController re-anchors _predTick on the same
    // edge). The server flag drives ENTER; local manual input drives an immediate EXIT.
    public void SetAutopilot(bool on)
    {
        if (on == _autopilot)
            return;
        _autopilot = on;
        _buffer.Clear();
        RebaseTo(_state); // keep the rendered transform continuous across the mode switch
    }

    // Warp: teleport the predicted state to authority with NO visual easing. Clears the
    // input buffer and zeroes the reconcile springs so the ship (and the chase camera
    // rigidly attached to it) appears instantly at the destination instead of streaking
    // across the warp gap. Mirrors Initialize, minus the identity/stats setup.
    private void HardSnapTo(Ship row)
    {
        Health = row.Health;
        Shield = row.Shield;
        BayOpen = row.BayOpen;
        _state = ShipMath.StateFromRow(row);
        _prevState = _state;
        _predFuelPods = row.FuelPodAmmo;
        // A warp moves the ship, not its pools: the resource history stays valid across it, so the
        // ordinary resync runs (and re-derives the cadence stamps if it replays). ReconcileFire's
        // cadence-shadow derivation remains the fallback while the mirror isn't running.
        if (_resReady && _mirror.Seeded)
            ResyncResources(row);
        else
            ReconcileFire(row);
        _buffer.Clear();
        _posErr = Vector3.Zero;
        _posErrVel = Vector3.Zero;
        _rotErr = Quaternion.Identity;
        _rotErrVel = Vector3.Zero;
        _renderedPos = ShipMath.ToGodot(_state.Pos);
        _renderedRot = ShipMath.ToGodot(_state.Rot).Normalized();
        ApplyVisual(1f);
    }

    // Move the predicted state to newState while keeping the RENDERED transform
    // continuous: re-anchor the visual offsets so what we draw THIS frame is
    // unchanged (C0). The offset *velocities* are deliberately left untouched —
    // in steady state they are ~0, so the spring eases the new correction in from
    // rest instead of with an instantaneous velocity step, which is what keeps
    // the motion C1 and removes the per-reconcile jerk.
    private void RebaseTo(ShipState newState)
    {
        Vector3 newPos = ShipMath.ToGodot(newState.Pos);
        Quaternion newRot = ShipMath.ToGodot(newState.Rot).Normalized();

        _posErr = _renderedPos - newPos;
        _rotErr = (_renderedRot * newRot.Inverse()).Normalized();

        _state = newState;
        _prevState = newState;
    }

    public override void _Process(double delta)
    {
        // Drive both corrections toward zero with a critically-damped spring. Clamp
        // dt so a frame hitch can't destabilise the explicit integrator. The rotation
        // offset is sprung in rotation-vector space and rebuilt as a unit quaternion.
        float dt = Mathf.Min((float)delta, 0.05f);
        SpringToZero(ref _posErr, ref _posErrVel, SmoothFreq, dt);

        Vector3 rotVec = QuatToRotVec(_rotErr);
        SpringToZero(ref rotVec, ref _rotErrVel, SmoothFreq, dt);
        _rotErr = RotVecToQuat(rotVec);

        ApplyVisual(Mathf.Min(RenderAlpha, 1f));
        _engine?.SetThrottle(_throttle, _afterburner);
        if (_afterburner > 0f)
            _engine?.SetBooster(Equipment.Afterburner);
        UpdateCloakFx(delta);

        // Hide the own hull / trail / glow while inside the cockpit (idempotent each frame).
        bool fp = ApplyViewMode();
        _engine?.SetInside(fp);

        // Show the local nameplate when enabled (normal flight) or while the F3 overview is open,
        // keeping its on-screen size constant across the flight / F3 camera FOVs. In first person the
        // own nameplate would float in front of the eye, so suppress it there (the overview un-hides
        // it via fp being false while F3 is open).
        if (_nameplate is not null)
        {
            _nameplate.Visible = !fp && (ShowOwnNameplate || SectorOverview.Active) && _pilotName.Length > 0;
            Nameplate.UpdateScale(_nameplate, SectorOverview.ActiveCamera);
        }
    }

    // The own hull's cloak shimmer (CloakFx) off the PREDICTED level — it starts on the toggle tick —
    // capped at CloakFx.OwnMaxTransparency so the chase cam still reads the hull (first person hides
    // the model anyway). Pushed to the meshes only when the level moves, plus a slow re-apply while
    // cloaked so a node added under the model later (a turret barrel) joins in.
    private void UpdateCloakFx(double delta)
    {
        float level = CloakLevel;
        _engine?.SetCloak(level);
        if (_shipModel is null)
            return;
        _cloakReapplyAcc += delta;
        bool reapply = level > 0f && _cloakReapplyAcc >= CloakReapplySec;
        if (level == _cloakApplied && !reapply)
            return;
        _cloakReapplyAcc = 0;
        CloakFx.Apply(_shipModel, level, CloakFx.OwnMaxTransparency, DesignTokens.Faction(Team));
        _cloakApplied = level;
    }

    // Semi-implicit critically-damped (ζ=1) spring driving offset x and its
    // velocity v to zero: a = -2ωv - ω²x. Velocity is updated first, then position,
    // which keeps it stable for the small ω·dt we use. Starting from rest (v≈0)
    // there is no velocity step, so the rendered motion stays C1.
    private static void SpringToZero(ref Vector3 x, ref Vector3 v, float omega, float dt)
    {
        v += (v * (-2f * omega) - x * (omega * omega)) * dt;
        x += v * dt;
    }

    // Quaternion <-> rotation vector (axis * angle, radians), shortest-arc.
    private static Vector3 QuatToRotVec(Quaternion q)
    {
        q = q.Normalized();
        if (q.W < 0f)
            q = new Quaternion(-q.X, -q.Y, -q.Z, -q.W); // shortest arc
        float s = Mathf.Sqrt(Mathf.Max(0f, 1f - q.W * q.W)); // |sin(θ/2)|
        if (s < 1e-6f)
            return Vector3.Zero;
        float angle = 2f * Mathf.Atan2(s, q.W);
        return new Vector3(q.X, q.Y, q.Z) * (angle / s);
    }

    private static Quaternion RotVecToQuat(Vector3 r)
    {
        float angle = r.Length();
        if (angle < 1e-6f)
            return Quaternion.Identity;
        float s = Mathf.Sin(angle * 0.5f) / angle;
        return new Quaternion(r.X * s, r.Y * s, r.Z * s, Mathf.Cos(angle * 0.5f)).Normalized();
    }

    // Render the interpolated predicted transform plus the decaying corrections.
    // All quaternions are normalized before Slerp / assignment.
    private void ApplyVisual(float alpha)
    {
        Quaternion a = ShipMath.ToGodot(_prevState.Rot).Normalized();
        Quaternion b = ShipMath.ToGodot(_state.Rot).Normalized();

        _renderedPos = ShipMath.ToGodot(_prevState.Pos).Lerp(ShipMath.ToGodot(_state.Pos), alpha) + _posErr;
        _renderedRot = (_rotErr * a.Slerp(b, alpha)).Normalized();

        Position = _renderedPos;
        Quaternion = _renderedRot;
    }
}
