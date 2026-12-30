using Godot;

namespace StellarAllegiance.Ui;

// The Godot Theme for the stock controls, built at runtime (no .tres, like the rest of the UI). Apply() sets it on a
// root Control, from where it reaches every descendant, including ones added later.
//
// A Theme can only live on a Control, never on a CanvasLayer such as the Hud: every top-level overlay applies it to its
// own root.
public static class UiTheme
{
    private static Theme _shared = null!;

    public static Theme Shared => _shared ??= Build();

    public static void Apply(Control root) => root.Theme = Shared;

    private static Theme Build()
    {
        UiFonts.EnsureLoaded();
        var t = new Theme { DefaultFont = UiFonts.Regular, DefaultFontSize = DesignTokens.BodySize };
        var clear = new StyleBoxEmpty();

        foreach (string type in new[] { "Label", "Button", "CheckBox", "CheckButton", "LineEdit" })
            t.SetColor("font_color", type, DesignTokens.TextHi);
        t.SetColor("default_color", "RichTextLabel", DesignTokens.TextHi);
        t.SetStylebox("panel", "PanelContainer", Box(DesignTokens.PanelFill, 16, 14));
        t.SetStylebox("panel", "Panel", Box(DesignTokens.PanelFill, 16, 14));

        // A plain Button looks like FlatButton's text variant.
        t.SetColor("font_color", "Button", DesignTokens.TextIdle);
        t.SetColor("font_hover_color", "Button", Colors.White);
        t.SetColor("font_disabled_color", "Button", DesignTokens.TextDim);
        t.SetStylebox("normal", "Button", Box(Colors.Transparent, 14, 8));
        t.SetStylebox("disabled", "Button", Box(Colors.Transparent, 14, 8));
        t.SetStylebox("focus", "Button", clear);
        t.SetStylebox("hover", "Button", Box(DesignTokens.Hover, 14, 8));
        t.SetStylebox("pressed", "Button", Box(DesignTokens.Selected, 14, 8));

        // A field is a line to write on.
        t.SetColor("font_uneditable_color", "LineEdit", DesignTokens.Text2);
        t.SetColor("font_placeholder_color", "LineEdit", DesignTokens.Text2);
        t.SetColor("caret_color", "LineEdit", DesignTokens.TextHi);
        t.SetColor("selection_color", "LineEdit", new Color(DesignTokens.TextHi, 0.25f));
        t.SetStylebox("normal", "LineEdit", Underline(DesignTokens.BorderMid));
        t.SetStylebox("read_only", "LineEdit", Underline(DesignTokens.BorderLo));
        t.SetStylebox("focus", "LineEdit", Underline(DesignTokens.TextHi));

        t.SetStylebox("slider", "HSlider", Bar(DesignTokens.GaugeTrack));
        t.SetStylebox("grabber_area", "HSlider", Bar(DesignTokens.TextHi));
        t.SetStylebox("grabber_area_highlight", "HSlider", Bar(Colors.White));
        foreach (string icon in new[] { "grabber", "grabber_highlight", "grabber_disabled" })
            t.SetIcon(icon, "HSlider", UiIcons.Knob);

        foreach (string type in new[] { "CheckBox", "CheckButton" })
        {
            foreach (string s in new[] { "normal", "hover", "pressed", "hover_pressed", "focus", "disabled" })
                t.SetStylebox(s, type, clear);
            t.SetColor("font_hover_color", type, Colors.White);
            t.SetColor("font_pressed_color", type, DesignTokens.TextHi);
            t.SetColor("font_hover_pressed_color", type, Colors.White);
            t.SetConstant("h_separation", type, 12);
            t.SetIcon("checked", type, UiIcons.BoxOn);
            t.SetIcon("unchecked", type, UiIcons.BoxOff);
            t.SetIcon("checked_disabled", type, UiIcons.BoxOn);
            t.SetIcon("unchecked_disabled", type, UiIcons.BoxOff);
        }

        foreach (string bar in new[] { "VScrollBar", "HScrollBar" })
        {
            t.SetStylebox("scroll", bar, Box(new Color(DesignTokens.TextHi, 0.05f), 2, 2));
            t.SetStylebox("scroll_focus", bar, Box(new Color(DesignTokens.TextHi, 0.05f), 2, 2));
            t.SetStylebox("grabber", bar, Box(new Color(DesignTokens.TextHi, 0.25f), 2, 2));
            t.SetStylebox("grabber_highlight", bar, Box(new Color(DesignTokens.TextHi, 0.45f), 2, 2));
            t.SetStylebox("grabber_pressed", bar, Box(new Color(DesignTokens.TextHi, 0.60f), 2, 2));
        }

        t.SetStylebox("panel", "TooltipPanel", Box(DesignTokens.Panel, 12, 8));
        t.SetColor("font_color", "TooltipLabel", DesignTokens.TextHi);
        t.SetFontSize("font_size", "TooltipLabel", DesignTokens.LabelSize);

        return t;
    }

    // Anti-aliasing is off so that straight edges stay sharp.
    private static StyleBoxFlat Box(Color fill, int side, int above) =>
        new()
        {
            BgColor = fill,
            DrawCenter = fill.A > 0f,
            AntiAliasing = false,
            ContentMarginLeft = side,
            ContentMarginRight = side,
            ContentMarginTop = above,
            ContentMarginBottom = above,
        };

    private static StyleBoxFlat Underline(Color line)
    {
        var sb = Box(Colors.Transparent, 2, 8);
        sb.BorderColor = line;
        sb.BorderWidthBottom = 1;
        return sb;
    }

    private static StyleBoxFlat Bar(Color fill) => Box(fill, 0, 3);
}
