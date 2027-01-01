using StellarAllegiance.Shared;
using static StellarAllegiance.Shared.MathUtil;
using static StellarAllegiance.Shared.Vec3;

namespace SimServer.Sim;

// AI combat drones ("PIGs"), ported from module/spacetimedb/PigAI.cs onto the native sim's
// in-memory ship list. Drones reuse the exact same ShipSim, FlightModel integrator, fire
// control, and collision path as players — the only differences live here: a flag (IsPig)
// routes a drone's per-tick input through the AI brain instead of a socket, and a per-slot
// PigSlot tracks lifecycle (squad waves / death -> pod) and behaviour.
//
// Clients NEVER predict drones (they render them from authoritative snapshots), so the AI
// carries no cross-runtime determinism contract — plain MathF + a 5 Hz decision/30 Hz steer
// split is fine (the module ran the same split across PigBrainTick / PigExecute).
public sealed partial class Simulation
{
    // PigDecision.Kind — how PigExecute should fly a drone for the cached decision.
    private const byte PigKindChase = 1; // combat: lead + juke + fire on a target ship
    private const byte PigKindSteerShip = 2; // fly onto a moving friendly ship (rescue pod)
    private const byte PigKindSteerPoint = 3; // fly to a static point (aleph gate / home)
    private const byte PigKindAttackPoint = 4; // shell a static target (enemy base) from standoff
    private const byte PigKindPatrol = 5; // sweep a ring around the cached sector center
    private const byte PigKindRearm = 6; // guns dry: fly home to a friendly base and dock (TryRearm)
    private const byte PigKindRipcord = 7; // counting down to a jump (TryDroneRipcord)

    // Per-team storage covers the most sides a map may have; which of them play is World.TeamCount's to say.
    private const byte NumTeams = (byte)World.MaxSupportedTeams;

    // ---- PIG tuning — authored in world.yaml (`ai:`), resolved once in InitPigTuning ----
    // Same names/semantics as the constants ported verbatim from the module; second-authored
    // durations are converted to ticks here so the YAML stays TickHz-agnostic. Assigned once at
    // construction (before any Step), never mutated after.
    private uint PigBrainEvery; // AI re-decides every this-many sim ticks; re-steers every tick
    private int MaxPigsPerTeam;
    private uint PigSquadDelayTicks; // after a wipe before the next squad
    private uint PigAggroWindowTicks; // aggression memory
    private float PigPatrolReachFrac; // patrol waypoints stay within this of the sector radius (clear of the eroding boundary)
    private float PigPatrolArrive; // re-roll a patrol waypoint once within this distance of it
    private float PigRadarRange;
    private float PigFireRange;
    private float PigStandoff;
    private float PigTurnGain;
    private float PigAvoidLookahead;
    private float PigAvoidMargin;
    private uint PigSpawnStaggerTicks;
    private float PigThreatAimWeight;
    private float PigThreatCloseWeight;
    private float PigThreatDmgWeight;
    private float PigThreatSwitchMargin;
    private float PigThreatBaseWeight;
    private float PigBaseThreatRadius;
    private float PigThreatBomberBonus; // extra threat score for Bomber-class enemies
    private uint PigWanderPeriodTicks; // window before a pig re-rolls its wander sector
    private uint PigBomberRespawnTicks; // cooldown before a team's bomber relaunches

    // Aiming skill (per-slot): lead accuracy, turn snappiness, residual wobble.
    private float PigTurnGainMin;
    private float PigTurnGainMax;
    private float PigLeadFracMin;
    private float PigLeadFracMax;
    private float PigAimWobbleMaxRad;
    private float PigAimWobbleRate;

    // Extra spacing between a pig's missile launches, ON TOP of the rack's own fire-interval, so the
    // AI doesn't empty its magazine the instant it holds a lock. Reads as "less eager" and conserves
    // the rack. Enforced by gating Firing2 on ticks-since-LastMissileTick in ChaseThink.
    private uint PigMissileHoldTicks;

    private float PigBoostCloseSeconds; // afterburn while a chase would take longer than this to reach gun range
    private float PigProbeGateClearance; // how far from a gate a scout drops its probe (it is solid)

    // Evasive side-thrusters ("juking").
    private float PigJukeRange;
    private float PigJukePeriodTicks;
    private float PigJukeAmpMin;
    private float PigJukeAmpMax;

    private float PigAimSinDeg; // precomputed sin(aim half-angle); used in PigChaseInput + PigAttackPoint

    private static uint SecondsToTicks(float seconds) => (uint)System.Math.Max(0, (int)MathF.Round(seconds * TickHz));

    // Resolve the authored world.yaml `ai:` block into the tick-domain fields above. Ctor-only.
    private void InitPigTuning(WorldAiTuning t)
    {
        PigBrainEvery = System.Math.Clamp((uint)MathF.Round(TickHz / System.Math.Max(0.01f, t.BrainHz)), 1u, TickHz);
        MaxPigsPerTeam = t.MaxPigsPerTeam;
        PigSquadDelayTicks = SecondsToTicks(t.SquadDelaySeconds);
        PigAggroWindowTicks = SecondsToTicks(t.AggroWindowSeconds);
        PigSpawnStaggerTicks = SecondsToTicks(t.SpawnStaggerSeconds);
        PigPatrolReachFrac = t.PatrolReachFrac;
        PigPatrolArrive = t.PatrolArrive;
        PigRadarRange = t.RadarRange;
        PigFireRange = t.FireRange;
        PigStandoff = t.Standoff;
        PigTurnGain = t.TurnGain;
        PigAvoidLookahead = t.AvoidLookahead;
        PigAvoidMargin = t.AvoidMargin;
        PigThreatAimWeight = t.ThreatAimWeight;
        PigThreatCloseWeight = t.ThreatCloseWeight;
        PigThreatDmgWeight = t.ThreatDmgWeight;
        PigThreatSwitchMargin = t.ThreatSwitchMargin;
        PigThreatBaseWeight = t.ThreatBaseWeight;
        PigBaseThreatRadius = t.BaseThreatRadius;
        PigThreatBomberBonus = t.ThreatBomberBonus;
        PigWanderPeriodTicks = SecondsToTicks(t.WanderPeriodSeconds);
        PigBomberRespawnTicks = SecondsToTicks(t.BomberRespawnSeconds);
        PigTurnGainMin = t.TurnGainMin;
        PigTurnGainMax = t.TurnGainMax;
        PigLeadFracMin = t.LeadFracMin;
        PigLeadFracMax = t.LeadFracMax;
        PigAimWobbleMaxRad = t.AimWobbleMaxRad;
        PigAimWobbleRate = t.AimWobbleRate;
        PigMissileHoldTicks = SecondsToTicks(t.MissileHoldSeconds);
        PigBoostCloseSeconds = t.BoostCloseSeconds;
        PigProbeGateClearance = t.ProbeGateClearance;
        PigJukeRange = t.JukeRange;
        PigJukePeriodTicks = t.JukePeriodSeconds * TickHz;
        PigJukeAmpMin = t.JukeAmpMin;
        PigJukeAmpMax = t.JukeAmpMax;
        PigAimSinDeg = MathF.Sin(t.AimDeg * (MathF.PI / 180f));

        // Server-side navigation tuning — authored in the same `ai:` block, but NOT a PIG behaviour:
        // the shared approach-brake cushions (autopilot + the miner/constructor drone legs) and the
        // player-autopilot friendly-base docking maneuver (DockApproach). Cross-knob invariants were
        // already enforced at load (WorldLoader.ValidateAi), so these are copied straight through.
        ApBrakeMargin = t.BrakeMargin;
        ApArrivalBandMult = t.ArrivalBandMult;
        ApDockStandoff = t.DockStandoff;
        ApDockClearance = t.DockClearance;
        ApDockCreepThrottle = t.DockCreepThrottle;
        ApDockHullMargin = t.DockHullMargin;
        ApDockLosSlack = t.DockLosSlack;
        ApDockDetourStepRad = t.DockDetourStepRad;
        ApDockCapture = t.DockCapture;
        ApDockOuterStandoff = t.DockOuterStandoff;
        ApDockAxisSlop = t.DockAxisSlop;
        ApDockDescentMargin = t.DockDescentMargin;
        ApDockDescentMaxThrottle = t.DockDescentMaxThrottle;
        ApDockCaptureSpeedSq = t.DockCaptureSpeedSq;
        ApDockRollGain = t.DockRollGain;
        ApDockFacingDot = t.DockFacingDot;
        ApDockRollTol = t.DockRollTol;
    }

