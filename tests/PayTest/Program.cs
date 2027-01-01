// PayTest: a side's income split among its pilots, and what they do with it (server/Sim/Wallets.cs).

using Allegiance.Factions.Model;
using Allegiance.Factions.Validation;
using SimServer.Content;
using SimServer.Sim;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;
using StellarAllegiance.Ui;

int failures = 0;
void Check(bool cond, string pass, string fail)
{
    Console.WriteLine(cond ? $"PASS: {pass}" : $"FAIL: {fail}");
    if (!cond)
        failures++;
}

string core = Path.Combine(AppContext.BaseDirectory, "content", "core");
const int Income = 525;
const byte Scout = FlightModel.ClassScout;
const uint RipcordProbe = 7; // 500 each
const uint RescueProbe = 9; // 250 each
const uint EwsProbe = 4; // free
const uint ProxMine = 2;
const uint Resonator = 49; // 1000 a missile

// ---- the split ----
{
    var sim = Boot(1, 2, 3, 4);
    int pool = Pool(sim);
    PayDay(sim);
    Check(
        Pool(sim) == pool + Income && All(sim, 1, 2, 3, 4) == 0,
        "everyone starts out donating: the pool gets it all",
        $"pool +{Pool(sim) - pool}, wallets {All(sim, 1, 2, 3, 4)}"
    );
    sim.EnqueueDonate(1, false);
    sim.EnqueueDonate(2, false);
    pool = Pool(sim);
    PayDay(sim);
    Check(
        sim.Wallets.BalanceOf(1) == 131 && sim.Wallets.BalanceOf(2) == 131 && Pool(sim) == pool + Income - 262,
        "two of four keep their quarter, and the pool gets the rest, to the credit",
        $"{sim.Wallets.BalanceOf(1)}, {sim.Wallets.BalanceOf(2)}, pool +{Pool(sim) - pool}"
    );
    Check(
        sim.World.TeamStates[1].Credits == sim.Content.Start.StartingCredits + 2 * Income,
        "a side without pilots gets all of it",
        $"{sim.World.TeamStates[1].Credits}"
    );
}

// ---- ships ----
{
    var sim = Boot(1, 2);
    sim.Content.Ships.First(s => s.ClassId == Scout).Cost = 400;
    sim.EnqueueDonate(1, false);
    PayDay(sim); // 262 in the wallet
    int pool = Pool(sim);
    var ship = Fly(sim, 1);
    Check(
        sim.Wallets.BalanceOf(1) == 0 && Pool(sim) == pool - 138 && ship is { PaidCost: 400, PaidFromWallet: 262 },
        "a ship takes the pilot's wallet first, then the pool",
        $"wallet {sim.Wallets.BalanceOf(1)}, pool {Pool(sim) - pool}, ship {ship.PaidCost}/{ship.PaidFromWallet}"
    );
    Dock(sim, ship);
    Check(
        !sim.Ships.Any(s => s.OwnerClientId == 1) && sim.Wallets.BalanceOf(1) == 262 && Pool(sim) == pool,
        "docking it gives each their part back",
        $"wallet {sim.Wallets.BalanceOf(1)}, pool {Pool(sim) - pool}"
    );
    sim.World.TeamStates[0].Credits = 137;
    sim.EnqueueJoin(1, 0, Scout);
    sim.Step();
    Check(
        !sim.Ships.Any(s => s.OwnerClientId == 1) && sim.Wallets.BalanceOf(1) == 262 && Pool(sim) == 137,
        "one credit short of both together buys nothing, and costs nothing",
        $"wallet {sim.Wallets.BalanceOf(1)}, pool {Pool(sim)}"
    );
    sim.World.TeamStates[0].Credits = 138;
    Fly(sim, 1);
    Check(Pool(sim) == 0 && sim.Wallets.BalanceOf(1) == 0, "the two together just pay it", $"pool {Pool(sim)}");
}

