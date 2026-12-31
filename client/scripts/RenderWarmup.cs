using System;
using System.Collections.Generic;
using System.Threading;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;
using StellarAllegiance.Ui;

// The graphics driver compiles a pipeline for each new mix of shader and mesh the first time it is drawn, and the
// frame waits for it. On a player's first session that froze the launch for over a second and the first explosion
// for a quarter of one. So everything a match can show is shown here first: AssetPreloader starts this once the
// models are loaded, behind the menus. Drivers keep what they compiled, so later sessions get through it quickly.
//
// The stage is a tiny view of its own that nobody sees, set up like the main view: pipelines depend on the
// anti-aliasing and on the kinds of light and environment in use. Each act puts a few things on it through the
// same code the game uses, which gets that code compiled too (MethodWarmup covers only our own methods).
//
// A new effect needs an act here, or its first use stalls again. Check with --frame-probe.
public partial class RenderWarmup : Node
{
    private const int FramesPerAct = 2;
    private const int FramesOnStage = 24; // long enough for smoke to come out and for a shield to break

    private const int MaxPoolWaitMs = 5000;

    // A frame over this waited for a pipeline.
    private const double SlowFrame = 0.1;

    private readonly record struct Prop(Node3D Node, int Leaves);

    private readonly record struct Piece(VisualInstance3D Node, uint Layers);

    private readonly IReadOnlyCollection<string> _models;
    private readonly Queue<(string Name, Action Play)> _acts = new();
    private long? _compiling; // the pool task that ends when the act's pipelines are ready
    private readonly ManualResetEventSlim _poolIsOurs = new();
    private readonly Queue<Node3D> _next = new(); // the act's props, to go on stage
    private Node3D? _entering; // on stage, but standing still until all its pieces are seen
    private readonly Queue<Piece> _pieces = new(); // of that prop, still unseen
    private int _piecesPerFrame = 1;
    private readonly Queue<Prop> _props = new(); // on stage
    private SubViewport _stage = null!;
    private int _frame;
    private ulong _startMs;

    // Everything has been drawn once.
    public static bool Done { get; private set; }

    // For Godot, which needs a constructor without parameters.
    public RenderWarmup()
        : this([]) { }

    // `models` = the GLB files to show, already loaded.
    public RenderWarmup(IReadOnlyCollection<string> models) => _models = models;

    public override void _Ready()
    {
        _startMs = Time.GetTicksMsec();
        _stage = new SubViewport
        {
            Size = new Vector2I(64, 64),
            OwnWorld3D = true,
            World3D = new World3D(),
            Msaa3D = GetTree().Root.Msaa3D,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Always,
            GuiDisableInput = true,
        };
        AddChild(_stage);
        _stage.AddChild(
            new Camera3D
            {
                Position = new Vector3(0f, 0f, 40f),
                Far = 500f,
                Environment = new Godot.Environment
                {
                    // As in Main.tscn.
                    AmbientLightSource = Godot.Environment.AmbientSource.Color,
                    AmbientLightColor = new Color(0.45f, 0.45f, 0.5f),
                    AmbientLightEnergy = 0.2f,
                    SsaoEnabled = UserPrefs.ContactShading,
                    GlowEnabled = true,
                },
            }
        );
        _stage.AddChild(new DirectionalLight3D { ShadowEnabled = true, RotationDegrees = new Vector3(-45f, 30f, 0f) });

        _acts.Enqueue(("blasts", Blasts));
        _acts.Enqueue(("shots", Shots));
        foreach (string model in _models)
            _acts.Enqueue(("model", () => Model(model)));
        _acts.Enqueue(("hangar", Hangar));
        foreach (string variant in AsteroidShapes.Variants)
            _acts.Enqueue(("rock", () => Rock(variant)));
        if (Find("/ships/") is { } ship)
        {
            _acts.Enqueue(("ship", () => NewShip(ship)));
            _acts.Enqueue(("shield", () => ShieldedShip(ship)));
            _acts.Enqueue(("damage", () => DamagedShip(ship)));
            _acts.Enqueue(("cloak", () => CloakedShip(ship)));
            _acts.Enqueue(("ripcord", () => Ripcord(ship)));
            _acts.Enqueue(("hologram", () => TargetHologram(ship)));
        }
        if (Find("/bases/") is { } station)
        {
            _acts.Enqueue(("wreck", () => Wreck(station)));
            _acts.Enqueue(("hologram", () => TargetHologram(station)));
        }
        _acts.Enqueue(("build sphere", Sphere));
        _acts.Enqueue(("gates", Gates));
        foreach (string model in _models)
            if (PartPicture.Shows(model))
                _acts.Enqueue(("picture", () => PartPicture.TakeAhead(model, GetTree())));
        foreach (char symbol in UiFonts.Symbols)
            _acts.Enqueue(("symbol", () => Symbol(symbol)));

        string? Find(string folder)
        {
            foreach (string model in _models)
                if (model.Contains(folder))
                    return model;
            return null;
        }
    }

