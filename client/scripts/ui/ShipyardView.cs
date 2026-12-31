using System;
using System.Collections.Generic;
using System.Text.Json;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;

namespace StellarAllegiance.Ui;

// =====================================================================
//  ShipyardView.cs — THE YARD BEHIND THE DOCKED SCREEN, SEEN THROUGH ITS OUTSIDE CAMERAS
//
//  At a Shipyard or Drydock the ship on show isn't in the hangar (HangarRing) but out in the yard: the
//  station's own model, in the sector's own sky. Every camera sits on a piece of the yard. Picking
//  another ship cuts to another camera (CameraFeed).
//
//  A small ship hangs in the crane: three of its arms hold it and the fourth one carries the camera. The
//  crane travels along its beam, so each shot shows another part of the yard. A big ship floats in the bay,
//  in front of cameras on the frame.
//
//  assets/hangar/<station model>.json lists the shots; a station without one has no yard to show. Its places
//  are in the model's own metres, in the station's frame (Y up). The arms come from the model itself: each is
//  three nodes, "Crane arm N" > "Crane arm N fore" > "Crane arm N tool", that turn where they are joined.
//
//  LoadoutPreview owns this, the camera and the ships.
// =====================================================================
public partial class ShipyardView : Node3D
{
    // The longest hull the crane's arms can hold.
    public const float MaxHeldLength = 10.2f;

    private const float WideFov = 52f;
    private const float WidestFov = 74f;
    private const float NarrowFov = 30f; // zoomed in on a mount
    private const float HeadPan = 26f; // degrees the player can turn a camera to each side...
    private const float HeadTilt = 14f; // ...and up and down
    private const float DriftDegrees = 1.2f; // cameras are never quite still
    private const float Lowest = 13f; // of the top of a ship in the crane, in the model's metres
    private const float Highest = 16.6f;

    // Which way the light comes from; the same in every sector, so that no camera ever looks at a dark hull.
    public static readonly Vector3 ToSun = new Vector3(-8f, 6f, 5f).Normalized();

    // Where the sector's nebula is: behind the yard, as most of the cameras see it.
    public static readonly Vector3 ToCloud = new Vector3(1f, -0.12f, 0.05f).Normalized();

    // Where its largest planet is: in the open sky beside the ship.
    public static readonly Vector3 ToPlanet = new Vector3(0.94f, -0.2f, 0.25f).Normalized();

    private Layout _layout = null!;
    private string _model = "";
    private float _scale; // of the station model
    private Node3D _hull = null!;
    private Node3D _crane = null!;
    private Node3D? _winch;
    private readonly Dictionary<int, Arm> _arms = [];
    private DirectionalLight3D _sun = null!;
    private SpotLight3D _craneLamp = null!;
    private Godot.Environment _air = null!;
    private Starscape.Backdrop? _sky;
    private Starscape.Backdrop? _nextSky;

    private readonly CameraFeed _feed = new();
    private Node3D? _ship;
    private (Node3D Ship, float Length, int Order)? _waiting;
    private int _shot = -1;
    private Vector3 _eye;
    private Vector3 _middle; // of the ship
    private Vector3 _aim; // what the camera looks at to have the ship in the middle of the picture
    private Vector2 _half; // the ship's size to each side of that, for every metre it is away
    private Vector2 _head; // where the player has turned the camera, degrees
    private double _time;

    // The station type this is the yard of.
    public byte BaseType { get; private set; }

    public Godot.Environment Air => _air;
    public ShaderMaterial Picture => _feed.Material;

    // The ship can be seen, and is the last one asked for.
    public bool Live => _waiting == null && _ship != null && _feed.Steady;

    // What the picture says it comes from.
    public string Caption { get; private set; } = "";

    public static bool Exists(BaseDef? def) => def is { ModelName.Length: > 0 } && FileAccess.FileExists(LayoutPath(def));

    private static string LayoutPath(BaseDef def) => $"res://assets/hangar/{def.ModelName}.json";

