using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using StellarAllegiance.Launcher.Flow;
using StellarAllegiance.Launcher.Theme;
using StellarAllegiance.Ui;

namespace StellarAllegiance.Launcher.Controls;

// Port of the game's ProgressSweepBar (client/scripts/ui/ConnectFeedback.cs), thinner: a square-ended bar —
// BorderLo track, pale fill — plus, while indeterminate, a soft highlight band sweeping left→right:
// 40% of the width, 1.6 s per pass, brightest in the middle.
// The animation timer only runs while the bar is visible AND sweeping; a hidden launcher burns no CPU.
public sealed class ProgressSweepBar : Control
{
    private const double SweepSeconds = 1.6;
    private const double BandFraction = 0.4;

    private static readonly LinearGradientBrush Band = new()
    {
        StartPoint = RelativePoint.TopLeft,
        EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
        GradientStops = [Stop(0, 0), Stop(0.5, 0.6f), Stop(1, 0)],
    };

    private readonly DispatcherTimer _timer;
    private readonly DateTime _epoch = DateTime.UtcNow;
    private BarMode _mode = BarMode.Hidden;
    private double _percent;

    public ProgressSweepBar()
    {
        Height = 3;
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, (_, _) =>
        {
            if (IsEffectivelyVisible)
                InvalidateVisual();
            else
                UpdateTimer(); // window hidden: stop; Configure() restarts us with the next view
        });
    }

    public void Configure(BarMode mode, int percent)
    {
        _mode = mode;
        _percent = Math.Clamp(percent, 0, 100) / 100.0;
        Opacity = mode == BarMode.Hidden ? 0 : 1; // keep the layout slot so the column does not jump
        UpdateTimer();
        InvalidateVisual();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateTimer();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _timer.Stop();
    }

    private void UpdateTimer()
    {
        bool animate = _mode == BarMode.Sweep && IsEffectivelyVisible;
        if (animate && !_timer.IsEnabled)
            _timer.Start();
        else if (!animate)
            _timer.Stop();
    }

    public override void Render(DrawingContext context)
    {
        if (_mode == BarMode.Hidden)
            return;
        var r = new Rect(Bounds.Size);
        context.FillRectangle(Sa.BorderLo, r);

        if (_mode == BarMode.Fill)
        {
            context.FillRectangle(Sa.TextHi, new Rect(0, 0, Math.Round(r.Width * _percent), r.Height));
            return;
        }
        double band = r.Width * BandFraction;
        double t = (DateTime.UtcNow - _epoch).TotalSeconds % SweepSeconds / SweepSeconds;
        using (context.PushClip(r))
            context.FillRectangle(Band, new Rect(-band + (r.Width + band) * t, 0, band, r.Height));
    }

    private static GradientStop Stop(double at, float alpha) => new(Sa.C(new Godot.Color(DesignTokens.TextHi, alpha)), at);
}