    public override void _Process(double delta)
    {
        _frame++;
        while (_props.TryPeek(out var old) && old.Leaves <= _frame)
        {
            _props.Dequeue();
            if (IsInstanceValid(old.Node)) // some effects have freed themselves
                old.Node.QueueFree();
        }
        if (_compiling is long task)
        {
            if (!WorkerThreadPool.IsGroupTaskCompleted(task))
                return;
            WorkerThreadPool.WaitForGroupTaskCompletion(task); // lets go of it
            _compiling = null;
        }
        _piecesPerFrame = delta > SlowFrame ? 1 : Math.Min(_piecesPerFrame * 2, 64);
        if (Reveal())
            return;
        if (_frame % FramesPerAct == 0 && _acts.TryDequeue(out var act))
        {
            FrameProbe.Mark(act.Name);
            act.Play();
            if (_next.Count > 0)
                _compiling = WhenPoolIsFree();
        }
        if (_acts.Count > 0 || _next.Count > 0 || _props.Count > 0)
            return;
        System.GC.Collect(1); // or a good part of this would be cleaned up while the hangar opens
        Done = true;
        Log.Print($"[RenderWarmup] done in {Time.GetTicksMsec() - _startMs}ms");
        QueueFree();
    }

    // The game may quit before this is done.
    public override void _ExitTree()
    {
        _poolIsOurs.Set();
        if (_compiling is long task)
            WorkerThreadPool.WaitForGroupTaskCompletion(task);
    }

    // A task that ends when the engine's thread pool has compiled all it was given. The props of an act wait for
    // that unseen: their pipelines start compiling in the background as soon as they are there, and only drawing
    // them would make the menus wait. So does the next act: it may need the pool itself, and once froze the menus
    // for two seconds until its turn came.
    //
    // Pipelines compile as low-priority tasks, which only some of the pool's threads take. When as many of ours
    // are running at the same time, no other can be.
    private long WhenPoolIsFree()
    {
        int threads = (int)ProjectSettings.GetSetting("threading/worker_pool/max_threads", -1);
        float share = (float)ProjectSettings.GetSetting("threading/worker_pool/low_priority_thread_ratio", 0.3f);
        if (threads < 0)
            threads = OS.GetProcessorCount();
        int low = Math.Max(1, Math.Min((int)(threads * share), threads - 1));
        int missing = low;
        _poolIsOurs.Reset();
        return WorkerThreadPool.AddGroupTask(Callable.From<int>(MeetOthers), low, low);

        void MeetOthers(int _)
        {
            if (Interlocked.Decrement(ref missing) == 0)
                _poolIsOurs.Set();
            _poolIsOurs.Wait(MaxPoolWaitMs);
        }
    }

    // A pipeline that isn't ready when its piece is drawn, because it couldn't be known before, holds up the
    // frame. While that happens the pieces come one by one, so that each wait falls in a frame of its own.
    // False when there was nothing left to reveal.
    private bool Reveal()
    {
        for (int i = 0; i < _piecesPerFrame && _pieces.TryDequeue(out var piece); i++)
            piece.Node.Layers = piece.Layers;
        if (_pieces.Count > 0)
            return true;
        if (_entering != null)
        {
            _entering.ProcessMode = ProcessModeEnum.Inherit;
            _props.Enqueue(new Prop(_entering, _frame + FramesOnStage));
            _entering = null;
            // Not in the same frame as the next act, or what is drawn first now would queue behind its pipelines.
            if (_next.Count == 0)
                return true;
        }
        if (!_next.TryDequeue(out _entering))
            return false;
        Hide(_entering);
        foreach (var child in _entering.FindChildren("*", nameof(VisualInstance3D), owned: false))
            Hide(child);
        _entering.Visible = true;
        return true;

        void Hide(Node node)
        {
            if (node is not VisualInstance3D visual)
                return;
            _pieces.Enqueue(new Piece(visual, visual.Layers));
            visual.Layers = 0;
        }
    }