    // The gun a drone without one of its own solves its lead with (PigLeadGun).
    private readonly WeaponDef _pigGun;

    private enum PigState : byte
    {
        Idle,
        Seek,
        Attack,
        Patrol,
        Rescue,
        Rearm, // flying home to dock — the slot relaunches a fully-stocked drone (DockShip)
    }

    // One persistent slot per drone. Outlives the drone: when the drone dies its Ship goes to
    // the ejected pod (still "occupied") and then null (free), then the squad refills it.
    private sealed class PigSlot
    {
        public ulong PigId;
        public byte Team;
        public byte Class; // the slot's ROLE; it launches in DroneHullFor(Class), so Ship.Class may differ
        public bool IsBomberSlot; // the single per-team bomber slot (separate launch/cooldown lifecycle)
        public ShipSim? Ship; // live drone OR its flying pod, or null when free
        public uint RespawnAtTick; // staggered launch tick within an active squad
        public PigState State;
        public ulong? TargetShipId;

        // Roaming patrol: a random waypoint the drone flies to when it has no combat goal,
        // re-rolled on arrival or when the drone changes sector (see MakePatrolPlan).
        public Vec3 PatrolPoint;
        public bool HasPatrolPoint;
        public uint PatrolSector;
    }

    // What the brain DECIDED for one drone this cycle; PigExecute re-steers from it at 30 Hz.
    private struct PigPlan
    {
        public byte Kind;
        public ulong PigId;
        public ulong TargetShipId;
        public float Px,
            Py,
            Pz;
        public float Radius;
        public ulong TargetBaseLockId; // GameContent.BaseLockId(base.Id) for PigKindAttackPoint, else 0
        public ulong HomeBaseId; // the friendly base a PigKindRearm drone docks at (raw base id), else 0
    }

    // Everything one decision needs, gathered ONCE per drone per brain tick (single sector/radar
    // scan) so the prioritization chain (TryRescue -> ... -> patrol) reads cheap fields instead
    // of re-scanning. Built by GatherPigContext; consumed by the Try* goal methods.
    private struct PigContext
    {
        public ShipSim Me;
        public PigSlot? Slot;
        public ulong PigId;
        public Vec3 MyPos;
        public uint Tick;
        public ulong? KeepId; // the slot's currently-locked target (hysteresis)

        public Vec3? MyBasePos; // our base in this sector, if any (for base-threat scoring)
        public World.BaseSite? EnemyBase; // nearest enemy base in this sector, if any

        public ShipSim? BestAggr; // highest-threat aggressor in radar range
        public float BestAggrScore;
        public ShipSim? KeptAggr; // the locked target, if still a visible aggressor
        public float KeptAggrScore;
        public ShipSim? NearestPassive; // nearest non-aggressive enemy in radar range
        public ShipSim? BestEnemyBomber; // highest-threat enemy Bomber (priority target)
        public float BestEnemyBomberScore;
    }

    private readonly List<PigSlot> _pigs = [];
    private readonly Dictionary<ulong, PigPlan> _pigDecisions = []; // keyed by live drone ShipId
    private readonly Dictionary<ulong, PigSlot> _slotByShip = []; // rebuilt each brain tick
    private readonly uint[] _squadNextTick = new uint[NumTeams];
    private readonly bool[] _squadActive = new bool[NumTeams];
    private bool _pigSlotsCreated;
    private ulong _nextPigId = 1;

    // Reused across brain ticks (5 Hz) to avoid per-tick allocations.
    private readonly HashSet<ulong> _livePigIds = [];
    private readonly List<ulong> _stalePigIds = [];
    private readonly List<PigSlot> _emptyPigSlots = [];

    // Drones (and the AI commander) run while PIGs are on and somebody is playing: a pilot on a side is
    // enough, so one who commands from the hangar has drones too. Without a hub roster (TeamHasPilot
    // unset) only a pilot who has launched counts. Asks the roster, so call it outside _qLock.
    private bool DronesLive()
    {
        if (!PigsEnabled)
            return false;
        if (_clientInfo.Count > 0)
            return true;
        for (byte team = 0; team < World.TeamCount; team++)
            if (TeamHasPilot?.Invoke(team) == true)
                return true;
        return false;
    }

    // ---- Brain loop (5 Hz): lifecycle + target selection -> cached PigDecision ----
    // Called from Step() every tick; the body only runs on the 5 Hz cadence.
    private void PigBrainStep(uint tick)
    {
        if (tick % PigBrainEvery != 0)
            return;

        if (Phase == PhaseEnded || !DronesLive())
        {
            DespawnAllPigs();
            return;
        }

        EnsurePigSlots();
        SimulatePigLifecycle(tick);

        // Commit at most one drone per team to fetch a downed teammate's pod.
        AssignPigRescuers(tick);

        // Slot map (filled AFTER rescuer assignment so decisions read the committed duty).
        _slotByShip.Clear();
        foreach (var p in _pigs)
            if (p.Ship is ShipSim sh)
                _slotByShip[sh.ShipId] = p;

        // Decide once per live combat drone; pods auto-fly via PodThink (not brained here).
        _livePigIds.Clear();
        foreach (var me in _order)
        {
            if (!me.IsPig || me.IsPod)
                continue;
            _livePigIds.Add(me.ShipId);
            var plan = PigDecide(me, tick);
            if (plan.Kind != PigKindRipcord)
                ClearRipcord(me); // changed its mind
            _pigDecisions[me.ShipId] = plan;
        }
        // Drops every key in dict that isn't in _livePigIds, reusing the shared _stalePigIds
        // scratch set (same scratch reuse / iteration as the two call sites below).
        void PruneToLive<T>(Dictionary<ulong, T> dict)
        {
            _stalePigIds.Clear();
            foreach (var id in dict.Keys)
                if (!_livePigIds.Contains(id))
                    _stalePigIds.Add(id);
            foreach (var id in _stalePigIds)
                dict.Remove(id);
        }

        // Prune decisions whose drone no longer exists.
        if (_pigDecisions.Count > _livePigIds.Count)
            PruneToLive(_pigDecisions);
        // Same for commander orders: keyed by ShipId, they die with the drone (a respawned
        // replacement must never inherit its predecessor's order).
        if (_pigOrders.Count > 0)
            PruneToLive(_pigOrders);
    }

    private void EnsurePigSlots()
    {
        if (_pigSlotsCreated)
            return;
        _pigSlotsCreated = true;
        for (byte team = 0; team < NumTeams; team++)
        for (int i = 0; i < MaxPigsPerTeam; i++)
        {
            // Last slot is reserved as the team's lone bomber; the rest alternate Scout/Fighter.
            bool isBomber = i == MaxPigsPerTeam - 1;
            _pigs.Add(
                new PigSlot
                {
                    PigId = _nextPigId++,
                    Team = team,
                    Class =
                        isBomber ? FlightModel.ClassBomber
                        : i % 2 == 0 ? FlightModel.ClassScout
                        : FlightModel.ClassFighter,
                    IsBomberSlot = isBomber,
                    Ship = null,
                    RespawnAtTick = 0,
                    State = PigState.Idle,
                    TargetShipId = null,
                }
            );
        }
    }

