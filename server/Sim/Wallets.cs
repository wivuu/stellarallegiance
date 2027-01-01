using SimServer.Content;
using StellarAllegiance.Shared;

namespace SimServer.Sim;

// What each pilot on a side has for themselves. A payday is the side's income, split equally among its pilots: who
// donates leaves their share in the side's pool, who keeps it gets it here. Research, stations and drones are bought
// from the pool only; a pilot's own ship takes their wallet first.
//
// Sim thread only. The hub queues changes (Simulation.Enqueue*) and sends each pilot their own balance.
public sealed class Wallets(Simulation sim)
{
    public readonly record struct Wallet(byte Team, int Balance, bool Donates);

    private readonly Dictionary<int, Wallet> _wallets = new(); // everyone on a side

    private FactionStart Start => sim.Content.Start;

    public Wallet? Of(int clientId) => _wallets.TryGetValue(clientId, out var w) ? w : null;

    public int BalanceOf(int clientId) => _wallets.GetValueOrDefault(clientId).Balance;

    // The fullest wallet among this pilot's teammates.
    public int MostOfAMate(int clientId) =>
        _wallets.TryGetValue(clientId, out var own)
            ? _wallets.Where(w => w.Key != clientId && w.Value.Team == own.Team).Max(w => (int?)w.Value.Balance) ?? 0
            : 0;

    // A pilot picks a side, or leaves the one they were on (Wire.NoTeam). What they had stays with the old side.
    public void Join(int clientId, byte team)
    {
        if (_wallets.TryGetValue(clientId, out var old) && old.Team == team)
            return;
        if (_wallets.Remove(clientId))
        {
            ToPool(old.Team, old.Balance);
            Changed(clientId, old.Team);
        }
        if (team != Wire.NoTeam)
            Set(clientId, new Wallet(team, 0, Start.AutoDonate));
    }

    // The same pilot, back on a new connection.
    public void Move(int from, int to)
    {
        if (!_wallets.Remove(from, out var w))
            return;
        Set(to, w);
    }

    // A new match: nobody has anything.
    public void Reset()
    {
        foreach (int id in _wallets.Keys.ToArray())
            Set(id, _wallets[id] with { Balance = 0, Donates = Start.AutoDonate });
    }

    public void SetDonates(int clientId, bool donates)
    {
        if (_wallets.TryGetValue(clientId, out var w))
            Set(clientId, w with { Donates = donates || !Start.AllowKeep }); // told either way: the switch may have to flip back
    }

    public void PayDay(byte team, int income)
    {
        var pilots = _wallets.Where(w => w.Value.Team == team).Select(w => w.Key).ToArray();
        int pool = income;
        foreach (int id in pilots)
        {
            var w = _wallets[id];
            if (w.Donates)
                continue;
            int share = income / pilots.Length;
            pool -= share;
            Set(id, w with { Balance = w.Balance + share });
        }
        ToPool(team, pool); // the donors' shares, and what doesn't divide
    }

    // Take `cost` for a pilot's own ship: wallet first, the pool for the rest. False = the two together can't pay it.
    public bool TryBuy(int clientId, byte team, int cost, out int fromWallet)
    {
        bool has = _wallets.TryGetValue(clientId, out var w) && w.Team == team;
        fromWallet = has ? Math.Min(w.Balance, cost) : 0;
        if (!sim.World.TeamStates.TryGetValue(team, out var pool) || pool.Credits < cost - fromWallet)
            return false;
        if (fromWallet > 0)
            Set(clientId, w with { Balance = w.Balance - fromWallet });
        ToPool(team, fromWallet - cost);
        return true;
    }

    // Money for a ship handed back goes where it came from.
    public void Refund(int clientId, byte team, int paid, int fromWallet)
    {
        if (_wallets.TryGetValue(clientId, out var w) && w.Team == team && fromWallet > 0)
            Set(clientId, w with { Balance = w.Balance + fromWallet });
        else
            fromWallet = 0;
        ToPool(team, paid - fromWallet);
    }

    // Give up to `amount` to a teammate, or to the side (`to` below 0). What was really given; 0 = nothing was.
    public int Give(int from, int to, int amount)
    {
        if (!_wallets.TryGetValue(from, out var w) || from == to)
            return 0;
        amount = Math.Clamp(amount, 0, w.Balance);
        if (amount == 0)
            return 0;
        if (to >= 0)
        {
            if (!_wallets.TryGetValue(to, out var other) || other.Team != w.Team)
                return 0;
            Set(to, other with { Balance = other.Balance + amount });
        }
        else
            ToPool(w.Team, amount);
        Set(from, w with { Balance = w.Balance - amount });
        return amount;
    }

    private void Set(int clientId, Wallet w)
    {
        _wallets[clientId] = w;
        Changed(clientId, w.Team);
    }

    // The teammates are told too: each knows the most that one of the others could give (MostOfAMate).
    private void Changed(int clientId, byte team)
    {
        sim.Events.WalletsChanged.Add(clientId);
        foreach (var (id, w) in _wallets)
            if (w.Team == team)
                sim.Events.WalletsChanged.Add(id);
    }

    private void ToPool(byte team, int amount)
    {
        if (amount == 0 || !sim.World.TeamStates.TryGetValue(team, out var pool))
            return;
        pool.Credits += amount;
        sim.Events.TeamStateChanged = true;
    }
}
