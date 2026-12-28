using StellarAllegiance.Shared;
using static StellarAllegiance.Shared.Vec3;

namespace SimServer.Sim;

// Obstacle-avoidance steering fields — the `avoid` delegates injected into the shared AutoSteer
// geometry by every synthesized-input flyer (PIG combat brain, player autopilot, miners,
// constructors). Each pass bends a desired flight direction around solid obstacles ahead by
// summing a perpendicular push per obstacle, scaled by how soon (proj/lookahead) and how squarely
// (perp/clearance) the current line pierces it. Tuning comes from the PIG knobs (world.yaml `ai:`
// avoid-lookahead / avoid-margin) — one authored avoidance feel for every AI flyer.
//
// All of this is SERVER-ONLY steering: clients never predict AI-driven ships (Simulation.Pig.cs
// banner), so there is no cross-runtime determinism contract here — the behavioral AI suites
// (Aleph/Rescue/Missile/Mine/Fog/Autopilot) are the guard on any tuning change. Every flyer that flies
// AT an obstacle on purpose must exclude it (excludeRockId/excludeBaseId) or the push fights the
// approach — dock targets, keep-station anchors, mining claims, attack-standoff bases.
public sealed partial class Simulation
{
    // The push one obstacle gives a line of flight that pierces its clearance shell: sideways, at full strength
    // from the moment it comes within `lookahead` (to its center), fading only as the line clears the shell. No
    // ramp with distance: far out is where a fast ship still has the room to get around something fat.
    private static Vec3 PushAround(Vec3 pos, Vec3 dir, Vec3 center, float clearance, float lookahead)
    {
        float proj = Dot(center - pos, dir);
        if (proj <= 0f || proj > lookahead)
            return default;
        Vec3 off = pos + dir * proj - center;
        float perp = off.Length();
        return perp >= clearance ? default : NormalizeOr(off, PerpendicularTo(dir)) * (1f - perp / clearance);
    }

    private static Vec3 Bend(Vec3 dir, Vec3 steer) =>
        steer.LengthSquared() < 1e-8f ? dir : NormalizeOr(dir + steer * 1.5f, dir);

    // Bend desiredDir around the asteroids ahead. The bigger the rock, the earlier: its own radius on top of
    // avoid-lookahead, both from its near side.
    // excludeRockId (default 0 = none) skips one rock from the avoidance scan — used by a miner flying
    // AT / harvesting a rock, so the avoid deflection never swings its nose off the very rock it's
    // heading for.
    private Vec3 AvoidRocks(uint sector, Vec3 pos, Vec3 desiredDir, ulong excludeRockId = 0)
    {
        Vec3 dir = NormalizeOr(desiredDir, new Vec3(0f, 0f, 1f));
        Vec3 steer = default;
        var grid = World.RockGrid(sector);
        int cx = World.CellOf(pos.X),
            cy = World.CellOf(pos.Y),
            cz = World.CellOf(pos.Z);
        int reach = (int)MathF.Ceiling((PigAvoidLookahead + 2f * World.MaxRockRadius) / World.GridCell);
        for (int gx = cx - reach; gx <= cx + reach; gx++)
        for (int gy = cy - reach; gy <= cy + reach; gy++)
        for (int gz = cz - reach; gz <= cz + reach; gz++)
        {
            if (!grid.TryGetValue((gx, gy, gz), out var cell))
                continue;
            foreach (var rock in cell)
            {
                if (rock.Id == excludeRockId)
                    continue; // don't avoid the rock we're flying at / mining
                // Deliberately the SPAWN radius (not RockCurrentRadius): steering wider around a mined
                // rock is harmless (extra clearance), and this runs inside the PIG-determinism-guarded
                // brain — reading live ore state here would couple avoidance to harvest timing. v1 keeps
                // PIG avoidance at spawn size (conservative, documented).
                float clearance = rock.Radius + World.ShipRadius + PigAvoidMargin;
                steer += PushAround(pos, dir, rock.Pos, clearance, PigAvoidLookahead + 2f * rock.Radius);
            }
        }
        return Bend(dir, steer);
    }

    // Bend desiredDir around base hull spheres lying ahead — the same push as AvoidRocks, applied to World.Bases
    // in the sector (every base is solid to every ship: enemy hulls bounce outright, own bases bounce everywhere
    // but the docking doors, and destroyed bases keep their slot AND their collision, so no health filter here).
    // Two differences: the lookahead is twice avoid-lookahead from the base's surface, and the clearance shell is
    // fatter (an extra radius/5) — trajectory lags the nose, so a ship riding the shell boundary dips inside it.
    // excludeBaseId skips the base the caller is deliberately flying at (dock target / keep-station
    // anchor) so avoidance never fights an intentional approach — the dock maneuver's own detour
    // geometry (DockApproach) and the arrival stop shells own that base's clearance.
    private Vec3 AvoidBases(uint sector, Vec3 pos, Vec3 desiredDir, ulong excludeBaseId)
    {
        Vec3 dir = NormalizeOr(desiredDir, new Vec3(0f, 0f, 1f));
        Vec3 steer = default;
        foreach (var b in World.Bases)
        {
            if (b.SectorId != sector || b.Id == excludeBaseId)
                continue;
            float radius = World.BaseRadiusOf(b.BaseTypeId);
            float clearance = radius * 1.2f + World.ShipRadius + PigAvoidMargin;
            steer += PushAround(pos, dir, b.Pos, clearance, PigAvoidLookahead * 2f + radius);
        }
        return Bend(dir, steer);
    }

    // The full obstacle field for every AI flyer (PIGs, player autopilot, miners, constructors):
    // rocks (minus the one being flown at) then base hulls (minus the one being docked at /
    // station-kept on / shelled from standoff).
    private Vec3 AvoidObstacles(uint sector, Vec3 pos, Vec3 desiredDir, ulong excludeRockId = 0, ulong excludeBaseId = 0) =>
        AvoidBases(sector, pos, AvoidRocks(sector, pos, desiredDir, excludeRockId), excludeBaseId);
}
