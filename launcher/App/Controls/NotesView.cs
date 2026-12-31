using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using StellarAllegiance.Launcher.Notes;
using StellarAllegiance.Launcher.Theme;
using StellarAllegiance.Launcher.Update;
using StellarAllegiance.Ui;
using TextStyle = StellarAllegiance.Launcher.Theme.TextStyle;

namespace StellarAllegiance.Launcher.Controls;

// Renders release notes (GitHub release bodies carried in the Velopack feed — UNTRUSTED text) from the
// small block model NotesParser produces. Built in code, inline by inline: no markdown library, no HTML,
// and links are styled text only — nothing from the feed is ever clickable. The one outbound link in the
// launcher is a button that opens a URL the launcher builds itself.
public sealed class NotesView : StackPanel
{
    public NotesView() => Spacing = 6;

    public void Show(IReadOnlyList<ReleaseNote> notes)
    {
        Children.Clear();
        bool many = notes.Count > 1;
        foreach (var note in notes)
        {
            if (many)
                Children.Add(Sa.Text($"Version {note.Version}", TextStyle.Title));
            foreach (var block in NotesParser.Parse(note.Markdown))
                Children.Add(Render(block));
            if (many)
                Children.Add(new LineDivider());
        }
    }

    private static Control Render(NotesBlock block)
    {
        switch (block.Kind)
        {
            case NotesBlockKind.Rule:
                return new LineDivider();

            case NotesBlockKind.Code:
            {
                var code = Sa.Text(block.Inlines.Count > 0 ? block.Inlines[0].Text : "", TextStyle.Caption);
                code.FontFamily = Sa.Mono;
                code.TextWrapping = TextWrapping.Wrap;
                return new Border
                {
                    Background = Sa.B(DesignTokens.TextHi, 0.05f),
                    Padding = new Thickness(12),
                    Child = code,
                };
            }

            case NotesBlockKind.Heading:
            {
                var heading = Sa.Text("", block.Level <= 1 ? TextStyle.Title : TextStyle.Name);
                heading.Margin = new Thickness(0, 6, 0, 0);
                Fill(heading, block);
                return heading;
            }

            case NotesBlockKind.Bullet:
            {
                var text = Sa.Text("", TextStyle.Data, DesignTokens.Text2);
                Fill(text, block);
                var mark = new Ellipse
                {
                    Width = 4,
                    Height = 4,
                    Fill = Sa.Text2,
                    Margin = new Thickness(0, 10, 10, 0),
                    VerticalAlignment = VerticalAlignment.Top,
                };
                var row = new DockPanel { Margin = new Thickness(block.Level * 16, 0, 0, 0) };
                DockPanel.SetDock(mark, Dock.Left);
                row.Children.Add(mark);
                row.Children.Add(text);
                return row;
            }

            default:
            {
                var paragraph = Sa.Text("", TextStyle.Data, DesignTokens.Text2);
                Fill(paragraph, block);
                return paragraph;
            }
        }
    }

    private static void Fill(TextBlock target, NotesBlock block)
    {
        target.TextWrapping = TextWrapping.Wrap;
        target.Inlines ??= [];
        foreach (var inline in block.Inlines)
        {
            var run = new Run(inline.Text);
            switch (inline.Kind)
            {
                case NotesInlineKind.Bold:
                    run.FontWeight = FontWeight.Medium;
                    run.Foreground = Sa.TextHi;
                    break;
                case NotesInlineKind.Italic:
                    run.FontStyle = FontStyle.Italic;
                    break;
                case NotesInlineKind.Code:
                    run.FontFamily = Sa.Mono;
                    run.FontSize = DesignTokens.CaptionSize; // Mono looks larger than Saira
                    run.Foreground = Sa.TextIdle;
                    break;
                case NotesInlineKind.Link:
                    run.Foreground = Sa.TextIdle; // styled, deliberately NOT clickable (untrusted feed text)
                    break;
            }
            target.Inlines.Add(run);
        }
    }
}