    // Tear down all drones (no player / match ended) and reset every slot + squad so the next
    // time combat goes live a fresh squad scrambles immediately. `reason` is the ShipGone code each
    // drone leaves with: a blast by default, GoneMatchEnd when the match teardown sweeps them.
    private void DespawnAllPigs(byte reason = GoneDestroyed)
    {
        _pigOrders.Clear();
        for (byte team = 0; team < NumTeams; team++)
        {
            _squadActive[team] = false;
            _squadNextTick[team] = 0;
        }
        foreach (var slot in _pigs)
        {
            if (slot.Ship is ShipSim sh)
            {
                _pigDecisions.Remove(sh.ShipId);
                RemoveShipNow(sh, reason); // before Pass A, so direct removal is safe
            }
            slot.Ship = null;
            slot.RespawnAtTick = 0;
            slot.State = PigState.Idle;
            slot.TargetShipId = null;
        }
    }

    // Squad waves: a side fields its WHOLE squad at once, then no new drones arrive until the
    // squad is wiped, after which a delay later the next squad scrambles. Launches within a
    // wave are staggered so they don't pop on one tick.
    private void SimulatePigLifecycle(uint tick)
    {
        for (byte team = 0; team < NumTeams; team++)
        {
            if (IsOut(team) || TeamBaseSector(team) is null)
                continue;

            // Squad waves cover the scout/fighter slots only; the bomber slot is tracked
            // separately so it launches on its own cadence and never gates a squad reset.
            int alive = 0,
                pending = 0;
            _emptyPigSlots.Clear();
            var empty = _emptyPigSlots;
            PigSlot? bomber = null;
            foreach (var slot in _pigs)
            {
                if (slot.Team != team)
                    continue;
                if (slot.IsBomberSlot)
                {
                    bomber = slot;
                    continue;
                }
                if (slot.Ship is not null)
                {
                    alive++;
                    continue;
                }
                empty.Add(slot);
                // An AI-run side replaces each loss on its own clock instead of waiting for a full wipe:
                // its drones have jobs all over the map, so one survivor could hold a wave back forever.
                if (slot.RespawnAtTick == 0 && _squadActive[team] && AiCommands(team))
                    slot.RespawnAtTick = tick + SecondsToTicks(AiTuning.ReinforceSeconds);
                if (slot.RespawnAtTick != 0)
                    pending++;
            }

            if (_squadActive[team])
            {
                if (alive == 0 && pending == 0)
                {
                    _squadActive[team] = false;
                    _squadNextTick[team] = tick + PigSquadDelayTicks;
                }
                else
                {
                    foreach (var slot in empty)
                        if (slot.RespawnAtTick != 0 && tick >= slot.RespawnAtTick)
                            SpawnPig(slot, tick);
                }
            }
            // Nothing to wait for: a squad nobody has given orders patrols on its own (PigDecide).
            else if (tick >= _squadNextTick[team])
            {
                empty.Sort((a, b) => a.PigId.CompareTo(b.PigId));
                for (int i = 0; i < empty.Count; i++)
                {
                    if (i == 0)
                        SpawnPig(empty[i], tick);
                    else
                        empty[i].RespawnAtTick = tick + (uint)i * PigSpawnStaggerTicks;
                }
                _squadActive[team] = true;
                _squadNextTick[team] = 0;
            }

            // Lone bomber: while a squad is fielded, keep exactly one bomber pressing the
            // enemy base. After it is lost, FreePigPodSlot holds RespawnAtTick on cooldown. An AI
            // commander keeps it home until its attack wave starts. No bomber hull yet = no bomber.
            if (
                bomber is PigSlot bs
                && _squadActive[team]
                && bs.Ship is null
                && tick >= bs.RespawnAtTick
                && EnemyBaseExists(team)
                && DroneHullFor(team, bs.Class) is not null
                && (!AiCommands(team) || AiAttacking(team))
            )
            {
                SpawnPig(bs, tick);
            }
        }
    }

    // The hull a drone of this role launches in: only one its team has unlocked, like a pilot's (though a
    // drone's is free). Until the Enh Fighter is, a fighter flies the Lt Interceptor; without the Bomber
    // there is no stand-in, since no other hull hurts a base: null = the slot stays home.
    private byte? DroneHullFor(byte team, byte role)
    {
        bool Unlocked(byte cls) => World.TeamStates.TryGetValue(team, out var ts) && ts.UnlockedClasses.Contains(cls);
        if (role == FlightModel.ClassScout || Unlocked(role))
            return role;
        if (role == FlightModel.ClassBomber)
            return null;
        return Unlocked(FlightModel.ClassLtInterceptor) ? FlightModel.ClassLtInterceptor : FlightModel.ClassScout;
    }

    // Launch a fresh drone for a slot at its team base (mirrors the player spawn, plus a
    // per-slot vertical fan so drones launched on the same tick don't stack on one point).
    private void SpawnPig(PigSlot slot, uint tick)
    {
        if (DroneHullFor(slot.Team, slot.Class) is not byte cls)
            return;
        var s = new ShipSim
        {
            ShipId = _nextShipId++,
            OwnerClientId = -1,
            Team = slot.Team,
            Class = cls,
            IsPig = true,
            Alive = true,
        };
        PlaceAtBase(s, World.ShipRadius + 6f, tick);
        // -2..2 vertical fan keyed by slot.
        float fan = ((slot.PigId % 5) - 2f) * (World.ShipRadius * 2.5f);
        s.State.Pos += new Vec3(0f, fan, 0f);
        // Drones launch like a player's quick-launch: the class's authored loadout, with every gun,
        // rack and part at the tier the team has researched. Nothing researched = the authored loadout
        // exactly. The shield pool still starts at 0 and regenerates (drones have always launched
        // unshielded).
        var (mountIds, hold, equipIds) = ResolveLoadout(slot.Team, cls, null, []);
        ApplyEquipment(s, equipIds);
        s.State.Mass = s.Stats.Mass;
        s.Health = HullFor(s);
        s.MountWeaponIds = mountIds;
        if (HasLoadoutRow(s))
            Events.LoadoutsChanged = true; // clients draw a drone's upgraded guns from its loadout row
        if (MissileMountFor(s) is (_, WeaponDef mw)) // missile-armed pigs spawn with a full rack
            s.MissileAmmo = MagazineOf(s, mw);
        s.Hold = DefaultSpares(s);
        // Drones carry the hull's authored hold too — same seam player spawns fall back to, so
        // `default-cargo` means one thing across both spawn paths and a drone's dispenser tier
        // follows team research (SeedDispenserAmmo walks the successor chain).
        // They use its probes (PigWantsProbe) and fuel pods (a chase on the afterburner); chaff and mines
        // stay aboard until the wreck drops them.
        SeedDispenserAmmo(s, hold);
        // Full energy + magazine (a relaunch after a rearm run is a fresh hull, so this IS the rearm).
        RefreshMinAmmoPerShot(s);
        FillPools(s);

        _ships[s.ShipId] = s;
        _order.Add(s);
        slot.Ship = s;
        slot.State = PigState.Idle;
        slot.TargetShipId = null;
        slot.HasPatrolPoint = false; // fresh drone rolls its own patrol waypoint
    }

    // A PIG combat drone died: eject a PIG pod (auto-flies home via PodThink) and point the
    // slot at it, so the slot stays occupied until the pod resolves (then FreePigPodSlot).
    // Called from ResolveDeath via _toRemove/_toAdd (deferred structural mutation).
    private void KillPigCombat(ShipSim s, uint tick)
    {
        _pigDecisions.Remove(s.ShipId);
        _toRemove.Add(s);
        var pod = MakePod(s, tick); // IsPig carried over from the dead drone
        foreach (var slot in _pigs)
            if (ReferenceEquals(slot.Ship, s))
            {
                slot.Ship = pod;
                if (slot.IsBomberSlot)
                    _aiCommanders[slot.Team].BomberLost = true; // ends an AI commander's attack wave
                slot.RespawnAtTick = 0;
                slot.State = PigState.Idle;
                slot.TargetShipId = null;
                break;
            }
        _toAdd.Add(pod);
    }

