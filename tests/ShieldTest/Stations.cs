using SimServer.Content;
using SimServer.Sim;
using StellarAllegiance.Shared;

// Station shields and repair (Simulation.Stations.cs): what a shield soaks, the order things mend in, and the ER
// Nanite on a station. The team attributes that scale them are TeamBoostTest's.
static class StationShieldTests
{
    private const uint Nanite1 = 15,
        GatGun1 = 0,
        RailGun = 33; // no damage type: the same against everything, stations included
    private const byte Fighter = FlightModel.ClassFighter;

    public static void Run(string stockPath, string worldPath, Action<bool, string, string> check)
    {
        // ---- A shield soaks first, and what it can't hold goes on to the hull
        {
            var (sim, home, theirs) = Boot(mending: false);
            var gun = Spawn(sim, 1, 0, RailGun);
            float shot = sim.Content.Weapons.First(w => w.WeaponId == RailGun).Damage;
            sim.World.BaseShield[theirs] = shot * 1.5f;
            float hull = sim.World.BaseHealth[theirs];
            Shoot(sim, gun, theirs);
            check(
                Near(sim.World.BaseShield[theirs], shot * 0.5f) && sim.World.BaseHealth[theirs] == hull,
                "a station's shield soaks a whole hit",
                $"shield {sim.World.BaseShield[theirs]}, hull lost {hull - sim.World.BaseHealth[theirs]}"
            );
            Shoot(sim, gun, theirs);
            check(
                sim.World.BaseShield[theirs] == 0f && Near(hull - sim.World.BaseHealth[theirs], shot * 0.5f),
                "the hit that breaks it reaches the hull with what is left",
                $"shield {sim.World.BaseShield[theirs]}, hull lost {hull - sim.World.BaseHealth[theirs]} of {shot * 0.5f}"
            );
        }
        {
            var (sim, _, theirs) = Boot(mending: false);
            float shield = sim.World.BaseShield[theirs];
            Shoot(sim, Spawn(sim, 1, 0, GatGun1), theirs);
            check(
                shield > 0f && sim.World.BaseShield[theirs] == shield,
                "a fighter's gun does nothing to a station's shield",
                $"shield {shield} -> {sim.World.BaseShield[theirs]}"
            );
        }

        // ---- Hull first, then shield; a wreck stays a wreck
        {
            var (sim, home, theirs) = Boot(mending: true);
            var def = sim.Content.Bases.First(b => b.BaseTypeId == sim.World.Bases[home].BaseTypeId);
            float max = sim.World.BaseMaxHealthOf(def.BaseTypeId, 0);
            sim.World.BaseHealth[home] = max - def.HullRegen; // one second short
            sim.World.BaseShield[home] = 0f;
            Steps(sim, Simulation.TickHz / 2);
            check(
                Near(sim.World.BaseHealth[home], max - def.HullRegen / 2f) && sim.World.BaseShield[home] == 0f,
                "a damaged station mends its hull and leaves the shield down",
                $"hull {sim.World.BaseHealth[home]} of {max}, shield {sim.World.BaseShield[home]}"
            );
            Steps(sim, Simulation.TickHz * 3 / 2 + 2);
            check(
                sim.World.BaseHealth[home] == max && MathF.Abs(sim.World.BaseShield[home] - def.ShieldRegen) < 1f,
                "once the hull is whole the shield charges",
                $"hull {sim.World.BaseHealth[home]} of {max}, shield {sim.World.BaseShield[home]}"
            );

            // An extra base, so that its loss leaves the match running.
            var at = sim.World.Bases[theirs];
            sim.World.CreateBase(1, 1, at.SectorId, at.Pos + new Vec3(0f, 3000f, 0f));
            int wreck = sim.World.Bases.Count - 1;
            sim.World.BaseHealth[wreck] = sim.World.BaseShield[wreck] = 0f;
            Steps(sim, Simulation.TickHz);
            check(
                sim.World.BaseHealth[wreck] == 0f && sim.World.BaseShield[wreck] == 0f,
                "a destroyed station does not mend",
                $"wreck hull {sim.World.BaseHealth[wreck]}, shield {sim.World.BaseShield[wreck]}"
            );
        }

        // ---- ER Nanite
        {
            var (sim, home, theirs) = Boot(mending: false);
            var healer = Spawn(sim, 1, 0, Nanite1);
            var gun = sim.Content.Weapons.First(w => w.WeaponId == Nanite1);
            float hurt = sim.World.BaseHealth[home] / 2f;
            sim.World.BaseHealth[home] = sim.World.BaseHealth[theirs] = hurt;
            sim.World.BaseShield[home] = 50f;
            Shoot(sim, healer, home);
            check(
                Near(sim.World.BaseHealth[home] - hurt, gun.Damage * 0.29f) && sim.World.BaseShield[home] == 50f,
                $"an ER Nanite mends a friendly station's hull by the table's share of its power ({gun.Damage * 0.29f}), not its shield",
                $"mended {sim.World.BaseHealth[home] - hurt}, shield {sim.World.BaseShield[home]}"
            );
            sim.World.BaseHealth[home] = hurt * 2f;
            Shoot(sim, healer, home);
            check(
                sim.World.BaseShield[home] == 50f,
                "on a whole hull it does nothing: it never charges the shield",
                $"shield {sim.World.BaseShield[home]}"
            );
            Shoot(sim, healer, theirs);
            check(
                sim.World.BaseHealth[theirs] == hurt,
                "it does nothing to an enemy station",
                $"{sim.World.BaseHealth[theirs]}"
            );
        }

        (Simulation, int home, int theirs) Boot(bool mending)
        {
            var c = ContentLoader.Load(stockPath, worldPath);
            foreach (string tech in new[] { "supremacy-1", "shipyard-1" }) // the Enh Fighter, the Rail Gun
                c.Start.BaseTechs.Add(tech);
            foreach (var h in c.Ships.SelectMany(s => s.Hardpoints))
                h.AcceptMask = 0;
            if (!mending)
                foreach (var b in c.Bases)
                    b.HullRegen = b.ShieldRegen = 0f;
            var sim = new Simulation(new World(7, c.World, c.Bases[0].MaxHealth, c.Start, c.Ships, c.Bases), c, rngSeed: 7)
            {
                PigsEnabled = false,
                MinersEnabled = false,
                FogEnabled = false,
                AttributesEnabled = false,
                EnergyEnabled = false, // a Fighter's pool can't pay for a Rail Gun shot
            };
            sim.StartMatch();
            return (sim, sim.World.Bases.FindIndex(b => b.Team == 0), sim.World.Bases.FindIndex(b => b.Team == 1));
        }
    }

