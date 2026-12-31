using SimServer.Backend;
using SimServer.Content;
using SimServer.Net;
using SimServer.Sim;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;
using TestKit;

// What the lobby screen lives on, against the real hub: the roster with every pilot's ping and whether they are away, the
// countdown to the match, and a commander or host sorting out a side.
static class HubLobbyTests
{
    public static int Run()
    {
        int failures = 0;
        void Check(bool cond, string pass, string fail)
        {
            Console.WriteLine(cond ? $"PASS: {pass}" : $"FAIL: {fail}");
            if (!cond)
                failures++;
        }

        string core = Path.Combine(AppContext.BaseDirectory, "content", "core");
        var content = ContentLoader.Load(Path.Combine(core, "core.manifest.yaml"), Path.Combine(core, "world.yaml"));
        var world = new World(7, content.World, content.Bases[0].MaxHealth, content.Start, content.Ships);
        var sim = new Simulation(world, content) { PigsEnabled = false, MinersEnabled = false };
        var hub = new ClientHub(
            sim,
            new OpenAuthenticator(),
            new InMemoryPlayerDirectory(),
            new ReadyUpMatchmaker(autoStart: false),
            "Test Arena",
            []
        );
        sim.ShouldStartMatch = hub.ShouldStartMatch;
        sim.OnReturnToLobby = hub.OnReturnToLobby;
        sim.OnMatchStart = hub.OnMatchStart;
        using var link = new CancellationTokenSource();

        void Step(float seconds = 0.05f)
        {
            for (int i = 0; i < Math.Max(1, (int)(seconds * FlightModel.TickRate)); i++)
            {
                sim.Step();
                hub.AfterStep();
            }
        }
        // The hub reads each pilot's frames on a task of its own, and sends them theirs on another: what a pilot has been
        // sent may be a moment behind the last Step.
        bool Until(Func<bool> condition, bool stepping = false)
        {
            for (int i = 0; i < 500 && !condition(); i++)
            {
                if (stepping)
                    Step();
                Thread.Sleep(5);
            }
            return condition();
        }
        FakeHubTransport ace = null!;
        LobbyStateMessage Roster(FakeHubTransport t) => LobbyStateMessage.Parse(t.SentOf(LobbyStateMessage.MsgId).Last());
        LobbyRowRecord Row(string name) => Roster(ace).Players.FirstOrDefault(p => p.Name == name);
        bool Heard(FakeHubTransport t, string text) =>
            Until(() => t.SentOf(ChatRelayMessage.MsgId).Any(f => ChatRelayMessage.Parse(f).Text.Contains(text)));
        FakeHubTransport Join(string name)
        {
            var t = new FakeHubTransport();
            _ = hub.HandleConnection(t, link.Token);
            t.Feed(HubFrames.Hello(name));
            t.WaitFor(LobbyStateMessage.MsgId);
            return t;
        }

        ace = Join("ace");
        var bo = Join("bo");
        var cy = Join("cy");
        ace.Feed(HubFrames.SetTeam(0));
        Until(() => Row("ace").Team == 0);
        bo.Feed(HubFrames.SetTeam(0));
        cy.Feed(HubFrames.SetTeam(1));
        Until(() => Row("bo").Team == 0 && Row("cy").Team == 1);

        // ---- the roster ----
        bo.Feed(new PingMessage { Nonce = 1, RoundTripMs = 48 }.ToBytes());
        Check(
            Until(() => Row("bo") is { PingMs: 48, Away: false }, stepping: true),
            "a pilot's ping reaches everybody's roster",
            $"bo's row: {Row("bo").PingMs} ms, away {Row("bo").Away}"
        );
        bo.Feed(
            new PingMessage
            {
                Nonce = 2,
                RoundTripMs = 49,
                Away = true,
            }.ToBytes()
        );
        Check(
            Until(() => Row("bo").Away, stepping: true),
            "so does being away",
            $"bo's row: {Row("bo").PingMs} ms, away {Row("bo").Away}"
        );
        int rosters = ace.SentOf(LobbyStateMessage.MsgId).Count;
        bo.Feed(
            new PingMessage
            {
                Nonce = 3,
                RoundTripMs = 52,
                Away = true,
            }.ToBytes()
        );
        bo.WaitFor(PongMessage.MsgId, 3);
        Step(5f);
        Check(
            ace.SentOf(LobbyStateMessage.MsgId).Count == rosters,
            "a ping that only wobbles sends no roster",
            $"{ace.SentOf(LobbyStateMessage.MsgId).Count - rosters} roster(s) sent"
        );
        var state = Roster(ace);
        Check(
            state.Rules.StartingCredits == content.Start.StartingCredits
                && state.Rules.Fog == sim.FogEnabled
                && state is { MatchSeconds: -1, PlayedMap: "", StartsIn: LobbyStateMessage.NotStarting },
            "the lobby knows the rules, and that no match is on",
            $"credits {state.Rules.StartingCredits}, {state.MatchSeconds} s, map '{state.PlayedMap}', starts in {state.StartsIn}"
        );

        // ---- who commands, and who stays ----
        bo.Feed(new MakeCommanderMessage { ClientId = Row("bo").Id }.ToBytes());
        Check(
            Heard(bo, "Only the current commander") && Roster(ace).Teams[0].Commander == Row("ace").Id,
            "a pilot can't take command",
            $"team 0's commander is {Roster(ace).Teams[0].Commander}"
        );
        bo.Feed(new RemovePilotMessage { ClientId = Row("ace").Id }.ToBytes());
        Check(
            Heard(bo, "Only the commander") && Row("ace").Team == 0,
            "nor take the commander off the side",
            $"ace is on {Row("ace").Team}"
        );
        ace.Feed(new MakeCommanderMessage { ClientId = Row("bo").Id }.ToBytes());
        Check(
            Until(() => Roster(ace).Teams[0].Commander == Row("bo").Id),
            "the commander hands over command",
            $"team 0's commander is {Roster(ace).Teams[0].Commander}"
        );
        ace.Feed(new RemovePilotMessage { ClientId = Row("cy").Id }.ToBytes());
        Check(
            Until(() => Row("cy").Team == Wire.NoTeam) && Heard(cy, "took you off"),
            "the host takes a pilot off the other side, who is told",
            $"cy is on {Row("cy").Team}"
        );
        cy.Feed(HubFrames.SetTeam(1));
        Check(Until(() => Row("cy").Team == 1), "and they may pick a side again", $"cy is on {Row("cy").Team}");

        // ---- the countdown ----
        ace.Feed(HubFrames.SetReady(true));
        Until(() => Row("ace").Ready);
        Step();
        Check(
            Until(() => Roster(cy).StartsIn == 5) && sim.Phase == Simulation.PhaseLobby,
            "one ready pilot starts a countdown while others aren't ready",
            $"phase {sim.Phase}, starts in {Roster(cy).StartsIn}"
        );
        ace.Feed(HubFrames.SetReady(false));
        Until(() => !Row("ace").Ready);
        Step();
        Check(
            Until(() => Roster(cy).StartsIn == LobbyStateMessage.NotStarting) && sim.Phase == Simulation.PhaseLobby,
            "taking it back stops the countdown",
            $"phase {sim.Phase}, starts in {Roster(cy).StartsIn}"
        );
        ace.Feed(HubFrames.SetReady(true));
        Until(() => Row("ace").Ready);
        Step(4.5f);
        bool early = sim.Phase != Simulation.PhaseLobby;
        Step(1f);
        Check(
            !early
                && sim.Phase == Simulation.PhaseActive
                && Until(() => Roster(cy) is { MatchSeconds: >= 0, StartsIn: LobbyStateMessage.NotStarting }),
            "after five seconds the match is on",
            $"early: {early}, phase {sim.Phase}, {Roster(cy).MatchSeconds} s"
        );

        sim.ReturnToLobby();
        Step();
        Until(() => !Row("ace").Ready);
        foreach (var pilot in new[] { ace, bo, cy })
            pilot.Feed(HubFrames.SetReady(true));
        // Stepping only once all are ready, or the countdown would begin with the first.
        Until(() => Row("ace").Ready && Row("bo").Ready && Row("cy").Ready);
        Step();
        Check(sim.Phase == Simulation.PhaseActive, "with everybody ready it starts at once", $"phase {sim.Phase}");

        link.Cancel();
        return failures;
    }
}
