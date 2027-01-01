using SimServer.Content;
using SimServer.Sim;
using StellarAllegiance.Shared;

// Matches of more than two sides (Simulation.Stations.cs): one that loses its last major station is out, and the rest
// play on until one is left.
static class SidesTests
{
    private const byte Garrison = 0,
        Outpost = 1,
        Supremacy = 2,
        Scout = FlightModel.ClassScout;

    public static void Run(string manifest, string worldPath, Action<bool, string, string> check)
    {
        // ---- The world takes its sides from the map
        {
            var sim = Boot("Six Thrones");
            check(
                sim.World.TeamCount == 6 && sim.World.TeamStates.Count == 6 && Alive(sim) == "0,1,2,3,4,5",
                "Six Thrones is a match of six sides",
                $"{sim.World.TeamCount} sides, standing: {Alive(sim)}"
            );
            check(Refuses(0, 2), "a map that skips a team number does not load", "it did");
            check(Refuses(0, 1, 2, 3, 4, 5, 6), "nor does one of seven sides", "it did");
        }

        // ---- Nobody starts better placed: every home is as far from the others, over as many gates
        {
            var maps = MapLoader.LoadAvailable(MapsDir(), null);
            foreach (string name in maps.Keys.Order())
            {
                var c = Content(name);
                var world = new World(7, c.World, c.Bases[0].MaxHealth, c.Start, c.Ships, c.Bases);
                string[] places =
                [
                    .. world.Bases.Select(home =>
                        $"{maps[name].Links!.Count(l => l.Contains(home.SectorId))} gates, others at "
                        + string.Join(
                            ",",
                            world
                                .Bases.Where(b => b != home)
                                .Select(b => Hops(maps[name], home.SectorId, b.SectorId))
                                .Order()
                        )
                    ),
                ];
                check(
                    places.Distinct().Count() == 1,
                    $"{name}: {world.TeamCount} sides, each with {places[0]} jumps",
                    $"{name} is uneven: {string.Join(" | ", places)}"
                );
            }
            var counts = maps.Values.Select(m => m.Sectors.Count(s => s.Garrison is not null)).ToHashSet();
            check(counts.SetEquals([2, 3, 4, 5, 6]), "there is a map for every number of sides", string.Join(",", counts));
        }

        // ---- One side out, two play on
        {
            var sim = Boot("Tricorne", miners: true);
            Add(sim, 1, Outpost);
            for (int i = 0; i < 60; i++)
                sim.Step(); // the miners launch
            var pilot = Fly(sim, 11, 1);
            Fly(sim, 12, 2);
            sim.World.TeamStates[1].Credits = 50000;
            sim.EnqueueConstructorBuy(1, Outpost, sim.World.Bases[Home(sim, 1)].Id);
            sim.Step();
            int before = sim.Ships.Count(s => s.Team == 1),
                others = sim.Ships.Count(s => s.Team != 1);
            check(
                before > 1 && sim.ConstructorCount(1) == 1,
                "side 1 has a pilot and drones out, and a constructor in the works",
                $"{before} ships, {sim.ConstructorCount(1)} constructors"
            );

            Take(sim, 1, 0, Home(sim, 1));
            check(
                sim.Phase == Simulation.PhaseActive && sim.IsOut(1) && !sim.IsOut(0) && !sim.IsOut(2),
                "a side with only an Outpost left is out, and the others play on",
                $"phase {sim.Phase}, winner {sim.Winner}, out: {sim.IsOut(0)} {sim.IsOut(1)} {sim.IsOut(2)}"
            );
            check(
                sim.Events.SidesOut.SequenceEqual([((byte)1, false)]),
                "that is told once",
                string.Join(",", sim.Events.SidesOut)
            );
            sim.Step();
            check(
                sim.Ships.All(s => s.Team != 1) && !Flying(sim, 11) && sim.ConstructorCount(1) == 0,
                "all it had flying or in the works is gone",
                $"{sim.Ships.Count(s => s.Team == 1)} ships, {sim.ConstructorCount(1)} constructors"
            );
            check(
                sim.Events.Deaths.Contains((pilot.ShipId, Simulation.GoneSideOut))
                    && !sim.Ships.Any(s => s.OwnerClientId == 11),
                "its pilot goes up with it, and without a pod",
                string.Join(", ", sim.Events.Deaths)
            );
            check(
                Flying(sim, 12) && sim.Ships.Count(s => s.Team != 1) >= others,
                "the other sides keep their ships",
                $"{sim.Ships.Count(s => s.Team != 1)} of {others}"
            );
            check(
                sim.World.Bases.Where((b, i) => b.Team == 1 && sim.World.BaseHealth[i] > 0f).Count() == 1,
                "its Outpost still stands",
                "it is gone"
            );
            check(sim.Events.SidesOut.Count == 0, "nobody hears of it again", string.Join(",", sim.Events.SidesOut));

            sim.EnqueueJoin(11, 1, Scout, [], 0);
            for (int i = 0; i < 300; i++)
                sim.Step();
            check(
                sim.Ships.All(s => s.Team != 1),
                "nothing of that side launches any more, from its Outpost or by itself",
                $"{sim.Ships.Count(s => s.Team == 1)} ships"
            );

            Take(sim, 1, 0, Home(sim, 2));
            check(
                sim is { Phase: Simulation.PhaseEnded, Winner: 0 } && sim.Events.MatchDecided is { Conquest: false },
                "the last side left wins",
                $"phase {sim.Phase}, winner {sim.Winner}"
            );

            sim.StartMatch();
            check(!sim.IsOut(1) && !sim.IsOut(2), "everybody is back in the next match", "a side is still out");
        }

        // ---- Giving up
        {
            var sim = Boot("Tricorne");
            Add(sim, 1, Supremacy);
            sim.EnqueueResign(1);
            sim.Step();
            check(
                sim.Phase == Simulation.PhaseActive && sim.IsOut(1) && sim.Events.SidesOut.SequenceEqual([((byte)1, true)]),
                "a side that resigns is out with its stations standing, and the others play on",
                $"phase {sim.Phase}, out {sim.IsOut(1)}"
            );
            sim.ConquestPercent = 40;
            Take(sim, 1, 0, Home(sim, 2));
            check(
                sim is { Phase: Simulation.PhaseEnded, Winner: 0 },
                "what it left standing wins it nothing",
                $"phase {sim.Phase}, winner {sim.Winner}"
            );

            sim.StartMatch();
            sim.EnqueueResign(0);
            sim.EnqueueResign(1);
            sim.EnqueueResign(2);
            sim.Step();
            check(
                sim is { Phase: Simulation.PhaseEnded, Winner: 2 }
                    && sim.Events.MatchDecided is { Resigned: true, Destroyed: false },
                "the last side that hasn't wins",
                $"phase {sim.Phase}, winner {sim.Winner}"
            );
        }

        // ---- The third side can win a fight it only watched
        {
            var sim = Boot("Tricorne");
            Take(sim, 1, 0, Home(sim, 1));
            Take(sim, 3, 2, Home(sim, 0));
            check(
                sim.IsOut(0) == (sim.MajorStationsOf(0) == 0),
                "a side is out exactly when it has no major station",
                "it isn't"
            );
            // Side 0 still holds what it took from side 1.
            Take(sim, 3, 2, sim.World.Bases.FindIndex(b => b.Team == 0));
            check(
                sim is { Phase: Simulation.PhaseEnded, Winner: 2 },
                "side 2 wins",
                $"phase {sim.Phase}, winner {sim.Winner}"
            );
        }

        // ---- Conquest
        {
            // Three of six each for sides 0 and 1 would both reach 40%.
            var sim = Boot("Tricorne");
            Add(sim, 0, Supremacy);
            Add(sim, 1, Supremacy);
            int extra = Add(sim, 2, Supremacy);
            sim.ConquestPercent = 30;
            Add(sim, 2, Outpost);
            check(sim.Phase == Simulation.PhaseActive, "level sides play on, whatever the goal", $"winner {sim.Winner}");
            Take(sim, 1, 0, extra);
            check(
                sim is { Phase: Simulation.PhaseEnded, Winner: 0 } && sim.Events.MatchDecided is { Conquest: true },
                "with several over the goal, the largest share wins",
                $"phase {sim.Phase}, winner {sim.Winner}"
            );
        }

        Simulation Boot(string map, bool miners = false)
        {
            var c = Content(map);
            var sim = new Simulation(new World(7, c.World, c.Bases[0].MaxHealth, c.Start, c.Ships, c.Bases), c, rngSeed: 7)
            {
                PigsEnabled = false,
                MinersEnabled = miners,
                FogEnabled = false,
                AttributesEnabled = false,
            };
            sim.StartMatch();
            return sim;
        }

        string MapsDir() => Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(manifest))!, "maps");

        ContentSet Content(string map)
        {
            var c = ContentLoader.Load(manifest, worldPath);
            MapLoader.ApplyTo(MapLoader.Resolve(MapLoader.LoadAvailable(MapsDir(), null), map), c.World);
            c.Ships.First(s => s.ClassId == Scout).Roles |= HullRoles.Capture;
            return c;
        }

        bool Refuses(params int[] teams)
        {
            var c = Content("Six Thrones");
            int next = 0;
            foreach (var s in c.World.Sectors)
                s.Garrison = next < teams.Length ? new SectorGarrison { Team = (byte)teams[next++] } : null;
            try
            {
                _ = new World(7, c.World, c.Bases[0].MaxHealth, c.Start, c.Ships, c.Bases);
                return false;
            }
            catch (InvalidOperationException e)
            {
                return e.Message.Contains("team");
            }
        }
    }

    private static int Hops(MapDef map, uint from, uint to)
    {
        HashSet<uint> reached = [from];
        for (int hops = 0; ; hops++)
        {
            if (reached.Contains(to))
                return hops;
            int before = reached.Count;
            reached.UnionWith(map.Links!.Where(l => l.Any(reached.Contains)).SelectMany(l => l).ToArray());
            if (reached.Count == before)
                return -1;
        }
    }

    private static string Alive(Simulation sim) =>
        string.Join(",", Enumerable.Range(0, sim.World.TeamCount).Where(t => sim.MajorStationsOf((byte)t) > 0));

    private static int Home(Simulation sim, byte team) =>
        sim.World.Bases.FindIndex(b => b.Team == team && b.BaseTypeId == Garrison);

    private static bool Flying(Simulation sim, int client) => CaptureTests.Flying(sim, client);

    private static int Add(Simulation sim, byte team, byte type) => CaptureTests.Add(sim, team, type);

    private static Simulation.ShipSim Fly(Simulation sim, int client, byte team) => CaptureTests.Fly(sim, client, team);

    private static void Take(Simulation sim, int client, byte team, int station) =>
        CaptureTests.Take(sim, client, team, station);
}
