using System;
using System.Collections.Generic;
using System.Linq;
using Godot;

namespace StellarAllegiance.Ui;

// The settings, over the whole screen: the pages at the left, their rows beside them, and at the right a sample of the
// flight HUD that follows every change (HudPreview), over the running game when we are flying.
//
// Every change counts at once, so it can be heard, felt and seen. Cancel puts back what it was when this opened, each row
// for itself. Done keeps it. "Restore this page" sets the shown page to what it is out of the box, and Cancel still undoes
// that.
public sealed partial class SettingsDialog : Control
{
    public enum Page
    {
        Video,
        Audio,
        Controls,
        Hud,
        Chat,
        Pilot,
    }

    private const float Left = 50f;
    private const float RailWidth = 176f;
    private const float PageLeft = 246f;
    private const float PageWidth = 640f;
    private const float Top = 100f;
    private const float FootHeight = 92f;

    // From here on the sample shows.
    private const float PreviewLeft = PageLeft + PageWidth + 20f;

    public static bool Active { get; private set; }

    private static Page _last = Page.Video;

    private readonly List<FlatButton> _tabs = [];
    private readonly List<Control> _pages = [];
    private readonly List<SettingRow>[] _rows = Enum.GetValues<Page>().Select(_ => new List<SettingRow>()).ToArray();
    private readonly List<SettingRow> _graphics = new(); // one sets the others
    private readonly ScrollContainer _scroll = new();
    private readonly HudPreview _preview = new();
    private Page _page;
    private bool _closing;

    // The key list, what it was when this opened, and the row that is waiting for a key.
    private readonly List<KeybindRow> _binds = [];
    private readonly List<SectionPanel> _bindGroups = [];
    private readonly SearchField _search = new() { Hint = "Find a control or a key" };
    private readonly Label _keyNote = UiKit.MakeLabel("", UiKit.TextStyle.Label);
    private InputBindings.Saved _bindsBefore = null!;
    private KeybindRow? _listening;

    private StepRow _uiScale = null!;
    private VBoxContainer _muted = null!;
    private LineEdit _callsign = null!;
    private string _nameBefore = "";

    public static void Open(Node context) => Open(context, _last);

    public static void Open(Node context, Page page)
    {
        if (!Active)
            ModalHost.Ensure(context).AddChild(new SettingsDialog { _page = page });
    }

    public override void _EnterTree() => Active = true;

    public override void _ExitTree()
    {
        Active = false;
        GetTree().Root.SizeChanged -= ShowUiScaleNote;
        ChatMutes.Changed -= ShowMuted;
        UserPrefs.Changed -= SyncGraphics;
    }

    public override void _Ready()
    {
        // With offsets: code-built overlays don't fill the viewport otherwise.
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Stop;
        UiTheme.Apply(this);
        UiFonts.EnsureLoaded();
        _bindsBefore = InputBindings.Snapshot();
        _nameBefore = UserPrefs.PilotName;

        BuildBackdrop();
        var title = UiKit.MakeLabel("Settings", UiKit.TextStyle.Hero);
        title.Position = new Vector2(Left + 14f, 32f);
        AddChild(title);
        BuildPages();
        BuildFoot();
        ShowPage(_page);

        // The scale that applies follows the window's size.
        GetTree().Root.SizeChanged += ShowUiScaleNote;
        ChatMutes.Changed += ShowMuted;
        UserPrefs.Changed += SyncGraphics;
        SfxManager.Instance?.PlayUi(SfxManager.SfxId.MenuOpen);
    }

    // ---- Keys --------------------------------------------------------------------------------------------------------

