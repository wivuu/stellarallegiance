using StellarAllegiance.Shared;

namespace SimServer.Sim;

// Where the hub's money and resignation requests reach the sim thread, and what a ship's load costs. The rules for money
// are in Wallets.
public sealed partial class Simulation
{
    private readonly Queue<(int ClientId, byte Team)> _sideQueue = new();
    private readonly Queue<(int ClientId, bool Donates)> _donateQueue = new();
    private readonly Queue<(int From, int To, int Amount)> _giftQueue = new();
    private readonly Queue<(int Pilot, byte ClassId, int Amount)> _askQueue = new();
    private readonly Queue<(int From, int To, int Amount)> _payForQueue = new();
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

    // A pilot in the hangar is this much short for a ship.
    public void EnqueueAsk(int pilot, byte classId, int amount)
    {
        lock (_qLock)
            _askQueue.Enqueue((pilot, classId, amount));
    }

    // `from` pays what `to` asks for.
    public void EnqueuePayFor(int from, int to, int amount)
    {
        lock (_qLock)
            _payForQueue.Enqueue((from, to, amount));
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

    // Called from DrainQueues, under _qLock. After the leaves, so that nobody pays for a pilot who is gone.
    private void DrainMoneyRequests()
    {
        MoneyRequests.CloseFinished();
        while (_askQueue.TryDequeue(out var ask))
            MoneyRequests.Ask(ask.Pilot, ask.ClassId, ask.Amount);
        while (_payForQueue.TryDequeue(out var pay))
            if (MoneyRequests.Pay(pay.From, pay.To, pay.Amount))
                Events.Gifts.Add((pay.From, pay.To, pay.Amount));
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

    // ---- Priced missiles and probes (expendables.yaml `price`) ------------------------------------
    // Paid for at launch with the hull, one by one, as in Allegiance. A dock pays back those still aboard.

    // `Count` rounds of one kind that were paid for and haven't left the ship since.
    public record struct PaidItem(byte Kind, uint ItemId, int Count, int Price);

    private static int PriceOf(List<PaidItem>? load) => load?.Sum(i => i.Count * i.Price) ?? 0;

    // What a loaded ship carries that costs money: in the rack, in the probe bay and among the spares. Null = nothing.
    // What the side can't make is captured and flies for free, so a dock pays nothing for it either.
    private List<PaidItem>? PricedLoad(ShipSim s)
    {
        List<PaidItem>? load = null;
        World.TeamStates.TryGetValue(s.Team, out var ts);
        if (MissileMountFor(s) is (_, WeaponDef rack))
            Add(ItemKind.Missiles, rack.WeaponId);
        Add(ItemKind.Cargo, s.ProbeCargoId);
        foreach (var (kind, itemId, _) in s.Hold ?? [])
            Add(kind, itemId);
        return load;

        void Add(byte kind, uint itemId)
        {
            int price = RoundPrice(s.Team, kind, itemId);
            if (price > 0 && SideMakes(ts, kind, itemId) && load?.Exists(i => i.Kind == kind && i.ItemId == itemId) != true)
                (load ??= []).Add(new PaidItem(kind, itemId, RoundsAboard(s, kind, itemId), price));
        }
    }

    // A cargo line has one id for all its tiers: the price is that of the one the team has.
    private int RoundPrice(byte team, byte kind, uint itemId)
    {
        if (kind == ItemKind.Missiles)
            return WeaponDefOrNull(itemId)?.RoundPrice ?? 0;
        if (kind != ItemKind.Cargo || !_dispenserByCargo.TryGetValue(itemId, out var dispenser))
            return 0;
        World.TeamStates.TryGetValue(team, out var ts);
        return WeaponDefOrNull(MigrateWeaponTier(ts, dispenser.WeaponId))?.RoundPrice ?? 0;
    }

    private int RoundsAboard(ShipSim s, byte kind, uint itemId)
    {
        int n = 0;
        if (kind == ItemKind.Missiles && MissileMountFor(s) is (_, WeaponDef rack) && rack.WeaponId == itemId)
            n += s.MissileAmmo;
        if (kind == ItemKind.Cargo && s.ProbeCargoId == itemId)
            n += s.ProbeAmmo;
        foreach (var held in s.Hold ?? [])
            if (held.Kind == kind && held.ItemId == itemId)
                n += held.Count;
        return n;
    }

    // Every tick: what was fired, set down or dropped since the last one is not paid back. The count only ever falls, so
    // a round picked up later earns nothing, whoever paid for it.
    private void WriteOffSpent(ShipSim s)
    {
        if (s.PaidLoad is not { } paid)
            return;
        for (int i = 0; i < paid.Count; i++)
        {
            var item = paid[i];
            int aboard = RoundsAboard(s, item.Kind, item.ItemId);
            if (aboard >= item.Count)
                continue;
            s.PaidCost -= (item.Count - aboard) * item.Price;
            paid[i] = item with { Count = aboard };
        }
    }
}