// ---- what a ship carries ----
{
    // Two probes in the bay and two more among the spares.
    var sim = Boot(1, 2);
    sim.EnqueueDonate(1, false);
    PayDay(sim); // 262 in the wallet
    int pool = Pool(sim);
    var spare = (ItemKind.Cargo, RipcordProbe, (byte)1);
    var ship = FlyWith(sim, 1, Scout, [(RipcordProbe, 2)], spares: [spare, spare]);
    Check(
        ship is { PaidCost: 2000, PaidFromWallet: 262 } && Pool(sim) == pool - 1738,
        "every probe aboard is paid for, the spares too, wallet first",
        $"{ship.PaidCost}/{ship.PaidFromWallet}, pool {Pool(sim) - pool}"
    );
    Dock(sim, ship);
    Check(
        sim.Wallets.BalanceOf(1) == 262 && Pool(sim) == pool,
        "docking with all of them pays it all back",
        $"wallet {sim.Wallets.BalanceOf(1)}, pool {Pool(sim) - pool}"
    );

    // One is set down and one is dropped; a teammate who carried none picks that one up.
    ship = FlyWith(sim, 1, Scout, [(RipcordProbe, 2)], spares: [spare, spare]);
    var mate = FlyWith(sim, 2, Scout, [(RipcordProbe, 1)]);
    Empty(ship);
    Empty(mate);
    Deploy(sim, ship);
    Deploy(sim, mate);
    Check(
        ship is { PaidCost: 1500, ProbeAmmo: 1 } && mate is { PaidCost: 0, ProbeAmmo: 0 },
        "a probe set down is not paid back",
        $"{ship.PaidCost} with {ship.ProbeAmmo}, {mate.PaidCost} with {mate.ProbeAmmo}"
    );
    sim.EnqueueLoadoutAction(
        1,
        new LoadoutActionMessage
        {
            Action = LoadoutActionMessage.ActionDrop,
            HoldIndex = 0,
            ItemId = RipcordProbe,
        }
    );
    sim.Step();
    Check(ship.PaidCost == 1000, "nor is one that was dropped", $"{ship.PaidCost}");
    mate.State.Pos = sim.Salvage[0].Pos;
    sim.Step();
    sim.Step();
    Check(
        mate is { ProbeAmmo: 1, PaidCost: 0 },
        "one picked up earns nothing, whoever paid for it",
        $"{mate.ProbeAmmo} aboard, {mate.PaidCost}"
    );

    // Out of the spares into the bay: still the same probes.
    Deploy(sim, ship);
    Check(
        ship is { PaidCost: 500, ProbeAmmo: 1, Hold.Count: 0 },
        "a spare that moves into the bay stays paid for",
        $"{ship.PaidCost}, {ship.ProbeAmmo} in the bay"
    );
    pool = Pool(sim);
    Dock(sim, ship);
    Check(
        sim.Wallets.BalanceOf(1) == 262 && Pool(sim) == pool + 238,
        "what is left goes to the wallet first, then to the pool",
        $"wallet {sim.Wallets.BalanceOf(1)}, pool +{Pool(sim) - pool}"
    );
}
{
    // Money, and the loadout the server falls back to.
    var sim = Boot(1);
    sim.World.TeamStates[0].Credits = 499;
    sim.EnqueueJoin(1, 0, Scout, [(RipcordProbe, 1)]);
    sim.Step();
    Check(
        !sim.Ships.Any(s => s.OwnerClientId == 1) && Pool(sim) == 499,
        "a load nobody can pay for doesn't launch, and costs nothing",
        $"pool {Pool(sim)}"
    );
    var ship = FlyWith(sim, 1, Scout, [(RipcordProbe, 200)]); // over the payload limit
    Check(
        ship is { PaidCost: 0, PaidLoad: null, ProbeCargoId: EwsProbe } && Pool(sim) == 499,
        "a refused load launches as the hull comes, and is charged as that",
        $"{ship.PaidCost}, probe line {ship.ProbeCargoId}"
    );
    sim = Boot(1);
    sim.World.TeamStates[0].OwnedTechs.Add("ripcord-2");
    sim.Content.Weapons.First(w => w.WeaponId == 45).RoundPrice = 600;
    ship = FlyWith(sim, 1, Scout, [(RipcordProbe, 1)]);
    Check(ship.PaidCost == 600, "the price is that of the model the side has", $"{ship.PaidCost}");
}
{
    // A missile: the rack and a spare one.
    var sim = Boot(1);
    var hull = sim.Content.Ships.First(s => s.Name == "Hvy Bomber");
    sim.World.TeamStates[0].UnlockedClasses.Add(hull.ClassId);
    int pool = Pool(sim);
    var ship = FlyWith(
        sim,
        1,
        hull.ClassId,
        [],
        [((byte)4, Resonator)],
        [(ItemKind.Missiles, Resonator, (byte)1), (ItemKind.Missiles, Resonator, (byte)1)]
    );
    Check(
        ship.PaidCost == hull.Cost + 3000 && Pool(sim) == pool - hull.Cost - 3000,
        "a resonator costs 1000, in the rack or in the hold",
        $"{ship.PaidCost} with {ship.MissileAmmo} and {ship.Hold?.Count} spare"
    );
    ship.MissileAmmo--; // away
    sim.Step();
    Check(ship.PaidCost == hull.Cost + 2000, "one that was fired is not paid back", $"{ship.PaidCost}");
}

