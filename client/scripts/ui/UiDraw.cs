using Godot;

namespace StellarAllegiance.Ui;

// What several controls draw the same way: a thin frame, a list row's background, a key cap, one line of text.
public static class UiDraw
{
    private const float KeyHeight = 20f;
    private static readonly StyleBoxFlat KeyLine = KeyBox(filled: false);
    private static readonly StyleBoxFlat KeySolid = KeyBox(filled: true);

    // One pixel, inside the rect.
    public static void Frame(CanvasItem ci, Rect2 r, Color color, float width = 1f) =>
        ci.DrawRect(r.Grow(-width * 0.5f), color, filled: false, width);

    // A row of a list: a thin line above it, and a light fill while it is chosen or under the mouse.
    public static void Row(CanvasItem ci, Rect2 r, bool selected, bool hover, bool line = true)
    {
        if (selected || hover)
            ci.DrawRect(r, selected ? DesignTokens.Selected : DesignTokens.Hover);
        if (line)
            ci.DrawRect(new Rect2(r.Position, new Vector2(r.Size.X, 1f)), DesignTokens.BorderLo);
    }

    // One line of text, centered on `left.Y`. Returns its width.
    public static float TextMiddle(CanvasItem ci, Vector2 left, string text, Color color, int size, Font? font = null)
    {
        font ??= UiFonts.Regular;
        float baseline = left.Y + (font.GetAscent(size) - font.GetDescent(size)) * 0.5f;
        ci.DrawString(
            font,
            new Vector2(Mathf.Round(left.X), Mathf.Round(baseline)),
            text,
            HorizontalAlignment.Left,
            -1,
            size,
            color
        );
        return font.GetStringSize(text, HorizontalAlignment.Left, -1, size).X;
    }

    // The cap of a key, its left edge at `left`, centered on its Y. Solid on the main button. Returns its width.
    public static float KeyCap(CanvasItem ci, Vector2 left, string key, bool solid = false, float alpha = 1f)
    {
        float width = KeyCapWidth(key);
        var box = new Rect2(Mathf.Round(left.X), Mathf.Round(left.Y - KeyHeight * 0.5f), width, KeyHeight);
        ci.DrawStyleBox(solid ? KeySolid : KeyLine, box);
        float text = UiFonts.Regular.GetStringSize(key, HorizontalAlignment.Left, -1, DesignTokens.MicroSize).X;
        var color = solid ? DesignTokens.Void : new Color(DesignTokens.TextHi, alpha);
        TextMiddle(ci, new Vector2(box.Position.X + (width - text) * 0.5f, left.Y), key, color, DesignTokens.MicroSize);
        return width;
    }

    public static float KeyCapWidth(string key) =>
        Mathf.Max(
            KeyHeight,
            Mathf.Ceil(UiFonts.Regular.GetStringSize(key, HorizontalAlignment.Left, -1, DesignTokens.MicroSize).X) + 12f
        );

    private static StyleBoxFlat KeyBox(bool filled)
    {
        var sb = new StyleBoxFlat
        {
            BgColor = DesignTokens.TextHi,
            DrawCenter = filled,
            BorderColor = new Color(DesignTokens.TextHi, 0.5f),
        };
        sb.SetCornerRadiusAll(3);
        sb.SetBorderWidthAll(filled ? 0 : 1);
        return sb;
    }

    // A filled square on its corner: a small mark in a list or on a map.
    public static void Diamond(CanvasItem ci, Vector2 center, float size, Color c)
    {
        var pts = new[]
        {
            center + new Vector2(0, -size),
            center + new Vector2(size, 0),
            center + new Vector2(0, size),
            center + new Vector2(-size, 0),
        };
        ci.DrawColoredPolygon(pts, c);
    }

    // Hollow diamond outline + center dot + a short mono tag sitting just above the top vertex —
    // the nav-waypoint / order-glyph marker (waypoint "NAV", commander-order "CMD", rock-order
    // "BUILD"/"MINE"). Four DrawLine segments (a HOLLOW outline, unlike the filled Diamond blip
    // above) so it never reads as a solid contact marker.
    public static void HollowDiamondMarker(
        CanvasItem ci,
        Vector2 center,
        float r,
        Color color,
        string tag,
        Font font,
        int fontSize
    )
    {
        Vector2 top = center + new Vector2(0f, -r);
        Vector2 right = center + new Vector2(r, 0f);
        Vector2 bottom = center + new Vector2(0f, r);
        Vector2 left = center + new Vector2(-r, 0f);
        ci.DrawLine(top, right, color, 1.75f, true);
        ci.DrawLine(right, bottom, color, 1.75f, true);
        ci.DrawLine(bottom, left, color, 1.75f, true);
        ci.DrawLine(left, top, color, 1.75f, true);
        ci.DrawCircle(center, r * 0.28f, color);
        float tw = font.GetStringSize(tag, HorizontalAlignment.Left, -1, fontSize).X;
        ci.DrawString(font, center + new Vector2(-tw * 0.5f, -r - 4f), tag, HorizontalAlignment.Left, -1, fontSize, color);
    }

    // Clamp a projected screen point to the inset viewport edge along the ray from its center —
    // the shared off-screen indicator math (nav waypoint / live entities / rock-order glyphs).
    // `point` is the marker's screen point (already un-mirrored for behind-camera points via
    // center*2 - sp), `margin` is the caller's edge inset. Returns the clamped point on the
    // margin-inset rectangle edge, plus the outward unit direction along that ray.
    public static (Vector2 edge, Vector2 dir) ClampToEdge(Vector2 point, Vector2 viewportSize, float margin)
    {
        Vector2 center = viewportSize * 0.5f;
        Vector2 dir = point - center;
        if (dir.LengthSquared() < 1e-4f)
            dir = Vector2.Down;
        dir = dir.Normalized();
        Vector2 half = center - new Vector2(margin, margin);
        float scale = Mathf.Min(half.X / Mathf.Max(Mathf.Abs(dir.X), 1e-4f), half.Y / Mathf.Max(Mathf.Abs(dir.Y), 1e-4f));
        return (center + dir * scale, dir);
    }

    private static readonly Vector2[] _arrow = new Vector2[3];

    // A filled triangle at `at` pointing along `dir` (unit) — the off-screen edge-arrow glyph.
    public static void DrawEdgeArrow(CanvasItem ci, Vector2 at, Vector2 dir, float size, Color color)
    {
        Vector2 perp = new(-dir.Y, dir.X);
        _arrow[0] = at + dir * size;
        _arrow[1] = at - dir * size * 0.5f + perp * size * 0.6f;
        _arrow[2] = at - dir * size * 0.5f - perp * size * 0.6f;
        ci.DrawColoredPolygon(_arrow, color);
    }
}