    // _Input, so that nothing behind this hears a key.
    public override void _Input(InputEvent @event)
    {
        if (_listening is { } row)
        {
            Listen(row, @event);
            return;
        }
        if (@event is not InputEventKey { Pressed: true, Echo: false } key)
            return;
        bool typing = InputGate.Typing(this);
        switch (key.Keycode)
        {
            case Key.Escape when _search.Text.Length > 0 && typing:
                _search.Clear();
                break;
            case Key.Escape:
                Cancel();
                break;
            case Key.Enter or Key.KpEnter when !typing && GetViewport().GuiGetFocusOwner() is not Button:
                Done();
                break;
            case Key.Q or Key.E when !typing:
                Turn(key.Keycode == Key.E ? 1 : -1);
                break;
            case Key.X when !typing:
                RestorePage();
                break;
            default:
                return;
        }
        GetViewport().SetInputAsHandled();
    }

    // The next key, button or stick is the row's new one. Esc leaves it as it was.
    private void Listen(KeybindRow row, InputEvent @event)
    {
        if (@event is InputEventKey { Pressed: true, Echo: false, Keycode: Key.Escape })
        {
            StopListening();
        }
        else if (InputBindings.NormalizeCaptured(@event) is { } bind)
        {
            string? lost = InputBindings.Rebind(row.Action.Id, bind);
            StopListening();
            RefreshBinds();
            _keyNote.Text =
                lost != null && InputBindings.All.First(a => a.Id == lost) is { } other
                    ? $"“{other.Display}” had that. Its keys are now: {InputBindings.Describe(lost)}"
                    : "";
        }
        else if (@event is not (InputEventKey or InputEventMouseButton or InputEventJoypadButton))
        {
            return; // the mouse may move
        }
        GetViewport().SetInputAsHandled();
    }

    private void StartListening(KeybindRow row)
    {
        StopListening();
        _keyNote.Text = "";
        _listening = row;
        row.Listen(true);
    }

    private void StopListening()
    {
        _listening?.Listen(false);
        _listening = null;
    }

    private void RefreshBinds()
    {
        foreach (var row in _binds)
            row.Refresh();
        Search(_search.Text);
    }

    // ---- Layout ------------------------------------------------------------------------------------------------------

