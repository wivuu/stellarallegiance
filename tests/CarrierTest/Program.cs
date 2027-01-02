// CarrierTest - ships that others land on (Simulation.Carriers.cs): the bay and the shield that closes it, the refit,
// the client's prediction of a flight through the bay, and the carrier drone. Boots the real Simulation from the
// stock content with PIGs, miners and fog off, in a sector that holds nothing else.

using SimServer.Content;
using SimServer.Sim;
using StellarAllegiance.Shared;
using static StellarAllegiance.Shared.Vec3;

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
const byte ShipyardType = 3;
const byte OrderShip = 0,
    OrderBase = 1,
    OrderPoint = 3,
    OrderSector = 4,
    OrderClear = 255;

Simulation Boot()
{
    var c = ContentLoader.Load(stockPath, worldPath);
    var world = new World(7, c.World, c.Bases[0].MaxHealth, c.Start, c.Ships, c.Bases);
    var sim = new Simulation(world, c)
    {
        PigsEnabled = false,
        MinersEnabled = false,
        FogEnabled = false,
    };
    sim.StartMatch();
    foreach (byte team in new byte[] { 0, 1 })
    {
        foreach (var s in c.Ships)
            world.TeamStates[team].UnlockedClasses.Add(s.ClassId);
        world.TeamStates[team].Credits = 100000;
        world.CreateBase(team, ShipyardType, EmptySector + 1 + team, default);
    }
    return sim;
}

string Say(Vec3 v) => $"({v.X:0.#}, {v.Y:0.#}, {v.Z:0.#})";

byte ClassOf(Simulation sim, string hull) => sim.Content.Ships.First(s => s.Name == hull).ClassId;

Simulation.ShipSim Fly(Simulation sim, int client, string hull, Vec3 at, byte team = 0)
{
    ulong yard = sim.World.Bases.First(b => b.Team == team && b.BaseTypeId == ShipyardType).Id;
    sim.EnqueueJoin(client, team, ClassOf(sim, hull), [], yard);
    sim.Step();
    var s = sim.Ships.First(x => x.OwnerClientId == client);
    Place(s, at);
    return s;
}

void Place(Simulation.ShipSim s, Vec3 at, Vec3 vel = default)
{
    s.SectorId = EmptySector;
    s.State.Pos = at;
    s.State.Vel = vel;
    s.State.Rot = Quat.Identity;
    s.State.AngVel = default;
}

// Fly straight ahead (+Z) for up to `ticks`, or until past `untilZ`. How many landings the pilot was told of.
int Ahead(Simulation sim, Simulation.ShipSim s, int ticks, float untilZ)
{
    int landings = 0;
    for (int i = 0; i < ticks && s.Alive && s.State.Pos.Z < untilZ; i++)
    {
        s.HeldInput = new ShipInputState { Thrust = 1f };
        sim.Step();
        landings += sim.Events.CarrierLandings.Count(l => l.Item1 == s.OwnerClientId);
    }
    s.HeldInput = default;
    return landings;
}

// The bay's axis is 2.5 u above the carrier's centre, and a ship comes in from behind.
var astern = new Vec3(0f, 2.5f, -120f);
const float PastBow = 80f;

