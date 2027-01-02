using System;
using System.Linq;
using Godot;

namespace StellarAllegiance.Ui;

// ── LISTS ────────────────────────────────────────────────────────────────────
// A list is a column of ListRows under a row of SortHeaders; there is no frame around it.

// One row: a thin line above, a light fill under the mouse and while chosen. Hosts one child, usually an HBox whose
// cells share the columns' stretch ratios. Click, Enter or Space picks it, a double click opens it.
public partial class ListRow : MarginContainer
{
    public const int Side = 12;

    private bool _selected;
    private bool _hover;

    public bool Line = true;

    // Rows that only show something don't react to the mouse.
    public bool Pickable = true;

    // Off where the whole screen moves the choice with the arrow keys.
    public bool TakesFocus = true;

    public event Action? Picked;
    public event Action? Opened;

    // The mouse came onto the row, or left it.
    public event Action<bool>? Pointed;

    public bool Selected
    {
        get => _selected;
        set
        {
            if (_selected == value)
                return;
            _selected = value;
            QueueRedraw();
        }
    }

    public override void _Ready()
    {
        AddThemeConstantOverride("margin_left", Side);
        AddThemeConstantOverride("margin_right", Side);
        if (Pickable)
        {
            FocusMode = TakesFocus ? FocusModeEnum.All : FocusModeEnum.None;
            MouseEntered += () => SetHover(true);
            MouseExited += () => SetHover(false);
            FocusEntered += QueueRedraw;
            FocusExited += QueueRedraw;
        }
        else
        {
            MouseFilter = MouseFilterEnum.Pass;
        }
        Resized += QueueRedraw;
    }

    private void SetHover(bool on)
    {
        _hover = on;
        if (on)
            SfxManager.Instance?.PlayUi(SfxManager.SfxId.UiHover);
        QueueRedraw();
        Pointed?.Invoke(on);
    }

    public override void _Draw()
    {
        var r = new Rect2(Vector2.Zero, Size);
        UiDraw.Row(this, r, _selected, _hover, Line);
        if (Pickable && HasFocus(true))
            UiDraw.Frame(this, r, Colors.White, 1.5f);
    }

    public override void _GuiInput(InputEvent @event)
    {
        if (!Pickable)
            return;
        if (@event is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true } click)
        {
            Pick();
            if (click.DoubleClick)
                Opened?.Invoke();
            AcceptEvent();
        }
        else if (@event.IsActionPressed("ui_accept") && !@event.IsEcho())
        {
            if (_selected)
                Opened?.Invoke();
            else
                Pick();
            AcceptEvent();
        }
    }

    private void Pick()
    {
        if (Picked is null)
            return;
        SfxManager.Instance?.PlayUi(SfxManager.SfxId.UiClick);
        Picked?.Invoke();
    }
}

// A key beside what it does, or two that belong together, such as Q and E for the previous and next page.
public sealed partial class KeyHint(params string[] keys) : Control
{
    private const float Gap = 6f;

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        CustomMinimumSize = new Vector2(keys.Sum(UiDraw.KeyCapWidth) + Gap * (keys.Length - 1), 24f);
    }

    public override void _Draw()
    {
        float x = 0f;
        foreach (string key in keys)
            x += UiDraw.KeyCap(this, new Vector2(x, Size.Y * 0.5f), key) + Gap;
    }
}

// A small round mark before a value, for good, uncertain and bad.
public sealed partial class Dot : Control
{
    private Color _color;

    public Dot(Color color = default)
    {
        _color = color;
        CustomMinimumSize = new Vector2(6, 6);
        SizeFlagsVertical = SizeFlags.ShrinkCenter;
        MouseFilter = MouseFilterEnum.Ignore;
    }

    public Color Color
    {
        set
        {
            if (value == _color)
                return;
            _color = value;
            QueueRedraw();
        }
    }

    public override void _Draw() => DrawCircle(Size / 2f, 3f, _color, true, -1f, true);
}

// A column's head. The column the list is sorted by is amber, with an arrow for the direction.
public partial class SortHeader : Control
{
    private const float Height = 40f;

    private string _title = "";
    private bool _active;
    private bool _descending;
    private bool _hover;

    public event Action? Pressed;

    public static SortHeader Create(string title, float ratio, Action onPressed)
    {
        var h = new SortHeader
        {
            _title = title,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsStretchRatio = ratio,
            CustomMinimumSize = new Vector2(0, Height),
        };
        h.Pressed += onPressed;
        return h;
    }

    public void Set(bool active, bool descending)
    {
        _active = active;
        _descending = descending;
        QueueRedraw();
    }

    public override void _Ready()
    {
        MouseEntered += () => SetHover(true);
        MouseExited += () => SetHover(false);
    }

    private void SetHover(bool on)
    {
        _hover = on;
        if (on)
            SfxManager.Instance?.PlayUi(SfxManager.SfxId.UiHover);
        QueueRedraw();
    }

