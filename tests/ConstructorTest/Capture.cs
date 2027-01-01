using SimServer.Content;
using SimServer.Sim;
using StellarAllegiance.Shared;

// Capturing stations, and how stations decide the match (Simulation.Stations.cs). The Scout is given the
// ability for most of these; the last one flies the real thing.
static class CaptureTests
{
    private const byte Garrison = 0,
        Outpost = 1,
        Supremacy = 2,
        Scout = FlightModel.ClassScout;

    public static void Run(string manifest, string worldPath, Action<bool, string, string> check)
    {
        // ---- Who gets in
        {
            var (sim, theirs) = Boot();
            KeepAlive(sim, 1);
            var s = Fly(sim, 1, 0);
            sim.World.BaseShield[theirs] = sim.World.BaseMaxShieldOf(Garrison, 1) * 0.12f;
            Dock(sim, s, theirs);
            check(TeamOf(sim, theirs) == 1 && Flying(sim, 1), "a station with its shield up can't be captured", "it was");

            var plain = Boot(captures: false);
            KeepAlive(plain.sim, 1);
            plain.sim.World.BaseShield[plain.theirs] = 0f;
            Dock(plain.sim, Fly(plain.sim, 1, 0), plain.theirs);
            check(
                TeamOf(plain.sim, plain.theirs) == 1 && Flying(plain.sim, 1),
                "a hull without the ability bounces off an enemy station whose shield is down",
                "it got in"
            );

            sim.World.BaseShield[theirs] = sim.World.BaseMaxShieldOf(Garrison, 1) * 0.08f;
            float hull = sim.World.BaseHealth[theirs] = sim.World.BaseMaxHealthOf(Garrison, 1) * 0.8f;
            Dock(sim, s, theirs);
            check(
                TeamOf(sim, theirs) == 0 && !Flying(sim, 1),
                "a hull with it docks at one whose shield is under 10%, and takes it",
                $"team {TeamOf(sim, theirs)}, still flying {Flying(sim, 1)}"
            );
            float shield = sim.World.BaseShieldFraction(theirs);
            check(
                MathF.Abs(sim.World.BaseHealth[theirs] - hull / 2f) < 1f && shield is > 0.05f and < 0.1f,
                "the station changes sides with half the hull it had and a little shield",
                $"hull {hull} -> {sim.World.BaseHealth[theirs]}, shield {shield}"
            );
            var stats = sim.MatchStats[1];
            check(
                stats is { BaseCaptures: 1, Points: 1000 } && sim.BasesCaptured(0) == 1 && sim.BasesCaptured(1) == 0,
                "the capture scores 1000 and counts for the team",
                $"captures {stats.BaseCaptures}, points {stats.Points}, team {sim.BasesCaptured(0)}"
            );

            // Both sides launch where they now live, and the old owner is shut out.
            uint sector = sim.World.Bases[theirs].SectorId;
            var ours = Fly(sim, 1, 0, sim.World.Bases[theirs].Id);
            check(ours.SectorId == sector, "the new owner launches from it", $"launched in sector {ours.SectorId}");
            var evicted = Fly(sim, 2, 1, sim.World.Bases[theirs].Id);
            var b = sim.World.Bases[theirs];
            float away = (evicted.State.Pos - b.Pos).Length();
            check(away > 1500f, "the old owner launches from the base it has left", $"launched {away:0} from the lost one");

            // Its little shield is still under the threshold, so it can be taken straight back.
            Dock(sim, evicted, theirs);
            check(TeamOf(sim, theirs) == 1, "the loser can take it straight back", $"team {TeamOf(sim, theirs)}");
        }
        {
            var (sim, _) = Boot();
            int receiver = Add(sim, 1, sim.Content.Bases.First(b => !b.Capturable).BaseTypeId);
            var s = Fly(sim, 1, 0);
            sim.World.BaseShield[receiver] = 0f;
            Dock(sim, s, receiver);
            check(TeamOf(sim, receiver) == 1, "a Teleport Receiver can't be captured", "it was");
        }

        // ---- What is under way inside goes with it
        {
            var (sim, theirs) = Boot();
            KeepAlive(sim, 1);
            ulong id = sim.World.Bases[theirs].Id;
            sim.World.TeamStates[1].Credits = 50000;
            sim.EnqueueConstructorBuy(1, Outpost, id);
            ushort dev = (ushort)
                Enumerable
                    .Range(0, sim.Content.Developments.Count)
                    .First(i => sim.Content.Developments[i].Id == "dev-upgrade-garrison");
            sim.EnqueueResearchOp(2, 1, Simulation.ResearchOpStart, id, dev);
            sim.Step();
            check(
                sim.World.ResearchByBase[theirs].Active.Count == 1 && sim.ConstructorCount(1) == 1,
                "the station is researching and building",
                $"research {sim.World.ResearchByBase[theirs].Active.Count}, builds {sim.ConstructorCount(1)}"
            );
            Take(sim, 1, 0, theirs);
            check(
                sim.ConstructorCount(1) == 0 && sim.ConstructorCount(0) == 1,
                "a constructor still in production belongs to the new owner",
                $"builds: {sim.ConstructorCount(0)} new, {sim.ConstructorCount(1)} old"
            );
            int ticks = sim.Content.Developments[dev].BuildTimeSeconds * (int)Simulation.TickHz + 5;
            for (int i = 0; i < ticks; i++)
                sim.Step();
            check(
                sim.World.TeamStates[0].CompletedDevs.Contains(dev) && !sim.World.TeamStates[1].CompletedDevs.Contains(dev),
                "research under way completes for the new owner",
                "research went to the wrong side"
            );
            check(
                sim.Ships.Any(s => s.Kind == ShipKind.Constructor && s.Team == 0),
                "that constructor launches for the new owner",
                "no constructor launched"
            );
        }
        {
            var (sim, _) = Boot();
            int lab = Add(sim, 1, Supremacy);
            var before = sim.World.TeamStates[0].OwnedTechs.Contains("supremacy-1");
            Take(sim, 1, 0, lab);
            check(
                !before && sim.World.TeamStates[0].OwnedTechs.Contains("supremacy-1"),
                "a captured Supremacy brings its tech",
                $"supremacy-1 before {before}, after {sim.World.TeamStates[0].OwnedTechs.Contains("supremacy-1")}"
            );
        }

        // ---- Fog: both sides hear of it, though nobody else is near
        {
            var (sim, theirs) = Boot(fog: true);
            KeepAlive(sim, 1);
            ulong id = sim.World.Bases[theirs].Id;
            Take(sim, 1, 0, theirs);
            check(
                Enumerable.Range(0, 2).All(t => sim.VisionFor((byte)t)!.RevealLogBases.Last() == id),
                "both sides' maps are sent the station again, with its new owner",
                "a side was not told"
            );
        }

        // ---- Winning
        {
            var (sim, theirs) = Boot();
            Add(sim, 1, Outpost);
            int lab = Add(sim, 1, Supremacy);
            Take(sim, 1, 0, theirs);
            check(
                sim.Phase == Simulation.PhaseActive,
                "a side with only a Supremacy and an Outpost left plays on",
                "it is out"
            );
            Take(sim, 1, 0, lab);
            check(
                sim is { Phase: Simulation.PhaseEnded, Winner: 0 }
                    && sim.Events.MatchDecided == (sim.World.Bases[lab].Id, false, false, false),
                "one with only an Outpost left is out",
                $"phase {sim.Phase}, winner {sim.Winner}, decided {sim.Events.MatchDecided}"
            );
        }
        {
            var (sim, theirs) = Boot();
            Add(sim, 1, sim.Content.Bases.First(b => !b.Capturable).BaseTypeId);
            Take(sim, 1, 0, theirs);
            check(sim.Phase == Simulation.PhaseEnded, "a Teleport Receiver does not keep a side in", $"phase {sim.Phase}");
        }
        foreach (int goal in new[] { 75, 76 })
        {
            // Four major stations: 1 garrison + 1 supremacy each. Taking one makes three of four.
            var (sim, _) = Boot();
            Add(sim, 0, Supremacy);
            int lab = Add(sim, 1, Supremacy);
            for (int i = 0; i < 3; i++)
                Add(sim, 1, Outpost); // would tip the count if they mattered
            sim.ConquestPercent = goal;
            Take(sim, 1, 0, lab);
            check(
                (sim is { Phase: Simulation.PhaseEnded, Winner: 0 } && sim.Events.MatchDecided is { Conquest: true })
                    == (goal == 75),
                $"conquest at {goal}%: holding 3 of 4 major stations {(goal == 75 ? "wins" : "is not enough")}",
                $"phase {sim.Phase}, winner {sim.Winner}"
            );
        }
        {
            var (sim, _) = Boot();
            Add(sim, 0, Supremacy);
            int lab = Add(sim, 1, Supremacy);
            Take(sim, 1, 0, lab);
            check(sim.Phase == Simulation.PhaseActive, "conquest is off unless turned on", $"phase {sim.Phase}");
        }

        // ---- As it is meant to go: the Hvy Troop Transport breaks an Expansion's shield with an SRM EMP and flies in
        {
            var (sim, _) = Boot(captures: false, techs: ["expansion-1", "expansion-adv", "hvy-troop-transport", "srm-emp"]);
            byte Class(string name) => sim.Content.Ships.First(s => s.Name == name).ClassId;
            byte expansion = (byte)sim.Content.StationCatalog.First(s => s.Id == "expansion").BaseTypeId;
            KeepAlive(sim, 1);
            // Near its garrison: a missile is lost past the sector's edge, where Add would put the station.
            var home = sim.World.Bases.First(x => x.Team == 1);
            sim.World.CreateBase(1, expansion, home.SectorId, home.Pos + new Vec3(0f, 800f, 0f));
            int station = sim.World.Bases.Count - 1;
            sim.World.TeamStates[0].OwnedTechs.Remove("research-base");
            sim.EnqueueJoin(1, 0, Class("Hvy Troop Transport"), [], 0);
            sim.Step();
            var s = sim.Ships.First(x => x.OwnerClientId == 1);
            var b = sim.World.Bases[station];
            float hull = sim.World.BaseHealth[station];
            for (int i = 0; i < 400 && sim.World.BaseShieldFraction(station) >= 0.1f; i++)
            {
                s.SectorId = b.SectorId;
                s.State.Pos = b.Pos + new Vec3(0f, 0f, -sim.World.BaseReachOf(b.BaseTypeId) - 150f);
                s.State.Vel = s.State.AngVel = default;
                s.State.Rot = Quat.Identity;
                s.HeldInput = new ShipInputState { Firing2 = true, LockTargetId = GameContent.BaseLockId(b.Id) };
                sim.Step();
            }
            float left = sim.World.BaseShieldFraction(station);
            check(
                left < 0.1f && sim.World.BaseHealth[station] == hull,
                "SRM EMP takes down an Expansion's shield and leaves its hull alone",
                $"shield {left}, hull {hull} -> {sim.World.BaseHealth[station]}"
            );
            Dock(sim, s, station);
            check(
                TeamOf(sim, station) == 0 && sim.World.TeamStates[0].OwnedTechs.Contains("research-base"),
                "the stock Hvy Troop Transport then takes it, with the techs an Expansion grants",
                $"team {TeamOf(sim, station)}"
            );
            var tiers = sim.Content.Bases.Where(d => d.Name is "Expansion Complex" or "Adv Expansion Complex").ToList();
            check(
                tiers.Count == 2 && tiers.All(d => d.Major),
                "both Expansions are major stations: a side with one left is still in the match",
                string.Join(", ", tiers.Select(d => $"{d.Name} {d.Major}"))
            );
        }

        (Simulation sim, int theirs) Boot(bool captures = true, bool fog = false, string[]? techs = null)
        {
            var c = ContentLoader.Load(manifest, worldPath);
            foreach (string tech in techs ?? [])
                c.Start.BaseTechs.Add(tech);
            if (captures)
                c.Ships.First(s => s.ClassId == Scout).Roles |= HullRoles.Capture;
            var sim = new Simulation(new World(7, c.World, c.Bases[0].MaxHealth, c.Start, c.Ships, c.Bases), c, rngSeed: 7)
            {
                PigsEnabled = false,
                MinersEnabled = false,
                FogEnabled = fog,
                VisionSynchronous = fog,
                AttributesEnabled = false,
            };
            sim.StartMatch();
            return (sim, sim.World.Bases.FindIndex(b => b.Team == 1));
        }
    }

