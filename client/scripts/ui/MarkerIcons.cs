using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Godot;
using StellarAllegiance.Shared;

namespace StellarAllegiance.Ui;

// The symbols over ships, stations and everything else marked in flight and on the F3 map (MarkerDraw), our own drawings
// after the original game's radar icons: a shovel for a miner, a cup for a constructor, a star for a station.
//
// White, to be tinted in the team's color, with a dark edge that stays dark. A new ship or station model needs an icon
// here; until then it gets the fighter's or the garrison's.
internal static class MarkerIcons
{
    private const int Pixels = 64; // of the texture. The icons are drawn in a box of 16 x 16 with 1 to spare around it
    private const float Edge = 1.6f;

    public static readonly Texture2D Pod = Icon("M8 2.4 13.6 9H2.4ZM2.4 10.8H13.6V13.4H2.4Z");
    public static readonly Texture2D Gate = Icon("M8 6.2a1.8 1.8 0 1 0 .01 0Z", Swirl(), 1.4f);
    public static readonly Texture2D Probe = Icon(
        "M7 1.4C1.8 4.4 1.8 11.6 7 14.6C5.4 10.6 5.4 5.4 7 1.4ZM12.4 6.4a1.6 1.6 0 1 0 .01 0Z",
        "M5.8 8H11.4",
        1.4f
    );
    public static readonly Texture2D Mine = Icon(
        "M8 4.6a3.4 3.4 0 1 0 .01 0Z",
        "M8 .8V15.2M.8 8H15.2M2.9 2.9 13.1 13.1M13.1 2.9 2.9 13.1",
        1.2f
    );
    public static readonly Texture2D Rock = Icon(
        "",
        "M6 2.2 10.8 2.6 14 6.4 12.8 11.4 8.6 13.8 3.8 12.4 2 7.6ZM6.4 6.8 8 6.2M9.4 9.6 10.6 9",
        1.5f
    );
    public static readonly Texture2D Salvage = Icon("", "M2.8 2.8H13.2V13.2H2.8ZM8 5.4V10.6M5.4 8H10.6", 1.5f);