    public override void _Draw()
    {
        Color color =
            _active ? DesignTokens.Warn
            : _hover ? DesignTokens.TextHi
            : DesignTokens.Text2;
        float middle = Size.Y * 0.5f;
        float x = UiDraw.TextMiddle(this, new Vector2(0, middle), _title, color, DesignTokens.LabelSize);
        if (_active)
            UiIcons.Draw(this, _descending ? UiIcons.Down : UiIcons.Up, new Vector2(x + 11f, middle), 12f, color);
    }

    public override void _GuiInput(InputEvent @event)
    {
        if (@event is not InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true })
            return;
        SfxManager.Instance?.PlayUi(SfxManager.SfxId.UiClick);
        Pressed?.Invoke();
        AcceptEvent();
    }
}

// A field to search a list with.
public partial class SearchField : HBoxContainer
{
    private readonly LineEdit _input = new() { SizeFlagsHorizontal = SizeFlags.ExpandFill, ClearButtonEnabled = false };

    public string Hint = "";

    public event Action<string>? Changed;

    public string Text => _input.Text;

    public void Clear()
    {
        _input.Clear();
        Changed?.Invoke("");
    }

    public override void _Ready()
    {
        AddThemeConstantOverride("separation", 10);
        AddChild(UiIcons.Make(UiIcons.Search, 15, DesignTokens.Text2));
        foreach (string s in new[] { "normal", "focus" })
            _input.AddThemeStyleboxOverride(s, new StyleBoxEmpty());
        _input.PlaceholderText = Hint;
        _input.TextChanged += t => Changed?.Invoke(t);
        _input.TextSubmitted += _ => Release();
        _input.FocusEntered += QueueRedraw;
        _input.FocusExited += QueueRedraw;
        CustomMinimumSize = new Vector2(CustomMinimumSize.X, 44);
        AddChild(_input);
    }

    public void Focus() => _input.GrabFocus();

    // Give the keyboard back to the screen.
    public void Release() => _input.ReleaseFocus();

    public override void _Draw() =>
        DrawRect(new Rect2(0, Size.Y - 1, Size.X, 1), _input.HasFocus() ? DesignTokens.TextHi : DesignTokens.BorderMid);
}

// One of a few values, with an arrow on each side and a short dash per value under it:  ‹  Full  ›
public partial class Choice : HBoxContainer
{
    private const float DashWidth = 14f;
    private const float DashGap = 3f;

    private string[] _options = [];
    private Control _face = null!;

    public Action<int>? OnSelect;

    public int Index { get; private set; }

    public static Choice Create(string[] options, int selected, Action<int>? onSelect, float width = 170f)
    {
        var c = new Choice { _options = options, Index = Mathf.Clamp(selected, 0, options.Length - 1) };
        c.AddThemeConstantOverride("separation", 0);
        c._face = new Control
        {
            CustomMinimumSize = new Vector2(width, 44),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Pass,
        };
        c._face.Draw += c.DrawFace;
        c.AddChild(c.Arrow(UiIcons.Left, -1));
        c.AddChild(c._face);
        c.AddChild(c.Arrow(UiIcons.Right, 1));
        c.OnSelect = onSelect;
        return c;
    }

    private FlatButton Arrow(Texture2D icon, int step)
    {
        var b = new FlatButton
        {
            Variant = ButtonVariant.Icon,
            Symbol = icon,
            CustomMinimumSize = new Vector2(44, 44),
        };
        b.FocusMode = FocusModeEnum.None;
        b.Pressed += () => Step(step);
        return b;
    }

    // The next or previous one, around the end.
    public void Step(int step) =>
        Select(Index < 0 ? (step > 0 ? 0 : _options.Length - 1) : (Index + step + _options.Length) % _options.Length);

    // Show another value without choosing it; -1 for none of the options.
    public void Show(int index)
    {
        Index = Mathf.Clamp(index, -1, _options.Length - 1);
        _face.QueueRedraw();
    }

    // As if it had been clicked.
    public void Select(int index)
    {
        Index = Mathf.Clamp(index, 0, _options.Length - 1);
        _face.QueueRedraw();
        OnSelect?.Invoke(Index);
    }

    private void DrawFace()
    {
        string text = Index < 0 ? "Custom" : _options[Index];
        float width = UiFonts.Medium.GetStringSize(text, HorizontalAlignment.Left, -1, DesignTokens.BodySize).X;
        float middle = _face.Size.X * 0.5f;
        UiDraw.TextMiddle(
            _face,
            new Vector2(middle - width * 0.5f, _face.Size.Y * 0.5f - 4f),
            text,
            DesignTokens.TextHi,
            DesignTokens.BodySize,
            UiFonts.Medium
        );
        float dash = Mathf.Min(DashWidth, (_face.Size.X + DashGap) / _options.Length - DashGap);
        float x = middle - (_options.Length * (dash + DashGap) - DashGap) * 0.5f;
        for (int i = 0; i < _options.Length; i++)
            _face.DrawRect(
                new Rect2(Mathf.Round(x + i * (dash + DashGap)), _face.Size.Y - 10f, dash, 2f),
                i == Index ? DesignTokens.TextHi : DesignTokens.GaugeTrack
            );
    }
}
