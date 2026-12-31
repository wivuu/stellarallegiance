using Avalonia;
using Avalonia.Media;

namespace StellarAllegiance.Launcher.Controls;

// Crisp thin lines, the launcher's counterpart of the game's UiDraw.Frame (client/scripts/ui/UiDraw.cs).
public static class UiGeometry
{
    // One device pixel (or a whole number of them on >2x displays) expressed in DIPs, so a "1px hairline"
    // is exactly that on every scale factor instead of a blurry 1.25px smear.
    public static double Hairline(Visual visual)
    {
        double scale = Avalonia.Controls.TopLevel.GetTopLevel(visual)?.RenderScaling ?? 1.0;
        return Math.Max(1, Math.Floor(scale)) / scale;
    }

    // Axis-aligned 1px frame, drawn as four filled strips on pixel boundaries (a stroked rect would
    // straddle pixels and anti-alias into two half-bright rows).
    public static void HairlineFrame(DrawingContext context, Rect r, IBrush brush, double t)
    {
        context.FillRectangle(brush, new Rect(r.X, r.Y, r.Width, t));
        context.FillRectangle(brush, new Rect(r.X, r.Bottom - t, r.Width, t));
        context.FillRectangle(brush, new Rect(r.X, r.Y + t, t, r.Height - 2 * t));
        context.FillRectangle(brush, new Rect(r.Right - t, r.Y + t, t, r.Height - 2 * t));
    }
}
