using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;

namespace SimServer.Sim;

// Constructor drones (v37 base building): team-owned autonomous AI ships that raise forward bases on
// asteroids. Modeled on the miner (Simulation.Mining.cs) — bought from the docked Build tab bound to a
// station TYPE, launched from a garrison, and (F3-ordered to a compatible rock) they navigate there,
// align, sink into the rock, and — after the station's build time — the base appears fully constructed
// and the drone is consumed. Steering reuses AutoSteer; multi-hop cross-sector legs route NextGateTo.
// Unlike miners there is no offload/return loop: a constructor builds ONE base and is gone.
public sealed partial class Simulation
{
    // Build lifecycle. A constructor bought from the Build tab launches Idle (holding near its garrison)
    // until F3-ordered to a rock (ToRock). It then Aligns (nose-locked at the standoff shell for the
    // station's align-time-seconds), Approaches (creeps to surface CONTACT), Sinks (creeps on until
    // embedded below the surface — the build sphere emerges from the rock center only in this phase),
    // and Builds (station-keeps embedded for the station's build-time-seconds while the sphere envelops
    // the asteroid); on the build timer the base is created and the drone despawns.
    private enum ConstructorState : byte
    {
        Producing, // bought but not yet launched — being built at the garrison (no ship yet)
        Idle, // launched, no build order yet — holds station near the launch garrison
        ToRock, // en route to TargetRockId (cross-sector legs steer gate to gate)
        MoveTo, // commander move order: fly to MoveSector/MovePos and hold there
        Aligning, // at the rock's standoff shell, nose-locked, counting down the station's align time
        Approaching, // creeping (approach-speed) from the standoff shell until the hull touches the rock
        Sinking, // touching — creeping (sink-speed) until embedded; DISTANCE-gated, not timed
        Building, // embedded, station-keeping while the build sphere runs (build-time-seconds)

        // Queued MUST stay LAST so the byte values above match the wire (MsgConstructorState) — an
        // ordered item waiting for a build slot at its garrison (0% progress). PromoteQueuedBuilds
        // flips it to Producing (stamps PhaseStartTick) when the garrison drops below the parallel
        // limit. New value 8; older clients that only branch 0-7 fall through to their default arm.
        Queued,
    }

    // One slot per OWNED constructor. Like the miner slot it does not outlive destruction (repurchase
    // only). Bound to the station TYPE it will build at purchase time.
    private sealed class ConstructorSlot
    {
        public ulong ConstructorId; // stable per-slot ordinal, unique per match
        public byte Team;
        public ShipSim? Ship;
        public byte BuildStationTypeId; // the BaseTypeId this drone will raise (outpost = 1)

        // Not every order in this production queue is a base-builder. A MINER graduates into a MinerSlot when
        // it is done and never enters the launched states below (Idle/ToRock/…). A CARRIER or LAYER is a drone
        // of the DroneDef catalog (Simulation.Drones.cs). BuildStationTypeId is unused by both.
        public BuildProduct Product;
        public byte DroneIndex; // Carrier and Layer: the catalog entry it was bought as
        public CarrierErrand Carrier; // Carrier: what MoveTo is about (Simulation.Carriers.cs)
        public bool ProducesMiner => Product == BuildProduct.Miner;
        public uint ProductionTicks; // Producing duration for THIS slot (constructor production dwell, or a miner's order-time)
        public ConstructorState State;
        public ulong TargetRockId; // the rock it is ordered to build on (0 = none; other constructors avoid it)
        public ulong LaunchBaseId; // the garrison it launched from (relaunch/idle anchor)
        public uint PhaseStartTick; // tick the current Producing/Aligning/Sinking/Building phase began

        // Commander move order (MoveTo): fly to a sector-local point, or in through the aleph.
        public uint MoveSector;
        public Vec3 MovePos;
        public bool MoveFromEntry; // true = a sector order (enter via the gate) vs a literal waypoint
        public bool LayThere; // a layer: MovePos is where it lays its mine or tower
    }

    // Kill-switch mirroring MinersEnabled: false stops buys + the brain. Default ON.
    public volatile bool ConstructorsEnabled = true;

    // Phase timings/speeds are all YAML-authored now. PER-STATION (stations.yaml, streamed on the
    // catalog): align-time-seconds (Aligning dwell) + build-time-seconds (Building duration).
    // CONSTRUCTOR-WIDE (world.yaml `constructor:`, server-only): production dwell, the two creep
    // speeds (approach/sink), the standoff shell, the embed depth, and the sink backstop.
    private WorldConstructorTuning _constructor => World.Constructor;
    private const float ConstructorGateAlignRange = 200f;

    // Slack (world units) on the DISTANCE-gated Sinking -> Building transition: the creep commands
    // throttle 0 once inside the embed shell, so it settles a hair outside; the gate must tolerate that.
    private const float ConstructorEmbedSlack = 1.5f;

    // Once the hull touches the rock and starts embedding (Sinking), the descent is deliberately halved
    // (50%) vs the commanded sink speed, so the mesh eases into the surface — the beat where the client
    // plays the rock-spitting debris VFX — rather than dropping straight in at full creep.
    private const float ConstructorDescentSlow = 0.5f;

    // Per-station timed phases, resolved off the streamed catalog (authored in stations.yaml).
    private uint AlignTicksFor(byte stationType) =>
        SecondsToTicks(MathF.Max(0f, StationCatalogFor(stationType)?.AlignTimeSeconds ?? 5));

    private readonly List<ConstructorSlot> _constructors = [];
    private ulong _nextConstructorId = 1;

    // Rock ids whose STRUCTURAL despawn (asteroid list + spatial grid mutation) is deferred from the
    // completion tick to a vision-worker-quiescent boundary. The vision worker reads the rock grid
    // lock-free as "immutable", so mutating it mid-compute would race it — CommitPendingRockRemovals
    // drains this only when the worker is joined (fog on: the VisionStep join; fog off: no worker).
    private readonly List<(ulong id, bool broken)> _pendingRockRemovals = new();

    // Buy queue: (team, stationTypeId, launchBaseId). Drained under _qLock in DrainQueues.
    private readonly Queue<(byte Team, byte StationType, ulong LaunchBase)> _constructorBuyQueue = new();

    // Cancel-production queue: (team, constructorId). Drained under _qLock in DrainQueues.
    private readonly Queue<(byte Team, ulong ConstructorId)> _constructorCancelQueue = new();

    // Rocks that already carry (or are building) a base — no second base builds on them; miners /
    // constructors treat them as taken.
    private readonly HashSet<ulong> _rocksWithBase = new();

    // The last tick BuildConstructorBuilds saw at least one active build. Lets it keep emitting a
    // 0-count frame for a short grace window after builds end, so the client (lossy stream) reliably
    // learns of the drop and fades the build sphere out (instead of it sticking on the finished base).
    public uint LastConstructorBuildTick;

