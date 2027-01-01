using System.Collections.Generic;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;

// Client-side missile visuals: one MissileView per live server missile (MsgMissiles), dead-reckoned by its
// own view between authoritative frames, plus the impact/fizzle FX on MsgMissileGone. Owns no gameplay
// state (the HUD's ammo/lock reads GameNetClient's own MissileRows cache). Nodes live under the shared
// _projectiles container so they inherit the sector-visibility gating and the Reset sweep. Implements
// IMissileQuery so the bolt-impact sweep can hit missiles.
public sealed class MissileRenderer : IMissileQuery
{
    private readonly Node3D _container;
    private readonly DefRegistry _defs;
    private readonly SectorView _sectors;
    private readonly IEffectSink _fx;

    private readonly Dictionary<ulong, MissileView> _missiles = new();
    private readonly MissileSmoke _smoke = new();

    // The last launch heard: a salvo's missiles all appear in one frame, side by side, and share one sound.
    private const float SalvoSpread = 20f;
    private ulong _launchFrame;
    private Vector3 _launchPos;

    // `parent` holds the smoke, which outlives the missiles.
    public MissileRenderer(Node3D parent, Node3D container, DefRegistry defs, SectorView sectors, IEffectSink fx)
    {
        _container = container;
        parent.AddChild(_smoke);
        _defs = defs;
        _sectors = sectors;
        _fx = fx;
    }

    // IMissileQuery — the missiles in flight, for BoltRenderer's impact sweep.
    public Dictionary<ulong, MissileView> Nodes => _missiles;

    public void NetUpsert(Missile row)
    {
        Vector3 pos = new(row.PosX, row.PosY, row.PosZ);
        Vector3 vel = new(row.VelX, row.VelY, row.VelZ);
        Vector3 nose = new(row.Nose.X, row.Nose.Y, row.Nose.Z);
        if (_missiles.TryGetValue(row.MissileId, out var view))
        {
            // Subsequent record: hand the fresh authoritative pos/vel/nose to the view (it eases) and
            // re-tag its sector, since a missile can cross a warp boundary mid-flight.
            view.OnAuthoritative(pos, vel, nose);
            _sectors.SetNodeSector(view, row.SectorId);
            return;
        }

        // First sight: build the visual from the launching WeaponDef (model + trail) and drop it
        // into the projectiles group so it inherits the sector-visibility gating and Reset sweep.
        var mv = new MissileView { Name = $"Missile_{row.MissileId}" };
        _container.AddChild(mv);
        mv.Initialize(pos, vel, nose, row.Team, _defs.GetWeapon(row.WeaponId), _smoke);
        _sectors.SetNodeSector(mv, row.SectorId);
        _missiles[row.MissileId] = mv;

        ulong frame = Engine.GetProcessFrames();
        if (frame == _launchFrame && pos.DistanceTo(_launchPos) <= SalvoSpread)
            return;
        _launchFrame = frame;
        _launchPos = pos;
        SfxManager.Instance?.PlayAt(SfxManager.SfxId.MissileLaunch, pos);
    }

    public void NetGone(ulong id, byte reason, uint sector, Vec3 pos)
    {
        if (!_missiles.Remove(id, out var view))
            return;
        // reason 1 = it went off (impact, or shot down): a small blast + boom at the detonation point.
        // reason 0 = expired/coasted out: just vanish.
        if (reason == 1)
        {
            Vector3 p = new(pos.X, pos.Y, pos.Z);
            // Blast scaled to the warhead.
            var boom = ExplosionEffect.CreateBlast(view.BlastSize);
            _fx.SpawnEffect(boom, p, sector);
            SfxManager.Instance?.PlayAt(SfxManager.SfxId.Explosion, p, pitch: 1.25f);
        }
        view.QueueFree();
    }

    // The view has gone to another sector.
    public void ClearSmoke() => _smoke.Clear();

    // Nodes are freed by the _projectiles QueueFree sweep in WorldRenderer.Reset; just drop the map.
    public void Clear()
    {
        _missiles.Clear();
        _smoke.Clear();
    }
}
