using Godot;

namespace StellarAllegiance.Ui;

public enum ButtonVariant
{
    Primary, // a pale line around it: the one thing to do on this screen
    Secondary, // text; a light fill under the mouse
    Ghost, // the same in the captions' color, for what matters less
    Danger, // text in red: it takes something away
    Icon, // square, for a single symbol
}

// The system button. It draws itself, so that a key cap, the text and the fill sit where the design has them. It stays
// a real Button (hit test, focus, Disabled, Pressed) and plays the UI sounds.
//
// The script's _Draw paints ON TOP of the stock Button's own rendering, so the stock styleboxes are emptied and the
// stock label is hidden (transparent font colors).
public partial class FlatButton : Button
{
    private const float Pad = 14f;
    private const float Gap = 9f; // between key cap, symbol and text

    private ButtonVariant _variant = ButtonVariant.Secondary;
    private bool _selected;
    private string _keys = "";
    private int _textSize = DesignTokens.BodySize;
    private float _hover; // 0..1, eased

    // The footprint the caller asked for (CustomMinimumSize at _Ready); the text may only make it wider.
    private Vector2 _floor;
    private bool _sized;

    public ButtonVariant Variant
    {
        get => _variant;
        set => Change(ref _variant, value);
    }

    // The current tab, or a filter that is on.
    public bool Selected
    {
        get => _selected;
        set => Change(ref _selected, value);
    }

    // The key that does the same, as a cap before the text. "" for none.
    public string Keys
    {
        get => _keys;
        set => Change(ref _keys, value);
    }

    public int TextSize
    {
        get => _textSize;
        set => Change(ref _textSize, value);
    }

    // Another text color, such as a team's.
    public Color? AccentOverride;

    // What a press sounds like, when it is not what the variant says.
    public SfxManager.SfxId? PressSound;

    // A drawn symbol (UiIcons) in place of, or before, the text.
    public Texture2D? Symbol;

    // Button.get_minimum_size() is native, measures the theme's font and bypasses a C# _GetMinimumSize override, so
    // the width goes through CustomMinimumSize whenever the text changes.
    public new string Text
    {
        get => base.Text;
        set
        {
            if (base.Text == value)
                return;
            base.Text = value;
            Fit();
        }
    }

    private void Change<T>(ref T field, T value)
    {
        if (Equals(field, value))
            return;
        field = value;
        Fit();
        QueueRedraw();
    }

    public override void _Ready()
    {
        UiFonts.EnsureLoaded();
        foreach (string s in new[] { "normal", "hover", "pressed", "focus", "disabled" })
            AddThemeStyleboxOverride(s, new StyleBoxEmpty());
        UiKit.BlankStockLabel(this);
        Pressed += () =>
            SfxManager.Instance?.PlayUi(
                PressSound ?? (_variant == ButtonVariant.Primary ? SfxManager.SfxId.UiAccept : SfxManager.SfxId.UiClick)
            );
        MouseEntered += () =>
        {
            if (!Disabled)
                SfxManager.Instance?.PlayUi(SfxManager.SfxId.UiHover);
        };
        FocusEntered += QueueRedraw;
        FocusExited += QueueRedraw;
        _floor = CustomMinimumSize;
        _sized = true;
        Fit();
    }

    private Font Face => _variant == ButtonVariant.Primary ? UiFonts.Medium : UiFonts.Regular;

    private float ContentWidth()
    {
        float w = 0f;
        if (_keys.Length > 0)
            w += UiDraw.KeyCapWidth(_keys) + Gap;
        if (Symbol != null)
            w += _textSize + Gap;
        if (!string.IsNullOrEmpty(base.Text))
            w += Face.GetStringSize(base.Text, HorizontalAlignment.Left, -1, _textSize).X + Gap;
        return Mathf.Max(0f, w - Gap);
    }

    private void Fit()
    {
        if (!_sized)
            return;
        float pad = _variant == ButtonVariant.Icon ? 4f : Pad;
        CustomMinimumSize = new Vector2(Mathf.Max(_floor.X, Mathf.Ceil(ContentWidth()) + pad * 2f), _floor.Y);
    }

    public override void _Process(double delta)
    {
        float target = !Disabled && IsHovered() ? 1f : 0f;
        float next = Mathf.MoveToward(_hover, target, (float)delta * 8f);
        if (Mathf.IsEqualApprox(next, _hover))
            return;
        _hover = next;
        QueueRedraw();
    }

    public override void _Draw()
    {
        var rect = new Rect2(Vector2.Zero, Size);
        bool primary = _variant == ButtonVariant.Primary;
        Color text = _variant switch
        {
            ButtonVariant.Primary => DesignTokens.TextHi,
            ButtonVariant.Danger => DesignTokens.Danger,
            ButtonVariant.Ghost => DesignTokens.Text2,
            _ => DesignTokens.TextIdle,
        };
        text = AccentOverride ?? text;

        float fill = primary ? Mathf.Lerp(0.13f, 0.24f, _hover) : 0.10f * _hover;
        if (_selected)
            fill = Mathf.Max(fill, DesignTokens.Selected.A);
        if (Disabled)
        {
            fill = primary ? 0.04f : 0f;
            text = DesignTokens.TextDim;
        }
        else if (_selected || _hover > 0f)
        {
            text = text.Lerp(Colors.White, (_selected ? 1f : _hover) * (AccentOverride == null ? 1f : 0.3f));
        }

        Color wash = _variant == ButtonVariant.Danger ? DesignTokens.Danger : DesignTokens.TextHi;
        if (fill > 0f)
            DrawRect(rect, new Color(wash, fill));
        if (primary)
            UiDraw.Frame(this, rect, new Color(wash, Disabled ? 0.18f : 0.60f));
        if (HasFocus(true))
            UiDraw.Frame(this, rect.Grow(2f), Colors.White, 1.5f);

        DrawContent(text, primary && !Disabled);
    }

    private void DrawContent(Color color, bool solidKey)
    {
        float width = ContentWidth();
        float x = Alignment switch
        {
            HorizontalAlignment.Left => Pad,
            HorizontalAlignment.Right => Size.X - width - Pad,
            _ => (Size.X - width) * 0.5f,
        };
        float middle = Size.Y * 0.5f;
        if (_keys.Length > 0)
            x += UiDraw.KeyCap(this, new Vector2(x, middle), _keys, solidKey, Disabled ? 0.5f : 1f) + Gap;
        if (Symbol != null)
        {
            UiIcons.Draw(this, Symbol, new Vector2(x + _textSize * 0.5f, middle), _textSize, color);
            x += _textSize + Gap;
        }
        if (!string.IsNullOrEmpty(base.Text))
            UiDraw.TextMiddle(this, new Vector2(x, middle), base.Text, color, _textSize, Face);
    }
}
