using System;
using Godot;

namespace StellarAllegiance.Ui;

// ── THE SLIDE-IN PANEL ───────────────────────────────────────────────────────
// Everything that comes up over the running game does it as one of these: the investments, the team, the state of the
// game, the key card and the escape menu. Text on a soft dark fade that slides in from its side while the game runs on.
//
// There is one at a time: opening another closes the one before. Its own key or Esc closes it. The mouse is free while it
// is open and the ship keeps answering the keyboard. A click on the game takes the mouse back to flying and leaves the
// panel up, to steer and read at once.
public abstract partial class SidePanel : Control
{
    protected const int Edge = 40;
    private const float SlideSeconds = 0.5f;

    private static SidePanel? _current;

    private readonly Control _slide = new() { MouseFilter = MouseFilterEnum.Ignore };
    private readonly Control _fade = new() { MouseFilter = MouseFilterEnum.Ignore };
    private float _in; // 0 = off the screen, 1 = in place
    private bool _closing;

    // Whether closing it takes the mouse back to flying: it did fly the ship before.
    protected bool GiveMouseBack { get; set; }

    // What the panel holds, from top to bottom.
    protected VBoxContainer Body { get; } = new();

    protected abstract bool AtLeft { get; }
    protected abstract float Wide { get; }
    protected virtual float Top => 92f;

    // How much stays free below, for the gauges in the corner.
    protected virtual float Bottom => 250f;

    // How dark the shade behind the text is, and over how many pixels it runs out into the game.
    protected virtual float Darkness => 0.9f;
    protected virtual float Soft => 130f;

    // The key that opens and closes it.
    protected abstract string OwnKey { get; }

    public static bool Shown => _current != null;

    public static bool Showing<T>()
        where T : SidePanel => _current is T;

    // What stands at the left edge of the screen makes way.
    public static bool CoversLeft => _current is { AtLeft: true };

    // The mouse is on the panel, so a click or a turn of the wheel is not for the game behind it.
    public static bool HasMouse =>
        _current is { } p
        && Input.MouseMode == Input.MouseModeEnum.Visible
        && p.Body.GetGlobalRect().Grow(Edge * 0.5f).HasPoint(p.GetGlobalMousePosition());

    public static void Toggle<T>(Node host, Func<T> make)
        where T : SidePanel
    {
        if (_current is T)
            Dismiss();
        else
            Open(host, make());
    }

    protected static void Open(Node host, SidePanel panel)
    {
        // The next one takes over what the mouse has to go back to.
        bool captured = Input.MouseMode == Input.MouseModeEnum.Captured || _current is { GiveMouseBack: true };
        _current?.Close(handOver: true);
        _current = panel;
        panel.GiveMouseBack |= captured;
        Input.MouseMode = Input.MouseModeEnum.Visible;
        host.AddChild(panel);
        SfxManager.Instance?.PlayUi(SfxManager.SfxId.MenuOpen);
    }

    public static void Dismiss() => _current?.Close(handOver: false);

    public override void _Ready()
    {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect); // with offsets: built by code
        MouseFilter = MouseFilterEnum.Ignore;
        // Over the marks in flight, see TargetMarkers. Not among the modals: there the one opened last is on top.
        ZIndex = ModalHost.Holds(this) ? 0 : 2;
        UiTheme.Apply(this);
        UiFonts.EnsureLoaded();
        _slide.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(_slide);

