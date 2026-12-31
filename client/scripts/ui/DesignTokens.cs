using Godot;

namespace StellarAllegiance.Ui;

// The colors and sizes of the whole UI, in flight and in the menus (DESIGN.md).
//
// Nothing glows. Text is pale on near-black, lines are thin, and color is only a small mark: amber means "this needs
// you", red means harm, blue and red are the teams.
public static class DesignTokens
{
    // ---- Text ----------------------------------------------------------------
    public static readonly Color TextHi = Color.FromHtml("E9EDF0"); // names, numbers, what matters now
    public static readonly Color TextIdle = Color.FromHtml("D3DADF"); // something you can press
    public static readonly Color Text2 = Color.FromHtml("B4BEC5"); // captions, units, column heads
    public static readonly Color TextDim = Color.FromHtml("8B959D"); // cannot be used now

    // ---- Surfaces ------------------------------------------------------------
    public static readonly Color Void = Color.FromHtml("0B0E12"); // the background, the dark edge of text, soft gradients
    public static readonly Color Panel = Color.FromHtml("12171D"); // opaque, on top of the background
    public static readonly Color PanelDeep = Color.FromHtml("0E1217"); // a dialog's body
    public static readonly Color PanelFill = new(Void, 0.60f); // over a scene that may show through
    public static readonly Color PanelSolid = new(Void, 0.88f); // over a scene where text must stay readable
    public static readonly Color Well = Color.FromHtml("080A0D"); // darker than the background
    public static readonly Color Scrim = new(Void, 0.78f); // behind a dialog

    // ---- Lines ---------------------------------------------------------------
    public static readonly Color BorderLo = new(TextHi, 0.10f); // between rows
    public static readonly Color BorderHi = new(TextHi, 0.22f); // under a heading
    public static readonly Color BorderMid = new(TextHi, 0.40f); // under a field you can type in

    // ---- Marks ---------------------------------------------------------------
    public static readonly Color Accent = TextHi; // what is on, chosen or filled: pale like the text, never a team color
    public static readonly Color Hover = new(TextHi, 0.08f); // behind a row or button under the mouse
    public static readonly Color Selected = new(TextHi, 0.16f); // behind the chosen one

    public static readonly Color Ok = Color.FromHtml("ACDCC1"); // good news
    public static readonly Color Warn = Color.FromHtml("EBC888"); // this needs you; the commander's orders too
    public static readonly Color Danger = Color.FromHtml("F39A85"); // harm, and what can't be undone

    // ---- Gauges --------------------------------------------------------------
    public static readonly Color GaugeArmor = Color.FromHtml("86C9A2");
    public static readonly Color GaugeArmorLow = Color.FromHtml("E3B871"); // from half down
    public static readonly Color GaugeCritical = Color.FromHtml("EE8B78"); // armor and fuel at a quarter, energy at a tenth
    public static readonly Color GaugeShield = Color.FromHtml("74C5D6");
    public static readonly Color GaugeFuel = Color.FromHtml("D9A06F"); // and thrust
    public static readonly Color GaugeAmmo = Color.FromHtml("B9D2E6"); // and signature, scan range
    public static readonly Color GaugeEnergy = Color.FromHtml("ABA6E3");
    public static readonly Color GaugeTrack = new(TextHi, 0.28f); // under a smooth arc or bar
    public static readonly Color GaugeBlockOff = new(TextHi, 0.20f); // an unlit block

    // ---- Teams ---------------------------------------------------------------
    // Marks, blips and trails. Names use the paler FactionText, which reads as text.
    // The first two are blue and red unless the player picked other ones (settings, HUD). The rest differ in lightness as
    // well as hue, for the color-blind. Marks for what is out there, and lighter ones for names.
    private static (Color Mark, Color Text)[] _sides = Sides(UserPrefs.TeamColors);

    public static Color Faction0 => Faction(0);
    public static Color Faction1 => Faction(1);
    public static Color FactionText0 => FactionText(0);
    public static Color FactionText1 => FactionText(1);

    public static Color Faction(int team) => team >= 0 && team < _sides.Length ? _sides[team].Mark : Text2;

    public static Color FactionText(int team) => team >= 0 && team < _sides.Length ? _sides[team].Text : Text2;

    public static void UseTeamColors(UserPrefs.TeamColorPair pair) => _sides = Sides(pair);

    private static (Color Mark, Color Text)[] Sides(UserPrefs.TeamColorPair pair)
    {
        var blue = (new Color(0.30f, 0.55f, 1.00f), Color.FromHtml("A9C6EC"));
        var red = (new Color(1.00f, 0.40f, 0.34f), Color.FromHtml("F0B0A1"));
        var gold = Side("FFE140", "F2E3A2");
        var violet = Side("D68CFF", "DFC4F2");
        var green = Side("9BE88A", "C3E6B9");
        var magenta = Side("E03BAE", "EBA6D3");
        return pair switch
        {
            UserPrefs.TeamColorPair.BlueOrange =>
            [
                blue,
                (new Color(1.00f, 0.58f, 0.16f), Color.FromHtml("F2BE8C")),
                Side("FFF799", "F5F0C4"),
                violet,
                Side("5FA64C", "AFD4A5"),
                magenta,
            ],
            UserPrefs.TeamColorPair.TealPink =>
            [
                (new Color(0.22f, 0.80f, 0.68f), Color.FromHtml("98DCCD")),
                (new Color(1.00f, 0.42f, 0.74f), Color.FromHtml("EFAFD2")),
                Side("FFDC99", "F5E4C3"),
                Side("3F7DFF", "A3BFF0"),
                Side("7DF040", "BDE8A2"),
                Side("E0482D", "EBA595"),
            ],
            _ => [blue, red, gold, violet, green, magenta],
        };

        static (Color, Color) Side(string mark, string text) => (Color.FromHtml(mark), Color.FromHtml(text));
    }

    // ---- Type scale (px), of the menus. HudDraw has the flight HUD's ----------
    public const int DisplaySize = 40; // the one large name on a screen
    public const int HeroSize = 27; // a screen's or dialog's title
    public const int TitleSize = 21; // a team, a map, the main button
    public const int NameSize = 17; // the name in a row
    public const int BodySize = 16;
    public const int DataSize = 15; // values in dense lists
    public const int LabelSize = 14; // captions, column heads
    public const int CaptionSize = 13;
    public const int MicroSize = 12; // key caps, units
}