    // The first constructor model (BestHullOf picks the one that flies): lowest ClassId whose def is a constructor chassis, or -1 when the
    // content has none (construction then never activates).
    public int ConstructorClassId
    {
        get
        {
            int cls = -1;
            foreach (var kv in ShipDefs)
                if (kv.Value.IsConstructor && (cls < 0 || kv.Key < cls))
                    cls = kv.Key;
            return cls;
        }
    }

    // Team's constructor count: only the base-builders among the _constructors slots.
    public int ConstructorCount(byte team)
    {
        int n = 0;
        foreach (var c in _constructors)
            if (c.Team == team && c.Product == BuildProduct.Base)
                n++;
        return n;
    }

    // Items in a single garrison's build PIPELINE — every order (constructor OR miner) still Queued or
    // Producing at that garrison. A launched constructor / graduated miner has left the pipeline and is
    // NOT counted (it freed its slot). This is the per-garrison queue-depth gate (world.yaml
    // build.queue-limit) and the divisor the client mirrors for the Build-tab gray-out.
    public int BuildPipelineCountForBase(ulong launchBaseId)
    {
        int n = 0;
        foreach (var c in _constructors)
            if (
                c.LaunchBaseId == launchBaseId
                && (c.State == ConstructorState.Queued || c.State == ConstructorState.Producing)
            )
                n++;
        return n;
    }

    // Read-only slot view (sim thread only) for tests/diagnostics.
    public IReadOnlyList<(
        ulong Id,
        byte Team,
        ShipSim? Ship,
        byte StationType,
        ulong TargetRockId,
        string State
    )> ConstructorSlotsView()
    {
        var rows = new List<(ulong, byte, ShipSim?, byte, ulong, string)>(_constructors.Count);
        foreach (var c in _constructors)
            rows.Add((c.ConstructorId, c.Team, c.Ship, c.BuildStationTypeId, c.TargetRockId, c.State.ToString()));
        return rows;
    }

    public bool RockHasBase(ulong rockId) => _rocksWithBase.Contains(rockId);

    // Per-team constructor status for the Build tab (Protocol.BuildConstructorState → MsgConstructorState):
    // every owned constructor, producing or launched. StartTick/DurationTicks describe the current timed
    // phase (production, or align/sink/build) so the client animates a smooth bar; 0/0 for untimed states
    // (idle / en route / move). TargetId carries the rock (build orders) or sector (move orders) so the
    // client can name the destination. Id is the slot ordinal (what a cancel names); ShipId is the
    // LAUNCHED drone's ship id (0 while queued/producing), the only key that ties a rendered ship back
    // to the station type it carries — the F3 map labels a drone from it. Sim thread only.
    public IReadOnlyList<(
        ulong Id,
        byte Team,
        byte StationType,
        byte State,
        uint StartTick,
        uint DurationTicks,
        ulong TargetId,
        BuildProduct Product,
        ulong LaunchBaseId,
        ulong ShipId
    )> ConstructorStatesView()
    {
        var rows = new List<(ulong, byte, byte, byte, uint, uint, ulong, BuildProduct, ulong, ulong)>(_constructors.Count);
        foreach (var c in _constructors)
        {
            // Queued (and Idle) leave start/dur/target at 0 → the client renders an untimed note row
            // (no progress bar): a queued order reads 0% because it hasn't started counting down.
            uint start = 0,
                dur = 0;
            ulong target = 0;
            switch (c.State)
            {
                case ConstructorState.Producing:
                    start = c.PhaseStartTick;
                    dur = c.ProductionTicks;
                    break;
                case ConstructorState.ToRock:
                    target = c.TargetRockId;
                    break;
                case ConstructorState.MoveTo:
                    target = c.MoveSector;
                    break;
                case ConstructorState.Aligning:
                    start = c.PhaseStartTick;
                    dur = AlignTicksFor(c.BuildStationTypeId);
                    target = c.TargetRockId;
                    break;
                // Approaching/Sinking are DISTANCE-gated (creep legs), not timed — 0/0 like ToRock.
                case ConstructorState.Approaching:
                case ConstructorState.Sinking:
                    target = c.TargetRockId;
                    break;
                case ConstructorState.Building:
                    start = c.PhaseStartTick;
                    dur = BuildTicksFor(c.BuildStationTypeId);
                    target = c.TargetRockId;
                    break;
            }
            rows.Add(
                (
                    c.ConstructorId,
                    c.Team,
                    c.Product >= BuildProduct.Carrier ? c.DroneIndex : c.BuildStationTypeId,
                    (byte)c.State,
                    start,
                    dur,
                    target,
                    c.Product,
                    c.LaunchBaseId,
                    c.Ship?.ShipId ?? 0
                )
            );
        }
        return rows;
    }

    // Wire view for the build-sphere VFX stream (Protocol.BuildConstructorBuilds): one row per
    // constructor actively aligning/approaching/sinking/building on a rock. phase 0 = align/approach
    // (pre-contact — the client draws NO sphere), 1 = sink (the sphere emerges from the rock center),
    // 2 = build. Sink progress is the physical EMBED DEPTH fraction (surface contact -> embed shell),
    // so the sphere's emergence tracks the hull actually descending; align/build progress are their
    // phase timers. Sim thread only.
    public IReadOnlyList<(ulong ShipId, ulong RockId, byte Phase, float Progress, byte BaseTypeId)> ConstructorBuildsView()
    {
        var rows = new List<(ulong, ulong, byte, float, byte)>();
        foreach (var c in _constructors)
        {
            if (c.Ship is not ShipSim s || c.TargetRockId == 0)
                continue;
            byte phase;
            float progress;
            switch (c.State)
            {
                case ConstructorState.Aligning:
                {
                    uint span = AlignTicksFor(c.BuildStationTypeId);
                    phase = 0;
                    progress = span > 0 ? MathF.Min(1f, (Tick - c.PhaseStartTick) / (float)span) : 1f;
                    break;
                }
                case ConstructorState.Approaching:
                    phase = 0;
                    progress = 1f;
                    break; // aligned, still closing — no sphere yet
                case ConstructorState.Sinking:
                    phase = 1;
                    progress = ConstructorEmbedProgress(s, c.TargetRockId);
                    break;
                case ConstructorState.Building:
                {
                    uint span = BuildTicksFor(c.BuildStationTypeId);
                    phase = 2;
                    progress = span > 0 ? MathF.Min(1f, (Tick - c.PhaseStartTick) / (float)span) : 1f;
                    break;
                }
                default:
                    continue; // Idle/ToRock/MoveTo: no build sphere yet
            }
            rows.Add((s.ShipId, c.TargetRockId, phase, progress, c.BuildStationTypeId));
        }
        return rows;
    }

