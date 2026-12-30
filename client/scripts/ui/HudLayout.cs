using Godot;

namespace StellarAllegiance.Ui;

// Where the parts of the flight HUD go, so that no two of them share a place. Drawn for 1920 × 1080: the corners hang on
// the edges, the middle column on the center and the bottom edge. On a smaller canvas, down to the 1600 × 900 UserPrefs
// allows, the ring and the target display shrink to fit; text never does.
public static class HudLayout
{
    // Distance of the corner texts from the edges.
    public const float Side = 64f;
    public const float Top = 28f;
    public const float Bottom = 40f;

    // The sector map, the weapons list and the texts at the top: how large they are.
    public const float MapWidth = 196f;
    public const float MapHeight = 140f; // the sector's name stands above this
    public const float WeaponsWidth = 280f;
    public const float WeaponsRow = 23f;
    public const float TopTextHeight = 66f; // three lines

    // The gauge ring at full size.
    public const float RingInner = 150f;
    public const float RingOuter = 212f;

    // How much of its designed size the middle column gets.
    public static float Fit(Vector2 view) => Mathf.Clamp(Mathf.Min(view.X / 1920f, view.Y / 1080f), 0.6f, 1f);

    // Warnings stack upward from just above the ring, under the chat.
    public const float WarningStep = 24f;

    public const float ChatTop = 14f;

    public static float ChatLineHeight(int textSize) => textSize * 1.62f;

    // How many of the chat lines the player wants leave room for three warnings and the chat entry.
    public static int ChatLines(Vector2 view, int wanted, int textSize) =>
        Mathf.Clamp((int)((Warning(view, 2).Y - 62f - ChatTop) / ChatLineHeight(textSize)), 1, wanted);

    public static Vector2 Warning(Vector2 view, int line) =>
        new(view.X * 0.5f, view.Y * 0.5f - RingOuter * Fit(view) - 62f - line * WarningStep);

    // One short line between the ring and the target display.
    public static Vector2 Note(Vector2 view) => new(view.X * 0.5f, view.Y * 0.5f + RingOuter * Fit(view) + 44f);

    // A countdown right under the crosshair, inside the ring.
    public static Vector2 Countdown(Vector2 view) => new(view.X * 0.5f, view.Y * 0.5f + 44f);

    // The target display: 280 × 240 for the two arcs and the model, with text columns on both sides.
    public static Rect2 Target(Vector2 view)
    {
        Vector2 size = TargetSize * Fit(view);
        return new Rect2(new Vector2((view.X - size.X) * 0.5f, view.Y - 30f * Fit(view) - size.Y), size);
    }

    // Beside the sector map instead, while the zoom scope covers the bottom center.
    public static Rect2 TargetAside(Vector2 view)
    {
        Rect2 at = Target(view);
        float shrunk = 1f - Fit(view); // less room there: closer to the map, and lower to clear the scope
        at.Position = new Vector2(440f - 320f * shrunk, at.Position.Y + 120f * shrunk);
        return at;
    }

    public static readonly Vector2 TargetSize = new(280f, 240f);
}