    private static byte TeamOf(Simulation sim, int station) => sim.World.Bases[station].Team;

    internal static bool Flying(Simulation sim, int client) => sim.Ships.Any(s => s.OwnerClientId == client && s.Alive);

    // Another station for a side, clear of its garrison.
    internal static int Add(Simulation sim, byte team, byte type)
    {
        var home = sim.World.Bases.First(b => b.Team == team);
        sim.World.CreateBase(team, type, home.SectorId, home.Pos + new Vec3(0f, 3000f * sim.World.Bases.Count, 0f));
        return sim.World.Bases.Count - 1;
    }

    // A major station, so the side is still in the match without its garrison.
    private static void KeepAlive(Simulation sim, byte team) => Add(sim, team, Supremacy);

    internal static Simulation.ShipSim Fly(Simulation sim, int client, byte team, ulong from = 0)
    {
        sim.EnqueueJoin(client, team, Scout, [], from);
        sim.Step();
        return sim.Ships.First(s => s.OwnerClientId == client);
    }

    // Puts the ship in the mouth of the station's biggest door, flying in.
    private static void Dock(Simulation sim, Simulation.ShipSim s, int station)
    {
        var b = sim.World.Bases[station];
        var faces = sim.World.BaseDockFacesOf(b.BaseTypeId);
        s.SectorId = b.SectorId;
        s.State.Rot = Quat.Identity;
        s.State.AngVel = default;
        if (faces.Length > 0)
        {
            var door = faces[sim.World.BaseLargestDockFaceOf(b.BaseTypeId)];
            s.State.Pos = b.Pos + door.Center;
            s.State.Vel = door.Normal * 5f;
        }
        else
            s.State.Pos = b.Pos;
        sim.Step();
    }

    internal static void Take(Simulation sim, int client, byte team, int station)
    {
        var s = Fly(sim, client, team);
        sim.World.BaseShield[station] = 0f;
        Dock(sim, s, station);
    }
}
