// What a pilot is told about being noticed (tests/AwarenessTest). Console PASS/FAIL in the repo's test idiom; exits
// non-zero on any failure. Sections:
//   1. DamageTrack: ranking and the 40 s window.
//   2. Who gets the blame for a bolt, a missile, a minefield and a probe's shot.
//   3. The hulls behind the fighter and bomber target keys.
//   4. Over the network: seen by the enemy, signature, attackers, last missile, and an order to a pilot.
using SimServer.Content;
using SimServer.Net;
using SimServer.Sim;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;
using TestKit;

int failures = 0;
void Check(bool cond, string pass, string fail)
{
    Console.WriteLine(cond ? $"PASS: {pass}" : $"FAIL: {fail}");
    if (!cond)
        failures++;
}

string stockPath = Path.Combine(AppContext.BaseDirectory, "content", "core", "core.manifest.yaml");
string worldPath = Path.Combine(AppContext.BaseDirectory, "content", "core", "world.yaml");
const uint EmptySector = 999; // unregistered sector: boundless, rock-free
const uint GatGun1 = 0,
    Seeker1 = 3,
    ProxMine1 = 7,
    EwsProbe1 = 8;

Simulation Boot(bool shields = false, bool fog = false, Action<ContentSet>? tweak = null)
{
    var content = ContentLoader.Load(stockPath, worldPath);
    content.Start.BaseTechs.Add("supremacy-1"); // the Enh Fighter
    tweak?.Invoke(content);
    var sim = new Simulation(
        new World(7, content.World, content.Bases[0].MaxHealth, content.Start, content.Ships, content.Bases),
        content,
        rngSeed: 7
    )
    {
        PigsEnabled = false,
        MinersEnabled = false,
        FogEnabled = fog,
        ShieldsEnabled = shields,
        AttributesEnabled = false,
    };
    sim.StartMatch();
    foreach (var ts in sim.World.TeamStates.Values)
        ts.Credits += 100000;
    return sim;
}

Simulation.ShipSim Spawn(Simulation sim, int cid, byte team, Vec3 pos)
{
    const uint None = HardpointDef.NoWeapon;
    sim.EnqueueJoin(cid, team, FlightModel.ClassFighter, [], 0, [(0, None), (1, None), (3, GatGun1), (2, Seeker1)]);
    sim.Step();
    var s = sim.Ships.First(x => x.OwnerClientId == cid && !x.IsPod);
    Park(s, pos);
    return s;
}

void Park(Simulation.ShipSim s, Vec3 pos)
{
    s.SectorId = EmptySector;
    s.State.Pos = pos;
    s.State.Vel = default;
    s.State.AngVel = default;
    s.State.Rot = Quat.Identity;
}

(ulong Worst, ulong Next) Blame(Simulation sim, Simulation.ShipSim s) => s.HurtBy?.Worst(sim.Tick) ?? default;

// ---- 1. DamageTrack ----
{
    const uint Slot = DamageTrack.SlotTicks;
    var t = new DamageTrack();
    Check(t.Worst(0) == (0ul, 0ul), "nobody at first", $"{t.Worst(0)}");
    t.Add(1, 10f, 0);
    t.Add(2, 30f, 1);
    t.Add(3, 20f, 2);
    Check(t.Worst(3) == (2ul, 3ul), "ranked by damage", $"{t.Worst(3)}");
    t.Add(1, 25f, Slot);
    Check(t.Worst(Slot) == (1ul, 2ul), "damage adds up across slots", $"{t.Worst(Slot)}");
    uint window = Slot * DamageTrack.Slots;
    Check(t.Worst(window - 1) == (1ul, 2ul), "all of it counts for 40 s", $"{t.Worst(window - 1)}");
    Check(t.Worst(window) == (1ul, 0ul), "then the oldest slot is forgotten", $"{t.Worst(window)}");
    Check(t.Worst(window * 5) == (0ul, 0ul), "and in time everything", $"{t.Worst(window * 5)}");
}
{
    // Hits are told apart by at least HitTicks, per attacker.
    const uint Gap = DamageTrack.HitTicks;
    var t = new DamageTrack();
    var told = new List<string>();
    for (uint tick = 100; tick < 100 + 2 * Gap; tick++)
    {
        t.Add(1, 1f, tick); // without a break
        if (tick == 103)
            t.Add(2, 1f, tick);
        told.AddRange(t.HitsAt(tick).Select(id => $"{id}@{tick}"));
    }
    string got = string.Join(" ", told),
        want = $"1@100 2@103 1@{100 + Gap}";
    Check(got == want, "steady fire counts as two hits a second, each attacker on their own", $"{got}, want {want}");
    Check(!t.HitsAt(500).Any(), "and none once it stops", string.Join(" ", t.HitsAt(500)));
}