    // Fraction of the embed descent completed: 0 at surface contact, 1 at the embed shell. Drives the
    // sink-phase sphere so its growth tracks the hull's real depth (a vanished rock reads as done).
    private float ConstructorEmbedProgress(ShipSim s, ulong rockId)
    {
        if (World.RockById(rockId) is not World.Rock rock)
            return 1f;
        float rockR = World.RockCurrentRadius(rock.Id);
        float touch = rockR + World.ShipRadius;
        float embed = ConstructorEmbedShell(rockR);
        float span = touch - embed;
        if (span <= 1e-3f)
            return 1f;
        float dist = (s.State.Pos - rock.Pos).Length();
        return Math.Clamp((touch - dist) / span, 0f, 1f);
    }

    // The stop shell of the embed creep: the drone's center rests this far from the rock center,
    // SinkDepthFrac of the radius below the surface (floored so a tiny rock still leaves a shell).
    private float ConstructorEmbedShell(float rockR) => MathF.Max(2f, rockR * (1f - _constructor.SinkDepthFrac));

    // ---- Purchase (thread-safe enqueue; applied on the sim thread in DrainQueues) ----

    public void EnqueueConstructorBuy(byte team, byte stationType, ulong launchBaseId)
    {
        lock (_qLock)
            _constructorBuyQueue.Enqueue((team, stationType, launchBaseId));
    }

    // Commander cancels a still-producing constructor (refund). Thread-safe enqueue; applied on the
    // sim thread in DrainConstructorQueues (mirror of the buy path).
    public void EnqueueConstructorCancel(byte team, ulong constructorId)
    {
        lock (_qLock)
            _constructorCancelQueue.Enqueue((team, constructorId));
    }

    // Called from DrainQueues (already under _qLock, sim thread).
    private void DrainConstructorQueues(uint tick)
    {
        while (_constructorBuyQueue.Count > 0)
        {
            var (team, stationType, launchBase) = _constructorBuyQueue.Dequeue();
            TryBuyConstructor(team, stationType, launchBase, tick);
        }
        DrainDroneBuys();
        while (_constructorCancelQueue.Count > 0)
        {
            var (team, id) = _constructorCancelQueue.Dequeue();
            CancelConstructorProduction(team, id);
        }
        // New orders enter Queued; promote up to the parallel limit now so a buy with a free slot
        // starts building the same tick (the 5 Hz brain also promotes when a slot later frees).
        PromoteQueuedBuilds(tick);
    }

    // Per-garrison build scheduler: for each launch base, promote its QUEUED orders (in list order =
    // purchase order) to Producing until the base has world.Build.parallel-limit items actively
    // building. A launched constructor / graduated miner is already gone from the pipeline, so its
    // slot frees automatically. Cheap (the constructor list is small); runs after each drain and each
    // brain tick.
    private void PromoteQueuedBuilds(uint tick)
    {
        int parallel = Math.Max(1, World.Build.ParallelLimit);
        // Count items already building per garrison.
        Dictionary<ulong, int> active = new();
        foreach (var c in _constructors)
            if (c.State == ConstructorState.Producing)
                active[c.LaunchBaseId] = active.GetValueOrDefault(c.LaunchBaseId) + 1;
        foreach (var c in _constructors)
        {
            if (c.State != ConstructorState.Queued)
                continue;
            int a = active.GetValueOrDefault(c.LaunchBaseId);
            if (a >= parallel)
                continue;
            c.State = ConstructorState.Producing;
            c.PhaseStartTick = tick;
            active[c.LaunchBaseId] = a + 1;
            Events.ConstructorChanged = true;
            if (c.ProducesMiner)
                Events.TeamStateChanged = true; // miner producers ride the MsgTeamState "X / N" tail
        }
    }

    private void TryBuyConstructor(byte team, byte stationType, ulong launchBaseId, uint tick)
    {
        void Notice(string t) => Events.ConstructorNotices.Add((team, t));
        if (!ConstructorsEnabled)
        {
            Notice("Construction is disabled on this server.");
            return;
        }
        if (!InPlay(team))
        {
            Notice("Constructors can only be bought during a match.");
            return;
        }
        int cls = ConstructorClassId;
        if (cls < 0)
        {
            Notice("This server's content has no constructor hull.");
            return;
        }
        // The station this constructor will build (catalog entry carries price + gating + build time).
        StationCatalogDef? station = StationCatalogFor(stationType);
        if (station is null || station.BaseTypeId < 0)
        {
            Notice("No such buildable station.");
            return;
        }
        // Only constructor-buildable stations (with a build-on-rock-class) may be ordered. Upgrade-tier
        // bases (garrison-str/supremacy-adv/shipyard-dry) carry no rock class — they are reached only by
        // researching their upgrade dev, never built directly (v39).
        if (station.BuildRockClass == 255)
        {
            Notice($"{station.Name} isn't constructor-buildable.");
            return;
        }
        if (!World.TeamStates.TryGetValue(team, out var ts))
            return;
        // Rock-discovery gate: a constructor base is only orderable once this team's fog of war has
        // revealed at least one asteroid of its build class (mask maintained in Simulation.Vision's
        // DiscoverRockClass). Fog OFF bypasses (ResetVision also stamps the mask 0xFF then — belt
        // and suspenders). Uniform over every buildable station: Regolith unlocks on the garrison's
        // first vision apply, so in practice this bites only the rare-class tech bases.
        if (FogEnabled && (ts.DiscoveredRockClasses & (byte)(1 << station.BuildRockClass)) == 0)
        {
            Notice($"No {RockClassName(station.BuildRockClass)} asteroid discovered — scout one first.");
            return;
        }
        if (!StationAvailableTo(ts, station))
        {
            Notice($"{station.Name} is locked for your team.");
            return;
        }
        if (ts.Credits < station.Price)
        {
            Notice($"Not enough credits for a {station.Name} ({station.Price}).");
            return;
        }
        World.BaseSite? garrison = ResolveConstructorLaunchBase(team, launchBaseId);
        if (garrison is not World.BaseSite gb)
        {
            Notice("No station to launch a constructor from.");
            return;
        }
        // Per-garrison build-queue depth (world.yaml build.queue-limit): constructors AND miners share
        // this garrison's pipeline. When it's full the Build tab is locked client-side too.
        if (BuildPipelineCountForBase(gb.Id) >= World.Build.QueueLimit)
        {
            Notice($"This garrison's build queue is full ({World.Build.QueueLimit}).");
            return;
        }
        // Charge the STATION price (the constructor is the delivery mechanism; the hull itself is free).
        ts.Credits -= station.Price;
        Events.TeamStateChanged = true;
        NewConstructorSlot(team, stationType, gb.Id, tick);
        Notice(
            $"Constructor building {station.Name} purchased — order it to a {RockClassName(station.BuildRockClass)} asteroid."
        );
    }

    // A purchase creates the slot QUEUED (no ship yet). PromoteQueuedBuilds (run right after the buy
    // drains) flips it to Producing the same tick if this garrison is below its parallel limit,
    // otherwise it waits its turn. Once Producing, the brain launches the drone when the production
    // timer elapses (ConstructorProductionSeconds); throughout, the Build tab shows a progress/queue
    // bar and the commander may cancel for a refund.
    private void NewConstructorSlot(byte team, byte stationType, ulong launchBaseId, uint tick)
    {
        var slot = new ConstructorSlot
        {
            ConstructorId = _nextConstructorId++,
            Team = team,
            BuildStationTypeId = stationType,
            LaunchBaseId = launchBaseId,
            State = ConstructorState.Queued,
            ProductionTicks = SecondsToTicks(_constructor.ProductionSeconds),
        };
        _constructors.Add(slot);
        Events.ConstructorChanged = true;
    }

