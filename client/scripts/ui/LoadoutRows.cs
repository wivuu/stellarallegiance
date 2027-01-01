using System;
using Godot;

namespace StellarAllegiance.Ui;

// ── HANGAR ROWS ──────────────────────────────────────────────────────────────
// The rows of the hangar's lists. They leave the keyboard alone: Enter opens the chat there.

// A slot of the ship with what is in it, a part that fits there, or a crew station: a picture, the name, a line below, and
// a word on the right.
public sealed partial class PartRow : ListRow
{
    private static readonly Vector2 PictureSize = new(62, 42);

    // `pictured` keeps the names in line where some rows have a picture and others have none. `wide` gives the line below the
    // whole width, with the word on the right beside the name only.
    public PartRow(
        string name,
        string line,
        string right = "",
        Color? rightColor = null,
        bool pictured = false,
        string? picture = null,
        bool dim = false,
        bool wide = false
    )
    {
        TakesFocus = false;
        CustomMinimumSize = new Vector2(0, pictured ? 50 : 46);
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 12);
        AddChild(row);
        if (pictured)
        {
            Control face = picture is null ? new Control { MouseFilter = MouseFilterEnum.Ignore } : new PartPicture(picture);
            face.CustomMinimumSize = PictureSize;
            face.SizeFlagsVertical = SizeFlags.ShrinkCenter;
            row.AddChild(face);
        }
        var words = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        words.AddThemeConstantOverride("separation", -1);
        Label title = Clipped(UiKit.MakeLabel(name, UiKit.TextStyle.Name, dim ? DesignTokens.Text2 : null));
        title.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        var top = new HBoxContainer();
        top.AddThemeConstantOverride("separation", 12);
        top.AddChild(title);
        words.AddChild(top);
        if (line.Length > 0)
            words.AddChild(Clipped(UiKit.MakeLabel(line, UiKit.TextStyle.Caption)));
        row.AddChild(words);
        if (right.Length > 0)
            (wide ? top : row).AddChild(UiKit.MakeLabel(right, UiKit.TextStyle.Label, rightColor));
    }

    // Godot makes an empty one of every node class now and then.
    public PartRow()
        : this("", "") { }

    internal static Label Clipped(Label label)
    {
        label.ClipText = true;
        label.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        return label;
    }
}

// A ship to fly, in the carousel: its picture over its name, role and price, and the number key that picks it.
public sealed partial class ShipTile : ListRow
{
    private const float Width = 158f;
    private const float PictureHeight = 44f;

    private readonly Label _number = UiKit.MakeLabel("", UiKit.TextStyle.Label);
    private readonly Label _cost;

    public ShipTile(string name, string role, int cost, string? picture = null, string paint = "")
    {
        TakesFocus = false;
        Line = false;
        CustomMinimumSize = new Vector2(Width, 0);
        AddThemeConstantOverride("margin_top", 6);
        AddThemeConstantOverride("margin_bottom", 6);

        var col = new VBoxContainer();
        col.AddThemeConstantOverride("separation", -1);
        AddChild(col);
        Control face = picture is null
            ? new Control { MouseFilter = MouseFilterEnum.Ignore }
            : new PartPicture(picture, paint);
        face.CustomMinimumSize = new Vector2(0, PictureHeight);
        col.AddChild(face);
        Label title = PartRow.Clipped(UiKit.MakeLabel(name, UiKit.TextStyle.Name));
        title.HorizontalAlignment = HorizontalAlignment.Center;
        col.AddChild(title);
        var line = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        line.AddThemeConstantOverride("separation", 8);
        line.AddChild(UiKit.MakeLabel(role, UiKit.TextStyle.Caption));
        _cost = UiKit.MakeLabel(
            cost == 0 ? "Free" : Investments.Credits(cost),
            UiKit.TextStyle.Caption,
            DesignTokens.TextHi
        );
        line.AddChild(_cost);
        col.AddChild(line);

        // Over the picture's corner.
        _number.SizeFlagsHorizontal = SizeFlags.ShrinkBegin;
        _number.SizeFlagsVertical = SizeFlags.ShrinkBegin;
        AddChild(_number);
    }