    // Free the slot tracking a resolved PIG ship (its pod, or a combat drone that docked to rearm).
    // respawnAtTick==tick+1 = immediate respawn (docked/rescued); ==0 = leave free to join the next
    // squad wave (pod destroyed). The bomber slot instead waits out a relaunch cooldown after a loss
    // AND after a rearm dock (the bomber itself docking, not its pod), so the team never fields two
    // in quick succession and a dock never relaunches a bomber sooner than losing it would.
    private void FreePigPodSlot(ShipSim ship, uint respawnAtTick, uint tick)
    {
        _pigDecisions.Remove(ship.ShipId);
        foreach (var slot in _pigs)
            if (ReferenceEquals(slot.Ship, ship))
            {
                slot.Ship = null;
                slot.RespawnAtTick =
                    slot.IsBomberSlot && (respawnAtTick == 0 || !ship.IsPod) ? tick + PigBomberRespawnTicks : respawnAtTick;
                slot.State = PigState.Idle;
                slot.TargetShipId = null;
                break;
            }
    }

    // ---- Rescue assignment: at most ONE rescuer per team on a friendly PLAYER pod ----
    private void AssignPigRescuers(uint tick)
    {
        for (byte team = 0; team < NumTeams; team++)
        {
            PigSlot? activeRescuer = null;
            foreach (var p in _pigs)
                if (p.Team == team && p.State == PigState.Rescue)
                {
                    activeRescuer = p;
                    break;
                }

            if (activeRescuer is PigSlot ar)
            {
                bool valid =
                    ar.Ship is ShipSim rship
                    && ar.TargetShipId is ulong pid
                    && _ships.TryGetValue(pid, out var curPod)
                    && curPod.IsPod
                    && !curPod.IsPig
                    && curPod.Team == team
                    && curPod.SectorId == rship.SectorId;
                if (valid)
                    continue;
                ar.State = PigState.Idle;
                ar.TargetShipId = null;
            }

            PigSlot? bestDrone = null;
            ulong bestPod = 0;
            float best2 = float.PositiveInfinity;
            foreach (var pod in _order)
            {
                if (!pod.IsPod || pod.IsPig || pod.Team != team)
                    continue;
                foreach (var p in _pigs)
                {
                    if (p.Team != team || p.State == PigState.Rescue || p.IsBomberSlot)
                        continue;
                    if (p.Ship is not ShipSim drone || drone.IsPod || drone.SectorId != pod.SectorId)
                        continue;
                    float d2 = (drone.State.Pos - pod.State.Pos).LengthSquared();
                    if (d2 < best2)
                    {
                        best2 = d2;
                        bestDrone = p;
                        bestPod = pod.ShipId;
                    }
                }
            }
            if (bestDrone is PigSlot chosen)
            {
                chosen.State = PigState.Rescue;
                chosen.TargetShipId = bestPod;
            }
        }
    }

    // ---- The DECISION half (5 Hz): gather context once, then walk a priority chain. ----
    // Each Try* goal returns a concrete PigPlan when it claims this drone, or null to defer to
    // the next, lower-priority goal. Bombers are single-minded: they skip ship-hunting goals
    // and press the enemy base (and never chase another bomber). Scouts/fighters treat enemy
    // bombers as the top combat priority. The final fallbacks roam sectors, then ring-patrol.
    private PigPlan PigDecide(ShipSim me, uint tick)
    {
        var ctx = GatherPigContext(me, tick);
        bool isBomber = ctx.Slot?.IsBomberSlot ?? false;
        // Rescue deliberately outranks a commander order — a downed player's pod must never be
        // stranded because its fetcher was ordered elsewhere. A drone whose guns are dry goes home to
        // rearm before anything else it could be told to do: it can't shoot, so it isn't useful.
        return TryRescue(in ctx)
            ?? TryRearm(in ctx)
            ?? TryObeyOrder(in ctx)
            ?? TryChaseLockedTarget(in ctx)
            ?? (isBomber ? null : TryChaseEnemyBomber(in ctx))
            ?? (isBomber ? null : TryChaseEnemy(in ctx))
            ?? TryAttackBase(in ctx)
            ?? TryWanderAleph(in ctx)
            ?? MakePatrolPlan(in ctx);
    }

    // One sector/radar scan feeding the whole chain: locates our base + nearest enemy base in
    // this sector and ranks visible enemies (best aggressor, kept-target, nearest passive, and
    // the best enemy bomber — priority targets regardless of whether they are currently firing).
    private PigContext GatherPigContext(ShipSim me, uint tick)
    {
        var ctx = new PigContext
        {
            Me = me,
            Slot = _slotByShip.TryGetValue(me.ShipId, out var slotRow) ? slotRow : null,
            MyPos = me.State.Pos,
            Tick = tick,
            BestAggrScore = float.NegativeInfinity,
            KeptAggrScore = float.NegativeInfinity,
            BestEnemyBomberScore = float.NegativeInfinity,
        };
        ctx.PigId = ctx.Slot?.PigId ?? me.ShipId;
        ctx.KeepId = ctx.Slot?.TargetShipId;

        // Our own base (base-threat scoring) + nearest enemy base, both in this sector.
        float eb2 = float.PositiveInfinity;
        foreach (var b in World.Bases)
        {
            if (b.SectorId != me.SectorId || !BaseIsAlive(b.Id))
                continue;
            if (b.Team == me.Team)
                ctx.MyBasePos = b.Pos;
            else if (!IsOut(b.Team)) // what a beaten side left behind decides nothing
            {
                float bd2 = (ctx.MyPos - b.Pos).LengthSquared();
                if (bd2 < eb2)
                {
                    eb2 = bd2;
                    ctx.EnemyBase = b;
                }
            }
        }

        float radar2 = PigRadarRange * PigRadarRange;
        float keepRange = PigRadarRange * 1.25f;
        float keep2 = keepRange * keepRange;
        float nearestPassive2 = float.PositiveInfinity;
        foreach (var s in _order)
        {
            if (s.SectorId != me.SectorId || s.Team == me.Team)
                continue;
            if (s.IsPod)
                continue;
            // Fog of war: a PIG only hunts foes its team has radar contact on (no wallhack). Eyeball
            // glimpses and ghosts don't count — PIGs have no eyeballs. Fog off ⇒ TeamRadarSees true.
            if (!TeamRadarSees(me.Team, s.ShipId))
                continue;
            float d2 = (ctx.MyPos - s.State.Pos).LengthSquared();
            if (d2 > keep2)
                continue;

            float score = PigThreatScore(ctx.MyPos, s, ctx.MyBasePos);

            // Enemy bombers are priority targets whether or not they are currently firing.
            if (s.Class == FlightModel.ClassBomber && d2 <= radar2 && score > ctx.BestEnemyBomberScore)
            {
                ctx.BestEnemyBomberScore = score;
                ctx.BestEnemyBomber = s;
            }

            if (IsAggressive(s, tick))
            {
                if (ctx.KeepId is ulong k && s.ShipId == k)
                {
                    ctx.KeptAggr = s;
                    ctx.KeptAggrScore = score;
                }
                if (d2 <= radar2 && score > ctx.BestAggrScore)
                {
                    ctx.BestAggrScore = score;
                    ctx.BestAggr = s;
                }
            }
            else if (d2 <= radar2 && d2 < nearestPassive2)
            {
                nearestPassive2 = d2;
                ctx.NearestPassive = s;
            }
        }
        return ctx;
    }