    // Null for a station that has no yard.
    public static ShipyardView? Create(DefRegistry defs, byte baseType, byte team)
    {
        if (defs.GetBaseDef(baseType) is not { } def || !Exists(def))
            return null;
        if (JsonSerializer.Deserialize<Layout>(FileAccess.GetFileAsString(LayoutPath(def)), Layout.Format) is not { } layout)
            return null;
        var station = BaseModelLoader.Build(defs, baseType, team, new StandardMaterial3D(), out var hull);
        if (hull?.FindChild(layout.Crane, owned: false) is not Node3D crane)
        {
            Log.Error($"[ShipyardView] '{def.ModelName}' has no \"{layout.Crane}\"");
            station.Free();
            return null;
        }
        var view = new ShipyardView
        {
            _layout = layout,
            _model = def.ModelName,
            _hull = hull,
            _scale = hull.Scale.X,
            _crane = crane,
            _winch = hull.FindChild(layout.Winch, owned: false) as Node3D,
            BaseType = baseType,
        };
        view.AddChild(station);
        for (int n = 1; n <= 4; n++)
            view._arms[n] = new Arm(crane.GetNode<Node3D>($"Crane arm {n}"), hull);
        view.AddLights();
        view._air = MakeAir();
        return view;
    }

    public override void _Ready() => ContactShading.Follow(this, _air);

    public override void _ExitTree()
    {
        _waiting?.Ship.QueueFree(); // not in the tree yet, so not freed with it
        _air.Sky = null;
        _air.Dispose();
        _sky?.Dispose();
        _nextSky?.Dispose();
    }

    // The sector the station is in, from the next cut on.
    public void SetSky(Starscape.Backdrop? sky)
    {
        _nextSky?.Dispose();
        _nextSky = sky;
    }

    // Puts a ship on show and takes it over. `order` is its place in the ship list: every ship has its own camera.
    public void Show(Node3D ship, float length, int order)
    {
        _waiting?.Ship.QueueFree();
        _waiting = (ship, length, order);
        if (_ship == null)
            _feed.Start();
        else
            _feed.Cut();
    }

    // Takes the ship away; the next one is the first again.
    public void Clear()
    {
        _waiting?.Ship.QueueFree();
        _waiting = null;
        _ship?.QueueFree();
        _ship = null;
    }

    // Turns the camera's head, for as long as the player holds on to it.
    public void TurnHead(Vector2 degrees) =>
        _head = (_head + degrees).Clamp(new Vector2(-HeadPan, -HeadTilt), new Vector2(HeadPan, HeadTilt));

    public void RestHead(float seconds) => _head *= Mathf.Exp(-1.6f * seconds);

    // True when it has just cut to another camera.
    public bool Advance(float seconds, float aspect)
    {
        _time += seconds;
        _sky?.Tick();
        _nextSky?.Tick();
        if (
            !_feed.Advance(seconds, aspect, hold: !StationTextures.Ready(_model) || _nextSky is { Ready: false })
            || _waiting is not var (ship, length, order)
        )
            return false;
        _waiting = null;
        Bring(ship, length, order);
        return true;
    }

    // How the camera looks at the ship. `focus` is the part of it the player works on, if any. The ship should be in
    // `gap`, the free part of the `picture`: on a small screen the lens has to be wider for that.
    public (float Fov, Transform3D Eye) Look(float zoom, Vector3? focus, Rect2 picture, Rect2 gap)
    {
        if (_ship == null || picture.Size.Y <= 0f)
            return (WideFov, Transform3D.Identity); // still dark
        float aspect = picture.Size.X / picture.Size.Y;
        Vector2 free = gap.Size / picture.Size;
        float fit = CameraFeed.Enlarges * Mathf.Max(_half.X / (free.X * aspect), 0.6f * _half.Y / free.Y);
        float wide = Mathf.Clamp(fit, Lens(WideFov), Lens(WidestFov));
        float lens = Mathf.Lerp(wide, Lens(NarrowFov), zoom);

        Vector3 aim = _aim.Lerp(focus ?? _aim, zoom * 0.6f);
        Vector2 aside = (gap.GetCenter() - picture.GetCenter()) / picture.Size * 2f * lens; // the gap is, of the middle
        float steady = 1f - 0.7f * zoom;
        float t = (float)_time;
        var turn = new Vector2(
            _head.X + DriftDegrees * steady * Mathf.Sin(t * 0.42f) - Mathf.RadToDeg(Mathf.Atan(aside.X * aspect)),
            _head.Y + DriftDegrees * 0.3f * steady * Mathf.Sin(t * 0.3f + 1f) - Mathf.RadToDeg(Mathf.Atan(aside.Y))
        );
        var look = Basis.LookingAt(aim - _eye, Vector3.Up);
        look = new Basis(Vector3.Up, -Mathf.DegToRad(turn.X)) * look * new Basis(Vector3.Right, -Mathf.DegToRad(turn.Y));
        return (Mathf.RadToDeg(2f * Mathf.Atan(lens)), new Transform3D(look, _eye));

        static float Lens(float fov) => Mathf.Tan(Mathf.DegToRad(fov) / 2f);
    }

