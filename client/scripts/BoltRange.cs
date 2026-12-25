using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Godot;
using StellarAllegiance.Shared;

// The shooting half of FxShowcase --fx=bolts: the shots authored in server/Content/core/projectiles.yaml, read
// straight from the source tree (the client has no other way to know them without a server).
public partial class BoltRange : Node3D
{
    public string Only = ""; // start of a projectile id; empty = all

    // Beams are capital guns: a Devastator fires them, at a Bomber further off.
    private static readonly Vector3 FarTargetAt = new(0f, 0f, 260f);
    private Node3D? _fighter,
        _capital,
        _target;
    private Vector3 _capitalMuzzle;
    private float _beamRange = 1000f,
        _beamFullRange = 1000f; // of the last beam gun in weapons.yaml

    // side and quarter: all of them standing still; first: fired from a cockpit; fire: a Fighter shoots each gun
    // in turn at a Bomber (a Devastator the beams), seen from behind it and then from the side.
    public string View = "side";
    public float Distance = 14f;

    private const float FireInterval = 0.2f;
    private const float Flight = 1f;
    private const float GunSeconds = 3f; // fire: how long each gun shoots, half of it per camera
    private static readonly Vector3 TargetAt = new(0f, 0f, 50f);

    private readonly List<(string Id, float Speed, BoltLookDef Look)> _shots = [];
    private float _age;
    private int _fired;
    private Camera3D _cam = null!;
    private readonly List<Vector3> _muzzles = [];
    private readonly Dictionary<string, float> _intervals = new(); // seconds between shots, by projectile
    private ShieldSkin? _shield;
    private float _nextShot;

    public void Setup(Camera3D cam)
    {
        string path = ProjectSettings.GlobalizePath("res://").PathJoin("../server/Content/core/projectiles.yaml");
        _shots.AddRange(Read(path).Where(s => s.Id.StartsWith(Only, StringComparison.Ordinal)));
        if (View != "fire")
            _shots.RemoveAll(s => s.Look.Shape == BoltShape.Beam); // nothing in flight to look at
        GD.Print($"FX_BOLTS:{string.Join(", ", _shots.Select(s => s.Id))}");
        cam.Fov = 75f;
        _cam = cam;
        if (View == "fire")
        {
            ReadIntervals(path.GetBaseDir().PathJoin("weapons.yaml"));
            cam.Fov = 50f; // closer than the game, to see the shots
            SetUpDuel();
            return;
        }
        if (View == "first")
        {
            cam.LookAtFromPosition(Vector3.Zero, Vector3.Back);
            return;
        }
        // Rows of three: a gun line per row, its tiers side by side, flying to the right.
        int rows = (_shots.Count + 2) / 3;
        for (int i = 0; i < _shots.Count; i++)
        {
            var at = new Vector3((i % 3 - 1) * 5.6f, ((rows - 1) * 0.5f - i / 3) * 3f, 0f);
            var bolt = new Node3D { Position = at, Basis = ModelGeom.BasisFacingZ(Vector3.Right) };
            bolt.AddChild(BoltModels.New(_shots[i].Look));
            AddChild(bolt);
        }
        var from = View == "quarter" ? new Vector3(-0.8f, 0.25f, 0.6f) : Vector3.Back;
        cam.LookAtFromPosition(from.Normalized() * Distance, Vector3.Zero);
    }

    private void SetUpDuel()
    {
        if (GlbLoader.Load("res://assets/ships/ic_fighter.glb") is { } fighter)
        {
            GlbLoader.NormalizeLongestAxis(fighter, 5.5f);
            AddChild(fighter);
            _fighter = fighter;
            // The mounts hulls.yaml puts guns on; HP_Weapon_2 is the missile rack under the belly.
            foreach (var (_, at) in new[] { 0, 1, 3 }.SelectMany(i => GlbLoader.FindHardpoints(fighter, $"HP_Weapon_{i}")))
                _muzzles.Add(fighter.Transform * at.Origin);
        }
        if (GlbLoader.Load("res://assets/ships/ic_devastator.glb") is { } capital)
        {
            GlbLoader.NormalizeLongestAxis(capital, 75f);
            AddChild(capital);
            _capital = capital;
            foreach (var (_, at) in GlbLoader.FindHardpoints(capital, "HP_Weapon_0"))
                _capitalMuzzle = capital.Transform * at.Origin;
        }
        if (GlbLoader.Load("res://assets/ships/ic_bomber.glb") is { } bomber)
        {
            GlbLoader.NormalizeLongestAxis(bomber, 9.6f);
            var target = new Node3D { Position = TargetAt, RotationDegrees = new Vector3(0f, 60f, 0f) };
            AddChild(target);
            _target = target;
            target.AddChild(bomber);
            _shield = new ShieldSkin(bomber, GlbLoader.MeshLocalAabb(target));
            target.AddChild(_shield);
        }
        if (_muzzles.Count == 0)
            _muzzles.Add(Vector3.Zero);
    }