    // Goal: fetch a downed friendly pod (duty pre-committed by AssignPigRescuers).
    private PigPlan? TryRescue(in PigContext ctx)
    {
        if (
            ctx.Slot is PigSlot rescuer
            && rescuer.State == PigState.Rescue
            && rescuer.TargetShipId is ulong rescuePodId
            && _ships.TryGetValue(rescuePodId, out var rescuePod)
            && rescuePod.IsPod
            && rescuePod.Team == ctx.Me.Team
            && rescuePod.SectorId == ctx.Me.SectorId
        )
            return new PigPlan
            {
                Kind = PigKindSteerShip,
                PigId = ctx.PigId,
                TargetShipId = rescuePodId,
            };
        return null;
    }

    // Goal: out of ammo — fly home and dock (PigKindRearm). DockShip frees the slot for an immediate
    // relaunch (the bomber slot: after its relaunch cooldown), and the relaunched drone is a fresh
    // hull with full pools, so the dock IS the rearm (Allegiance's sortie → dock → rearm rhythm, for
    // drones). The commander order a drone was obeying is keyed by its ShipId, so it dies with the
    // docked hull — the relaunch starts fresh.
    // No friendly base it may dock at (all lost / unreachable): stay in the fight, dry.
    private PigPlan? TryRearm(in PigContext ctx)
    {
        if (!PigNeedsRearm(ctx.Me) || NearestDockableFriendlyBase(ctx.Me) is not World.BaseSite home)
            return null;
        if (ctx.Slot is PigSlot sl)
        {
            sl.State = PigState.Rearm;
            sl.TargetShipId = null;
        }
        return new PigPlan
        {
            Kind = PigKindRearm,
            PigId = ctx.PigId,
            HomeBaseId = home.Id,
        };
    }

    // Is this drone out of the fight? A siege hull (a rack that damages bases) is done when the rack is
    // empty: it never fires guns at a base, so waiting for them to run dry too would leave it circling
    // the target forever. For any other hull every BOLT gun must draw ammo (an energy or free gun can
    // always fire again, so it never counts as dry) and the magazine must be below the cheapest of them
    // with no ammo pack aboard or loading — AND it carries no missile rack or has emptied it. A drone
    // with no gun at all is never "dry" (nothing a rearm would fix). The AmmoEnabled kill-switch
    // disables it.
    private bool PigNeedsRearm(ShipSim s)
    {
        if (!AmmoEnabled)
            return false;
        if (MissileMountFor(s) is (_, WeaponDef rack) && rack.CanDamageBase)
            return s.MissileAmmo == 0;
        var muzzles = s.Class < ClassMuzzles.Length ? ClassMuzzles[s.Class] : System.Array.Empty<Muzzle>();
        ushort cheapest = 0;
        for (int b = 0; b < muzzles.Length; b++)
        {
            if (!WeaponDefs.TryGetValue(WeaponIdAt(s, b), out var w) || !w.Kind.IsGun())
                continue;
            if (w.AmmoPerShot == 0)
                return false; // an energy / free gun: never dry
            if (cheapest == 0 || w.AmmoPerShot < cheapest)
                cheapest = w.AmmoPerShot;
        }
        if (cheapest == 0 || s.Pools.Ammo >= cheapest || s.Pools.AmmoPacks > 0 || s.AmmoLoadEndTick != 0)
            return false;
        return MissileMountFor(s) is null || s.MissileAmmo == 0;
    }

    // The nearest LIVE friendly base this hull may DOCK at (its launch-station-classes gate): fewest
    // gate hops from the ship's sector, then squared straight-line distance (same sector only —
    // positions are sector-local), then base id. Miners offload at this one too.
    private World.BaseSite? NearestDockableFriendlyBase(ShipSim s)
    {
        ushort mask = LaunchClassMaskFor(s.Class);
        World.BaseSite? best = null;
        (int hops, float d2, ulong id) bestKey = default;
        for (int i = 0; i < World.Bases.Count; i++)
        {
            var b = World.Bases[i];
            if (b.Team != s.Team || World.BaseHealth[i] <= 0f)
                continue;
            if (!DockRules.ClassAllowed(mask, StationClassOfBaseType(b.BaseTypeId)))
                continue;
            int hops = RoutesFor(s.Team).Hops(s.SectorId, b.SectorId);
            if (hops < 0)
                continue; // unreachable through gates
            float d2 = hops == 0 ? (b.Pos - s.State.Pos).LengthSquared() : 0f;
            var key = (hops, d2, b.Id);
            if (best is null || key.CompareTo(bestKey) < 0)
            {
                best = b;
                bestKey = key;
            }
        }
        return best;
    }

    // Goal: a locked target slipped to another sector — chase THROUGH the aleph that leads there.
    private PigPlan? TryChaseLockedTarget(in PigContext ctx)
    {
        if (
            ctx.KeepId is ulong lockId
            && _ships.TryGetValue(lockId, out var locked)
            && locked.Team != ctx.Me.Team
            && locked.SectorId != ctx.Me.SectorId
            && AlephTo(ctx.Me.SectorId, locked.SectorId) is World.Gate gate
        )
        {
            if (ctx.Slot is PigSlot spp)
            {
                spp.State = PigState.Seek;
                spp.TargetShipId = locked.ShipId;
            }
            return new PigPlan
            {
                Kind = PigKindSteerPoint,
                PigId = ctx.PigId,
                Px = gate.Pos.X,
                Py = gate.Pos.Y,
                Pz = gate.Pos.Z,
            };
        }
        return null;
    }

    // Goal (scouts/fighters): an enemy bomber outranks all other ships — kill it first.
    private PigPlan? TryChaseEnemyBomber(in PigContext ctx)
    {
        if (ctx.BestEnemyBomber is ShipSim eb)
            return MakeChasePlan(in ctx, eb);
        return null;
    }

    // Goal (scouts/fighters): pick the best aggressor (with hysteresis) else the nearest passive.
    private PigPlan? TryChaseEnemy(in PigContext ctx)
    {
        ShipSim? target;
        if (ctx.BestAggr is ShipSim ba)
            target =
                (ctx.KeptAggr is ShipSim ka && ctx.BestAggrScore <= ctx.KeptAggrScore * PigThreatSwitchMargin) ? ka : ba;
        else
            target = ctx.NearestPassive;
        return target is ShipSim tgt ? MakeChasePlan(in ctx, tgt) : null;
    }

    private PigPlan MakeChasePlan(in PigContext ctx, ShipSim tgt)
    {
        float dist = (tgt.State.Pos - ctx.MyPos).Length();
        PigState state = dist <= PigFireRange ? PigState.Attack : PigState.Seek;
        if (ctx.Slot is PigSlot sp)
        {
            sp.State = state;
            sp.TargetShipId = tgt.ShipId;
        }
        return new PigPlan
        {
            Kind = PigKindChase,
            PigId = ctx.PigId,
            TargetShipId = tgt.ShipId,
        };
    }

    // Goal: press the enemy base. Bombers pursue it cross-sector (their whole reason to exist);
    // scouts/fighters only shell a base that is already in their current sector.
    private PigPlan? TryAttackBase(in PigContext ctx)
    {
        if (ctx.EnemyBase is World.BaseSite eb)
        {
            if (ctx.Slot is PigSlot sb)
            {
                sb.State = PigState.Attack;
                sb.TargetShipId = null;
            }
            return new PigPlan
            {
                Kind = PigKindAttackPoint,
                PigId = ctx.PigId,
                Px = eb.Pos.X,
                Py = eb.Pos.Y,
                Pz = eb.Pos.Z,
                Radius = World.BaseRadiusOf(eb.BaseTypeId),
                TargetBaseLockId = GameContent.BaseLockId(eb.Id),
            };
        }

        if (ctx.Slot is PigSlot bs && bs.IsBomberSlot)
        {
            foreach (var b in World.Bases)
            {
                if (b.Team == ctx.Me.Team || IsOut(b.Team) || !BaseIsAlive(b.Id))
                    continue;
                if (AlephTo(ctx.Me.SectorId, b.SectorId) is World.Gate gate)
                {
                    bs.State = PigState.Seek;
                    bs.TargetShipId = null;
                    return new PigPlan
                    {
                        Kind = PigKindSteerPoint,
                        PigId = ctx.PigId,
                        Px = gate.Pos.X,
                        Py = gate.Pos.Y,
                        Pz = gate.Pos.Z,
                    };
                }
            }
        }
        return null;
    }

