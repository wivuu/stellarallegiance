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

    // What a piece of research improves, where there is no model to show.
    public static readonly Texture2D Speed = Lines("M3 3.5 7.5 8 3 12.5M8.5 3.5 13 8 8.5 12.5", 1.5f);
    public static readonly Texture2D Thrust = Lines(
        "M8 10.5V2M4.5 5.5 8 2 11.5 5.5M5 12.5V14.5M8 12.5V15.2M11 12.5V14.5",
        1.4f
    );
    public static readonly Texture2D Turn = Lines("M13 8a5 5 0 1 1-1.6-3.7M12.6 1.6V4.8H9.4", 1.5f);
    public static readonly Texture2D Armor = Lines(
        "M8 1.6 13.5 4.8V11.2L8 14.4 2.5 11.2V4.8ZM8 5 10.6 6.5V9.5L8 11 5.4 9.5V6.5Z",
        1.3f
    );
    public static readonly Texture2D Shield = Lines(
        "M8 1.8 13 3.6V7.8C13 11 10.8 13.2 8 14.4 5.2 13.2 3 11 3 7.8V3.6Z",
        1.5f
    );
    public static readonly Texture2D Scan = Lines("M8 2a6 6 0 1 0 .01 0ZM8 5a3 3 0 1 0 .01 0ZM8 8 12.2 3.8", 1.3f);
    public static readonly Texture2D Hidden = Lines("M1.5 8C4 4 12 4 14.5 8 12 12 4 12 1.5 8ZM3 13.4 13 2.6", 1.4f);
    public static readonly Texture2D Energy = Lines("M9 1.8 3.8 9H8L7 14.2 12.2 7H8Z", 1.3f);
    public static readonly Texture2D Range = Lines("M2 4.5V11.5M2 8H14M10.5 4.5 14 8 10.5 11.5", 1.5f);
    public static readonly Texture2D Damage = Lines(
        "M8 1.5V5M8 11V14.5M1.5 8H5M11 8H14.5M3.4 3.4 5.8 5.8M10.2 10.2 12.6 12.6M12.6 3.4 10.2 5.8M5.8 10.2 3.4 12.6",
        1.4f
    );
    public static readonly Texture2D Missile = Lines(
        "M13.8 2.2C10 2.4 7.4 4.4 5 8L8 11C11.6 8.6 13.6 6 13.8 2.2ZM5 8 2.2 8.6 4 10.2M8 11 7.4 13.8 5.8 12M2.4 13.6 4.8 11.2",
        1.3f
    );
    public static readonly Texture2D Track = Lines("M8 3.5a4.5 4.5 0 1 0 .01 0ZM8 1V5M8 11V15M1 8H5M11 8H15", 1.3f);
    public static readonly Texture2D Mining = Lines("M2 7C4.6 2.6 11.4 2.6 14 7M8 3.8V14.5", 1.6f);
    public static readonly Texture2D Ore = Lines(
        "M5 2.6H11L14.2 6.6 8 14 1.8 6.6ZM1.8 6.6H14.2M5.4 6.6 8 14 10.6 6.6",
        1.2f
    );
    public static readonly Texture2D Time = Lines("M8 2a6 6 0 1 0 .01 0ZM8 4.6V8.2L10.6 9.8", 1.4f);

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
