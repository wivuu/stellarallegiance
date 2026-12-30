using System;
using Godot;

namespace StellarAllegiance.Ui;

// Makers for stock Godot controls in the design's style. What draws itself or moves is a Control of its own instead
// (FlatButton, ListRow, Choice, …).
public static class UiKit
{
    public enum TextStyle
    {
        Display, // 40 light: the one large name on a screen
        Hero, // 27: a screen's or dialog's title
        Title, // 21: a team, a map
        Name, // 17 medium: the name in a row
        Body, // 16
        Data, // 15: values in dense lists
        Label, // 14 dim: captions, column heads
        Caption, // 13 dim
        Micro, // 12 dim: units
    }

    public static Label MakeLabel(string text, TextStyle style = TextStyle.Body, Color? color = null)
    {
        UiFonts.EnsureLoaded();
        var l = new Label { Text = text };
        (Font font, int size, Color def) = style switch
        {
            TextStyle.Display => (UiFonts.Light, DesignTokens.DisplaySize, DesignTokens.TextHi),
            TextStyle.Hero => (UiFonts.Regular, DesignTokens.HeroSize, DesignTokens.TextHi),
            TextStyle.Title => (UiFonts.Regular, DesignTokens.TitleSize, DesignTokens.TextHi),
            TextStyle.Name => (UiFonts.Medium, DesignTokens.NameSize, DesignTokens.TextHi),
            TextStyle.Data => (UiFonts.Regular, DesignTokens.DataSize, DesignTokens.TextHi),
            TextStyle.Label => (UiFonts.Regular, DesignTokens.LabelSize, DesignTokens.Text2),
            TextStyle.Caption => (UiFonts.Regular, DesignTokens.CaptionSize, DesignTokens.Text2),
            TextStyle.Micro => (UiFonts.Regular, DesignTokens.MicroSize, DesignTokens.Text2),
            _ => (UiFonts.Regular, DesignTokens.BodySize, DesignTokens.TextHi),
        };
        l.AddThemeFontOverride("font", font);
        l.AddThemeFontSizeOverride("font_size", size);
        l.AddThemeColorOverride("font_color", color ?? def);
        return l;
    }

    public static FlatButton MakeButton(string text, Action? onPressed, ButtonVariant variant = ButtonVariant.Secondary)
    {
        var b = new FlatButton
        {
            Text = text,
            Variant = variant,
            CustomMinimumSize = variant switch
            {
                ButtonVariant.Icon => new Vector2(44, 44),
                ButtonVariant.Primary => new Vector2(130, 44),
                _ => new Vector2(0, 40),
            },
        };
        if (onPressed != null)
            b.Pressed += onPressed;
        return b;
    }

    public static CheckBox MakeCheckbox(string label, bool on, Action<bool>? onToggled)
    {
        var c = new CheckBox { Text = label, ButtonPressed = on };
        if (onToggled != null)
            c.Toggled += p => onToggled.Invoke(p);
        return c;
    }

    // A row of tabs or filters where one is on.
    public static SegmentedRow MakeSegmented(string[] options, int selected, Action<int>? onSelect)
    {
        var row = new SegmentedRow();
        row.AddThemeConstantOverride("separation", 4);
        for (int i = 0; i < options.Length; i++)
        {
            int idx = i;
            var b = MakeButton(options[i], null);
            b.Selected = i == selected;
            b.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            b.Pressed += () => row.Select(idx);
            row.Buttons.Add(b);
            row.AddChild(b);
        }
        row.OnSelect = onSelect;
        return row;
    }

    // ---- Modulate tints ------------------------------------------------------
    // Card/slot availability states dim a whole subtree with Modulate rather than recolouring
    // each child. These name the two ends of that idiom so the raw white literal stays here.
    public static readonly Color TintFull = Colors.White; // identity — fully lit

    public static Color Tint(float alpha) => new(1f, 1f, 1f, alpha);

    // Buttons that paint their own content (roster tabs, FlatButton) keep the
    // stock Button's input handling but must not draw its default glyph on top.
    public static void BlankStockLabel(Button b)
    {
        foreach (
            string c in new[]
            {
                "font_color",
                "font_hover_color",
                "font_pressed_color",
                "font_focus_color",
                "font_hover_pressed_color",
                "font_disabled_color",
            }
        )
            b.AddThemeColorOverride(c, Colors.Transparent);
    }
}

// UiKit.MakeSegmented's row. Select restyles the buttons and fires OnSelect exactly as a click does
// (minus the click sound), so code can drive it too: the hangar's pages turn with a key.
public partial class SegmentedRow : HBoxContainer
{
    public readonly System.Collections.Generic.List<FlatButton> Buttons = new();
    public Action<int>? OnSelect;

    public void Select(int idx)
    {
        for (int j = 0; j < Buttons.Count; j++)
            Buttons[j].Selected = j == idx;
        OnSelect?.Invoke(idx);
    }
}

// To adjust a control in the same line that makes it.
public static class UiControlExt
{
    public static T With<T>(this T node, Action<T> configure)
        where T : Node
    {
        configure(node);
        return node;
    }
}
