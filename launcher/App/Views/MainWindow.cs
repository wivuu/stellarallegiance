using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using StellarAllegiance.Launcher.Controls;
using StellarAllegiance.Launcher.Flow;
using StellarAllegiance.Launcher.Lobby;
using StellarAllegiance.Launcher.Platform;
using StellarAllegiance.Launcher.Theme;
using StellarAllegiance.Ui;
using TextStyle = StellarAllegiance.Launcher.Theme.TextStyle;

namespace StellarAllegiance.Launcher.Views;

// The launcher's one window. It is a pure VIEW of LauncherFlow.View: Apply() paints a LauncherView, and
// the buttons send LauncherCommands back — all behaviour lives in launcher/Core (and is tested there).
//
// Built in code from Sa / the ported controls, the same way the game builds its UI from UiKit: no
// bindings, no reflection, nothing for NativeAOT trimming to break.
//
// The logo and the state stand at the left, over the dark side of the sky. Release notes come at the right; without any,
// the sky stays free there.
public sealed class MainWindow : Window
{
    public const int DesignWidth = 920;
    public const int DesignHeight = 560;
    private const int Side = 40; // empty space at the left and right edge
    private const int ButtonPad = 14; // FlatButton's own, taken back where its text has to line up with an edge

    private readonly LauncherFlow? _flow;
    private readonly AvaloniaHost? _host;
    private bool _closeAccepted;
    private readonly ILobbyStatus? _lobby;
    private readonly LauncherServices _services;

    private readonly Backdrop _sky = new();
    private readonly TextBlock _title = Sa.Text("", TextStyle.Hero);
    private readonly StatusPill _pill = new();
    private readonly TextBlock _subline = Sa.Text("", TextStyle.Label);
    private readonly ProgressSweepBar _bar = new();
    private readonly AlertBox _alert = new() { IsVisible = false };
    private readonly FlatButton _primary = new(ButtonVariant.Primary) { Keys = "Enter" };
    private readonly FlatButton _secondary = new() { MinHeight = 46 };
    private readonly NotesView _notes = new();
    private readonly SectionPanel _notesPanel;
    private readonly TextBlock _footer = Sa.Text("", TextStyle.Caption, DesignTokens.TextDim);
    private readonly StatusPill _live = new() { IsVisible = false };
    private readonly Control _chrome;
    private readonly Panel _overlay = new() { IsVisible = false };
    private LauncherView _view = LauncherView.Empty;
    private IReadOnlyList<Update.ReleaseNote>? _shownNotes;

    public MainWindow(LauncherServices services, LauncherFlow? flow, AvaloniaHost? host, ILobbyStatus? lobby)
    {
        _services = services;
        _flow = flow;
        _host = host;
        _lobby = lobby;

        Title = "Stellar Allegiance";
        Width = DesignWidth;
        Height = DesignHeight;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Sa.Void;
        UseLayoutRounding = true; // element bounds on device pixels → crisp hairlines
        WindowDecorations = WindowDecorations.BorderOnly; // keep the native shadow/frame, draw our own title strip
        ExtendClientAreaToDecorationsHint = true;
        FontFamily = Sa.Saira;
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.Antialias); // light text on dark: grayscale AA reads cleaner than subpixel
        Icon = LoadIcon();
        _notesPanel = BuildNotesColumn();

        _chrome = BuildChrome();
        KeyboardNavigation.SetTabNavigation(_overlay, KeyboardNavigationMode.Cycle);
        Content = new Panel { Children = { _sky, _chrome, _overlay } };

        _primary.Click += (_, _) => Send(_view.Primary);
        _secondary.Click += (_, _) => Send(_view.Secondary);
        AddHandler(KeyDownEvent, OnKeyDownTunnel, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, (_, _) => _flow?.OnUserInput(), Avalonia.Interactivity.RoutingStrategies.Tunnel);
        Closing += OnClosing;
        Closed += OnClosed;