    // Goal: roam between sectors. Each pig picks a sector to patrol that holds for ~60 s (stable
    // hash on PigId+period); if that sector isn't the current one, head for the aleph to it.
    private PigPlan? TryWanderAleph(in PigContext ctx)
    {
        int sectorCount = World.Sectors.Count;
        if (sectorCount <= 1)
            return null;

        uint period = ctx.Tick / PigWanderPeriodTicks;
        uint hash = unchecked((uint)ctx.PigId * 2654435761u ^ period * 1013904223u);
        hash ^= hash >> 16;
        uint wantSector = World.Sectors[(int)(hash % (uint)sectorCount)].Id;
        if (wantSector == ctx.Me.SectorId)
            return null; // already roaming the chosen sector

        if (AlephTo(ctx.Me.SectorId, wantSector) is World.Gate gate)
        {
            if (ctx.Slot is PigSlot sl)
            {
                sl.State = PigState.Patrol;
                sl.TargetShipId = null;
            }
            return new PigPlan
            {
                Kind = PigKindSteerPoint,
                PigId = ctx.PigId,
                Px = gate.Pos.X,
                Py = gate.Pos.Y,
                Pz = gate.Pos.Z,
            };
        }
        return null;
    }

    // Default: roam the sector. Each drone holds a random waypoint and flies to it; once it
    // arrives (or crosses into a new sector) it rolls a fresh one, so the squad spreads out and
    // sweeps the whole sector instead of orbiting the center — which keeps drones moving through
    // the radar range of enemies anywhere in the sector, where the priority chain above takes
    // over (TryChaseEnemy etc.). A drone with no slot (shouldn't happen for a live pig) just
    // holds the center.
    private PigPlan MakePatrolPlan(in PigContext ctx)
    {
        if (ctx.Slot is not PigSlot sp)
            return new PigPlan
            {
                Kind = PigKindPatrol,
                PigId = ctx.PigId,
                Px = 0f,
                Py = 0f,
                Pz = 0f,
            };

        sp.State = PigState.Patrol;
        sp.TargetShipId = null;
        if (
            !sp.HasPatrolPoint
            || sp.PatrolSector != ctx.Me.SectorId
            || (sp.PatrolPoint - ctx.MyPos).LengthSquared() <= PigPatrolArrive * PigPatrolArrive
        )
        {
            sp.PatrolPoint = RandomPatrolPoint(ctx.Me.SectorId);
            sp.PatrolSector = ctx.Me.SectorId;
            sp.HasPatrolPoint = true;
        }
        return new PigPlan
        {
            Kind = PigKindPatrol,
            PigId = ctx.PigId,
            Px = sp.PatrolPoint.X,
            Py = sp.PatrolPoint.Y,
            Pz = sp.PatrolPoint.Z,
        };
    }

    // A random patrol waypoint inside the sector: uniform over a disc kept clear of the
    // boundary, with a flatter vertical spread (the playfield is wide and shallow). Server-only
    // RNG — drones are never predicted, so this needs no determinism contract.
    private Vec3 RandomPatrolPoint(uint sector)
    {
        float radius = World.SectorRadius(sector);
        if (float.IsInfinity(radius) || radius <= 0f)
            radius = 1000f;
        float reach = radius * PigPatrolReachFrac;
        double ang = _rng.NextDouble() * Math.PI * 2.0;
        double rad = reach * Math.Sqrt(_rng.NextDouble()); // sqrt -> uniform over the disc area
        float y = (float)((_rng.NextDouble() * 2.0 - 1.0) * reach * 0.25f);
        return new Vec3((float)(Math.Cos(ang) * rad), y, (float)(Math.Sin(ang) * rad));
    }

    // Should this drone drop a probe here? One in every sector but its home that has none of its team's yet,
    // for as long as its hold lasts (only the Scout carries any).
    private bool PigWantsProbe(ShipSim me)
    {
        if (me.ProbeAmmo == 0 || me.SectorId == TeamBaseSector(me.Team))
            return false;
        foreach (var p in _probes)
            if (p.Team == me.Team && p.SectorId == me.SectorId)
                return false;
        foreach (var g in World.Alephs)
            if (
                g.SectorId == me.SectorId
                && (g.Pos - me.State.Pos).LengthSquared() < PigProbeGateClearance * PigProbeGateClearance
            )
                return false; // not in the way of traffic
        return true;
    }

    // ---- The EXECUTION half (30 Hz): cached decision -> this tick's flight input ----
    private ShipInputState PigExecute(ShipSim me, uint tick)
    {
        if (!_pigDecisions.TryGetValue(me.ShipId, out var d))
            return default; // no decision yet — coast until the brain fires
        Vec3 myPos = me.State.Pos;
        Quat myRot = me.State.Rot;
        switch (d.Kind)
        {
            case PigKindChase:
                if (
                    _ships.TryGetValue(d.TargetShipId, out var tgt)
                    && !tgt.IsPod
                    && tgt.Team != me.Team
                    && tgt.SectorId == me.SectorId
                )
                    return PigChaseInput(me, tgt, d.PigId, tick);
                return default;
            case PigKindSteerShip:
                if (_ships.TryGetValue(d.TargetShipId, out var sp) && sp.SectorId == me.SectorId)
                    return PigSteerTo(me, myPos, myRot, sp.State.Pos, 1f);
                return default;
            case PigKindSteerPoint:
                return PigSteerTo(me, myPos, myRot, new Vec3(d.Px, d.Py, d.Pz), 1f);
            case PigKindAttackPoint:
                return PigAttackPoint(me, myPos, myRot, new Vec3(d.Px, d.Py, d.Pz), d.Radius, d.TargetBaseLockId);
            case PigKindPatrol:
                return PigSteerTo(me, myPos, myRot, new Vec3(d.Px, d.Py, d.Pz), 0.7f);
            case PigKindRearm:
                return PigRearmInput(me, tick, d.HomeBaseId);
            case PigKindRipcord:
                return me.RipEndTick != 0 ? RipcordInput(me, tick) : default;
            default:
                return default;
        }
    }

    // Fly a dry drone home to dock — the machinery pods, miners and the player autopilot use: the
    // next-hop gate across sectors (RoutesFor), then the 3-phase DockApproach at a base with
    // door geometry, else a straight steer into a doorless base's legacy dock sphere. Never fires.
    private ShipInputState PigRearmInput(ShipSim me, uint tick, ulong homeBaseId)
    {
        if (World.BaseById(homeBaseId) is not World.BaseSite b)
            return default; // lost this cycle — the brain re-picks a base next decision
        Vec3 myPos = me.State.Pos;
        Quat myRot = me.State.Rot;
        if (b.SectorId != me.SectorId)
            return RoutesFor(me.Team).NextGateTo(me.SectorId, b.SectorId) is World.Gate gate
                ? PigSteerTo(me, myPos, myRot, gate.Pos, 1f)
                : default;
        if (World.BaseDockFacesOf(b.BaseTypeId).Length > 0 && World.BaseHullOf(b.BaseTypeId) is not null)
            return DockApproach(me, tick, b, me.Stats, (p, dir) => AvoidObstacles(me.SectorId, p, dir, excludeBaseId: b.Id));
        return PigSteerTo(me, myPos, myRot, b.Pos, 1f, excludeBaseId: b.Id);
    }