    private void BuildBackdrop()
    {
        // Flying on, the game stays in sight at the right.
        if (!Hud.Flying)
            AddChild(new MenuBackdrop());

        _preview.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _preview.OffsetLeft = PreviewLeft;
        AddChild(_preview);

        var shade = new TextureRect
        {
            Texture = new GradientTexture2D
            {
                Gradient = new Gradient
                {
                    Offsets = [0f, 0.8f, 1f],
                    Colors = [DesignTokens.Void, new Color(DesignTokens.Void, 0.96f), new Color(DesignTokens.Void, 0f)],
                },
                Width = 256,
                Height = 4,
            },
            StretchMode = TextureRect.StretchModeEnum.Scale,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        shade.SetAnchorsAndOffsetsPreset(LayoutPreset.LeftWide);
        shade.OffsetRight = PreviewLeft + 200f;
        AddChild(shade);
    }

    private void BuildPages()
    {
        var rail = new VBoxContainer { Position = new Vector2(Left, Top), CustomMinimumSize = new Vector2(RailWidth, 0) };
        rail.AddThemeConstantOverride("separation", 2);
        AddChild(rail);

        _scroll.HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled;
        _scroll.FollowFocus = true;
        _scroll.SetAnchorsAndOffsetsPreset(LayoutPreset.LeftWide);
        _scroll.OffsetLeft = PageLeft;
        _scroll.OffsetRight = PageLeft + PageWidth;
        _scroll.OffsetTop = Top;
        _scroll.OffsetBottom = -FootHeight;
        AddChild(_scroll);
        var host = new MarginContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        host.AddThemeConstantOverride("margin_right", 14); // clear of the scroll bar
        _scroll.AddChild(host);

        foreach (Page page in Enum.GetValues<Page>())
        {
            var tab = UiKit.MakeButton(page == Page.Hud ? "HUD" : page.ToString(), () => ShowPage(page));
            tab.Alignment = HorizontalAlignment.Left;
            tab.TextSize = DesignTokens.NameSize;
            tab.CustomMinimumSize = new Vector2(RailWidth, 44);
            tab.FocusMode = FocusModeEnum.None;
            rail.AddChild(tab);
            _tabs.Add(tab);

            var rows = new VBoxContainer { Visible = false, SizeFlagsHorizontal = SizeFlags.ExpandFill };
            rows.AddThemeConstantOverride("separation", 0);
            host.AddChild(rows);
            _pages.Add(rows);
            Fill(page, rows);
        }
        var turn = new MarginContainer();
        turn.AddThemeConstantOverride("margin_left", 14);
        turn.AddThemeConstantOverride("margin_top", 10);
        turn.AddChild(new KeyHint("Q", "E"));
        rail.AddChild(turn);

        // Which build this is, for a bug report.
        var build = UiKit.MakeLabel(BuildInfo.Display, UiKit.TextStyle.Caption, DesignTokens.TextDim);
        build.SetAnchorsAndOffsetsPreset(LayoutPreset.BottomLeft);
        build.Position = new Vector2(Left + 14f, -FootHeight - 26f);
        build.GrowVertical = GrowDirection.Begin;
        AddChild(build);
    }

    private void BuildFoot()
    {
        var foot = new HBoxContainer();
        foot.AddThemeConstantOverride("separation", 6);
        foot.SetAnchorsAndOffsetsPreset(LayoutPreset.BottomLeft);
        foot.GrowVertical = GrowDirection.Begin;
        foot.OffsetLeft = Left + 14f;
        foot.OffsetTop = foot.OffsetBottom = -28f;
        AddChild(foot);
        foot.AddChild(Button("Done", "Enter", Done, ButtonVariant.Primary));
        var cancel = Button("Cancel", "Esc", Cancel, ButtonVariant.Secondary);
        cancel.PressSound = SfxManager.SfxId.UiCancel;
        foot.AddChild(cancel);
        foot.AddChild(Button("Restore this page", "X", RestorePage, ButtonVariant.Secondary));

        static FlatButton Button(string text, string key, Action onPressed, ButtonVariant variant)
        {
            var b = UiKit.MakeButton(text, onPressed, variant);
            b.Keys = key;
            b.FocusMode = FocusModeEnum.None;
            b.CustomMinimumSize = new Vector2(b.CustomMinimumSize.X, 46);
            return b;
        }
    }

    private void Turn(int step) => ShowPage((Page)(((int)_page + step + _pages.Count) % _pages.Count));

    private void ShowPage(Page page)
    {
        StopListening();
        _page = _last = page;
        for (int i = 0; i < _pages.Count; i++)
        {
            _tabs[i].Selected = i == (int)page;
            _pages[i].Visible = i == (int)page;
        }
        _scroll.ScrollVertical = 0;
    }

    // ---- Pages -------------------------------------------------------------------------------------------------------

    private void Fill(Page page, VBoxContainer rows)
    {
        switch (page)
        {
            case Page.Video:
                FillVideo();
                break;
            case Page.Audio:
                foreach (string bus in UserPrefs.AudioBuses)
                    Add(
                        new RangeRow(
                            bus switch
                            {
                                "SFX" => "Effects",
                                "Voice" => "Voices",
                                _ => bus,
                            },
                            AudioNote(bus),
                            (0f, 1f, 0.01f),
                            () => UserPrefs.GetBusVolume(bus),
                            v => UserPrefs.SetBusVolume(bus, v),
                            UserPrefs.DefaultBusVolume(bus),
                            Percent
                        )
                    );
                break;
            case Page.Controls:
                FillControls();
                break;
            case Page.Hud:
                FillHud();
                break;
            case Page.Chat:
                FillChat();
                break;
            case Page.Pilot:
                FillPilot();
                break;
        }

        void Add(SettingRow row)
        {
            rows.AddChild(row);
            _rows[(int)page].Add(row);
        }

        void FillVideo()
        {
            Add(
                new StepRow(
                    "Window mode",
                    "At the desktop's resolution",
                    ["Windowed", "Borderless", "Fullscreen"],
                    () => (int)UserPrefs.CurrentDisplayMode,
                    i => UserPrefs.SetDisplayMode((UserPrefs.DisplayMode)i),
                    (int)UserPrefs.DefaultDisplayMode
                )
            );
            Add(
                new StepRow(
                    "VSync",
                    "Syncs to the display",
                    ["Off", "On", "Adaptive"],
                    () => (int)UserPrefs.Vsync,
                    i => UserPrefs.SetVsync((UserPrefs.VsyncMode)i),
                    (int)UserPrefs.DefaultVsync
                )
            );
            Add(
                Pick(
                    "Max FPS",
                    "Eases the graphics card with VSync off",
                    UserPrefs.MaxFpsOptions,
                    f => f == 0 ? "Off" : f.ToString(),
                    () => UserPrefs.MaxFps,
                    UserPrefs.SetMaxFps,
                    UserPrefs.DefaultMaxFps
                )
            );
            AddGraphics(
                new StepRow(
                    "Graphics quality",
                    "Sets the four below in one go",
                    ["Low", "Medium", "High"],
                    () => (int?)UserPrefs.Graphics ?? -1,
                    i =>
                    {
                        if (i >= 0) // undoing to a mix is up to the rows below
                            UserPrefs.SetGraphics((UserPrefs.GraphicsQuality)i);
                    },
                    (int)UserPrefs.DefaultGraphics
                )
            );
            AddGraphics(
                new RangeRow(
                    "Render scale",
                    "The scene only, menus stay sharp",
                    (UserPrefs.MinRenderScale, 1f, 0.05f),
                    () => UserPrefs.RenderScale,
                    UserPrefs.SetRenderScale,
                    UserPrefs.DefaultRenderScale,
                    Percent
                )
            );
            AddGraphics(
                new StepRow(
                    "Anti-aliasing",
                    "Smooths the edges of ships and stations",
                    ["Off", "2× MSAA", "4× MSAA"],
                    () => (int)UserPrefs.AntiAliasing,
                    i => UserPrefs.SetAntiAliasing((UserPrefs.AntiAliasingMode)i),
                    (int)UserPrefs.DefaultAntiAliasing
                )
            );
            AddGraphics(
                new StepRow(
                    "Nebula detail",
                    "Lower loads faster after joining",
                    ["Low", "Medium", "High"],
                    () => (int)UserPrefs.NebulaDetail,
                    i => UserPrefs.SetNebulaDetail((UserPrefs.NebulaDetailLevel)i),
                    (int)UserPrefs.DefaultNebulaDetail
                )
            );
            AddGraphics(
                StepRow.Toggle(
                    "Contact shading",
                    "Soft shadows where surfaces meet",
                    () => UserPrefs.ContactShading,
                    UserPrefs.SetContactShading,
                    UserPrefs.DefaultContactShading
                )
            );
            Add(
                StepRow.Toggle(
                    "Jump distortion",
                    "Bends the view in a ripcord",
                    () => UserPrefs.JumpDistortion,
                    UserPrefs.SetJumpDistortion,
                    UserPrefs.DefaultJumpDistortion
                )
            );
            // Steps and not a slider: the slider would move away from under the mouse.
            Add(
                _uiScale = Pick(
                    "UI scale",
                    "",
                    UserPrefs.UiScaleOptions,
                    s => s <= 0f ? "Auto" : Percent(s),
                    () => UserPrefs.UiScale,
                    v =>
                    {
                        UserPrefs.SetUiScale(v);
                        ShowUiScaleNote();
                    },
                    UserPrefs.DefaultUiScale
                )
            );
            ShowUiScaleNote();
        }

        void AddGraphics(SettingRow row)
        {
            Add(row);
            _graphics.Add(row);
        }

        void FillHud()
        {
            Add(
                new StepRow(
                    "Gauge ring",
                    "Around the crosshair",
                    ["Small", "Medium", "Large"],
                    () => (int)UserPrefs.GaugeRing,
                    i => UserPrefs.SetGaugeRing((UserPrefs.GaugeRingSize)i),
                    (int)UserPrefs.DefaultGaugeRing
                )
            );
            Add(
                new RangeRow(
                    "Brightness",
                    "Marks and gauges",
                    (UserPrefs.MinHudLight, 1f, 0.05f),
                    () => UserPrefs.HudLight,
                    UserPrefs.SetHudLight,
                    UserPrefs.DefaultHudLight,
                    Percent
                )
            );
            Add(
                new StepRow(
                    "Team colors",
                    "Marks, map and names",
                    ["Blue and red", "Blue and orange", "Teal and pink"],
                    () => (int)UserPrefs.TeamColors,
                    i => UserPrefs.SetTeamColors((UserPrefs.TeamColorPair)i),
                    (int)UserPrefs.DefaultTeamColors
                )
            );
            Add(Labels("Labels in flight", "Your target is always marked", map: false));
            Add(Labels("Labels on the map", "Same choice, for the map", map: true));
            Add(
                StepRow.Toggle(
                    "Damage direction",
                    "An arc toward whoever is hitting you",
                    () => UserPrefs.DamageDirection,
                    UserPrefs.SetDamageDirection,
                    UserPrefs.DefaultDamageDirection
                )
            );
            Add(
                StepRow.Toggle(
                    "FPS and ping",
                    "In the top left corner",
                    () => UserPrefs.ShowConnection,
                    UserPrefs.SetShowConnection,
                    UserPrefs.DefaultShowConnection
                )
            );
        }

        void FillChat()
        {
            Add(
                Pick(
                    "Lines shown",
                    "In flight, as far as they fit above the warnings",
                    UserPrefs.ChatLinesOptions,
                    n => n.ToString(),
                    () => UserPrefs.ChatLines,
                    UserPrefs.SetChatLines,
                    UserPrefs.DefaultChatLines
                )
            );
            Add(
                new StepRow(
                    "Text size",
                    "In flight",
                    ["Small", "Medium", "Large"],
                    () => (int)UserPrefs.ChatText,
                    i => UserPrefs.SetChatText((UserPrefs.ChatSize)i),
                    (int)UserPrefs.DefaultChatSize
                )
            );
            Add(
                Pick(
                    "Fade after",
                    "In flight, counted from the last line",
                    UserPrefs.ChatFadeOptions,
                    s => s == 0 ? "Never" : $"{s} s",
                    () => UserPrefs.ChatFade,
                    UserPrefs.SetChatFade,
                    UserPrefs.DefaultChatFade
                )
            );
            Add(
                new StepRow(
                    "Show messages from",
                    "Orders always show",
                    ["Everyone", "My side"],
                    () => UserPrefs.ChatTeamOnly ? 1 : 0,
                    i => UserPrefs.SetChatTeamOnly(i == 1),
                    UserPrefs.DefaultChatTeamOnly ? 1 : 0
                )
            );
            rows.AddChild(new Control { CustomMinimumSize = new Vector2(0, 14) });
            var muted = new SectionPanel { Title = "Muted pilots" };
            _muted = new VBoxContainer();
            muted.AddChild(_muted);
            rows.AddChild(muted);
            ShowMuted();
        }

        void FillControls()
        {
            Add(
                new RangeRow(
                    "Sensitivity",
                    "Mouse",
                    (0.1f, 3f, 0.05f),
                    () => UserPrefs.MouseSensMultiplier,
                    UserPrefs.SetMouseSensMultiplier,
                    UserPrefs.DefaultMouseSensMultiplier,
                    v => $"{v:0.00}×"
                )
            );
            Add(
                StepRow.Toggle(
                    "Invert Y-axis",
                    "Mouse pitch",
                    () => UserPrefs.MouseInvertY,
                    UserPrefs.SetMouseInvertY,
                    UserPrefs.DefaultMouseInvertY
                )
            );
            Add(
                StepRow.Toggle(
                    "Hold mouse stick",
                    "Stays where you leave it, as in Allegiance",
                    () => UserPrefs.StickHold,
                    UserPrefs.SetStickHold,
                    UserPrefs.DefaultStickHold
                )
            );
            Add(
                StepRow.Toggle(
                    "Fine center",
                    "Gentler near the center, for mouse and gamepad",
                    () => UserPrefs.StickCurve,
                    UserPrefs.SetStickCurve,
                    UserPrefs.DefaultStickCurve
                )
            );
            Add(
                new RangeRow(
                    "Gamepad dead zone",
                    "",
                    (0.02f, 0.5f, 0.01f),
                    () => UserPrefs.PadDeadzone,
                    UserPrefs.SetPadDeadzone,
                    UserPrefs.DefaultPadDeadzone,
                    Percent
                )
            );
            Add(
                StepRow.Toggle(
                    "Gamepad rumble",
                    "Hits and afterburner",
                    () => UserPrefs.Rumble,
                    UserPrefs.SetRumble,
                    UserPrefs.DefaultRumble
                )
            );
            Add(
                new StepRow(
                    "Key layout",
                    "Each keeps the changes you make to it",
                    KeyLayouts.Names,
                    () => (int)UserPrefs.KeyLayout,
                    i => UseKeys(() => InputBindings.UseLayout((KeyLayout)i)),
                    (int)KeyLayout.AllegianceOriginal
                )
            );
            FillKeys();
        }

        void FillKeys()
        {
            var find = new HBoxContainer();
            find.AddThemeConstantOverride("separation", 4);
            _search.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            _search.Changed += Search;
            find.AddChild(_search);
            find.AddChild(UiKit.MakeButton("Undo my key changes", () => UseKeys(InputBindings.ResetAll)));
            var pad = new MarginContainer();
            pad.AddThemeConstantOverride("margin_left", ListRow.Side);
            pad.AddThemeConstantOverride("margin_top", 20);
            pad.AddThemeConstantOverride("margin_bottom", 4);
            pad.AddChild(find);
            rows.AddChild(pad);
            var note = new MarginContainer();
            note.AddThemeConstantOverride("margin_left", ListRow.Side);
            _keyNote.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            note.AddChild(_keyNote);
            rows.AddChild(note);

            foreach (var category in Enum.GetValues<InputBindings.Category>())
            {
                var group = new SectionPanel { Title = category.ToString() };
                var grid = new GridContainer { Columns = 2 };
                grid.AddThemeConstantOverride("h_separation", 18);
                grid.AddThemeConstantOverride("v_separation", 0);
                foreach (var action in InputBindings.All.Where(a => a.Cat == category))
                {
                    var row = new KeybindRow(action, StartListening);
                    _binds.Add(row);
                    grid.AddChild(row);
                }
                group.AddChild(grid);
                rows.AddChild(group);
                _bindGroups.Add(group);
            }
        }

        void FillPilot()
        {
            // With an account the name is the account's, and changes there.
            bool signedIn = AuthSession.Instance?.IsSignedIn ?? false;
            _callsign = new LineEdit
            {
                Text = signedIn ? AuthSession.Instance!.DisplayName : UserPrefs.PilotName,
                PlaceholderText = "Your callsign",
                MaxLength = UserPrefs.MaxNameLength,
                CustomMinimumSize = new Vector2(260, 42),
                Editable = !signedIn,
            };
            var line = new HBoxContainer();
            var text = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            text.AddThemeConstantOverride("separation", 0);
            text.AddChild(UiKit.MakeLabel("Callsign"));
            text.AddChild(
                UiKit.MakeLabel(
                    signedIn ? "Your account's name" : "Counts from the next time you join a game",
                    UiKit.TextStyle.Label
                )
            );
            line.AddChild(text);
            line.AddChild(_callsign);
            var pad = new MarginContainer();
            pad.AddThemeConstantOverride("margin_left", ListRow.Side);
            pad.AddChild(line);
            rows.AddChild(pad);
            if (signedIn)
            {
                var account = UiKit.MakeButton("Open account", () => AccountDialog.Open(this));
                account.SizeFlagsHorizontal = SizeFlags.ShrinkEnd;
                rows.AddChild(account);
            }
        }

        static StepRow Labels(string title, string note, bool map) =>
            new(
                title,
                note,
                ["All", "Normal", "Target only", "None"],
                () => (int)UserPrefs.Labels(map),
                i => UserPrefs.SetLabels(map, (UserPrefs.LabelMode)i),
                (int)UserPrefs.DefaultLabels(map)
            );
    }

    // One of the values that UserPrefs lists.
    private static StepRow Pick<T>(
        string title,
        string note,
        T[] values,
        Func<T, string> name,
        Func<T> get,
        Action<T> set,
        T standard
    ) =>
        new(
            title,
            note,
            Array.ConvertAll(values, v => name(v)),
            () => Math.Max(0, Array.IndexOf(values, get())),
            i => set(values[i]),
            Array.IndexOf(values, standard)
        );

    private static string Percent(float v) => $"{v * 100f:0}%";

    private static string AudioNote(string bus) =>
        bus switch
        {
            "Master" => "Everything",
            "SFX" => "Guns, hits and explosions",
            "Ambient" => "Space and hangar",
            "UI" => "Clicks, warnings and chat",
            "Voice" => "Ship's computer and quick chat",
            _ => "",
        };

    // What Auto comes to in this window, or that the window is too small for the chosen scale.
    private void ShowUiScaleNote()
    {
        float applied = UserPrefs.AppliedUiScale;
        bool capped = UserPrefs.UiScale > 0f && applied < UserPrefs.UiScale - 0.001f;
        _uiScale?.SetNote(
            UserPrefs.UiScale <= 0f ? $"Menus and HUD, {Percent(applied)} in this window"
                : capped ? $"This window has room for {Percent(applied)}"
                : "Menus and HUD",
            capped
        );
    }

    private void ShowMuted()
    {
        foreach (Node child in _muted.GetChildren())
            child.QueueFree();
        if (ChatMutes.All.Count == 0)
            _muted.AddChild(UiKit.MakeLabel("Nobody. You can mute a pilot in the match lobby.", UiKit.TextStyle.Label));
        foreach (string name in ChatMutes.All.Order())
        {
            var line = new HBoxContainer();
            var label = UiKit.MakeLabel(name);
            label.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            line.AddChild(label);
            line.AddChild(UiKit.MakeButton("Unmute", () => ChatMutes.Set(name, false)));
            _muted.AddChild(line);
        }
    }

    // ---- The key list --------------------------------------------------------------------------------------------------

    private void Search(string text)
    {
        text = text.Trim();
        bool any = false;
        foreach (var row in _binds)
            any |= row.Visible = row.Matches(text);
        foreach (var group in _bindGroups)
            group.Visible = _binds.Any(r => r.Visible && group.IsAncestorOf(r));
        _keyNote.Text =
            any ? ""
            : InputBindings.Fixed.FirstOrDefault(f => f.Key.ToString().Equals(text, StringComparison.OrdinalIgnoreCase))
                is { Display: { } what }
                ? $"{text}: {what}. That can't be changed."
            : "Nothing uses that. The key is free.";
    }

    private void UseKeys(Action preset)
    {
        StopListening();
        preset();
        RefreshBinds();
    }

    // ---- Leaving -----------------------------------------------------------------------------------------------------

    private void SyncGraphics() => _graphics.ForEach(row => row.Sync());

    private void RestorePage()
    {
        StopListening();
        foreach (var row in _rows[(int)_page])
            row.Restore();
        if (_page == Page.Controls)
            UseKeys(InputBindings.ResetAll);
    }

    private void Done()
    {
        // The name on an account is changed there.
        if (AuthSession.Instance?.IsSignedIn != true && _callsign.Text != _nameBefore)
            UserPrefs.SetPilotName(_callsign.Text);
        Close();
    }

    private void Cancel()
    {
        if (_closing)
            return;
        StopListening();
        foreach (var row in _rows.SelectMany(r => r))
            row.Revert();
        InputBindings.Restore(_bindsBefore);
        Close();
    }

    private void Close()
    {
        if (_closing)
            return;
        _closing = true;
        SfxManager.Instance?.PlayUi(SfxManager.SfxId.MenuClose);
        QueueFree();
    }
}