// ---- 1. The shield is the bay door -------------------------------------------------------------------------------
{
    var sim = Boot();
    var carrier = Fly(sim, 1, "Attack Carrier", default);
    var scout = Fly(sim, 2, "Scout", astern);
    sim.Step();
    Check(
        !carrier.BayOpen && sim.ShieldCapacityFor(carrier) > 0f,
        "an Attack Carrier launches with its shield up and its bay closed",
        $"bay open {carrier.BayOpen}, shield {sim.ShieldCapacityFor(carrier)}"
    );
    int landings = Ahead(sim, scout, 300, PastBow);
    Check(
        landings == 0 && MathF.Abs(scout.State.Pos.Y) > 20f, // it slid off the hull, over or under
        "a raised shield keeps a friend out",
        $"landed {landings} times, got to {Say(scout.State.Pos)}"
    );

    sim.EnqueueShieldSwitch(1, true);
    Place(carrier, default);
    Place(scout, astern);
    sim.Step();
    Check(carrier is { BayOpen: true, Shield: 0f }, "lowering the shield opens the bay", $"shield {carrier.Shield}");
    var stats = scout.Stats;
    scout.Health = 1f;
    scout.State.Fuel = 0f;
    scout.Pools.Energy = 0f;
    scout.Pools.Ammo = 0;
    float hull = sim.Content.Ships.First(s => s.Name == "Scout").MaxHull;
    landings = Ahead(sim, scout, 300, PastBow);
    Check(
        landings == 1
            && scout.State.Pos.Z >= PastBow
            && scout.Health >= hull
            && scout.State.Fuel >= stats.MaxFuel * 0.9f
            && scout.Pools is { Energy: > 0f, Ammo: > 0 },
        "a friend flies in at the stern, is repaired, refuelled and rearmed once, and flies out at the bow untouched",
        $"landings {landings}, z {scout.State.Pos.Z:0}, hull {scout.Health}/{hull}, fuel {scout.State.Fuel}/{stats.MaxFuel}, "
            + $"energy {scout.Pools.Energy}, ammo {scout.Pools.Ammo}"
    );
    // It restocks what is free: a probe with a price was paid for once, at launch.
    sim.World.TeamStates[0].OwnedTechs.Add("ripcord-1");
    sim.EnqueueJoin(
        3,
        0,
        ClassOf(sim, "Scout"),
        [(7, 1), (2, 1)],
        sim.World.Bases.First(b => b.Team == 0 && b.BaseTypeId == ShipyardType).Id
    );
    sim.Step();
    var buyer = sim.Ships.First(x => x.OwnerClientId == 3);
    buyer.ProbeAmmo = buyer.MineAmmo = 0;
    Place(buyer, astern);
    landings = Ahead(sim, buyer, 300, PastBow);
    Check(
        landings == 1 && buyer is { ProbeAmmo: 0, MineAmmo: > 0 },
        "a carrier replaces the free packs that were used, and not the ones with a price",
        $"landings {landings}, probes {buyer.ProbeAmmo}, mines {buyer.MineAmmo}"
    );
    Check(
        carrier.State.Pos.Length() < 0.01f,
        "the carrier is not pushed by the ship in its bay",
        $"the carrier moved to {Say(carrier.State.Pos)}"
    );

    // The shield waits for a friend to leave, then starts from nothing.
    Place(scout, new Vec3(0f, 2.5f, 0f));
    sim.EnqueueShieldSwitch(1, false);
    sim.Step();
    bool waited = carrier.BayOpen;
    Place(scout, new Vec3(0f, 2.5f, 200f));
    sim.Step();
    Check(
        waited && !carrier.BayOpen && carrier.Shield < 0.05f * sim.ShieldCapacityFor(carrier),
        "a shield going up waits for the ship in the bay and then charges from nothing",
        $"waited {waited}, open {carrier.BayOpen}, shield {carrier.Shield}"
    );
    for (int i = 0; i < 90; i++)
        sim.Step();
    Check(carrier.Shield > 0f, "the raised shield charges", "the shield stayed at 0");
}