    private ShipInputState PigChaseInput(ShipSim me, ShipSim tgt, ulong pigId, uint tick)
    {
        Vec3 myPos = me.State.Pos;
        Vec3 myVel = me.State.Vel;
        Quat myRot = me.State.Rot;
        Vec3 tgtPos = tgt.State.Pos;
        Vec3 tgtVel = tgt.State.Vel;
        float dist = (tgtPos - myPos).Length();

        float skill = PigAimSkill(pigId);
        float turnGain = PigTurnGainMin + (PigTurnGainMax - PigTurnGainMin) * skill;
        float leadFrac = PigLeadFracMin + (PigLeadFracMax - PigLeadFracMin) * skill;

        var gun = PigLeadGun(me);
        Vec3 leadPoint = PigLead(gun, myPos, myVel, tgtPos, tgtVel, out bool haveLead);
        Vec3 aimPoint = tgtPos + (leadPoint - tgtPos) * leadFrac;
        aimPoint += PigAimWobble(aimPoint - myPos, pigId, tick, skill);
        Vec3 desiredDir = NormalizeOr(aimPoint - myPos, myRot.Rotate(new Vec3(0f, 0f, 1f)));
        desiredDir = AvoidObstacles(me.SectorId, myPos, desiredDir); // chase target is a ship — never a base to exclude

        Vec3 local = NormalizeOr(Conjugate(myRot).Rotate(desiredDir), new Vec3(0f, 0f, 1f));
        float yaw,
            pitch;
        if (local.Z < 0f)
        {
            yaw = local.X >= 0f ? 1f : -1f;
            pitch = local.Y >= 0f ? -1f : 1f;
        }
        else
        {
            yaw = Clamp1(local.X * turnGain);
            pitch = Clamp1(-local.Y * turnGain);
        }

        float aimErr = MathF.Sqrt(local.X * local.X + local.Y * local.Y);
        bool facing = local.Z > 0f && aimErr < 0.30f;
        float thrust;
        if (dist > PigStandoff * 1.5f)
            thrust = facing ? 1f : 0.5f;
        else if (dist < PigStandoff * 0.7f)
            thrust = -0.25f;
        else
            thrust = 0.3f;

        float strafeX = 0f,
            strafeY = 0f;
        if (dist <= PigJukeRange)
        {
            float closeFrac = Clamp01(1f - dist / PigJukeRange);
            float amp = PigJukeAmpMin + (PigJukeAmpMax - PigJukeAmpMin) * closeFrac;
            float ph = tick / PigJukePeriodTicks + pigId * 1.61803399f;
            strafeX = MathF.Sin(ph) * amp;
            strafeY = MathF.Sin(ph * 1.7f + 0.6f) * amp * 0.5f;
        }

        // Close the gap on the afterburner (fuel pods load themselves while it is held), but only while the gap
        // wouldn't close soon enough without it: it stops early enough not to shoot past, and saves the tank.
        float gap = dist - gun.Reach();
        float closing = Dot(myVel - tgtVel, tgtPos - myPos) / MathF.Max(dist, 1f);
        bool boost = me.Stats.AbThrust > 0f && facing && gap > 0f && closing * PigBoostCloseSeconds < gap;

        bool inRange = dist <= PigFireRange;
        bool onTarget = haveLead && local.Z > 0f && aimErr < PigAimSinDeg;
        // Missile-armed pigs: hold the chase target and fire (Firing2) only once LOCKED, which is when a missile
        // leads best, and with the nose on the target: one that needs no lock counts as locked in any direction.
        // Ammo/cooldown gates in TryFireMissile do the rest — no evasion, minimal AI (Stage 3).
        bool hasRack = MissileMountFor(me) is not null;
        // Space launches out beyond the rack's own cadence: hold fire until PigMissileHoldTicks have
        // elapsed since the last one (LastMissileTick == 0 => never fired, so the first shot is free).
        bool missileReady = me.LastMissileTick == 0 || tick - me.LastMissileTick >= PigMissileHoldTicks;
        return new ShipInputState
        {
            Thrust = thrust,
            StrafeX = strafeX,
            StrafeY = strafeY,
            Yaw = yaw,
            Pitch = pitch,
            Roll = 0f,
            Boost = boost,
            Firing = inRange && onTarget,
            Firing2 = hasRack && inRange && facing && me.Locked && missileReady,
            LockTargetId = hasRack ? tgt.ShipId : 0,
        };
    }

    // A crewed hull whose TURRET just fired is as provoking as one whose pilot did (v42): the
    // newer of the two stamps is what the aggro window is measured against.
    private bool IsAggressive(ShipSim enemy, uint tick)
    {
        uint last = Math.Max(enemy.LastFireTick, enemy.LastTurretFireTick);
        return !enemy.IsPod && last != 0 && tick - last <= PigAggroWindowTicks;
    }

    // PIG pod autopilot (IsPod && IsPig): auto-fly to the team's first base (gate by gate if it's in
    // another sector), where the dock check despawns it. Never fires. The route must be multi-hop: a pod
    // that can't get home holds its drone's slot for the rest of the match.
    private ShipInputState PodThink(ShipSim me, uint tick)
    {
        Vec3 myPos = me.State.Pos;
        Quat myRot = me.State.Rot;
        if (TeamBaseSector(me.Team) is uint home)
        {
            if (home != me.SectorId)
            {
                // Any gate at all if it knows no way: stuck out here it would hold its drone's slot.
                if (
                    (RoutesFor(me.Team).NextGateTo(me.SectorId, home) ?? World.NextGateTo(me.SectorId, home))
                    is World.Gate gate
                )
                    return PigSteerTo(me, myPos, myRot, gate.Pos, 1f);
            }
            else
            {
                foreach (var b in World.Bases)
                    if (b.Team == me.Team && b.SectorId == home && HasBay(b) && BaseIsAlive(b.Id))
                    {
                        // Door geometry + hull present: the same 3-phase dock maneuver miners and
                        // the player autopilot fly (Transit→Align→Creep straight down the door
                        // normal). The dock trigger demands a closing, in-cone approach — a naive
                        // door-centroid steer arrives off-axis and grinds on the solid aperture.
                        // A fresh pod's ApDock* FSM starts clean (field initializers); a mid-
                        // approach retarget self-heals via SelectDockDoor + the phase timeouts.
                        if (World.BaseDockFacesOf(b.BaseTypeId).Length > 0 && World.BaseHullOf(b.BaseTypeId) is not null)
                            return DockApproach(me, tick, b, me.Stats, (p, d) =>
                                AvoidObstacles(me.SectorId, p, d, excludeBaseId: b.Id)
                            );
                        // Without a model, fall back to the base center (pre-hull legacy dock sphere).
                        return PigSteerTo(me, myPos, myRot, b.Pos, 1f, excludeBaseId: b.Id);
                    }
            }
        }
        return default;
    }

    // The gun a drone aims with: its first one, as its team fires it. Shot speed and life differ by line
    // (a Mini-Gun bolt is slower and dies sooner than a Gat's), and they decide both the lead and the range.
    private WeaponDef PigLeadGun(ShipSim me)
    {
        int barrels = me.Class < ClassMuzzles.Length ? ClassMuzzles[me.Class].Length : 0;
        for (int b = 0; b < barrels; b++)
            if (WeaponDefs.TryGetValue(WeaponIdAt(me, b), out var w) && w.Kind.IsGun())
                return TeamGun(me.Team, w);
        return TeamGun(me.Team, _pigGun);
    }

    // Constant-velocity intercept in the shooter's frame (mirror of the client's TryLead).
    private static Vec3 PigLead(
        WeaponDef gun,
        Vec3 shooterPos,
        Vec3 shooterVel,
        Vec3 targetPos,
        Vec3 targetVel,
        out bool haveLead
    )
    {
        haveLead = false;
        Vec3 vrel = targetVel - gun.CarriedVelocity(shooterVel);
        if (!TryIntercept(targetPos - shooterPos, vrel, gun, out float t))
            return targetPos;
        haveLead = true;
        return targetPos + vrel * t;
    }

