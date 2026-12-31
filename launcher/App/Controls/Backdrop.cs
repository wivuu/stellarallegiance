using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using StellarAllegiance.Launcher.Theme;
using StellarAllegiance.Ui;

namespace StellarAllegiance.Launcher.Controls;

// The launcher's background: a still picture of one of the nebulas behind the game's menus (MenuSky), taken in the game
// (tools/launcher-art). The picture is already darker at the left, top and bottom, where the text is.
public sealed class Backdrop : Control
{
    private readonly Bitmap? _sky;
    private bool _textAtRight;

    public Backdrop()
    {
        IsHitTestVisible = false;
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://StellarLauncher/Assets/menu-sky.png"));
            _sky = new Bitmap(stream);
        }
        catch (Exception)
        {
            _sky = null; // a missing backdrop must never stop the launcher: fall back to flat Void
        }
    }

    // Darker at the right as well, like MenuSky.TextAtRight.
    public bool TextAtRight
    {
        get => _textAtRight;
        set
        {
            _textAtRight = value;
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        var r = new Rect(Bounds.Size);
        context.FillRectangle(Sa.Void, r);
        if (_sky is not null)
            context.DrawImage(_sky, new Rect(_sky.Size), r);
        if (_textAtRight)
            context.FillRectangle(RightShade, r);
    }

    private static readonly LinearGradientBrush RightShade = new()
    {
        StartPoint = new RelativePoint(0.4, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0.7, 0, RelativeUnit.Relative),
        GradientStops = [Stop(0, 0), Stop(0.5, 0.3f), Stop(1, 0.6f)],
    };

    private static GradientStop Stop(double at, float shade) => new(Sa.C(new Godot.Color(DesignTokens.Void, shade)), at);
}
