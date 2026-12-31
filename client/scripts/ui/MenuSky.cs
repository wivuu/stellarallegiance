using System;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;

namespace StellarAllegiance.Ui;

// Behind the main menu and the match lobby: the view turns slowly past the stars, and one nebula after the other fades in
// and out. The gas is made like a sector's sky (NebulaBaker), only while the screen shows. A graphics card that can't
// leaves the stars.
public sealed partial class MenuSky : ColorRect
{
    private const double ShowSeconds = 50; // each of them, one change included
    private const double ChangeSeconds = 12;
    private const double AppearSeconds = 4; // the first one, and any that turns sharp
    private const float DegreesPerSecond = 0.25f;
    private const float ViewDegrees = 75f; // from top to bottom, as in flight
    private const int SharpestSize = 512; // all of them stay in graphics memory, and the text hides the rest

    // `At` is where its cloud stands halfway through, from -1 to 1 to the right and up.
    private readonly record struct Nebula(
        NebulaStyle Style,
        ulong Seed,
        Color ColorA,
        Color ColorB,
        float Strength,
        float Size,
        Vector2 At
    );

    // Styles, seeds and colors of sectors on the maps.
    private static readonly Nebula[] Nebulas =
    [
        // The Cradle (The Orrery)
        new(NebulaStyle.Emission, 4, new(0.72f, 0.26f, 0.52f), new(0.22f, 0.40f, 0.82f), 0.09f, 1.5f, new(-0.14f, 0.16f)),
        // Shoalhaven (Fathomless)
        new(NebulaStyle.Emission, 16, new(0.10f, 0.44f, 0.62f), new(0.12f, 0.30f, 0.60f), 0.12f, 1.4f, new(-0.17f, -0.18f)),
        // Harvest Gate (Perennial)
        new(NebulaStyle.Emission, 21, new(0.62f, 0.38f, 0.16f), new(0.46f, 0.18f, 0.34f), 0.11f, 1.4f, new(-0.05f, -0.18f)),
        // Vernal Gate (Perennial)
        new(NebulaStyle.Emission, 7, new(0.20f, 0.46f, 0.52f), new(0.52f, 0.34f, 0.60f), 0.11f, 1.4f, new(-0.05f, 0.1f)),
        // Emberwood (Perennial)
        new(NebulaStyle.DarkCloud, 35, new(0.62f, 0.30f, 0.12f), new(0.44f, 0.14f, 0.10f), 0.12f, 1f, new(0.1f, 0f)),
        // Midnight Trench (Fathomless)
        new(NebulaStyle.Emission, 50, new(0.06f, 0.52f, 0.56f), new(0.34f, 0.12f, 0.62f), 0.10f, 1.2f, new(-0.14f, 0.17f)),
    ];

    // One of the shader's two skies.
    private sealed class Slot(string name)
    {
        public readonly StringName Low = $"low_{name}";
        public readonly StringName Full = $"full_{name}";
        public readonly StringName Show = $"show_{name}";
        public readonly StringName Place = $"place_{name}";
        public NebulaBaker.Sky? Sky;
        public float Strength;
        public double There; // 0 to 1
        public double Sharp;
        public bool HasLow;
        public bool HasFull;
    }

    private static readonly StringName Turn = "turn";
    private static readonly StringName HalfView = "half_view";
    private static readonly StringName Right = "right";

    private readonly ShaderMaterial _material = new() { Shader = new Shader { Code = NebulaShaders.Menu } };
    private NebulaBaker? _baker;
    private Slot _now = new("a");
    private Slot _next = new("b");
    private double _age; // of the one in _now, since there was something to see

    // Kept from screen to screen, so that the lobby goes on with the menu's nebula.
    private static int _index = (int)(GD.Randi() % (uint)Nebulas.Length); // the one in _now
    private static double _turned; // seconds

    // Starts with this one instead of a random one, for a picture of it.
    public int First
    {
        init => _index = value % Nebulas.Length;
    }

    // Darker at the right as well, for a screen with text on both sides.
    public bool TextAtRight
    {
        init => _material.SetShaderParameter(Right, value ? 0.45f : 1f);
    }

