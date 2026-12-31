using System;
using System.Collections.Generic;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;

// Stations (bases): the streamed static nodes + their type/health/team bookkeeping and the HUD queries the
// off-screen indicators / minimap / Tab-cycle read. Built from the Welcome frame (BaseModelLoader) and
// updated from MsgBases. Owns its nodes under the coordinator's Bases container; sector visibility is
// applied through SectorView, occlusion geometry pushed to ClipCache, collision hulls to CollisionWorld.
// A destroyed station blows up (BaseDestruction) and stays as a charred wreck (BaseWreck): its hull is still solid.
public sealed class BaseRenderer
{
    // Every base is this single base type this phase (mirror of the module's DefaultBaseTypeId); the
    // BaseDef supplies radius/health/hardpoints. Public: the bolt clip/sun-occlusion reads it too.
    public const byte DefaultBaseTypeId = 0;

    // Fallback full hull used only until a base's own BaseDef has streamed in — the real max is resolved
    // PER TYPE by BaseMaxHealthOf (garrison 2000, outpost 667, supremacy/shipyard 1333, …).
    private const float BaseMaxHealthFallback = 2000f;

    // At or below this health fraction a base is destroyed.
    private const float DeadFrac = 0.001f;

    private readonly Node3D _container;
    private readonly DefRegistry _defs;
    private readonly TeamStateStore _teamState;
    private readonly StandardMaterial3D _team0Mat;
    private readonly StandardMaterial3D _team1Mat;
    private readonly CollisionWorld _collisionWorld;
    private readonly ClipCache _clip;
    private readonly SectorView _sectors;
    private readonly Action _rehomePreLaunch; // a new garrison may resolve the pre-launch home sector
    private readonly Func<byte?> _localTeam; // for LockableEnemyBases (friend/foe)

    public BaseRenderer(
        Node3D container,
        DefRegistry defs,
        TeamStateStore teamState,
        StandardMaterial3D team0Mat,
        StandardMaterial3D team1Mat,
        CollisionWorld collisionWorld,
        ClipCache clip,
        SectorView sectors,
        Action rehomePreLaunch,
        Func<byte?> localTeam
    )
    {
        _container = container;
        _defs = defs;
        _teamState = teamState;
        _team0Mat = team0Mat;
        _team1Mat = team1Mat;
        _collisionWorld = collisionWorld;
        _clip = clip;
        _sectors = sectors;
        _rehomePreLaunch = rehomePreLaunch;
        _localTeam = localTeam;
    }

    private readonly Dictionary<ulong, Node3D> _nodes = new();
    public IReadOnlyDictionary<ulong, Node3D> Nodes => _nodes;

    // Base id -> its authored hull and that hull's ray-caster, for the destruction. Absent for a base that
    // fell back to the procedural sphere.
    private readonly Dictionary<ulong, (Node3D Hull, MeshRaycaster Surface)> _hulls = new();

    // Parallel list of (base node, team, id, sector) for the HUD off-screen indicators — VisibleBases() —
    // also read by LockableEnemyBases() to offer a base as a Tab-cycle lock target.
    private readonly List<(Node3D Node, byte Team, ulong Id, uint Sector)> _list = new();

    // Base id -> type id (garrison 0, outpost 1, …), for type-aware base naming. Parallel to _list.
    private readonly Dictionary<ulong, byte> _type = new();

    // Base id -> 0..1 health fraction (TargetMarkers' screen-space damage bar). Updated from MsgBases.
    private readonly Dictionary<ulong, float> _healthFrac = new();

    // Base id -> 0..1 shield fraction, 0 for a station without one. Same frames.
    private readonly Dictionary<ulong, float> _shieldFrac = new();

    // Base id -> when it blew up here (msec), for bases destroyed since the world was built.
    private readonly Dictionary<ulong, ulong> _destroyedAt = new();