    // A MINER order enters the SAME per-garrison pipeline as a constructor (Simulation.Mining.TryBuyMiner
    // routes here): a Queued slot with the miner's per-hull order-time and the garrison it was ordered
    // at (launchBaseId), shown in the Build-tab roster with a progress/queue bar + cancel. When it
    // reaches the front of the queue PromoteQueuedBuilds starts it (Producing); on completion the brain
    // graduates it into a MinerSlot (NewMinerSlot).
    private void NewMinerProductionSlot(byte team, uint tick, uint orderTicks, ulong launchBaseId)
    {
        _constructors.Add(
            new ConstructorSlot
            {
                ConstructorId = _nextConstructorId++,
                Team = team,
                Product = BuildProduct.Miner,
                ProductionTicks = orderTicks,
                LaunchBaseId = launchBaseId,
                State = ConstructorState.Queued,
            }
        );
        Events.ConstructorChanged = true;
        Events.TeamStateChanged = true; // producing/queued miners count toward MinerCount → restream the "X / N" tail
    }

    // Commander cancel of a not-yet-launched order (Queued or still Producing): refund the price and
    // drop the slot. A drone that has already launched is managed by F3 orders, not this.
    public bool CancelConstructorProduction(byte team, ulong constructorId)
    {
        for (int i = 0; i < _constructors.Count; i++)
        {
            var slot = _constructors[i];
            if (
                slot.Team != team
                || slot.ConstructorId != constructorId
                || slot.State is not (ConstructorState.Producing or ConstructorState.Queued)
            )
                continue;
            // Refund what was charged: a miner order paid the miner hull cost; a constructor paid the
            // station price. Both were deducted at buy time (TryReserveSpawn / ts.Credits -= price).
            int refund =
                DroneOf(slot) is { } drone ? drone.Price
                : slot.ProducesMiner ? (ShipDefs.TryGetValue((byte)MinerClassId, out var md) ? md.Cost : 0)
                : StationCatalogFor(slot.BuildStationTypeId)?.Price ?? 0;
            if (World.TeamStates.TryGetValue(team, out var ts))
            {
                ts.Credits += refund;
                Events.TeamStateChanged = true;
            }
            _constructors.RemoveAt(i);
            Events.ConstructorChanged = true;
            string what = DroneOf(slot)?.Name
                ?? (slot.ProducesMiner ? "Miner" : StationCatalogFor(slot.BuildStationTypeId)?.Name ?? "Constructor");
            Events.ConstructorNotices.Add((team, $"{what} production cancelled — refunded."));
            return true;
        }
        return false;
    }

    private void SpawnConstructor(ConstructorSlot slot, uint tick)
    {
        int first = ConstructorClassId;
        if (first < 0)
            return;
        World.BaseSite? at = TeamHoldsBase(slot.Team, slot.LaunchBaseId)
            ? World.BaseById(slot.LaunchBaseId)
            : ResolveConstructorLaunchBase(slot.Team, 0);
        LaunchSlotShip(slot, BestHullOf(slot.Team, (byte)first), at, tick);
    }

    // Put the drone of a finished order into space at `at`.
    private void LaunchSlotShip(ConstructorSlot slot, byte cls, World.BaseSite? at, uint tick)
    {
        var s = new ShipSim
        {
            ShipId = _nextShipId++,
            OwnerClientId = -1,
            Team = slot.Team,
            Class = cls,
            Kind = ShipKind.Constructor,
            Alive = true,
        };
        PlaceAtBase(s, World.ShipRadius + 6f, tick, at);
        // The class's DefaultEquipment (no hangar, no tier migration): flight stats + signature bias.
        // Drones launch with an empty shield pool that regenerates (MiningTest §29 relies on it) and
        // with the hull's (empty) pools — they fly no guns.
        ApplyEquipment(s, null);
        s.State.Mass = s.Stats.Mass;
        s.Health = HullFor(s);
        FillPools(s);
        _ships[s.ShipId] = s;
        _order.Add(s);
        slot.Ship = s;
    }

    // ---- Match lifecycle ----

    public void DespawnAllConstructors()
    {
        foreach (var c in _constructors)
            if (c.Ship is ShipSim s)
            {
                _ships.Remove(s.ShipId);
                _order.Remove(s);
            }
        _constructors.Clear();
        _nextConstructorId = 1;
        _rocksWithBase.Clear();
        _pendingRockRemovals.Clear();
        _rockDamage.Clear();
    }

    // The base type this ship is on its way to build, or AlertMessage.NoBase.
    public byte BuildsBaseType(ShipSim ship) =>
        _constructors.Find(c => ReferenceEquals(c.Ship, ship) && c.Product == BuildProduct.Base)?.BuildStationTypeId
        ?? AlertMessage.NoBase;

    // `to` = the one pilot it is for, null = the whole side.
    private void Speak(byte team, SpokenLine line, byte about = 0, int? to = null) =>
        Events.Spoken.Add((team, to, new SpokenMessage { Line = (byte)line, About = about }));

    private void KillConstructor(ShipSim s, uint tick)
    {
        _toRemove.Add(s); // GoneDestroyed → clients play the death blast
        for (int i = 0; i < _constructors.Count; i++)
            if (ReferenceEquals(_constructors[i].Ship, s))
            {
                string name = DroneOf(_constructors[i])?.Name ?? "Constructor";
                Events.ConstructorNotices.Add((s.Team, $"{name} destroyed."));
                Alerts.ConstructorLost(s, name);
                _constructors.RemoveAt(i);
                Events.ConstructorChanged = true;
                break;
            }
    }

    // ---- Brain (5 Hz): phase timers + build completion ----

