using System.Collections.Concurrent;
using SimServer.Sim;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;

namespace SimServer.Net;

// What Comms needs from the hub that owns the connections.
public interface ICommsHub
{
    int SideCount { get; }
    int CommanderOf(byte team); // -1 = nobody, or the AI
    string PilotName(int clientId);
    void Send(int clientId, byte[] frame);
    void Tell(int clientId, string text); // a system line to one pilot
    void TellTeam(byte team, string text);
    void RosterChanged();
}

// How a side's pilots talk and decide: chat and whispers, wings, quick calls, answers to orders, votes and money.
// Messages arrive on socket threads; Step runs after every sim step, on the sim thread.
public sealed class Comms(ICommsHub hub, Lobby lobby, Simulation sim, TimeProvider? time = null)
{
    // A few calls at once, then one every CallEveryMs.
    private const int CallBurst = 3;
    private const long CallEveryMs = 1500;

    private sealed record GivenOrder(ushort Id, int From, string Text)
    {
        public bool Accepted;
    }

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _lock = new();
    private readonly Ballots _ballots = new();
    private readonly Dictionary<int, GivenOrder> _orders = new(); // by the pilot who was given it, the latest only
    private readonly Dictionary<int, long> _callsPaidUntil = new();
    private readonly ConcurrentQueue<(int From, QuickCallMessage Call)> _calls = new(); // for the sim thread: it knows the radar
    private ushort _lastOrder;

    private long Now => _time.GetTimestamp() * 1000 / _time.TimestampFrequency;

    // ---- chat ----

    public void Chat(int from, in ChatMessage chat)
    {
        string text = chat.Text.Trim();
        if (text.Length == 0 || !ChatScope.FromPilot(chat.Scope))
            return;
        if (text.Length > ChatScope.MaxText)
            text = text[..ChatScope.MaxText];
        byte team = lobby.TeamOf(from);
        bool whisper = chat.Scope == ChatScope.Whisper;
        var line = new ChatRelayMessage
        {
            Scope = chat.Scope,
            FromTeam = team,
            From = from,
            To = whisper ? chat.To : 0,
            Name = hub.PilotName(from),
            Text = text,
        }.ToBytes();
        if (!whisper)
        {
            SendTo(Hearing(from, team, chat.Scope), line);
            return;
        }
        if (chat.To == from || !lobby.Has(chat.To))
        {
            if (chat.To != from)
                hub.Tell(from, "That pilot has left.");
            return;
        }
        hub.Send(chat.To, line);
        hub.Send(from, line);
    }

    // The pilots who hear something said in this scope. Somebody without a wing is told so.
    private List<int> Hearing(int from, byte team, byte scope)
    {
        var all = lobby.Snapshot();
        if (scope == ChatScope.All)
            return all.ConvertAll(e => e.Id);
        byte wing = all.Find(e => e.Id == from).Wing;
        if (scope == ChatScope.Wing && wing == Wings.None)
        {
            hub.Tell(from, "You are in no wing. Join one with /wing.");
            return [];
        }
        return all.FindAll(e => e.Team == team && (scope != ChatScope.Wing || e.Wing == wing)).ConvertAll(e => e.Id);
    }

    private void SendTo(List<int> pilots, byte[] frame)
    {
        foreach (int id in pilots)
            hub.Send(id, frame);
    }

    // ---- wings ----

    public void SetWing(int from, int pilot, byte wing)
    {
        byte team = lobby.TeamOf(from);
        if (team >= hub.SideCount || lobby.TeamOf(pilot) != team || !Wings.Valid(wing))
            return;
        if (pilot != from && hub.CommanderOf(team) != from)
        {
            hub.Tell(from, "Only the commander can put other pilots in a wing.");
            return;
        }
        if (!lobby.SetWing(pilot, wing))
            return;
        hub.RosterChanged();
        string where = wing == Wings.None ? "in no wing" : $"in {Wings.NameOf(wing)} wing";
        hub.Tell(pilot, pilot == from ? $"You are {where}." : $"{hub.PilotName(from)} put you {where}.");
    }

    public void WingCommand(int from, string arg)
    {
        if (Wings.Find(arg) is byte wing)
            SetWing(from, from, wing);
        else
            hub.Tell(from, $"Usage: /wing <name>|none. Wings: {string.Join(", ", Wings.Names)}.");
    }

    // ---- quick calls ----

