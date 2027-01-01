using System;
using System.Collections.Generic;
using Godot;
using StellarAllegiance.Shared;
using StellarAllegiance.Ui;

// The flying half of FxShowcase --fx=trail: boosting ships (or a missile) crossing empty space at game
// speed with the game's own engine glow, and a camera that keeps up with the first of them.
public partial class TrailFlight : Node3D
{
    public string Model = "ic_fighter"; // a ship GLB, or "missile"
    public float Length = 5.5f; // hull length in units (model-length in hulls.yaml)
    public int Count = 1;
    public int Team;
    public float Speed = 247f; // an Enh Fighter's top speed on Booster 1
    public float Turn; // yaw rate in degrees per second
    public string View = "side"; // side, chase, first or tail
    public float Distance = 45f;
    public float BoostSeconds = float.MaxValue; // when the boost is let go
    public float Cloak; // 0..1, as another player sees it
    public AlephView? Gate; // fly into this one, from GateFrom units away
    public float GateFrom = 400f;

    private readonly List<(Node3D Ship, EngineGlow Glow, Vector3 Slot)> _ships = [];
    private readonly List<MissileView> _missiles = [];
    private readonly MissileSmoke _smoke = new();
    private Vector3 _leader;
    private float _heading;
    private float _age;
    private AlephWake? _wake;
    private AlephWake.Body? _body;

    private bool IsMissile => Model == "missile";

    private Vector3 Forward => new(Mathf.Sin(_heading), 0f, Mathf.Cos(_heading));

    public override void _Ready()
    {
        for (int i = 0; i < Count; i++)
        {
            Vector3 slot = Slot(i);
            if (IsMissile)
                AddMissile(slot);
            else
                AddShip(slot);
        }
        if (Gate != null)
        {
            _leader = Gate.Position - Forward * GateFrom;
            if (CollisionModels.Load($"res://assets/ships/{Model}.glb") is { } solid)
                _body = new AlephWake.Body(solid.Hull.Scaled(Length / solid.LongestAxis));
            AddChild(_wake = new AlephWake());
        }

        // The leader flies in the middle, the rest in widening rows above, below and beside it.
        static Vector3 Slot(int i)
        {
            if (i == 0)
                return Vector3.Zero;
            int side = i % 2 == 0 ? 1 : -1;
            int column = (i + 1) / 2;
            return new Vector3(side * (6f + column % 4 * 9f), (column / 4 % 5 - 2) * 7f, column % 7 * 9f);
        }
    }

    private void AddMissile(Vector3 slot)
    {
        if (_smoke.GetParent() == null)
            AddChild(_smoke);
        var missile = new MissileView();
        AddChild(missile);
        missile.Initialize(
            slot,
            Forward * Speed,
            Forward,
            (byte)Team,
            new WeaponDef // mrm-seeker-1 in expendables.yaml
            {
                ModelName = "mrm-seeker",
                TrailLifetime = 0.7f,
                TrailScale = 0.45f,
                TrailColor = 0xffc890ff,
            },
            _smoke
        );
        _missiles.Add(missile);
    }

    private void AddShip(Vector3 slot)
    {
        var ship = new Node3D { Position = slot };
        AddChild(ship);
        // The same container the game uses, so a cloak fades the same nodes.
        var visuals = new Node3D { Name = "ShipModel" };
        ship.AddChild(visuals);
        var nozzles = new List<HardpointDef>();
        if (GlbLoader.Load($"res://assets/ships/{Model}.glb") is { } hull)
        {
            GlbLoader.NormalizeLongestAxis(hull, Length);
            hull.SetMeta(ShipModelLoader.HullMeta, true);
            visuals.AddChild(hull);
            foreach (var kind in new[] { HardpointKind.MainEngine, HardpointKind.Thruster, HardpointKind.Booster })
            foreach (var (_, at) in GlbLoader.FindHardpoints(hull, $"HP_{kind}_"))
            {
                Vector3 pos = hull.Transform * at.Origin;
                nozzles.Add(
                    new HardpointDef
                    {
                        Kind = kind,
                        OffX = pos.X,
                        OffY = pos.Y,
                        OffZ = pos.Z,
                    }
                );
            }
        }
        var glow = ShipModelLoader.CreateEngineGlow(nozzles, Length, (byte)Team);
        visuals.AddChild(glow);
        if (Cloak > 0f)
        {
            CloakFx.Apply(visuals, Cloak, CloakFx.OtherMaxTransparency, DesignTokens.Faction((byte)Team));
            glow.SetCloak(Cloak);
        }
        if (View == "first")
            visuals.Visible = false; // first person hides the whole model, exhaust included
        _ships.Add((ship, glow, slot));
    }

    public void Fly(float delta, Camera3D cam)
    {
        _age += delta;
        _heading += Mathf.DegToRad(Turn) * delta;
        _leader = IsMissile ? _missiles[0].Position : _leader + Forward * Speed * delta;
        var facing = ModelGeom.BasisFacingZ(Forward);
        foreach (var missile in _missiles)
            missile.OnAuthoritative(missile.Position, Forward * Speed, Forward);
        _wake?.Advance(delta, View == "first");
        foreach (var (ship, glow, slot) in _ships)
        {
            if (_wake != null && _body != null && _age > delta)
                Shed(ship.Transform);
            ship.Transform = new Transform3D(facing, _leader + facing * slot);
            glow.SetThrottle(1f, _age < BoostSeconds ? 1f : 0f);
        }
        if (Gate != null && _leader.DistanceTo(Gate.Position) < Speed * delta + 3f)
            _leader = Gate.Position - Forward * GateFrom; // and again

        void Shed(Transform3D ship)
        {
            Vector3 to = Gate!.Position - ship.Origin;
            float rate = AlephWake.Rate(to.Length(), to.Normalized().Dot(Forward) * Speed);
            _wake!.Shed(ship, _body!, Forward * Speed, rate, delta, View == "first");
        }

        Vector3 right = facing.X;
        switch (View)
        {
            case "chase": // CameraRig.ChaseOffset
                cam.GlobalTransform = new Transform3D(
                    facing * new Basis(Vector3.Up, Mathf.Pi),
                    _leader + facing * new Vector3(0f, 2.5f, -10f)
                );
                break;
            case "first":
                cam.GlobalTransform = new Transform3D(facing * new Basis(Vector3.Up, Mathf.Pi), _leader);
                break;
            case "tail": // what a pursuer sees
                cam.LookAtFromPosition(
                    _leader - Forward * Distance + right * Distance * 0.12f + Vector3.Up * Distance * 0.06f,
                    _leader
                );
                break;
            default: // abeam, the ship near the leading edge of the picture
                Vector3 middle = _leader - Forward * Distance * 0.9f;
                cam.LookAtFromPosition(middle + right * Distance + Vector3.Up * Distance * 0.2f, middle);
                break;
        }
    }
}
