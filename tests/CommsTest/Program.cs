// CommsTest: how a side's pilots talk and decide, against the real hub (server/Net/Comms.cs): chat scopes, whispers,
// wings, quick calls, answers to orders and votes. The clock is the test's own.

using SimServer.Backend;
using SimServer.Content;
using SimServer.Net;
using SimServer.Sim;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;
using TestKit;

int failures = 0;
void Check(bool cond, string pass, string fail)
{
    Console.WriteLine(cond ? $"PASS: {pass}" : $"FAIL: {fail}");
    if (!cond)
        failures++;
}

string core = Path.Combine(AppContext.BaseDirectory, "content", "core");
var content = ContentLoader.Load(Path.Combine(core, "core.manifest.yaml"), Path.Combine(core, "world.yaml"));
var world = new World(7, content.World, content.Bases[0].MaxHealth, content.Start, content.Ships, content.Bases);
var sim = new Simulation(world, content, rngSeed: 7)
{
    PigsEnabled = false,
    MinersEnabled = false,
    FogEnabled = true,
    VisionSynchronous = true,
};
var clock = new TestClock();
var hub = new ClientHub(
    sim,
    new OpenAuthenticator(),
    new InMemoryPlayerDirectory(),
    new ReadyUpMatchmaker(autoStart: false),
    "Test Arena",
    [],
    time: clock
);
sim.OnReturnToLobby = hub.OnReturnToLobby;
sim.OnMatchStart = hub.OnMatchStart;
using var link = new CancellationTokenSource();

// ace, bo and cy on side 0 (ace commands), dee and eve on side 1.
FakeHubTransport ace = null!; // everybody's rosters are read from ace's
ace = Join("ace", 0);
var bo = Join("bo", 0);
var cy = Join("cy", 0);
var dee = Join("dee", 1);
var eve = Join("eve", 1);
FakeHubTransport[] all = [ace, bo, cy, dee, eve];
int aceId = Row("ace").Id,
    boId = Row("bo").Id,
    cyId = Row("cy").Id,
    deeId = Row("dee").Id;

// ---- chat ----
Say(ace, ChatScope.All, "hello all");
Check(all.All(t => Heard(t, "hello all")), "a line to everyone reaches everyone", "somebody missed it");
Say(ace, ChatScope.Team, "team only");
Check(
    Heard(bo, "team only") && Heard(cy, "team only") && !HeardNow(dee, "team only"),
    "a team line stays on the team",
    "it didn't"
);
Say(dee, ChatScope.Order, "fake order");
Say(dee, 99, "fake scope");
Say(dee, ChatScope.All, "   ");
Say(dee, ChatScope.All, new string('x', 400));
Check(
    Heard(ace, new string('x', ChatScope.MaxText))
        && !HeardNow(ace, new string('x', ChatScope.MaxText + 1))
        && !all.Any(t => HeardNow(t, "fake")),
    "nobody can forge a commander's order, and a long line is cut",
    "a forged line went out, or a long one whole"
);
Check(!Lines(ace).Any(l => l.Text.Trim().Length == 0), "an empty line goes nowhere", "it went out");

Say(dee, ChatScope.Whisper, "psst", boId);
Check(
    Heard(bo, "psst") && Heard(dee, "psst") && !HeardNow(ace, "psst") && !HeardNow(eve, "psst"),
    "a whisper reaches one pilot, on any side, and its sender",
    "it went elsewhere"
);
var whisper = Lines(bo).First(l => l.Text == "psst");
Check(
    whisper is { Scope: ChatScope.Whisper, Name: "dee" } && whisper.From == deeId && whisper.To == boId,
    "it says who to whom",
    $"{whisper.From} to {whisper.To}"
);
Say(dee, ChatScope.Whisper, "anyone", 9999);
Check(Heard(dee, "has left"), "whispering to nobody says so", "it doesn't");