    private void ConstructorBrainStep(uint tick)
    {
        if (!ConstructorsEnabled || (tick % PigBrainEvery) != 0)
            return;
        for (int i = _constructors.Count - 1; i >= 0; i--)
        {
            var slot = _constructors[i];

            // Producing: no ship yet. When the production timer elapses, launch the unit. A miner order
            // GRADUATES out of the constructor system into a MinerSlot (autonomous, F3-optional); a
            // constructor launches from the garrison and starts holding station near it.
            if (slot.State == ConstructorState.Producing)
            {
                if (tick - slot.PhaseStartTick >= slot.ProductionTicks)
                {
                    if (slot.ProducesMiner)
                    {
                        _constructors.RemoveAt(i);
                        NewMinerSlot(slot.Team, tick); // launches on the next brain tick like a seed miner
                        Events.ConstructorChanged = true;
                        Events.MinerNotices.Add(
                            (slot.Team, $"Miner ready ({MinerCount(slot.Team)}/{_mining.MaxMinersPerTeam}).")
                        );
                        Speak(slot.Team, SpokenLine.MinerReady);
                        continue;
                    }
                    if (DroneOf(slot) is { } drone)
                    {
                        LaunchDrone(slot, drone, tick);
                        continue;
                    }
                    SpawnConstructor(slot, tick);
                    slot.State = ConstructorState.Idle;
                    Events.ConstructorChanged = true;
                    StationCatalogDef? st = StationCatalogFor(slot.BuildStationTypeId);
                    Events.ConstructorNotices.Add(
                        (
                            slot.Team,
                            $"Constructor for {st?.Name ?? "a base"} launched — order it to a {RockClassName(st?.BuildRockClass ?? 255)} asteroid."
                        )
                    );
                    Speak(slot.Team, SpokenLine.ConstructorWantsRock, st?.BuildRockClass ?? SpokenMessage.AnyRock);
                }
                continue;
            }

            if (slot.Ship is not ShipSim s || !s.Alive)
                continue;

            switch (slot.State)
            {
                case ConstructorState.ToRock:
                case ConstructorState.Aligning:
                case ConstructorState.Approaching:
                case ConstructorState.Sinking:
                {
                    // Lost the target (depleted-into-nothing / occupied by another build) any time
                    // before the build sphere claims it: give up back to Idle. Building instead rides
                    // its timer out (CompleteConstruction retires the drone if the rock vanished).
                    if (World.RockById(slot.TargetRockId) is null || _rocksWithBase.Contains(slot.TargetRockId))
                    {
                        Events.ConstructorNotices.Add(
                            (slot.Team, "Constructor's build site is gone — order it to another asteroid.")
                        );
                        Speak(slot.Team, SpokenLine.ConstructorNoSite);
                        slot.TargetRockId = 0;
                        slot.State = ConstructorState.Idle;
                        // Idle holds HERE (see ConstructorExecute) — never a trek back to the garrison.
                        slot.MoveSector = s.SectorId;
                        slot.MovePos = s.State.Pos;
                        Events.ConstructorChanged = true;
                        break;
                    }
                    // Aligning is the only TIMED pre-build phase (the station's align-time-seconds);
                    // ToRock->Aligning, Approaching->Sinking, and Sinking->Building are DISTANCE-gated
                    // in ConstructorExecute (30 Hz). The sink backstop lives there too (same method
                    // that would stall).
                    if (
                        slot.State == ConstructorState.Aligning
                        && tick - slot.PhaseStartTick >= AlignTicksFor(slot.BuildStationTypeId)
                    )
                    {
                        slot.State = ConstructorState.Approaching;
                        slot.PhaseStartTick = tick;
                        Events.ConstructorChanged = true;
                    }
                    break;
                }
                case ConstructorState.MoveTo:
                    if (slot.LayThere)
                        TryLay(slot, s, tick);
                    break;
                case ConstructorState.Building:
                    if (tick - slot.PhaseStartTick >= BuildTicksFor(slot.BuildStationTypeId))
                        CompleteConstruction(slot, tick);
                    break;
            }
        }
        // A launch/graduation/retire above may have freed a build slot — pull the next queued order
        // for that garrison into Producing.
        PromoteQueuedBuilds(tick);
    }

    // The base appears fully constructed at the rock; the drone is consumed; the team gains the
    // station's granted techs/caps and the unlock set re-resolves mid-match.
    private void CompleteConstruction(ConstructorSlot slot, uint tick)
    {
        if (World.RockById(slot.TargetRockId) is not World.Rock rock)
        {
            // Rock vanished mid-build — refund nothing; just retire the drone.
            RetireConstructor(slot);
            return;
        }
        // A teleport receiver lies on its side, its dish facing a random way in the sector's plane.
        Quat? turn =
            StationClassOfBaseType(slot.BuildStationTypeId) == (byte)StationClassId.Ripcord
                ? World.SideFacing(MinefieldLayout.Hash01(rock.Id ^ ((ulong)tick << 32), World.Seed))
                : null;
        ulong baseId = World.CreateBase(slot.Team, slot.BuildStationTypeId, rock.SectorId, rock.Pos, turn);
        // The base consumes the asteroid: despawn the rock so nothing remains under/around the finished
        // base (the build sphere, at full envelop + opaque, hides the swap; the client fades the rock
        // out under it — see World.RemoveRock / MsgRockGone). The STRUCTURAL removal mutates the rock
        // grid, which the vision worker reads lock-free as immutable — so we QUEUE it and commit at a
        // worker-quiescent boundary (CommitPendingRockRemovals). rock.Pos was already read for CreateBase.
        _pendingRockRemovals.Add((slot.TargetRockId, false));
        // Grant the station's techs/capabilities to the team and re-resolve unlocks (mid-match), then
        // reveal the new base to the owning team so it appears immediately (enemies discover it by fog).
        GrantStationUnlocks(slot.Team, slot.BuildStationTypeId);
        // Station upgrades (v39), `all` scope: a base built AFTER its team already completed an
        // all-scope upgrade dev spawns pre-upgraded. (No slice content uses `all` — the authored
        // upgrade devs are all `single` — but the path is here so `all` behaves as documented.)
        MaybePreUpgradeSpawnedBase(slot.Team, baseId, slot.BuildStationTypeId);
        RevealBaseToTeam(slot.Team, baseId);
        Events.BasesCreated.Add(baseId);
        Events.BasesChanged = true;
        StationCatalogDef? st = StationCatalogFor(slot.BuildStationTypeId);
        Events.ConstructorNotices.Add((slot.Team, $"{st?.Name ?? "Base"} constructed."));
        Speak(slot.Team, SpokenLine.BaseBuilt, slot.BuildStationTypeId);
        RetireConstructor(slot);
        SettleMatch(World.Bases.Count - 1, null, tick);
    }

    // Commit deferred rock despawns (World.RemoveRock mutates the asteroid list + grid). MUST be called
    // only when the vision worker is joined/idle: fog on → from VisionStep right after the join; fog off
    // → any time in Step (no worker). World.RemoveRock stamps RocksRemovedThisStep for the hub's
    // MsgRockGone. A queued id whose rock already vanished (mined out) is a harmless no-op.
    private void CommitPendingRockRemovals()
    {
        if (_pendingRockRemovals.Count == 0)
            return;
        foreach (var (id, broken) in _pendingRockRemovals)
            World.RemoveRock(id, broken);
        _pendingRockRemovals.Clear();
    }

    private void RetireConstructor(ConstructorSlot slot)
    {
        if (slot.Ship is ShipSim s)
            RemoveShipNow(s, GoneClean); // used up, not shot down
        _constructors.Remove(slot);
        Events.ConstructorChanged = true;
    }

    // ---- Steering (30 Hz, via InputFor). Synthesized inputs never fire. ----

    private float ConstructorHoldDistance(float rockR) => MathF.Max(rockR * 1.1f, rockR + World.ShipRadius + 6f);