    // When a shot of `gun` fired now meets something this far away that moves like this (as the gun sees it).
    // False if it can't get there within the shot's flight.
    private static bool TryIntercept(Vec3 toTarget, Vec3 vrel, WeaponDef gun, out float t)
    {
        float a = gun.ProjectileSpeed * gun.ProjectileSpeed - vrel.LengthSquared();
        float b = 2f * Dot(toTarget, vrel);
        float c = toTarget.LengthSquared();
        t = 0f;
        if (MathF.Abs(a) < 1e-3f)
        {
            if (MathF.Abs(b) < 1e-6f)
                return false;
            t = -c / b;
        }
        else
        {
            float disc = b * b + 4f * a * c;
            if (disc < 0f)
                return false;
            float root = MathF.Sqrt(disc);
            t = SmallestPositiveF((b - root) / (2f * a), (b + root) / (2f * a));
        }
        return t > 0f && t <= gun.ProjectileLifeTicks * FlightModel.Dt;
    }

    private float PigThreatScore(Vec3 myPos, ShipSim enemy, Vec3? myBasePos)
    {
        Vec3 ePos = enemy.State.Pos;
        Vec3 toMe = NormalizeOr(myPos - ePos, new Vec3(0f, 0f, 1f));
        Vec3 eFwd = enemy.State.Rot.Rotate(new Vec3(0f, 0f, 1f));
        float aim = Dot(eFwd, toMe);
        if (aim < 0f)
            aim = 0f;
        float dist = (ePos - myPos).Length();
        float close = 1f - dist / PigRadarRange;
        if (close < 0f)
            close = 0f;
        float dmg = PrimaryWeapon(enemy.Class).Damage / _pigGun.Damage;
        float baseThreat = 0f;
        if (myBasePos is Vec3 bp)
        {
            float bd = (ePos - bp).Length();
            baseThreat = 1f - bd / PigBaseThreatRadius;
            if (baseThreat < 0f)
                baseThreat = 0f;
        }
        float bomberBonus = enemy.Class == FlightModel.ClassBomber ? PigThreatBomberBonus : 0f;
        return PigThreatAimWeight * aim
            + PigThreatCloseWeight * close
            + PigThreatDmgWeight * dmg
            + PigThreatBaseWeight * baseThreat
            + bomberBonus;
    }

    private uint? TeamBaseSector(byte team)
    {
        foreach (var b in World.Bases)
            if (b.Team == team && HasBay(b) && BaseIsAlive(b.Id))
                return b.SectorId;
        return null;
    }

    private bool EnemyBaseExists(byte team)
    {
        foreach (var b in World.Bases)
            if (b.Team != team && !IsOut(b.Team) && BaseIsAlive(b.Id))
                return true;
        return false;
    }

    private World.Gate? AlephTo(uint fromSector, uint destSector)
    {
        foreach (var a in World.Alephs)
            if (a.SectorId == fromSector && a.DestSectorId == destSector)
                return a;
        return null;
    }

    // Thin wrapper: delegates the steering geometry to the shared AutoSteer.SteerToPoint,
    // injecting the PIG's obstacle avoidance + turn gain. excludeBaseId (default 0 = none) skips
    // one base from the avoidance field — the pod-home leg flies INTO its own base door and must
    // not be steered off it.
    private ShipInputState PigSteerTo(
        ShipSim me,
        Vec3 myPos,
        Quat myRot,
        Vec3 point,
        float thrustWhenFacing,
        ulong excludeBaseId = 0
    ) =>
        AutoSteer.SteerToPoint(myPos, myRot, point, PigTurnGain, thrustWhenFacing, (p, d) =>
            AvoidObstacles(me.SectorId, p, d, excludeBaseId: excludeBaseId)
        );

    private const float PigSiegeFacing = 0.94f; // cos 20°
    private const float PigSiegeRange = 0.85f; // of the missile's range

    private ShipInputState PigAttackPoint(ShipSim me, Vec3 myPos, Quat myRot, Vec3 point, float radius, ulong baseLockId)
    {
        // Shared steering/standoff geometry (standoff = radius + PigStandoff, brake at
        // radius + PigStandoff * 0.6f). The shelled base itself is excluded from avoidance
        // (the standoff schedule owns its clearance); baseLockId = BaseLockFlag | baseId.
        ulong attackedBaseId = baseLockId == 0 ? 0 : baseLockId & ~GameContent.BaseLockFlag;
        ShipInputState input = AutoSteer.AttackPoint(myPos, myRot, point, radius, PigStandoff, PigTurnGain, (p, d) =>
            AvoidObstacles(me.SectorId, p, d, excludeBaseId: attackedBaseId)
        );

        float dist = (point - myPos).Length();

        // Guns no longer damage bases — holding primary fire on a base is a shoots-but-nothing-
        // happens look, so Firing is always false here. A hull whose missile mount CAN damage a
        // base (the siege torpedo) launches at it instead (Firing2): nose on it, as siege missiles hardly
        // steer, and well inside their range, as they coast first and the range doesn't count that.
        bool firing2 = false;
        ulong lockTargetId = 0;
        if (MissileMountFor(me) is (_, WeaponDef mw) && mw.CanDamageBase)
        {
            lockTargetId = baseLockId;
            bool facing =
                dist > 1e-3f && Dot(myRot.Rotate(new Vec3(0f, 0f, 1f)), (point - myPos) * (1f / dist)) >= PigSiegeFacing;
            firing2 = facing && me.Locked && (dist - radius) <= mw.LockRange * PigSiegeRange;
        }

        input.Firing = false;
        input.Firing2 = firing2;
        input.LockTargetId = lockTargetId;
        return input;
    }

    // Per-slot stable aiming competence in [0,1] (integer avalanche on PigId).
    private static float PigAimSkill(ulong pigId)
    {
        uint x = unchecked((uint)pigId * 2654435761u + 1013904223u);
        x ^= x >> 16;
        x *= 0x7feb352du;
        x ^= x >> 15;
        x *= 0x846ca68bu;
        x ^= x >> 16;
        return (x >> 8) * (1f / 16777216f);
    }

    // A slowly-wandering aim error (constant angle, bigger for worse pilots), perpendicular
    // to the line of sight.
    private Vec3 PigAimWobble(Vec3 los, ulong pigId, uint tick, float skill)
    {
        float angle = PigAimWobbleMaxRad * (1f - skill);
        if (angle <= 0f)
            return default;
        Vec3 f = NormalizeOr(los, new Vec3(0f, 0f, 1f));
        Vec3 right = NormalizeOr(Vec3.Cross(new Vec3(0f, 1f, 0f), f), new Vec3(1f, 0f, 0f));
        Vec3 up = Vec3.Cross(f, right);
        float reach = los.Length() * angle;
        float phase = tick * PigAimWobbleRate + pigId * 2.39996323f;
        float sx = MathF.Sin(phase);
        float sy = MathF.Sin(phase * 0.73f + 1.3f);
        return right * (sx * reach) + up * (sy * reach * 0.6f);
    }

    // ---- small server-only math helpers ----
    // Clamp1 / Dot / NormalizeOr are shared with AutoSteer.cs (MathUtil + Vec3, `using static`
    // above) — the PIG brain and the client-side steering must stay float-identical.
    private static float Clamp01(float v) => v < 0f ? 0f : (v > 1f ? 1f : v);

    private static Quat Conjugate(Quat q) => new(-q.X, -q.Y, -q.Z, q.W);

    private static Vec3 PerpendicularTo(Vec3 v)
    {
        Vec3 r = MathF.Abs(v.Y) < 0.99f ? new Vec3(0f, 1f, 0f) : new Vec3(1f, 0f, 0f);
        return NormalizeOr(Vec3.Cross(r, v), new Vec3(1f, 0f, 0f));
    }

    private static float SmallestPositiveF(float x, float y)
    {
        if (x > 0f && y > 0f)
            return MathF.Min(x, y);
        if (x > 0f)
            return x;
        return y;
    }
}