// ---- wings ----
Say(bo, ChatScope.Wing, "wing hello");
Check(Heard(bo, "in no wing"), "without a wing there is no wing chat", "there is");
bo.Feed(new ChatMessage { Text = "/wing alph" }.ToBytes());
Check(Until(() => Row("bo").Wing == 5), "a pilot picks a wing by name", $"wing {Row("bo").Wing}");
cy.Feed(new SetWingMessage { ClientId = aceId, Wing = 5 }.ToBytes());
Check(Heard(cy, "Only the commander") && Row("ace").Wing == Wings.None, "but not somebody else's", "they could");
ace.Feed(new SetWingMessage { ClientId = cyId, Wing = 5 }.ToBytes());
Check(Until(() => Row("cy").Wing == 5) && Heard(cy, "put you in Alpha"), "the commander can", $"wing {Row("cy").Wing}");
ace.Feed(new SetWingMessage { ClientId = deeId, Wing = 5 }.ToBytes());
Say(bo, ChatScope.Wing, "wing only");
Check(
    Heard(cy, "wing only") && !HeardNow(ace, "wing only") && Row("dee").Wing == Wings.None,
    "a wing line stays in the wing, and the other side's wings are their own",
    "it didn't"
);

sim.StartMatch();
Step();

// ---- short for a ship ----
var side = sim.World.TeamStates[0];
int had = side.Credits;
side.Credits = 0;
cy.Feed(new PayMessage { Op = PayMessage.OpDonate, Amount = 0 }.ToBytes());
Check(Until(() => sim.Wallets.Of(cyId) is { Donates: false }, stepping: true), "cy keeps their pay", "they don't");
sim.Wallets.PayDay(0, 900);
side.Credits = 0;
hub.AfterStep();
Check(Until(() => Purse(bo).MostOfAMate == 300), "bo learns what a teammate could give", $"{Purse(bo).MostOfAMate}");
Check(Purse(bo).Balance == 0 && Purse(dee).MostOfAMate == 0, "and the other side doesn't", $"{Purse(dee).MostOfAMate}");
bo.Feed(
    new PayMessage
    {
        Op = PayMessage.OpAskForShip,
        ClassId = FlightModel.ClassScout,
        Amount = 150,
    }.ToBytes()
);
Check(
    Until(() => Wanted(bo) == (boId, 150) && Wanted(cy) == (boId, 150), stepping: true),
    "the side hears what bo is short, and bo that it was asked",
    $"{Wanted(bo)}, {Wanted(cy)}"
);
Settle();
Check(dee.SentOf(MoneyRequestMessage.MsgId).Count == 0, "the other side hears nothing of that", "it does");
var pays = new PayMessage
{
    Op = PayMessage.OpPayForShip,
    To = boId,
    Amount = 150,
}.ToBytes();
cy.Feed(pays);
cy.Feed(pays);
Check(
    Until(() => Wanted(bo) == (boId, 0) && Wanted(cy) == (boId, 0), stepping: true)
        && Until(() => Purse(bo).Balance == 150 && Purse(cy).Balance == 150)
        && Heard(bo, "cy gave you 150 credits"),
    "a teammate pays it, once, and the request is over for everyone",
    $"bo {Purse(bo).Balance}, cy {Purse(cy).Balance}"
);
side.Credits = had;

// ---- quick calls ----
foreach (var t in all)
    t.Feed(HubFrames.Spawn(FlightModel.ClassScout));
