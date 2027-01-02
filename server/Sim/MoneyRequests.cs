using SimServer.Content;
using StellarAllegiance.Shared;

namespace SimServer.Sim;

// Pilots in a hangar who are short for a ship, each until a teammate pays what is missing. The price depends on the
// loadout, which only the pilot's client knows yet, so the client names the amount. It is never more than one teammate
// has, and whoever pays has seen it.
//
// Sim thread only, like Wallets. The hub queues what pilots do here, and tells the side what changes.
public sealed class MoneyRequests(Simulation sim)
{
    private const uint LastsSeconds = 30; // as long as a vote

    // Price = what the pilot and the pool need together.
    private readonly record struct Request(byte Team, byte ClassId, int Amount, int Price, uint EndsAt);

    private readonly Dictionary<int, Request> _open = new(); // by the pilot who asks: one each

    public void Ask(int pilot, byte classId, int amount)
    {
        if (
            amount <= 0
            || _open.ContainsKey(pilot)
            || sim.Wallets.Of(pilot) is not { Team: var team }
            || !sim.World.TeamStates.TryGetValue(team, out var side)
            || !side.UnlockedClasses.Contains(classId)
            || !sim.IsPlayerSpawnableClass(classId)
            || amount > sim.Wallets.MostOfAMate(pilot)
        )
            return;
        var request = new Request(
            team,
            classId,
            amount,
            amount + Funds(pilot, team),
            sim.Tick + LastsSeconds * Simulation.TickHz
        );
        if (IsOver(pilot, request))
            return;
        _open[pilot] = request;
        sim.Events.MoneyRequests.Add((pilot, team, classId, amount));
    }

    // `from` pays what `to` asks for. Only all of it, and only what they were shown: false when somebody else was first,
    // the request is over, or `from` no longer has that much.
    public bool Pay(int from, int to, int amount)
    {
        if (
            !_open.TryGetValue(to, out var request)
            || request.Amount != amount
            || sim.Wallets.BalanceOf(from) < amount
            || sim.Wallets.Give(from, to, amount) == 0
        )
            return false;
        Close(to, request);
        return true;
    }

    // Before every step's answers, so that nobody pays for a pilot who has launched, left or no longer needs it.
    public void CloseFinished()
    {
        foreach (var (pilot, request) in _open) // a Dictionary may lose entries while it is read
            if (IsOver(pilot, request))
                Close(pilot, request);
    }

    private bool IsOver(int pilot, in Request request) =>
        !sim.IsActive
        || sim.Tick >= request.EndsAt
        || sim.Wallets.Of(pilot)?.Team != request.Team
        || sim.ShipIdOf(pilot) != 0
        || Funds(pilot, request.Team) >= request.Price;

    private int Funds(int pilot, byte team) =>
        sim.Wallets.BalanceOf(pilot) + (sim.World.TeamStates.TryGetValue(team, out var side) ? side.Credits : 0);

    private void Close(int pilot, in Request request)
    {
        _open.Remove(pilot);
        sim.Events.MoneyRequests.Add((pilot, request.Team, request.ClassId, 0));
    }
}