{
    // A free ship that is too expensive for what it carries: asked for, paid by a teammate, and launched.
    var sim = Short(out int pool); // 250 in the pool, 400 and 300 with the teammates
    sim.Content.Ships.First(s => s.ClassId == Scout).Cost = 0;
    sim.EnqueueJoin(1, 0, Scout, [(RipcordProbe, 1)]);
    sim.Step();
    Check(!sim.Ships.Any(s => s.OwnerClientId == 1) && Pool(sim) == pool, "250 is not enough for a probe", $"{Pool(sim)}");
    sim.EnqueueAsk(1, Scout, 250);
    sim.Step();
    Check(
        sim.Events.MoneyRequests.SequenceEqual([(1, (byte)0, Scout, 250)]),
        "a pilot can ask for what a free ship's load costs",
        Asked(sim)
    );
    sim.EnqueuePayFor(2, 1, 250);
    sim.Step();
    Check(Over(sim) && sim.Wallets.BalanceOf(1) == 250, "a teammate pays it", $"{sim.Wallets.BalanceOf(1)}, {Asked(sim)}");
    var ship = FlyWith(sim, 1, Scout, [(RipcordProbe, 1)]);
    Check(
        ship is { PaidCost: 500, PaidFromWallet: 250, ProbeAmmo: 1 } && Pool(sim) == 0 && sim.Wallets.BalanceOf(1) == 0,
        "and it is just enough to launch with the probe",
        $"{ship.PaidCost}/{ship.PaidFromWallet}, pool {Pool(sim)}"
    );
}