Check(Until(() => sim.Ships.Count == 5, stepping: true), "everybody is flying", $"{sim.Ships.Count} ships");
ulong enemy = sim.ShipIdOf(deeId);
Call(ace, ChatScope.Team, 1, PilotOrderMessage.KindShip, enemy);
var blind = LastCall(bo, 1);
Check(
    blind is { Call: 1, TargetKind: PilotOrderMessage.KindClear, TargetId: 0 },
    "a call about a ship our radar can't see points at nothing",
    $"kind {blind.TargetKind}, id {blind.TargetId}"
);
Meet();
Call(ace, ChatScope.Team, 1, PilotOrderMessage.KindShip, enemy);
var seen = LastCall(bo, 2);
Check(
    seen.TargetKind == PilotOrderMessage.KindShip
        && seen.TargetId == enemy
        && seen.From == aceId
        && seen.Sector == sim.Ships.First(s => s.ShipId == enemy).SectorId,
    "one it can see is marked, with its sector",
    $"kind {seen.TargetKind}, id {seen.TargetId}, sector {seen.Sector}"
);
Check(dee.SentOf(CallRelayMessage.MsgId).Count == 0, "the other side hears nothing of it", "it does");
clock.Advance(10);
Call(ace, ChatScope.All, 1, PilotOrderMessage.KindShip, enemy);
var open = LastCall(dee, 1);
Check(open is { Call: 1, TargetId: 0 }, "a call to everyone points at nothing", $"id {open.TargetId}");
Call(ace, ChatScope.Team, 23, PilotOrderMessage.KindShip, enemy);
Check(LastCall(bo, 4).TargetId == 0, "\"defend our bombers\" can't point at an enemy", "it does");
Call(bo, ChatScope.Wing, 41, PilotOrderMessage.KindClear, 0);
Check(
    LastCall(cy, 5) is { Call: 41 } cover && cover.TargetId == sim.ShipIdOf(boId),
    "\"cover me\" points at the caller without being asked",
    "it doesn't"
);
clock.Advance(10);
int before = cy.SentOf(CallRelayMessage.MsgId).Count;
for (int i = 0; i < 10; i++)
    ace.Feed(new QuickCallMessage { Scope = ChatScope.Team, Call = 83 }.ToBytes());
Settle();
int got = cy.SentOf(CallRelayMessage.MsgId).Count - before;
Check(got == 3, "ten calls at once are cut to three", $"{got} went out");

// ---- orders ----
Order(ace, boId, PilotOrderMessage.KindShip, enemy, OrderVerb.Attack);
var order = LastOrder(bo, 1);
Check(
    order is { Verb: (byte)OrderVerb.Attack, From: "ace", Text: "attack dee" } && order.OrderId != 0,
    "an order says who gave it, and waits for an answer",
    $"{order.From}: {order.Text}, id {order.OrderId}"
);
Reply(cy, order.OrderId, OrderReplyMessage.Accept);
Reply(bo, order.OrderId, OrderReplyMessage.Drop);
Reply(bo, order.OrderId, OrderReplyMessage.Accept);
Check(Heard(ace, "bo accepted your order: attack dee"), "its sender hears it is accepted", "they don't");
Check(!HeardNow(ace, "cy accepted") && !HeardNow(ace, "dropped"), "nobody else can answer it, or drop it first", "they can");
Reply(bo, order.OrderId, OrderReplyMessage.Drop);
Check(Heard(ace, "bo dropped your order"), "and when it is dropped again", "they don't");
Order(ace, boId, PilotOrderMessage.KindShip, sim.ShipIdOf(cyId), OrderVerb.Auto);
order = LastOrder(bo, 2);
Check(order.Text == "defend cy", "an order at a teammate means defend them", order.Text);
Reply(bo, order.OrderId, OrderReplyMessage.Decline);
Check(Heard(ace, "bo declined your order: defend cy"), "declining is told too", "it isn't");

// ---- another side, picked in flight ----
bo.Feed(HubFrames.SetTeam(1));
Settle();
Check(
    Row("bo").Team == 0 && sim.Wallets.Of(boId) is { Team: 0 },
    "a pilot in flight stays on their side, and so does their wallet",
    $"side {Row("bo").Team}, wallet {sim.Wallets.Of(boId)}"
);