    // Bases whose textures are still loading. They stay hidden, and fade in once they look right.
    private readonly List<ulong> _unready = new();

    // Sector -> team, for the Minimap tint + the pre-launch home sector.
    private readonly List<(uint Sector, byte Team)> _teams = new();

    // Scratch buffers so the per-frame HUD passes allocate nothing (read immediately, don't retain).
    private readonly List<(Vector3 Pos, byte Team, bool Dead, ulong Id)> _visibleScratch = new();
    private readonly List<(Vector3 Pos, float Frac, float Shield)> _healthScratch = new();
    private readonly List<(ulong Id, Vector3 Pos)> _lockableScratch = new();
    private readonly List<(ulong Id, Vector3 Pos, byte Team)> _pickScratch = new();

    // A base's full hull: its OWN per-type BaseDef × its team's MaxArmorStation attribute, like the server's
    // World.BaseMaxHealthOf, so the damage bar reads a correct 0..1 fraction for every tier and team. Falls
    // back to the garrison-tier constant until the def has streamed (and if a type is somehow unknown).
    public float BaseMaxHealthOf(ulong baseId)
    {
        byte typeId = _type.TryGetValue(baseId, out byte t) ? t : DefaultBaseTypeId;
        float max = _defs.GetBaseDef(typeId)?.MaxHealth ?? 0f;
        if (max <= 0f)
            max = BaseMaxHealthFallback;
        return max * AttrOfOwner(baseId, TeamStateStore.AttrMaxArmorStation);
    }

    // Its full shield likewise (the server's World.BaseMaxShieldOf); 0 = it has none.
    private float BaseMaxShieldOf(ulong baseId) =>
        (_defs.GetBaseDef(_type.GetValueOrDefault(baseId, DefaultBaseTypeId))?.MaxShield ?? 0f)
        * AttrOfOwner(baseId, TeamStateStore.AttrMaxShieldStation);

    private float AttrOfOwner(ulong baseId, byte attr)
    {
        foreach (var (_, team, id, _) in _list)
            if (id == baseId)
                return _teamState.TeamAttr(team, attr);
        return 1f;
    }

    // Sector -> team map for the Minimap + the coordinator's HomeSector resolution.
    public List<(uint Sector, byte Team)> Teams => _teams;

    // The (node, team, id, sector) list — read by the coordinator's shadow-occluder gather.
    public List<(Node3D Node, byte Team, ulong Id, uint Sector)> List => _list;

    // The friendly base the local ship most recently docked at (nearest same-team base, in the dock sector,
    // to where the ship vanished). 0 until the first dock this session — the hangar defaults its launch
    // base to this. Purely a UI default; the sim still validates the id.
    public ulong LastDockedBaseId { get; private set; }

    // Record the base a just-docked local ship touched: the closest same-team base in `sector` to the
    // ship's final position. Leaves LastDockedBaseId unchanged if no candidate exists.
    public void RememberDockedBase(Vector3 dockPos, uint sector, byte team)
    {
        ulong best = 0;
        float bestSq = float.MaxValue;
        foreach (var (node, bteam, id, bsector) in _list)
        {
            if (bteam != team || bsector != sector)
                continue;
            float sq = (node.GlobalPosition - dockPos).LengthSquared();
            if (sq < bestSq)
            {
                bestSq = sq;
                best = id;
            }
        }
        if (best != 0)
            LastDockedBaseId = best;
    }

    // From `pos` to the hull of the nearest living base of `team` in `sector`. Infinite when there is none.
    public float DistanceToOwn(Vector3 pos, uint sector, byte team)
    {
        float nearest = float.PositiveInfinity;
        foreach (var (node, bteam, id, bsector) in _list)
            if (bteam == team && bsector == sector && _healthFrac.GetValueOrDefault(id, 1f) > DeadFrac)
                nearest = Mathf.Min(nearest, node.GlobalPosition.DistanceTo(pos) - RadiusOf(id));
        return nearest;
    }

