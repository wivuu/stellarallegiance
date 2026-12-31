using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using StellarAllegiance.Launcher.Controls;
using StellarAllegiance.Launcher.Flow;
using StellarAllegiance.Launcher.Theme;
using TextStyle = StellarAllegiance.Launcher.Theme.TextStyle;

namespace StellarAllegiance.Launcher.Views;

// `--launcher-showcase` — every ported component in every variant, on one page. Compare it with the game's UiShowcase
// (F9 in-game, or `--ui-showcase`) whenever a token or a component changes. Add new launcher controls here.
public sealed class ShowcaseWindow : Window
{
    public ShowcaseWindow()
    {
        Title = "Stellar Allegiance launcher showcase";
        Width = 1100;
        Height = 860;
        Background = Sa.Void;
        UseLayoutRounding = true;
        FontFamily = Sa.Saira;

        var page = new StackPanel { Spacing = 24, Margin = new Thickness(40) };
        page.Children.Add(Sa.Text("The parts of the launcher", TextStyle.Display));

        var type = new StackPanel { Spacing = 4 };
        foreach (var style in Enum.GetValues<TextStyle>())
            type.Children.Add(Sa.Text($"{style} {TextStyleTable.Get(style).SizePx}, 0123456789", style));

        var buttons = Wrap();
        foreach (var variant in Enum.GetValues<ButtonVariant>())
        foreach (bool enabled in new[] { true, false })
        {
            bool icon = variant == ButtonVariant.Icon;
            buttons.Children.Add(
                Pad(
                    new FlatButton(variant)
                    {
                        Label =
                            icon ? ""
                            : enabled ? variant.ToString()
                            : "Can't be used",
                        Icon = icon ? SaIconKind.Gear : SaIconKind.None,
                        Keys = variant == ButtonVariant.Primary ? "Enter" : "",
                        IsEnabled = enabled,
                    }
                )
            );
        }
        buttons.Children.Add(Pad(new FlatButton { Label = "Chosen", Selected = true }));

        var states = Wrap();
        foreach (var tone in Enum.GetValues<Tone>())
        {
            var pill = new StatusPill();
            pill.Configure(tone.ToString(), tone);
            states.Children.Add(Pad(pill));
        }

        var icons = Wrap();
        foreach (var kind in Enum.GetValues<SaIconKind>().Where(k => k != SaIconKind.None))
            icons.Children.Add(
                Pad(
                    new SaIcon
                    {
                        Kind = kind,
                        Width = 18,
                        Height = 18,
                        Foreground = Sa.TextIdle,
                    }
                )
            );

        var bars = new StackPanel { Spacing = 16 };
        foreach (var mode in new[] { BarMode.Fill, BarMode.Sweep })
        {
            var bar = new ProgressSweepBar();
            bar.Configure(mode, 62);
            bars.Children.Add(bar);
        }

        var alerts = new StackPanel { Spacing = 10 };
        foreach (var tone in new[] { Tone.Danger, Tone.Warn })
        {
            var alert = new AlertBox();
            alert.Configure(new AlertView(tone, "What happened", "What to do about it, wrapped when it runs long enough."));
            alerts.Children.Add(alert);
        }

        var left = new StackPanel { Spacing = 24 };
        left.Children.Add(Section("Text", type));
        left.Children.Add(Section("Progress", bars));
        left.Children.Add(Section("Alerts", alerts));
        var right = new StackPanel { Spacing = 24 };
        right.Children.Add(Section("Buttons", buttons));
        right.Children.Add(Section("States", states));
        right.Children.Add(Section("Icons", icons));
        right.Children.Add(Section("A dialog's body", new SoftPanel { Child = Sa.Text("SoftPanel", TextStyle.Body) }));
        Grid.SetColumn(right, 1);
        page.Children.Add(
            new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,*"),
                ColumnSpacing = 60,
                Children = { left, right },
            }
        );

        Content = new Panel
        {
            Children =
            {
                new Backdrop { TextAtRight = true },
                new ScrollViewer { Content = page },
            },
        };
    }

    private static SectionPanel Section(string title, Control content) => new(content) { Title = title };

    private static WrapPanel Wrap() => new() { Orientation = Orientation.Horizontal };

    private static Control Pad(Control control)
    {
        control.Margin = new Thickness(0, 0, 16, 10);
        return control;
    }
}
