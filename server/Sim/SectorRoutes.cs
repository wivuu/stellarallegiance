namespace SimServer.Sim;

// All-pairs shortest routes over a set of aleph gates: every gate of the map (World.Routes), or only those a
// team knows (Simulation.RoutesFor). Built once, then O(1) reads, so it is safe to consult from the 30 Hz sim step.
// Fully deterministic: node/gate lists are sorted by id, so the result never depends on Dictionary or gate list
// order, and there is no Random anywhere (routing runs inside the deterministic sim).
public sealed class SectorRoutes
{
    // (fromSector, toSector) -> the gate to leave fromSector by as the next hop of a shortest route.
    private readonly Dictionary<(uint from, uint to), World.Gate> _nextHop = new();

    // Hop distances backing _nextHop (same BFS). Absent = unreachable; (S, S) is not stored (0 hops).
    private readonly Dictionary<(uint from, uint to), int> _hops = new();

    // For every ordered sector pair (S, D) reachable through gates, record the one gate to leave S by on a
    // shortest-hop route to D. BFS gives the hop distances; among S's outgoing gates that step one hop closer to D
    // the LOWEST gate Id wins.
    public SectorRoutes(IEnumerable<World.Gate> gates)
    {
        // Adjacency: outgoing gates per sector, each list sorted by gate Id (the equal-hop tie-break).
        var gatesFrom = new Dictionary<uint, List<World.Gate>>();
        var nodes = new HashSet<uint>();
        foreach (var g in gates)
        {
            nodes.Add(g.SectorId);
            nodes.Add(g.DestSectorId);
            if (!gatesFrom.TryGetValue(g.SectorId, out var list))
                gatesFrom[g.SectorId] = list = new List<World.Gate>();
            list.Add(g);
        }
        foreach (var list in gatesFrom.Values)
            list.Sort((a, b) => a.Id.CompareTo(b.Id));

        // Hop distance from every source to every reachable sector (unweighted BFS on the gate graph).
        var sorted = new List<uint>(nodes);
        sorted.Sort();
        var dist = new Dictionary<uint, Dictionary<uint, int>>();
        foreach (var src in sorted)
        {
            var d = new Dictionary<uint, int> { [src] = 0 };
            var queue = new Queue<uint>();
            queue.Enqueue(src);
            while (queue.Count > 0)
            {
                uint cur = queue.Dequeue();
                if (!gatesFrom.TryGetValue(cur, out var outs))
                    continue;
                foreach (var g in outs)
                    if (!d.ContainsKey(g.DestSectorId))
                    {
                        d[g.DestSectorId] = d[cur] + 1;
                        queue.Enqueue(g.DestSectorId);
                    }
            }
            dist[src] = d;
        }

        // Keep the hop distances too (Hops) — consumers rank cross-sector candidates ("nearest rock/base
        // by route") without re-walking the gate graph.
        foreach (var src in sorted)
        foreach (var (dst, hops) in dist[src])
            if (dst != src)
                _hops[(src, dst)] = hops;

        // Next hop: for each (S, D), the lowest-Id outgoing gate of S whose destination sits one hop
        // closer to D than S is. `outs` is Id-sorted, so the first match is the lowest-Id gate.
        foreach (var src in sorted)
        {
            if (!gatesFrom.TryGetValue(src, out var outs))
                continue;
            var dSrc = dist[src];
            foreach (var dst in sorted)
            {
                if (dst == src || !dSrc.TryGetValue(dst, out int need))
                    continue; // self, or unreachable from src
                foreach (var g in outs)
                    if (
                        dist.TryGetValue(g.DestSectorId, out var dMid)
                        && dMid.TryGetValue(dst, out int viaHop)
                        && viaHop == need - 1
                    )
                    {
                        _nextHop[(src, dst)] = g;
                        break;
                    }
            }
        }
    }

    // The gate to take FROM `fromSector` as the next hop of a shortest route toward `toSector`, or null
    // when they are the same sector or `toSector` is unreachable through these gates.
    public World.Gate? NextGateTo(uint fromSector, uint toSector)
    {
        if (fromSector == toSector)
            return null;
        return _nextHop.TryGetValue((fromSector, toSector), out var g) ? g : null;
    }

    // Shortest gate count from one sector to another: 0 = same sector, -1 = unreachable.
    public int Hops(uint fromSector, uint toSector)
    {
        if (fromSector == toSector)
            return 0;
        return _hops.TryGetValue((fromSector, toSector), out int h) ? h : -1;
    }
}
