using Godot;

namespace StellarAllegiance.Ui;

// Saira, the one typeface of the UI, in four weights. Digits are all equally wide, so that a changing number doesn't
// shift its neighbors.
//
// Both fonts ship as VARIABLE TTFs; Godot picks the weight through a FontVariation, so there are no files per weight.
// Saira has no symbols (★ ▲ ◆ ▸): those come from JetBrains Mono, and what that lacks from the system.
//
// Loads tolerate a missing import (first checkout before `godot --headless --import`) by falling back to the engine
// font, so the UI still renders.
public static class UiFonts
{
    private const string SairaPath = "res://assets/fonts/saira.ttf";
    private const string SymbolPath = "res://assets/fonts/jetbrains-mono.ttf";

    // The symbols the interface uses that JetBrains Mono lacks too. They come from the system's fonts, and finding one
    // takes up to 30 ms the first time, so RenderWarmup draws them behind the menus. Includes the `glyph:` of hulls and
    // cargo (server/Content/core).
    public const string Symbols = "₡↺⊕⊘⊞▣◈◉○◒◓◣◰◷★⚙⚛⚿✎✓✦❖⬟⬡⬢＋▶▲◆◇●";

    public static Font Light { get; private set; } = null!; // 300, large names and numbers
    public static Font Regular { get; private set; } = null!; // 400, everything else
    public static Font Medium { get; private set; } = null!; // 500, names in lists and the current page
    public static Font Semi { get; private set; } = null!; // 600, names over the flight view

    private static bool _loaded;

    public static void EnsureLoaded()
    {
        if (_loaded)
            return;
        _loaded = true;

        Font fallback = ThemeDB.Singleton.FallbackFont;
        Font saira = LoadOrFallback(SairaPath, fallback);
        var symbols = new Godot.Collections.Array<Font> { LoadOrFallback(SymbolPath, fallback) };

        Light = Weight(saira, symbols, 300);
        Regular = Weight(saira, symbols, 400);
        Medium = Weight(saira, symbols, 500);
        Semi = Weight(saira, symbols, 600);
    }

    // With extra space between the letters (px), which a Label can't do by itself.
    public static Font Spaced(Font font, int spacing)
    {
        var v = new FontVariation { BaseFont = font };
        v.SetSpacing(TextServer.SpacingType.Glyph, spacing);
        return v;
    }

    private static Font LoadOrFallback(string resPath, Font fallback)
    {
        if (ResourceLoader.Exists(resPath) && GD.Load(resPath) is FontFile f)
            return f;
        Log.Warn($"[UiFonts] font not imported yet: {resPath} (run `godot --headless --import`)");
        return fallback;
    }

    private static Font Weight(Font baseFont, Godot.Collections.Array<Font> symbols, int wght)
    {
        var v = new FontVariation
        {
            BaseFont = baseFont,
            Fallbacks = symbols,
            OpentypeFeatures = new Godot.Collections.Dictionary { { TnumTag, 1 } },
        };
        v.SetVariationOpentype(new Godot.Collections.Dictionary { { WghtTag, wght } });
        return v;
    }

    // OpenType tags packed big-endian. Computed here because TextServer.NameToTag is an instance (server) method.
    private const long WghtTag = ('w' << 24) | ('g' << 16) | ('h' << 8) | 't';
    private const long TnumTag = ('t' << 24) | ('n' << 16) | ('u' << 8) | 'm';
}
