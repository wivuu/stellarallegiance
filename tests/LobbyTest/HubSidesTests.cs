using SimServer.Backend;
using SimServer.Content;
using SimServer.Net;
using SimServer.Sim;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;
using TestKit;

// The lobby of a map with more than two sides, against the real hub: which sides there are to join, before the match and
// once one of them is out.
static class HubSidesTests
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

        string dir = Path.Combine(AppContext.BaseDirectory, "content");
        string core = Path.Combine(dir, "core");
        var maps = MapLoader.LoadAvailable(Path.Combine(dir, "maps"), null);
        ContentSet Content(string map)
        {
            var c = ContentLoader.Load(Path.Combine(core, "core.manifest.yaml"), Path.Combine(core, "world.yaml"));
            MapLoader.ApplyTo(MapLoader.Resolve(maps, map), c.World);
            return c;
        }
        World Build(string map)
        {
            var c = Content(map);
            return new World(7, c.World, c.Bases[0].MaxHealth, c.Start, c.Ships, c.Bases);
        }

        var content = Content("Tricorne");
        content.Ships.First(s => s.ClassId == FlightModel.ClassScout).Roles |= HullRoles.Capture;
        var sim = new Simulation(Build("Tricorne"), content) { PigsEnabled = false, MinersEnabled = false };
        var hub = new ClientHub(
            sim,
            new OpenAuthenticator(),
            new InMemoryPlayerDirectory(),
            new ReadyUpMatchmaker(autoStart: false),
            "Tricorne",
            MapCatalog.Build(maps, content.World, 7, content.Bases[0].MaxHealth, content.Start, content.Ships)
        );
        sim.ShouldStartMatch = hub.ShouldStartMatch;
        sim.OnReturnToLobby = hub.OnReturnToLobby;
        sim.OnMatchStart = hub.OnMatchStart;
        using var link = new CancellationTokenSource();

        // The hub works on tasks of its own: what a pilot has been sent may be a moment behind the last Step.
        bool Until(Func<bool> condition)
        {
            for (int i = 0; i < 1000 && !condition(); i++)
            {
                sim.Step();
                hub.AfterStep();
                Thread.Sleep(5);
            }
            return condition();
        }
        FakeHubTransport ace = null!;
        LobbyStateMessage Roster() => LobbyStateMessage.Parse(ace.SentOf(LobbyStateMessage.MsgId).Last());
        byte TeamOf(string name) => Roster().Players.First(p => p.Name == name).Team;
        int Said(FakeHubTransport t, string text) =>
            t.SentOf(ChatRelayMessage.MsgId).Count(f => ChatRelayMessage.Parse(f).Text.Contains(text));
        FakeHubTransport Join(string name)
        {
            var t = new FakeHubTransport();
            _ = hub.HandleConnection(t, link.Token);
            t.Feed(HubFrames.Hello(name));
            t.WaitFor(LobbyStateMessage.MsgId);
            return t;
        }

        // Puts the ship in the mouth of that side's biggest door, flying in.
        void CaptureHomeOf(byte team, Simulation.ShipSim ship)
        {
            int home = sim.World.Bases.FindIndex(b => b.Team == team);
            var station = sim.World.Bases[home];
            var door = sim.World.BaseDockFacesOf(station.BaseTypeId)[sim.World.BaseLargestDockFaceOf(station.BaseTypeId)];
            sim.World.BaseShield[home] = 0f;
            ship.SectorId = station.SectorId;
            ship.State.Rot = Quat.Identity;
            ship.State.AngVel = default;
            ship.State.Pos = station.Pos + door.Center;
            ship.State.Vel = door.Normal * 5f;
        }

        ace = Join("ace");
        var bo = Join("bo");
        Until(() => Roster().Players.Length == 2);
        Check(Roster().Teams.Length == 3, "the lobby lists the three sides of the map", $"{Roster().Teams.Length} sides");

        // ---- a map with other sides ----
        ace.Feed(new SetMapMessage { MapName = "Six Thrones" }.ToBytes());
        Check(Until(() => Roster().Teams.Length == 6), "picking a map of six lists six", $"{Roster().Teams.Length} sides");
        bo.Feed(HubFrames.SetTeam(5));
        Check(Until(() => TeamOf("bo") == 5), "and the sixth can be joined", $"bo is on {TeamOf("bo")}");
        ace.Feed(new SetMapMessage { MapName = "Tricorne" }.ToBytes());
        Check(
            Until(() => TeamOf("bo") == Wire.NoTeam && Roster().Teams.Length == 3)
                && Until(() => Said(bo, "has no place for") == 1),
            "back on a map of three its pilot is without a side, and told so",
            $"bo is on {TeamOf("bo")}, {Roster().Teams.Length} sides"
        );
        bo.Feed(HubFrames.SetTeam(3));
        bo.Feed(HubFrames.SetTeam(1)); // read in order, so the first has been turned down by the time this shows
        int fourth = 0;
        Until(() =>
        {
            fourth += TeamOf("bo") == 3 ? 1 : 0;
            return TeamOf("bo") == 1;
        });
        Check(TeamOf("bo") == 1 && fourth == 0, "a side the map doesn't have can't be joined", $"bo is on {TeamOf("bo")}");

        // ---- the match ----
        ace.Feed(HubFrames.SetTeam(2));
        Until(() => TeamOf("ace") == 2);
        ace.Feed(HubFrames.SetReady(true));
        Check(
            Until(() => sim.Phase == Simulation.PhaseActive),
            "a ready pilot on the third side starts the match",
            $"phase {sim.Phase}"
        );
        bo.Feed(HubFrames.Spawn(FlightModel.ClassScout));
        Until(() => sim.Ships.Any(s => s.Team == 1));
        ace.Feed(HubFrames.Spawn(FlightModel.ClassScout));
        Until(() => sim.Ships.Any(s => s.Team == 2));
        CaptureHomeOf(1, sim.Ships.First(s => s.Team == 2));
        Check(
            Until(() => Said(ace, "is out: it has no main base left") == 1) && sim.Phase == Simulation.PhaseActive,
            "everybody hears that a side is out, and the match goes on",
            $"heard {Said(ace, "is out")} times, phase {sim.Phase}"
        );
        Check(Until(() => sim.Ships.All(s => s.Team != 1)), "its ships are gone", "one still flies");
        bo.Feed(HubFrames.Spawn(FlightModel.ClassScout));
        Check(
            Until(() => Said(bo, "is out of the match") == 1) && sim.Ships.All(s => s.Team != 1),
            "its pilot can't launch",
            $"told {Said(bo, "is out of the match")} times, {sim.Ships.Count(s => s.Team == 1)} ships"
        );
        bo.Feed(HubFrames.SetTeam(0));
        Check(Until(() => TeamOf("bo") == 0), "but may join another side", $"bo is on {TeamOf("bo")}");
        ace.Feed(HubFrames.SetTeam(1));
        Check(
            Until(() => Said(ace, "is out of the match") == 1) && TeamOf("ace") != 1,
            "nobody can join the side that is out",
            $"ace is on {TeamOf("ace")}"
        );

        link.Cancel();
        return failures;
    }
}