    public void Call(int from, in QuickCallMessage call)
    {
        if (call.Scope is not (ChatScope.All or ChatScope.Team or ChatScope.Wing) || QuickCalls.Find(call.Call) is null)
            return;
        if (MayCall(from))
            _calls.Enqueue((from, call));
    }

    private bool MayCall(int pilot)
    {
        lock (_lock)
        {
            long now = Now;
            long paid = Math.Max(_callsPaidUntil.GetValueOrDefault(pilot), now) + CallEveryMs;
            if (paid > now + CallBurst * CallEveryMs)
                return false;
            _callsPaidUntil[pilot] = paid;
            return true;
        }
    }

    private void Relay(int from, in QuickCallMessage said)
    {
        if (QuickCalls.Find(said.Call) is not { } call || !lobby.Has(from))
            return;
        byte team = lobby.TeamOf(from);
        var (kind, target, sector) =
            said.Scope == ChatScope.All || team >= hub.SideCount ? Nothing : Target(from, team, call.Points, said);
        SendTo(
            Hearing(from, team, said.Scope),
            new CallRelayMessage
            {
                Scope = said.Scope,
                FromTeam = team,
                From = from,
                Name = hub.PilotName(from),
                Call = said.Call,
                TargetKind = kind,
                TargetId = target,
                Sector = (ushort)sector,
            }.ToBytes()
        );
    }

    private static readonly (byte Kind, ulong Id, uint Sector) Nothing = (PilotOrderMessage.KindClear, 0, 0);

    // What the call points at, as far as the caller's side knows of it.
    private (byte Kind, ulong Id, uint Sector) Target(
        int from,
        byte team,
        QuickCalls.Points points,
        in QuickCallMessage said
    )
    {
        if (points == QuickCalls.Points.Nothing)
            return Nothing;
        byte kind = said.TargetKind;
        ulong id = said.TargetId;
        if (points == QuickCalls.Points.Caller)
            (kind, id) = (PilotOrderMessage.KindShip, sim.ShipIdOf(from));

        bool Fits(byte owner) =>
            points switch
            {
                QuickCalls.Points.EnemyTarget or QuickCalls.Points.Attacker => owner != team,
                QuickCalls.Points.FriendlyTarget or QuickCalls.Points.Caller => owner == team,
                _ => true,
            };

        switch (kind)
        {
            case PilotOrderMessage.KindShip:
                foreach (var s in sim.Ships)
                    if (s.ShipId == id)
                        return s.Alive && Fits(s.Team) && (s.Team == team || sim.TeamRadarSees(team, id))
                            ? (kind, id, s.SectorId)
                            : Nothing;
                return Nothing;
            case PilotOrderMessage.KindBase:
                return
                    sim.World.BaseById(id) is World.BaseSite b
                    && Fits(b.Team)
                    && (b.Team == team || sim.TeamKnowsBase(team, id))
                    ? (kind, id, b.SectorId)
                    : Nothing;
            case PilotOrderMessage.KindRock when points == QuickCalls.Points.AnyTarget:
                return sim.World.RockById(id) is World.Rock r && sim.TeamKnowsRock(team, id)
                    ? (kind, id, r.SectorId)
                    : Nothing;
            default:
                return Nothing;
        }
    }

    // ---- orders to pilots ----

    // Remembers an order so that its pilot can answer it. Its id, or 0 when it takes an earlier one back.
    public ushort Order(int from, int pilot, string text, bool cancels)
    {
        lock (_lock)
        {
            if (cancels)
            {
                _orders.Remove(pilot);
                return 0;
            }
            if (++_lastOrder == 0)
                _lastOrder = 1;
            _orders[pilot] = new GivenOrder(_lastOrder, from, text);
            return _lastOrder;
        }
    }

    public void Answer(int pilot, in OrderReplyMessage reply)
    {
        GivenOrder? order;
        lock (_lock)
        {
            if (!_orders.TryGetValue(pilot, out order) || order.Id != reply.OrderId)
                return;
            switch (reply.Reply)
            {
                case OrderReplyMessage.Accept when !order.Accepted:
                    order.Accepted = true;
                    break;
                case OrderReplyMessage.Decline when !order.Accepted:
                case OrderReplyMessage.Drop when order.Accepted:
                    _orders.Remove(pilot);
                    break;
                default:
                    return;
            }
        }
        if (lobby.TeamOf(order.From) != lobby.TeamOf(pilot))
            return; // whoever gave it changed sides
        string did = reply.Reply switch
        {
            OrderReplyMessage.Accept => "accepted",
            OrderReplyMessage.Decline => "declined",
            _ => "dropped",
        };
        hub.Tell(order.From, $"{hub.PilotName(pilot)} {did} your order: {order.Text}.");
    }

