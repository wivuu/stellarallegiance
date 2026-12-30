using System;
using System.Collections.Generic;
using System.Text.Json;
using Godot;

namespace StellarAllegiance.Ui;

// =====================================================================
//  HangarRing.cs — THE ROOM BEHIND THE DOCKED SCREEN
//
//  Hangar bays stand in a ring and all face its centre. Picking another ship turns the camera one bay
//  on: the bay it leaves shuts its doors, and the next one opens its own as the camera arrives.
//
//  Only two bays exist, and they take turns. Both are the same model (assets/hangar/ic_hangar.glb),
//  which holds every loose part and arm once. ic_hangar.json says where they go in each version of the
//  bay; it is the art repo's manifest.json (alleg-art) without what only the build there needs.
//
//  LoadoutPreview owns this, the camera and the ships. The ship on show stands on the plate, a child of
//  it, so turning the plate turns the ship.
// =====================================================================
public partial class HangarRing : Node3D
{
    private const string LayoutPath = "res://assets/hangar/ic_hangar.json";

    // The longest hull that can turn on the plate without meeting the arms or the walls.
    public const float MaxShipLength = 10.2f;

    private const float Hover = 0.6f; // the gap between the plate and the ship above it
    private const float FirstLook = -55f; // degrees: the ship is headed for the doors, but turned to show its side
    private const float TallShip = 3.3f; // ships higher than this need the arms folded away
    private const float TurnSeconds = 0.75f;
    private const float DoorPace = 2f; // doors move this much faster than ic_hangar.json says, to keep up with the turn
    private const float FirstDoorsWait = 0.3f;
    private const float StillUnseen = 0.25f; // of a turn: until then the next bay can still take another ship
    private const float Hurry = 1.8f; // speeds up a turn while another ship is waiting
    private const float TurnBelowZoom = 0.35f; // closer than this, the camera would brush the wall as it turns

    // Where the camera stands in a bay, seen from the centre of the plate: far for the whole hangar, near to work
    // on the ship. The doors are toward +Z.
    private static readonly Vector3 FarEye = new(0f, 3.72f, -19.2f);
    private static readonly Vector3 FarAim = new(0f, 2.55f, 0f);
    private static readonly Vector3 NearEye = new(-6.72f, 5.28f, -8.28f);
    private static readonly Vector3 NearAim = new(0f, 1.44f, 0f);

    private Layout _layout = null!;
    private Bay _here = null!; // where the camera is, or what it is leaving
    private Bay _next = null!; // where it is going, or out of sight
    private int _order; // of the last ship asked for
    private int _direction;
    private float _turn = -1f; // 0..1, or negative when not turning
    private (Node3D Ship, int Order)? _waiting;

    public bool Turning => _turn >= 0f;

    // Null while HangarModel isn't loaded.
    public static HangarRing? Create()
    {
        if (HangarModel.Scene is not { } scene)
            return null;
        string json = FileAccess.GetFileAsString(LayoutPath);
        if (json.Length == 0 || JsonSerializer.Deserialize<Layout>(json, Layout.Format) is not { } layout)
        {
            Log.Error($"[HangarRing] '{LayoutPath}' is missing or empty");
            return null;
        }
        var first = scene.Instantiate<Node3D>();
        var second = scene.Instantiate<Node3D>();
        var ring = new HangarRing
        {
            _layout = layout,
            _here = new Bay(first, layout),
            _next = new Bay(second, layout),
        };
        ring.AddChild(first);
        ring.AddChild(second);
        ring._next.Visible = false;
        return ring;
    }

    // Puts a ship on show and takes it over. `order` is its place in the ship list: a later ship is found to the
    // right, an earlier one to the left. The camera goes there by itself, unless this is the first ship.
    public void Show(Node3D ship, int order)
    {
        if (_here.Ship == null)
        {
            _here.Dress(ship, VersionOf(order), At(0));
            _here.MoveDoors(open: true, FirstDoorsWait);
            _order = order;
            return;
        }
        if (Turning && _turn > StillUnseen)
        {
            _waiting?.Ship.QueueFree();
            _waiting = (ship, order);
            return;
        }
        if (!Turning)
        {
            _direction = order < _order ? -1 : 1;
            _turn = 0f;
            _here.MoveDoors(open: false);
        }
        _order = order;
        // Never the same version twice in a row. 1 and 3 share a few parts, and so do 2 and 4.
        int version = VersionOf(order);
        if (version % 2 == _here.Version % 2)
            version = VersionOf(version + 1);
        _next.Dress(ship, version, At(_direction));
        _next.Visible = true;
    }