{
    // Captured: the side can't make them, so they fly again for free and pay nothing back.
    var sim = Boot(1);
    var side = sim.World.TeamStates[0];
    side.OwnedTechs.Remove("ripcord-1");
    side.OwnedTechs.Remove("resonator-1");
    var bomber = sim.Content.Ships.First(s => s.Name == "Hvy Bomber");
    side.UnlockedClasses.Add(bomber.ClassId);
    (byte, uint, byte)[] spare = [(ItemKind.Cargo, RipcordProbe, 1), (ItemKind.Missiles, Resonator, 1)];

    var ship = FlyWith(sim, 1, Scout, []);
    ship.Hold = [(ItemKind.Cargo, RipcordProbe, 1), (ItemKind.Missiles, Resonator, 1)]; // picked up on the way
    Dock(sim, ship);
    int pool = Pool(sim);
    for (int i = 1; i <= 2; i++)
    {
        ship = FlyWith(sim, 1, Scout, [], spares: spare);
        Check(
            ship is { PaidCost: 0, PaidLoad: null, Hold.Count: 2 } && Pool(sim) == pool,
            $"a captured probe and resonator fly for free, launch {i}",
            $"{ship.PaidCost}, {ship.Hold?.Count} in the hold, pool {Pool(sim) - pool}"
        );
        Dock(sim, ship);
        Check(Pool(sim) == pool, $"and docking pays nothing for them, launch {i}", $"pool {Pool(sim) - pool}");
    }

    side.Credits = bomber.Cost - 1;
    sim.EnqueueJoin(1, 0, bomber.ClassId, [], 0, [((byte)4, Resonator)], null, null);
    sim.Step();
    Check(!sim.Ships.Any(s => s.OwnerClientId == 1), "one credit short of the ship", "it launched");
    side.Credits++;
    ship = FlyWith(sim, 1, bomber.ClassId, [], [((byte)4, Resonator)]);
    Check(
        ship.PaidCost == bomber.Cost && ship.MissileAmmo == 1 && ship.MountWeaponIds![2] == Resonator && Pool(sim) == 0,
        "a launch nobody could pay for doesn't lose them, and the ship alone is paid for",
        $"{ship.PaidCost}, [{string.Join(",", ship.MountWeaponIds ?? [])}]"
    );
    side.OwnedTechs.Add("resonator-1"); // researched meanwhile
    Dock(sim, ship);
    Check(Pool(sim) == bomber.Cost, "it isn't paid back once the side can make it either", $"{Pool(sim)}");
    side.Credits = 10_000;
    ship = FlyWith(sim, 1, bomber.ClassId, [], [((byte)4, Resonator)]);
    Check(ship.PaidCost == bomber.Cost + 1000, "but from then on it costs what it costs", $"{ship.PaidCost}");
}

// ---- the hangar adds up the same ----
{
    var sim = Boot(1);
    foreach (var s in sim.Content.Ships)
        sim.World.TeamStates[0].UnlockedClasses.Add(s.ClassId);
    sim.World.TeamStates[0].Credits = 100_000;
    var weapons = sim.Content.Weapons.ToDictionary(w => w.WeaponId);

    void Same(string hullName, Action<LoadoutState, ShipClassDef> pick, int load)
    {
        var hull = sim.Content.Ships.First(s => s.Name == hullName);
        var state = new LoadoutState();
        state.SeedDefaults(hull.ClassId, hull);
        pick(state, hull);
        // DefRegistry.ItemPrice, at the first tier.
        int Price(byte kind, uint id) =>
            kind switch
            {
                ItemKind.Missiles => weapons[id].RoundPrice * hull.MagazineOf(weapons[id]),
                ItemKind.Cargo => weapons.Values.Where(w => w.CargoId == id).Sum(w => w.RoundPrice),
                _ => 0,
            };
        int hangar = hull.Cost + state.LoadCost(hull.ClassId, hull, weapons.GetValueOrDefault, Price);
        var ship = FlyWith(
            sim,
            1,
            hull.ClassId,
            state.CargoFor(hull.ClassId),
            state.WeaponOverridesFor(hull.ClassId, hull.Hardpoints),
            state.SparesFor(hull.ClassId, hull).Select(i => (i.Kind, i.ItemId, i.Count)).ToArray()
        );
        Check(
            hangar == ship.PaidCost && hangar == hull.Cost + load,
            $"{hullName}: the hangar says {hangar}, and that is charged",
            $"the hangar says {hangar}, charged {ship.PaidCost}, expected {hull.Cost + load}"
        );
        sim.EnqueueLeave(1);
        sim.Step();
        sim.EnqueueSide(1, 0);
        sim.Step();
    }

    Same("Scout", (_, _) => { }, 0);
    Same(
        "Scout",
        (state, hull) =>
        {
            state.SetCargoCount(hull.ClassId, EwsProbe, 0);
            state.SetCargoCount(hull.ClassId, ProxMine, 1); // room for two probes
            state.SetCargoCount(hull.ClassId, RescueProbe, 2);
            state.SetSpare(hull.ClassId, 1, (ItemKind.Cargo, RipcordProbe));
        },
        1000
    );
    Same(
        "Hvy Bomber",
        (state, hull) =>
        {
            state.Assign(hull.ClassId, 4, Resonator);
            state.SetSpare(hull.ClassId, 0, (ItemKind.Missiles, Resonator));
        },
        2000
    );
}