    public ShipTile()
        : this("", "", 0) { }

    // 1 to 9, or 0 for none.
    public int Number
    {
        set => _number.Text = value == 0 ? "" : value.ToString();
    }

    // The side's credits don't cover it now.
    public bool TooDear
    {
        set => _cost.AddThemeColorOverride("font_color", value ? DesignTokens.Warn : DesignTokens.TextHi);
    }
}

// The ships to fly in a row between two arrows, which pick the one before and the one after. The row stands in the middle
// while it fits; a longer one glides so that the picked ship is in the middle, and the mouse wheel looks further along.
public sealed partial class ShipCarousel : HBoxContainer
{
    private const float GlideEase = 12f; // per second

    private readonly HBoxContainer _tiles = new()
    {
        Alignment = AlignmentMode.Center,
        SizeFlagsHorizontal = SizeFlags.ExpandFill,
    };
    private readonly ScrollContainer _strip = new()
    {
        SizeFlagsHorizontal = SizeFlags.ExpandFill,
        HorizontalScrollMode = ScrollContainer.ScrollMode.ShowNever,
        VerticalScrollMode = ScrollContainer.ScrollMode.Disabled,
    };
    private float _at;
    private float? _goal; // where the row glides to

    // -1 or 1: an arrow was pressed.
    public event Action<int>? Stepped;

    public ShipCarousel()
    {
        AddThemeConstantOverride("separation", 4);
        _tiles.AddThemeConstantOverride("separation", 4);
        _strip.AddChild(_tiles);
        AddChild(Arrow(UiIcons.Left, -1));
        AddChild(_strip);
        AddChild(Arrow(UiIcons.Right, 1));
        _strip.GuiInput += OnStripInput;
        _tiles.SortChildren += ShowSelected; // ships came or went, or the window has another size
    }

    public void Add(ShipTile tile) => _tiles.AddChild(tile);

    public void Clear()
    {
        foreach (Node tile in _tiles.GetChildren())
        {
            _tiles.RemoveChild(tile);
            tile.QueueFree();
        }
    }

    // Bring the picked ship to the middle.
    public void ShowSelected()
    {
        foreach (Node child in _tiles.GetChildren())
            if (child is ShipTile { Selected: true, Visible: true } tile)
                GlideTo(tile.Position.X + (tile.Size.X - _strip.Size.X) * 0.5f);
    }

    private void GlideTo(float x)
    {
        _at = _strip.ScrollHorizontal;
        _goal = Mathf.Clamp(x, 0f, Mathf.Max(0f, _tiles.Size.X - _strip.Size.X));
    }

    public override void _Process(double delta)
    {
        if (_goal is not { } goal)
            return;
        _at = Mathf.Lerp(_at, goal, 1f - Mathf.Exp(-GlideEase * (float)delta));
        if (Mathf.Abs(goal - _at) < 0.5f)
            (_at, _goal) = (goal, null);
        _strip.ScrollHorizontal = Mathf.RoundToInt(_at);
    }

    private void OnStripInput(InputEvent @event)
    {
        if (@event is not InputEventMouseButton { Pressed: true } wheel)
            return;
        int step = wheel.ButtonIndex switch
        {
            MouseButton.WheelUp or MouseButton.WheelLeft => -1,
            MouseButton.WheelDown or MouseButton.WheelRight => 1,
            _ => 0,
        };
        if (step == 0)
            return;
        GlideTo((_goal ?? _strip.ScrollHorizontal) + step * _strip.Size.X * 0.25f);
        _strip.AcceptEvent();
    }

    private FlatButton Arrow(Texture2D icon, int step)
    {
        FlatButton b = UiKit.MakeButton("", () => Stepped?.Invoke(step), ButtonVariant.Icon);
        b.Symbol = icon;
        b.CustomMinimumSize = new Vector2(44, 0);
        b.FocusMode = FocusModeEnum.None;
        return b;
    }
}