// ---- votes ----
Vote(ace, VoteMessage.ProposeMutiny);
Check(Heard(ace, "You are the commander already"), "the commander can't depose themselves", "they can");
Vote(cy, VoteMessage.ProposeMutiny);
Check(
    Until(() => Ballot(bo) is { Id: > 0, Kind: BallotMessage.KindMutiny, Yes: 1, Waiting: 1, Proposer: "cy" }),
    "a mutiny is put to the vote",
    $"{Ballot(bo).Id}"
);
Settle();
Check(Ballot(ace).Id == 0 && !HeardNow(ace, "utiny"), "the commander isn't shown it", "they are");
Check(Ballot(cy) is { Voted: true } && !Ballot(bo).Voted, "whoever calls it has voted", "they haven't");
Vote(bo, VoteMessage.ProposeResign);
Check(Heard(bo, "already voting"), "one vote at a time", "there are two");
Vote(bo, VoteMessage.No, Ballot(bo).Id);
Check(
    Until(() => HeardNow(cy, "failed, 1 to 1"), stepping: true)
        && Roster().Teams[0].Commander == aceId
        && Ballot(bo).Id == 0,
    "a tie changes nothing",
    $"commander {Roster().Teams[0].Commander}"
);
Vote(cy, VoteMessage.ProposeMutiny);
Check(Heard(cy, "You can call another vote in"), "the same pilot has to wait for the next", "they don't");
clock.Advance(61);
Vote(cy, VoteMessage.ProposeMutiny);
Until(() => Ballot(bo).Id != 0);
Step(5);
Check(Ballot(bo).Id != 0, "it stays open while somebody hasn't voted", "it closed");
clock.Advance(31);
Check(
    Until(() => Roster().Teams[0].Commander == cyId, stepping: true) && Heard(ace, "Mutiny!"),
    "after 30 seconds more yes than no wins: the proposer commands",
    $"commander {Roster().Teams[0].Commander}"
);

clock.Advance(61);
Vote(dee, VoteMessage.ProposeResign);
Until(() => Ballot(eve).Id != 0);
Vote(eve, VoteMessage.Yes, Ballot(eve).Id);
Check(
    Until(() => !sim.IsActive, stepping: true) && sim.Winner == 0,
    "a side that votes to resign loses",
    $"winner {sim.Winner}"
);
var decided = MatchDecidedMessage.Parse(ace.WaitFor(MatchDecidedMessage.MsgId) ?? []);
Check(decided is { Resigned: true, Destroyed: false }, "and the result says it gave up", $"resigned {decided.Resigned}");

Vote(ace, VoteMessage.ProposeMutiny);
Until(() => Ballot(bo).Id != 0);
ace.Feed(HubFrames.SetTeam(1));
Check(
    Until(() => HeardNow(bo, "The vote is off"), stepping: true) && Ballot(bo).Id == 0,
    "a mutiny is off when its leader leaves, and its voters are told",
    $"ballot {Ballot(bo).Id}"
);

var box = new Ballots();
box.Call(0, BallotMessage.KindResign, 1, [1, 2, 3], now: 0, out _);
box.CancelAll(BallotMessage.KindMutiny);
Check(box.Close(1).Count == 0, "taking back mutinies leaves a vote to resign alone", "it doesn't");
box.CancelAll(BallotMessage.KindResign);
Check(box.Close(1) is [{ Passes: false }] && box.On(0) is null, "a vote to resign ends with its match", "it stays");

link.Cancel();
Console.WriteLine(failures == 0 ? "All comms tests passed." : $"{failures} failure(s).");
return failures == 0 ? 0 : 1;

// ---- helpers ----

void Step(int ticks = 1)
{
    for (int i = 0; i < ticks; i++)
    {
        sim.Step();
        hub.AfterStep();
    }
}

// The hub reads each pilot's frames on one task and sends theirs on another.
bool Until(Func<bool> condition, bool stepping = false)
{
    for (int i = 0; i < 400 && !condition(); i++)
    {
        if (stepping)
            Step();
        Thread.Sleep(5);
    }
    return condition();
}

// Time for everything fed so far to have arrived, been relayed and been sent.
void Settle()
{
    for (int i = 0; i < 10; i++)
    {
        Step();
        Thread.Sleep(10);
    }
}

FakeHubTransport Join(string name, byte team)
{
    var t = new FakeHubTransport();
    _ = hub.HandleConnection(t, link.Token);
    t.Feed(HubFrames.Hello(name));
    t.WaitFor(LobbyStateMessage.MsgId);
    t.Feed(HubFrames.SetTeam(team));
    ace ??= t;
    Until(() => Row(name).Team == team && Row(name).Name == name);
    return t;
}