// ---- leaving ----
{
    var sim = Boot(1, 2);
    sim.EnqueueDonate(1, false);
    PayDay(sim);
    int pool = Pool(sim);
    sim.EnqueueSide(1, 1);
    sim.Step();
    Check(
        Pool(sim) == pool + 262 && sim.Wallets.Of(1) is { Team: 1, Balance: 0, Donates: true },
        "what a pilot had stays with the side they leave",
        $"pool +{Pool(sim) - pool}, {sim.Wallets.Of(1)}"
    );

    sim.EnqueueDonate(2, false);
    PayDay(sim); // alone now: all of it
    Fly(sim, 2);
    pool = Pool(sim);
    sim.EnqueueDetach(2, "token");
    sim.Step();
    sim.EnqueueReclaim(9, "token");
    sim.Step();
    Check(
        sim.Wallets.BalanceOf(9) == Income && sim.Wallets.Of(2) is null && Pool(sim) == pool,
        "a pilot who drops in flight and comes back has their money",
        $"wallet {sim.Wallets.BalanceOf(9)}, pool +{Pool(sim) - pool}"
    );
    sim.EnqueueDetach(9, "again");
    for (int i = 0; i < 6 * Simulation.TickHz; i++)
        sim.Step();
    Check(
        sim.Wallets.Of(9) is null && Pool(sim) == pool + Income,
        "one who doesn't leaves it to the side",
        $"pool +{Pool(sim) - pool}"
    );
}

// ---- a pilot who dropped, and whose ship is gone too ----
{
    var sim = Boot(1, 2);
    sim.EnqueueDonate(1, false);
    PayDay(sim);
    int pool = Pool(sim);
    var ship = Fly(sim, 1);
    sim.EnqueueDetach(1, "token");
    sim.Step();
    Dock(sim, ship);
    sim.EnqueueReclaim(9, "token");
    sim.Step();
    Check(
        sim.Wallets.Of(1) is null && sim.Wallets.Of(9) is null && Pool(sim) == pool + 262,
        "a pilot whose ship docked without them leaves their money to the side",
        $"{sim.Wallets.Of(1)}, {sim.Wallets.Of(9)}, pool +{Pool(sim) - pool}"
    );

    Fly(sim, 2);
    sim.EnqueueDetach(2, "late");
    sim.Step();
    sim.ReturnToLobby();
    Check(sim.Wallets.Of(2) is null, "a match that ends meanwhile forgets them", $"{sim.Wallets.Of(2)}");
}

