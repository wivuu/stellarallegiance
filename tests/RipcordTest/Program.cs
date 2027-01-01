// RipcordTest - the server side of ripcord (Simulation.Ripcord.cs): asking, picking a receiver, the
// countdown and what ends it, and the arrival. Boots the real Simulation from the stock content with
// PIGs/miners/shields/fog off; the ships under test sit in a sector that holds nothing else.

using SimServer.Content;
using SimServer.Net;
using SimServer.Sim;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;
using TestKit;
using static StellarAllegiance.Shared.Vec3;
using GameAttribute = Allegiance.Factions.Model.GameAttribute;

int failures = 0;
void Check(bool cond, string pass, string fail)
{
    Console.WriteLine(cond ? $"PASS: {pass}" : $"FAIL: {fail}");
    if (!cond)
        failures++;
}

string stockPath = Path.Combine(AppContext.BaseDirectory, "content", "core", "core.manifest.yaml");
string worldPath = Path.Combine(AppContext.BaseDirectory, "content", "core", "world.yaml");

const uint EmptySector = 999; // unregistered: no rocks, bases or gates
const byte Receiver = 8; // the teleport receiver's base type
const uint RipProbe = 34; // the ripcord probe dispenser (its tier-1 weapon id)
const byte Sector = RipcordMessage.ModeSector;
const byte Nearest = RipcordMessage.ModeNearest;
const byte Cancel = RipcordMessage.ModeCancel;

Simulation BootSim(Action<ContentSet>? tune = null, bool fog = false, bool garrisons = true, bool miners = false)
{
    var c = ContentLoader.Load(stockPath, worldPath);
    foreach (var t in new[] { "supremacy-1", "ripcord-1" })
        c.Start.BaseTechs.Add(t);
    // No stock garrison takes a ripcord, but the ability is content: give it to them here, so the tests have a
    // receiver with launch bays. Section 0 checks the stock rule.
    foreach (var b in c.Bases.Where(b => b.BaseTypeId is 0 or 4))
        b.RipcordMult = garrisons ? c.World.Ripcord.StationMultiplier : 0f;
    TestKit.StandIns.CloakableScout(c);
    tune?.Invoke(c);
    var world = new World(7, c.World, c.Bases[0].MaxHealth, c.Start, c.Ships, c.Bases);
    var sim = new Simulation(world, c)
    {
        PigsEnabled = false,
        MinersEnabled = miners,
        ShieldsEnabled = false,
        FogEnabled = fog,
        VisionSynchronous = fog,
    };
    sim.StartMatch();
    return sim;
}

Simulation.ShipSim Spawn(
    Simulation sim,
    int client,
    byte team = 0,
    byte cls = FlightModel.ClassScout,
    (uint, byte)[]? cargo = null,
    (byte, ushort)[]? equipment = null
)
{
    sim.EnqueueJoin(client, team, cls, cargo ?? [], 0, null, equipment);
    sim.Step();
    var s = sim.Ships.First(x => x.OwnerClientId == client);
    Park(s, EmptySector, new Vec3(0f, 0f, 400f * client));
    return s;
}

void Park(Simulation.ShipSim s, uint sector, Vec3 pos)
{
    s.SectorId = sector;
    s.State.Pos = pos;
    s.State.Vel = default;
    s.State.Rot = Quat.Identity;
    s.State.AngVel = default;
}

// Drop a ripcord probe at a point by letting a throwaway ship deploy it there, warmed up unless told otherwise.
Simulation.ProbeSim Probe(Simulation sim, uint sector, Vec3 at, int client = 90, bool warm = true)
{
    var s = Spawn(sim, client, cargo: [(7u, (byte)1)]);
    Park(s, sector, at);
    int before = sim.Probes.Count;
    for (int i = 0; i < 200 && sim.Probes.Count == before; i++)
    {
        sim.EnqueueInput(client, 0, new ShipInputState { DropProbe = true });
        sim.Step();
    }
    sim.EnqueueLeave(client);
    sim.Step();
    if (warm)
        sim.Probes[^1].NextFireTick = 0;
    return sim.Probes[^1];
}

Simulation.ShipSim Ship(Simulation sim, int client) => sim.Ships.First(x => x.OwnerClientId == client);

// Every notice the pilot got while stepping up to `max` ticks, stopping when `until` holds.
List<string> Run(Simulation sim, int client, int max, Func<bool>? until = null)
{
    var notices = new List<string>();
    for (int i = 0; i < max && !(until?.Invoke() ?? false); i++)
    {
        sim.Step();
        notices.AddRange(sim.Events.PilotNotices.Where(n => n.ClientId == client).Select(n => n.Text));
    }
    return notices;
}

string Say(List<string> n) => n.Count == 0 ? "no notice" : string.Join(" | ", n);

// Ticks from the step that starts the countdown to the step that lands the ship; -1 = it never landed.
int TicksToJump(Simulation sim, int client, byte mode, uint sector, int max = 2000)
{
    sim.EnqueueRipcord(client, mode, sector);
    sim.Step();
    var s = Ship(sim, client);
    if (s.RipEndTick == 0)
        return -1;
    for (int i = 1; i <= max; i++)
    {
        sim.Step();
        if (sim.Events.RipcordFx.Any(f => f.shipId == s.ShipId && f.phase == RipcordFxMessage.PhaseArrive))
            return i;
        if (s.RipEndTick == 0)
            return -1;
    }
    return -1;
}

