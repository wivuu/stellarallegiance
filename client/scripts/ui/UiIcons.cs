using System;
using Godot;

namespace StellarAllegiance.Ui;

// The few symbols of the menus, as SVG paths in a box of 16 x 16. White, to be tinted. (The symbols over ships and
// stations are MarkerIcons.)
public static class UiIcons
{
    private const int Pixels = 64;

    public static readonly Texture2D Search = Lines("M7 2.5a4.5 4.5 0 1 0 .01 0ZM10.5 10.5 14.5 14.5", 1.7f);
    public static readonly Texture2D Lock = Lines("M3 7h10v7H3ZM5 7V4.8a3 3 0 0 1 6 0V7", 1.6f);
    public static readonly Texture2D Left = Lines("M10.5 3 5.5 8 10.5 13", 1.5f);
    public static readonly Texture2D Right = Lines("M5.5 3 10.5 8 5.5 13", 1.5f);
    public static readonly Texture2D Up = Lines("M4 10 8 6 12 10", 1.5f);
    public static readonly Texture2D Down = Lines("M4 6 8 10 12 6", 1.5f);
    public static readonly Texture2D Close = Lines("M3.5 3.5 12.5 12.5M12.5 3.5 3.5 12.5", 1.5f);

    internal static readonly Texture2D Knob = Svg("""<circle cx="8" cy="8" r="7" fill="#fff"/>""", 16);
    internal static readonly Texture2D BoxOff = Svg(
        """<rect x="1.5" y="1.5" width="13" height="13" rx="1.5" fill="none" stroke="#fff" stroke-opacity=".55"/>""",
        18
    );
    internal static readonly Texture2D BoxOn = Svg(
        """<rect x="1" y="1" width="14" height="14" rx="1.5" fill="#fff"/><path d="M4 8.2 7 11 12 5" fill="none" stroke="#0B0E12" stroke-width="1.8"/>""",
        18
    );

    public static void Draw(CanvasItem ci, Texture2D icon, Vector2 center, float size, Color color)
    {
        var box = new Vector2(size, size);
        ci.DrawTextureRect(icon, new Rect2(center - box * 0.5f, box), false, color);
    }

    // As a control of its own.
    public static TextureRect Make(Texture2D icon, float size, Color color) =>
        new()
        {
            Texture = icon,
            Modulate = color,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            CustomMinimumSize = new Vector2(size, size),
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };

    private static Texture2D Lines(string path, float width) =>
        Svg(FormattableString.Invariant($"""<path d="{path}" fill="none" stroke="#fff" stroke-width="{width}"/>"""), Pixels);

    // `size` matters only where Godot draws the texture itself, at its own size (theme icons).
    private static Texture2D Svg(string body, int size)
    {
        var image = new Image();
        image.LoadSvgFromString(
            $"""<svg xmlns="http://www.w3.org/2000/svg" width="{Pixels}" height="{Pixels}" viewBox="0 0 16 16">{body}</svg>"""
        );
        image.GenerateMipmaps();
        var texture = ImageTexture.CreateFromImage(image);
        if (size != Pixels)
            texture.SetSizeOverride(new Vector2I(size, size));
        return texture;
    }
}