    public override void _ExitTree() => _waiting?.Ship.QueueFree(); // not in the tree yet, so not freed with it

    // Empties the ring; the next ship is the first again.
    public void Clear()
    {
        _waiting?.Ship.QueueFree();
        _waiting = null;
        _turn = -1f;
        _here.Empty();
        _next.Empty();
        _next.Visible = false;
    }

    private int VersionOf(int order) =>
        (order % _layout.Versions.Length + _layout.Versions.Length) % _layout.Versions.Length;

    // Turns the plate, and the ship with it. While the camera moves on, both ships turn.
    public void TurnPlates(float degrees)
    {
        _here.TurnPlate(Mathf.DegToRad(degrees));
        _next.TurnPlate(Mathf.DegToRad(degrees));
    }

    // `zoom` is 0 for the far view and 1 for the near one.
    public void Advance(float seconds, float zoom)
    {
        if (Turning && (_turn > 0f || zoom < TurnBelowZoom))
        {
            float before = _turn;
            _turn += seconds / TurnSeconds * (_waiting == null ? 1f : Hurry);
            if (before < _layout.Hatch.StartAtPan && _turn >= _layout.Hatch.StartAtPan)
                _next.MoveDoors(open: true);
            if (_turn >= 1f)
                Arrive();
        }
        _here.Advance(seconds);
        _next.Advance(seconds);
        _here.PoseArms(zoom);
    }

    private void Arrive()
    {
        _turn = -1f;
        (_here, _next) = (_next, _here);
        _here.Place(At(0)); // the ring looks the same from every bay, so every turn starts at the first
        _next.Empty();
        _next.Visible = false;
        if (_waiting is not var (ship, order))
            return;
        _waiting = null;
        Show(ship, order);
    }

    public Transform3D Eye(float zoom)
    {
        Vector3 eye = FarEye.Lerp(NearEye, zoom);
        Vector3 aim = FarAim.Lerp(NearAim, zoom);
        var inBay = new Transform3D(Basis.LookingAt(aim - eye, Vector3.Up), eye);
        return At(Turning ? _direction * Ease(_turn) : 0f) * inBay;
    }

    // Where the bay `steps` to the right stands.
    private Transform3D At(float steps)
    {
        var centre = new Vector3(0f, 0f, _layout.Ring.CentreZ);
        var turned = new Basis(Vector3.Up, -steps * Mathf.DegToRad(_layout.Ring.Degrees));
        return new Transform3D(turned, centre - turned * centre);
    }

    private static float Ease(float t) => 0.5f - 0.5f * Mathf.Cos(Mathf.Pi * Mathf.Clamp(t, 0f, 1f));

    private sealed class Bay
    {
        private readonly Layout _layout;
        private readonly Node3D _room;
        private readonly Node3D _parts;
        private readonly Node3D _plate;
        private readonly Node3D _leftDoor;
        private readonly Node3D _rightDoor;
        private readonly Arm[] _arms;
        private readonly List<Node> _loose = [];
        private Layout.ArmPose[] _farPose = [];
        private Layout.ArmPose[] _nearPose = [];
        private float _posedAt = -1f;

        // The doors: how far each half has slid, and the move it is making.
        private float _door;
        private float _doorFrom;
        private float _doorTo;
        private float _doorSeconds;
        private float _doorTime; // negative while it waits to start