    private void Duel(float delta)
    {
        foreach (Node child in GetChildren())
            if (child is ProjectileView { Expired: true } spent)
            {
                Land(spent);
                spent.QueueFree();
            }

        _age += delta;
        float turn = _age % GunSeconds;
        var (id, speed, look) = _shots[(int)(_age / GunSeconds) % _shots.Count];
        bool beam = look.Shape == BoltShape.Beam;
        if (_fighter is not null)
            _fighter.Visible = !beam;
        if (_capital is not null)
            _capital.Visible = beam;
        if (_target is not null)
        {
            _target.Position = beam ? FarTargetAt : TargetAt;
            _target.Visible = !beam || turn < GunSeconds * 0.5f;
        }
        if (beam)
        {
            if (turn < GunSeconds * 0.5f)
                _cam.LookAtFromPosition(new Vector3(0f, 34f, -120f), FarTargetAt);
            else
                _cam.LookAtFromPosition(new Vector3(-720f, 160f, 330f), new Vector3(0f, 0f, 500f)); // the whole range
        }
        else if (turn < GunSeconds * 0.5f)
            _cam.LookAtFromPosition(new Vector3(0f, 2.5f, -10f), TargetAt); // CameraRig.ChaseOffset
        else
            _cam.LookAtFromPosition(new Vector3(-15f, 5f, -5f), new Vector3(0f, 0f, 15f));
        if (turn > GunSeconds - 0.4f) // let the last shots land before the next gun
        {
            _nextShot = _age;
            return;
        }
        // A beam gun is slow: one shot per camera, so its whole after-image shows in both.
        float interval = beam ? GunSeconds * 0.5f : _intervals.GetValueOrDefault(id, FireInterval);
        for (; _nextShot <= _age; _nextShot += interval)
        {
            if (beam)
            {
                Vector3 from = _capitalMuzzle;
                Vector3 aim = (FarTargetAt - from).Normalized();
                float reach = FarTargetAt.DistanceTo(from) - 2.5f;
                var gun = new WeaponDef
                {
                    Look = look,
                    BeamRange = _beamRange,
                    BeamFullRange = _beamFullRange,
                };
                if (turn >= GunSeconds * 0.5f) // seen from the side it misses, to show where it dissipates
                    aim = Vector3.Back;
                AddChild(BeamView.New(from, aim, turn < GunSeconds * 0.5f ? reach : _beamRange, gun));
                MuzzleFlash.Spawn(this, from, aim, look);
                if (turn < GunSeconds * 0.5f)
                    _shield?.Hit(from + aim * reach, aim, 0.8f);
                continue;
            }
            foreach (Vector3 muzzle in _muzzles)
            {
                var bolt = new ProjectileView
                {
                    Weapon = new WeaponDef { Look = look, IsHealing = id.StartsWith("nanite", StringComparison.Ordinal) },
                };
                AddChild(bolt);
                bolt.AddChild(BoltModels.New(look));
                Vector3 dir = (TargetAt - muzzle).Normalized();
                bolt.Initialize(
                    muzzle + dir * look.Length * 0.5f,
                    dir * speed,
                    dir,
                    (TargetAt.DistanceTo(muzzle) - 2.5f) / speed,
                    0
                );
                MuzzleFlash.Spawn(this, muzzle, dir, look);
            }
        }

        // As BoltRenderer.CheckBoltImpacts does it: a heal sparks in its own color, the rest ripple the shield.
        void Land(ProjectileView bolt)
        {
            if (bolt.Weapon is { IsHealing: true } heal)
            {
                Color tint = BoltModels.ColorOf(heal.Look.Color);
                AddChild(
                    new HitFlash
                    {
                        CoreColor = tint,
                        EmissionColor = tint,
                        Position = bolt.Position,
                    }
                );
            }
            else
                _shield?.Hit(bolt.GlobalPosition, bolt.Velocity, 0.8f);
        }
    }

