using StellarAllegiance.Shared;

namespace SimServer.Sim;

// Where the hub's money and resignation requests reach the sim thread. The rules for money are in Wallets.
public sealed partial class Simulation
{
    private readonly Queue<(int ClientId, byte Team)> _sideQueue = new();
    private readonly Queue<(int ClientId, bool Donates)> _donateQueue = new();
    private readonly Queue<(int From, int To, int Amount)> _giftQueue = new();
    private readonly Queue<byte> _resignQueue = new();

    // A pilot is on this side from now on; Wire.NoTeam = on none.
    public void EnqueueSide(int clientId, byte team)
    {
        lock (_qLock)
            _sideQueue.Enqueue((clientId, team));
    }

    public void EnqueueDonate(int clientId, bool donates)
    {
        lock (_qLock)
            _donateQueue.Enqueue((clientId, donates));
    }

    // `to` below 0 = the side's pool.
    public void EnqueueGift(int from, int to, int amount)
    {
        lock (_qLock)
            _giftQueue.Enqueue((from, to, amount));
    }

    // The side's pilots voted to give up.
    public void EnqueueResign(byte team)
    {
        lock (_qLock)
            _resignQueue.Enqueue(team);
    }

    // Called from DrainQueues, under _qLock. Before the leaves: whoever left is in no side's books after this.
    private void DrainPay()
    {
        while (_sideQueue.TryDequeue(out var side))
        {
            Wallets.Join(side.ClientId, side.Team);
            if (_docked.TryGetValue(side.ClientId, out var last) && last.Team != side.Team)
                _docked.Remove(side.ClientId); // what they captured stays with the side they left
        }
        while (_donateQueue.TryDequeue(out var donate))
            Wallets.SetDonates(donate.ClientId, donate.Donates);
        while (_giftQueue.TryDequeue(out var gift))
            if (Phase == PhaseActive && Wallets.Give(gift.From, gift.To, gift.Amount) is > 0 and var given)
                Events.Gifts.Add((gift.From, gift.To, given));
    }

    // Last thing before the ships move, so a match that ends here ends like any other.
    private void ResignStep(uint tick)
    {
        while (true)
        {
            byte team;
            lock (_qLock)
                if (!_resignQueue.TryDequeue(out team))
                    return;
            if (InPlay(team) && HomeOf(team) is >= 0 and var home)
                PutOut(team, home, resigned: true, tick);
        }
    }

    // The station a resignation is shown at: a major one that still stands.
    private int HomeOf(byte team)
    {
        for (int i = 0; i < World.Bases.Count; i++)
            if (World.Bases[i].Team == team && World.BaseHealth[i] > 0f && BaseDefOf(i) is { Major: true })
                return i;
        return -1;
    }
}