float Dot(Vec3 a, Vec3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

// ---- 0. Without the ability a garrison is never a destination -------------------------------------------
{
    var sim = BootSim(garrisons: false);
    uint home = sim.World.Bases.First(b => b.Team == 0).SectorId;
    var s = Spawn(sim, 1);
    sim.EnqueueRipcord(1, Nearest, 0);
    var nearest = Run(sim, 1, 5);
    sim.EnqueueRipcord(1, Sector, home);
    var named = Run(sim, 1, 5);
    Check(
        s.RipEndTick == 0
            && nearest.Contains("No ripcord receiver in reach.")
            && named.Contains("No ripcord receiver in that sector."),
        "a garrison without the ripcord ability is refused, nearest or by sector",
        $"garrison was offered ({Say(nearest)}; {Say(named)})"
    );
    ulong receiver = sim.World.CreateBase(0, Receiver, home, new Vec3(0f, 5000f, 0f));
    sim.EnqueueRipcord(1, Nearest, 0);
    sim.Step();
    Check(
        s.RipEndTick != 0 && (s.RipTargetKind == Simulation.RipcordReceiver.Base) && s.RipTargetId == receiver,
        "and a receiver beside it is the one picked",
        $"picked {s.RipTargetId}, wanted {receiver}"
    );
}

// ---- 1. Garrison: the countdown length, the drift, and the arrival out of a launch bay ----------------
{
    var sim = BootSim();
    var home = sim.World.Bases.First(b => b.Team == 0);
    var s = Spawn(sim, 1);
    s.State.Vel = new Vec3(0f, 0f, 40f);
    sim.EnqueueRipcord(1, Sector, home.SectorId);
    sim.Step();
    Check(
        s.RipEndTick - s.RipStartTick == 300 && s.RipcordLeft == 50 && s.SectorId == EmptySector,
        "a scout's jump to a garrison takes 10 s (300 ticks), shown as 50 steps of 0.2 s",
        $"start wrong (ticks {s.RipEndTick - s.RipStartTick}, left {s.RipcordLeft})"
    );
    uint end = s.RipEndTick;
    bool falling = true;
    byte last = s.RipcordLeft;
    while (sim.Tick < end - 1)
    {
        sim.Step();
        falling &= s.RipcordLeft <= last && s.RipcordLeft > 0;
        last = s.RipcordLeft;
    }
    Check(
        falling && last == 1 && s.SectorId == EmptySector,
        "the countdown falls to its last step and the ship stays put until the end",
        $"countdown wrong (falling {falling}, last {last}, sector {s.SectorId})"
    );
    Check(
        s.State.Vel.Length() < 2f && s.State.AngVel.Length() > 0.01f,
        "the ship brakes and turns slowly while it waits",
        $"drift wrong (speed {s.State.Vel.Length():0.0}, spin {s.State.AngVel.Length():0.000})"
    );
    sim.Step();
    var fx = sim.Events.RipcordFx;
    Check(
        fx.Count == 2
            && fx[0].phase == RipcordFxMessage.PhaseDepart
            && fx[0].sector == EmptySector
            && fx[1].phase == RipcordFxMessage.PhaseArrive
            && fx[1].sector == home.SectorId,
        "the jump raises a flash at both ends",
        $"flashes wrong ({fx.Count})"
    );
    float launch = sim.Content.World.Mechanics.LaunchSpeed;
    var rel = s.State.Pos - home.Pos;
    var exits = sim.World.BaseExitsOf(home.BaseTypeId);
    bool onAxis = exits.Any(e =>
        Dot(s.State.Vel, e.Dir) > launch * 0.99f
        && (rel - e.Pos - e.Dir * Dot(rel - e.Pos, e.Dir)).Length() < 0.5f
        && Dot(s.State.Rot.Rotate(new Vec3(0f, 0f, 1f)), e.Dir) > 0.999f
    );
    Check(
        s.SectorId == home.SectorId && onAxis && s.RipEndTick == 0 && s.RipcordLeft == 0,
        "it leaves a garrison bay along the exit at launch speed, nose first",
        $"arrival wrong (sector {s.SectorId}, exits {exits.Length}, speed {s.State.Vel.Length():0.0}, on axis {onAxis})"
    );
    float hull = s.Health;
    Run(sim, 1, 60);
    Check(s.Alive && s.Health == hull, "and flies clear without touching anything", $"hit something ({hull} -> {s.Health})");
}

// ---- 2. Hull, target and team all set the length; the receiver's own exit ------------------------------
{
    var sim = BootSim(c => c.World.Ripcord.MinDistance = 0f);
    uint sec = sim.World.Bases.First(b => b.Team == 0).SectorId;
    Spawn(sim, 1, cls: FlightModel.ClassFighter);
    int fighter = TicksToJump(sim, 1, Sector, sec);
    Check(fighter == 255, "an Enh Fighter (0.85) takes 8.5 s", $"fighter took {fighter} ticks");

    var at = new Vec3(0f, 5000f, 0f);
    sim.World.CreateBase(0, Receiver, 500, at);
    var s = Spawn(sim, 2);
    int scout = TicksToJump(sim, 2, Sector, 500);
    var exits = sim.World.BaseExitsOf(Receiver);
    var rel = s.State.Pos - at;
    Check(
        scout == 300
            && exits.Length == 1
            && Dot(rel, exits[0].Dir) > Dot(exits[0].Pos, exits[0].Dir) + World.ShipRadius
            && Dot(s.State.Vel, exits[0].Dir) > 50f,
        "a teleport receiver throws the ship out of its dish",
        $"receiver arrival wrong (ticks {scout}, exits {exits.Length}, rel {rel})"
    );

    Probe(sim, 501, default);
    var p = Spawn(sim, 3);
    int probe = TicksToJump(sim, 3, Sector, 501);
    Check(probe == 300, "a probe that has warmed up is as quick as a base (10 s)", $"probe took {probe} ticks");
    float gap = (p.State.Pos - sim.Probes[^1].Pos).Length();
    Check(
        p.SectorId == 501 && p.State.Vel.Length() < 0.01f && gap > sim.Content.World.Ripcord.ArrivalStandoff,
        $"and the ship appears beside it at rest ({gap:0} u away)",
        $"probe arrival wrong (sector {p.SectorId}, speed {p.State.Vel.Length():0.0}, gap {gap:0.0})"
    );
}

// ---- 3. Which receiver ------------------------------------------------------------------------------------
{
    var sim = BootSim();
    var home = sim.World.Bases.First(b => b.Team == 0);
    Probe(sim, 500, new Vec3(0f, 3000f, 0f));
    ulong receiver = sim.World.CreateBase(0, Receiver, 500, default);
    var s = Spawn(sim, 1);
    sim.EnqueueRipcord(1, Sector, 500);
    sim.Step();
    Check(
        (s.RipTargetKind == Simulation.RipcordReceiver.Base) && s.RipTargetId == receiver,
        "in a sector with both, the base wins over the probe",
        $"picked base={(s.RipTargetKind == Simulation.RipcordReceiver.Base)} id={s.RipTargetId}"
    );

    // A second request retargets and starts over.
    Run(sim, 1, 30);
    uint firstStart = s.RipStartTick;
    sim.EnqueueRipcord(1, Sector, home.SectorId);
    sim.Step();
    Check(
        s.RipTargetSector == home.SectorId && s.RipStartTick > firstStart && s.RipEndTick == s.RipStartTick + 300,
        "asking again mid-countdown retargets and restarts it",
        $"retarget wrong (sector {s.RipTargetSector})"
    );
    // ...unless there is nothing there: the running countdown stands.
    sim.EnqueueRipcord(1, Sector, 12345);
    var none = Run(sim, 1, 1);
    Check(
        s.RipEndTick != 0 && s.RipTargetSector == home.SectorId && none.Any(n => n.Contains("No ripcord receiver")),
        "a sector with no receiver is refused and leaves the countdown running",
        $"empty sector wrong ({Say(none)})"
    );

    // Nearest: the ship's own sector first, but never a receiver it is already beside.
    var n1 = Spawn(sim, 2);
    Park(n1, home.SectorId, home.Pos + new Vec3(0f, 2000f, 0f));
    sim.EnqueueRipcord(2, Nearest, 0);
    sim.Step();
    Check(
        (n1.RipTargetKind == Simulation.RipcordReceiver.Base) && n1.RipTargetId == home.Id,
        "nearest picks the receiver in the ship's own sector",
        $"nearest picked base={(n1.RipTargetKind == Simulation.RipcordReceiver.Base)} id={n1.RipTargetId}"
    );
    var n2 = Spawn(sim, 3);
    Park(n2, home.SectorId, home.Pos + new Vec3(0f, 800f, 0f));
    sim.EnqueueRipcord(3, Nearest, 0);
    sim.Step();
    Check(
        n2.RipEndTick != 0 && n2.RipTargetId == receiver,
        "but not one closer than the minimum distance",
        $"min-distance wrong (picked {n2.RipTargetId})"
    );
    sim.EnqueueRipcord(3, Sector, home.SectorId);
    var near = Run(sim, 3, 1);
    Check(near.Any(n => n.Contains("No ripcord receiver")), "naming that sector is refused too", Say(near));

    // The other team's receivers don't count.
    var foe = sim.World.Bases.First(b => b.Team == 1);
    var spy = Spawn(sim, 4);
    sim.EnqueueRipcord(4, Sector, foe.SectorId);
    var enemy = Run(sim, 4, 1);
    Check(spy.RipEndTick == 0 && enemy.Count == 1, "an enemy base is not a receiver", $"enemy base accepted ({Say(enemy)})");
}

// ---- 4. Nearest by route: fewer gates beats a quicker receiver ---------------------------------------------
{
    var sim = BootSim();
    var home = sim.World.Bases.First(b => b.Team == 0);
    var foe = sim.World.Bases.First(b => b.Team == 1);
    int hops = sim.World.SectorHops(foe.SectorId, home.SectorId);
    var s = Spawn(sim, 1);
    Probe(sim, foe.SectorId, foe.Pos + new Vec3(0f, 1500f, 0f));
    Park(s, foe.SectorId, foe.Pos + new Vec3(0f, -1500f, 0f));
    sim.EnqueueRipcord(1, Nearest, 0);
    sim.Step();
    Check(
        hops > 0 && !(s.RipTargetKind == Simulation.RipcordReceiver.Base) && s.RipTargetSector == foe.SectorId,
        "nearest takes a probe here over a base through a gate",
        $"route order wrong (hops {hops}, base {(s.RipTargetKind == Simulation.RipcordReceiver.Base)}, sector {s.RipTargetSector})"
    );
}

// ---- 5. Neutral controls ---------------------------------------------------------------------------------------
{
    var sim = BootSim();
    uint sec = sim.World.Bases.First(b => b.Team == 0).SectorId;
    var s = Spawn(sim, 1);
    sim.EnqueueInput(1, 0, new ShipInputState { Thrust = 1f });
    sim.EnqueueRipcord(1, Sector, sec);
    var held = Run(sim, 1, 15);
    Check(
        s.RipEndTick == 0 && held.Count == 1 && held[0].Contains("Release the controls"),
        "a request with the throttle held is refused, once",
        $"held throttle: {Say(held)}"
    );

    // Let go a few ticks after asking: the request waited for it.
    sim.EnqueueRipcord(1, Sector, sec);
    sim.Step();
    bool waiting = s.RipEndTick == 0;
    sim.EnqueueInput(1, sim.Tick + 4, default);
    var late = Run(sim, 1, 5);
    Check(
        waiting && s.RipEndTick != 0 && late.Count == 0,
        "letting go just after asking still starts it",
        $"late release: active {s.RipEndTick != 0}, {Say(late)}"
    );

    (string name, ShipInputState input)[] cancels =
    [
        ("throttle", new() { Thrust = 1f }),
        ("reverse", new() { Thrust = -1f }),
        ("yaw", new() { Yaw = 1f }),
        ("pitch", new() { Pitch = -1f }),
        ("roll", new() { Roll = 1f }),
        ("strafe", new() { StrafeX = 1f }),
        ("afterburner", new() { Boost = true }),
        ("guns", new() { Firing = true }),
        ("missiles", new() { Firing2 = true }),
    ];
    var missed = new List<string>();
    foreach (var (name, input) in cancels)
    {
        sim.EnqueueInput(1, 0, default);
        sim.EnqueueRipcord(1, Sector, sec);
        Run(sim, 1, 5);
        bool running = s.RipEndTick != 0;
        sim.EnqueueInput(1, 0, input);
        var n = Run(sim, 1, 1);
        if (!running || s.RipEndTick != 0 || s.RipcordLeft != 0 || n is not ["Ripcord cancelled."])
            missed.Add($"{name} ({Say(n)})");
    }
    Check(
        missed.Count == 0,
        "every flight control and trigger cancels it at once",
        $"did not cancel: {string.Join(", ", missed)}"
    );

    sim.EnqueueInput(1, 0, default);
    sim.EnqueueRipcord(1, Sector, sec);
    Run(sim, 1, 2);
    byte chaff = s.ChaffAmmo;
    sim.EnqueueInput(1, 0, new ShipInputState { DropChaff = true });
    s.Health -= 10f;
    var ok = Run(sim, 1, 40);
    Check(
        s.RipEndTick != 0 && s.ChaffAmmo < chaff && ok.Count == 0,
        "dropping counters and taking damage don't",
        $"survival wrong (active {s.RipEndTick != 0}, chaff {chaff}->{s.ChaffAmmo}, {Say(ok)})"
    );

    sim.EnqueueRipcord(1, Cancel, 0);
    var asked = Run(sim, 1, 2);
    Check(s.RipEndTick == 0 && asked.Count == 1, "a cancel request ends it", Say(asked));

    sim.EnqueueRipcord(1, Sector, sec);
    Run(sim, 1, 2);
    sim.EnqueueSetAutopilot(1, 1, 3, 0, EmptySector, new Vec3(0f, 0f, 5000f));
    Run(sim, 1, 1);
    bool byAutopilot = s.RipEndTick == 0 && s.ApEngaged;
    sim.EnqueueRipcord(1, Sector, sec);
    Run(sim, 1, 1);
    Check(
        byAutopilot && s.RipEndTick != 0 && !s.ApEngaged,
        "autopilot and ripcord replace each other",
        $"autopilot swap wrong ({byAutopilot}, active {s.RipEndTick != 0}, ap {s.ApEngaged})"
    );

    // A cloaked ship with the cloak key still latched: the countdown takes the cloak down.
    ushort cloak = sim.Content.Equipment.First(e => e.Name == "Sig Cloak 1").EquipmentId;
    var ghost = Spawn(sim, 2, cargo: [(3u, (byte)1)], equipment: [(EquipmentDef.SlotCloak, cloak)]);
    sim.EnqueueInput(2, 0, new ShipInputState { Cloak = true });
    Run(sim, 2, 60);
    var hidden = ghost.Pools.Cloak;
    sim.EnqueueRipcord(2, Sector, sec);
    Run(sim, 2, 200);
    Check(
        hidden > 0 && ghost.RipEndTick != 0 && ghost.Pools.Cloak == 0,
        "the cloak drops when the countdown starts",
        $"cloak wrong (before {hidden}, during {ghost.Pools.Cloak}, active {ghost.RipEndTick != 0})"
    );
}

// ---- 6. Who can't -------------------------------------------------------------------------------------------------
{
    var sim = BootSim();
    uint sec = sim.World.Bases.First(b => b.Team == 0).SectorId;
    var inter = Spawn(sim, 1, cls: 3);
    sim.EnqueueRipcord(1, Sector, sec);
    var n1 = Run(sim, 1, 2);
    Check(inter.RipEndTick == 0 && n1 is ["This ship can't ripcord."], "an interceptor is refused", Say(n1));

    var s = Spawn(sim, 2);
    sim.EnqueueRipcord(2, Sector, sec);
    Run(sim, 2, 2);
    s.Health = 0f;
    Run(sim, 2, 2);
    var pod = Ship(sim, 2);
    sim.EnqueueRipcord(2, Sector, sec);
    var n2 = Run(sim, 2, 2);
    Check(
        pod.IsPod && pod.RipEndTick == 0 && n2 is ["An escape pod can't ripcord."],
        "dying ends the countdown, and the escape pod is refused",
        $"pod {pod.IsPod}, active {pod.RipEndTick != 0}, {Say(n2)}"
    );

    Spawn(sim, 3);
    sim.RipcordEnabled = false;
    sim.EnqueueRipcord(3, Nearest, 0);
    var n3 = Run(sim, 3, 2);
    Check(n3.Count == 1 && n3[0].Contains("disabled"), "the kill switch refuses everyone", Say(n3));
}

// ---- 7. Losing the receiver ------------------------------------------------------------------------------------------
{
    var sim = BootSim();
    ulong id = sim.World.CreateBase(0, Receiver, 500, default);
    Probe(sim, 500, new Vec3(0f, 3000f, 0f));
    var s = Spawn(sim, 1);
    sim.EnqueueRipcord(1, Sector, 500);
    Run(sim, 1, 100);
    sim.World.BaseHealth[sim.World.Bases.FindIndex(b => b.Id == id)] = 0f;
    Run(sim, 1, 1);
    Check(
        !(s.RipTargetKind == Simulation.RipcordReceiver.Base) && s.RipEndTick == s.RipStartTick + 300,
        "a destroyed receiver hands over to the sector's probe",
        $"re-pick wrong (base {(s.RipTargetKind == Simulation.RipcordReceiver.Base)}, ticks {s.RipEndTick - s.RipStartTick})"
    );
    sim.Probes[^1].ExpireAtTick = sim.Tick + 1;
    var n = Run(sim, 1, 5);
    Check(
        s.RipEndTick == 0 && s.SectorId == EmptySector && n.Count == 1 && n[0].Contains("lost"),
        "with nothing left there it stops",
        $"target loss wrong ({Say(n)})"
    );
}

// ---- 8. A gate on the way, and a missile on the tail ----------------------------------------------------------------------
{
    var sim = BootSim();
    var home = sim.World.Bases.First(b => b.Team == 0);
    var gate = sim.World.Alephs.First(g => g.SectorId == home.SectorId);
    var s = Spawn(sim, 1);
    ulong id = sim.World.CreateBase(0, Receiver, 500, default);
    sim.EnqueueRipcord(1, Sector, 500);
    Run(sim, 1, 5);
    Park(s, gate.SectorId, gate.Pos);
    var n = Run(sim, 1, 1);
    Check(
        s.SectorId == gate.DestSectorId && s.RipEndTick == 0 && n.Count == 1 && n[0].Contains("gate"),
        "drifting through a gate cancels it",
        $"gate wrong (sector {s.SectorId}, active {s.RipEndTick != 0}, {Say(n)})"
    );

    // Same-sector jump, so the seeker would still find its target after it.
    ulong here = sim.World.CreateBase(0, Receiver, EmptySector, new Vec3(0f, 9000f, 0f));
    var prey = Spawn(sim, 2);
    var foe = Spawn(sim, 3, team: 1);
    Park(foe, EmptySector, new Vec3(0f, -9000f, 0f));
    sim.EnqueueRipcord(2, Sector, EmptySector);
    Run(sim, 2, 299);
    var chaser = new Simulation.MissileSim
    {
        MissileId = 1_000_000,
        OwnerShipId = foe.ShipId,
        Team = 1,
        WeaponId = 3,
        SectorId = EmptySector,
        Pos = prey.State.Pos + new Vec3(0f, -2000f, 0f),
        Vel = new Vec3(0f, 100f, 0f),
        TargetShipId = prey.ShipId,
        ExpireAtTick = sim.Tick + 1000,
    };
    ((List<Simulation.MissileSim>)sim.Missiles).Add(chaser);
    Run(sim, 2, 10, () => prey.RipEndTick == 0);
    Check(
        prey.State.Pos.Y > 8000f && chaser.TargetShipId == 0,
        "a jump within the sector shakes off a missile",
        $"missile wrong (y {prey.State.Pos.Y:0}, target {chaser.TargetShipId})"
    );
}

// ---- 9. Crowded arrivals ---------------------------------------------------------------------------------------------------
{
    var sim = BootSim();
    sim.World.CreateBase(0, Receiver, 500, default);
    var probe = Probe(sim, 501, default);
    for (int c = 1; c <= 4; c++)
        Spawn(sim, c);
    foreach (int c in new[] { 1, 2 })
        sim.EnqueueRipcord(c, Sector, 500);
    foreach (int c in new[] { 3, 4 })
        sim.EnqueueRipcord(c, Sector, 501);
    Run(sim, 1, 301);
    float dish = (Ship(sim, 1).State.Pos - Ship(sim, 2).State.Pos).Length();
    Run(sim, 3, 150);
    float ring = (Ship(sim, 3).State.Pos - Ship(sim, 4).State.Pos).Length();
    Check(
        Enumerable.Range(1, 4).All(c => Ship(sim, c).SectorId >= 500 && Ship(sim, c).SectorId < 502)
            && dish >= 25f
            && ring >= 25f,
        $"ships arriving together don't overlap ({dish:0} and {ring:0} u apart)",
        $"overlap (dish {dish:0.0}, probe {ring:0.0})"
    );
}

// A probe left in front of the bay is not rammed at launch speed.
{
    var sim = BootSim();
    sim.World.CreateBase(0, Receiver, 500, default);
    var exit = sim.World.BaseExitsOf(Receiver)[0];
    var clean = Spawn(sim, 1);
    TicksToJump(sim, 1, Sector, 500);
    Vec3 usual = clean.State.Pos;
    sim.EnqueueLeave(1);
    sim.Step();
    foreach (float out_ in new[] { 0f, 40f })
    {
        var probe = Probe(sim, 500, usual);
        probe.Pos = usual + exit.Dir * out_; // it drops behind the ship that lays it
        var s = Spawn(sim, 2);
        float hull = s.Health;
        int ticks = TicksToJump(sim, 2, Sector, 500);
        Run(sim, 2, 60);
        Check(
            ticks > 0 && s.Health == hull && sim.Probes.Contains(probe),
            $"a probe {out_:0} u out from where ships appear is not rammed",
            $"rammed the probe {out_:0} u out (ticks {ticks}, hull {hull} -> {s.Health})"
        );
        sim.EnqueueLeave(2);
        sim.Step();
    }
}

// ---- 10. Fog, a dropped pilot, the team bonus -----------------------------------------------------------------------------------
{
    var sim = BootSim(fog: true);
    uint sec = sim.World.Bases.First(b => b.Team == 0).SectorId;
    Spawn(sim, 1);
    Check(TicksToJump(sim, 1, Sector, sec) == 300, "it works with fog of war on", "no jump under fog");

    var off = BootSim();
    var s = Spawn(off, 1);
    off.EnqueueRipcord(1, Sector, off.World.Bases.First(b => b.Team == 0).SectorId);
    Run(off, 1, 200);
    off.EnqueueDetach(1, "token");
    Run(off, 1, 101);
    Check(
        s.SectorId != EmptySector,
        "a pilot who drops off mid-countdown still lands",
        $"dropped pilot stuck (active {s.RipEndTick != 0})"
    );
}

{
    var sim = BootSim();
    var attrs = sim.World.TeamAttributes(0).ToArray();
    attrs[(int)GameAttribute.RipcordTime] = 2f;
    sim.World.SetTeamAttributes(0, attrs);
    Spawn(sim, 1);
    int t = TicksToJump(sim, 1, Sector, sim.World.Bases.First(b => b.Team == 0).SectorId);
    Check(t == 150, "a team ripcord-time multiplier of 2 halves the countdown", $"team bonus gave {t} ticks");
}

// An arrival is a flash on enemy radar: one vision sweep, whenever it falls between two sweeps, then nothing.
{
    // Ticks an enemy fighter 1000 u off sees the scout in the 3 s after it jumped in.
    int Seen(float mult, int phase)
    {
        var sim = BootSim(c => c.World.Ripcord.ArrivalSignatureMult = mult, fog: true);
        Probe(sim, EmptySector, default);
        var enemy = Spawn(sim, 2, team: 1, cls: FlightModel.ClassFighter);
        var s = Spawn(sim, 1);
        Park(s, sim.World.Bases.First(b => b.Team == 0).SectorId, new Vec3(0f, 3000f, 0f));
        Run(sim, 1, phase);
        Park(enemy, EmptySector, new Vec3(0f, 0f, 1000f)); // its back to the probe: only its radar sphere counts
        if (TicksToJump(sim, 1, Sector, EmptySector) < 0)
            return -1;
        int seen = 0;
        for (int i = 0; i < 90; i++)
        {
            sim.Step();
            if (sim.VisionFor(1)!.VisibleEnemyShips.Contains(s.ShipId))
                seen++;
        }
        return seen;
    }
    string spikes = string.Join(" ", new[] { 0, 1, 5, 9, 14 }.Select(p => Seen(8f, p)));
    Check(
        spikes == "15 15 15 15 15",
        "a ship ripcording in shows on enemy radar for exactly half a second, whatever the timing",
        $"arrival spike seen for [{spikes}] ticks"
    );
    int none = Seen(1f, 0);
    Check(none == 0, "without the spike the same arrival goes unseen", $"unspiked arrival seen for {none} ticks");
}

// ---- A receiver lying on its side (as constructors build it): arrival and collision turn with it --------------
{
    var sim = BootSim();
    var at = new Vec3(100f, 0f, -200f);
    var turn = World.SideFacing(0.3f);
    sim.World.CreateBase(0, Receiver, 500, at, turn);
    var s = Spawn(sim, 1);
    int ticks = TicksToJump(sim, 1, Sector, 500);
    var exit = sim.World.BaseExitsOf(Receiver)[0];
    Vec3 dir = turn.Rotate(exit.Dir);
    var rel = s.State.Pos - at - turn.Rotate(exit.Pos);
    Check(
        ticks == 300
            && MathF.Abs(dir.Y) < 1e-3f
            && (rel - dir * Dot(rel, dir)).Length() < 0.5f
            && Dot(rel, dir) > World.ShipRadius
            && Dot(s.State.Vel, dir) > 50f,
        "a receiver on its side throws the ship out sideways, along its dish",
        $"sideways arrival wrong (ticks {ticks}, dir {dir}, rel {rel}, vel {s.State.Vel})"
    );
    float hull = s.Health;
    Run(sim, 1, 90);
    Check(s.Alive && s.Health == hull, "and it flies clear", $"hit something ({hull} -> {s.Health})");

    // Fly back into the lens: solid where the turned hull is.
    s.State.Pos = at + turn.Rotate(exit.Pos) + dir * 40f;
    s.State.Vel = dir * -60f;
    Run(sim, 1, 60);
    float depth = Dot(s.State.Pos - at - turn.Rotate(exit.Pos), dir);
    Check(depth > -5f, "its lens is solid from the side it faces", $"flew into the turned hull (depth {depth:0.0})");
}

// ---- Over the network: the request, and who sees the flashes ------------------------------------------------------
{
    // Player 0 jumps from an empty sector to its garrison; player 1 is on the other team.
    (int phases0, int depart1, int arrive1, bool started) Jump(bool fog, bool watcherNearby)
    {
        var sim = BootSim(fog: fog);
        var hub = new ClientHub(
            sim,
            new SimServer.Backend.OpenAuthenticator(),
            new SimServer.Backend.InMemoryPlayerDirectory(),
            new SimServer.Backend.ReadyUpMatchmaker(autoStart: false),
            "Test Arena",
            Array.Empty<MapCatalogEntry>()
        );
        using var cts = new CancellationTokenSource();
        var (mine, theirs) = (new FakeHubTransport(), new FakeHubTransport());
        var transports = new[] { mine, theirs };
        var ids = new int[2];
        for (int i = 0; i < 2; i++)
        {
            _ = hub.HandleConnection(transports[i], cts.Token);
            Feed(transports[i], HubFrames.Hello($"pilot{i}"));
            Feed(transports[i], HubFrames.SetTeam((byte)i));
            WelcomeMessage.TryParse(transports[i].WaitFor(Protocol.MsgWelcome), out var welcome);
            ids[i] = welcome.ClientId;
            Feed(transports[i], HubFrames.Spawn(FlightModel.ClassScout));
        }
        Pump(5);
        var ship = Ship(sim, ids[0]);
        Park(ship, EmptySector, default);
        if (watcherNearby)
            Park(Ship(sim, ids[1]), EmptySector, new Vec3(0f, 0f, -300f));
        Feed(mine, HubFrames.Ripcord(Sector, sim.World.Bases.First(b => b.Team == 0).SectorId));
        Pump(2);
        bool started = ship.RipEndTick != 0;
        ship.RipEndTick = sim.Tick + 3;
        Pump(8);
        Thread.Sleep(80); // the send loop flushes a moment later
        var result = (Fx(mine).Count, Fx(theirs).Count(p => p == 0), Fx(theirs).Count(p => p == 1), started);
        cts.Cancel();
        return result;

        void Feed(FakeHubTransport t, byte[] frame)
        {
            t.Feed(frame);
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
        static List<byte> Fx(FakeHubTransport t) =>
            t.SentOf(Protocol.MsgRipcordFx).Select(f => RipcordFxMessage.Parse(f).Phase).ToList();
    }

    var away = Jump(fog: true, watcherNearby: false);
    Check(away.started, "MsgRipcord starts a countdown through the hub", "the request never reached the sim");
    Check(
        away is { phases0: 2, depart1: 0, arrive1: 0 },
        "under fog the pilot's team gets both flashes and an enemy elsewhere gets neither",
        $"fogged flashes wrong ({away})"
    );
    var near = Jump(fog: true, watcherNearby: true);
    Check(
        near is { phases0: 2, depart1: 1, arrive1: 0 },
        "an enemy beside the ship sees it leave, not where it lands",
        $"witnessed flashes wrong ({near})"
    );
    var clear = Jump(fog: false, watcherNearby: false);
    Check(
        clear is { phases0: 2, depart1: 1, arrive1: 1 },
        "without fog everyone gets both",
        $"fog-off flashes wrong ({clear})"
    );
}

// ---- 10b. Warming up ------------------------------------------------------------------------------------------------------------------
{
    var sim = BootSim(c => c.World.Ripcord.MinDistance = 0f);
    var probe = Probe(sim, 501, default, warm: false);
    var s = Spawn(sim, 1);
    sim.EnqueueRipcord(1, Sector, 501);
    string early = Say(Run(sim, 1, 2));
    uint left = probe.NextFireTick - sim.Tick;
    Check(
        s.RipEndTick == 0 && early.Contains("charging") && left is > 850 and < 900,
        $"a fresh probe takes nobody yet ({early})",
        $"fresh probe wrong (end {s.RipEndTick}, {left} ticks left, {early})"
    );
    byte Shown() =>
        ProbeRecord.Parse(Frames.ProbeRecordOf(probe, sim.Tick, sim.RipcordCapacity(probe)).ToBytes()).RipcordCharge;
    byte cold = Shown();
    Run(sim, 1, (int)left + 1);
    Check(cold == 0 && Shown() == 100, "and shows clients an empty charge until then", $"charge {cold}, then {Shown()}");
    TicksToJump(sim, 1, Sector, 501);
    Check(s.SectorId == 501, "30 seconds after the drop it works", $"still in {s.SectorId}");
}

// ---- 11. Probe energy -----------------------------------------------------------------------------------------------------------------
{
    // One jump takes the hull's cost and the probe refills by itself.
    var sim = BootSim();
    var probe = Probe(sim, 501, default);
    Spawn(sim, 1);
    TicksToJump(sim, 1, Sector, 501);
    float after = probe.RipcordEnergy;
    Run(sim, 1, 300);
    float later = probe.RipcordEnergy;
    Run(sim, 1, 600);
    Check(
        MathF.Abs(after - 75f) < 0.1f && MathF.Abs(later - 85f) < 0.1f && probe.RipcordEnergy == 100f,
        "a scout takes 25 of a probe's 100 energy, and it refills at 1 a second to 100",
        $"energy wrong (after {after}, 10 s later {later}, 30 s later {probe.RipcordEnergy})"
    );
}
{
    // Ships that cost 60: one fits, the energy a countdown will take is spoken for, and a cancel gives it back.
    var sim = BootSim(c => c.Ships.First(x => x.ClassId == FlightModel.ClassScout).RipcordCost = 60f);
    var probe = Probe(sim, 501, default);
    for (int c = 1; c <= 2; c++)
        Spawn(sim, c);
    string Ask(int c)
    {
        sim.EnqueueRipcord(c, Sector, 501);
        return Say(Run(sim, c, 1));
    }
    string first = Ask(1),
        second = Ask(2);
    Check(
        first == "no notice" && Ship(sim, 1).RipEndTick != 0 && Ship(sim, 2).RipEndTick == 0 && second.Contains("in 20 s"),
        "a probe can't promise the same energy twice: the second ship is told 20 s",
        $"reservation wrong ({first} / {second})"
    );
    sim.EnqueueRipcord(1, Cancel, 0);
    sim.Step();
    Check(
        Ask(2) == "no notice" && Ship(sim, 2).RipEndTick != 0,
        "a cancelled countdown frees the energy it had claimed",
        "still refused after the cancel"
    );
    Run(sim, 2, 460);
    float left = probe.RipcordEnergy;
    string drained = Ask(1);
    Check(
        Ship(sim, 2).SectorId == 501 && left < 60f && drained.Contains("charging"),
        $"a drained probe ({left:0}) refuses the next ship until it refills",
        $"drained probe wrong (energy {left}, {drained})"
    );
    sim.EnqueueRipcord(1, Nearest, 0);
    sim.Step();
    var s = Ship(sim, 1);
    Check(
        s.RipEndTick != 0 && (s.RipTargetKind == Simulation.RipcordReceiver.Base),
        "nearest passes over a drained probe",
        $"nearest took the drained probe (base {(s.RipTargetKind == Simulation.RipcordReceiver.Base)}, end {s.RipEndTick})"
    );
}
{
    var sim = BootSim(c => c.Ships.First(x => x.ClassId == FlightModel.ClassScout).RipcordCost = 101f);
    Probe(sim, 501, default);
    Spawn(sim, 1);
    sim.EnqueueRipcord(1, Sector, 501);
    string big = Say(Run(sim, 1, 1));
    Check(big.Contains("can't hold enough"), "a ship that needs more than a full probe is told so", $"got: {big}");
}

// ---- 11b. Miners and constructors jump by themselves ------------------------------------------------------------------------------
{
    // Sectors in a row, 0-1-2-3: team 0 lives in 0, team 1 in 3, and the ore is in 2.
    Simulation Row(bool miners = false) =>
        BootSim(
            c =>
            {
                WorldSectorConfig Of(uint id, AsteroidKind rocks = AsteroidKind.None, byte? team = null) =>
                    new()
                    {
                        Id = id,
                        Asteroids = rocks,
                        Garrison = team is byte t ? new SectorGarrison { Team = t } : null,
                    };
                c.World.Sectors = [Of(0, team: 0), Of(1), Of(2, AsteroidKind.Field), Of(3, team: 1)];
                c.World.Links.Clear();
                c.World.Links.AddRange([new SectorLink(0, 1), new SectorLink(1, 2), new SectorLink(2, 3)]);
            },
            garrisons: false,
            miners: miners
        );
    // A constructor bought, launched and sent to a sector.
    Simulation.ShipSim Constructor(Simulation sim)
    {
        sim.World.TeamStates[0].Credits = 100_000;
        sim.EnqueueConstructorBuy(0, 1, 0);
        for (int i = 0; i < 3000 && sim.ConstructorSlotsView().All(c => c.Ship is null); i++)
            sim.Step();
        return sim.ConstructorSlotsView()[0].Ship!;
    }
    void Send(Simulation sim, Simulation.ShipSim s, uint sector)
    {
        sim.EnqueueCommandOrder(1, "Cmdr", 0, s.ShipId, targetKind: 4, targetId: 0, sector, default);
        for (int i = 0; i < 15; i++) // past its next decision
            sim.Step();
    }
    Vec3 far = new(0f, 0f, 700f);

    {
        var sim = Row();
        var s = Constructor(sim);
        Probe(sim, 2, far);
        Send(sim, s, 2);
        Check(s.RipEndTick == 0, "a constructor never jumps to a probe", "it is jumping to a probe");

        ulong id = sim.World.CreateBase(0, Receiver, 2, far);
        Send(sim, s, 2);
        uint ticks = s.RipEndTick - s.RipStartTick;
        bool started = s.RipEndTick != 0 && s.RipTargetKind == Simulation.RipcordReceiver.Base && s.RipTargetId == id;
        Check(
            started && ticks == 30 * Simulation.TickHz,
            "a constructor sent to a sector with a teleport receiver counts down 30 s to it",
            $"countdown {ticks} ticks, {s.RipTargetKind} {s.RipTargetId}"
        );
        Send(sim, s, 0);
        Check(
            s.RipEndTick == 0 && s.RipcordLeft == 0,
            "ordered to stay home instead, it drops the countdown",
            "still counting"
        );
        Send(sim, s, 2);
        uint start = s.RipStartTick;
        for (int i = 0; i < 1000 && s.SectorId != 2; i++)
            sim.Step();
        Check(
            s.SectorId == 2 && sim.Tick - start is >= 890 and <= 910 && s.RipEndTick == 0,
            "and jumps when the 30 s are up",
            $"in sector {s.SectorId} after {sim.Tick - start} ticks"
        );
    }
    {
        // A layer jumps like a constructor, and lays its load once it is there.
        var sim = Row();
        sim.World.TeamStates[0].Credits = 100_000;
        sim.EnqueueDroneBuy(0, (byte)sim.Content.Drones.ToList().FindIndex(d => d.Id == "caltrop-layer-drone"), 0);
        for (int i = 0; i < 3000 && sim.ConstructorSlotsView().All(c => c.Ship is null); i++)
            sim.Step();
        var s = sim.ConstructorSlotsView()[0].Ship!;
        sim.World.CreateBase(0, Receiver, 2, far);
        sim.EnqueueCommandOrder(1, "Cmdr", 0, s.ShipId, targetKind: 3, targetId: 0, 2, new Vec3(0f, 0f, -300f));
        for (int i = 0; i < 15; i++)
            sim.Step();
        uint ticks = s.RipEndTick - s.RipStartTick;
        for (int i = 0; i < 3000 && sim.Minefields.Count == 0; i++)
            sim.Step();
        Check(
            ticks == 30 * Simulation.TickHz && sim.Minefields.SingleOrDefault()?.SectorId == 2,
            "a layer sent to a spot there takes the same 30 s jump and lays its minefield",
            $"countdown {ticks} ticks, {sim.Minefields.Count} minefields, layer in sector {s.SectorId}"
        );
    }
    {
        // Not in the sector itself, but nearer to it than the drone is.
        var sim = Row();
        var s = Constructor(sim);
        sim.World.CreateBase(0, Receiver, 2, far);
        Send(sim, s, 1);
        Check(s.RipEndTick == 0, "one gate away, a receiver one gate past it is no help", "it is jumping past its target");
        Send(sim, s, 3);
        Check(
            s.RipEndTick != 0 && s.RipTargetSector == 2,
            "on the way to a sector without a receiver it jumps to the one nearest to it",
            $"end {s.RipEndTick}, target sector {s.RipTargetSector}"
        );
        // The receiver falls while it counts down.
        int at = sim.World.Bases.FindIndex(b => b.BaseTypeId == Receiver);
        sim.World.BaseHealth[at] = 0f;
        for (int i = 0; i < 10; i++)
            sim.Step();
        Check(
            s.RipEndTick == 0 && s.State.Vel.Length() > 1f,
            "when the receiver falls it flies on through the gates",
            $"end {s.RipEndTick}, speed {s.State.Vel.Length()}"
        );
    }
    {
        var sim = Row(miners: true);
        sim.World.CreateBase(0, Receiver, 2, far);
        sim.World.TeamStates[0].AuthorizedMiningSectors.Add(2);
        Simulation.ShipSim? miner = null;
        bool counted = false,
            gate = false;
        for (int i = 0; i < 2500 && miner?.SectorId != 2; i++)
        {
            sim.Step();
            miner = sim.MinerSlotsView().FirstOrDefault(m => m.Team == 0 && m.Ship is not null).Ship;
            counted |= miner is { RipEndTick: > 0 };
            gate |= miner?.SectorId == 1;
        }
        Check(
            miner?.SectorId == 2 && counted && !gate,
            "a miner ripcords to an ore field with a teleport receiver",
            $"miner in sector {miner?.SectorId}, counted down {counted}, went through the gate {gate}"
        );
    }
}

// ---- 12. Ships as receivers -----------------------------------------------------------------------------------------------------------
{
    // Two pilots' ships in 501: the receiver, and the ship that jumps to it.
    (Simulation, Simulation.ShipSim, Simulation.ShipSim) Pair(string receiver, string jumper)
    {
        var sim = BootSim(garrisons: false);
        byte Class(string name) => sim.Content.Ships.First(s => s.Name == name).ClassId;
        foreach (var d in sim.Content.Ships)
        {
            d.LaunchClassMask = 0;
            sim.World.TeamStates[0].UnlockedClasses.Add(d.ClassId);
        }
        sim.World.TeamStates[0].Credits = 100000;
        var r = Spawn(sim, 1, cls: Class(receiver));
        Park(r, 501, default);
        return (sim, r, Spawn(sim, 2, cls: Class(jumper)));
    }

    var (sim, carrier, scout) = Pair("Attack Carrier", "Scout");
    carrier.State.Vel = new Vec3(30f, 0f, 0f);
    float full = carrier.Pools.Energy;
    int ticks = TicksToJump(sim, 2, Sector, 501);
    float gap = (scout.State.Pos - carrier.State.Pos).Length();
    Check(
        ticks > 0 && scout.SectorId == 501 && gap < 120f && MathF.Abs((full - carrier.Pools.Energy) - 1000f) < 10f,
        $"a scout jumps to a friendly carrier, {gap:0} u off, and takes 1000 of its {full:0} energy",
        $"ticks {ticks}, sector {scout.SectorId}, gap {gap}, energy {full} -> {carrier.Pools.Energy}"
    );
    Check(
        (scout.State.Vel - carrier.State.Vel).Length() < 5f,
        "it arrives with the carrier's own velocity",
        $"arrived at {scout.State.Vel}, the carrier flies {carrier.State.Vel}"
    );

    (sim, carrier, _) = Pair("Attack Carrier", "Scout");
    carrier.Pools.Energy = 0f;
    sim.EnqueueRipcord(2, Sector, 501);
    string dry = Say(Run(sim, 2, 1));
    Check(dry.Contains("charging"), "a carrier short of energy refuses", $"got: {dry}");

    (sim, carrier, scout) = Pair("Attack Carrier", "Scout");
    sim.EnqueueRipcord(2, Sector, 501);
    sim.Step();
    carrier.Pools.Energy = 0f;
    sim.World.TeamStates[0].Credits = 0;
    string spent = Say(Run(sim, 2, 600, () => scout.RipEndTick == 0 || (carrier.Pools.Energy = 0f) != 0f));
    Check(
        spent.Contains("ran out of energy") && scout.SectorId == EmptySector,
        "a jump fails when the carrier's pilot has spent the energy meanwhile",
        $"got: {spent}, sector {scout.SectorId}"
    );

    (sim, _, _) = Pair("Attack Carrier", "Bomber");
    sim.EnqueueRipcord(2, Sector, 501);
    string heavy = Say(Run(sim, 2, 1));
    Check(heavy.Contains("No ripcord receiver"), "a bomber can't jump to a carrier", $"got: {heavy}");

    (sim, _, _) = Pair("Bomber", "Scout");
    sim.EnqueueRipcord(2, Sector, 501);
    string none = Say(Run(sim, 2, 1));
    Check(none.Contains("No ripcord receiver"), "no other ship is a receiver", $"got: {none}");

    foreach (string jumper in new[] { "Scout", "Bomber", "Devastator" })
    {
        (sim, var assault, var ship) = Pair("Assault Ship", jumper);
        float before = assault.Pools.Energy;
        Check(
            TicksToJump(sim, 2, Sector, 501) > 0 && ship.SectorId == 501 && assault.Pools.Energy < before - 500f,
            $"a {jumper} jumps to an Assault Ship, which pays for it",
            $"the {jumper} is in {ship.SectorId}, energy {before} -> {assault.Pools.Energy}"
        );
    }
    (sim, _, _) = Pair("Attack Carrier", "Assault Ship");
    sim.EnqueueRipcord(2, Sector, 501);
    Run(sim, 2, 30);
    Check(sim.Ships.All(s => s.RipEndTick == 0), "an Assault Ship can't jump itself", "it started a countdown");
}

// ---- 13. Determinism ------------------------------------------------------------------------------------------------------------------
{
    (Vec3, Quat) Once()
    {
        var sim = BootSim();
        var s = Spawn(sim, 1);
        sim.EnqueueRipcord(1, Nearest, 0);
        Run(sim, 1, 320);
        return (s.State.Pos, s.State.Rot);
    }
    var (a, b) = (Once(), Once());
    Check(a.Equals(b), "two identical runs end bit-identical", $"runs differ ({a} vs {b})");
}

Console.WriteLine(failures == 0 ? "ALL RIPCORD TESTS PASSED" : $"{failures} FAILURE(S)");
return failures == 0 ? 0 : 1;