        public Bay(Node3D room, Layout layout)
        {
            _layout = layout;
            _room = room;
            _parts = Find("Parts");
            _parts.Visible = false;
            _plate = Find("Plate");
            _leftDoor = Find("HatchLeft");
            _rightDoor = Find("HatchRight");
            _arms = [new Arm(Find, "ArmA"), new Arm(Find, "ArmB"), new Arm(Find, "ArmC")];
            AddLights();
            SetDoor(0f);

            Node3D Find(string name) => (Node3D)room.FindChild(name, owned: false);
        }

        public Node3D? Ship { get; private set; }

        public int Version { get; private set; } = -1;

        public bool Visible
        {
            set => _room.Visible = value;
        }

        public void Place(Transform3D at) => _room.Transform = at;

        // Makes this the bay of another ship, with its doors shut.
        public void Dress(Node3D ship, int version, Transform3D at)
        {
            Ship?.QueueFree();
            Ship = ship;
            Place(at);
            _plate.RotationDegrees = new Vector3(0f, FirstLook, 0f);
            _plate.AddChild(ship);
            Aabb box = GlbLoader.MeshLocalAabb(ship);
            Vector3 middle = box.GetCenter();
            ship.Position = new Vector3(-middle.X, Hover - box.Position.Y, -middle.Z);

            if (version != Version)
            {
                Version = version;
                foreach (var old in _loose)
                    old.QueueFree();
                _loose.Clear();
                foreach (var item in _layout.Versions[version].LooseItems)
                {
                    var part = (Node3D)_parts.GetNode("Part_" + item.Part).Duplicate(0);
                    part.Position = new Vector3(item.Origin[0], item.Origin[1], item.Origin[2]);
                    part.RotationDegrees = new Vector3(0f, item.Yaw, 0f);
                    _room.AddChild(part);
                    _loose.Add(part);
                }
            }
            bool tall = box.Size.Y > TallShip;
            _farPose = tall ? _layout.TallHullArms : _layout.Versions[version].Arms;
            _nearPose = tall ? _layout.TallHullArms : _layout.LoadoutArms;
            _posedAt = -1f;
            PoseArms(0f);

            _doorTo = _doorSeconds = 0f;
            SetDoor(0f);
        }

        public void Empty()
        {
            Ship?.QueueFree();
            Ship = null;
        }

        public void TurnPlate(float radians) => _plate.RotateY(radians);

        public void PoseArms(float zoom)
        {
            if (zoom == _posedAt || _farPose.Length == 0)
                return;
            _posedAt = zoom;
            for (int i = 0; i < _arms.Length; i++)
                _arms[i].Pose(_farPose[i], _nearPose[i], Ease(zoom));
        }

        public void MoveDoors(bool open, float wait = 0f)
        {
            var speed = open ? _layout.Hatch.OpenSeconds : _layout.Hatch.CloseSeconds;
            _doorFrom = _door;
            _doorTo = open ? _layout.Hatch.Open : 0f;
            _doorSeconds = (speed.Base + speed.PerMetre * Mathf.Abs(_doorTo - _doorFrom)) / DoorPace;
            _doorTime = -wait;
        }

        public void Advance(float seconds)
        {
            if (_door == _doorTo)
                return;
            _doorTime += seconds;
            if (_doorTime > 0f)
                SetDoor(
                    _doorTime >= _doorSeconds ? _doorTo : Mathf.Lerp(_doorFrom, _doorTo, Ease(_doorTime / _doorSeconds))
                );
        }

        private void SetDoor(float slid)
        {
            _door = slid;
            _leftDoor.Position = _leftDoor.Position with { X = slid };
            _rightDoor.Position = _rightDoor.Position with { X = -slid };
        }

