using Godot;

namespace StellarAllegiance.Ui;

// A state: a small dot in its color, then the words. Pulses while something is going on (a missile lock, connecting).
public partial class StatusPill : PanelContainer
{
    public enum Kind
    {
        Ok,
        Warn,
        Danger,
        Data,
        Neutral,
        Accent, // still going on: connecting, building
    }

    private const float DotSize = 6f;

    private Label _label = null!;
    private Tween? _tween;
    private Color _color;

    public override void _Ready() => EnsureLabel();

    private void EnsureLabel()
    {
        if (_label != null)
            return;
        _label = UiKit.MakeLabel("", UiKit.TextStyle.Data);
        AddChild(_label);
    }

    private static Color ColorOf(Kind k) =>
        k switch
        {
            Kind.Ok => DesignTokens.Ok,
            Kind.Warn => DesignTokens.Warn,
            Kind.Danger => DesignTokens.Danger,
            Kind.Data => DesignTokens.TextHi,
            Kind.Accent => DesignTokens.Accent,
            _ => DesignTokens.Text2,
        };

    public void Configure(string text, Kind kind, bool pulse = false)
    {
        EnsureLabel();
        _color = ColorOf(kind);
        _label.Text = text;
        _label.AddThemeColorOverride("font_color", kind == Kind.Neutral ? DesignTokens.Text2 : DesignTokens.TextHi);
        _label.AddThemeFontSizeOverride("font_size", DesignTokens.LabelSize);
        AddThemeStyleboxOverride("panel", new StyleBoxEmpty { ContentMarginLeft = DotSize + 8f });
        QueueRedraw();

        _tween?.Kill();
        if (pulse)
        {
            _tween = CreateTween().SetLoops();
            _tween.TweenProperty(this, "modulate:a", 0.35f, 0.7);
            _tween.TweenProperty(this, "modulate:a", 1.0f, 0.7);
        }
        else
        {
            Modulate = Colors.White;
        }
    }

    public override void _Draw() =>
        DrawCircle(new Vector2(DotSize * 0.5f, Size.Y * 0.5f), DotSize * 0.5f, _color, antialiased: true);
}

// Something the player must read: a line in the color of its kind at the left, the headline, then what to do.
public partial class AlertBox : PanelContainer
{
    private Label _title = null!;
    private Label _sub = null!;

    public override void _Ready() => EnsureBuilt();

    private void EnsureBuilt()
    {
        if (_title != null)
            return;
        var col = new VBoxContainer();
        col.AddThemeConstantOverride("separation", 2);
        _title = UiKit.MakeLabel("", UiKit.TextStyle.Name);
        _sub = UiKit.MakeLabel("", UiKit.TextStyle.Label);
        _sub.AddThemeColorOverride("font_color", DesignTokens.Text2);
        _sub.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        col.AddChild(_title);
        col.AddChild(_sub);
        AddChild(col);
    }

    public void Configure(string title, string sub, StatusPill.Kind kind)
    {
        EnsureBuilt();
        Color c = kind switch
        {
            StatusPill.Kind.Ok => DesignTokens.Ok,
            StatusPill.Kind.Warn => DesignTokens.Warn,
            StatusPill.Kind.Danger => DesignTokens.Danger,
            StatusPill.Kind.Data => DesignTokens.Accent,
            _ => DesignTokens.Text2,
        };
        _title.Text = title;
        _title.AddThemeColorOverride("font_color", kind == StatusPill.Kind.Neutral ? DesignTokens.TextHi : c);
        _sub.Text = sub;
        _sub.Visible = !string.IsNullOrEmpty(sub);

        var sb = new StyleBoxFlat
        {
            BgColor = new Color(c, 0.07f),
            BorderColor = c,
            AntiAliasing = false,
        };
        sb.SetCornerRadiusAll(0);
        sb.BorderWidthLeft = 2;
        sb.ContentMarginLeft = 14;
        sb.ContentMarginRight = 12;
        sb.ContentMarginTop = sb.ContentMarginBottom = 10;
        AddThemeStyleboxOverride("panel", sb);
    }
}

// A number with its name above it, and what is wrong with it below.
public partial class StatReadout : PanelContainer
{
    private Label _value = null!;
    private Label _caption = null!;
    private Label _warning = null!;
    private Control _below = null!;

    public override void _Ready() => EnsureBuilt();

    private void EnsureBuilt()
    {
        if (_value != null)
            return;
        AddThemeStyleboxOverride("panel", new StyleBoxEmpty());
        var col = new VBoxContainer();
        col.AddThemeConstantOverride("separation", 0);
        _caption = UiKit.MakeLabel("", UiKit.TextStyle.Label);
        _value = UiKit.MakeLabel("", UiKit.TextStyle.Title);
        col.AddChild(_caption);
        col.AddChild(_value);
        _warning = UiKit.MakeLabel("", UiKit.TextStyle.Label, DesignTokens.Warn);
        _warning.Position = new Vector2(0f, -5f);
        _below = new Control(); // as wide as the warning but without height, or a bar would jump when it comes
        _below.AddChild(_warning);
        col.AddChild(_below);
        AddChild(col);
    }

    public void Set(string value, string label, Color? valueColor = null)
    {
        EnsureBuilt();
        _value.Text = value;
        _value.AddThemeColorOverride("font_color", valueColor ?? DesignTokens.TextHi);
        _caption.Text = label;
    }

    public void Warn(string text)
    {
        EnsureBuilt();
        if (_warning.Text == text)
            return;
        _warning.Text = text;
        _below.CustomMinimumSize = new Vector2(_warning.GetMinimumSize().X, 0f);
    }
}