    // By the model's name: what looks the same has the same icon.
    private static readonly Dictionary<string, Texture2D> Ships = new()
    {
        ["ic_scout"] = Icon("M3.2 6.6C4.6 2 11.4 2 12.8 6.6Z", "M2.4 8.6A5.7 5.7 0 0 0 13.6 8.6", 1.8f),
        ["ic_fighter"] = Icon(
            "M8 1 9.6 4.2V8L14.5 11.6V14H1.5V11.6L6.4 8V4.2ZM7.2 7.2V10H8.8V7.2Z",
            "M3 7.4V12M13 7.4V12",
            1.2f
        ),
        ["ic_interceptor"] = Icon(
            "M8 1 9.6 4.2V8.5L14.5 12.4V14.5H1.5V12.4L6.4 8.5V4.2ZM7.2 7.2V10H8.8V7.2Z",
            "M1.9 5.6V13M4.4 7.6V11M11.6 7.6V11M14.1 5.6V13",
            1.1f
        ),
        ["ic_stealth-fighter"] = Icon("M8 1.8 14.6 14.2 10.6 12.8 8 14.4 5.4 12.8 1.4 14.2ZM8 6.4 6.6 10H9.4Z"),
        ["ic_bomber"] = Icon(
            "M5 4.6a3 3 0 0 1 6 0v6.7l1.6 1V15H9.6V12.8H6.4V15H3.4V12.3l1.6-1ZM7.2 4V6.4H8.8V4Z",
            "M2 8.4H14",
            1.4f
        ),
        ["ic_hvy-bomber"] = Icon(
            "M5 4.6a3 3 0 0 1 6 0v6.7l1.6 1V15H9.6V12.8H6.4V15H3.4V12.3l1.6-1ZM7.2 3.2V5.2H8.8V3.2Z",
            "M1.8 6.8H14.2M1.8 9.8H14.2",
            1.3f
        ),
        ["ic_troop-transport"] = Icon(
            "M5.2 4.2a2.8 2.8 0 0 1 5.6 0V12.6L12.4 15H3.6L5.2 12.6ZM7 4V6H9V4Z",
            "M2.2 5.6V11.8M13.8 5.6V11.8M2.2 8.7H13.8",
            1.7f
        ),
        ["ic_miner"] = Icon("M2.8 9.2H13.2V10.2A5.2 4.8 0 0 1 2.8 10.2Z", "M8 1.4a1.6 1.6 0 1 0 .01 0ZM8 4.8V9.6", 1.6f),
        ["ic_constructor"] = Icon(
            "M7.2 2.6H8.8V4.6H10.8V6.2H8.8V8.2H7.2V6.2H5.2V4.6H7.2Z",
            "M2.8 2V8.8A5.2 5.2 0 0 0 13.2 8.8V2",
            2.2f
        ),
        ["ic_tower-layer"] = Icon("M6 1.6H10V4H9.2V8.4H6.8V4H6Z", "M2.8 2V8.8A5.2 5.2 0 0 0 13.2 8.8V2", 2.2f),
        ["ic_caltrop-layer"] = Icon("M8 2.6a2.7 2.7 0 1 0 .01 0Z", "M2.8 2V8.8A5.2 5.2 0 0 0 13.2 8.8V2", 2.2f),
        ["ic_frigate"] = Icon("M8 1 10 4V8H12.4V11.6H14.4V15H1.6V11.6H3.6V8H6V4ZM6.6 9.4H9.4V10.8H6.6Z"),
        ["ic_corvette"] = Icon(
            "M8 1 10 4V8H12.4V11.6H14.4V15H1.6V11.6H3.6V8H6V4ZM7.4 7.6H8.6V9.4H10.4V10.6H8.6V12.4H7.4V10.6H5.6V9.4H7.4Z"
        ),
        ["ic_devastator"] = Icon(
            "M8 .6 9.8 3.2V5.6H12V9H13.6V12H15.2V15.2H.8V12H2.4V9H4V5.6H6.2V3.2ZM6.4 7H9.6V8.3H6.4ZM6.4 10.4H9.6V11.7H6.4Z"
        ),
        ["ic_cruiser"] = Icon("M8 .6 9.8 3.2V5.6H12V9H13.6V12H15.2V15.2H.8V12H2.4V9H4V5.6H6.2V3.2ZM7.3 5H8.7V13.4H7.3Z"),
        ["ic_carrier"] = Icon(
            "M8 .6 10.8 4H5.2ZM15.4 8 12 10.8V5.2ZM8 15.4 5.2 12H10.8ZM.6 8 4 5.2V10.8Z",
            "M5.7 5.7H10.3V10.3H5.7Z",
            1.7f
        ),
    };

    // A hollow star, and a filled one once the station is upgraded.
    private static readonly Dictionary<string, (Texture2D Basic, Texture2D Upgraded)> Stations = new()
    {
        ["ic_garrison"] = Star(5, 8f, 8.4f, 6.8f, 3.1f),
        ["ic_outpost"] = Star(3, 8f, 9.4f, 7.4f, 2.5f),
        ["ic_teleport"] = Star(4, 8f, 8f, 7f, 2.8f),
        ["ic_supremacy"] = Star(5, 6.8f, 9.4f, 5.8f, 2.7f, "M15.4 1.2H12.5V3.4H15.4V5.6H12.3"), // S
        ["ic_tactical"] = Star(5, 6.8f, 9.4f, 5.8f, 2.7f, "M11.6 1.2H15.8M13.7 1.2V6"), // T
        ["ic_expansion"] = Star(5, 6.8f, 9.4f, 5.8f, 2.7f, "M15.4 1.2H12.5V5.8H15.4M12.5 3.5H15"), // E
        ["ic_shipyard"] = Star(5, 8f, 6f, 4.8f, 2.2f, "M1.8 9.4V14.4H14.2V9.4"), // in a dock
    };