// ---- gifts ----
{
    var sim = Boot(1, 2);
    sim.EnqueueSide(3, 1);
    sim.EnqueueDonate(1, false);
    PayDay(sim);
    int pool = Pool(sim);
    sim.EnqueueGift(1, 2, 100);
    sim.EnqueueGift(1, 3, 100); // on the other side
    sim.EnqueueGift(1, 2, -50);
    sim.Step();
    Check(
        sim.Wallets.BalanceOf(1) == 162 && sim.Wallets.BalanceOf(2) == 100 && sim.Wallets.BalanceOf(3) == 0,
        "a pilot can give to a teammate, not to an enemy, and not take",
        $"{sim.Wallets.BalanceOf(1)}, {sim.Wallets.BalanceOf(2)}, {sim.Wallets.BalanceOf(3)}"
    );
    Check(
        sim.Events.Gifts.SequenceEqual([(1, 2, 100)]),
        "only the gift that went through is told",
        $"{sim.Events.Gifts.Count}"
    );
    sim.EnqueueGift(1, -1, 1000);
    sim.Step();
    Check(
        sim.Wallets.BalanceOf(1) == 0 && Pool(sim) == pool + 162,
        "giving more than you have gives what you have",
        $"{sim.Wallets.BalanceOf(1)}, pool +{Pool(sim) - pool}"
    );
    sim.ReturnToLobby();
    sim.StartMatch();
    Check(
        sim.Wallets.BalanceOf(2) == 0 && sim.Wallets.Of(2) is { Donates: true },
        "a new match starts everyone at nothing",
        $"{sim.Wallets.Of(2)}"
    );
}

// ---- short for a ship: asking, and paying it ----
{
    var sim = Short(out int pool);
    Check(
        sim.Wallets.MostOfAMate(1) == 400 && sim.Wallets.MostOfAMate(2) == 300 && sim.Wallets.MostOfAMate(4) == 0,
        "a pilot knows the most one teammate could give",
        $"{sim.Wallets.MostOfAMate(1)}, {sim.Wallets.MostOfAMate(2)}, {sim.Wallets.MostOfAMate(4)}"
    );
    sim.EnqueueAsk(1, Scout, 401); // more than anybody has
    sim.EnqueueAsk(1, Scout, 0);
    sim.EnqueueAsk(1, Scout, -5);
    sim.EnqueueAsk(1, 250, 150); // no such ship
    sim.EnqueueAsk(1, GameContent.PodClassId, 150);
    sim.EnqueueAsk(77, Scout, 150); // on no side
    sim.Step();
    Check(sim.Events.MoneyRequests.Count == 0, "what nobody could pay, or isn't for a ship, is not asked", Asked(sim));
    sim.EnqueueAsk(1, Scout, 150);
    sim.EnqueueAsk(1, Scout, 200);
    sim.Step();
    Check(
        sim.Events.MoneyRequests.SequenceEqual([(1, (byte)0, Scout, 150)]),
        "one request each, told to their side",
        Asked(sim)
    );
    sim.EnqueuePayFor(2, 1, 149); // not what they were shown
    sim.EnqueuePayFor(4, 1, 150); // has nothing, and is on the other side
    sim.EnqueuePayFor(1, 1, 150);
    sim.Step();
    Check(
        All(sim, 1) == 0 && sim.Events.MoneyRequests.Count == 0,
        "only a teammate can pay, and only all of it",
        Asked(sim)
    );
    sim.EnqueuePayFor(2, 1, 150);
    sim.EnqueuePayFor(3, 1, 150);
    sim.Step();
    Check(
        (sim.Wallets.BalanceOf(1), sim.Wallets.BalanceOf(2), sim.Wallets.BalanceOf(3)) == (150, 250, 300)
            && sim.Events.Gifts.SequenceEqual([(2, 1, 150)])
            && sim.Events.MoneyRequests.SequenceEqual([(1, (byte)0, Scout, 0)])
            && Pool(sim) == pool,
        "of two who accept in the same step the first pays, and the request is over",
        $"{sim.Wallets.BalanceOf(1)}, {sim.Wallets.BalanceOf(2)}, {sim.Wallets.BalanceOf(3)}, {Asked(sim)}"
    );
    sim.EnqueuePayFor(3, 1, 150);
    sim.Step();
    Check(sim.Wallets.BalanceOf(3) == 300 && sim.Events.Gifts.Count == 0, "a late answer does nothing", "it paid");
    Fly(sim, 1);
    Check(Pool(sim) == 0 && sim.Wallets.BalanceOf(1) == 0, "and it was just enough for the ship", $"{Pool(sim)}");
}
{
    var sim = Short(out _);
    sim.EnqueueAsk(1, Scout, 350);
    sim.Step();
    sim.EnqueueGift(2, -1, 100); // 300 left, and the pool has 100 more
    sim.EnqueuePayFor(2, 1, 350);
    sim.Step();
    Check(
        sim.Wallets.BalanceOf(1) == 0 && sim.Wallets.BalanceOf(2) == 300 && sim.Events.MoneyRequests.Count == 0,
        "who no longer has it pays nothing, and the request stays for the others",
        $"{sim.Wallets.BalanceOf(1)}, {sim.Wallets.BalanceOf(2)}, {Asked(sim)}"
    );
    sim.World.TeamStates[0].Credits += 250;
    sim.EnqueuePayFor(2, 1, 350);
    sim.Step();
    Check(Over(sim) && sim.Wallets.BalanceOf(2) == 300, "it is over once the pool can pay the ship", Asked(sim));
}
foreach (
    var (what, leave) in new (string, Action<Simulation>)[]
    {
        ("launched", LaunchAnother),
        ("changed sides", s => s.EnqueueSide(1, 1)),
        ("left", s => s.EnqueueLeave(1)),
        ("run out of time", s => Steps(s, 30 * Simulation.TickHz - 1)),
        ("seen the match end", s => s.ReturnToLobby()),
    }
)
{
    var sim = Short(out _);
    sim.EnqueueAsk(1, Scout, 150);
    sim.Step();
    bool open = sim.Events.MoneyRequests.Count == 1;
    leave(sim);
    sim.EnqueuePayFor(2, 1, 150);
    sim.Step();
    Check(
        open && Over(sim) && sim.Events.Gifts.Count == 0 && sim.Wallets.BalanceOf(2) == 400,
        $"nobody pays for a pilot who has {what}",
        $"{sim.Wallets.BalanceOf(2)}, {Asked(sim)}"
    );
}