    private ConstructorSlot? ConstructorSlotFor(ShipSim s)
    {
        foreach (var c in _constructors)
            if (ReferenceEquals(c.Ship, s))
                return c;
        return null;
    }

    // The rock this constructor is currently embedding into (aligning/sinking/building), so asteroid
    // collision resolution can ignore that single rock and let the drone rest inside it. 0 = none (the
    // drone still bounces off every OTHER asteroid normally). Sim thread only.
    private ulong ConstructorEmbeddedRock(ShipSim s)
    {
        // Approaching is included: the phase ENDS by touching the rock, and the contact resolver must
        // not bounce the drone off at that boundary before the 30 Hz state flip lands.
        if (
            ConstructorSlotFor(s) is ConstructorSlot slot
            && slot.State
                is ConstructorState.Aligning
                    or ConstructorState.Approaching
                    or ConstructorState.Sinking
                    or ConstructorState.Building
        )
            return slot.TargetRockId;
        return 0;
    }

    // The current SOLID radius (world units) of a constructor's build sphere, or 0 when it has none this
    // tick. Only the BUILDING phase grows the shell PAST the asteroid (Collide.BuildSphereRadius, which the
    // client draws with too). The earlier phases keep the sphere inside the still-solid rock, which already
    // bounces ships, so they need no separate barrier.
    private float ConstructorBuildSphereRadius(ConstructorSlot slot)
    {
        if (slot.State != ConstructorState.Building)
            return 0f;
        if (World.RockById(slot.TargetRockId) is not World.Rock rock)
            return 0f;
        float rockR = MathF.Max(2f, World.RockCurrentRadius(rock.Id));
        uint span = BuildTicksFor(slot.BuildStationTypeId);
        float progress = span > 0 ? MathF.Min(1f, (Tick - slot.PhaseStartTick) / (float)span) : 1f;
        return Collide.BuildSphereRadius(rockR, World.BaseReachOf(slot.BuildStationTypeId), progress);
    }

    // Bounce a ship off every active build sphere in its sector (the solid, growing construction shell),
    // EXCEPT the constructor raising that base — it lives embedded at the centre and must not be shoved
    // out. Called per ship from the collision pass, right after the asteroid bounces: the rock underneath
    // is still solid (removed only on completion), so this only adds the outward shell between the rock
    // surface and the eventual base, closing the gap a ship could otherwise fly through into the site.
    private void ResolveBuildSphereCollisions(ShipSim s)
    {
        for (int i = 0; i < _constructors.Count; i++)
        {
            var c = _constructors[i];
            if (ReferenceEquals(c.Ship, s))
                continue; // the builder embeds inside its own sphere
            float r = ConstructorBuildSphereRadius(c);
            if (r <= 0f)
                continue;
            if (World.RockById(c.TargetRockId) is World.Rock rock && rock.SectorId == s.SectorId)
                ResolveStaticCollision(s, rock.Pos, r);
        }
    }

