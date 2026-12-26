using System;
using Godot;
using StellarAllegiance.Shared;
using StellarAllegiance.Ui;

// The FX showcase's ripcord: one ship counts down in one place and comes out in another 5000 units away, played
// with the game's own effects (RipcordFx, JumpWarp, WarpFlash) on a scripted clock.
public partial class RipcordStage : Node3D
{
    public const float CountSeconds = 7f;
    private const float CoverSeconds = 0.25f; // as long as the flash holds in the game
    private const float LaunchSpeed = 64f;

    private static readonly Vector3 There = new(0f, 0f, -5000f);

    public string Model = "ic_fighter";
    public float Length = 5.5f;
    public string View = "leave"; // leave | arrive | probe | chase | pilot
    public bool Cancel;

    private Camera3D _cam = null!;
    private Node3D _ship = null!;
    private Node3D _visual = null!;
    private Node3D _hull = null!;
    private Aabb _box;
    private RipcordCharge _charge = null!;
    private ProbeView? _probe;
    private JumpWarp? _warp;
    private WarpFlash? _flash;
    private Vector3 _exit; // where the ship comes out, and which way
    private Vector3 _dir;
    private float _speed;
    private double _age;
    private bool _jumped;
    private bool _settled;

    private bool Riding => View is "chase" or "pilot";

    public void Setup(Camera3D cam, Func<string, float, Vector3, float, Node3D> addShip, Action<Vector3, float> addRock)
    {
        _cam = cam;
        cam.Fov = 75f;
        _ship = new Node3D { Basis = new Basis(Vector3.Up, 0.9f) };
        AddChild(_ship);
        _visual = new Node3D { Name = "ShipModel" };
        _ship.AddChild(_visual);
        _hull = GlbLoader.Load($"res://assets/ships/{Model}.glb")!;
        GlbLoader.NormalizeLongestAxis(_hull, Length);
        _visual.AddChild(_hull);
        _box = GlbLoader.MeshLocalAabb(_visual);
        _charge = new RipcordCharge(_visual, _hull, _box) { FoldsItself = Riding };
        _ship.AddChild(_charge);

        // A bystander at the near end to catch the light, and something to look at beyond.
        addShip("ic_bomber", 9.6f, new Vector3(15f, -4f, -16f), -50f);
        Vector3 ahead = _ship.Basis.Z;
        for (int i = 0; i < 9; i++)
        {
            float a = i * 2.4f;
            var side = new Vector3(Mathf.Cos(a), Mathf.Sin(a) * 0.6f, Mathf.Sin(a));
            addRock(ahead * (90f + i * 28f) + side * (45f + i * 11f), 9f + i * 3f % 14f);
            addRock(There + new Vector3(1f, 0f, 0.1f) * (260f + i * 40f) + side * (80f + i * 14f), 14f + i * 5f % 20f);
        }

        _dir = Vector3.Right;
        if (View == "probe")
        {
            _exit = There;
            _probe = new ProbeView();
            AddChild(_probe);
            _probe.Initialize(
                There + new Vector3(-7f, -2f, -3f),
                0,
                new WeaponDef { ModelName = "ripcord-probe", ProbeModelSize = 7f }
            );
        }
        else
        {
            // On its side as a constructor leaves it: the dish, modelled facing up, turned to face _dir.
            const float half = 38.3f;
            var station = new Node3D { Position = There, Basis = new Basis(Vector3.Back, -Mathf.Pi / 2f) };
            var mesh = GlbLoader.Load("res://assets/bases/ic_teleport.glb")!;
            GlbLoader.NormalizeLongestAxis(mesh, 2f * half);
            mesh.RotateX(CollisionConfig.BaseModelPitchRadians);
            station.AddChild(mesh);
            AddChild(station);
            _exit = mesh.FindChild("HP_DockingExit_0*", owned: false) is Node3D lens ? lens.GlobalPosition : There;
            _exit += _dir * Length * 0.5f;
            _speed = LaunchSpeed;
        }

        if (Riding)
        {
            _warp = new JumpWarp();
            AddChild(_warp);
            _warp.Init(() => _jumped ? null : _charge);
            _flash = new WarpFlash();
            AddChild(_flash);
        }
        Frame();
    }

    // Seconds since the countdown began.
    public void Play(double delta)
    {
        _age += delta;
        float left = CountSeconds - (float)_age;
        if (!_jumped)
        {
            _ship.Rotate(Vector3.Up, 0.12f * (float)delta);
            bool counting = left > 0f && !(Cancel && _age > CountSeconds - 0.6);
            _charge.SetLeft(counting ? (byte)Mathf.CeilToInt(left / 0.2f) : (byte)0);
            if (left <= 0f && !Cancel)
                Jump();
        }
        else
        {
            _ship.Position += _dir * _speed * (float)delta;
            if (Riding && !_settled && -left >= CoverSeconds)
            {
                _settled = true;
                _warp!.Settle();
                _flash!.Release();
                Arrive();
            }
        }
        Frame();
    }

    private void Jump()
    {
        _jumped = true;
        if (Riding)
        {
            _warp!.Jump();
            _flash!.Play(atOnce: true);
            SfxManager.Instance?.PlayCockpit(SfxManager.SfxId.RipcordJump);
        }
        else
        {
            var exit = RipcordExit.Create(_ship, _hull, _box);
            AddChild(exit);
            exit.Position = _ship.Position;
            SfxManager.Instance?.PlayAt(SfxManager.SfxId.RipcordJump, View == "leave" ? _ship.Position : _exit);
        }
        _charge.SetLeft(0);
        _ship.Position = _exit;
        _ship.Basis = Basis.LookingAt(-_dir, Vector3.Up); // a ship's nose is +Z
        if (!Riding)
            Arrive();
    }

    private void Arrive()
    {
        if (_probe != null)
            _probe.RipcordCharge = 10; // as after a big ship
        var burst = RipcordBurst.Create(_box.Size.Z, bay: _speed > 20f);
        AddChild(burst);
        burst.Position = _ship.Position;
        _charge.Arrive();
    }

    private void Frame()
    {
        if (View == "pilot")
        {
            _visual.Visible = false;
            _cam.GlobalTransform =
                _ship.GlobalTransform
                * new Transform3D(new Basis(Vector3.Up, Mathf.Pi), new Vector3(0f, Length * 0.08f, Length * 0.1f));
        }
        else if (View == "chase")
            _cam.LookAtFromPosition(
                _ship.GlobalTransform * new Vector3(0f, Length * 0.55f, -Length * 2.4f),
                _ship.GlobalTransform * new Vector3(0f, 0f, Length * 4f)
            );
        else if (View == "leave")
            _cam.LookAtFromPosition(new Vector3(5f, 3f, 10f) * (Length / 5.5f), Vector3.Zero);
        else if (View == "probe")
            _cam.LookAtFromPosition(There + new Vector3(7f, 4f, 16f) * (Length / 5.5f), There);
        else
            _cam.LookAtFromPosition(There + new Vector3(82f, 18f, 40f), There + new Vector3(34f, 0f, 0f));
    }
}
