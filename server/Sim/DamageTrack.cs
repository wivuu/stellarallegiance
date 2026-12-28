namespace SimServer.Sim;

// Which ships have hurt this one lately, worst first (Allegiance's DamageTrack): damage per attacking ship over a
// sliding window of Slots x SlotTicks. It answers the pilot's "who is hurting me most" key and marks whoever is
// hitting them, nothing else; kill credit is ShipSim.LastHitByClient.
public sealed class DamageTrack
{
    public const int Slots = 8;
    public const uint SlotTicks = 5 * Simulation.TickHz; // 40 s in all
    public const uint HitTicks = Simulation.TickHz / 2; // one attacker's hits closer together than this count as one

    private const float Forgotten = 0.5f; // less than this left is roundoff

    private sealed class Entry(ulong ship)
    {
        public readonly ulong Ship = ship;
        public readonly float[] Damage = new float[Slots];
        public float Total;
        public uint NextHit; // the first tick at which another hit counts as a new one
    }

    private readonly List<Entry> _entries = new(); // in the order they first hit
    private uint _slot; // slots since tick 0

    public void Add(ulong attackerShip, float damage, uint tick)
    {
        Advance(tick);
        var entry = _entries.Find(e => e.Ship == attackerShip);
        if (entry is null)
            _entries.Add(entry = new Entry(attackerShip));
        entry.Damage[_slot % Slots] += damage;
        entry.Total += damage;
        if (tick >= entry.NextHit)
            entry.NextHit = tick + HitTicks;
    }

    // The ships that landed a new hit this tick.
    public IEnumerable<ulong> HitsAt(uint tick)
    {
        foreach (var e in _entries)
            if (e.NextHit == tick + HitTicks)
                yield return e.Ship;
    }

    // The two worst attackers, 0 where there is none.
    public (ulong Worst, ulong Next) Worst(uint tick)
    {
        Advance(tick);
        Entry? worst = null,
            next = null;
        foreach (var e in _entries)
            if (worst is null || e.Total > worst.Total)
                (worst, next) = (e, worst);
            else if (next is null || e.Total > next.Total)
                next = e;
        return (worst?.Ship ?? 0, next?.Ship ?? 0);
    }

    // Empty the slots that have come round again since the last call.
    private void Advance(uint tick)
    {
        uint now = tick / SlotTicks;
        if (now == _slot)
            return;
        uint passed = Math.Min(now - _slot, Slots);
        foreach (var e in _entries)
        {
            for (uint i = 0; i < passed; i++)
                e.Damage[(now - i) % Slots] = 0f;
            e.Total = 0f;
            foreach (float d in e.Damage)
                e.Total += d;
        }
        _slot = now;
        _entries.RemoveAll(e => e.Total < Forgotten);
    }
}