    // ---- votes ----

    public void Vote(int pilot, in VoteMessage vote)
    {
        byte team = lobby.TeamOf(pilot);
        if (team >= hub.SideCount)
        {
            hub.Tell(pilot, "Pick a team first.");
            return;
        }
        if (vote.Op is VoteMessage.ProposeMutiny or VoteMessage.ProposeResign)
        {
            Propose(pilot, team, vote.Op == VoteMessage.ProposeMutiny ? BallotMessage.KindMutiny : BallotMessage.KindResign);
            return;
        }
        if (vote.Op is not (VoteMessage.Yes or VoteMessage.No))
            return;
        lock (_lock)
            if (_ballots.Vote(team, vote.BallotId, pilot, vote.Op == VoteMessage.Yes) is { } ballot)
                Show(ballot);
    }

    private void Propose(int pilot, byte team, byte kind)
    {
        var voters = lobby.Snapshot().FindAll(e => e.Team == team).ConvertAll(e => e.Id);
        int commander = hub.CommanderOf(team);
        string? no = kind switch
        {
            BallotMessage.KindMutiny when sim.AiCommandsEverySide =>
                "The AI commands every team. There is nobody to replace.",
            BallotMessage.KindMutiny when commander == pilot => "You are the commander already.",
            BallotMessage.KindMutiny when voters.Count < 2 => "There is nobody to replace.",
            BallotMessage.KindResign when !sim.IsActive => "There is no match to resign from.",
            BallotMessage.KindResign when sim.IsOut(team) => "Your team is out of the match already.",
            _ => null,
        };
        if (no is not null)
        {
            hub.Tell(pilot, no);
            return;
        }
        if (kind == BallotMessage.KindMutiny)
            voters.Remove(commander); // not told, as in Allegiance
        lock (_lock)
        {
            if (_ballots.Call(team, kind, pilot, voters, Now, out string why) is { } ballot)
                Show(ballot);
            else
                hub.Tell(pilot, why);
        }
    }

    private void Show(Ballots.Ballot b)
    {
        long left = Math.Max(0, b.EndsAt - Now);
        foreach (var (voter, vote) in b.Votes)
            hub.Send(
                voter,
                new BallotMessage
                {
                    Id = b.Id,
                    Kind = b.Kind,
                    Proposer = hub.PilotName(b.Proposer),
                    SecondsLeft = (byte)Math.Min(255, (left + 999) / 1000),
                    Yes = Count(b.Yes),
                    No = Count(b.No),
                    Waiting = Count(b.Waiting),
                    Voted = vote is not null,
                }.ToBytes()
            );

        static byte Count(int n) => (byte)Math.Min(n, 255);
    }

    private static readonly byte[] NoBallot = new BallotMessage { Proposer = "" }.ToBytes();

    private void CloseVotes()
    {
        List<Ballots.Ballot> over;
        lock (_lock)
        {
            if (!sim.IsActive)
                _ballots.CancelAll(BallotMessage.KindResign); // or it would count for the next match
            over = _ballots.Close(Now);
        }
        foreach (var b in over)
        {
            foreach (int voter in b.Votes.Keys)
                hub.Send(voter, NoBallot);
            if (b.Off)
            {
                foreach (int voter in b.Votes.Keys)
                    hub.Tell(voter, "The vote is off.");
                continue;
            }
            string tally = $"{b.Yes} to {b.No}";
            string who = hub.PilotName(b.Proposer);
            if (b.Kind == BallotMessage.KindMutiny)
            {
                // Nobody left to make commander when its leader walked out.
                bool won = b.Passes && !sim.AiCommandsEverySide && lobby.SetCommander(b.Side, b.Proposer);
                if (won)
                {
                    hub.RosterChanged();
                    hub.TellTeam(b.Side, $"Mutiny! The team voted {tally}: {who} is the commander now.");
                }
                else
                    foreach (int voter in b.Votes.Keys)
                        hub.Tell(voter, $"The vote to make {who} commander failed, {tally}.");
            }
            else if (b.Passes && sim.IsActive)
            {
                hub.TellTeam(b.Side, $"The team voted {tally} to resign.");
                sim.EnqueueResign(b.Side);
            }
            else
                hub.TellTeam(b.Side, $"The vote to resign failed, {tally}.");
        }
    }