    private T Show<T>(T node)
        where T : Node3D
    {
        node.Visible = false;
        node.ProcessMode = ProcessModeEnum.Disabled;
        _stage.AddChild(node);
        _next.Enqueue(node);
        return node;
    }

    private void Blasts()
    {
        Show(ExplosionEffect.CreateShipDeath(5.5f, Vector3.Zero));
        Show(ExplosionEffect.CreateBlast(20f));
    }

    private void Shots()
    {
        var ship = Show(new Node3D());
        foreach (var shape in Enum.GetValues<BoltShape>())
        {
            var weapon = new WeaponDef
            {
                BeamFullRange = 10f,
                BeamRange = 20f,
                Look = Look(shape),
            };
            MuzzleFlash.Spawn(ship, Vector3.Zero, Vector3.Forward, weapon.Look);
            ship.AddChild(
                shape == BoltShape.Beam
                    ? BeamView.New(Vector3.Left * 10f, Vector3.Right, 20f, weapon)
                    : BoltModels.New(weapon.Look)
            );
        }
        HullHit.Spawn(ship, Vector3.Zero, Vector3.Up, 1f);
        ship.AddChild(new HitFlash());
        ship.AddChild(ChaffFx.FallbackPuff(0)); // a salvage pickup, too

        static BoltLookDef Look(BoltShape shape) =>
            new()
            {
                Shape = shape,
                Radius = 0.2f,
                Length = 3f,
                Color = 0x40a0ffff,
                CoreColor = 0xffffffff,
                Glow = 1f,
                Halo = 3f,
                Opacity = 1f,
                Spin = 1f,
                Count = 3,
                Thickness = 0.3f,
                AfterImage = 0.3f,
            };
    }

    // Solid, and half faded as it comes into view.
    private void Model(string path)
    {
        if (Load(path) is not { } model || Load(path) is not { } faded)
            return;
        Show(model);
        NodeFx.DimNode(Show(faded), 0.5f);
        if (
            path.Contains("/mines/")
            && model.FindChildren("*", nameof(MeshInstance3D), owned: false) is [MeshInstance3D mine, ..]
        )
        {
            // A field is many of them in one go.
            var field = new MultiMesh
            {
                Mesh = mine.Mesh,
                TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
                InstanceCount = 2,
            };
            var cast = GeometryInstance3D.ShadowCastingSetting.Off;
            Show(new MultiMeshInstance3D { Multimesh = field, CastShadow = cast });
        }
        if (path.Contains("/ships/") && Load(path) is { } painted)
        {
            // A paint made for another hull will do: only the kind of material counts.
            foreach (string file in ResourceLoader.ListDirectory(ModelPaint.Ships))
                if (file.EndsWith(".png"))
                {
                    ModelPaint.Apply(painted, ModelPaint.Ships, file.GetBaseName());
                    break;
                }
            Show(painted);
        }
    }

    private static Node3D? Load(string path)
    {
        var model = GlbLoader.Load(path);
        if (model != null)
            GlbLoader.NormalizeLongestAxis(model, 10f);
        return model;
    }

    private void Rock(string variant)
    {
        var (mesh, authored, skin) = AsteroidRenderer.AsteroidMesh(variant);
        if (mesh == null)
            return;
        var solid = NewRock();
        NodeFx.DimNode(NewRock(), 0.5f);
        Hologram.Apply(NewRock(), Colors.White);
        var cut = NewRock();
        RockWaves.Strike(cut, 1, Vector3.Zero, Vector3.Up, Vector3.Zero);
        cut.GetNodeOrNull(nameof(RockWaves))?._Process(0.0); // puts the waves on now, to compile unseen like the rest
        Show(new RockSpray()).Aim(new Asteroid { Variant = variant }, solid, Vector3.Zero, Vector3.Up);

        MeshInstance3D NewRock()
        {
            var rock = new MeshInstance3D { Mesh = mesh, Scale = Vector3.One * (10f / authored) };
            rock.SetSurfaceOverrideMaterial(0, skin);
            return Show(rock);
        }
    }

