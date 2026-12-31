using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using StellarAllegiance.Launcher.Theme;
using StellarAllegiance.Ui;
using GColor = Godot.Color;
using TextStyle = StellarAllegiance.Launcher.Theme.TextStyle;

namespace StellarAllegiance.Launcher.Controls;

public enum ButtonVariant
{
    Primary, // a pale line around it: the one thing to do now
    Secondary, // text; a light fill under the mouse
    Ghost, // the same, smaller and in the captions' color, for what matters less
    Icon, // square, for a single symbol
}

// Port of the game's FlatButton (client/scripts/ui/FlatButton.cs): same variants, same fills, same easing under the
// mouse. It paints itself (custom Render); the template is just a content presenter. No click sound: the launcher is
// silent.
public sealed class FlatButton : Button
{
    private const double HoverPerSecond = 8;
    private static readonly GColor White = new(1f, 1f, 1f);

    private readonly ButtonVariant _variant;
    private readonly KeyCap _key = new() { IsVisible = false };
    private readonly TextBlock _label;
    private readonly SaIcon _icon = new() { VerticalAlignment = VerticalAlignment.Center, IsVisible = false };
    private readonly DispatcherTimer _timer;
    private bool _selected;
    private float _hover; // 0..1, eased
    private DateTime _lastTick;

    public FlatButton(ButtonVariant variant = ButtonVariant.Secondary)
    {
        _variant = variant;
        _label = Sa.Text("", variant == ButtonVariant.Ghost ? TextStyle.Caption : TextStyle.Body);
        if (variant == ButtonVariant.Primary)
            _label.FontWeight = FontWeight.Medium;
        _label.VerticalAlignment = VerticalAlignment.Center;
        // Hidden until it has text (see Label): a VISIBLE empty caption still costs the row its spacing, which would
        // push the symbol of a button without text off center.
        _label.IsVisible = false;
        _icon.Width = _icon.Height = _label.FontSize * 0.75;
        Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 9,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _key, _label, _icon },
        };
        Template = new FuncControlTemplate<FlatButton>(
            (_, scope) =>
                new ContentPresenter
                {
                    Name = "PART_ContentPresenter",
                    [!ContentPresenter.ContentProperty] = this[!ContentProperty],
                    [!ContentPresenter.PaddingProperty] = this[!PaddingProperty],
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    Background = Brushes.Transparent, // the whole shape is clickable, not just the glyphs
                }.RegisterInNameScope(scope)
        );
        // Render draws the keyboard focus itself, just outside the button like the game does. Avalonia's own would be cut
        // off at the button's edges.
        FocusAdorner = new FuncTemplate<Control>(() => new Control());
        ClipToBounds = false;
        Cursor = new Cursor(StandardCursorType.Hand);
        Padding = new Thickness(variant == ButtonVariant.Icon ? 0 : 14, 0);
        (MinWidth, MinHeight) = variant switch
        {
            ButtonVariant.Primary => (170, 46),
            ButtonVariant.Ghost => (0, 28),
            ButtonVariant.Icon => (34, 34),
            _ => (0, 40),
        };
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, OnTick);
        _timer.Stop();
        Paint();
    }

    // The chosen one of a row.
    public bool Selected
    {
        get => _selected;
        set
        {
            _selected = value;
            Paint();
        }
    }

    public string Label
    {
        get => _label.Text ?? "";
        set
        {
            _label.Text = value;
            _label.IsVisible = value.Length > 0;
        }
    }

    // The key that does the same, as a cap before the text.
    public string Keys
    {
        set
        {
            _key.Text = value;
            _key.IsVisible = value.Length > 0;
        }
    }

    public SaIconKind Icon
    {
        set
        {
            _icon.Kind = value;
            _icon.IsVisible = value != SaIconKind.None;
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsEnabledProperty || change.Property == IsFocusedProperty)
            Paint();
        else if (change.Property == IsPointerOverProperty)
        {
            _lastTick = DateTime.UtcNow;
            _timer.Start();
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        var now = DateTime.UtcNow;
        float step = (float)((now - _lastTick).TotalSeconds * HoverPerSecond);
        _lastTick = now;
        float target = IsEnabled && IsPointerOver ? 1 : 0;
        _hover = target > _hover ? Math.Min(target, _hover + step) : Math.Max(target, _hover - step);
        if (_hover == target)
            _timer.Stop();
        Paint();
    }

    private void Paint()
    {
        GColor text = _variant switch
        {
            ButtonVariant.Primary => DesignTokens.TextHi,
            ButtonVariant.Ghost => DesignTokens.Text2,
            _ => DesignTokens.TextIdle,
        };
        text = IsEnabled ? text.Lerp(White, _selected ? 1 : _hover) : DesignTokens.TextDim;
        _label.Foreground = _icon.Foreground = Sa.B(text);
        _key.Solid = IsEnabled;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var r = new Rect(Bounds.Size);
        bool primary = _variant == ButtonVariant.Primary;
        float fill = primary ? 0.13f + 0.11f * _hover : 0.10f * _hover;
        if (_selected)
            fill = Math.Max(fill, DesignTokens.Selected.A);
        if (!IsEnabled)
            fill = primary ? 0.04f : 0;
        context.FillRectangle(Sa.B(DesignTokens.TextHi, fill), r);
        if (primary)
            UiGeometry.HairlineFrame(
                context,
                r,
                Sa.B(DesignTokens.TextHi, IsEnabled ? 0.60f : 0.18f),
                UiGeometry.Hairline(this)
            );
        if (Classes.Contains(":focus-visible")) // only when the keyboard moved the focus here
            UiGeometry.HairlineFrame(context, r.Inflate(2), Sa.B(White), 1.5);
    }
}

// The name of a key as a small key cap (the game's UiDraw.KeyCap): filled, or only its outline while the key does
// nothing.
public sealed class KeyCap : Border
{
    private readonly TextBlock _text = Sa.Text("", TextStyle.Micro);

    public KeyCap()
    {
        Height = MinWidth = 20;
        Padding = new Thickness(6, 0);
        CornerRadius = new CornerRadius(3);
        BorderThickness = new Thickness(1);
        VerticalAlignment = VerticalAlignment.Center;
        _text.HorizontalAlignment = HorizontalAlignment.Center;
        _text.VerticalAlignment = VerticalAlignment.Center;
        Child = _text;
    }

    public string Text
    {
        set => _text.Text = value;
    }

    public bool Solid
    {
        set
        {
            Background = value ? Sa.TextHi : null;
            BorderBrush = value ? Sa.TextHi : Sa.B(DesignTokens.TextHi, 0.25f);
            _text.Foreground = value ? Sa.Void : Sa.B(DesignTokens.TextDim);
        }
    }
}
