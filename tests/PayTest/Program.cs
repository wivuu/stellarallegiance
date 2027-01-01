// PayTest: a side's income split among its pilots, and what they do with it (server/Sim/Wallets.cs).

using Allegiance.Factions.Model;
using Allegiance.Factions.Validation;
using SimServer.Content;
using SimServer.Sim;
using StellarAllegiance.Shared;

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
    return sim;
}

void PayDay(Simulation sim)
{
    do sim.Step();
    while (sim.Tick % sim.PaycheckTicks != 0);
}

int Pool(Simulation sim) => sim.World.TeamStates[0].Credits;
int All(Simulation sim, params int[] pilots) => pilots.Sum(sim.Wallets.BalanceOf);

Simulation.ShipSim Fly(Simulation sim, int client)
{
    sim.EnqueueJoin(client, 0, Scout);
    sim.Step();
    return sim.Ships.First(s => s.OwnerClientId == client);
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