    // Every known base as (id, sector, team, alive, typeId) for the CommandSidebar roster. Alive == the
    // base still has hull; a base whose health frame hasn't landed yet reads alive.
    public IReadOnlyList<(ulong Id, uint Sector, byte Team, bool Alive, byte TypeId)> Known()
    {
        var list = new List<(ulong, uint, byte, bool, byte)>(_list.Count);
        foreach (var (_, team, id, sector) in _list)
        {
            bool alive = !_healthFrac.TryGetValue(id, out float frac) || frac > 0f;
            byte typeId = _type.TryGetValue(id, out byte t) ? t : (byte)0;
            list.Add((id, sector, team, alive, typeId));
        }
        return list;
    }

    public void NetAdd(Base row) => Insert(row);

    private void Insert(Base row)
    {
        if (_nodes.ContainsKey(row.BaseId))
        {
            // Known base. A mid-match station upgrade (v39) swaps its BaseTypeId (same id) and re-streams
            // the static. Refresh the type record so name/labels that read _type (Known -> the
            // CommandSidebar) reflect the new tier. The Iron slice's upgrade tiers reuse the same mesh
            // (garrison/supremacy/shipyard), so the visual node needs no rebuild — the new tier's paint goes on
            // in place, without a flicker. A future divergent-mesh upgrade would warn (live re-mesh
            // unsupported).
            if (_type.TryGetValue(row.BaseId, out byte prev) && prev != row.BaseTypeId)
            {
                _type[row.BaseId] = row.BaseTypeId;
                string? oldModel = _defs.GetBaseDef(prev)?.ModelName;
                string? newModel = _defs.GetBaseDef(row.BaseTypeId)?.ModelName;
                if (!string.Equals(oldModel ?? "", newModel ?? "", StringComparison.Ordinal))
                    Log.Warn(
                        $"[WorldRenderer] Base {row.BaseId} upgraded to a DIFFERENT mesh ({oldModel} -> {newModel}); live re-mesh is not supported — mesh stays stale until reload."
                    );
                // A dead base keeps its look: the wreck owns the hull's materials by then.
                else if (
                    _healthFrac.GetValueOrDefault(row.BaseId, 1f) > DeadFrac
                    && _hulls.TryGetValue(row.BaseId, out var hull)
                )
                    ModelPaint.Apply(hull.Hull, ModelPaint.Bases, _defs.GetBaseDef(row.BaseTypeId)?.Paint ?? "");
            }
            ChangeOwner(row.BaseId, row.Team);
            return;
        }

        ulong perfT0 = Time.GetTicksUsec();

        // Procedural sphere + hardpoint markers + blinking nav beacons, all sized/placed from the
        // subscribed BaseDef. v37: the base type is streamed per-base (garrison 0, outpost 1).
        var node = BaseModelLoader.Build(
            _defs,
            row.BaseTypeId,
            row.Team,
            row.Team == 0 ? _team0Mat : _team1Mat,
            out Node3D? glbHull
        );
        node.Name = $"Base_{row.BaseId}";
        node.Position = new Vector3(row.PosX, row.PosY, row.PosZ);
        node.Quaternion = ShipMath.ToGodot(row.Rot).Normalized();
        _container.AddChild(node);
        _list.Add((node, row.Team, row.BaseId, row.SectorId));
        _type[row.BaseId] = row.BaseTypeId;
        // Before the node is registered: a base that streams in already dead is an old wreck, not a new blast.
        NetUpdateBaseHealth(row.BaseId, row.Health, BaseMaxShieldOf(row.BaseId));
        _nodes[row.BaseId] = node;
        // Bake a visible-mesh ray-caster from the authored GLB hull child (null when the base fell back to
        // the procedural sphere). node.Transform is already the base's world placement, so the raycaster
        // composes correct world transforms without waiting for the tree.
        MeshRaycaster? ray = glbHull != null ? new MeshRaycaster(glbHull, node.Transform) : null;
        if (ray != null)
            _hulls[row.BaseId] = (glbHull!, ray);
        _clip.AddBase(new Vector3(row.PosX, row.PosY, row.PosZ), row.SectorId, ray);
        _collisionWorld.AddBase(_defs, row);
        UpdateDoors(row.BaseId, row.Team);
        _teams.Add((row.SectorId, row.Team));
        if (StationTextures.Ready(ModelOf(row.BaseId)))
            Reveal(row.BaseId, node, row.SectorId);
        else
        {
            node.Visible = false; // and without a sector tag, so nothing else shows it
            _unready.Add(row.BaseId);
        }
        // A newly-streamed garrison may be what finally resolves the pre-launch home sector (the team was
        // already known but its base hadn't arrived yet). Cheap no-op unless it changes the home.
        _rehomePreLaunch();
        ulong perfMs = (Time.GetTicksUsec() - perfT0) / 1000;
        Log.Print(
            $"[WorldRenderer] Base {row.BaseId} (team {row.Team}) @ ({row.PosX}, {row.PosY}, {row.PosZ})"
                + (perfMs > 2 ? $" [perf] insert {perfMs}ms" : "")
        );
    }

