using System.Collections.Generic;
using Godot;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;

namespace StellarAllegiance.Net;

// What this pilot's side wants of them right now: the order they were given, the vote that is on, who needs money for a
// ship, the last quick call that pointed at something, the sectors with news, and who whispered last. Kept by FrameApplier, read by the HUD.
public sealed class TeamLink
{
    public const double CallMarkSec = 8.0; // how long a call's target is marked ...
    public const double CallTargetSec = 30.0; // ... and how long its key still finds it
    private const double NewsSec = 6.0;

    private readonly Dictionary<uint, (double At, bool Good)> _news = [];
    private (CallRelayMessage Call, double At)? _call;
    private readonly List<MoneyRequestMessage> _requests = [];
    private BallotMessage _ballot;
    private double _ballotEnds;

    private static double Now => Time.GetTicksMsec() / 1000.0;

    public PilotOrderMessage? Order { get; private set; }

    // We have said yes to it. Until then it waits for an answer.
    public bool OrderAccepted { get; private set; }

    // The pilot who whispered to us last, for /r.
    public int? LastWhisperer { get; set; }

    // The vote on our side, or null. Its seconds run on here.
    public (BallotMessage Vote, double SecondsLeft)? Ballot =>
        _ballot.Id != 0 && _ballotEnds > Now ? (_ballot, _ballotEnds - Now) : null;

    // Who on our side is short for a ship, ourselves included, the oldest first.
    public IReadOnlyList<MoneyRequestMessage> MoneyRequests => _requests;

    // The last call that pointed at something, and its age.
    public (CallRelayMessage Call, double Age)? Call =>
        _call is var (call, at) && Now - at < CallTargetSec ? (call, Now - at) : null;

    // How fresh the last alert about this sector is, 1 down to 0, and whether it was good news.
    public (float Strength, bool Good)? News(uint sector) =>
        _news.TryGetValue(sector, out var n) && Now - n.At < NewsSec
            ? ((float)(1.0 - (Now - n.At) / NewsSec), n.Good)
            : null;

    public void Take(in PilotOrderMessage order)
    {
        Order = order.TargetKind == PilotOrderMessage.KindClear ? null : order;
        OrderAccepted = false;
    }

    public void AcceptOrder() => OrderAccepted = Order is not null;

    public void EndOrder()
    {
        Order = null;
        OrderAccepted = false;
    }

    public void Take(in BallotMessage ballot) => (_ballot, _ballotEnds) = (ballot, Now + ballot.SecondsLeft);

    public void Take(in MoneyRequestMessage request)
    {
        EndMoneyRequest(request.Pilot);
        if (request.Amount > 0)
            _requests.Add(request);
    }

    public void EndMoneyRequest(int pilot) => _requests.RemoveAll(r => r.Pilot == pilot);

    public void Take(in CallRelayMessage call)
    {
        if (call.TargetKind == PilotOrderMessage.KindClear)
            return;
        _call = (call, Now);
    }

    public void Take(in AlertMessage alert) => _news[alert.Sector] = (Now, AlertKind.IsGood(alert.Kind));

    // Another side, or another world: what was said about the old one means nothing now.
    public void ForgetNews()
    {
        _news.Clear();
        _requests.Clear();
        _call = null;
    }

    public void Clear()
    {
        EndOrder();
        ForgetNews();
        _ballot = default;
        LastWhisperer = null;
    }
}