// A kind of supplies in the hold, with a button for one less and one more.
public sealed partial class CargoRow : ListRow
{
    private readonly Label _count = UiKit.MakeLabel("0", UiKit.TextStyle.Name);

    public readonly FlatButton Less = Step("−");
    public readonly FlatButton More = Step("+");

    public CargoRow(string name, string line)
    {
        TakesFocus = false;
        CustomMinimumSize = new Vector2(0, 46);
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 2);
        AddChild(row);
        var words = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
        };
        words.AddThemeConstantOverride("separation", -1);
        words.AddChild(PartRow.Clipped(UiKit.MakeLabel(name, UiKit.TextStyle.Name)));
        words.AddChild(PartRow.Clipped(UiKit.MakeLabel(line, UiKit.TextStyle.Caption)));
        row.AddChild(words);
        _count.CustomMinimumSize = new Vector2(24, 0);
        _count.HorizontalAlignment = HorizontalAlignment.Center;
        row.AddChild(Less);
        row.AddChild(_count);
        row.AddChild(More);
    }

    public CargoRow()
        : this("", "") { }

    public int Count
    {
        set
        {
            _count.Text = value.ToString();
            _count.AddThemeColorOverride("font_color", value > 0 ? DesignTokens.TextHi : DesignTokens.TextDim);
        }
    }

    private static FlatButton Step(string sign)
    {
        var b = UiKit.MakeButton(sign, null);
        b.CustomMinimumSize = new Vector2(36, 36);
        b.TextSize = DesignTokens.TitleSize;
        b.FocusMode = FocusModeEnum.None;
        b.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        return b;
    }
}

// One line of a ship's statistics: the name, a bar, the value. A white tick on the bar marks another value to compare with.
public sealed partial class StatLine : Control
{
    private const float NameWidth = 104f;
    private const float ValueWidth = 82f;
    private const float Thick = 4f;
    private const float TickHeight = 14f;

    private readonly string _name;
    private readonly Color _fill;
    private string _value = "";
    private float? _filled;
    private float? _tick;
    private bool _bad;

    public StatLine(string name, Color fill)
    {
        (_name, _fill) = (name, fill);
        CustomMinimumSize = new Vector2(0, 26);
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
        MouseFilter = MouseFilterEnum.Ignore;
        Resized += QueueRedraw;
    }

    public StatLine()
        : this("", DesignTokens.TextHi) { }

    // `filled` and `tick` are parts of the whole bar, null = no bar; `bad` turns bar and value red.
    public void Set(string value, float? filled, float? tick = null, bool bad = false)
    {
        (_value, _filled, _tick, _bad) = (value, filled, tick, bad);
        QueueRedraw();
    }

    public override void _Draw()
    {
        float middle = Size.Y * 0.5f;
        UiDraw.TextMiddle(this, new Vector2(0, middle), _name, DesignTokens.Text2, DesignTokens.LabelSize);
        var bar = new Rect2(NameWidth, middle - Thick * 0.5f, Mathf.Max(0f, Size.X - NameWidth - ValueWidth), Thick);
        if (_filled is { } filled)
        {
            DrawRect(bar, DesignTokens.GaugeTrack);
            DrawRect(
                bar with
                {
                    Size = new Vector2(bar.Size.X * Mathf.Clamp(filled, 0f, 1f), Thick),
                },
                _bad ? DesignTokens.Danger : _fill
            );
        }
        if (_tick is { } at)
            DrawRect(
                new Rect2(
                    Mathf.Round(bar.Position.X + bar.Size.X * Mathf.Clamp(at, 0f, 1f)) - 1f,
                    middle - TickHeight * 0.5f,
                    2f,
                    TickHeight
                ),
                Colors.White
            );
        float width = HudDraw.Width(_value, DesignTokens.DataSize);
        UiDraw.TextMiddle(
            this,
            new Vector2(Size.X - width, middle),
            _value,
            _bad ? DesignTokens.Danger : DesignTokens.TextHi,
            DesignTokens.DataSize
        );
    }
}
