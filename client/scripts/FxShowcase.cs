using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Godot;

// Test bench for one-shot world effects: plays explosions under the game's REAL environment (the
// WorldEnvironment, light, sun and sky are taken out of Main.tscn, so tonemap and glow always match)
// without a server or a match. Interactive by default; with --fx-out it saves stills and quits.
//
//   godot --path client res://scenes/FxShowcase.tscn                          loop the blast
//   godot --path client --fixed-fps 60 res://scenes/FxShowcase.tscn -- --fx-out=/tmp/fx
//
// Options (after the bare --):
//   --fx=pod|scout|fighter|bomber|capital|base|missile|torpedo|mine   what blows up (default fighter)
//   --fx-dist=60         camera distance in units
//   --fx-times=0.05,0.25 seconds after ignition to capture
//   --fx-sector=0        sky seed
//   --fx-seed=1          engine RNG seed, so a run can be repeated
//   --fx-count=1         number of simultaneous blasts, for cost measurement
//   --fx-speed=0         how fast the ship was flying to the right, in units per second
//   --fx-model=ic_garrison which station model dies in --fx=base
//   --fx-paint=NAME        paint the station wears (assets/bases/paint)
//   --fx-place=0           how far back it stands; the torn-off parts depend on the place
//   --fx-yaw=0           camera angle around the blast in degrees (0 = sun behind the camera's left)
//   --fx-bench           run uncapped, print the mean frame time over the blast's first 1.5 s, quit
//                        (use a real clock: no --fixed-fps)
public partial class FxShowcase : Node3D
{
    private const double LoopSeconds = 4.0;
    private const int SettleFrames = 60; // sky, shadows and shader pipelines are ready before ignition

    private readonly Dictionary<string, string> _args = new();
    private double[] _times = [];
    private int _nextShot;
    private int _frame;
    private double _age = -1;
    private string? _outDir;
    private string _kind = "fighter";
    private Node3D _victim = null!;
    private Node3D? _station;
    private const float StationRadius = 90f;
    private bool _bench;
    private int _benchFrames;