    private static bool Near(float a, float b) => MathF.Abs(a - b) < 0.1f;

    private static Simulation.ShipSim Spawn(Simulation sim, int client, byte team, uint gun)
    {
        const uint None = HardpointDef.NoWeapon;
        sim.EnqueueJoin(client, team, Fighter, [], 0, [(0, None), (1, None), (3, gun), (2, None)]);
        sim.Step();
        return sim.Ships.First(s => s.OwnerClientId == client);
    }

    private static void Steps(Simulation sim, uint n)
    {
        for (uint i = 0; i < n; i++)
            sim.Step();
    }

    // Fires one shot at a station from just off its hull and waits for it to land.
    private static void Shoot(Simulation sim, Simulation.ShipSim s, int station)
    {
        var b = sim.World.Bases[station];
        uint last = s.LastFireTick;
        for (int i = 0; i < 90; i++)
        {
            s.SectorId = b.SectorId;
            s.State.Pos = b.Pos + new Vec3(0f, 0f, -sim.World.BaseReachOf(b.BaseTypeId) - 60f);
            s.State.Vel = s.State.AngVel = default;
            s.State.Rot = Quat.Identity;
            s.HeldInput = new ShipInputState { Firing = s.LastFireTick == last };
            sim.Step();
        }
    }
}