// ---- 2. Who gets the blame ----
{
    var sim = Boot(shields: true);
    var a = Spawn(sim, 1, 0, default);
    var b = Spawn(sim, 2, 1, new Vec3(0f, 0f, 60f));
    float hull = b.Health;
    for (int i = 0; i < 10; i++)
    {
        a.HeldInput = new ShipInputState { Firing = a.LastFireTick == 0 };
        sim.Step();
    }
    Check(
        b.Health == hull && Blame(sim, b).Worst == a.ShipId,
        "a bolt the shield stopped still counts against the shooter",
        $"hull {hull} -> {b.Health}, blame {Blame(sim, b)}, shooter {a.ShipId}"
    );
    Check(a.HurtBy is null, "the shooter has nobody to blame", $"{Blame(sim, a)}");
}
{
    var sim = Boot();
    var a = Spawn(sim, 1, 0, default);
    var b = Spawn(sim, 2, 1, new Vec3(0f, 0f, 200f));
    b.Health = 1000f;
    Check(a.LastMissileId == 0, "no last missile before the first", $"{a.LastMissileId}");
    for (int i = 0; i < 200 && b.Health == 1000f; i++)
    {
        a.HeldInput = new ShipInputState { LockTargetId = b.ShipId, Firing2 = a.Locked && a.LastMissileId == 0 };
        sim.Step();
        if (sim.Missiles.Count > 0 && a.LastMissileId != sim.Missiles[^1].MissileId)
            Check(false, "", $"last missile is {a.LastMissileId}, not {sim.Missiles[^1].MissileId}");
    }
    Check(
        a.LastMissileId != 0 && Blame(sim, b).Worst == a.ShipId,
        "a missile counts against the ship that fired it",
        $"last missile {a.LastMissileId}, blame {Blame(sim, b)}"
    );
}
{
    var sim = Boot();
    var a = Spawn(sim, 1, 0, default);
    a.MineAmmo = 1;
    a.MineWeaponId = ProxMine1;
    a.HeldInput = new ShipInputState { DropMine = true };
    sim.Step();
    a.HeldInput = default;
    var b = Spawn(sim, 2, 1, default);
    for (int i = 0; i < 120; i++)
    {
        Park(b, sim.Minefields[0].Center);
        b.State.Vel = new Vec3(20f, 0f, 0f);
        sim.Step();
    }
    Check(Blame(sim, b).Worst == a.ShipId, "a minefield counts against the ship that laid it", $"{Blame(sim, b)}");
}
{
    // An armed probe has an id of its own, which must never be taken for a ship's.
    var sim = Boot(tweak: c =>
    {
        // No stock probe shoots: give the EWS probe a gun, as tests/OrdnanceTest does.
        var w = c.Weapons.First(x => x.WeaponId == EwsProbe1);
        (w.Damage, w.ProjectileSpeed, w.ProjectileLifeTicks) = (10f, 300f, 2 * Simulation.TickHz);
        (w.ProbeFireTicks, w.ProbeArmTicks, w.ProbeAccuracy, w.ProbeAmmo, w.ProbeTargets) = (
            6,
            30,
            1f,
            -1,
            ProbeTargets.Ships
        );
    });
    var a = Spawn(sim, 1, 0, default);
    var b = Spawn(sim, 2, 1, new Vec3(0f, 0f, 200f));
    a.ProbeAmmo = 1;
    a.ProbeWeaponId = EwsProbe1;
    a.HeldInput = new ShipInputState { DropProbe = true };
    sim.Step();
    a.HeldInput = default;
    float before = b.Health;
    for (int i = 0; i < 900 && b.Alive && b.Health == before; i++)
    {
        Park(b, new Vec3(0f, 0f, 200f));
        sim.Step();
    }
    Check(
        sim.Probes.Count > 0 && b.Health < before && b.HurtBy is null,
        "a probe's shot is nobody's ship",
        $"{sim.Probes.Count} probes, hull {before} -> {b.Health}, blame {Blame(sim, b)}"
    );
}