    // Put the base into the world's view.
    private void Reveal(ulong baseId, Node3D node, uint sector)
    {
        if (_healthFrac[baseId] <= DeadFrac)
        {
            WreckOf(baseId, node)?.Finish();
            PutOutLights(node);
        }
        _sectors.SetNodeSectorFading(node, sector);
    }

    // Every frame: reveal the bases whose textures have arrived.
    public void Tick()
    {
        for (int i = _unready.Count - 1; i >= 0; i--)
            if (StationTextures.Ready(ModelOf(_unready[i])))
            {
                ulong id = _unready[i];
                _unready.RemoveAt(i);
                Reveal(id, _nodes[id], SectorOf(id)!.Value);
            }
    }

    private string ModelOf(ulong baseId) =>
        BaseModelLoader.ModelOf(_defs.GetBaseDef(_type.GetValueOrDefault(baseId, DefaultBaseTypeId)));

    // A captured station: the row keeps its id and place but names the new owner. Everything on the HUD and the maps
    // reads the team from here; the hull has no team colours of its own (only the placeholder sphere does).
    private void ChangeOwner(ulong baseId, byte team)
    {
        int i = _list.FindIndex(b => b.Id == baseId);
        var was = _list[i];
        if (was.Team == team)
            return;
        _list[i] = was with { Team = team };
        _teams[i] = (was.Sector, team); // appended in step with _list
        if (!_hulls.ContainsKey(baseId))
            foreach (var child in was.Node.GetChildren())
                if (child is MeshInstance3D sphere)
                    sphere.MaterialOverride = team == 0 ? _team0Mat : _team1Mat;
        UpdateDoors(baseId, team);
        _rehomePreLaunch(); // we may have lost, or won, the base our view waits at
        Log.Print($"[WorldRenderer] Base {baseId} captured: team {was.Team} -> {team}");
    }

    private void UpdateDoors(ulong baseId, byte team)
    {
        bool wrecked = _healthFrac.GetValueOrDefault(baseId, 1f) <= DeadFrac;
        _collisionWorld.SetBaseDoors(baseId, team, wrecked, !wrecked && ShieldDown(baseId));
    }

    // Can a hull with HullRoles.Capture take this station now? The server's StationCanBeCapturedBy, minus the ship.
    private bool ShieldDown(ulong baseId) =>
        _defs.GetBaseDef(_type.GetValueOrDefault(baseId, DefaultBaseTypeId)) is { Capturable: true }
        && _shieldFrac.GetValueOrDefault(baseId) < _defs.StationShieldDown;