    private ShipInputState ConstructorExecute(ShipSim s, uint tick)
    {
        var slot = ConstructorSlotFor(s);
        if (slot is null)
            return default; // being torn down this step

        Vec3 myPos = s.State.Pos;
        Quat myRot = s.State.Rot;
        var stats = s.Stats;
        // Rocks (minus the claimed build rock) + base hulls (see AvoidObstacles). avoidBaseId is set
        // by the Idle keep-station leg so the drone doesn't wander off its own station anchor.
        ulong avoidBaseId = 0;
        Vec3 Avoid(Vec3 p, Vec3 d) => AvoidObstacles(s.SectorId, p, d, slot.TargetRockId, avoidBaseId);

        // (ApBrakeMargin is world.yaml-authored now — `ai.brake-margin` — so it can no longer be a
        // default parameter value. No caller ever overrode it; it reads the resolved knob directly.)
        ShipInputState Approach(Vec3 point, float stopDistance) =>
            AutoSteer.ApproachPoint(
                myPos,
                myRot,
                s.State.Vel,
                point,
                stopDistance,
                stats.MaxSpeed,
                AccelNow(s),
                stats.BackMult,
                PigTurnGain,
                ApBrakeMargin,
                Avoid
            );

        bool CrossSector(uint destSector, out ShipInputState input)
        {
            input = default;
            if (destSector == s.SectorId)
                return false;
            if (UtilityRipcord(s, destSector, tick, out input))
                return true;
            if (RoutesFor(s.Team).NextGateTo(s.SectorId, destSector) is World.Gate gate)
                input = AlignGated(AutoSteer.SteerToPoint(myPos, myRot, gate.Pos, PigTurnGain, 1f, Avoid), gate.Pos);
            return true;
        }

        ShipInputState AlignGated(ShipInputState input, Vec3 target)
        {
            Vec3 to = target - myPos;
            float d = to.Length();
            if (d < ConstructorGateAlignRange && d > 1e-4f && s.State.Vel.LengthSquared() > 12f * 12f)
            {
                Vec3 fwd = myRot.Rotate(new Vec3(0f, 0f, 1f));
                float facing = (to.X * fwd.X + to.Y * fwd.Y + to.Z * fwd.Z) / d;
                if (facing < 0.985f)
                    input.Thrust = 0f;
            }
            return input;
        }

        // Nose-lock the rock center with a hard brake (throttle 0) — the aim used through align/build.
        ShipInputState FaceRock(Vec3 rockCenter) =>
            AutoSteer.FaceAndRoll(myPos, myRot, rockCenter, myRot.Rotate(new Vec3(0f, 1f, 0f)), PigTurnGain, 0f, 0f);

        // Slow-motion creep at a COMMANDED speed (the YAML approach/sink knobs): the flight model's
        // throttle commands a forward speed as a fraction of the hull max, so throttle = speed/max
        // paces the leg directly (ApproachPoint is bang-bang 0/1 throttle — useless for a slow beat).
        // Clamped after SteerToPoint so its 0.2 not-yet-facing idle can never outrun the creep. Inside
        // `stopShell`, hold: nose on the rock, throttle 0 (drag rests the drone within a unit or two).
        ShipInputState Creep(Vec3 rockCenter, float speed, float stopShell)
        {
            if ((myPos - rockCenter).Length() <= stopShell)
                return FaceRock(rockCenter);
            float throttle = Math.Clamp(speed / MathF.Max(1f, stats.MaxSpeed), 0.01f, 1f);
            var input = AutoSteer.SteerToPoint(myPos, myRot, rockCenter, PigTurnGain, throttle, Avoid);
            input.Thrust = MathF.Min(input.Thrust, throttle);
            return input;
        }

        switch (slot.State)
        {
            case ConstructorState.Idle:
            {
                // In the garrison's own sector: hold near the launch garrison until ordered.
                if (World.BaseById(slot.LaunchBaseId) is World.BaseSite gb && gb.SectorId == s.SectorId)
                {
                    avoidBaseId = gb.Id; // the station anchor — the stop shell already clears the hull
                    return Approach(gb.Pos, World.BaseRadiusOf(gb.BaseTypeId) + 120f);
                }
                // Anywhere else (order cleared / build site lost mid-mission, or the garrison is
                // gone): SIT IDLE where it is — never trek home across the map, which read as the
                // drone abandoning its ordered sector and "turning back". Anchor once at the spot
                // it went idle so it station-keeps instead of drifting.
                if (slot.MoveSector != s.SectorId)
                {
                    slot.MoveSector = s.SectorId;
                    slot.MovePos = myPos;
                }
                return Approach(slot.MovePos, World.ShipRadius + 6f);
            }
            case ConstructorState.ToRock:
            {
                if (World.RockById(slot.TargetRockId) is not World.Rock rock)
                    return default; // brain retires it on its next tick
                if (CrossSector(rock.SectorId, out var xin))
                    return xin;
                float rockR = World.RockCurrentRadius(rock.Id);
                var input = Approach(rock.Pos, ConstructorHoldDistance(rockR));
                float reach = rockR + _constructor.Standoff + World.ShipRadius;
                if ((myPos - rock.Pos).LengthSquared() <= reach * reach)
                {
                    slot.State = ConstructorState.Aligning;
                    slot.PhaseStartTick = tick;
                    Events.ConstructorChanged = true;
                }
                return input;
            }
            case ConstructorState.MoveTo:
            {
                // Commander move order: cross to the target sector, then hold at the waypoint. A sector
                // order (MoveFromEntry) enters through the aleph and anchors wherever it arrives — never
                // a run at the sector center (mirrors the miner's ProspectFromEntry).
                if (CrossSector(slot.MoveSector, out var xin))
                    return xin;
                if (slot.MoveFromEntry)
                {
                    slot.MovePos = myPos;
                    slot.MoveFromEntry = false;
                }
                // Turn first, like at a gate: with the throttle open it could circle the point for good.
                return AlignGated(Approach(slot.MovePos, World.ShipRadius + 6f), slot.MovePos);
            }
            case ConstructorState.Aligning:
            {
                // Phase 1 (user-facing): hold at the standoff shell, nose-locked, for the station's
                // align-time-seconds (the brain advances the timer).
                if (World.RockById(slot.TargetRockId) is not World.Rock rock || rock.SectorId != s.SectorId)
                    return default;
                return FaceRock(rock.Pos);
            }
            case ConstructorState.Approaching:
            {
                // Phase 2: creep from the standoff shell until the hull TOUCHES the rock (meshes
                // intersect). Distance-gated — flip to Sinking exactly at surface contact, so the
                // build sphere (a Sinking/Building visual) can never appear during the approach.
                if (World.RockById(slot.TargetRockId) is not World.Rock rock || rock.SectorId != s.SectorId)
                    return default;
                float rockR = World.RockCurrentRadius(rock.Id);
                float touch = rockR + World.ShipRadius;
                if ((myPos - rock.Pos).LengthSquared() <= touch * touch)
                {
                    slot.State = ConstructorState.Sinking;
                    slot.PhaseStartTick = tick;
                    Events.ConstructorChanged = true;
                }
                return Creep(rock.Pos, _constructor.ApproachSpeed, ConstructorEmbedShell(rockR));
            }
            case ConstructorState.Sinking:
            {
                // Phase 3: touching — keep creeping (sink speed) until embedded SinkDepthFrac below
                // the surface, then start the build. Distance-gated with a stall backstop; collision
                // with this one rock is skipped (ConstructorEmbeddedRock) so nothing shoves it back out.
                if (World.RockById(slot.TargetRockId) is not World.Rock rock || rock.SectorId != s.SectorId)
                    return default;
                float rockR = World.RockCurrentRadius(rock.Id);
                float embed = ConstructorEmbedShell(rockR);
                bool arrived =
                    (myPos - rock.Pos).LengthSquared() <= (embed + ConstructorEmbedSlack) * (embed + ConstructorEmbedSlack);
                bool stalled = tick - slot.PhaseStartTick >= SecondsToTicks(_constructor.SinkBackstopSeconds);
                if (arrived || stalled)
                {
                    slot.State = ConstructorState.Building;
                    slot.PhaseStartTick = tick;
                    Events.ConstructorChanged = true;
                    // Claim the rock the moment the build sphere takes over, so nothing else builds here.
                    _rocksWithBase.Add(slot.TargetRockId);
                }
                return Creep(rock.Pos, _constructor.SinkSpeed * ConstructorDescentSlow, embed);
            }
            default: // Building — hold embedded (nose on the rock, throttle 0; Creep keeps a drifted
            { // drone burrowing back to depth) while the build timer runs.
                if (World.RockById(slot.TargetRockId) is not World.Rock rock || rock.SectorId != s.SectorId)
                    return default;
                return Creep(rock.Pos, _constructor.SinkSpeed, ConstructorEmbedShell(World.RockCurrentRadius(rock.Id)));
            }
        }
    }

    // ---- Orders (called from Simulation.Orders.cs when the subject is a constructor) ----

    // Commander orders for a launched constructor. A Rock order builds on that rock (if compatible); a
    // Point/Sector order flies the drone there and holds (like a miner move); Base/ship are refused.
    // Clear cancels back to Idle. An in-progress build (Sinking/Building) is committed and won't divert.
    private void ApplyConstructorCommandOrder(
        int cid,
        string issuer,
        byte team,
        ConstructorSlot slot,
        byte targetKind,
        ulong targetId,
        uint sector,
        Vec3 pos
    )
    {
        void Notice(string t) => Events.OrderNotices.Add((cid, t));
        void Refuse(string t)
        {
            Notice(t);
            Speak(team, SpokenLine.DroneCannot, to: cid);
        }

        if (DroneOf(slot) is { Product: BuildProduct.Layer } layer)
        {
            Notice(ApplyLayerOrder(slot, layer, targetKind, sector, pos));
            bool goes = targetKind is OrderTargetPoint or OrderTargetSector && SectorKnown(sector);
            Speak(team, goes ? SpokenLine.DroneOnItsWay : SpokenLine.DroneCannot, to: cid);
            return;
        }

        // Once the sphere phase has begun the drone is committed to that asteroid.
        if (slot.State is ConstructorState.Sinking or ConstructorState.Building)
        {
            Refuse("That constructor is committed to a build.");
            return;
        }

        switch (targetKind)
        {
            case OrderTargetPoint:
            {
                if (!SectorKnown(sector))
                {
                    Notice("No such sector.");
                    return;
                }
                slot.TargetRockId = 0;
                slot.MoveSector = sector;
                slot.MovePos = pos;
                slot.MoveFromEntry = false;
                slot.State = ConstructorState.MoveTo;
                Events.ConstructorChanged = true;
                Notice($"Constructor moving to {World.SectorName(sector)}.");
                Speak(team, SpokenLine.DroneOnItsWay, to: cid);
                return;
            }
            case OrderTargetSector:
            {
                if (!SectorKnown(sector))
                {
                    Notice("No such sector.");
                    return;
                }
                slot.TargetRockId = 0;
                slot.MoveSector = sector;
                slot.MovePos = default;
                slot.MoveFromEntry = true;
                slot.State = ConstructorState.MoveTo;
                Events.ConstructorChanged = true;
                Notice($"Constructor moving to {World.SectorName(sector)}.");
                Speak(team, SpokenLine.DroneOnItsWay, to: cid);
                return;
            }
            case OrderTargetRock:
                break; // fall through to the build-order logic below
            default:
                Refuse("Constructors take build (asteroid) and move orders only.");
                return;
        }

        if (World.RockById(targetId) is not World.Rock rock)
        {
            Notice("No such asteroid.");
            return;
        }
        if (_rocksWithBase.Contains(targetId))
        {
            Refuse("That asteroid already carries a base.");
            return;
        }
        // Another of the team's constructors already claimed this rock?
        foreach (var c in _constructors)
            if (!ReferenceEquals(c, slot) && c.TargetRockId == targetId)
            {
                Refuse("Another constructor is already building there.");
                return;
            }
        byte need = StationCatalogFor(slot.BuildStationTypeId)?.BuildRockClass ?? 255;
        if (need != 255 && (byte)World.RockClassOf(targetId) != need)
        {
            Notice($"This constructor builds on {RockClassName(need)} asteroids only.");
            Speak(team, SpokenLine.ConstructorWrongRock, to: cid);
            return;
        }
        slot.TargetRockId = targetId;
        slot.State = ConstructorState.ToRock;
        Events.ConstructorChanged = true;
        Notice($"Constructor dispatched to build on the {RockClassName((byte)World.RockClassOf(targetId))} asteroid.");
        Speak(team, SpokenLine.DroneUnderstood, to: cid);
    }