    public MenuSky()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        Color = DesignTokens.Void;
        Material = _material;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
    }

    public override void _Ready()
    {
        Resized += FitView;
        VisibilityChanged += OnVisibility;
        FitView();
        OnVisibility();
    }

    public override void _ExitTree() => Stop();

    private void FitView()
    {
        float up = Mathf.Tan(Mathf.DegToRad(ViewDegrees * 0.5f));
        _material.SetShaderParameter(HalfView, new Vector2(up * Size.X / Mathf.Max(Size.Y, 1f), up));
    }

    private void OnVisibility()
    {
        if (!IsVisibleInTree())
            Stop();
        else if (_baker is null)
            Start();
    }

    private void Start()
    {
        _baker = new NebulaBaker(Math.Min(Starscape.FullSizeFor(UserPrefs.NebulaDetail), SharpestSize));
        _age = 0;
        Fill(_now, _index, _turned);
        Fill(_next, (_index + 1) % Nebulas.Length, _turned + ShowSeconds - ChangeSeconds);
    }

    // The menu is gone, and with it the graphics memory.
    private void Stop()
    {
        if (_baker is null)
            return;
        Empty(_now);
        Empty(_next);
        _baker.Dispose();
        _baker = null;
    }

    public override void _Process(double delta)
    {
        if (_baker is null)
            return;
        _turned += delta;
        _material.SetShaderParameter(Turn, TurnAt(_turned));
        _baker.Tick(delta);

        if (_now.Sky is { LowReady: true })
            _age += delta;
        double changing = _next.Sky is { FullReady: true } ? (_age - (ShowSeconds - ChangeSeconds)) / ChangeSeconds : 0;
        if (changing <= 0)
            _age = Math.Min(_age, ShowSeconds - ChangeSeconds); // the next one isn't ready
        Paint(_now, Math.Min(_age / AppearSeconds, 1) - Math.Clamp(changing, 0, 1), delta);
        Paint(_next, Math.Clamp(changing, 0, 1), delta);
        if (changing < 1)
            return;

        (_now, _next) = (_next, _now);
        _index = (_index + 1) % Nebulas.Length;
        _age = ChangeSeconds;
        Fill(_next, (_index + 1) % Nebulas.Length, _turned + ShowSeconds - 2 * ChangeSeconds);
    }

    // The view turns around an axis that leans a little, so that nothing moves along a straight line.
    private static Basis TurnAt(double seconds) =>
        new(new Vector3(0.18f, 1f, 0.08f).Normalized(), Mathf.DegToRad((float)(-seconds * DegreesPerSecond)));

    // Puts a sky into a slot that shows nothing; it starts to appear at `from`.
    private void Fill(Slot slot, int index, double from)
    {
        Empty(slot);
        var n = Nebulas[index];
        var look = new NebulaLook(n.Style, n.Seed, n.ColorA, n.ColorB, Vector3.Back, Vector3.Forward, n.Size);
        slot.Sky = slot == _now ? _baker!.Show(look) : _baker!.Find(look);
        slot.Strength = n.Strength;

        // Its main cloud lies straight ahead in its own sky (Vector3.Forward).
        float up = Mathf.Tan(Mathf.DegToRad(ViewDegrees * 0.5f));
        var cloud = TurnAt(from + ShowSeconds * 0.5) * new Vector3(n.At.X * up * 16f / 9f, n.At.Y * up, -1f).Normalized();
        var place = new Basis(new Quaternion(cloud, Vector3.Forward));
        _material.SetShaderParameter(slot.Place, place);
    }

    private void Empty(Slot slot)
    {
        slot.Sky = null;
        slot.There = slot.Sharp = 0;
        slot.HasLow = slot.HasFull = false;
        _material.SetShaderParameter(slot.Show, Vector3.Zero);
        _material.SetShaderParameter(slot.Low, default(Variant));
        _material.SetShaderParameter(slot.Full, default(Variant));
    }

    private void Paint(Slot slot, double there, double delta)
    {
        if (slot.Sky is not { LowReady: true } sky)
            return;
        if (!slot.HasLow)
            _material.SetShaderParameter(slot.Low, sky.Low.Texture);
        slot.HasLow = true;
        if (sky.FullReady)
        {
            if (!slot.HasFull)
                _material.SetShaderParameter(slot.Full, sky.Full!.Texture);
            // Not seen yet: sharp from the start.
            slot.Sharp = slot.There <= 0 ? 1 : Math.Min(slot.Sharp + delta / AppearSeconds, 1);
            slot.HasFull = true;
        }
        slot.There = there;
        _material.SetShaderParameter(slot.Show, new Vector3(Ease(there), Ease(slot.Sharp), slot.Strength));
    }

    private static float Ease(double x) => Mathf.SmoothStep(0f, 1f, (float)x);
}