// ---- a faction that keeps it all ----
{
    var c = Load();
    var start = c.Start;
    var strict = new FactionStart(
        start.StartingCredits,
        start.IncomePerPaycheck,
        new FactionPay { AllowKeep = false },
        start.BaseTechs,
        start.BaseCapabilities,
        start.LifepodHullId,
        start.InitialStationId,
        start.FactionName,
        start.BaseAttributes
    );
    Check(!strict.AllowKeep && strict.AutoDonate && start.AllowKeep, "the setting reaches the sim", "it doesn't");

    Faction Paying(FactionPay pay, double income = 1) =>
        new()
        {
            Id = "f",
            IncomeMoney = income,
            Pay = pay,
        };
    bool Refuses(Faction f) =>
        CoreValidator.Validate(new Core { Factions = [f] }).Errors.Any(e => e.Contains("pay") || e.Contains("income"));
    Check(!Refuses(Paying(new FactionPay())), "the defaults are valid", "they aren't");
    Check(
        Refuses(Paying(new FactionPay { AutoDonate = false, AllowKeep = false })),
        "pay nobody may have is refused",
        "it isn't"
    );
    Check(Refuses(Paying(new FactionPay { IntervalSeconds = 0 })), "so is a payday every 0 seconds", "it isn't");
    Check(Refuses(Paying(new FactionPay(), -1)), "and a negative income", "it isn't");
}

Console.WriteLine(failures == 0 ? "All pay tests passed." : $"{failures} failure(s).");
return failures == 0 ? 0 : 1;

ContentSet Load() => ContentLoader.Load(Path.Combine(core, "core.manifest.yaml"), Path.Combine(core, "world.yaml"));