    public Vector2 ToPicture(Vector2 screen, Vector2 size) => _feed.ToPicture(screen, size);

    public Vector2 ToScreen(Vector2 picture, Vector2 size) => _feed.ToScreen(picture, size);

    // ---- the next scene ------------------------------------------------------

    private void Bring(Node3D ship, float length, int order)
    {
        _ship?.QueueFree();
        _ship = ship;
        _head = Vector2.Zero;
        if (_nextSky != null)
        {
            _air.Sky = _nextSky.Sky;
            _air.SkyRotation = _nextSky.Rotation;
            _air.AmbientLightColor = _nextSky.Ambient;
            _sun.LightColor = _nextSky.SunColor;
            _sky?.Dispose();
            _sky = _nextSky;
            _nextSky = null;
        }
        bool held = length <= MaxHeldLength;
        int count = held ? _layout.CraneShots.Length : _layout.BayShots.Length;
        int shot = (order % count + count) % count;
        if (shot == _shot)
            shot = (shot + 1) % count;
        _shot = shot;
        foreach (var arm in _arms.Values)
            arm.Rest();
        if (held)
            Hang(ship, length, _layout.CraneShots[shot]);
        else
            Float(ship, length, _layout.BayShots[shot]);
        AddChild(ship);
        _aim = MiddleOfPicture(ship);
        _craneLamp.Visible = held;
        _sun.DirectionalShadowMaxDistance = held ? 60f : 260f;
        Caption =
            $"Yard camera {(held ? 0 : _layout.CraneShots.Length) + shot + 1}, {(held ? "crane arm" : _layout.BayShots[shot].Name)}";
    }

    // Headed for the exit, with its bow where the cameras expect it.
    private void Float(Node3D ship, float length, Layout.BayShot shot)
    {
        Aabb box = GlbLoader.MeshLocalAabb(ship);
        _middle = new Vector3(_layout.Bay.Bow * _scale + length / 2f, _layout.Bay.Height * _scale, 0f);
        ship.Transform = Facing(box, _middle);
        _eye = At(shot.Eye);
    }

    // The ship's nose toward -X, and the middle of its hull at `middle`.
    private static Transform3D Facing(Aabb box, Vector3 middle)
    {
        var turned = new Basis(Vector3.Up, -Mathf.Pi / 2f);
        return new Transform3D(turned, middle - turned * box.GetCenter());
    }

    // The near end of a long ship takes up more of the picture than the far one, so this isn't the middle of the hull.
    private Vector3 MiddleOfPicture(Node3D ship)
    {
        var look = new Transform3D(Basis.LookingAt(_middle - _eye, Vector3.Up), _eye);
        var least = new Vector2(float.MaxValue, float.MaxValue);
        var most = -least;
        Measure(ship, look.AffineInverse() * ship.Transform);
        Vector2 middle = (least + most) / 2f;
        _half = (most - least) / 2f;
        return look * (new Vector3(middle.X, middle.Y, -1f) * _eye.DistanceTo(_middle));

        void Measure(Node node, Transform3D toCamera)
        {
            if (node is MeshInstance3D { Visible: true, Mesh: { } mesh })
            {
                var corners = mesh.GetFaces();
                for (int i = 0; i < corners.Length; i += 1 + corners.Length / 4000) // some of them will do
                {
                    Vector3 at = toCamera * corners[i];
                    var seen = new Vector2(at.X, at.Y) / Mathf.Max(-at.Z, 0.1f);
                    (least, most) = (least.Min(seen), most.Max(seen));
                }
            }
            foreach (var child in node.GetChildren())
                if (child is Node3D part)
                    Measure(part, toCamera * part.Transform);
        }
    }

