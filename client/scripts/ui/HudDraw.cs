using Godot;

namespace StellarAllegiance.Ui;

// What the flight HUD is drawn with: text and gauges that stay readable over any sky without a panel behind them.
// What runs down is drawn in blocks, what recovers or moves freely as a smooth arc or bar.
public static class HudDraw
{
    public const int TextSize = 13;
    public const int SmallSize = 12; // under and beside a number
    public const int TagSize = 11; // at a marker out there, and on the sector map
    public const int NumberSize = 17; // warnings too
    public const int NameSize = 15; // the target, the sector, an order

    public const int EdgeSize = 4;
    private static readonly Color Edge = new(DesignTokens.HudShade, 0.6f);

    // One line with a dark edge. `at` is on the baseline, at the text's left end, middle or right end. Returns its width.
    public static float Text(
        CanvasItem ci,
        Vector2 at,
        string text,
        Color color,
        int size = TextSize,
        HorizontalAlignment align = HorizontalAlignment.Left,
        Font? font = null
    )
    {
        font ??= UiFonts.Hud;
        float width = Width(text, size, font);
        if (align == HorizontalAlignment.Right)
            at.X -= width;
        else if (align == HorizontalAlignment.Center)
            at.X -= width * 0.5f;
        at = at.Round();
        ci.DrawStringOutline(
            font,
            at,
            text,
            HorizontalAlignment.Left,
            -1,
            size,
            EdgeSize,
            new Color(Edge, Edge.A * color.A)
        );
        ci.DrawString(font, at, text, HorizontalAlignment.Left, -1, size, color);
        return width;
    }

    public static float Width(string text, int size = TextSize, Font? font = null) =>
        (font ?? UiFonts.Hud).GetStringSize(text, HorizontalAlignment.Left, -1, size).X;

    // A gauge's number and name on one line, the number toward the ring's middle. Returns the width.
    public static float Reading(CanvasItem ci, Vector2 at, string number, string name, Color nameColor, bool rightAlign)
    {
        const float gap = 6f;
        var align = rightAlign ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        float width = Text(ci, at, number, DesignTokens.HudText, NumberSize, align, UiFonts.HudLight) + gap;
        at.X += rightAlign ? -width : width;
        return width + Text(ci, at, name, nameColor, SmallSize, align);
    }

    // A smooth arc that fills from `from` toward `to` (degrees, 0 = right, clockwise).
    public static void Arc(
        CanvasItem ci,
        Vector2 c,
        float radius,
        float from,
        float to,
        float value,
        Color lit,
        float width = 4f
    )
    {
        float a = Mathf.DegToRad(from),
            b = Mathf.DegToRad(to);
        Under(ci, c, radius, a, b, width);
        ci.DrawArc(c, radius, a, b, 40, DesignTokens.GaugeTrack, 2f, true);
        value = Mathf.Clamp(value, 0f, 1f);
        if (value > 0f)
            ci.DrawArc(c, radius, a, Mathf.Lerp(a, b, value), 40, lit, width, true);
    }

    // The same in blocks. The last one stays lit until there is nothing left.
    public static void ArcBlocks(
        CanvasItem ci,
        Vector2 c,
        float radius,
        float from,
        float to,
        float value,
        Color lit,
        float width = 7f,
        float gap = 4f,
        int blocks = 10
    )
    {
        float a = Mathf.DegToRad(from),
            b = Mathf.DegToRad(to);
        Under(ci, c, radius, a, b, width);
        float space = gap / radius * Mathf.Sign(b - a);
        float cell = (b - a + space) / blocks;
        int filled = LitBlocks(value, blocks);
        for (int i = 0; i < blocks; i++)
        {
            float start = a + i * cell;
            ci.DrawArc(
                c,
                radius,
                start,
                start + cell - space,
                6,
                i < filled ? lit : DesignTokens.GaugeBlockOff,
                width,
                true
            );
        }
    }

    public static void Bar(CanvasItem ci, Rect2 r, float value, Color lit)
    {
        ci.DrawRect(r.Grow(1f), new Color(DesignTokens.HudShade, 0.35f));
        ci.DrawRect(r, DesignTokens.GaugeTrack);
        r.Size = new Vector2(r.Size.X * Mathf.Clamp(value, 0f, 1f), r.Size.Y);
        ci.DrawRect(r, lit);
    }

    public static void BarBlocks(CanvasItem ci, Rect2 r, float value, Color lit, float gap = 1f, int blocks = 10)
    {
        ci.DrawRect(r.Grow(1f), new Color(DesignTokens.HudShade, 0.35f));
        float cell = (r.Size.X + gap) / blocks;
        int filled = LitBlocks(value, blocks);
        for (int i = 0; i < blocks; i++)
        {
            var block = new Rect2(r.Position.X + i * cell, r.Position.Y, cell - gap, r.Size.Y);
            ci.DrawRect(block, i < filled ? lit : DesignTokens.GaugeBlockOff);
        }
    }

    // Armor and hull of anything, ours or a target's.
    public static Color Armor(float value) =>
        value > 0.5f ? DesignTokens.GaugeArmor
        : value > 0.25f ? DesignTokens.GaugeArmorLow
        : DesignTokens.GaugeCritical;

    public static string Percent(float value) => $"{Mathf.CeilToInt(Mathf.Clamp(value, 0f, 1f) * 100f - 0.01f)}%";

    // A slow swell, for something that is still going on.
    public static Color Pulse(Color c) =>
        new(c, c.A * (0.55f + 0.45f * (0.5f + 0.5f * Mathf.Sin(Time.GetTicksMsec() / 220f))));

    private static int LitBlocks(float value, int blocks) =>
        value <= 0f ? 0 : Mathf.Clamp(Mathf.RoundToInt(value * blocks), 1, blocks);

    private static void Under(CanvasItem ci, Vector2 c, float radius, float a, float b, float width) =>
        ci.DrawArc(c, radius, a, b, 40, new Color(DesignTokens.HudShade, 0.28f), width + 4f, true);
}