LobbyStateMessage Roster() => LobbyStateMessage.Parse(ace.SentOf(LobbyStateMessage.MsgId).Last());
LobbyRowRecord Row(string name) => Roster().Players.FirstOrDefault(p => p.Name == name);
List<ChatRelayMessage> Lines(FakeHubTransport t) =>
    t.SentOf(ChatRelayMessage.MsgId).ConvertAll(f => ChatRelayMessage.Parse(f));
bool HeardNow(FakeHubTransport t, string text) => Lines(t).Any(l => l.Text.Contains(text));
bool Heard(FakeHubTransport t, string text) => Until(() => HeardNow(t, text));

void Say(FakeHubTransport t, byte scope, string text, int to = 0) =>
    t.Feed(
        new ChatMessage
        {
            Scope = scope,
            Text = text,
            To = to,
        }.ToBytes()
    );

void Call(FakeHubTransport t, byte scope, ushort call, byte kind, ulong id) =>
    t.Feed(
        new QuickCallMessage
        {
            Scope = scope,
            Call = call,
            TargetKind = kind,
            TargetId = id,
        }.ToBytes()
    );

CallRelayMessage LastCall(FakeHubTransport t, int count)
{
    Until(() => t.SentOf(CallRelayMessage.MsgId).Count >= count, stepping: true);
    return t.SentOf(CallRelayMessage.MsgId) is { Count: > 0 } f ? CallRelayMessage.Parse(f[^1]) : default;
}

void Order(FakeHubTransport t, int pilot, byte kind, ulong id, OrderVerb verb) =>
    t.Feed(
        new OrderMessage
        {
            SubjectShipId = sim.ShipIdOf(pilot),
            TargetKind = kind,
            TargetId = id,
            Verb = (byte)verb,
        }.ToBytes()
    );

PilotOrderMessage LastOrder(FakeHubTransport t, int count) =>
    PilotOrderMessage.Parse(t.WaitFor(PilotOrderMessage.MsgId, count) ?? []);

void Reply(FakeHubTransport t, ushort id, byte reply) =>
    t.Feed(new OrderReplyMessage { OrderId = id, Reply = reply }.ToBytes());

void Vote(FakeHubTransport t, byte op, ushort id = 0) => t.Feed(new VoteMessage { Op = op, BallotId = id }.ToBytes());

BallotMessage Ballot(FakeHubTransport t) =>
    t.SentOf(BallotMessage.MsgId) is { Count: > 0 } f ? BallotMessage.Parse(f[^1]) : default;

WalletMessage Purse(FakeHubTransport t) =>
    t.SentOf(WalletMessage.MsgId) is { Count: > 0 } f ? WalletMessage.Parse(f[^1]) : default;

// The last request for a ship's money they were told of.
(int Pilot, int Amount) Wanted(FakeHubTransport t) =>
    t.SentOf(MoneyRequestMessage.MsgId) is { Count: > 0 } f && MoneyRequestMessage.Parse(f[^1]) is var r
        ? (r.Pilot, r.Amount)
        : default;

// dee in front of ace, until side 0's radar has them.
void Meet()
{
    var a = sim.Ships.First(s => s.OwnerClientId == aceId);
    var d = sim.Ships.First(s => s.OwnerClientId == deeId);
    for (int i = 0; i < 90 && !sim.TeamRadarSees(0, d.ShipId); i++)
    {
        a.State.Pos = new Vec3(0f, 900f, 0f);
        a.State.Vel = default;
        d.SectorId = a.SectorId;
        d.State.Pos = new Vec3(0f, 900f, 400f);
        d.State.Vel = default;
        Step();
    }
}

sealed class TestClock : TimeProvider
{
    private long _seconds = 1000;

    public void Advance(int seconds) => Interlocked.Add(ref _seconds, seconds);

    public override long TimestampFrequency => 1;

    public override long GetTimestamp() => Interlocked.Read(ref _seconds);
}