    private Vector3 At(float[] place) => new Vector3(place[0], place[1], place[2]) * _scale;

    private void Hang(Node3D ship, float length, Layout.CraneShot shot)
    {
        MoveCrane(shot.Crane);
        Aabb box = GlbLoader.MeshLocalAabb(ship);
        var place = Facing(box, new Vector3(shot.Crane * _scale, 0f, 0f));
        var grips = FindGrips(ship, length, place, shot.Arm);
        float top = float.MinValue;
        foreach (var (_, at) in grips)
            top = Mathf.Max(top, at.Y);

        // As low as the arms can reach with a good hold, and with the camera's arm where it can see the ship.
        bool good = false;
        for (float height = Lowest; height <= Highest && !good; height += 0.25f)
        {
            _middle = new Vector3(shot.Crane, height, 0f) * _scale + Vector3.Down * top;
            good = CarryCamera(shot, length);
            foreach (var (n, at) in grips)
                good &= _arms[n].Hold(at + Vector3.Up * _middle.Y, leastTilt: 0.5f);
        }
        if (!good)
            foreach (var (n, at) in grips)
                if (!_arms[n].Hold(at + Vector3.Up * _middle.Y, leastTilt: 0.1f))
                    _arms[n].Rest();
        place.Origin += Vector3.Up * _middle.Y;
        ship.Transform = place;
        var lamp = new Vector3(shot.From[0] * 8f, 8f, shot.From[2] * 8f);
        _craneLamp.LookAtFromPosition(_middle + lamp, _middle, Vector3.Up);
    }

    private void MoveCrane(float x)
    {
        float home = _crane.Position.X;
        _crane.Position = _crane.Position with { X = x };
        if (_winch != null)
            _winch.Position += new Vector3(x - home, 0f, 0f);
    }

    // Puts the camera on an arm's tool, facing the ship: as far from it as the ship's length asks for, or a little
    // higher or closer if the arm doesn't reach that far.
    private bool CarryCamera(Layout.CraneShot shot, float length)
    {
        var arm = _arms[shot.Arm];
        Vector3 toCamera = new Vector3(shot.From[0], shot.From[1], shot.From[2]).Normalized();
        Vector3 level = new Vector3(toCamera.X, 0f, toCamera.Z).Normalized();
        Vector3 spot = _middle + toCamera * (Mathf.Min(1.62f * length + 0.6f, 13.5f) + 0.75f);
        for (float up = 0f; up <= 3.2f; up += 0.2f)
        for (float closer = 0f; closer <= 3f; closer += 0.5f)
        {
            Vector3 head = spot - level * closer + Vector3.Up * up;
            if (!arm.Reach(head + Vector3.Down * 1.9f * _scale, Vector3.Up))
                continue;
            _eye = arm.FrontToward(_middle, head) + (_middle - head).Normalized() * 0.3f;
            return true;
        }
        return false;
    }

    // Where each arm but the camera's takes hold of the ship: the flattest place on top of its quarter of the hull.
    // In the yard's frame, for a ship that stands at `place`.
    private List<(int Arm, Vector3 At)> FindGrips(Node3D ship, float length, Transform3D place, int cameraArm)
    {
        const int Rows = 8;
        var hull = new MeshRaycaster(ship, Transform3D.Identity);
        var toShip = place.AffineInverse();
        var grips = new List<(int, Vector3)>();
        var top = new Vector3?[Rows, Rows];
        foreach (var (n, arm) in _arms)
        {
            if (n == cameraArm)
                continue;
            for (int i = 0; i < Rows; i++)
            for (int j = 0; j < Rows; j++)
            {
                Vector3 above = _crane.Position.X * _scale * Vector3.Right + Vector3.Up * 50f;
                Vector3 start = toShip * (above + new Vector3(arm.SideX * Along(i), 0f, arm.SideZ * Across(j)) * length);
                bool hit = hull.IntersectSegment(start, start + Vector3.Down * 100f, out var at, out var normal);
                top[i, j] = hit && normal.Y > 0.55f ? place * at : null;
            }
            Vector3? best = null;
            float least = float.MaxValue;
            for (int i = 0; i < Rows; i++)
            for (int j = 0; j < Rows; j++)
            {
                if (top[i, j] is not { } at)
                    continue;
                float uneven = Step(at, i - 1, j) + Step(at, i + 1, j) + Step(at, i, j - 1) + Step(at, i, j + 1);
                float cost = Mathf.Abs(Along(i) - 0.24f) + Mathf.Abs(Across(j) - 0.17f) + 0.5f * uneven;
                if (cost < least)
                    (best, least) = (at, cost);
            }
            if (best is { } grip)
                grips.Add((n, grip));
        }
        return grips;

        // In ship lengths, from the middle of the hull.
        static float Along(int i) => 0.08f + 0.05f * i;
        static float Across(int j) => 0.03f + 0.045f * j;

        // How far the hull rises or drops to the next place, or falls away.
        float Step(Vector3 at, int i, int j) =>
            i is >= 0 and < Rows && j is >= 0 and < Rows && top[i, j] is { } next
                ? Mathf.Min(Mathf.Abs(next.Y - at.Y) / length, 0.15f)
                : 0.1f;
    }