    // For the gallery.
    public static IEnumerable<(string Name, Texture2D Icon)> All()
    {
        foreach (var (model, icon) in Ships)
            yield return (model[3..], icon);
        yield return ("pod", Pod);
        foreach (var (model, icon) in Stations)
        {
            yield return (model[3..], icon.Basic);
            yield return ("upgraded", icon.Upgraded);
        }
        yield return ("gate", Gate);
        yield return ("probe", Probe);
        yield return ("mine", Mine);
        yield return ("rock", Rock);
        yield return ("salvage", Salvage);
    }

    public static Texture2D Ship(ShipClassDef? def) => Ships.GetValueOrDefault(def?.ModelName ?? "") ?? Ships["ic_fighter"];

    public static Texture2D Station(BaseDef? def, bool upgraded)
    {
        if (!Stations.TryGetValue(def?.ModelName ?? "", out var icon))
            icon = Stations["ic_garrison"];
        return upgraded ? icon.Upgraded : icon.Basic;
    }

    // Drawing the textures takes a moment, so AssetPreloader has it done behind the menus.
    public static void Warm() =>
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(MarkerIcons).TypeHandle);

    // `r` is half the size of the box.
    public static void Draw(CanvasItem ci, Texture2D icon, Vector2 center, float r, Color color)
    {
        var half = new Vector2(r, r) * (9f / 8f);
        ci.DrawTextureRect(icon, new Rect2(center - half, half * 2f), false, color);
    }

    private static (Texture2D, Texture2D) Star(int points, float x, float y, float outer, float inner, string beside = "")
    {
        var path = new StringBuilder();
        for (int i = 0; i < points * 2; i++)
            AddPoint(path, i == 0, x, y, i % 2 == 0 ? outer : inner, Mathf.Pi * (i / (float)points - 0.5f));
        string star = path.Append('Z').ToString();
        return (Icon("", star + beside), Icon(star, star + beside));
    }

    // Three arms that wind around the middle.
    private static string Swirl()
    {
        const int steps = 16;
        var path = new StringBuilder();
        for (int arm = 0; arm < 3; arm++)
        for (int i = 0; i <= steps; i++)
        {
            float along = i / (float)steps;
            AddPoint(path, i == 0, 8f, 8f, 1.5f + 5.8f * along, Mathf.Tau * (arm / 3f + 0.75f * along));
        }
        return path.ToString();
    }

    private static void AddPoint(StringBuilder path, bool first, float x, float y, float r, float angle) =>
        path.Append(first ? 'M' : 'L')
            .Append(CultureInfo.InvariantCulture, $"{x + r * Mathf.Cos(angle):0.##} {y + r * Mathf.Sin(angle):0.##}");

    // SVG paths: areas to fill, and lines.
    private static Texture2D Icon(string fill, string lines = "", float width = 1.6f)
    {
        string svg = FormattableString.Invariant(
            $"""
            <svg xmlns="http://www.w3.org/2000/svg" width="{Pixels}" height="{Pixels}" viewBox="-1 -1 18 18" fill-rule="evenodd" stroke-linejoin="round">
            <g fill="#000" stroke="#000" opacity="0.5">
            <path d="{fill}" stroke-width="{Edge}"/>
            <path d="{lines}" fill="none" stroke-width="{width + Edge}"/>
            </g>
            <path d="{fill}" fill="#fff"/>
            <path d="{lines}" fill="none" stroke="#fff" stroke-width="{width}"/>
            </svg>
            """
        );
        var image = new Image();
        image.LoadSvgFromString(svg);
        image.GenerateMipmaps();
        return ImageTexture.CreateFromImage(image);
    }
}