// ---- The carrier's own missiles leave the bow without meeting its hull or the bay ----------------------------------
{
    var sim = Boot();
    var carrier = Fly(sim, 1, "Attack Carrier", default);
    sim.EnqueueShieldSwitch(1, true);
    sim.Step();
    carrier.HeldInput = new ShipInputState { Firing2 = true };
    for (int i = 0; i < 90 && sim.Missiles.Count == 0; i++)
        sim.Step();
    var parts = sim.World.ShipHull(carrier.Class, false)!.Value.Bay!.Parts;
    bool fired = sim.Missiles.Count > 0;
    // From the rack straight ahead, as wide as a ship, so a model a few units across clears too.
    var rack = sim
        .Content.Ships.First(s => s.Name == "Attack Carrier")
        .Hardpoints.FirstOrDefault(h => h.Mount == WeaponMountKind.Missile);
    bool clear =
        fired
        && rack is not null
        && Enumerable
            .Range(0, 100)
            .All(step =>
                parts.All(p =>
                    !Collide.SphereVsHull(
                        new Vec3(rack.OffX, rack.OffY, rack.OffZ + step),
                        1f,
                        p,
                        default,
                        Quat.Identity,
                        1f,
                        out _,
                        out _
                    )
                )
            );
    // The bay's floor is the door's lower edge, 2.4 u under the carrier's centre.
    Check(
        clear && rack!.OffY < -3.5f,
        "an Attack Carrier fires a missile from under its bow, clear of its hull and below the bay",
        $"fired {fired}, rack at {(rack is null ? "none" : Say(new Vec3(rack.OffX, rack.OffY, rack.OffZ)))}"
    );
}

// ---- 2. Who may land ---------------------------------------------------------------------------------------------
{
    int Try(string hull, byte team)
    {
        var sim = Boot();
        Fly(sim, 1, "Attack Carrier", default);
        sim.EnqueueShieldSwitch(1, true);
        var ship = Fly(sim, 2, hull, astern, team);
        return Ahead(sim, ship, 600, PastBow);
    }
    var may = new[] { "Scout", "Lt Interceptor", "Adv Fighter", "Fighter/Bomber", "Gunship", "Bomber", "Hvy Bomber" };
    var refused = may.Where(h => Try(h, 0) != 1).ToList();
    Check(refused.Count == 0, $"{may.Length} light hulls land", $"these didn't land once: {string.Join(", ", refused)}");
    Check(Try("Devastator", 0) == 0, "a capital ship doesn't land", "a Devastator landed");
    Check(Try("Scout", 1) == 0, "an enemy is not served", "an enemy scout landed");
}

// ---- 3. Missiles and packs come back, and what was picked up stays ------------------------------------------------
{
    var sim = Boot();
    Fly(sim, 1, "Attack Carrier", default);
    sim.EnqueueShieldSwitch(1, true);
    var ship = Fly(sim, 2, "Bomber", astern);
    var (missiles, chaff) = (ship.MissileAmmo, ship.ChaffAmmo);
    ship.MissileAmmo = 0;
    ship.ChaffAmmo = 0;
    uint rack = ship.MountWeaponIds?.FirstOrDefault(IsRack) is > 0 and var mounted
        ? mounted
        : sim.Content.Weapons.First(w => IsRack(w.WeaponId)).WeaponId;
    ship.Hold = [(ItemKind.Missiles, rack, 1)];
    Ahead(sim, ship, 600, PastBow);
    Check(ship.Hold is [(ItemKind.Missiles, _, > 1)], "a rack in the hold is filled up too", $"{ship.Hold[0]}");
    bool IsRack(uint id) =>
        sim.Content.Weapons.Any(w => w.WeaponId == id && w.Kind == WeaponKind.Missile && w.MagazineSize > 1);
    Check(
        missiles > 0 && ship.MissileAmmo == missiles && ship.ChaffAmmo == chaff,
        $"missiles ({missiles}) and chaff ({chaff}) are back to what it launched with",
        $"missiles {ship.MissileAmmo}/{missiles}, chaff {ship.ChaffAmmo}/{chaff}"
    );
    ship.MissileAmmo = (byte)(missiles + 1);
    Place(ship, astern);
    sim.Step();
    Ahead(sim, ship, 600, PastBow);
    Check(ship.MissileAmmo == missiles + 1, "a refit takes nothing away", $"missiles {ship.MissileAmmo}");

    // A captured gun outlasts the carrier and then the dock at home.
    var scout = Fly(sim, 3, "Scout", astern);
    uint gat3 = sim.Content.Weapons.First(w => w.Name == "PW Gat Gun 3").WeaponId;
    (scout.MountWeaponIds ??= [0, HardpointDef.NoWeapon])[0] = gat3;
    int landed = Ahead(sim, scout, 600, PastBow);
    var home = sim.World.Bases.First(b => b.Team == 0);
    var door = sim.World.BaseDockFacesOf(home.BaseTypeId)[sim.World.BaseLargestDockFaceOf(home.BaseTypeId)];
    (scout.SectorId, scout.State.Pos, scout.State.Vel) = (home.SectorId, home.Pos + door.Center, door.Normal * 5f);
    for (int i = 0; i < 5 && sim.Ships.Contains(scout); i++)
        sim.Step();
    bool docked = !sim.Ships.Contains(scout);
    sim.EnqueueJoin(3, 0, ClassOf(sim, "Scout"), [], 0, [(0, gat3)]);
    sim.Step();
    var again = sim.Ships.First(x => x.OwnerClientId == 3);
    Check(
        landed == 1 && docked && again.MountWeaponIds?[0] == gat3,
        "a captured gun is still there after a landing on a carrier and a dock at home",
        $"landed {landed}, docked {docked}, mounts [{string.Join(",", again.MountWeaponIds ?? [])}]"
    );

    uint other = ship.ChaffCargoId + 1000; // another line in the one chaff bay
    (ship.ChaffCargoId, ship.ChaffAmmo) = (other, 1);
    Place(ship, astern);
    sim.Step();
    Ahead(sim, ship, 600, PastBow);
    Check(
        ship.ChaffCargoId == other && ship.ChaffAmmo == 1,
        "decoys of another line keep the chaff bay",
        $"{ship.ChaffAmmo} of line {ship.ChaffCargoId}"
    );
}