    // ---- money ----

    public void Pay(int pilot, in PayMessage pay)
    {
        byte team = lobby.TeamOf(pilot);
        if (team >= hub.SideCount)
            return;
        switch (pay.Op)
        {
            case PayMessage.OpDonate:
                sim.EnqueueDonate(pilot, pay.Amount != 0);
                break;
            case PayMessage.OpGive when pay.Amount > 0 && (pay.To == PayMessage.Team || lobby.TeamOf(pay.To) == team):
                sim.EnqueueGift(pilot, pay.To, pay.Amount);
                break;
            case PayMessage.OpAskForShip:
                sim.EnqueueAsk(pilot, pay.ClassId, pay.Amount);
                break;
            case PayMessage.OpPayForShip:
                sim.EnqueuePayFor(pilot, pay.To, pay.Amount);
                break;
            case PayMessage.OpAsk when pay.Amount > 0 && MayCall(pilot):
                SendTo(
                    Hearing(pilot, team, ChatScope.Team),
                    new ChatRelayMessage
                    {
                        Scope = ChatScope.Team,
                        FromTeam = team,
                        From = pilot,
                        Name = hub.PilotName(pilot),
                        Text = $"Can somebody give me {Math.Min(pay.Amount, 999_999)} credits?",
                    }.ToBytes()
                );
                break;
        }
    }

    // ---- the roster ----

    // A pilot went from one side to another, or off the server (Wire.NoTeam).
    public void SideChanged(int pilot, byte from, byte to)
    {
        if (from == to)
            return;
        sim.EnqueueSide(pilot, to);
        lock (_lock)
        {
            _orders.Remove(pilot);
            if (from < hub.SideCount && _ballots.Leave(from, pilot) is { } ballot)
                Show(ballot);
        }
        hub.Send(pilot, NoBallot);
    }

    // They are off the server. Their money is not touched here: a ship held for them may still bring them back to it
    // (Simulation's leave and detach).
    public void Gone(int pilot, byte side)
    {
        lock (_lock)
        {
            _orders.Remove(pilot);
            _callsPaidUntil.Remove(pilot);
            if (side < hub.SideCount && _ballots.Leave(side, pilot) is { } ballot)
                Show(ballot);
        }
    }

    // ---- after each sim step, on the sim thread ----

    public void Step()
    {
        while (_calls.TryDequeue(out var said))
            Relay(said.From, said.Call);
        CloseVotes();

        foreach (var (team, alert, chat) in sim.Events.Alerts)
        {
            SendTo(lobby.Snapshot().FindAll(e => e.Team == team).ConvertAll(e => e.Id), alert.ToBytes());
            if (chat)
                hub.TellTeam(team, alert.Text);
        }
        foreach (var (team, to, line) in sim.Events.Spoken)
            SendTo(
                lobby.Snapshot().FindAll(e => e.Team == team && (to ?? e.Id) == e.Id).ConvertAll(e => e.Id),
                line.ToBytes()
            );
        foreach (int pilot in sim.Events.WalletsChanged)
        {
            var w = sim.Wallets.Of(pilot);
            hub.Send(
                pilot,
                new WalletMessage
                {
                    Balance = w?.Balance ?? 0,
                    Donates = w?.Donates ?? true,
                    MayKeep = w is not null && sim.Content.Start.AllowKeep,
                    MostOfAMate = sim.Wallets.MostOfAMate(pilot),
                }.ToBytes()
            );
        }
        foreach (var (pilot, team, classId, amount) in sim.Events.MoneyRequests)
            SendTo(
                lobby.Snapshot().FindAll(e => e.Team == team || e.Id == pilot).ConvertAll(e => e.Id),
                new MoneyRequestMessage
                {
                    Pilot = pilot,
                    ClassId = classId,
                    Amount = amount,
                }.ToBytes()
            );
        foreach (var (from, to, amount) in sim.Events.Gifts)
        {
            string who = hub.PilotName(from);
            if (to < 0)
                hub.TellTeam(lobby.TeamOf(from), $"{who} gave the team {amount} credits.");
            else
            {
                hub.Tell(from, $"You gave {hub.PilotName(to)} {amount} credits.");
                hub.Tell(to, $"{who} gave you {amount} credits.");
            }
        }
    }
}