// A match with these pilots on side 0, a moment after a payday.
Simulation Boot(params int[] pilots)
{
    var c = Load();
    var sim = new Simulation(new World(7, c.World, c.Bases[0].MaxHealth, c.Start, c.Ships, c.Bases), c, rngSeed: 7)
    {
        PigsEnabled = false,
        MinersEnabled = false,
        FogEnabled = false,
    };
    foreach (int id in pilots)
        sim.EnqueueSide(id, 0);
    sim.Step();
    sim.StartMatch();
    foreach (string tech in new[] { "ripcord-1", "resonator-1" })
        sim.World.TeamStates[0].OwnedTechs.Add(tech);
    return sim;
}

void PayDay(Simulation sim)
{
    do sim.Step();
    while (sim.Tick % sim.PaycheckTicks != 0);
}

// A Scout costs 400 and the pool has 250. Pilot 1 has nothing, 2 has 400 and 3 has 300; 4 is on the other side.
Simulation Short(out int pool)
{
    var sim = Boot(1, 2, 3);
    sim.EnqueueSide(4, 1);
    sim.Content.Ships.First(s => s.ClassId == Scout).Cost = 400;
    sim.EnqueueDonate(2, false);
    sim.EnqueueDonate(3, false);
    for (int i = 0; i < 3; i++)
        PayDay(sim); // 175 each time
    sim.EnqueueGift(2, -1, 125);
    sim.EnqueueGift(3, -1, 225);
    sim.Step();
    sim.World.TeamStates[0].Credits = pool = 250;
    return sim;
}

// In something they can afford, with the Scout still out of reach.
void LaunchAnother(Simulation sim)
{
    sim.Content.Ships.First(s => s.ClassId == Scout).Cost = 0;
    Fly(sim, 1);
}

void Steps(Simulation sim, uint count)
{
    for (uint i = 0; i < count; i++)
        sim.Step();
}

string Asked(Simulation sim) => "requests: " + string.Join(", ", sim.Events.MoneyRequests);
bool Over(Simulation sim) => sim.Events.MoneyRequests.SequenceEqual([(1, (byte)0, Scout, 0)]);

int Pool(Simulation sim) => sim.World.TeamStates[0].Credits;
int All(Simulation sim, params int[] pilots) => pilots.Sum(sim.Wallets.BalanceOf);

Simulation.ShipSim Fly(Simulation sim, int client)
{
    sim.EnqueueJoin(client, 0, Scout);
    sim.Step();
    return sim.Ships.First(s => s.OwnerClientId == client);
}

Simulation.ShipSim FlyWith(
    Simulation sim,
    int client,
    byte cls,
    (uint, byte)[] cargo,
    (byte, uint)[]? mounts = null,
    (byte, uint, byte)[]? spares = null
)
{
    sim.EnqueueJoin(client, 0, cls, cargo, 0, mounts, null, spares);
    sim.Step();
    return sim.Ships.First(s => s.OwnerClientId == client);
}

// Out of everything's way.
void Empty(Simulation.ShipSim s)
{
    s.SectorId = 999;
    s.State.Pos = new Vec3(0f, 0f, 3000f * s.OwnerClientId);
    s.State.Vel = default;
    s.State.Rot = Quat.Identity;
}

// Set a probe down and wait for the next one to be ready.
void Deploy(Simulation sim, Simulation.ShipSim s)
{
    s.HeldInput = new ShipInputState { DropProbe = true };
    sim.Step();
    s.HeldInput = default;
    for (int i = 0; i < 12 * Simulation.TickHz; i++)
        sim.Step();
}

void Dock(Simulation sim, Simulation.ShipSim s)
{
    var b = sim.World.Bases.First(x => x.Team == 0);
    var door = sim.World.BaseDockFacesOf(b.BaseTypeId)[sim.World.BaseLargestDockFaceOf(b.BaseTypeId)];
    s.SectorId = b.SectorId;
    s.State.Pos = b.Pos + door.Center;
    s.State.Vel = door.Normal * 5f;
    s.State.Rot = Quat.Identity;
    s.State.AngVel = default;
    for (int i = 0; i < 5 && sim.Ships.Contains(s); i++)
        sim.Step();
}
