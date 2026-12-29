using System.Collections.Generic;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;

// Warp gates (alephs): the funnel meshes + the sector→destination link map, streamed once from the Welcome
// frame. An inserted funnel orients its mouth (+Y local axis) toward its sector center; Visible() feeds the
// HUD off-screen gate indicators. Owns its nodes under the coordinator's Alephs container; sector visibility
// is applied through SectorView.
public sealed class AlephRenderer : IAlephQuery
{
    private readonly Node3D _container;
    private readonly SectorView _sectors;

    public AlephRenderer(Node3D container, SectorView sectors)
    {
        _container = container;
        _sectors = sectors;
    }

    private readonly Dictionary<ulong, Node3D> _nodes = new();
    private readonly List<(uint Sector, uint Dest)> _links = new();

    // Scratch reused by Visible() so the per-frame marker pass allocates nothing.
    private readonly List<(Vector3 Pos, uint Dest, int BlastIn)> _scratch = new();

    // Gates with a resonator in them, or getting over one.
    private readonly Dictionary<ulong, GateBlast> _blasts = new();

    // The funnel nodes — read by the bolt-impact pass (a bolt is absorbed by a gate).
    public Dictionary<ulong, Node3D> Nodes => _nodes;

    public AlephView? NearestShown(Vector3 pos, float range)
    {
        AlephView? best = null;
        float bestSq = range * range;
        foreach (var node in _nodes.Values)
        {
            float sq = node.GlobalPosition.DistanceSquaredTo(pos);
            if (sq < bestSq && node is AlephView { Visible: true } gate)
            {
                bestSq = sq;
                best = gate;
            }
        }
        return best;
    }

    // Sector→destination link map for the Minimap.
    public List<(uint Sector, uint Dest)> Links => _links;

    public void NetAdd(Aleph row) => Insert(row);

    private void Insert(Aleph row)
    {
        if (_nodes.ContainsKey(row.AlephId))
            return;
        var pos = new Vector3(row.PosX, row.PosY, row.PosZ);
        bool hasSector = _sectors.TryGetSector(row.SectorId, out var sec);
        var av = new AlephView
        {
            Name = $"Aleph_{row.AlephId}",
            Position = pos,
            DestSectorId = row.DestSectorId,
            Style = hasSector ? sec.Env?.Aleph ?? AlephStyle.Blue : AlephStyle.Blue,
        };
        _container.AddChild(av);
        _nodes[row.AlephId] = av;
        _links.Add((row.SectorId, row.DestSectorId));

        // Orient the funnel so its mouth (+Y local axis) faces the sector center.
        var center = hasSector ? new Vector3(sec.CenterX, sec.CenterY, sec.CenterZ) : Vector3.Zero;
        var toCenter = (center - pos).Normalized();
        if (toCenter.LengthSquared() > 0.001f)
        {
            // Quaternion rotating default up (+Y) to the desired direction.
            av.Quaternion = new Quaternion(Vector3.Up, toCenter);
        }

        _sectors.SetNodeSector(av, row.SectorId);
    }

    // Warp gates (alephs) in the currently-visible (local) sector, as world position + the destination
    // sector each gate warps to and the whole seconds until a resonator goes off in it (-1 = none), for the HUD
    // off-screen indicators / labels. Only gates whose node is
    // Visible (the sector filter) are returned. Shared scratch list — read it immediately.
    public List<(Vector3 Pos, uint Dest, int BlastIn)> Visible()
    {
        _scratch.Clear();
        foreach (var (id, node) in _nodes)
            if (node.Visible)
                _scratch.Add((node.GlobalPosition, node is AlephView av ? av.DestSectorId : 0u, BlastIn(id)));
        return _scratch;

        int BlastIn(ulong id) => _blasts.TryGetValue(id, out var b) ? b.BlastIn : -1;
    }

    // A resonator is in the gate at `pos` and goes off in `secondsLeft`; at 0 it does.
    public void NetBlast(uint sector, Vector3 pos, float radius, byte secondsLeft)
    {
        ulong? gate = null;
        float nearest = 100f * 100f; // the position is rounded on the wire
        foreach (var (id, node) in _nodes)
            if (SectorView.InSector(node, sector) && node.Position.DistanceSquaredTo(pos) is var d && d < nearest)
                (gate, nearest) = (id, d);
        if (gate is not ulong at)
            return;

        if (!_blasts.TryGetValue(at, out var blast))
        {
            _blasts[at] = blast = new GateBlast { Name = "GateBlast" };
            blast.TreeExiting += () => _blasts.Remove(at);
            _nodes[at].AddChild(blast);
        }
        if (secondsLeft > 0)
        {
            blast.Count(secondsLeft);
            return;
        }
        blast.GoOff(radius);
        if (sector == _sectors.ViewSector)
            SfxManager.Instance?.PlayAt(SfxManager.SfxId.Explosion, pos, pitch: 0.6f, volumeDb: 6f);
    }

    public void Reset()
    {
        _nodes.Clear();
        _links.Clear();
        _blasts.Clear();
    }
}
