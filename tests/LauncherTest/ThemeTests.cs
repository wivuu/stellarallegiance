using Godot;
using StellarAllegiance.Ui;

// The stand-in for Godot.Color that the game's DesignTokens.cs, which the launcher compiles too, is written against
// (launcher/Core/Theme/GodotColorShim.cs).
static class ThemeTests
{
    public static void Run()
    {
        T.Section("GodotColorShim");

        T.Check(DesignTokens.Void is { R8: 11, G8: 14, B8: 18, A8: 255 }, "Void is 0B0E12, opaque, in 8-bit channels");
        T.Check(Approx(DesignTokens.PanelFill.A, 0.60f), "PanelFill alpha ≈ 0.60");
        T.Eq("e9edf0", DesignTokens.Accent.ToHtml(false), "Accent.ToHtml(false) is lowercase, no alpha");

        T.Check(Color.FromHtml("05070F") == Color.FromHtml("#05070F"), "FromHtml: RRGGBB with/without leading #");
        T.Check(
            Color.FromHtml("05070Fcc") == Color.FromHtml("#05070FCC"),
            "FromHtml: RRGGBBAA with/without #, case-insensitive"
        );
        T.Check(Color.FromHtml("abc") == Color.FromHtml("aabbcc"), "FromHtml: RGB shorthand doubles each digit");
        T.Check(
            Color.FromHtml("#abcd") == Color.FromHtml("aabbccdd"),
            "FromHtml: RGBA shorthand with #, doubles each digit"
        );
        T.Check(Color.FromHtml("ABC") == Color.FromHtml("abc"), "FromHtml is case-insensitive");

        foreach (string bad in new[] { "", "#", "12", "12345", "1234567", "zzzzzz", "#gggggg", "12 456" })
        {
            bool threw = false;
            try
            {
                Color.FromHtml(bad);
            }
            catch (ArgumentException)
            {
                threw = true;
            }
            T.Check(threw, $"FromHtml(\"{bad}\") rejects a bad token");
        }

        var replaced = new Color(DesignTokens.BorderLo, 0.4f);
        T.Check(
            Approx(replaced.A, 0.4f),
            "Color(from, alpha) REPLACES alpha (0.4), it does not multiply BorderLo's own 0.10"
        );
        T.Check(
            Approx(replaced.R, DesignTokens.BorderLo.R)
                && Approx(replaced.G, DesignTokens.BorderLo.G)
                && Approx(replaced.B, DesignTokens.BorderLo.B),
            "…and keeps the source RGB"
        );

        var black = new Color(0f, 0f, 0f, 0f);
        var white = new Color(1f, 1f, 1f, 1f);
        T.Check(black.Lerp(white, 0f) == black, "Lerp at weight 0 is the start colour");
        T.Check(black.Lerp(white, 1f) == white, "Lerp at weight 1 is the end colour");
        var mid = black.Lerp(white, 0.5f);
        T.Check(
            Approx(mid.R, 0.5f) && Approx(mid.G, 0.5f) && Approx(mid.B, 0.5f) && Approx(mid.A, 0.5f),
            "Lerp at weight 0.5 is the midpoint, alpha included"
        );

        T.Eq(0xFFFF0000u, new Color(1f, 0f, 0f, 1f).ToArgb32(), "ToArgb32 is 0xAARRGGBB (opaque red)");
        T.Eq(
            0x80102030u,
            new Color(0x10 / 255f, 0x20 / 255f, 0x30 / 255f, 0x80 / 255f).ToArgb32(),
            "ToArgb32 packs each channel in place"
        );

        T.Check(new Color(0.1f, 0.2f, 0.3f, 0.4f) == new Color(0.1f, 0.2f, 0.3f, 0.4f), "value equality via ==");
        T.Check(new Color(0.1f, 0.2f, 0.3f, 0.4f) != new Color(0.1f, 0.2f, 0.3f, 0.9f), "value inequality via !=");
        T.Eq(
            new Color(0.1f, 0.2f, 0.3f, 0.4f).GetHashCode(),
            new Color(0.1f, 0.2f, 0.3f, 0.4f).GetHashCode(),
            "equal colours hash the same"
        );
        T.Check(new Color(0.1f, 0.2f, 0.3f, 0.4f).ToString().Contains("0.1"), "ToString is readable");
    }

    private static bool Approx(float a, float b) => MathF.Abs(a - b) < 0.0005f;
}
