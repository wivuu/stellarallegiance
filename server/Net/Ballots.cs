using StellarAllegiance.Shared.Net;

namespace SimServer.Net;

// The votes a side's pilots call: replace the commander, or give up the match. Allegiance's rules (CFSMission's ballot
// box): 30 seconds or until everyone has voted, more yes than no wins, and whoever calls it has said yes. No sockets
// and no clock in here: callers pass the time in milliseconds. Not thread-safe (Comms holds the lock).
public sealed class Ballots
{
    public const long OpenMs = 30_000;
    public const long AgainMs = 60_000; // before the same pilot may call another

    public sealed class Ballot
    {
        public ushort Id;
        public byte Side;
        public byte Kind; // BallotMessage.Kind*
        public int Proposer;
        public long EndsAt;
        public readonly Dictionary<int, bool?> Votes = new(); // everyone who may vote; null = hasn't yet

        public int Yes => Votes.Values.Count(v => v == true);
        public int No => Votes.Values.Count(v => v == false);
        public int Waiting => Votes.Values.Count(v => v is null);
        public bool Off; // taken back: closes at once, without a result
        public bool Passes => !Off && Yes > No;
    }

    private readonly Dictionary<byte, Ballot> _open = new(); // one per side
    private readonly Dictionary<int, long> _mayCallAt = new();
    private ushort _lastId;
    private static readonly List<Ballot> None = [];

    public Ballot? On(byte side) => _open.GetValueOrDefault(side);

    // Opens a vote among `voters`, the proposer one of them. Null and a reason when there can't be one.
    public Ballot? Call(byte side, byte kind, int proposer, IEnumerable<int> voters, long now, out string why)
    {
        why = "";
        if (_open.ContainsKey(side))
            why = "Your team is already voting.";
        else if (_mayCallAt.TryGetValue(proposer, out long at) && now < at)
            why = $"You can call another vote in {(at - now + 999) / 1000} seconds.";
        if (why.Length > 0)
            return null;
        _mayCallAt[proposer] = now + AgainMs;
        if (++_lastId == 0)
            _lastId = 1; // 0 says "no vote" on the wire
        var ballot = new Ballot
        {
            Id = _lastId,
            Side = side,
            Kind = kind,
            Proposer = proposer,
            EndsAt = now + OpenMs,
        };
        foreach (int voter in voters)
            ballot.Votes[voter] = null;
        ballot.Votes[proposer] = true;
        return _open[side] = ballot;
    }

    // The ballot, if this was a vote in it. One pilot, one vote.
    public Ballot? Vote(byte side, ushort id, int pilot, bool yes)
    {
        if (On(side) is not { } b || b.Id != id || !b.Votes.TryGetValue(pilot, out var had) || had is not null)
            return null;
        b.Votes[pilot] = yes;
        return b;
    }

    // A pilot left the side: their vote goes with them, and so does a mutiny they led. The ballot it changed.
    public Ballot? Leave(byte side, int pilot)
    {
        if (On(side) is not { } b || !b.Votes.Remove(pilot))
            return null;
        if (b.Kind == BallotMessage.KindMutiny && b.Proposer == pilot)
            b.Off = true;
        return b;
    }

    public void CancelAll(byte kind)
    {
        foreach (var b in _open.Values)
            b.Off |= b.Kind == kind;
    }

    // Take the votes that are over off the table.
    public List<Ballot> Close(long now)
    {
        if (_open.Count == 0)
            return None;
        var over = _open.Values.Where(b => b.Off || now >= b.EndsAt || b.Waiting == 0).ToList();
        foreach (var b in over)
            _open.Remove(b.Side);
        return over;
    }
}
