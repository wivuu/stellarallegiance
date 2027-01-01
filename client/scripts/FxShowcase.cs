using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;

// Test bench for world effects: plays explosions and booster trails under the game's REAL environment (the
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
//   --fx=sky             no blast: preview a sector sky, with a map's `nebula:` keys as options:
//                        --fx-style=emission|reflection|dark-cloud --fx-nebula-seed=N --fx-intensity=0.08
//                        --fx-size=1 --fx-stars=1 --fx-color-a=r,g,b --fx-color-b=r,g,b --fx-cloud=azimuth,elevation
//                        --fx-detail=low|medium|high
//                        --fx-sun=azimuth,elevation --fx-sun-color=r,g,b --fx-view=main|left|right|back|up|down
//                        With --fx-out it saves one still when the sky is finished and prints the bake time.
//   --fx-planet=gas-giant|rocky|terran|ice|lava
//                        with --fx=sky or sun: a planet, with a map's `planets:` keys as options. A list such as
//                        rocky/basin:7,gas-giant:6:18 (type/style:seed:ring tilt) saves one still of each in a single run.
//                        --fx-planet-seed=N --fx-planet-at=azimuth,elevation --fx-planet-distance=9
//                        --fx-planet-radius=1 --fx-planet-a=r,g,b --fx-planet-b=r,g,b --fx-planet-air=0..1
//                        --fx-planet-rings=tilt --fx-planet-ring-color=r,g,b; --fx-view=planet looks at it
//                        --fx-height=0 (units above the sector's plane, for rings around the camera)
//                        --fx-eye=x,y,z (where the camera is in a sector of radius 1000: planets shift with it)
//                        --fx-moon=toward,aside,radius adds a moon, in the planet's radii: how far toward the sun it
//                        stands (its shadow falls on the planet), how far to the side, its size. Prints it as map keys.
//   --fx=sun             no blast: look at the sun, with the sky options above and a map's `sun:` keys as options:
//                        --fx-sun-energy=1.3 --fx-sun-size=900 --fx-rays=0 --fx-ambient=0.25 --fx-bloom=1
//                        --fx-specular=0.3 --fx-aim=x,y (degrees the view points away from the sun)
//                        --fx-planet-light=0 (how much its planets add to the ambient light; 1 = natural)
//                        --fx-eclipse=x,y (put a rock in front, that many degrees off the sun)
//   --fx=dust            no blast: a stock dusty sector with its rocks, --fx-map=verge|aerie
//                        --fx-view=sun|side|away|over|rim --fx-speed=0 (camera speed, forward)
//                        --fx-aa=0|2|4 (MSAA, 2 by default as in the game) --fx-scale=1 (3D render scale)
//                        --fx-density=1 --fx-brightness=1 (a map's `dust:` keys)
//                        --fx-dust=0 (the same sector without dust, to see what the dust costs)
//   --fx-gate=blue|brown with --fx=sky, sun or dust: put a warp gate in the picture, at
//                        --fx-gate-at=x,y,distance (degrees off the middle of the view, and units away; 0,0,150)
//                        --fx-gate-turn=20 (degrees its mouth is turned away from the camera)
//   --fx=gate            no blast: a resonator goes off in the gate of --fx-gate, with the sky options above and
//                        --fx-fuse=4 (seconds it throbs first) --fx-radius=800 (the blast's)
//   --fx=trail           no blast: a boosting ship (TrailFlight) flying past at game speed, with
//                        --fx-model=ic_fighter (or any ship, or missile) --fx-length=5.5 --fx-team=0|1
//                        --fx-view=side|chase|first|tail --fx-dist=45 --fx-turn=degrees per second
//                        --fx-speed=247 --fx-boost=seconds until the boost is let go --fx-cloak=0..1
//                        --fx-count=1 (ships in formation) --fx-gate=blue|brown (they fly into a warp gate,
//                        from --fx-from=400 units away)
//   --fx=shield          no blast: three ships take fire on their shields and one of them loses it, with
//                        --fx-model=ic_fighter --fx-length=5.5 for the middle one, --fx-break=1 (seconds until
//                        its shield breaks) and --fx-view=inside to watch from its cockpit
//   --fx=damage          no blast: three ships with battered hulls take fire on them, with
//                        --fx-model=ic_fighter --fx-length=5.5 for the middle one, --fx-hull=0.2 (the share of
//                        its hull left at first) --fx-repair=0 (seconds until it starts being repaired; 0 = never)
//                        --fx-shot=10 (damage of one shot) --fx-speed=0 (all fly forward) --fx-cloak=0..1
//                        --fx-count=3 (ships) and --fx-view=inside to watch from its cockpit
//   --fx=debris          no blast: a miner's laser cutting a rock, or a constructor grinding into it, with
//                        --fx-by=laser|drone --fx-rock=he3-shard (assets/asteroids/asteroid-*.glb) --fx-dist=14
//                        --fx-view=side|front
//   --fx=build           no blast: a build sphere swallowing its rock until the base is there, sped up to 2 s of
//                        sinking and 6 s of building, with --fx-rock=regolith-cobble --fx-dist=170
//                        --fx-base=ic_outpost (assets/bases/*.glb) --fx-view=side|above|below
//   --fx=bolts           no blast: the shots of every gun, read from server/Content/core/projectiles.yaml, with
//                        --fx-bolt=nanite (only ids that start so) --fx-dist=14
//                        --fx-view=side|quarter (standing still), first (fired from a cockpit) or
//                        fire (a Fighter shoots each gun at a shielded Bomber)
//   --fx=ripcord         no blast: a ship counts down 7 s and jumps, with --fx-model=ic_fighter --fx-length=5.5
//                        --fx-view=leave|arrive|probe (from outside, at either end), chase or pilot (with the ship)
//                        --fx-cancel=1 (it calls the jump off at the last moment)
//   --fx-bench           run uncapped, print the mean frame time over the blast's first 1.5 s (a trail: 4 s
//                        once it is full length), quit (use a real clock: no --fixed-fps)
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
    private TrailFlight? _trail;
    private readonly List<ShieldSkin> _shields = [];
    private int _shieldShots;
    private readonly List<(Node3D Ship, HullDamage Damage)> _battered = [];
    private int _hullShots;
    private DustStage? _dust;
    private BoltRange? _bolts;
    private RipcordStage? _ripcord;
    private Action? _dig;
    private Camera3D _cam = null!;
    private bool _bench;
    private double _benchGpu;
    private int _drawn;
    private int _benchFrames;
    private Starscape _sky = null!;
    private double _skySeconds;
    private double _skyWorstFrame;
    private int _skyFrames;
    private readonly Queue<SkyPlanet> _planets = new(); // still to be photographed
    private Vector3 _planetSun;
    private SectorEnv? _skyEnv;
    private int _skyShots;

    public override void _Ready()
    {
        foreach (string a in OS.GetCmdlineUserArgs())
        {
            string[] kv = a.Split('=', 2);
            _args[kv[0]] = kv.Length > 1 ? kv[1] : "";
        }
        RockSkins.WaitForAll = true;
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
        _cam = cam;
        SetUpBench();
        if (_kind == "trail")
        {
            StartTrail();
            return;
        }
        if (_kind == "dust")
        {
            DressDust();
            return;
        }
        if (_kind == "sky")
        {
            FrameSky(cam);
            AddGate();
        }
        if (_kind == "gate")
        {
            GetTree().Root.Msaa3D = Viewport.Msaa.Msaa2X; // the game's default
            FrameSky(cam);
            SetOffGate();
            return;
        }
        if (_kind == "sun")
        {
            FrameSun(cam);
            AddGate();
            return;
        }

        if (_kind == "bolts")
        {
            GetTree().Root.Msaa3D = Viewport.Msaa.Msaa2X; // the game's default
            _bolts = new BoltRange
            {
                Only = _args.GetValueOrDefault("--fx-bolt", ""),
                View = _args.GetValueOrDefault("--fx-view", "side"),
                Distance = Number("--fx-dist", 14f),
            };
            AddChild(_bolts);
            _bolts.Setup(_cam);
            return;
        }

        if (_kind == "ripcord")
        {
            GetTree().Root.Msaa3D = Viewport.Msaa.Msaa2X; // the game's default
            AddChild(new SfxManager());
            _ripcord = new RipcordStage
            {
                Model = _args.GetValueOrDefault("--fx-model", "ic_fighter"),
                Length = Number("--fx-length", 5.5f),
                View = _args.GetValueOrDefault("--fx-view", "leave"),
                Cancel = Number("--fx-cancel", 0f) > 0f,
            };
            AddChild(_ripcord);
            _ripcord.Setup(cam, AddShip, (at, radius) => AddRock("regolith-cobble", radius).Rock.Position = at);
            return;
        }

        if (_kind == "shield")
        {
            RaiseShields();
            return;
        }

        if (_kind == "damage")
        {
            BatterHulls();
            return;
        }

        if (_kind == "debris")
        {
            BreakRock();
            return;
        }

        if (_kind == "build")
        {
            RaiseBase();
            return;
        }

        // The ship that dies, and a bystander close enough to catch the blast's light.
        _victim = AddShip("ic_fighter", 5.5f, Vector3.Zero, 35f);
        if (_kind == "sky")
            _victim.Position = _sky.MainCloudDir.Normalized() * 22f + Vector3.Down * 6f;
        AddShip("ic_bomber", 9.6f, new Vector3(-19f, -7f, -6f), -50f);
        AddShip("ic_scout", 4f, new Vector3(13f, 6f, 5f), 120f);
        if (_kind == "base")
            AddStation();
    }

    private void RaiseShields()
    {
        float length = Number("--fx-length", 5.5f);
        _victim = AddShip(_args.GetValueOrDefault("--fx-model", "ic_fighter"), length, Vector3.Zero, 35f);
        foreach (
            var ship in new[]
            {
                _victim,
                AddShip("ic_bomber", 9.6f, new Vector3(-length - 8f, -2f, -6f), -50f),
                AddShip("ic_scout", 4f, new Vector3(length + 4f, 2f, -2f), 120f),
            }
        )
        {
            var skin = new ShieldSkin(ship.GetChild<Node3D>(0), GlbLoader.MeshLocalAabb(ship));
            ship.AddChild(skin);
            _shields.Add(skin);
        }
        if (_args.GetValueOrDefault("--fx-view") == "inside")
        {
            _cam.Reparent(_victim);
            _cam.Position = new Vector3(0f, length * 0.08f, length * 0.1f);
            _cam.RotationDegrees = new Vector3(0f, 180f, 0f); // a ship's nose is +Z
            _victim.GetChild<Node3D>(0).Visible = false;
        }
    }

    // Shots land from the camera's side, 0.13 s apart, until the middle ship's shield gives out.
    private void FireAtShields()
    {
        double breakAt = Number("--fx-break", 1f);
        for (; _shieldShots * 0.13 <= _age && _shieldShots * 0.13 < breakAt; _shieldShots++)
        {
            var side = new Vector3((float)GD.RandRange(-1.0, 1.0), (float)GD.RandRange(-0.8, 0.8), 1f);
            float charge = 1f - (float)(_age / breakAt);
            for (int i = 0; i < _shields.Count; i++)
                if (i == 0 || _shieldShots % 5 == i)
                    _shields[i].Hit(_shields[i].GlobalPosition + side * 0.5f, -side, charge);
        }
        if (_age >= breakAt && _shieldShots < int.MaxValue)
        {
            _shieldShots = int.MaxValue;
            _shields[0].Break();
        }
    }

    // The end of a base's construction, as ConstructionRenderer plays it.
    private void RaiseBase()
    {
        string model = _args.GetValueOrDefault("--fx-base", "ic_outpost");
        // Half the base's length, as in stations.yaml.
        float half = model switch
        {
            "ic_garrison" => 90f,
            "ic_supremacy" => 62.15f,
            "ic_shipyard" => 111.35f,
            "ic_teleport" => 38.3f,
            "ic_expansion" => 62.6f,
            "ic_tactical" => 62.6f,
            _ => 64f,
        };
        StationTextures.Want(model);
        string path = $"res://assets/bases/{model}.glb";
        float reach = CollisionModels.Load(path, CollisionConfig.BaseModelRotation) is { } solid
            ? solid.BoundingRadius * half * 2f / solid.LongestAxis
            : half;
        var (row, rock) = AddRock("regolith-cobble", 45f);
        float height = _args.GetValueOrDefault("--fx-view", "side") switch
        {
            "above" => 0.9f,
            "below" => -0.6f,
            _ => 0.25f,
        };
        _cam.LookAtFromPosition(new Vector3(0.45f, height, 0.85f).Normalized() * Number("--fx-dist", 170f), Vector3.Zero);
        AddShip("ic_fighter", 5.5f, _cam.GlobalTransform * new Vector3(-7f, -3f, -18f), 35f);
        var sphere = new BuildSphere();
        AddChild(sphere);
        bool done = false;
        _dig = () =>
        {
            if (done)
                return;
            float sunk = Mathf.Clamp((float)_age / 2f, 0f, 1f);
            float built = Mathf.Clamp((float)(_age - 2.0) / 6f, 0f, 1f);
            sphere.SetEnvelop(ConstructionRenderer.SphereRadius(built > 0f, built > 0f ? built : sunk, row.Radius, reach));
            ConstructionRenderer.Cover(sphere, built > 0f, built > 0f ? built : sunk);
            NodeFx.DimNode(rock, Mathf.Clamp((built - 0.35f) / 0.60f, 0f, 1f));
            if (built < 1f)
                return;
            done = true;
            rock.Visible = false;
            sphere.BeginFade();
            if (GlbLoader.Load(path) is { } hull)
            {
                GlbLoader.NormalizeLongestAxis(hull, 2f * half);
                hull.RotateX(CollisionConfig.BaseModelPitchRadians);
                AddChild(hull);
            }
        };
    }

    // A rock as the game draws it.
    private (Asteroid Row, MeshInstance3D Rock) AddRock(string fallback, float radius)
    {
        GetTree().Root.Msaa3D = Viewport.Msaa.Msaa2X; // the game's default
        string variant = "asteroid-" + _args.GetValueOrDefault("--fx-rock", fallback);
        var row = new Asteroid
        {
            Variant = variant,
            Radius = radius,
            CurrentRadius = radius,
            RockClass = (byte)(
                variant.Split('-')[1] switch
                {
                    "carbon" => RockClass.Carbonaceous,
                    "silicon" => RockClass.Silicon,
                    "uranium" => RockClass.Uranium,
                    "he3" => RockClass.Helium3,
                    _ => RockClass.Regolith,
                }
            ),
        };
        var (mesh, authored, skin) = AsteroidRenderer.AsteroidMesh(variant);
        var rock = new MeshInstance3D { Mesh = mesh, Scale = Vector3.One * (radius / authored) };
        rock.SetSurfaceOverrideMaterial(0, skin); // no MaterialOverride: RockWaves takes that
        AddChild(rock);
        return (row, rock);
    }

    // A rock and the ship that works on it from its right.
    private void BreakRock()
    {
        const float radius = 30f;
        var (row, rock) = AddRock("he3-shard", radius);
        Vector3 outward = new Vector3(0.75f, 0.15f, 0.65f).Normalized();
        MeshRaycaster.IntersectMeshInstance(rock, outward * radius * 2f, Vector3.Zero, out Vector3 surface, out _);
        bool laser = _args.GetValueOrDefault("--fx-by", "laser") == "laser";
        var ship = AddShip(
            laser ? "ic_miner" : "ic_constructor",
            laser ? 6.5f : 7f,
            surface + outward * (laser ? 14f : 2f),
            0f
        );
        ship.LookAt(surface + outward * 100f, Vector3.Up); // LookAt aims -Z, a ship's nose is +Z
        var side = outward.Cross(Vector3.Up).Normalized() * -1f;
        _cam.LookAtFromPosition(
            surface
                + (
                    outward * (_args.GetValueOrDefault("--fx-view") == "front" ? 2.5f : 0.9f) + side + Vector3.Up * 0.35f
                ).Normalized() * Number("--fx-dist", 14f),
            surface + outward * 2f
        );
        if (laser)
        {
            var beam = new MiningBeam();
            AddChild(beam);
            _dig = () => beam.UpdateBeam(ship.GlobalPosition - outward * 3f, row, Vector3.Zero, rock, _cam.GlobalPosition);
        }
        else
        {
            var spray = new RockSpray(RockSpray.Grinding);
            AddChild(spray);
            _dig = () => spray.Aim(row, rock, surface, outward);
        }
    }

    private void BatterHulls()
    {
        GetTree().Root.Msaa3D = Viewport.Msaa.Msaa2X; // the game's default
        float length = Number("--fx-length", 5.5f);
        _victim = AddShip(_args.GetValueOrDefault("--fx-model", "ic_fighter"), length, Vector3.Zero, 35f);
        var ships = new List<Node3D>
        {
            _victim,
            AddShip("ic_bomber", 9.6f, new Vector3(-length - 8f, -2f, -6f), 35f),
            AddShip("ic_scout", 4f, new Vector3(length + 4f, 2f, -2f), 35f),
        };
        for (int i = ships.Count; i < (int)Number("--fx-count", 3); i++)
            ships.Add(AddShip("ic_fighter", 5.5f, new Vector3(i % 8 * 9 - 32, i / 8 * 6 - 12, -14f), 35f));
        bool inside = _args.GetValueOrDefault("--fx-view") == "inside";
        for (int i = 0; i < ships.Count; i++)
        {
            var damage = new HullDamage(ships[i].GetChild<Node3D>(0), GlbLoader.MeshLocalAabb(ships[i]), (ulong)i + 1);
            ships[i].AddChild(damage);
            damage.Observe(
                i == 1 ? 0.65f
                    : i == 2 ? 0.45f
                    : Number("--fx-hull", 0.2f),
                before: true
            );
            NodeFx.DimNode(ships[i], Number("--fx-cloak", 0f) * CloakFx.OtherMaxTransparency);
            _battered.Add((ships[i], damage));
        }
        _cam.Reparent(_victim);
        if (inside)
        {
            _cam.Position = new Vector3(0f, length * 0.08f, length * 0.1f);
            _cam.RotationDegrees = new Vector3(0f, 180f, 0f); // a ship's nose is +Z
            _victim.GetChild<Node3D>(0).Visible = false;
            _battered[0].Damage.Visible = false; // as under a hidden ShipModel
        }
    }

    // Shots land from the camera's side, five a second on the middle ship.
    private void FireAtHulls(double delta)
    {
        foreach (var (ship, _) in _battered)
            ship.Position += _victim.Basis.Z * (Number("--fx-speed", 0f) * (float)delta);
        for (; _hullShots * 0.2 <= _age; _hullShots++)
        {
            Vector3 toCamera =
                _args.GetValueOrDefault("--fx-view") == "inside"
                    ? _victim.Basis.Z // from ahead
                    : (_cam.GlobalPosition - _victim.GlobalPosition).Normalized();
            var side = toCamera + new Vector3((float)GD.RandRange(-0.6, 0.6), (float)GD.RandRange(-0.6, 0.6), 0f);
            var (ship, damage) = _battered[_hullShots % 5 is 1 or 2 ? _hullShots % 5 : 0];
            damage.Hit(ship, ship.GlobalPosition + side * 0.5f, -side, Number("--fx-shot", 10f));
        }
        float repairAt = Number("--fx-repair", 0f);
        if (repairAt > 0f && _age > repairAt)
            _battered[0].Damage.Observe(Mathf.Min(Number("--fx-hull", 0.2f) + (float)(_age - repairAt) * 0.4f, 1f));
    }

    private void SetUpBench()
    {
        _bench = _args.ContainsKey("--fx-bench");
        if (_bench)
        {
            DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Disabled);
            Engine.MaxFps = 0;
            RenderingServer.ViewportSetMeasureRenderTime(GetViewport().GetViewportRid(), true);
        }
        if (_outDir != null)
            DirAccess.MakeDirRecursiveAbsolute(_outDir);
    }

    private void StartTrail()
    {
        _cam.Fov = 75f; // the game camera's
        _trail = new TrailFlight
        {
            Model = _args.GetValueOrDefault("--fx-model", "ic_fighter"),
            Length = Number("--fx-length", 5.5f),
            Count = (int)Number("--fx-count", 1),
            Team = (int)Number("--fx-team", 0),
            Speed = Number("--fx-speed", 247f),
            Turn = Number("--fx-turn", 0f),
            View = _args.GetValueOrDefault("--fx-view", "side"),
            Distance = Number("--fx-dist", 45f),
            BoostSeconds = Number("--fx-boost", float.MaxValue),
            Cloak = Number("--fx-cloak", 0f),
            GateFrom = Number("--fx-from", 400f),
        };
        if (_args.TryGetValue("--fx-gate", out string? style))
        {
            GetTree().Root.Msaa3D = Viewport.Msaa.Msaa2X; // the game's default
            _trail.Gate = new AlephView
            {
                Style = style == "brown" ? AlephStyle.Brown : AlephStyle.Blue,
                Quaternion = new Quaternion(Vector3.Up, Vector3.Forward), // facing the ships
            };
            AddChild(_trail.Gate);
        }
        AddChild(_trail);
    }

    private void DressDust()
    {
        _cam.LookAtFromPosition(Vector3.Zero, Vector3.Forward);
        var root = GetTree().Root;
        root.Msaa3D = Number("--fx-aa", 2f) switch
        {
            0f => Viewport.Msaa.Disabled,
            4f => Viewport.Msaa.Msaa4X,
            _ => Viewport.Msaa.Msaa2X,
        };
        root.Scaling3DScale = Number("--fx-scale", 1f);
        root.Scaling3DMode = root.Scaling3DScale < 1f ? Viewport.Scaling3DModeEnum.Fsr : Viewport.Scaling3DModeEnum.Bilinear;
        _dust = new DustStage();
        AddChild(_dust);
        _dust.Choose(_args.GetValueOrDefault("--fx-map", "verge"));
        var env = _dust.Env();
        env.HasDust = Number("--fx-dust", 1f) > 0f;
        env.DustDensity = Number("--fx-density", 1f);
        env.DustBrightness = Number("--fx-brightness", 1f);
        _sky.SetSector(1, env);
        GetNode<SectorEnvironment>("SectorEnvironment").Apply(1, env, _dust.AddRocks());
        FrameDust();
        AddGate();
        foreach (
            var (model, length, at) in new[]
            {
                ("ic_fighter", 5.5f, new Vector3(-5f, -3f, -15f)),
                ("ic_bomber", 9.6f, new Vector3(24f, -4f, -60f)),
                ("ic_scout", 4f, new Vector3(-40f, 12f, -140f)),
            }
        )
            AddShip(model, length, _cam.GlobalTransform * at, 35f);
    }

    private void FrameDust() =>
        _dust!.Frame(_cam, _args.GetValueOrDefault("--fx-view", "sun"), Number("--fx-speed", 0f) * (float)Math.Max(_age, 0));

    private void WatchDust(double delta)
    {
        int drawn = Engine.GetFramesDrawn();
        if (drawn == _drawn || _frame++ < SettleFrames || (!_sky.Settled && _age < 0))
            return;
        _drawn = drawn;
        _age = Math.Max(_age, 0) + delta;
        FrameDust();
        if (_bench)
        {
            if (_benchFrames++ > 5)
                _skyWorstFrame = Math.Max(_skyWorstFrame, delta);
            _benchGpu += RenderingServer.ViewportGetMeasuredRenderTimeGpu(GetViewport().GetViewportRid());
            if (_age < 4.0)
                return;
            GD.Print(
                $"FX_BENCH: {_age * 1000.0 / _benchFrames:0.00} ms per frame, slowest {_skyWorstFrame * 1000.0:0.0} ms, "
                    + $"{_benchGpu / _benchFrames:0.00} ms GPU, over {_benchFrames} frames"
            );
            GetTree().Quit();
        }
        else if (_outDir != null && _nextShot < _times.Length && _age >= _times[_nextShot])
            Capture(_times[_nextShot++]);
    }

    private void WatchTrail(double delta)
    {
        const double full = 2.0; // the trail has reached its length and the shaders are built
        // Smoke only moves in frames that are drawn, and a covered window draws none: wait for it.
        int drawn = Engine.GetFramesDrawn();
        if (drawn == _drawn || _frame++ < SettleFrames)
            return;
        _drawn = drawn;
        _age = Math.Max(_age, 0) + delta;
        _trail!.Fly((float)delta, _cam);
        if (_bench)
        {
            if (_age < full)
                return;
            _benchFrames++;
            _benchGpu += RenderingServer.ViewportGetMeasuredRenderTimeGpu(GetViewport().GetViewportRid());
            if (_age < full + 4.0)
                return;
            GD.Print(
                $"FX_BENCH: {(_age - full) * 1000.0 / _benchFrames:0.00} ms per frame, "
                    + $"{_benchGpu / _benchFrames:0.00} ms GPU, over {_benchFrames} frames"
            );
            GetTree().Quit();
        }
        else if (_outDir != null && _nextShot < _times.Length && _age >= _times[_nextShot])
            Capture(_times[_nextShot++]);
    }

    // Take the stage nodes out of Main.tscn without running the game that surrounds them.
    private void BorrowStage()
    {
        var main = GD.Load<PackedScene>("res://scenes/Main.tscn").Instantiate();
        foreach (string name in new[] { "WorldEnvironment", "DirectionalLight3D", "Starscape", "Sun", "SectorEnvironment" })
        {
            var node = main.GetNode(name);
            main.RemoveChild(node);
            node.Owner = null;
            AddChild(node);
        }
        main.Free();
        _sky = GetNode<Starscape>("Starscape");
        var env = _kind is "sky" or "sun" or "gate" ? _skyEnv = SkyEnv() : null;
        _sky.SetSector((uint)Number("--fx-sector", 0), env);
        if (_kind == "sun")
            GetNode<SectorEnvironment>("SectorEnvironment").Apply(0, env);
    }

    // The sector environment the --fx=sky options describe, exactly as the map loader would stream it.
    private SectorEnv SkyEnv()
    {
        var env = new SectorEnv
        {
            HasNebula = true,
            NebulaStyle = _args.GetValueOrDefault("--fx-style", "emission") switch
            {
                "reflection" => NebulaStyle.Reflection,
                "dark-cloud" => NebulaStyle.DarkCloud,
                _ => NebulaStyle.Emission,
            },
            HasNebulaSeed = _args.ContainsKey("--fx-nebula-seed"),
            NebulaSeed = (uint)Number("--fx-nebula-seed", 0),
            NebulaIntensity = Number("--fx-intensity", -1f),
            NebulaSize = Number("--fx-size", 1f),
            NebulaStars = Number("--fx-stars", 1f),
        };
        if (Numbers("--fx-color-a") is [var ar, var ag, var ab])
            (env.HasNebulaColorA, env.NebulaColorAR, env.NebulaColorAG, env.NebulaColorAB) = (true, ar, ag, ab);
        if (Numbers("--fx-color-b") is [var br, var bg, var bb])
            (env.HasNebulaColorB, env.NebulaColorBR, env.NebulaColorBG, env.NebulaColorBB) = (true, br, bg, bb);
        if (Numbers("--fx-cloud") is [var caz, var cel])
        {
            var dir = SkyDir(caz, cel);
            (env.NebulaDirX, env.NebulaDirY, env.NebulaDirZ) = (dir.X, dir.Y, dir.Z);
        }
        var light = GetNode<DirectionalLight3D>("DirectionalLight3D");
        if (Numbers("--fx-sun-color") is [var sr, var sg, var sb])
            light.LightColor = new Color(sr, sg, sb);
        env.SunEnergy = Number("--fx-sun-energy", -1f);
        env.SunSize = Number("--fx-sun-size", -1f);
        env.SunAmbient = Number("--fx-ambient", -1f);
        env.PlanetLight = Number("--fx-planet-light", 0f);
        env.SunSpecular = Number("--fx-specular", -1f);
        env.Bloom = Number("--fx-bloom", 1f);
        env.GodRays = Number("--fx-rays", 0f);
        env.HasSun = true; // SectorEnvironment ignores the rest without it, and a zero direction keeps the light's
        env.HasSunColor = _args.ContainsKey("--fx-sun-color");
        (env.SunColorR, env.SunColorG, env.SunColorB) = (light.LightColor.R, light.LightColor.G, light.LightColor.B);
        if (Numbers("--fx-sun") is [var az, var el])
        {
            var dir = SkyDir(az, el);
            env.HasSun = true;
            (env.SunDirX, env.SunDirY, env.SunDirZ) = (dir.X, dir.Y, dir.Z);
            light.LookAtFromPosition(Vector3.Zero, -dir);
            GetNode<Sun>("Sun").RefreshFromLight();
        }
        if (_args.TryGetValue("--fx-planet", out string? planets))
        {
            var (azimuth, elevation) = Numbers("--fx-sun") is [var a, var e] ? (a, e) : (0f, 0f);
            _planetSun = SkyDir(azimuth, elevation);
            foreach (string entry in planets.Split(','))
                _planets.Enqueue(PlanetOf(entry.Split(':'), azimuth));
            env.Planets = WithMoon(_planets.Dequeue(), _planetSun);
        }
        _sky.RefreshSun();
        if (_args.TryGetValue("--fx-detail", out string? detail))
            _sky.SetFullSize(
                detail switch
                {
                    "low" => 256,
                    "high" => 768,
                    _ => 512,
                }
            );
        return env;
    }

    // Settled by the same code as on the server.
    private SkyPlanet PlanetOf(string[] entry, float? sunAzimuth)
    {
        float? One(string name) => _args.ContainsKey(name) ? Number(name, 0f) : null;
        Vec3? ColorOf(string name) => Numbers(name) is [var r, var g, var b] ? new Vec3(r, g, b) : null;
        (float?, float?) at = Numbers("--fx-planet-at") is [var az, var el] ? (az, el) : (null, null);
        string[] kind = entry[0].Split('/');
        var type = Enum.Parse<PlanetType>(kind[0].Replace("-", ""), ignoreCase: true);
        var p = Planets.Settle(
            new PlanetSpec
            {
                Type = type,
                Style = kind.Length > 1 ? (byte)Array.IndexOf(Planets.StylesOf(type), kind[1]) : null,
                Seed = entry.Length > 1 ? uint.Parse(entry[1]) : (uint?)One("--fx-planet-seed"),
                Azimuth = at.Item1,
                Elevation = at.Item2,
                Distance = One("--fx-planet-distance"),
                Radius = One("--fx-planet-radius"),
                ColorA = ColorOf("--fx-planet-a"),
                ColorB = ColorOf("--fx-planet-b"),
                Atmosphere = One("--fx-planet-air"),
                HasRings = entry.Length > 2 || _args.ContainsKey("--fx-planet-rings"),
                RingTilt = entry.Length > 2 ? float.Parse(entry[2], CultureInfo.InvariantCulture) : One("--fx-planet-rings"),
                RingColor = ColorOf("--fx-planet-ring-color"),
            },
            (uint)Number("--fx-sector", 0),
            0,
            sunAzimuth
        );
        static Color Of(Vec3 c) => new(c.X, c.Y, c.Z);
        return new SkyPlanet(
            p.Type,
            p.Style,
            p.Seed,
            SkyDir(p.Azimuth, p.Elevation),
            p.Distance,
            p.Radius,
            Of(p.ColorA),
            Of(p.ColorB),
            p.Atmosphere,
            p.Rings is not null,
            p.Rings?.Tilt ?? 0f,
            Of(p.Rings?.Color ?? default)
        );
    }

    private SkyPlanet[] WithMoon(SkyPlanet planet, Vector3 sun)
    {
        if (Numbers("--fx-moon") is not [var toward, var aside, var radius])
            return [planet];
        var side = sun.Cross(planet.Dir).Cross(sun).Normalized();
        var at = planet.Dir * planet.Distance + (sun * toward - side * aside) * planet.Radius;
        var dir = at.Normalized();
        FormattableString keys =
            $"azimuth: {Mathf.RadToDeg(Mathf.Atan2(dir.X, dir.Z)):0.#}, elevation: {Mathf.RadToDeg(Mathf.Asin(dir.Y)):0.#}, distance: {at.Length():0.##}, radius: {planet.Radius * radius:0.###}";
        GD.Print("FX_MOON: " + FormattableString.Invariant(keys));
        var grey = new Color(0.54f, 0.52f, 0.49f);
        return
        [
            planet,
            new(
                PlanetType.Rocky,
                0,
                14,
                dir,
                at.Length(),
                planet.Radius * radius,
                grey,
                grey * 0.62f,
                0f,
                false,
                0f,
                default
            ),
        ];
    }

    private static Vector3 SkyDir(float azimuth, float elevation)
    {
        float az = Mathf.DegToRad(azimuth),
            el = Mathf.DegToRad(elevation);
        return new Vector3(Mathf.Sin(az) * Mathf.Cos(el), Mathf.Sin(el), Mathf.Cos(az) * Mathf.Cos(el));
    }

    // Look out from the middle, the main cloud a little off centre, or away from it.
    private void FrameSky(Camera3D cam)
    {
        var main = _sky.MainCloudDir.Normalized();
        main = (main - main.Cross(Vector3.Up).Normalized() * 0.2f).Normalized();
        var dir = _args.GetValueOrDefault("--fx-view", "main") switch
        {
            "left" => main.Rotated(Vector3.Up, 1.45f),
            "right" => main.Rotated(Vector3.Up, -1.45f),
            "back" => main.Rotated(Vector3.Up, Mathf.Pi),
            "up" => Vector3.Up,
            "down" => Vector3.Down,
            "planet" => _sky.PlanetDir,
            _ => main,
        };
        cam.Fov = 75f;
        var at = Eye();
        cam.LookAtFromPosition(at, at + dir, Mathf.Abs(dir.Y) > 0.99f ? Vector3.Forward : Vector3.Up);
    }

    private Vector3 Eye() =>
        Numbers("--fx-eye") is [var x, var y, var z] ? new Vector3(x, y, z) : Vector3.Up * Number("--fx-height", 0f);

    // Look at the sun past a ship, optionally with a rock across it.
    private void FrameSun(Camera3D cam)
    {
        cam.Fov = 75f;
        cam.LookAtFromPosition(Eye(), Eye() + Sun.SkyDirection);
        var toSun = cam.GlobalBasis;
        Vector3 Off(float x, float y) =>
            toSun
            * (new Basis(Vector3.Up, Mathf.DegToRad(-x)) * new Basis(Vector3.Right, Mathf.DegToRad(y)) * Vector3.Forward);
        if (Numbers("--fx-aim") is [var ax, var ay])
            cam.LookAtFromPosition(Eye(), Eye() + Off(ax, ay));
        AddShip("ic_fighter", 5.5f, cam.GlobalTransform * new Vector3(-5f, -3.4f, -13f), 35f);
        AddShip("ic_bomber", 9.6f, cam.GlobalTransform * new Vector3(15f, -7f, -26f), -50f);
        if (Numbers("--fx-eclipse") is [var ex, var ey])
        {
            var (mesh, authored, _) = AsteroidRenderer.AsteroidMesh(AsteroidShapes.Variants[0]);
            if (mesh != null)
                AddChild(
                    new MeshInstance3D
                    {
                        Mesh = mesh,
                        Scale = Vector3.One * (80f / authored),
                        Position = Off(ex, ey) * 420f,
                    }
                );
        }
    }

    // A warp gate in front of the camera as it stands now.
    private AlephView? AddGate()
    {
        if (!_args.TryGetValue("--fx-gate", out string? style))
            return null;
        var at = Numbers("--fx-gate-at") is { Length: 3 } v ? v : [0f, 0f, 150f];
        Vector3 ahead =
            new Basis(Vector3.Up, Mathf.DegToRad(-at[0]))
            * new Basis(Vector3.Right, Mathf.DegToRad(at[1]))
            * Vector3.Forward;
        Vector3 mouth = new Basis(Vector3.Up, Mathf.DegToRad(Number("--fx-gate-turn", 20f))) * -ahead;
        var gate = new AlephView
        {
            Style = style == "brown" ? AlephStyle.Brown : AlephStyle.Blue,
            Position = _cam.GlobalTransform * (ahead * at[2]),
            Quaternion = new Quaternion(Vector3.Up, (_cam.GlobalBasis * mouth).Normalized()),
        };
        AddChild(gate);
        return gate;
    }

    // Among rocks and ships, so that there is something to see bent.
    private void SetOffGate()
    {
        _args.TryAdd("--fx-gate", "blue");
        var gate = AddGate()!;
        var stage = _cam.GlobalTransform;
        foreach (var (at, radius) in new[] { (new Vector3(-150f, 30f, -330f), 60f), (new Vector3(190f, -60f, -420f), 80f) })
            AddRock("regolith-cobble", radius).Rock.Position = stage * at;
        AddShip("ic_fighter", 5.5f, stage * new Vector3(-5f, -3.4f, -13f), 35f);
        AddShip("ic_bomber", 9.6f, stage * new Vector3(38f, 14f, -90f), -50f);
        float fuse = Number("--fx-fuse", 4f);
        GateBlast? blast = null;
        bool gone = false;
        _dig = () =>
        {
            if (blast == null)
            {
                gate.AddChild(blast = new GateBlast());
                blast.Count(fuse);
            }
            else if (!gone && _age >= fuse)
            {
                gone = true;
                blast.GoOff(Number("--fx-radius", 800f));
            }
        };
    }

    private void WatchSky(double delta)
    {
        if (_outDir == null || _nextShot > 0)
            return;
        if (_skyFrames < 0)
            return;
        _skyFrames++;
        _skySeconds += delta;
        if (_skyFrames > 5)
            _skyWorstFrame = Math.Max(_skyWorstFrame, delta);
        if (!_sky.Settled || _skyFrames < 30)
            return;
        if (_bench && _benchFrames < 240) // the finished sky, before the still
        {
            _benchGpu += RenderingServer.ViewportGetMeasuredRenderTimeGpu(GetViewport().GetViewportRid());
            if (++_benchFrames == 240)
                GD.Print($"FX_BENCH: {_benchGpu / _benchFrames:0.00} ms GPU, over {_benchFrames} frames");
            return;
        }
        GD.Print(
            $"FX_SKY: ready after {_skySeconds:0.0} s, {_skyFrames} frames, slowest frame {_skyWorstFrame * 1000:0.0} ms"
        );
        if (!_planets.TryDequeue(out var next))
            _nextShot = _times.Length;
        Capture(_skyShots++);
        if (_nextShot > 0)
            return;
        // The still is taken as this frame ends, so the next planet has to wait for it.
        _skyFrames = int.MinValue;
        RenderingServer.Singleton.Connect(
            RenderingServer.SignalName.FramePostDraw,
            Callable.From(() =>
            {
                _skyEnv!.Planets = WithMoon(next, _planetSun);
                _sky.SetSector((uint)Number("--fx-sector", 0), _skyEnv);
                (_skyFrames, _skySeconds, _skyWorstFrame) = (4, 0, 0); // saving the still counts against nobody
            }),
            (uint)ConnectFlags.OneShot
        );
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
        if (_kind is "sky" or "sun")
        {
            WatchSky(delta);
            return;
        }
        if (_dust != null)
        {
            WatchDust(delta);
            return;
        }
        if (_trail != null)
        {
            WatchTrail(delta);
            return;
        }
        if (_frame++ < SettleFrames)
            return;
        if (_age < 0)
        {
            _shieldShots = 0;
            _hullShots = 0;
            if (_shields.Count == 0 && _bolts == null && _battered.Count == 0 && _dig == null && _ripcord == null)
                Ignite();
            _age = 0;
            return;
        }
        _age += delta;
        if (_shields.Count > 0)
            FireAtShields();
        if (_battered.Count > 0)
            FireAtHulls(delta);
        _dig?.Invoke();
        _ripcord?.Play(delta);

        if (_bench)
        {
            _benchFrames++;
            _benchGpu += RenderingServer.ViewportGetMeasuredRenderTimeGpu(GetViewport().GetViewportRid());
            if (_age < 1.5)
                return;
            GD.Print(
                $"FX_BENCH: {_age * 1000.0 / _benchFrames:0.00} ms per frame, "
                    + $"{_benchGpu / _benchFrames:0.00} ms GPU, over {_benchFrames} frames"
            );
            GetTree().Quit();
            return;
        }
        if (_outDir == null)
        {
            if (_bolts == null && _dig == null && _ripcord == null && _age > (_station != null ? 16.0 : LoopSeconds))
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
        string model = _args.GetValueOrDefault("--fx-model", BaseModelLoader.DefaultModel);
        StationTextures.Want(model);
        if (GlbLoader.Load($"res://assets/bases/{model}.glb") is not { } hull)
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

    private float[] Numbers(string key) =>
        _args.TryGetValue(key, out string? v)
            ? v.Split(',').Select(n => float.Parse(n, CultureInfo.InvariantCulture)).ToArray()
            : [];

    private float Number(string key, float fallback) =>
        _args.TryGetValue(key, out string? v) && float.TryParse(v, CultureInfo.InvariantCulture, out float f) ? f : fallback;
}