    private void ShieldedShip(string path)
    {
        if (NewShip(path) is not var (ship, hull, box))
            return;
        var shield = new ShieldSkin(hull, box);
        ship.AddChild(shield);
        shield.Hit(ship.GlobalPosition, Vector3.Forward, 0.5f);
        var broken = new ShieldSkin(hull, box) { Name = "Broken" };
        ship.AddChild(broken);
        broken.Break();
    }

    private void DamagedShip(string path)
    {
        if (NewShip(path) is not var (ship, _, _))
            return;
        if (HullDamage.Of(ship, 1, make: true) is { } damage)
        {
            damage.Observe(0.1f, before: true);
            damage.Hit(ship, ship.GlobalPosition, Vector3.Forward, 10f);
        }
    }

    private void CloakedShip(string path)
    {
        if (NewShip(path) is var (ship, _, _))
            CloakFx.Apply(ship.GetNode<Node3D>("ShipModel"), 0.5f, CloakFx.OtherMaxTransparency, Colors.White);
    }

    private void TargetHologram(string path)
    {
        if (Load(path) is { } hull)
            Hologram.Apply(Show(hull), Colors.White);
    }

    private void Ripcord(string path)
    {
        if (NewShip(path) is not var (ship, hull, box))
            return;
        var charge = new RipcordCharge(ship.GetNode<Node3D>("ShipModel"), hull, box) { FoldsItself = true };
        ship.AddChild(charge);
        charge.SetLeft(1);
        Show(RipcordExit.Create(ship, hull, box));
        Show(RipcordBurst.Create(5f, bay: true));
    }

    // A ship under way.
    private (Node3D Ship, Node3D Hull, Aabb Box)? NewShip(string path)
    {
        if (Load(path) is not { } hull)
            return null;
        var ship = Show(new Node3D());
        var visuals = new Node3D { Name = "ShipModel" };
        ship.AddChild(visuals);
        hull.SetMeta(ShipModelLoader.HullMeta, true);
        visuals.AddChild(hull);
        Aabb box = GlbLoader.MeshLocalAabb(visuals);
        visuals.SetMeta(ShipModelLoader.ModelBoxMeta, box);

        var engine = new HardpointDef { Kind = HardpointKind.MainEngine, OffZ = -5f };
        var glow = ShipModelLoader.CreateEngineGlow([engine], 10f, 0);
        visuals.AddChild(glow);
        glow.SetThrottle(1f, 1f);
        visuals.AddChild(new TeamTrail { TeamColor = Colors.White });
        visuals.AddChild(new BaseBeacon { Steady = true });
        var name = Nameplate.Create(0);
        name.Text = "Name";
        ship.AddChild(name);
        ship.CreateTween().TweenProperty(ship, "position", Vector3.Forward * 20f, 0.5); // a trail needs a moving ship
        return (ship, hull, box);
    }

    private void Wreck(string path)
    {
        if (Load(path) is not { } hull)
            return;
        Show(hull);
        new BaseWreck(hull, new MeshRaycaster(hull, Transform3D.Identity), Vector3.Zero, 5f).Advance(1.0);
    }

    private void Hangar()
    {
        if (HangarRing.Create() is { } ring)
            Show(ring);
    }

    // The shell a station is built in.
    private void Sphere()
    {
        var sphere = Show(new BuildSphere());
        sphere.SetEnvelop(10f);
        sphere.SetCover(1f);
    }

    private void Gates()
    {
        foreach (var style in Enum.GetValues<AlephStyle>())
        {
            var gate = Show(new AlephView { Style = style });
            var wave = gate.MakeWave(); // of a resonator going off in it
            gate.AddChild(wave);
            wave.Set(20f, 0.1f, 1f, 5f, 1f, 0f, 0f);
        }
        var wake = new AlephWake(); // of a ship on its way in
        wake.Add(Vector3.Zero, Vector3.Forward, Vector3.Up);
        Show(wake);
        var smoke = Show(new MissileSmoke());
        float due = 1f;
        smoke.Trail(Vector3.Zero, Vector3.Forward, 0.1f, 1f, Colors.White, 0f, ref due);
    }

    // In every text style, as each has its own font and size.
    private void Symbol(char symbol)
    {
        foreach (var style in Enum.GetValues<UiKit.TextStyle>())
            _stage.AddChild(UiKit.MakeLabel(symbol.ToString(), style));
    }
}