        _fade.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _fade.Draw += DrawFade;
        _slide.AddChild(_fade);
        Body.MouseFilter = MouseFilterEnum.Stop;
        Body.AddThemeConstantOverride("separation", 10);
        _slide.AddChild(Body);
        Place();
        Resized += Place;
        Build();
        Animate(0f);
    }

    public override void _ExitTree()
    {
        if (_current == this)
            _current = null;
    }

    protected abstract void Build();

    // Again after a change of Wide.
    protected void Place()
    {
        Body.SetAnchorsAndOffsetsPreset(AtLeft ? LayoutPreset.LeftWide : LayoutPreset.RightWide);
        float inner = Edge + Wide;
        (Body.OffsetLeft, Body.OffsetRight) = AtLeft ? (Edge, inner) : (-inner, (float)-Edge);
        (Body.OffsetTop, Body.OffsetBottom) = (Top, -Bottom);
        _fade.QueueRedraw();
    }

    // The title with the panel's key, and what else belongs in that line.
    protected HBoxContainer AddHead(string title)
    {
        var head = new HBoxContainer { CustomMinimumSize = new Vector2(0, 40) };
        head.AddThemeConstantOverride("separation", 12);
        head.AddChild(UiKit.MakeLabel(title, UiKit.TextStyle.Hero));
        if ((OwnKey.Length > 0 ? InputBindings.Labels(OwnKey) : ["Esc"]) is [var key, ..])
            head.AddChild(new KeyHint(key));
        head.AddChild(new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill, MouseFilter = MouseFilterEnum.Ignore });
        Body.AddChild(head);
        return head;
    }

    public override void _Process(double delta) => Animate((float)delta);

    private void Animate(float delta)
    {
        _in = Mathf.MoveToward(_in, _closing ? 0f : 1f, delta / SlideSeconds);
        if (_closing && _in <= 0f)
        {
            QueueFree();
            return;
        }
        float eased = 1f - Mathf.Pow(1f - _in, 3f);
        _slide.Position = new Vector2((1f - eased) * (Edge + Wide) * (AtLeft ? -1f : 1f), 0f);
        _slide.Modulate = UiKit.Tint(eased);
    }

    // _Input, before the game and the screens behind.
    public override void _Input(InputEvent @event)
    {
        if (_closing || _current != this || SettingsDialog.Active || Chat.Capturing || InputGate.Typing(this))
            return;
        if (
            @event is InputEventKey { Pressed: true, Echo: false, Keycode: Key.Escape }
            || (OwnKey.Length > 0 && @event.IsActionPressed(OwnKey))
        )
        {
            Dismiss();
            GetViewport().SetInputAsHandled();
        }
    }

    private void Close(bool handOver)
    {
        if (_closing)
            return;
        _closing = true;
        if (_current == this)
            _current = null;
        Body.MouseFilter = MouseFilterEnum.Ignore;
        if (handOver)
            return;
        SfxManager.Instance?.PlayUi(SfxManager.SfxId.MenuClose);
        if (GiveMouseBack && Hud.Flying && InputGate.FlightInputFree)
            Input.MouseMode = Input.MouseModeEnum.Captured;
    }

    // Runs out toward the middle of the screen, and below the panel so that the gauges in the corner stay in sight.
    private void DrawFade()
    {
        const float below = 50f;
        Vector2 size = _fade.Size;
        float inner = Edge + Wide + 16f;
        float solid = Bottom > below * 1.5f ? size.Y - Bottom + 10f : size.Y;
        var dark = new Color(DesignTokens.Void, Darkness);
        var none = new Color(DesignTokens.Void, 0f);
        Patch(0f, inner, 0f, solid, dark, dark, dark, dark);
        Patch(inner, inner + Soft, 0f, solid, dark, none, none, dark);
        if (solid >= size.Y)
            return;
        Patch(0f, inner, solid, solid + below, dark, dark, none, none);
        Patch(inner, inner + Soft, solid, solid + below, dark, none, none, none);

        // Colors clockwise from the corner at the screen's edge and the top.
        void Patch(float x0, float x1, float y0, float y1, Color a, Color b, Color c, Color d)
        {
            if (!AtLeft)
                (x0, x1) = (size.X - x0, size.X - x1);
            // The last corner is the one between c and a, so the triangles meet along the diagonal from there.
            _fade.DrawPolygon([new(x0, y0), new(x1, y0), new(x1, y1), new(x0, y1)], [a, b, c, d]);
        }
    }
}