    public override void _Ready()
    {
        foreach (string a in OS.GetCmdlineUserArgs())
        {
            string[] kv = a.Split('=', 2);
            _args[kv[0]] = kv.Length > 1 ? kv[1] : "";
        }
        _kind = _args.GetValueOrDefault("--fx", "fighter");
        _outDir = _args.GetValueOrDefault("--fx-out");
        _times = _args
            .GetValueOrDefault("--fx-times", "0.05,0.12,0.25,0.5,0.8,1.3,2,3")
            .Split(',')
            .Select(t => double.Parse(t, CultureInfo.InvariantCulture))
            .ToArray();
        GD.Seed((ulong)Number("--fx-seed", 1));

        BorrowStage();

        float dist = Number("--fx-dist", 60f);
        float yaw = Mathf.DegToRad(Number("--fx-yaw", 0f));
        var cam = new Camera3D { Far = 6000f, Fov = 70f };
        AddChild(cam);
        cam.LookAtFromPosition(new Vector3(Mathf.Sin(yaw), 0.18f, Mathf.Cos(yaw)).Normalized() * dist, Vector3.Zero);
        cam.Current = true;

        // The ship that dies, and a bystander close enough to catch the blast's light.
        _victim = AddShip("ic_fighter", 5.5f, Vector3.Zero, 35f);
        AddShip("ic_bomber", 9.6f, new Vector3(-19f, -7f, -6f), -50f);
        AddShip("ic_scout", 4f, new Vector3(13f, 6f, 5f), 120f);
        if (_kind == "base")
            AddStation();

        _bench = _args.ContainsKey("--fx-bench");
        if (_bench)
        {
            DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Disabled);
            Engine.MaxFps = 0;
        }
        if (_outDir != null)
            DirAccess.MakeDirRecursiveAbsolute(_outDir);
    }

    // Take the stage nodes out of Main.tscn without running the game that surrounds them.
    private void BorrowStage()
    {
        var main = GD.Load<PackedScene>("res://scenes/Main.tscn").Instantiate();
        foreach (string name in new[] { "WorldEnvironment", "DirectionalLight3D", "Starscape", "Sun" })
        {
            var node = main.GetNode(name);
            main.RemoveChild(node);
            node.Owner = null;
            AddChild(node);
        }
        main.Free();
        GetNode<Starscape>("Starscape").SetSector((uint)Number("--fx-sector", 0));
    }

    private Node3D AddShip(string model, float length, Vector3 pos, float yawDeg)
    {
        var holder = new Node3D { Position = pos, RotationDegrees = new Vector3(12f, yawDeg, 8f) };
        if (GlbLoader.Load($"res://assets/ships/{model}.glb") is { } hull)
        {
            GlbLoader.NormalizeLongestAxis(hull, length);
            holder.AddChild(hull);
        }
        AddChild(holder);
        return holder;
    }

    public override void _Process(double delta)
    {
        if (_frame++ < SettleFrames)
            return;
        if (_age < 0)
        {
            Ignite();
            _age = 0;
            return;
        }
        _age += delta;

        if (_bench)
        {
            _benchFrames++;
            if (_age < 1.5)
                return;
            GD.Print($"FX_BENCH: {_age * 1000.0 / _benchFrames:0.00} ms per frame over {_benchFrames} frames");
            GetTree().Quit();
            return;
        }
        if (_outDir == null)
        {
            if (_age > (_station != null ? 16.0 : LoopSeconds))
            {
                _victim.Visible = true;
                if (_station != null)
                    AddStation();
                _age = -1;
            }
            return;
        }
        if (_nextShot < _times.Length && _age >= _times[_nextShot])
            Capture(_times[_nextShot++]);
    }

    private async void Capture(double at)
    {
        await ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
        string path = $"{_outDir}/{_kind}_{at.ToString("0.00", CultureInfo.InvariantCulture)}.png";
        GetViewport().GetTexture().GetImage().SavePng(path);
        GD.Print($"FX_SHOT_SAVED:{path}");
        if (_nextShot >= _times.Length)
            GetTree().Quit();
    }

    // A garrison at its game size, dying in place of the ship.
    private void AddStation()
    {
        _victim.QueueFree();
        _victim = new Node3D { Position = new Vector3(0f, 0f, -Number("--fx-place", 0f)) };
        AddChild(_victim);
        if (GlbLoader.Load($"res://assets/bases/{_args.GetValueOrDefault("--fx-model", "ic_garrison")}.glb") is not { } hull)
            return;
        GlbLoader.NormalizeLongestAxis(hull, 2f * StationRadius);
        ModelPaint.Apply(hull, ModelPaint.Bases, _args.GetValueOrDefault("--fx-paint", ""));
        _victim.AddChild(hull);
        _station = hull;
    }

    private void Ignite()
    {
        if (_station is { } station)
        {
            var surface = new MeshRaycaster(station, _victim.GlobalTransform);
            var wreck = new BaseWreck(station, surface, _victim.GlobalPosition, StationRadius);
            _victim.AddChild(BaseDestruction.Create(StationRadius, surface, wreck, () => { }));
            return;
        }
        int count = (int)Number("--fx-count", 1);
        var velocity = new Vector3(Number("--fx-speed", 0f), 0f, 0f);
        for (int i = 0; i < count; i++)
        {
            var boom = _kind switch
            {
                "pod" => ExplosionEffect.CreateShipDeath(2.8f, velocity),
                "scout" => ExplosionEffect.CreateShipDeath(4f, velocity),
                "bomber" => ExplosionEffect.CreateShipDeath(9.6f, velocity),
                "capital" => ExplosionEffect.CreateShipDeath(75f, velocity),
                "missile" => ExplosionEffect.CreateBlast(25f),
                "torpedo" => ExplosionEffect.CreateBlast(30f),
                "mine" => ExplosionEffect.CreateBlast(10f),
                _ => ExplosionEffect.CreateShipDeath(5.5f, velocity),
            };
            // Several blasts fan out sideways so they overlap the way a real furball does.
            Vector3 pos = new((i - (count - 1) * 0.5f) * 6f, 0f, -i * 2f);
            AddChild(boom);
            boom.Position = pos;
        }
        _victim.Visible = _kind is "missile" or "torpedo" or "mine";
    }

    private float Number(string key, float fallback) =>
        _args.TryGetValue(key, out string? v) && float.TryParse(v, CultureInfo.InvariantCulture, out float f) ? f : fallback;
}
