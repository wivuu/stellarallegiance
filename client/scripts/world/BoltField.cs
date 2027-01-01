using System;
using System.Collections.Generic;
using Godot;
using StellarAllegiance.Shared;

// One bolt in flight. Bolts are dumb, constant-velocity shots: position and velocity at the start determine the whole
// flight, so it is only ever carried forward along that line, never corrected.
//
// There is no authoritative Projectile row: the server resolves hits analytically at fire time, and every client
// SYNTHESIZES the bolt locally — the local ship from its own fire prediction (PredictionController.Step), remote ships
// from their row's LastFireTick advancing (BoltRenderer.SpawnBoltFor, which mirrors the server's muzzle and spread).
// A shot costs zero replication.
//
// It ends after its time to live: the weapon's flight life, clipped at the start to the first static obstruction
// (asteroid, base) along its line. BoltRenderer's hit-spark pass may end it earlier when it visually meets a ship.
public sealed class Bolt
{
    private readonly Vector3 _start;
    private readonly float _ttlSec; // already clipped to the first obstruction

    // Enemy shots are seen about one one-way latency after they were fired, so they would pop in at a muzzle that is
    // already stale. They are drawn this many seconds AHEAD instead. Zero for the local ship's own shots.
    private readonly float _leadSec;

    // Flight time so far, accumulated from the frames' delta — NOT wall clock. The ship and the camera run on the same
    // clock (PredictionController._tickTimer, CameraRig), and a bolt inherits the firing ship's velocity, so its strafe
    // only cancels in the camera's view when all of them advance together.
    private double _elapsed;
    private bool _started;

    public readonly Basis Basis;
    public readonly BoltLookDef Look;
    public readonly Vector3 Velocity;

    // The ship or probe that fired it: a shot never sparks on its own hull.
    public readonly ulong OwnerId;

    public Vector3 Position { get; private set; }

    // -1 = unknown. Only decides which missiles it can hit: friendly fire sparks on ships like any other.
    public int Team { get; init; } = -1;

    // The gun that fired it. A healing gun's impact spark takes the bolt's color and never ripples a shield.
    public WeaponDef? Weapon { get; init; }

    // Where the flight ends on a STATIC surface, if it does (BoltRenderer.ClipBoltTtl): it sparks there when its time
    // is up. A bolt that simply outran its flight leaves ImpactAtExpiry false and ends silently.
    public Vector3 ImpactPoint { get; init; }
    public bool ImpactAtExpiry { get; init; }
    public bool EndsOnRock { get; init; }

    public uint Sector { get; init; }
    public bool Visible { get; set; } = true;

    // `aim` is the direction the gun pointed, in the firing ship's frame. The tracer lies along it and not along the
    // velocity, which has the ship's strafe in it.
    public Bolt(
        Vector3 at,
        Vector3 velocity,
        Vector3 aim,
        float ttlSec,
        ulong ownerId,
        in BoltLookDef look,
        float leadSec = 0f
    )
    {
        _start = at;
        _ttlSec = ttlSec;
        _leadSec = leadSec;
        Velocity = velocity;
        OwnerId = ownerId;
        Look = look;
        Position = at + velocity * leadSec;
        Vector3 along = aim.LengthSquared() > 1e-6f ? aim.Normalized() : velocity.Normalized();
        // Rolled at random, so a volley doesn't turn in step.
        var roll = new Basis(Vector3.Back, GD.Randf() * Mathf.Tau);
        Basis = along.LengthSquared() > 1e-6f ? new Basis(new Quaternion(Vector3.Back, along)) * roll : roll;
    }

    // The lead counts against the time to live: it was fired that much earlier, so it also ends that much sooner.
    public bool Expired => _elapsed + _leadSec >= _ttlSec;

    // The first frame shows it where it starts.
    public void Advance(double delta)
    {
        if (_started)
            _elapsed += delta;
        _started = true;
        Position = _start + Velocity * ((float)_elapsed + _leadSec);
    }
}

// Every bolt in flight, moved and drawn: one MultiMesh per look, so a look costs one draw call however many are in the
// air. (A node per bolt took a fifth of the frame in a fight of a hundred ships.)
public partial class BoltField : Node3D
{
    private const int FloatsPerBolt = 12; // a 3x4 transform, row by row

    private readonly List<Bolt> _bolts = [];
    private readonly Dictionary<BoltLookDef, Batch> _batches = [];

    public IReadOnlyList<Bolt> Bolts => _bolts;

    public BoltField()
    {
        Name = "Bolts";
        ProcessPriority = 1000; // after everything that fires, so a shot shows in the frame it was fired
    }

    public void Add(Bolt bolt) => _bolts.Add(bolt);

    public void RemoveAt(int i) => _bolts.RemoveAt(i);

    public void Clear() => _bolts.Clear();

    public override void _Process(double delta)
    {
        foreach (var bolt in _bolts)
        {
            bolt.Advance(delta);
            if (!bolt.Visible)
                continue;
            if (!_batches.TryGetValue(bolt.Look, out var batch))
            {
                _batches[bolt.Look] = batch = new Batch(bolt.Look);
                AddChild(batch.Node);
            }
            batch.Put(bolt);
        }
        foreach (var batch in _batches.Values)
            batch.Upload();
    }

    private sealed class Batch
    {
        private readonly MultiMesh _mesh;
        private float[] _places = new float[64 * FloatsPerBolt];
        private int _count;

        public readonly MultiMeshInstance3D Node;

        public Batch(in BoltLookDef look)
        {
            var (mesh, material) = BoltModels.Of(look);
            _mesh = new MultiMesh
            {
                Mesh = mesh,
                TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                InstanceCount = 64,
                VisibleInstanceCount = 0,
                CustomAabb = new Aabb(Vector3.One * -1e5f, Vector3.One * 2e5f), // anywhere in the sector
            };
            Node = new MultiMeshInstance3D
            {
                Multimesh = _mesh,
                MaterialOverride = material,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
                // They have one place in the drawing order now. Last, or far smoke would cover our own shots.
                SortingOffset = 1e5f,
            };
        }

        public void Put(Bolt bolt)
        {
            int at = _count++ * FloatsPerBolt;
            if (at == _places.Length)
                Array.Resize(ref _places, _places.Length * 2);
            var to = _places.AsSpan(at, FloatsPerBolt);
            var (x, y, z, p) = (bolt.Basis.X, bolt.Basis.Y, bolt.Basis.Z, bolt.Position);
            (to[0], to[1], to[2], to[3]) = (x.X, y.X, z.X, p.X);
            (to[4], to[5], to[6], to[7]) = (x.Y, y.Y, z.Y, p.Y);
            (to[8], to[9], to[10], to[11]) = (x.Z, y.Z, z.Z, p.Z);
        }

        public void Upload()
        {
            if (_count == 0 && !Node.Visible)
                return;
            Node.Visible = _count > 0;
            int room = _places.Length / FloatsPerBolt;
            if (_mesh.InstanceCount != room)
                _mesh.InstanceCount = room;
            _mesh.VisibleInstanceCount = _count;
            RenderingServer.MultimeshSetBuffer(_mesh.GetRid(), _places);
            _count = 0;
        }
    }
}