    // Streamed base health (MsgBases). Records the 0..1 fraction TargetMarkers reads for the damage bar,
    // and sets off the destruction once, when a base we knew alive drops to zero. Under fog that is when
    // our team SEES it dead, so a station killed out of sight goes up when it is next scouted.
    public void NetUpdateBaseHealth(ulong baseId, float health, float shield)
    {
        // A wreck stays one until the world is rebuilt. Late fog memory, or the refill on the way back to
        // the lobby, must not revive it and set it off again.
        if (_destroyedAt.ContainsKey(baseId))
            return;
        float frac = Mathf.Clamp(health / BaseMaxHealthOf(baseId), 0f, 1f);
        bool wasAlive = _healthFrac.TryGetValue(baseId, out float prev) && prev > DeadFrac;
        _healthFrac[baseId] = frac;
        float maxShield = BaseMaxShieldOf(baseId);
        _shieldFrac[baseId] = maxShield > 0f ? Mathf.Clamp(shield / maxShield, 0f, 1f) : 0f;
        if (wasAlive && frac <= DeadFrac && _nodes.TryGetValue(baseId, out var node))
            Destroy(baseId, node);
        else if (Info(baseId) is { } b)
            UpdateDoors(baseId, b.Team);
    }

    private void Destroy(ulong baseId, Node3D node)
    {
        _healthFrac[baseId] = 0f;
        _shieldFrac[baseId] = 0f;
        if (Info(baseId) is { } b)
            UpdateDoors(baseId, b.Team);
        _destroyedAt[baseId] = Time.GetTicksMsec();
        if (_unready.Contains(baseId))
            return; // not on screen yet, so nobody misses the blast: Reveal shows the wreck
        MeshRaycaster? surface = _hulls.TryGetValue(baseId, out var hull) ? hull.Surface : null;
        node.AddChild(BaseDestruction.Create(RadiusOf(baseId), surface, WreckOf(baseId, node), () => PutOutLights(node)));
    }

    // Destroyed, whatever its last health frame said (that stream is lossy, and under fog it can stay stale for
    // good). No-op for one that already blew up.
    public void BlowUp(ulong baseId)
    {
        if (_healthFrac.GetValueOrDefault(baseId, 1f) > DeadFrac && _nodes.TryGetValue(baseId, out var node))
            Destroy(baseId, node);
    }

    public uint? SectorOf(ulong baseId)
    {
        foreach (var (_, _, id, sector) in _list)
            if (id == baseId)
                return sector;
        return null;
    }

    public float RadiusOf(ulong baseId) =>
        _defs.GetBaseDef(_type.GetValueOrDefault(baseId, DefaultBaseTypeId))?.Radius ?? BaseModelLoader.FallbackRadius;

    // The base's hull, ready to burn down. Null for a base without an authored one.
    private BaseWreck? WreckOf(ulong baseId, Node3D node) =>
        _hulls.TryGetValue(baseId, out var hull)
            ? new BaseWreck(hull.Hull, hull.Surface, node.Position, RadiusOf(baseId))
            : null;

    private static void PutOutLights(Node3D node)
    {
        foreach (var child in node.GetChildren())
            if (child is BaseBeacon)
                child.QueueFree();
    }

    // Bases in the currently-visible (local) sector (via Node.Visible), as (world pos, team, dead, id). Dead =
    // a fog stale-memory base the HUD draws as a dim hollow glyph. Shared scratch — read immediately.
    public List<(Vector3 Pos, byte Team, bool Dead, ulong Id)> Visible()
    {
        _visibleScratch.Clear();
        foreach (var (node, team, id, _) in _list)
            if (node.Visible)
                _visibleScratch.Add((node.GlobalPosition, team, IsDead(id), id));
        return _visibleScratch;
    }

    // A base's last-known health is at/below zero (destroyed). Fog-gated (F9): with fog off a base is never
    // "stale-dead" (the match ends when a base dies), so fog-off renders exactly as pre-fog.
    private bool IsDead(ulong id) => _defs.FogOfWar && _healthFrac.TryGetValue(id, out float frac) && frac <= 0.001f;