// ---- 3. The hulls behind the target keys ----
{
    const byte Fighter = HullRoles.Fighter,
        Threat = HullRoles.ThreatToStation,
        Lands = HullRoles.LandsOnCarrier,
        LightRip = HullRoles.LightRipcord,
        Carries = HullRoles.Carrier | HullRoles.LightRipcordTarget;
    var want = new Dictionary<string, byte>
    {
        ["Scout"] = Fighter | Lands | LightRip,
        ["Lt Interceptor"] = Fighter | Lands,
        ["Enh Fighter"] = Fighter | Lands | LightRip,
        ["Adv Fighter"] = Fighter | Lands | LightRip,
        ["Bomber"] = Fighter | Threat | Lands,
        ["Devastator"] = Threat,
        ["Carrier"] = Carries,
        ["Enh Carrier"] = Carries,
        ["Attack Carrier"] = Carries,
        ["Miner"] = 0,
        ["Constructor"] = 0,
    };
    var ships = Boot().Content.Ships;
    var odd = want.Where(w => ships.First(s => s.Name == w.Key).Roles != w.Value).Select(w => w.Key);
    Check(!odd.Any(), "every combat hull has Allegiance's roles", $"wrong roles: {string.Join(", ", odd)}");
}

// ---- 4. Over the network ----
{
    var sim = Boot(fog: true);
    var hub = new ClientHub(
        sim,
        new SimServer.Backend.OpenAuthenticator(),
        new SimServer.Backend.InMemoryPlayerDirectory(),
        new SimServer.Backend.ReadyUpMatchmaker(autoStart: false),
        "Test Arena",
        Array.Empty<MapCatalogEntry>()
    );
    using var cts = new CancellationTokenSource();
    var transports = new[] { new FakeHubTransport(), new FakeHubTransport(), new FakeHubTransport() };
    var ids = new int[3];
    var ships = new Simulation.ShipSim[3];
    byte[] teams = [0, 1, 0]; // pilots 0 and 2 are on the same side
    for (int i = 0; i < 3; i++)
    {
        _ = hub.HandleConnection(transports[i], cts.Token);
        Feed(i, HubFrames.Hello($"pilot{i}"));
        Feed(i, HubFrames.SetTeam(teams[i]));
        WelcomeMessage.TryParse(transports[i].WaitFor(Protocol.MsgWelcome), out var welcome);
        ids[i] = welcome.ClientId;
        Feed(i, HubFrames.Spawn(FlightModel.ClassScout));
    }
    Pump(5);
    for (int i = 0; i < 3; i++)
        ships[i] = sim.Ships.First(s => s.OwnerClientId == ids[i]);
    var (a, b) = (ships[0], ships[1]);

    void Hold(float apart)
    {
        for (int i = 0; i < 45; i++) // over two vision sweeps
        {
            Park(a, default);
            Park(b, new Vec3(0f, 0f, apart));
            Park(ships[2], new Vec3(30000f, 0f, 0f));
            Pump(1);
        }
    }
    Hold(20000f);
    var far = Last(0);
    int sent = transports[0].SentOf(AwarenessMessage.MsgId).Count;
    Hold(20000f);
    Check(
        far.ShipId == a.ShipId && (far.Flags & AwarenessMessage.FlagSeen) == 0 && far.Signature > 0f,
        $"far from everyone: unseen, at signature {far.Signature}",
        $"flags {far.Flags}, signature {far.Signature}, ship {far.ShipId} (ours {a.ShipId})"
    );
    Check(
        transports[0].SentOf(AwarenessMessage.MsgId).Count == sent,
        "nothing new is sent while nothing changes",
        $"{sent} -> {transports[0].SentOf(AwarenessMessage.MsgId).Count}"
    );
    Hold(100f);
    var near = Last(0);
    Check((near.Flags & AwarenessMessage.FlagSeen) != 0, "an enemy close by has us on radar", $"flags {near.Flags}");
    Check(
        (Last(2).Flags & AwarenessMessage.FlagSeen) == 0,
        "a teammate far away is told about their own ship, not ours",
        $"flags {Last(2).Flags}"
    );

    b.HurtBy = new DamageTrack();
    b.HurtBy.Add(a.ShipId, 20f, sim.Tick);
    b.HurtBy.Add(ships[2].ShipId, 5f, sim.Tick);
    b.LastMissileId = 4242;
    Pump(2);
    var hurt = Last(1);
    Check(transports[1].SentOf(HitByMessage.MsgId).Count == 0, "a hit from before this tick is not news", "it was sent");
    Check(
        hurt.WorstAttacker == a.ShipId && hurt.NextAttacker == ships[2].ShipId && hurt.LastMissile == 4242,
        "the pilot is told who hurt them and what they last fired",
        $"{hurt.WorstAttacker}, {hurt.NextAttacker}, missile {hurt.LastMissile}"
    );

    // Real shots: the pilot they hit is told whose they are.
    for (int i = 0; i < 30; i++)
    {
        Park(a, default);
        Park(b, new Vec3(0f, 0f, 60f));
        a.HeldInput = new ShipInputState { Firing = true };
        Pump(1);
    }
    Thread.Sleep(80);
    var hits = transports[1].SentOf(HitByMessage.MsgId).Select(f => HitByMessage.Parse(f).AttackerId).ToList();
    Check(
        hits.Count > 0 && hits.All(id => id == a.ShipId),
        $"the pilot hears of the hit as it lands ({hits.Count} told)",
        $"told of [{string.Join(", ", hits)}], shooter {a.ShipId}, hull {b.Health}, fired at {a.LastFireTick}, blame {Blame(sim, b)}"
    );
    Check(
        transports[0].SentOf(HitByMessage.MsgId).Count == 0 && transports[2].SentOf(HitByMessage.MsgId).Count == 0,
        "nobody else does",
        "a hit went to somebody else"
    );

    // An order to a pilot reaches them, and only them, with the place of what it names, once the team has found it.
    var home = sim.World.Bases.First(x => x.Team == 1);
    var vision = sim.VisionFor(0)!;
    vision.DiscoveredBases.Remove(home.Id);
    Feed(0, Order(ships[2].ShipId, PilotOrderMessage.KindBase, home.Id));
    var blind = PilotOrderMessage.Parse(transports[2].WaitFor(PilotOrderMessage.MsgId) ?? []);
    Check(
        blind.TargetId == home.Id && (blind.Pos - home.Pos).Length() > 1f,
        "an order about a base nobody has found gives no place away",
        $"sector {blind.Sector}, pos {blind.Pos}"
    );
    vision.DiscoveredBases.Add(home.Id);
    Feed(0, Order(ships[2].ShipId, PilotOrderMessage.KindBase, home.Id));
    var order = PilotOrderMessage.Parse(transports[2].WaitFor(PilotOrderMessage.MsgId, count: 2) ?? []);
    Check(
        order.TargetKind == PilotOrderMessage.KindBase
            && order.TargetId == home.Id
            && order.Sector == home.SectorId
            && (order.Pos - home.Pos).Length() < 0.01f
            && order.Text == $"attack the {sim.World.SectorName(home.SectorId)} base",
        "an order to attack a base names it and says where it is, also in words",
        $"kind {order.TargetKind}, id {order.TargetId}, sector {order.Sector}, pos {order.Pos}, \"{order.Text}\""
    );
    Feed(0, Order(ships[2].ShipId, PilotOrderMessage.KindClear, 0));
    var cleared = PilotOrderMessage.Parse(transports[2].WaitFor(PilotOrderMessage.MsgId, count: 3) ?? []);
    Check(cleared.TargetKind == PilotOrderMessage.KindClear, "and one can be withdrawn", $"kind {cleared.TargetKind}");
    Check(
        transports[0].SentOf(PilotOrderMessage.MsgId).Count == 0 && transports[1].SentOf(PilotOrderMessage.MsgId).Count == 0,
        "nobody else gets it",
        "an order went to somebody else"
    );
    cts.Cancel();

    AwarenessMessage Last(int i)
    {
        Thread.Sleep(80); // the send loop flushes a moment later
        return AwarenessMessage.Parse(transports[i].SentOf(AwarenessMessage.MsgId)[^1]);
    }
    byte[] Order(ulong subject, byte kind, ulong target) =>
        new OrderMessage
        {
            SubjectShipId = subject,
            TargetKind = kind,
            TargetId = target,
        }.ToBytes();
    void Feed(int i, byte[] frame)
    {
        transports[i].Feed(frame);
        Thread.Sleep(50);
    }
    void Pump(int n)
    {
        for (int i = 0; i < n; i++)
        {
            sim.Step();
            hub.AfterStep();
            Thread.Sleep(2);
        }
    }
}

Console.WriteLine(failures == 0 ? "\nALL AWARENESS TESTS PASSED" : $"\n{failures} FAILURES");
return failures == 0 ? 0 : 1;
