using Godot;

namespace StellarAllegiance.Ui;

// The word beside a title that says which screen or state this is ("Lobby", "Match").
public static class UiChips
{
    public static Control AccentChip(string text, int marginX, int marginY, int? fontSize = null)
    {
        var label = UiKit.MakeLabel(text, UiKit.TextStyle.Label, DesignTokens.TextHi);
        if (fontSize.HasValue)
            label.AddThemeFontSizeOverride("font_size", fontSize.Value);

        var sb = new StyleBoxFlat { BgColor = DesignTokens.Selected, AntiAliasing = false };
        sb.ContentMarginLeft = sb.ContentMarginRight = marginX;
        sb.ContentMarginTop = sb.ContentMarginBottom = marginY;
        label.AddThemeStyleboxOverride("normal", sb);

        label.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        return label;
    }
}