    // First person: each gun in turn fires for a second from both sides of the cockpit.
    public override void _Process(double delta)
    {
        if (_shots.Count == 0)
            return;
        if (View == "fire")
            Duel((float)delta);
        if (View != "first")
            return;
        _age += (float)delta;
        for (; _fired * FireInterval <= _age; _fired++)
        {
            var (_, speed, look) = _shots[(int)(_fired * FireInterval) % _shots.Count];
            foreach (int side in new[] { -1, 1 })
            {
                var bolt = new ProjectileView();
                AddChild(bolt);
                bolt.AddChild(BoltModels.New(look));
                var muzzle = new Vector3(side * 1.6f, -0.9f, 1.5f);
                bolt.Initialize(muzzle, Vector3.Back * speed, Vector3.Back, Flight, 0);
                MuzzleFlash.Spawn(this, muzzle, Vector3.Back, look);
            }
        }
        foreach (Node child in GetChildren())
            if (child is ProjectileView { Expired: true })
                child.QueueFree();
    }

    // How fast each projectile's gun fires (weapons.yaml).
    private void ReadIntervals(string path)
    {
        float interval = FireInterval;
        foreach (string line in File.ReadLines(path))
        {
            string[] pair = line.Split('#')[0].Split(':', 2);
            if (pair[0].Trim() == "fire-interval-ticks")
                interval = float.Parse(pair[1], CultureInfo.InvariantCulture) * FlightModel.Dt;
            else if (pair[0].Trim() == "beam-range")
                _beamRange = float.Parse(pair[1], CultureInfo.InvariantCulture);
            else if (pair[0].Trim() == "beam-full-range")
                _beamFullRange = float.Parse(pair[1], CultureInfo.InvariantCulture);
            else if (pair[0].Trim() == "projectile-id")
                _intervals[pair[1].Trim()] = interval;
        }
    }

    // Just enough YAML for this one file: `- id:`, `speed:` and the keys of `bolt:`. The defaults are those of
    // BoltLook (factions/.../Model/Projectile.cs).
    private static List<(string Id, float Speed, BoltLookDef Look)> Read(string path)
    {
        var shots = new List<(string Id, float Speed, BoltLookDef Look)>();
        foreach (string line in File.ReadLines(path))
        {
            string text = line.Split('#')[0].Trim();
            int colon = text.IndexOf(':');
            if (colon < 0)
                continue;
            string key = text[..colon],
                value = text[(colon + 1)..].Trim().Trim('"');
            if (key == "- id")
            {
                shots.Add(
                    (
                        value,
                        200f,
                        new BoltLookDef
                        {
                            Radius = 0.22f,
                            Length = 2.2f,
                            Color = 0xffd24dff,
                            CoreColor = 0xfff6d8ff,
                            Glow = 1f,
                            Halo = 2.5f,
                            Opacity = 1f,
                            Count = 3,
                            Thickness = 0.2f,
                            AfterImage = 0.5f,
                        }
                    )
                );
                continue;
            }
            if (shots.Count == 0)
                continue;
            var (id, speed, look) = shots[^1];
            switch (key)
            {
                case "speed":
                    speed = Num();
                    break;
                case "shape":
                    look.Shape = Enum.Parse<BoltShape>(value, ignoreCase: true);
                    break;
                case "radius":
                    look.Radius = Num();
                    break;
                case "length":
                    look.Length = Num();
                    break;
                case "color":
                    look.Color = Hex();
                    break;
                case "core-color":
                    look.CoreColor = Hex();
                    break;
                case "glow":
                    look.Glow = Num();
                    break;
                case "halo":
                    look.Halo = Num();
                    break;
                case "opacity":
                    look.Opacity = Num();
                    break;
                case "spin":
                    look.Spin = Num();
                    break;
                case "count":
                    look.Count = (byte)Num();
                    break;
                case "thickness":
                    look.Thickness = Num();
                    break;
                case "after-image":
                    look.AfterImage = Num();
                    break;
            }
            shots[^1] = (id, speed, look);

            float Num() => float.Parse(value, CultureInfo.InvariantCulture);
            uint Hex() => (Convert.ToUInt32(value, 16) << 8) | 0xffu;
        }
        return shots;
    }
}