// ---- 4. What the pilot predicts is what the server does ------------------------------------------------------------
// The client's own step (Integrate, then the ship-vs-ship share against the carrier's pose) next to the server's, on
// the way through a carrier that moves and turns, off the bay's axis so the walls are touched too.
{
    (float Error, int Touches) Compare(float x)
    {
        var sim = Boot();
        var carrier = Fly(sim, 1, "Attack Carrier", default);
        sim.EnqueueShieldSwitch(1, true);
        var ship = Fly(sim, 2, "Scout", new Vec3(x, 2.5f, -90f));
        carrier.State.Vel = new Vec3(0f, 0f, 20f);
        carrier.HeldInput = new ShipInputState { Thrust = 0.4f, Yaw = 0.05f };
        var hull = sim.World.ShipHull(ship.Class, false)!.Value;
        var big = sim.World.ShipHull(carrier.Class, false)!.Value;
        var input = new ShipInputState { Thrust = 1f };
        sim.Step();
        float worst = 0f;
        int touches = 0;
        for (int i = 0; i < 150; i++)
        {
            var predicted = ship.State;
            ship.HeldInput = input;
            sim.Step();
            predicted = FlightModel.Integrate(predicted, input, ship.Stats);
            // The carrier's authoritative pose for this tick, as a snapshot dead-reckoned to it would give.
            var other = new Collide.MovingShip(
                carrier.State.Pos,
                carrier.State.Rot,
                carrier.State.Vel,
                carrier.State.Mass,
                big.Hull,
                big.BoundingRadius,
                carrier.BayOpen ? big.Bay!.Parts : null
            );
            if (
                Collide.ResolveShipsLocal(
                    ref predicted,
                    World.ShipRadius,
                    hull.Hull,
                    hull.BoundingRadius,
                    [other],
                    CollisionConfig.CollisionRestitution,
                    out _
                )
            )
                touches++;
            worst = MathF.Max(worst, (predicted.Pos - ship.State.Pos).Length());
        }
        return (worst, touches);
    }
    var clean = Compare(0f);
    Check(
        clean is { Touches: 0, Error: < 0.001f },
        "through the middle of a moving bay the prediction touches nothing and never strays",
        $"touches {clean.Touches}, worst error {clean.Error}"
    );
    var scrape = Compare(9.5f);
    Check(
        scrape is { Touches: > 0, Error: < 0.5f },
        $"scraping the wall ({scrape.Touches} ticks) the prediction stays within {scrape.Error:0.00} u a tick",
        $"touches {scrape.Touches}, worst error {scrape.Error}"
    );
}