    // Cancel a constructor's build order (commander Clear order), returning it to Idle.
    private void ClearConstructorOrder(ConstructorSlot slot)
    {
        // If it hasn't committed to the build sphere yet, release the rock claim and go idle. A
        // Producing slot is cancelled via CancelConstructorProduction (refund), not a Clear order.
        if (slot.State is not (ConstructorState.Building or ConstructorState.Producing))
        {
            slot.TargetRockId = 0;
            slot.MoveFromEntry = false;
            slot.LayThere = false;
            slot.State = ConstructorState.Idle;
            // Idle holds HERE (see ConstructorExecute) — a released drone sits where it is
            // instead of trekking back to its launch garrison.
            if (slot.Ship is ShipSim live)
            {
                slot.MoveSector = live.SectorId;
                slot.MovePos = live.State.Pos;
            }
            Events.ConstructorChanged = true;
        }
    }

    // ---- Helpers ----

    private uint BuildTicksFor(byte stationType)
    {
        int sec = StationCatalogFor(stationType)?.BuildTimeSeconds ?? 30;
        return (uint)MathF.Max(1f, sec * TickHz);
    }

    // The catalog entry for a runtime station type (garrison 0, outpost 1, …); null if unknown.
    private StationCatalogDef? StationCatalogFor(byte stationType)
    {
        foreach (var s in Content.StationCatalog)
            if (s.BaseTypeId == stationType)
                return s;
        return null;
    }

    // Where a new constructor or miner launches: the garrison `launchBaseId` names, else the team's first. A team
    // that has lost its garrisons builds at any other station with a bay, as Allegiance does.
    private World.BaseSite? ResolveConstructorLaunchBase(byte team, ulong launchBaseId)
    {
        World.BaseSite? best = null;
        int bestRank = int.MaxValue;
        for (int i = 0; i < World.Bases.Count; i++)
        {
            var b = World.Bases[i];
            if (b.Team != team || World.BaseHealth[i] <= 0f || !HasBay(b) || !World.BaseLaunchCapableOf(b.BaseTypeId))
                continue;
            int rank = (IsHeadquarters(b.BaseTypeId) ? 0 : 2) + (b.Id == launchBaseId ? 0 : 1);
            if (rank >= bestRank)
                continue;
            best = b;
            bestRank = rank;
        }
        return best;
    }

    private bool StationAvailableTo(World.TeamState ts, StationCatalogDef s) =>
        AvailableTo(ts, s.RequiredCaps, s.RequiredTechIdx, s.ObsoletedByTechIdx);

    private bool AvailableTo(World.TeamState ts, byte[] requiredCaps, ushort[] requiredTechs, ushort[] obsoletedBy)
    {
        foreach (byte c in requiredCaps)
            if (!ts.OwnedCapabilities.Contains((Allegiance.Factions.Model.Capability)c))
                return false;
        foreach (ushort t in requiredTechs)
            if (t >= Content.Techs.Count || !ts.OwnedTechs.Contains(Content.Techs[t].Id))
                return false;
        foreach (ushort t in obsoletedBy)
            if (t < Content.Techs.Count && ts.OwnedTechs.Contains(Content.Techs[t].Id))
                return false;
        return true;
    }

    private void GrantStationUnlocks(byte team, byte stationType)
    {
        if (!World.TeamStates.TryGetValue(team, out var ts))
            return;
        StationCatalogDef? s = StationCatalogFor(stationType);
        if (s is null)
            return;
        bool changed = false;
        foreach (ushort t in s.GrantedTechIdx)
            if (t < Content.Techs.Count && ts.OwnedTechs.Add(Content.Techs[t].Id))
                changed = true;
        foreach (byte c in s.GrantedCaps)
            if (ts.OwnedCapabilities.Add((Allegiance.Factions.Model.Capability)c))
                changed = true;
        if (changed)
        {
            ResolveTeamUnlocks();
            Events.TeamStateChanged = true;
        }
    }

    // Fog-on: push a newly-built base into its OWNING team's reveal log so it streams to that team's
    // clients immediately (per-client MsgReveal cursor). Enemies discover it via the normal vision scan.
    // Fog-off: no per-team vision — the hub broadcasts a one-base MsgReveal from Events.BasesCreated.
    private void RevealBaseToTeam(byte team, ulong baseId)
    {
        if (!FogEnabled || VisionFor(team) is not { } tv)
            return;
        lock (tv.DiscoverLock)
        {
            tv.DiscoveredBases.Add(baseId);
            if (!tv.RevealLogBases.Contains(baseId))
                tv.RevealLogBases.Add(baseId); // newly built = full health
            var site = World.BaseById(baseId);
            tv.DiscoveredSectors.Add(site?.SectorId ?? World.DefaultSector);
            tv.LastKnownBaseHealth[baseId] = World.BaseMaxHealthOf(site?.BaseTypeId ?? 0, team); // per-type full hull × team factor (v41)
            tv.LastKnownBaseShield[baseId] = World.BaseMaxShieldOf(site?.BaseTypeId ?? 0, team);
        }
    }

    private static string RockClassName(byte rockClass) =>
        rockClass == 255 ? "any" : ((RockClass)rockClass).ToString().ToLowerInvariant();
}