    // True if `team`'s base(s) in `sector` are ALL destroyed (stale memory) — the Minimap dims the sector
    // tint. False if the team holds any live base there, or has no base there at all.
    public bool SectorTeamStale(uint sector, byte team)
    {
        if (!_defs.FogOfWar)
            return false; // stale memory is a fog-only mechanic — fog off renders as pre-fog (F9)
        bool any = false;
        foreach (var (node, t, id, _) in _list)
        {
            if (t != team || !SectorView.InSector(node, sector))
                continue;
            any = true;
            if (!IsDead(id))
                return false; // a live base here → the presence is not stale
        }
        return any;
    }

    // Enemy bases (vs the local team) in the visible sector still alive, for the Tab-cycle lock target.
    // Shared scratch — read immediately. Empty until the local team is known.
    public List<(ulong Id, Vector3 Pos)> LockableEnemy()
    {
        _lockableScratch.Clear();
        if (_localTeam() is byte lt)
            foreach (var (node, team, id, _) in _list)
                if (node.Visible && team != lt && (!_healthFrac.TryGetValue(id, out float frac) || frac > 0f))
                    _lockableScratch.Add((id, node.GlobalPosition));
        return _lockableScratch;
    }

    // Every base (ANY team) in the visible sector, as (id, world pos, team), for the F3 autopilot pick
    // (friendly bases are valid destinations). Shared scratch — read immediately.
    public List<(ulong Id, Vector3 Pos, byte Team)> AllVisible()
    {
        _pickScratch.Clear();
        foreach (var (node, team, id, _) in _list)
            if (node.Visible)
                _pickScratch.Add((id, node.GlobalPosition, team));
        return _pickScratch;
    }

    // One base's live view for the TargetPane: its node, team, type id, 0..1 hull and shield fractions (full until
    // its first health frame lands) and whether it can be captured now. Null for an unknown id.
    public (Node3D Node, byte Team, byte TypeId, float HealthFrac, float ShieldFrac, bool ShieldDown)? Info(ulong baseId)
    {
        foreach (var (node, team, id, _) in _list)
            if (id == baseId)
                return (
                    node,
                    team,
                    _type.TryGetValue(id, out byte t) ? t : DefaultBaseTypeId,
                    _healthFrac.TryGetValue(id, out float frac) ? frac : 1f,
                    _shieldFrac.GetValueOrDefault(id, 1f),
                    ShieldDown(id)
                );
        return null;
    }

    // Damaged bases in the visible sector, as (world pos, 0..1 hull, 0..1 shield or -1 for none), for the
    // screen-space damage bar. Unhurt and out-of-sector bases are skipped; under fog, stale-dead ones too. Shared scratch.
    public List<(Vector3 Pos, float Frac, float Shield)> VisibleHealth()
    {
        _healthScratch.Clear();
        foreach (var (id, frac) in _healthFrac)
        {
            float shield = BaseMaxShieldOf(id) > 0f ? _shieldFrac.GetValueOrDefault(id, 1f) : -1f;
            bool hurt = frac < 0.999f || shield is >= 0f and < 0.999f;
            if ((!_defs.FogOfWar || frac > DeadFrac) && hurt && _nodes.TryGetValue(id, out var node) && node.Visible)
                _healthScratch.Add((node.GlobalPosition, frac, frac > DeadFrac ? shield : -1f));
        }
        return _healthScratch;
    }

    public void Reset()
    {
        StationTextures.Forget();
        _unready.Clear();
        _nodes.Clear();
        _hulls.Clear();
        _destroyedAt.Clear();
        _list.Clear();
        _type.Clear();
        _healthFrac.Clear();
        _shieldFrac.Clear();
        _teams.Clear();
    }
}