        // One soft lamp in the ceiling ring, and weak ones so that nothing falls into black.
        private void AddLights()
        {
            _room.AddChild(
                new SpotLight3D
                {
                    Position = new Vector3(0f, 9.4f, -0.5f),
                    RotationDegrees = new Vector3(-90f, 0f, 0f),
                    LightColor = new Color(0.953f, 0.941f, 0.91f),
                    LightEnergy = 12f,
                    LightSpecular = 0.1f, // more burns white spots into the hulls right below
                    LightSize = 1.2f,
                    SpotRange = 24f,
                    SpotAngle = 56f,
                    SpotAngleAttenuation = 0.8f,
                    ShadowEnabled = true,
                    ShadowBlur = 2f,
                }
            );
            var cool = new Color(0.89f, 0.91f, 0.925f);
            Fill(new Vector3(0f, 5.2f, -12.5f), cool, 6.5f, 22f);
            Fill(new Vector3(-3.6f, 5.4f, 2.4f), cool, 3.2f, 11f);
            Fill(new Vector3(3.6f, 5.4f, 2.4f), cool, 3.2f, 11f);
            Fill(new Vector3(-4.4f, 4.6f, -4f), cool, 2.7f, 9f);
            Fill(new Vector3(4.4f, 4.6f, -4f), cool, 2.7f, 9f);
            Fill(new Vector3(0f, 4f, 13f), new Color(0.81f, 0.85f, 0.87f), 2f, 12f); // in the launch tube

            void Fill(Vector3 at, Color color, float energy, float range) =>
                _room.AddChild(
                    new OmniLight3D
                    {
                        Position = at,
                        LightColor = color,
                        LightEnergy = energy,
                        LightSpecular = 0.2f,
                        OmniRange = range,
                    }
                );
        }
    }

    // One of the repair arms. It runs along the ceiling ring and bends at its joints; the hydraulics follow.
    private sealed class Arm(Func<string, Node3D> find, string name)
    {
        private readonly Node3D _ring = find(name);
        private readonly Node3D _slew = find(name + "_Slew");
        private readonly float _slewRest = find(name + "_Slew").Rotation.Y;
        private readonly Node3D _shoulder = find(name + "_Shoulder");
        private readonly Node3D _elbow = find(name + "_Elbow");
        private readonly Node3D _wrist = find(name + "_Wrist");
        private readonly Node3D _ramUp = find(name + "_RamUp");
        private readonly Node3D _rodUp = find(name + "_RodUp");
        private readonly Node3D _ramLow = find(name + "_RamLow");
        private readonly Node3D _rodLow = find(name + "_RodLow");

        public void Pose(Layout.ArmPose a, Layout.ArmPose b, float t)
        {
            _ring.Rotation = new Vector3(0f, Between(a.Ring, b.Ring), 0f);
            _slew.Rotation = new Vector3(0f, _slewRest + Between(a.Slew, b.Slew), 0f);
            Bend(_shoulder, a.Shoulder, b.Shoulder);
            Bend(_elbow, a.Elbow, b.Elbow);
            Bend(_wrist, a.Wrist, b.Wrist);
            Bend(_ramUp, a.RamUp, b.RamUp);
            Bend(_rodUp, a.RodUp, b.RodUp);
            Bend(_ramLow, a.RamLow, b.RamLow);
            Bend(_rodLow, a.RodLow, b.RodLow);

            void Bend(Node3D joint, float from, float to) => joint.Rotation = new Vector3(0f, 0f, Between(from, to));
            float Between(float from, float to) => Mathf.DegToRad(Mathf.Lerp(from, to, t));
        }
    }

    // ic_hangar.json. Metres and degrees.
    private sealed record Layout(
        Layout.RingShape Ring,
        Layout.HatchMotion Hatch,
        Layout.ArmPose[] TallHullArms,
        Layout.ArmPose[] LoadoutArms,
        Layout.Dressing[] Versions
    )
    {
        public static readonly JsonSerializerOptions Format = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        };

        public sealed record RingShape(float Degrees, float CentreZ);

        // `Open` is how far each half slides, `StartAtPan` the part of a turn after which the next bay's doors open.
        public sealed record HatchMotion(float Open, float StartAtPan, Speed OpenSeconds, Speed CloseSeconds);

        public sealed record Speed(float Base, float PerMetre);

        public sealed record Dressing(ArmPose[] Arms, LooseItem[] LooseItems);

        public sealed record LooseItem(string Part, float[] Origin, float Yaw);

        public sealed record ArmPose(
            float Ring,
            float Slew,
            float Shoulder,
            float Elbow,
            float Wrist,
            float RamUp,
            float RodUp,
            float RamLow,
            float RodLow
        );
    }
}
