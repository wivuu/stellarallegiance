using StellarAllegiance.Ui;

namespace StellarAllegiance.Launcher.Theme;

// The game's text styles (UiKit.TextStyle in client/scripts/ui/UiKit.cs), as data, so that the UI-free core needs no
// font type.
public enum TextStyle
{
    Display, // 40 light: the one large name on a screen
    Hero, // 27: a screen's or dialog's title
    Title, // 21
    Name, // 17 medium: the name in a row
    Body, // 16
    Data, // 15: values in dense lists
    Label, // 14 dim: captions
    Caption, // 13 dim
    Micro, // 12 dim: key caps, units
}

public readonly record struct TextStyleSpec(int Weight, int SizePx, Godot.Color Color);

public static class TextStyleTable
{
    public static TextStyleSpec Get(TextStyle style) =>
        style switch
        {
            TextStyle.Display => new(300, DesignTokens.DisplaySize, DesignTokens.TextHi),
            TextStyle.Hero => new(400, DesignTokens.HeroSize, DesignTokens.TextHi),
            TextStyle.Title => new(400, DesignTokens.TitleSize, DesignTokens.TextHi),
            TextStyle.Name => new(500, DesignTokens.NameSize, DesignTokens.TextHi),
            TextStyle.Data => new(400, DesignTokens.DataSize, DesignTokens.TextHi),
            TextStyle.Label => new(400, DesignTokens.LabelSize, DesignTokens.Text2),
            TextStyle.Caption => new(400, DesignTokens.CaptionSize, DesignTokens.Text2),
            TextStyle.Micro => new(400, DesignTokens.MicroSize, DesignTokens.Text2),
            _ => new(400, DesignTokens.BodySize, DesignTokens.TextHi),
        };
}