    // ---- light ---------------------------------------------------------------

    private void AddLights()
    {
        _sun = new DirectionalLight3D
        {
            LightColor = new Color(0.94f, 0.9f, 0.85f),
            LightEnergy = 1.6f,
            LightSpecular = 0.25f, // more burns white spots into the hulls
            LightAngularDistance = 0.5f,
            ShadowEnabled = true,
        };
        AddChild(_sun);
        _sun.LookAtFromPosition(ToSun, Vector3.Zero, Vector3.Up);
        var fill = new DirectionalLight3D
        {
            LightColor = new Color(0.56f, 0.63f, 0.72f),
            LightEnergy = 0.5f,
            LightSpecular = 0.3f,
        };
        AddChild(fill);
        fill.LookAtFromPosition(new Vector3(6f, 3f, -6f), Vector3.Zero, Vector3.Up);

        _craneLamp = new SpotLight3D
        {
            LightColor = new Color(0.914f, 0.922f, 0.918f),
            LightEnergy = 8f,
            LightSpecular = 0.1f,
            SpotRange = 40f,
            SpotAngle = 26f,
            SpotAngleAttenuation = 0.8f,
            ShadowEnabled = true,
            ShadowBlur = 1.5f,
        };
        AddChild(_craneLamp);
        foreach (var lamp in _layout.Lamps)
            AddChild(
                new SpotLight3D
                {
                    Position = At(lamp),
                    RotationDegrees = new Vector3(-90f, 0f, 0f),
                    LightColor = new Color(0.81f, 0.85f, 0.88f),
                    LightEnergy = 26f,
                    LightSpecular = 0.3f,
                    SpotRange = 70f * _scale,
                    SpotAngle = 55f,
                    SpotAngleAttenuation = 0.8f,
                }
            );
    }

    private static Godot.Environment MakeAir() =>
        new()
        {
            BackgroundMode = Godot.Environment.BGMode.Sky,
            AmbientLightSource = Godot.Environment.AmbientSource.Color,
            AmbientLightColor = new Color(0.62f, 0.7f, 0.78f),
            AmbientLightEnergy = 0.4f,
            AmbientLightSkyContribution = 0f,
            ReflectedLightSource = Godot.Environment.ReflectionSource.Sky,
            TonemapMode = Godot.Environment.ToneMapper.Aces,
            TonemapExposure = 1.2f,
            TonemapWhite = 6f,
            SsaoEnabled = true,
            SsaoRadius = 1.2f,
            SsaoIntensity = 2.5f,
            GlowEnabled = true,
            GlowIntensity = 0.22f,
        };

    // ---- the crane's arms ----------------------------------------------------

    // One arm: a shoulder on the crane, an elbow, and a wrist that carries the tool. Works in the crane's own frame,
    // which the model has Z up.
    private sealed class Arm
    {
        private const float Slack = 0.12f; // never quite stretched

        private readonly Node3D _hull;
        private readonly Node3D _crane;
        private readonly Node3D _upper;
        private readonly Node3D _fore;
        private readonly Node3D _tool;
        private readonly float _toolLength;

