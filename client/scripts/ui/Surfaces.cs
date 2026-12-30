using Godot;

namespace StellarAllegiance.Ui;

// What content stands on. There are no boxes: a dialog has a dark body, a section has a heading and a thin line.

// A dark body for text over a scene or another screen. Wraps one child. See-through by default; a dialog sets
// FillOverride to an opaque color and gets a thin line around it, or it wouldn't stand out from what it covers.
public partial class SoftPanel : PanelContainer
{
    public Color? FillOverride;

    public override void _Ready()
    {
        var sb = new StyleBoxFlat
        {
            BgColor = FillOverride ?? DesignTokens.PanelFill,
            BorderColor = DesignTokens.BorderLo,
            AntiAliasing = false,
        };
        sb.SetBorderWidthAll(FillOverride == null ? 0 : 1);
        sb.SetContentMarginAll(24);
        AddThemeStyleboxOverride("panel", sb);
    }
}

// A group with a heading: the title, a thin line under it, then the content. Hosts one child (give it a VBox for rows).
public partial class SectionPanel : MarginContainer
{
    private const int HeadHeight = 32;
    private const int Side = 12;

    public string Title = "";

    public override void _Ready()
    {
        UiFonts.EnsureLoaded();
        AddThemeConstantOverride("margin_left", Side);
        AddThemeConstantOverride("margin_right", Side);
        AddThemeConstantOverride("margin_top", string.IsNullOrEmpty(Title) ? Side : HeadHeight + 10);
        AddThemeConstantOverride("margin_bottom", Side);
        Resized += QueueRedraw;
    }

    public override void _Draw()
    {
        if (string.IsNullOrEmpty(Title))
            return;
        UiDraw.TextMiddle(this, new Vector2(Side, HeadHeight * 0.5f), Title, DesignTokens.Text2, DesignTokens.LabelSize);
        DrawRect(new Rect2(0, HeadHeight, Size.X, 1), DesignTokens.BorderHi);
    }
}

// A quiet patch that sets a value or a short list apart from what is around it.
public partial class InsetWell : PanelContainer
{
    public override void _Ready()
    {
        var sb = new StyleBoxFlat { BgColor = new Color(DesignTokens.TextHi, 0.05f), AntiAliasing = false };
        sb.SetContentMarginAll(12);
        AddThemeStyleboxOverride("panel", sb);
    }
}

// A thin line between two groups, with room around it.
public partial class LineDivider : Control
{
    public override void _Ready()
    {
        CustomMinimumSize = new Vector2(0, 16);
        MouseFilter = MouseFilterEnum.Ignore;
        Resized += QueueRedraw;
    }

    public override void _Draw() => DrawRect(new Rect2(0, Mathf.Floor(Size.Y * 0.5f), Size.X, 1), DesignTokens.BorderLo);
}
