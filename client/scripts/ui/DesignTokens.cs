using Godot;

namespace StellarAllegiance.Ui;

// Single source of truth for the "Stellar Allegiance" design system — the bracket /
// retro-futurism look imported from the Claude Design "System" component library.
//
// Everything chrome-related (panels, buttons, gauges, dividers, text tiers) pulls its
// colour and sizing from here so the UI has one place to retune. Gameplay TEAM identity
// (blue vs red ships, blips, rosters, trails) is deliberately kept separate as
// Faction0/Faction1 — those existing colours are readability-critical and must NOT be
// collapsed into the cyan structural accent.
public static class DesignTokens
{
    // ---- Surfaces ------------------------------------------------------------
    public static readonly Color Void = Color.FromHtml("05070F"); // bg / base
    public static readonly Color Panel = Color.FromHtml("0B1320"); // opaque surface
    public static readonly Color PanelHi = Color.FromHtml("16243A"); // raised surface
    public static readonly Color PanelFill = new(8f / 255f, 14f / 255f, 24f / 255f, 0.60f); // translucent panel body
    public static readonly Color PanelSolid = new(8f / 255f, 14f / 255f, 24f / 255f, 0.88f); // near-opaque panel body — same hue as PanelFill, for surfaces that must stay readable over the live 3D scene
    public static readonly Color Well = new(0.02f, 0.027f, 0.06f, 1f); // recessed data well (≈ Void, opaque)
    public static readonly Color PanelDeep = Color.FromHtml("070B14"); // modal body — between Void and Panel
    public static readonly Color Scrim = new(3f / 255f, 5f / 255f, 11f / 255f, 0.78f); // modal backdrop dim
    public static readonly Color BorderMid = new(120f / 255f, 190f / 255f, 255f / 255f, 0.40f); // emphasised hairline — framed panels and rails that must read over the sector
    public static readonly Color BorderHi = new(120f / 255f, 190f / 255f, 255f / 255f, 0.25f); // strong hairline
    public static readonly Color BorderLo = new(120f / 255f, 190f / 255f, 255f / 255f, 0.16f); // faint hairline

    // ---- Accents -------------------------------------------------------------
    // Structural/chrome accent (token diamonds, brackets, primary buttons, gauge arcs). A single
    // fixed readonly token — the runtime per-faction tint (SetTeamAccentTint) was dead code (no
    // caller ever wired it up), so the mutable/base split it existed for has been collapsed away.
    public static readonly Color TeamAccent = Color.FromHtml("37E0FF");
    public static readonly Color TeamAccentBase = TeamAccent; // alias for existing external readers
    public static readonly Color Secondary = Color.FromHtml("FF9D4D"); // highlight / credits
    public static readonly Color CmdrGold = Color.FromHtml("FFD24D"); // commander authority: CMDR badge, order directives, F3 command selection

    // ---- Text tiers ----------------------------------------------------------
    public static readonly Color TextHi = Color.FromHtml("CFE6F5"); // primary
    public static readonly Color Text2 = Color.FromHtml("7FA6C8"); // secondary
    public static readonly Color TextDim = Color.FromHtml("5A7390"); // dim / captions / disabled

    // ---- Status --------------------------------------------------------------
    public static readonly Color Ok = Color.FromHtml("4DFFA6");
    public static readonly Color Warn = Color.FromHtml("FFB347");
    public static readonly Color Danger = Color.FromHtml("FF5A6A");
    public static readonly Color DangerText = Color.FromHtml("FF8A96"); // danger on dark, for legibility
    public static readonly Color Data = Color.FromHtml("9FD6FF"); // mono telemetry / numbers

    // ---- Flight HUD ----------------------------------------------------------
    // In flight nothing glows: text is pale, gauges are muted, amber means "this needs you" and red means harm.
    public static readonly Color HudText = Color.FromHtml("E9EDF0");
    public static readonly Color HudDim = Color.FromHtml("B4BEC5");
    public static readonly Color HudAttention = Color.FromHtml("EBC888");
    public static readonly Color HudDanger = Color.FromHtml("F39A85");
    public static readonly Color HudOk = Color.FromHtml("ACDCC1");
    public static readonly Color HudShade = Color.FromHtml("0B0E12"); // the dark edge of text and the soft gradients

    public static readonly Color GaugeArmor = Color.FromHtml("86C9A2");
    public static readonly Color GaugeArmorLow = Color.FromHtml("E3B871"); // from half down
    public static readonly Color GaugeCritical = Color.FromHtml("EE8B78"); // armor and fuel at a quarter, energy at a tenth
    public static readonly Color GaugeShield = Color.FromHtml("74C5D6");
    public static readonly Color GaugeFuel = Color.FromHtml("D9A06F"); // and thrust
    public static readonly Color GaugeAmmo = Color.FromHtml("B9D2E6");
    public static readonly Color GaugeEnergy = Color.FromHtml("ABA6E3");
    public static readonly Color GaugeTrack = new(HudText, 0.28f); // under a smooth arc or bar
    public static readonly Color GaugeBlockOff = new(HudText, 0.20f); // an unlit block

    // Names in flight: the team colors, pale enough to read as text. Marks keep Faction0/1.
    public static readonly Color FactionText0 = Color.FromHtml("A9C6EC");
    public static readonly Color FactionText1 = Color.FromHtml("F0B0A1");

    public static Color FactionText(int team) => team == 0 ? FactionText0 : FactionText1;

    // ---- Gameplay team identity (preserved from existing code; NOT the accent) ----
    public static readonly Color Faction0 = new(0.30f, 0.55f, 1.00f); // BLUE
    public static readonly Color Faction1 = new(1.00f, 0.40f, 0.34f); // RED

    public static Color Faction(int team) => team == 0 ? Faction0 : Faction1;

    // ---- Type scale (px) -----------------------------------------------------
    public const int DisplaySize = 34;
    public const int HeroSize = 26; // oversized headline between Title and Display (modal hero lines)
    public const int TitleSize = 22;
    public const int BodySize = 15;
    public const int DataSize = 14; // mono
    public const int LabelSize = 13; // caps + letter-spacing
    public const int CaptionSize = 11; // dense caption / meta row — the sub-Label tier
    public const int MicroSize = 9; // smallest legible tier: unit suffixes, sub-captions

    // Extra per-glyph spacing applied to the caps "Label" style (Saira has no native
    // letter-spacing on Label; we bake it onto a FontVariation in UiFonts).
    public const int LabelLetterSpacing = 2;

    // ---- Geometry ------------------------------------------------------------
    public const float CornerChamfer = 9f; // chamfered button corner cut
    public const float BracketLength = 16f; // corner-bracket arm length on panels
}
