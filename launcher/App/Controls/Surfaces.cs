using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using StellarAllegiance.Launcher.Flow;
using StellarAllegiance.Launcher.Theme;
using StellarAllegiance.Ui;
using TextStyle = StellarAllegiance.Launcher.Theme.TextStyle;

namespace StellarAllegiance.Launcher.Controls;

// Ports of the game's surfaces and feedback (client/scripts/ui/Surfaces.cs, DataFeedback.cs). There are no boxes: a
// dialog has a dark body, a section has a heading and a thin line.

// The body of a dialog: dark, with a thin line around it, or it wouldn't stand out from what it covers.
public sealed class SoftPanel : Border
{
    public SoftPanel()
    {
        Background = Sa.PanelDeep;
        BorderBrush = Sa.BorderLo;
        BorderThickness = new Thickness(1);
        Padding = new Thickness(24);
    }
}

// A group with a heading: the title, a thin line under it, then the content.
public sealed class SectionPanel : DockPanel
{
    private readonly TextBlock _title = Sa.Text("", TextStyle.Label);

    public SectionPanel(Control content)
    {
        var head = new Border
        {
            BorderBrush = Sa.BorderHi,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(0, 0, 0, 8),
            Margin = new Thickness(0, 0, 0, 12),
            Child = _title,
        };
        SetDock(head, Dock.Top);
        Children.Add(head);
        Children.Add(content);
    }

    public string Title
    {
        set => _title.Text = value;
    }
}

// A thin line between two groups, with room around it.
public sealed class LineDivider : Border
{
    public LineDivider()
    {
        Height = 1;
        Margin = new Thickness(0, 7, 0, 8);
        Background = Sa.BorderLo;
    }
}

// A state: a small dot in its color, then the words.
public sealed class StatusPill : StackPanel
{
    private readonly Ellipse _dot = new()
    {
        Width = 6,
        Height = 6,
        VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly TextBlock _text = Sa.Text("", TextStyle.Label);

    public StatusPill()
    {
        Orientation = Orientation.Horizontal;
        Spacing = 8;
        Children.Add(_dot);
        Children.Add(_text);
    }

    public void Configure(string text, Tone tone)
    {
        IsVisible = text.Length > 0;
        _text.Text = text;
        _text.Foreground = tone == Tone.Neutral ? Sa.Text2 : Sa.TextHi;
        _dot.Fill = Sa.B(Sa.ToneColor(tone));
    }
}

// Something the player must read: a line in the color of its kind at the left, the headline, then what to do.
public sealed class AlertBox : Border
{
    private readonly TextBlock _title = Sa.Text("", TextStyle.Name);
    private readonly TextBlock _body = Sa.Text("", TextStyle.Label);

    public AlertBox()
    {
        Padding = new Thickness(14, 10, 12, 10);
        BorderThickness = new Thickness(2, 0, 0, 0);
        _title.TextWrapping = TextWrapping.Wrap;
        _body.TextWrapping = TextWrapping.Wrap;
        Child = new StackPanel { Spacing = 2, Children = { _title, _body } };
    }

    public void Configure(AlertView alert)
    {
        var color = Sa.ToneColor(alert.Tone);
        _title.Text = alert.Title;
        _title.Foreground = Sa.B(color);
        _body.Text = alert.Body;
        _body.IsVisible = alert.Body.Length > 0;
        Background = Sa.B(color, 0.07f);
        BorderBrush = Sa.B(color);
    }
}