        public Arm(Node3D upper, Node3D hull)
        {
            _hull = hull;
            _crane = upper.GetParent<Node3D>();
            _upper = upper;
            _fore = upper.GetNode<Node3D>(upper.Name + " fore");
            _tool = _fore.GetNode<Node3D>(upper.Name + " tool");
            _toolLength = -GlbLoader.MeshLocalAabb(_tool).Position.Z;
        }

        // Which side of the crane it is on, in the yard's frame.
        public float SideX => Mathf.Sign(_upper.Position.X);
        public float SideZ => -Mathf.Sign(_upper.Position.Y);

        public void Rest() => (_upper.Basis, _fore.Basis, _tool.Basis) = (Basis.Identity, Basis.Identity, Basis.Identity);

        // Takes hold of a place on a ship, from above and a little from outside.
        public bool Hold(Vector3 at, float leastTilt)
        {
            for (float tilt = 0.6f; tilt >= leastTilt - 0.01f; tilt -= 0.1f)
                if (Reach(at + Vector3.Down * 0.04f, new Vector3(SideX * tilt, 1f, SideZ * tilt * 0.9f)))
                    return true;
            return false;
        }

        // Puts the tip of the tool at a place in the yard, with the tool standing off it in direction `off`.
        public bool Reach(Vector3 tip, Vector3 off)
        {
            Transform3D toCrane = (_hull.Transform * _crane.Transform).AffineInverse();
            Vector3 d = (toCrane.Basis * off).Normalized();
            Vector3 shoulder = _upper.Position;
            Vector3 e = _fore.Position;
            Vector3 w = _tool.Position;
            float upper = e.Length();
            float fore = w.Length();
            Vector3 wrist = toCrane * tip + d * _toolLength;
            Vector3 v = wrist - shoulder;
            float far = v.Length();
            if (far > upper + fore - Slack || far < Mathf.Abs(upper - fore) + Slack)
                return false;

            // Two sides of a triangle: the elbow bends out and a little up.
            float along = (upper * upper - fore * fore + far * far) / (2f * far);
            float bend = Mathf.Sqrt(Mathf.Max(upper * upper - along * along, 0f));
            Vector3 straight = v / far;
            var outward = new Vector3(SideX, -SideZ * 0.35f, 0.25f);
            Vector3 elbow = shoulder + straight * along + (outward - straight * outward.Dot(straight)).Normalized() * bend;

            Vector3 hinge0 = e.Cross(w);
            Vector3 hinge = (elbow - shoulder).Cross(wrist - elbow);
            Basis a = Frame(elbow - shoulder, hinge) * Frame(e, hinge0).Transposed();
            Basis b = Frame(wrist - elbow, hinge) * Frame(w, hinge0).Transposed();
            Basis c = Frame(-d, hinge) * Frame(Vector3.Forward, hinge0).Transposed();
            _upper.Basis = a;
            _fore.Basis = a.Transposed() * b;
            _tool.Basis = b.Transposed() * c;
            return true;
        }

        // Where a line from `from` to a place inside the tool meets its surface.
        public Vector3 FrontToward(Vector3 from, Vector3 inside)
        {
            var parent = _hull.Transform * _crane.Transform * _upper.Transform * _fore.Transform;
            var surface = new MeshRaycaster(_tool, parent);
            return surface.IntersectSegment(from, inside, out var at, out _)
                ? at
                : inside + (from - inside).Normalized() * 0.8f;
        }

        private static Basis Frame(Vector3 forward, Vector3 hinge)
        {
            forward = forward.Normalized();
            hinge = (hinge - forward * hinge.Dot(forward)).Normalized();
            return new Basis(forward, hinge, forward.Cross(hinge));
        }
    }

    // assets/hangar/<station model>.json. Metres.
    private sealed record Layout(
        string Crane,
        string Winch,
        Layout.CraneShot[] CraneShots,
        Layout.BayPlace Bay,
        Layout.BayShot[] BayShots,
        float[][] Lamps
    )
    {
        public static readonly JsonSerializerOptions Format = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        };

        // `Crane` is where the crane stands along its beam, `Arm` the one with the camera, `From` the direction it
        // looks at the ship from.
        public sealed record CraneShot(float Crane, int Arm, float[] From);

        // Where the bow of a big ship is, and how high it floats.
        public sealed record BayPlace(float Bow, float Height);

        public sealed record BayShot(string Name, float[] Eye);
    }
}