        if (_flow is not null)
            _flow.Changed += Apply;
        if (_lobby is not null)
            _lobby.Changed += snapshot => Dispatcher.UIThread.Post(() => ShowLive(snapshot));
        if (_host is not null)
            _host.VisibilityChanged += visible => ToggleLive(visible);
        Opened += (_, _) => ToggleLive(true);
    }

    // ---- layout ------------------------------------------------------------------------------------------

    private Control BuildChrome()
    {
        var root = new DockPanel();

        var strip = BuildTitleStrip();
        DockPanel.SetDock(strip, Dock.Top);
        root.Children.Add(strip);

        var footer = BuildFooter();
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        var body = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("370,*"),
            ColumnSpacing = 60,
            Margin = new Thickness(Side, 6, Side, 14),
        };
        Grid.SetColumn(_notesPanel, 1);
        body.Children.Add(BuildStatusColumn());
        body.Children.Add(_notesPanel);
        root.Children.Add(body);
        return root;
    }

    private Control BuildTitleStrip()
    {
        _live.VerticalAlignment = VerticalAlignment.Center;
        _live.Margin = new Thickness(0, 0, 12, 0);

        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 0, 8, 0),
            Children =
            {
                _live,
                IconButton(SaIconKind.Gear, () => ShowSettings(true)),
                IconButton(SaIconKind.Minimize, () => WindowState = WindowState.Minimized),
                IconButton(SaIconKind.Cross, Close),
            },
        };

        // The strip IS the title bar: drag the window from anywhere on it that is not a button.
        var strip = new Panel
        {
            Height = 48,
            Background = Brushes.Transparent,
            Children = { right },
        };
        strip.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(strip).Properties.IsLeftButtonPressed)
                BeginMoveDrag(e);
        };
        return strip;
    }

    private static FlatButton IconButton(SaIconKind kind, Action onClick)
    {
        var button = new FlatButton(ButtonVariant.Icon) { Icon = kind, VerticalAlignment = VerticalAlignment.Center };
        button.Click += (_, _) => onClick();
        return button;
    }

    private Control BuildStatusColumn()
    {
        _title.TextWrapping = TextWrapping.Wrap;
        _subline.TextWrapping = TextWrapping.Wrap;
        _alert.Margin = new Thickness(0, 6, 0, 0);
        _bar.Margin = new Thickness(0, 12, 0, 16);
        // Smaller when the text below needs the room.
        var logo = new Image
        {
            Source = LoadBitmap("logo-680.png"),
            MaxHeight = 190,
            Margin = new Thickness(0, 0, 0, 16),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };

        // Always as high as a button, so that the text above stays where it is when there is none.
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Height = _primary.MinHeight,
            Children = { _primary, _secondary },
        };
        var state = new StackPanel { Spacing = 4, Children = { _title, _pill, _subline, _alert, _bar, actions } };
        DockPanel.SetDock(state, Dock.Bottom);
        return new DockPanel { Children = { state, logo } };
    }

    private SectionPanel BuildNotesColumn()
    {
        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Content = _notes,
        };
        _notes.Margin = new Thickness(0, 0, 14, 0);
        var full = Link("Read them all on GitHub", () => _host?.OpenUrl(LauncherCopy.ReleasesUrl));
        full.Icon = SaIconKind.External;
        full.HorizontalAlignment = HorizontalAlignment.Left;
        full.Margin = new Thickness(-ButtonPad, 8, 0, 0);

        var inner = new DockPanel();
        DockPanel.SetDock(full, Dock.Bottom);
        inner.Children.Add(full);
        inner.Children.Add(scroll);
        return new SectionPanel(inner);
    }

    private Control BuildFooter()
    {
        _footer.VerticalAlignment = VerticalAlignment.Center;
        var links = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, -ButtonPad, 0),
            Children =
            {
                Link("Game logs", () => _host?.OpenFolder(_services.FlowOptions.GameLogDir)),
                Link("Launcher logs", () => _host?.OpenFolder(_services.Paths.LogDir)),
                Link("Releases", () => _host?.OpenUrl(LauncherCopy.ReleasesUrl)),
            },
        };

        var row = new DockPanel { LastChildFill = false, Margin = new Thickness(Side, 0, Side, 12) };
        DockPanel.SetDock(_footer, Dock.Left);
        DockPanel.SetDock(links, Dock.Right);
        row.Children.Add(_footer);
        row.Children.Add(links);
        return row;
    }

    private static FlatButton Link(string label, Action onClick) => Button(label, onClick, ButtonVariant.Ghost);

    // ---- painting a LauncherView ------------------------------------------------------------------------------

    public void Apply(LauncherView view)
    {
        _view = view;
        _title.Text = view.Title;
        _pill.Configure(view.Pill, view.Tone);
        _subline.Text = view.Subline;
        _subline.IsVisible = view.Subline.Length > 0;
        _bar.Configure(view.Bar, view.BarPercent);

        _alert.IsVisible = view.Alert is not null;
        if (view.Alert is { } alert)
            _alert.Configure(alert);

        Paint(_primary, view.Primary);
        Paint(_secondary, view.Secondary);
        _secondary.Margin = new Thickness(view.Primary is null ? -ButtonPad : 8, 0, 0, 0);

        _notesPanel.IsVisible = _sky.TextAtRight = view.Notes.Count > 0;
        _notesPanel.Title = view.NotesTitle;
        if (!ReferenceEquals(_shownNotes, view.Notes))
        {
            _shownNotes = view.Notes;
            _notes.Show(view.Notes);
        }
        _footer.Text = view.Footer;
    }

    private static void Paint(FlatButton button, ButtonView? model)
    {
        button.IsVisible = model is not null;
        if (model is null)
            return;
        button.Label = model.Label;
        button.IsEnabled = model.Enabled;
    }

    private void Send(ButtonView? model)
    {
        if (model is { Enabled: true })
            _flow?.Execute(model.Command);
    }

    // ---- live lobby strip -----------------------------------------------------------------------------------------

    // The lobby caps its anonymous stream at 500 connections shared with the public website, so the
    // launcher only holds one while its window is actually visible.
    private void ToggleLive(bool visible)
    {
        if (_lobby is null)
            return;
        if (visible)
            _lobby.Start();
        else
        {
            _lobby.Stop();
            ShowLive(null);
        }
    }

    public void ShowLive(LobbySnapshot? snapshot)
    {
        if (snapshot is null)
        {
            _live.IsVisible = false;
            return;
        }
        string servers = snapshot.ServersOnline == 1 ? "server" : "servers";
        string pilots = snapshot.PilotsOnline == 1 ? "pilot" : "pilots";
        _live.Configure(
            $"{snapshot.ServersOnline} {servers}, {snapshot.PilotsOnline} {pilots} online",
            snapshot.ServersOnline > 0 ? Tone.Ok : Tone.Neutral
        );
    }

    // ---- settings overlay ----------------------------------------------------------------------------------------------

    public void ShowSettings(bool show)
    {
        _overlay.Children.Clear();
        _overlay.IsVisible = show;
        // While the dialog is open, Tab must not reach the buttons it dims.
        KeyboardNavigation.SetTabNavigation(_chrome, show ? KeyboardNavigationMode.None : KeyboardNavigationMode.Continue);
        if (!show)
            return;

        var title = Sa.Text("Launcher settings", TextStyle.Hero);
        title.VerticalAlignment = VerticalAlignment.Center;
        var cross = IconButton(SaIconKind.Cross, () => ShowSettings(false));
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        DockPanel.SetDock(cross, Dock.Right);
        head.Children.Add(cross);
        head.Children.Add(title);

        // Which build this is: the footer's line, which the dialog dims.
        var build = Sa.Text(_view.Footer, TextStyle.Caption, DesignTokens.TextDim);
        build.Margin = new Thickness(0, 12, 0, 0);

        var prefs = _flow?.Prefs;
        var panel = new SoftPanel
        {
            Width = 560,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    head,
                    SettingRow(
                        "Updates",
                        "Beta also has versions that are still being tested.",
                        Segmented(["Stable", "Beta"], prefs?.BetaChannel == true ? 1 : 0, i => _flow?.SetBetaChannel(i == 1))
                    ),
                    new LineDivider(),
                    SettingRow(
                        "Start the game by itself",
                        "After a short countdown, when there is no update. An update always waits for you.",
                        Segmented(["Off", "On"], prefs?.AutoLaunch == true ? 1 : 0, i => _flow?.SetAutoLaunch(i == 1))
                    ),
                    new LineDivider(),
                    SettingRow(
                        "Log folders",
                        "Worth a look when something went wrong.",
                        Row(
                            Button("Game", () => _host?.OpenFolder(_services.FlowOptions.GameLogDir)),
                            Button("Launcher", () => _host?.OpenFolder(_services.Paths.LogDir))
                        )
                    ),
                    build,
                },
            },
        };
        var scrim = new Border { Background = Sa.Scrim };
        scrim.PointerPressed += (_, _) => ShowSettings(false);
        _overlay.Children.Add(scrim);
        _overlay.Children.Add(panel);
        cross.Focus();
    }

    private static FlatButton Button(string label, Action onClick, ButtonVariant variant = ButtonVariant.Secondary)
    {
        var button = new FlatButton(variant) { Label = label };
        button.Click += (_, _) => onClick();
        return button;
    }

    private static StackPanel Row(params FlatButton[] buttons)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        row.Children.AddRange(buttons);
        return row;
    }

    // The game's UiKit.MakeSegmented: one button per option, the chosen one lit.
    private static StackPanel Segmented(string[] options, int selected, Action<int> onSelect)
    {
        var buttons = new FlatButton[options.Length];
        for (int i = 0; i < options.Length; i++)
        {
            int index = i;
            buttons[i] = Button(options[i], () => Select(index));
            buttons[i].Selected = i == selected;
        }
        return Row(buttons);

        void Select(int index)
        {
            for (int i = 0; i < buttons.Length; i++)
                buttons[i].Selected = i == index;
            onSelect(index);
        }
    }

    private static Control SettingRow(string label, string caption, Control control)
    {
        var captionText = Sa.Text(caption, TextStyle.Caption);
        captionText.TextWrapping = TextWrapping.Wrap;
        var text = new StackPanel { Children = { Sa.Text(label, TextStyle.Body), captionText } };
        var row = new DockPanel();
        control.Margin = new Thickness(24, 0, 0, 0);
        control.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(control, Dock.Right);
        row.Children.Add(control);
        row.Children.Add(text);
        return row;
    }

    // ---- input + lifetime ---------------------------------------------------------------------------------------------------

    private void OnKeyDownTunnel(object? sender, KeyEventArgs e)
    {
        _flow?.OnUserInput();
        if (e.Key == Key.Escape && _overlay.IsVisible)
        {
            ShowSettings(false);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && !_overlay.IsVisible && _view.Primary is { Enabled: true } primary)
        {
            _flow?.Execute(primary.Command);
            e.Handled = true;
        }
    }

    // Closing only DECIDES; the exit happens in OnClosed. Exiting from in here shuts the lifetime down, a
    // shutdown closes every window, and that raises Closing again — Avalonia guards only NON-forced shutdowns
    // against re-entry, so this handler and Shutdown() called each other until the stack ran out. v0.0.13
    // crashed that way on EVERY quit: the X, Cmd+Q, and the flow's own exit after a game session (a hidden
    // window is still in the lifetime's list).
    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_flow is null || _closeAccepted)
            return; // accepted once already: a shutdown re-asks every window it closes
        if (!_flow.RequestClose())
        {
            e.Cancel = true; // the updater is about to restart us; closing now would strand it
            return;
        }
        _closeAccepted = true;
        _lobby?.Stop();
    }

    // The launcher outlives its window only while it is HIDDEN. Once the window is really gone there is
    // nothing left to come back to (ShutdownMode.OnExplicitShutdown would otherwise keep the process alive).
    private void OnClosed(object? sender, EventArgs e)
    {
        if (_flow is not null)
            _host?.Exit(0);
    }

    private static Bitmap? LoadBitmap(string name)
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri($"avares://StellarLauncher/Assets/{name}"));
            return new Bitmap(stream);
        }
        catch (Exception)
        {
            return null; // art is never a reason not to start
        }
    }

    private static WindowIcon? LoadIcon()
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://StellarLauncher/Assets/icon-256.png"));
            return new WindowIcon(stream);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
