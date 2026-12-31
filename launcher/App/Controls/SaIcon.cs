using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace StellarAllegiance.Launcher.Controls;

public enum SaIconKind
{
    None,
    Cross, // ✕ close
    Gear, // ⚙ settings (drawn as sliders)
    Minimize,
    External, // ↗ opens outside the launcher
}

// The few symbols of the launcher as VECTOR shapes, in the thin strokes of the game's UiIcons. Saira contains none of
// ✕ ⚙ ↗, so as text they would fall back to whatever the OS has: a different look per platform, or tofu on a minimal
// Linux install. Drawn shapes look the same everywhere and stay crisp at any scale.
public sealed class SaIcon : Control
{
    public static readonly StyledProperty<SaIconKind> KindProperty = AvaloniaProperty.Register<SaIcon, SaIconKind>(
        nameof(Kind)
    );
    public static readonly StyledProperty<IBrush?> ForegroundProperty = AvaloniaProperty.Register<SaIcon, IBrush?>(
        nameof(Foreground)
    );

    static SaIcon()
    {
        AffectsRender<SaIcon>(KindProperty, ForegroundProperty);
    }

    public SaIconKind Kind
    {
        get => GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        if (Kind == SaIconKind.None || Foreground is not { } brush)
            return;
        double s = Math.Min(Bounds.Width, Bounds.Height);
        if (s <= 0)
            return;
        var c = new Point(Bounds.Width / 2, Bounds.Height / 2);
        double stroke = Math.Max(1.25, s * 0.1);
        var pen = new Pen(brush, stroke, lineCap: PenLineCap.Square, lineJoin: PenLineJoin.Miter);
        double h = s / 2;

        switch (Kind)
        {
            case SaIconKind.Cross:
                context.DrawLine(pen, At(-0.55, -0.55), At(0.55, 0.55));
                context.DrawLine(pen, At(-0.55, 0.55), At(0.55, -0.55));
                break;
            case SaIconKind.Minimize:
                context.DrawLine(pen, At(-0.6, 0.45), At(0.6, 0.45));
                break;
            case SaIconKind.External:
                context.DrawLine(pen, At(-0.5, 0.5), At(0.5, -0.5));
                context.DrawLine(pen, At(-0.1, -0.5), At(0.5, -0.5));
                context.DrawLine(pen, At(0.5, -0.5), At(0.5, 0.1));
                break;
            case SaIconKind.Gear:
                // "Settings" as three sliders: a toothed cog turns to mush at 12px, and a ring with four
                // ticks reads as a targeting reticle — which in THIS game means something else entirely.
                foreach (var (y, knob) in new[] { (-0.55, 0.35), (0.0, -0.3), (0.55, 0.15) })
                {
                    context.DrawLine(pen, At(-0.8, y), At(0.8, y));
                    context.FillRectangle(
                        brush,
                        new Rect(c.X + (knob - 0.17) * h, c.Y + (y - 0.24) * h, 0.34 * h, 0.48 * h)
                    );
                }
                break;
        }

        Point At(double x, double y) => new(c.X + x * h, c.Y + y * h);
    }
}
