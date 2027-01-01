using Godot;

namespace StellarAllegiance.Ui;

// One line of the lists in the bottom right corner (WeaponsPanel, InventoryPanel): a key, a name, how many, and what it
// is doing. Bar is how far that has come, null without one.
public readonly record struct HudRow(string Key, string Name, string Count, string State, Color Tone, float? Bar = null)
{
    private const float KeyW = 20f;
    private const float StateW = 88f; // the count stands to the left of this

    public Color KeyColor { get; init; } = DesignTokens.Text2;
    public bool Chosen { get; init; } // a light band behind it

    // The baseline ends at `end`.
    public void Draw(CanvasItem ci, Vector2 end)
    {
        float left = end.X - HudLayout.WeaponsWidth;
        if (Chosen)
            ci.DrawRect(
                new Rect2(left - 8f, end.Y - 16f, HudLayout.WeaponsWidth + 16f, HudLayout.WeaponsRow - 1f),
                DesignTokens.Selected
            );
        HudDraw.Text(ci, new Vector2(left, end.Y), Key, KeyColor, HudDraw.SmallSize);
        float countEnd = end.X - StateW;
        float countW =
            Count.Length > 0
                ? HudDraw.Text(ci, new(countEnd, end.Y), Count, DesignTokens.TextHi, align: HorizontalAlignment.Right)
                : 0f;
        float nameW = countEnd - countW - 10f - (left + KeyW);
        HudDraw.Text(
            ci,
            new Vector2(left + KeyW, end.Y),
            TargetPane.Fit(UiFonts.Regular, Name, HudDraw.TextSize, nameW),
            State == "Empty" ? DesignTokens.Text2 : DesignTokens.TextHi
        );
        HudDraw.Text(ci, end, State, Tone, align: HorizontalAlignment.Right);
        if (Bar is { } bar)
            HudDraw.Bar(ci, new Rect2(left + KeyW, end.Y + 5f, HudLayout.WeaponsWidth - KeyW, 2f), bar, Tone);
    }
}