// ---- 5. The carrier drone ------------------------------------------------------------------------------------------
{
    var sim = Boot();
    var ts = sim.World.TeamStates[0];
    var drones = sim.Content.Drones;
    byte Drone(string id) => (byte)drones.ToList().FindIndex(d => d.Id == id);
    Simulation.ShipSim? TheDrone() => sim.Ships.FirstOrDefault(s => s.Kind == ShipKind.Carrier && s.Team == 0 && s.Alive);
    void Step(int seconds, Func<bool>? until = null)
    {
        for (int i = 0; i < seconds * 30 && !(until?.Invoke() ?? false); i++)
            sim.Step();
    }
    List<string> Order(ulong ship, byte kind, ulong id, uint sector = 0, Vec3 pos = default)
    {
        sim.EnqueueCommandOrder(1, "Cmdr", 0, ship, kind, id, sector, pos);
        sim.Step();
        return sim.Events.OrderNotices.Select(n => n.Item2).ToList();
    }

    int before = ts.Credits;
    sim.EnqueueDroneBuy(0, Drone("enh-carrier-drone"), 0);
    sim.Step();
    Check(ts.Credits == before, "an Enh Carrier waits for its research", "it was sold without the research");
    sim.EnqueueDroneBuy(0, Drone("carrier-drone"), 0);
    sim.Step();
    Check(before - ts.Credits is 4000, "a Carrier costs 4000", $"charged {before - ts.Credits}");
    Step(150, () => TheDrone() is not null);
    var drone = TheDrone();
    Check(
        drone is { BayOpen: true, OwnerClientId: -1 } && drone.Class == ClassOf(sim, "Carrier"),
        "it launches by itself with its bay open",
        "no carrier drone launched, or with its bay closed"
    );
    if (drone is not null)
    {
        // Its orders name real sectors, so this part flies in one: straight ahead from where it launched.
        Vec3 goal = drone.State.Pos + drone.State.Rot.Rotate(new Vec3(0f, 0f, 700f));
        Order(drone.ShipId, OrderPoint, 0, drone.SectorId, goal);
        Step(60, () => (drone.State.Pos - goal).Length() < 45f && drone.State.Vel.Length() < 2f);
        Check(
            (drone.State.Pos - goal).Length() < 50f,
            "it goes where it is told and stops",
            $"{Say(drone.State.Pos - goal)} off"
        );
        Vec3 held = drone.State.Pos;
        Step(20);
        Check((drone.State.Pos - held).Length() < 15f, "it holds there", $"it drifted {Say(drone.State.Pos - held)}");
        float edge = sim.World.SectorRadius(drone.SectorId);
        Order(drone.ShipId, OrderPoint, 0, drone.SectorId, Normalize(drone.State.Pos) * (edge + 2000f));
        float outermost = 0f;
        Step(150, () => (outermost = MathF.Max(outermost, drone.State.Pos.Length())) > edge);
        Check(
            outermost > edge - 100f && outermost < edge,
            "a point beyond the sector's edge takes it no farther than the edge",
            $"it got {outermost:0} u out, the edge is at {edge:0}"
        );
        uint next = sim.World.Alephs.First(g => g.SectorId == drone.SectorId).DestSectorId;
        Order(drone.ShipId, OrderSector, 0, next);
        Step(300, () => drone.SectorId == next && drone.State.Vel.Length() < 2f);
        Check(
            drone.SectorId == next && drone.State.Vel.Length() < 2f,
            "a sector order takes it through the gate",
            $"in sector {drone.SectorId}, wanted {next}, flying {Say(drone.State.Vel)}"
        );

        Place(drone, default);
        var lead = Fly(sim, 3, "Scout", new Vec3(800f, 0f, 600f));
        Order(drone.ShipId, OrderShip, lead.ShipId);
        Step(60, () => (drone.State.Pos - lead.State.Pos).Length() < 200f);
        Check(
            (drone.State.Pos - lead.State.Pos).Length() < 200f,
            "it keeps up with a friendly ship",
            $"{(drone.State.Pos - lead.State.Pos).Length():0} u away"
        );
        var foe = Fly(sim, 4, "Scout", new Vec3(0f, 900f, 0f), team: 1);
        string refusal = string.Join(" | ", Order(drone.ShipId, OrderShip, foe.ShipId));
        Check(refusal.Contains("friendly ships only"), "it attacks nobody", $"got: {refusal}");
        Order(drone.ShipId, OrderClear, 0);
        held = drone.State.Pos;
        Step(20);
        Check(
            (drone.State.Pos - held).Length() < 90f && drone.State.Vel.Length() < 5f,
            "a cleared order stops it where it is",
            $"{Say(held)} -> {Say(drone.State.Pos)}, still flying {Say(drone.State.Vel)}"
        );

        // A station can be captured: a Shipyard that changes sides on the way there is no longer its business.
        ulong lost = sim.World.CreateBase(0, ShipyardType, EmptySector, new Vec3(0f, 6000f, 0f));
        Order(drone.ShipId, OrderBase, lost);
        Step(40, () => drone.State.Vel.Length() > 10f);
        bool onItsWay = drone.State.Vel.Length() > 5f;
        int site = sim.World.Bases.FindIndex(b => b.Id == lost);
        sim.World.Bases[site] = sim.World.Bases[site] with { Team = 1 };
        Step(20);
        Check(
            onItsWay && drone.Alive && drone.State.Vel.Length() < 5f,
            "a Shipyard captured on the way there ends the order",
            $"on its way {onItsWay}, now flying {Say(drone.State.Vel)}"
        );
        Place(drone, default);

        // A Shipyard repairs it, and turns it into the newest one its team has.
        ulong yard = sim.World.CreateBase(0, ShipyardType, EmptySector, new Vec3(0f, 0f, 1600f));
        ts.OwnedTechs.Add("enh-carrier");
        drone.Health = 100f;
        ulong old = drone.ShipId;
        Order(old, OrderBase, yard);
        Step(180, () => TheDrone() is { } d && d.ShipId != old);
        var back = TheDrone();
        Check(
            back is not null && back.ShipId != old && back.Class == ClassOf(sim, "Enh Carrier") && back.Health > 1000f,
            "ordered to a Shipyard it docks, and comes out whole and as an Enh Carrier",
            $"ship {old} -> {back?.ShipId}, class {back?.Class}, hull {back?.Health}"
        );
        Check(sim.ConstructorStatesView().Count == 1, "it is still one drone", $"{sim.ConstructorStatesView().Count} slots");
        if (back is not null)
        {
            back.Health = 0f;
            Step(1);
            Check(
                TheDrone() is null && sim.ConstructorStatesView().Count == 0,
                "a destroyed drone is gone for good",
                $"ship {TheDrone()?.ShipId}, hull {back.Health}, alive {back.Alive}, {sim.ConstructorStatesView().Count} slots"
            );
        }
        ts.Credits = 100000;
        sim.EnqueueDroneBuy(0, Drone("carrier-drone"), 0);
        sim.Step();
        Check(ts.Credits == 100000, "the old Carrier is off the list after the research", "it was still sold");
    }
}

Console.WriteLine(failures == 0 ? "ALL CARRIER TESTS PASSED" : $"{failures} FAILURE(S)");
return failures == 0 ? 0 : 1;
