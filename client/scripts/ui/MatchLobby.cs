using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;

namespace StellarAllegiance.Ui;

// A pilot's numbers in the match that is on or just ended.
public sealed record PilotScore(int Kills, int Deaths, int Ejects, int Points);

// A pilot on the server. Team is -1 before they pick a side.
public sealed record LobbyPilot(
    int Id,
    string Name,
    int Team,
    bool Me,
    bool Commander,
    bool Ready,
    bool Flying,
    bool Away,
    int PingMs, // 0 = not measured yet
    int? LadderPoints, // null = plays without an account
    PilotScore? Score,
    bool Muted
);

// Everything the lobby screen shows, as of now.
public sealed record LobbyInfo
{
    public string Server { get; init; } = "";
    public MatchPhase Phase { get; init; }
    public int Winner { get; init; } // meaningful once the match has ended
    public double? Seconds { get; init; } // of the match so far
    public double? StartsIn { get; init; } // null = nothing is counting down
    public string[] Teams { get; init; } = ["Iron Coil", "Ash Syndicate"];
    public int[] Scores { get; init; } = [0, 0]; // as many as there are teams
    public IReadOnlyList<int> Out { get; init; } = []; // sides with no main base left
    public IReadOnlyList<LobbyPilot> Pilots { get; init; } = [];
    public string Map { get; init; } = "";
    public ChartMap? Chart { get; init; }
    public string NextMap { get; init; } = ""; // while a match is on: what the next one plays
    public bool Host { get; init; } // whether that is us
    public string HostName { get; init; } = "";
    public bool MayRename { get; init; } // our own side
    public IReadOnlyList<(string Name, string Value)> Rules { get; init; } = [];
    public string Fell { get; init; } = ""; // how our last flight ended, if it was badly
    public string Notice { get; init; } = ""; // something the server wants everyone to know
    public bool HasScores { get; init; } // of the last match, for the result screen
}

// What the pilot can do in the lobby.
public interface ILobbyActions
{
    void PickTeam(int team); // -1 = off the side we are on
    void Launch(); // ready or not before the match, into the hangar while it is on
    void Rename(int team, string name);
    void StepMap(int by);
    void ShowMaps();
    void SetMuted(LobbyPilot pilot, bool muted);
    void MakeCommander(LobbyPilot pilot);
    void Remove(LobbyPilot pilot);
    void Say(string text, bool teamOnly);
    IReadOnlyList<ChatSuggestion> Suggest(string text); // ways to go on with a slash command
    string? CompleteName(string text, bool again); // the line with the name after its @ filled in; `again` = the next one
    void ShowScores();
    void ShowMenu();
    void ShowSettings();
    void Leave();
}

// The match lobby: a side on the left and one on the right (or up to three each), with the map and the rules between them, the chat below and
// one large button to play. It only shows what it is given and passes on what is pressed (Lobby).
public sealed partial class MatchLobby : MarginContainer
{
    private const float LogLine = 25f;

    private readonly ILobbyActions _actions;
    private readonly TeamSide[] _sides = new TeamSide[Wire.MaxTeams];
    private readonly VBoxContainer[] _stacks = new VBoxContainer[2]; // the sides of a column
    private int _arranged; // for how many sides
    private readonly VBoxContainer[] _columns = new VBoxContainer[2];
    private LobbyInfo _info = new();
    private int? _picked; // the pilot whose actions show

    private Label _server = null!;
    private Label _online = null!;
    private Label _title = null!;
    private Label _facts = null!;
    private Label _need = null!;
    private Label _notice = null!;
    private string _vote = "";
    private StarChart _chart = null!;
    private FlatButton _map = null!;
    private FlatButton _before = null!;
    private FlatButton _after = null!;
    private Label _next = null!;
    private GridContainer _rules = null!;
    private Label _host = null!;
    private Undecided _undecided = null!;
    private PilotActions _undecidedPicked = null!;
    private RichTextLabel _log = null!;
    private FlatButton _toAll = null!;
    private FlatButton _toTeam = null!;
    private LineEdit _input = null!;
    private ChatSuggestions _suggestions = null!;
    private string? _completed; // the line as Tab left it
    private FlatButton _scores = null!;
    private FlatButton _launch = null!;

    // What the chat's log shows and new lines go to: our own side (or the others without one), else everybody.
    public bool TeamChat { get; private set; } = true;

    public event Action? ChannelChanged;

    public MatchLobby(ILobbyActions actions)
    {
        _actions = actions;
        UiFonts.EnsureLoaded();
        AddThemeConstantOverride("margin_top", 24);
        AddThemeConstantOverride("margin_bottom", 24);

        var root = new VBoxContainer();
        root.AddThemeConstantOverride("separation", 8);
        AddChild(root);
        var columns = new HBoxContainer { SizeFlagsVertical = SizeFlags.ExpandFill };
        columns.AddThemeConstantOverride("separation", 36);
        root.AddChild(columns);
        for (int i = 0; i < _sides.Length; i++)
            _sides[i] = new TeamSide(i, _actions, Pick, WhisperTo);
        columns.AddChild(BuildLeft());
        columns.AddChild(BuildMiddle());
        columns.AddChild(BuildRight());
        root.AddChild(BuildFoot());
        Resized += Fit;
        ShowChannel();
    }

    private void Fit()
    {
        int side = Mathf.RoundToInt(Mathf.Clamp(Size.X * 0.0333f, 20f, 64f));
        AddThemeConstantOverride("margin_left", side);
        AddThemeConstantOverride("margin_right", side);
        foreach (var column in _columns)
            column.CustomMinimumSize = new Vector2(Mathf.Clamp(Size.X * 0.27f, 400f, 500f), 0);
        // Whole lines, so that none is cut in half.
        _log.CustomMinimumSize = new Vector2(0, Mathf.Clamp(Mathf.Floor(Size.Y / 180f), 3f, 8f) * LogLine);
    }

    // ---- building ----------------------------------------------------------------------------------------------------

    private Control BuildLeft()
    {
        var column = _columns[0] = new VBoxContainer();
        column.AddThemeConstantOverride("separation", 0);
        _server = Top(column, UiKit.TextStyle.Hero);
        column.AddChild(_stacks[0] = Stack());
        _undecided = new Undecided(Pick);
        column.AddChild(_undecidedPicked = new PilotActions(_actions, WhisperTo));
        column.AddChild(_undecided);
        column.AddChild(BuildChat());
        return column;
    }

    private Control BuildRight()
    {
        var column = _columns[1] = new VBoxContainer();
        column.AddThemeConstantOverride("separation", 0);
        _online = Top(column, UiKit.TextStyle.Body);
        _online.HorizontalAlignment = HorizontalAlignment.Right;
        _online.AddThemeColorOverride("font_color", DesignTokens.Text2);
        column.AddChild(_stacks[1] = Stack());
        return column;
    }

    private static VBoxContainer Stack()
    {
        var stack = new VBoxContainer { SizeFlagsVertical = SizeFlags.ExpandFill };
        stack.AddThemeConstantOverride("separation", 10);
        return stack;
    }

    // The sides left and right by turns. An odd one goes to the right, where no chat takes up room.
    private void Arrange(int sides)
    {
        if (_arranged == sides)
            return;
        _arranged = sides;
        foreach (var side in _sides)
            side.GetParent()?.RemoveChild(side);
        for (int i = 0; i < sides; i++)
            _stacks[i % 2 == 1 || (i == sides - 1 && sides % 2 == 1) ? 1 : 0].AddChild(_sides[i]);
    }

    // It is only in the tree while its map has it.
    public override void _Notification(int what)
    {
        if (what == NotificationPredelete)
            foreach (var side in _sides)
                if (side is not null && IsInstanceValid(side) && side.GetParent() is null)
                    side.Free();
    }

    // The line above a side.
    private static Label Top(VBoxContainer column, UiKit.TextStyle style)
    {
        var label = UiKit.MakeLabel("", style);
        label.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        label.VerticalAlignment = VerticalAlignment.Center;
        label.CustomMinimumSize = new Vector2(0, 44);
        column.AddChild(label);
        column.AddChild(new Control { CustomMinimumSize = new Vector2(0, 14) });
        return label;
    }

    private Control BuildMiddle()
    {
        var column = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        column.AddThemeConstantOverride("separation", 0);
        _title = Centered(UiKit.TextStyle.Display);
        _title.AddThemeConstantOverride("line_spacing", 0);
        _facts = Centered(UiKit.TextStyle.Data);
        _facts.AddThemeColorOverride("font_color", DesignTokens.Text2);
        _need = Centered(UiKit.TextStyle.Data);
        _notice = Centered(UiKit.TextStyle.Data);
        _notice.AddThemeColorOverride("font_color", DesignTokens.Warn);
        _notice.Visible = false;

        var map = new ChartView();
        column.AddChild(map);
        _chart = map.Chart;

        var mapRow = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        mapRow.AddThemeConstantOverride("separation", 6);
        _before = Step(UiIcons.Left, "Q", -1);
        _map = UiKit.MakeButton("", _actions.ShowMaps);
        _map.TextSize = DesignTokens.TitleSize;
        _map.CustomMinimumSize = new Vector2(230, 44);
        _map.FocusMode = FocusModeEnum.None;
        _map.TooltipText = "See all maps";
        _after = Step(UiIcons.Right, "E", 1);
        mapRow.AddChild(_before);
        mapRow.AddChild(_map);
        mapRow.AddChild(_after);
        column.AddChild(mapRow);
        _next = Centered(UiKit.TextStyle.Label);

        _rules = new GridContainer { Columns = 4 };
        _rules.AddThemeConstantOverride("h_separation", 12);
        _rules.AddThemeConstantOverride("v_separation", 4);
        column.AddChild(_rules);
        return column;

        Label Centered(UiKit.TextStyle style)
        {
            var label = UiKit.MakeLabel("", style);
            label.HorizontalAlignment = HorizontalAlignment.Center;
            label.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            column.AddChild(label);
            return label;
        }

        FlatButton Step(Texture2D arrow, string key, int by)
        {
            var button = UiKit.MakeButton("", () => _actions.StepMap(by));
            button.Symbol = arrow;
            button.Keys = key;
            button.FocusMode = FocusModeEnum.None;
            button.CustomMinimumSize = new Vector2(0, 44);
            return button;
        }
    }

    private Control BuildChat()
    {
        var chat = new VBoxContainer();
        chat.AddThemeConstantOverride("separation", 2);
        _log = new RichTextLabel
        {
            BbcodeEnabled = true,
            ScrollFollowing = true,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        _log.AddThemeFontSizeOverride("normal_font_size", DesignTokens.DataSize);
        chat.AddChild(_log);

        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 0);
        _toAll = Channel("All", false);
        _toTeam = Channel("Team", true);
        row.AddChild(new Control { CustomMinimumSize = new Vector2(12, 0) });
        _input = new LineEdit { MaxLength = ChatScope.MaxText, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _input.TextChanged += text =>
        {
            if (text.Length > 0) // clearing the line says so too
                SfxManager.Instance?.PlayUi(SfxManager.SfxId.ChatKey);
        };
        row.AddChild(_input);
        chat.AddChild(_suggestions = new ChatSuggestions(_input, _actions.Suggest, above: true));
        var hang = new MarginContainer();
        hang.AddThemeConstantOverride("margin_left", -14);
        hang.AddChild(row);
        chat.AddChild(hang);
        return chat;

        FlatButton Channel(string text, bool team)
        {
            var button = UiKit.MakeButton(text, null);
            button.FocusMode = FocusModeEnum.None;
            button.Pressed += () =>
            {
                TeamChat = team;
                ShowChannel();
                ChannelChanged?.Invoke();
            };
            row.AddChild(button);
            return button;
        }
    }

    private Control BuildFoot()
    {
        var foot = new HBoxContainer { CustomMinimumSize = new Vector2(0, 60) };
        foot.AddThemeConstantOverride("separation", 0);

        var left = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        left.AddThemeConstantOverride("separation", 4);
        var hang = new MarginContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        hang.AddThemeConstantOverride("margin_left", -14);
        hang.AddChild(left);
        foot.AddChild(hang);
        AddKey("Esc", "Menu", _actions.ShowMenu);
        AddKey("", "Settings", _actions.ShowSettings);
        AddKey("", "Leave", _actions.Leave);

        _host = UiKit.MakeLabel("", UiKit.TextStyle.Data, DesignTokens.Text2);
        _host.HorizontalAlignment = HorizontalAlignment.Center;
        _host.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _host.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        foot.AddChild(_host);

        var right = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.End,
        };
        right.AddThemeConstantOverride("separation", 16);
        foot.AddChild(right);
        _scores = UiKit.MakeButton("Last match", _actions.ShowScores);
        _scores.FocusMode = FocusModeEnum.None;
        _scores.SizeFlagsVertical = SizeFlags.ShrinkCenter;
        right.AddChild(_scores);
        _launch = UiKit.MakeButton("", _actions.Launch, ButtonVariant.Primary);
        _launch.TextSize = DesignTokens.TitleSize;
        _launch.CustomMinimumSize = new Vector2(260, 60);
        _launch.FocusMode = FocusModeEnum.None;
        right.AddChild(_launch);
        return foot;

        void AddKey(string key, string text, Action pressed)
        {
            var button = UiKit.MakeButton(text, pressed);
            button.Keys = key;
            button.FocusMode = FocusModeEnum.None;
            button.CustomMinimumSize = new Vector2(0, 44);
            button.SizeFlagsVertical = SizeFlags.ShrinkCenter;
            left.AddChild(button);
        }
    }

    // ---- what it is given --------------------------------------------------------------------------------------------

    public void Show(LobbyInfo info)
    {
        _info = info;
        if (info.Pilots.All(p => p.Id != _picked))
            _picked = null;

        _server.Text = info.Server;
        _online.Text = info.Pilots.Count == 1 ? "1 pilot here" : $"{info.Pilots.Count} pilots here";
        ShowTime(info.Seconds, info.StartsIn);
        ShowVote(_vote);

        _chart.SetMap(info.Chart);
        _map.Text = info.Map;
        _before.Visible = _after.Visible = info.Host;
        _next.Text = info.NextMap.Length > 0 ? $"Next map: {info.NextMap}" : "";
        _next.Visible = info.NextMap.Length > 0;
        ShowRules();

        ShowPilots();
        _host.Text =
            info.Host ? "You're the host: you pick the map"
            : info.HostName.Length > 0 ? $"{info.HostName} is the host and picks the map"
            : "";
        _scores.Visible = info.HasScores;
        _scores.Keys = InputBindings.KeyOf("screen_team");
        _scores.Text = info.Phase == MatchPhase.Active ? "Scores" : "Last match";
        ShowLaunch();
        ShowChannel();
    }

    // The vote on our side takes the place of the server's notice while it lasts. "" = none is on.
    public void ShowVote(string line)
    {
        _vote = line;
        _notice.Text = line.Length > 0 ? line : _info.Notice;
        _notice.Visible = _notice.Text.Length > 0;
    }

    // The clock and the countdown run on between two rosters.
    public void ShowTime(double? seconds, double? startsIn)
    {
        var (title, color) = _info.Phase switch
        {
            MatchPhase.Active => (seconds is double played ? $"Live {Clock(played)}" : "Live", DesignTokens.TextHi),
            MatchPhase.Ended => (
                $"{(_info.Winner < _info.Teams.Length ? _info.Teams[_info.Winner] : "Nobody")} won",
                DesignTokens.FactionText(_info.Winner)
            ),
            _ when startsIn is double left => ($"Starting in {Math.Max(1, (int)Math.Ceiling(left))}", DesignTokens.Ok),
            _ => ("Waiting", DesignTokens.TextHi),
        };
        if (_title.Text != title)
            _title.Text = title;
        _title.AddThemeColorOverride("font_color", color);

        int[] sides = [.. _info.Teams.Select((_, team) => _info.Pilots.Count(p => p.Team == team))];
        bool fell = _info is { Phase: MatchPhase.Active, Fell.Length: > 0 };
        _facts.AddThemeColorOverride("font_color", fell ? DesignTokens.Danger : DesignTokens.Text2);
        _facts.Text =
            fell ? _info.Fell
            : _info.Phase == MatchPhase.Ended ? "Back to the lobby in a moment"
            : sides.Sum() == 0 ? "Nobody has picked a side"
            : sides.Length == 2 ? $"{sides[0]} against {sides[1]}"
            : $"{string.Join(", ", sides[..^1])} and {sides[^1]} pilots";
        var (need, mine) = Need(startsIn is not null);
        _need.Text = need;
        _need.AddThemeColorOverride("font_color", mine ? DesignTokens.Warn : DesignTokens.Text2);
    }

    // Why the match hasn't started, and whether it is up to us.
    private (string Text, bool Mine) Need(bool starting)
    {
        var me = _info.Pilots.FirstOrDefault(p => p.Me);
        bool sided = me is { Team: >= 0 };
        if (_info.Phase == MatchPhase.Ended)
            return ("", false);
        if (!sided)
            return ("Pick a side to play", true);
        if (_info.Out.Contains(me!.Team))
            return ("Your side is out. Watch, or join another one", true);
        if (_info.Phase == MatchPhase.Active)
            return ("Launch to join the fight", true);
        var late = _info.Pilots.Where(p => p is { Team: >= 0, Ready: false }).ToList();
        if (starting)
            return me!.Ready ? ($"Not waiting for {Names(late)}", false) : ("You aren't ready, but it won't wait", true);
        return me!.Ready ? ("", false) : ("It starts when a pilot is ready", true);

        static string Names(List<LobbyPilot> pilots) =>
            pilots.Count switch
            {
                0 => "anybody",
                1 => pilots[0].Name,
                2 => $"{pilots[0].Name} and {pilots[1].Name}",
                _ => $"{pilots[0].Name} and {pilots.Count - 1} others",
            };
    }

    private void ShowLaunch()
    {
        var me = _info.Pilots.FirstOrDefault(p => p.Me);
        bool sided = me is { Team: >= 0 };
        (_launch.Text, _launch.Disabled) = _info.Phase switch
        {
            MatchPhase.Ended => ("Match over", true),
            _ when !sided => ("Pick a side", true),
            _ when _info.Out.Contains(me!.Team) => ("Your side is out", true),
            MatchPhase.Active => ("Launch", false),
            _ => (me!.Ready ? "Stand down" : "Ready", false),
        };
    }

    private void ShowRules()
    {
        Clear(_rules);
        foreach (var (name, value) in _info.Rules)
        {
            var pair = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            pair.AddThemeConstantOverride("separation", -2);
            pair.AddChild(Centered(name, UiKit.TextStyle.Label));
            pair.AddChild(Centered(value, UiKit.TextStyle.Body));
            _rules.AddChild(pair);
        }

        static Label Centered(string text, UiKit.TextStyle style)
        {
            var label = UiKit.MakeLabel(text, style);
            label.HorizontalAlignment = HorizontalAlignment.Center;
            label.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            return label;
        }
    }

    public void Pick(int id)
    {
        _picked = _picked == id ? null : id;
        ShowPilots();
    }

    private void ShowPilots()
    {
        Arrange(_info.Teams.Length);
        foreach (var side in _sides[.._info.Teams.Length])
            side.Show(_info, _picked);
        _undecided.Show(_info, _picked);
        var undecided = _info.Pilots.FirstOrDefault(p => p.Id == _picked && p is { Team: < 0, Me: false });
        _undecidedPicked.Visible = undecided is not null;
        _undecidedPicked.Show(_info, undecided);
    }

    private static string Clock(double seconds)
    {
        var played = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return played.TotalHours >= 1
            ? $"{(int)played.TotalHours}:{played.Minutes:00}:{played.Seconds:00}"
            : $"{played.Minutes:00}:{played.Seconds:00}";
    }

    private static void Clear(Node parent)
    {
        foreach (var child in parent.GetChildren())
        {
            parent.RemoveChild(child);
            child.QueueFree();
        }
    }

    // ---- chat --------------------------------------------------------------------------------------------------------

    public void SetLog(string bbcode) => _log.Text = bbcode;

    private void ShowChannel()
    {
        bool sided = _info.Pilots.Any(p => p is { Me: true, Team: >= 0 });
        _toTeam.Text = sided ? "Team" : "No side yet";
        _toAll.Selected = !TeamChat;
        _toTeam.Selected = TeamChat;
        _input.PlaceholderText = "Press Enter to talk";
    }

    // The screen's keys. False when the key means nothing here. Called before the focused control sees the key:
    // a LineEdit that handles Enter by itself swallows the next keystrokes until another Enter.
    public bool HandleKey(Key key)
    {
        bool enter = key is Key.Enter or Key.KpEnter;
        foreach (var side in _sides)
            if (side.Renaming)
            {
                if (enter)
                    side.SaveName();
                else if (key == Key.Escape)
                    side.StopRenaming();
                return enter || key == Key.Escape;
            }

        if (_input.HasFocus())
        {
            if (_suggestions.HandleKey(key))
                return true;
            string text = _input.Text.Trim();
            if (key == Key.Tab && text.StartsWith('@'))
            {
                if (_actions.CompleteName(_input.Text, _input.Text == _completed) is { } line)
                    Write(_completed = line);
                return true;
            }
            if (!enter && key != Key.Escape)
                return false;
            _input.ReleaseFocus(); // as in flight: Enter again to say more, and the other keys work meanwhile
            if (enter && text.Length > 0)
            {
                SfxManager.Instance?.PlayUi(SfxManager.SfxId.ChatSend);
                _input.Clear();
                _suggestions.Refresh();
                _actions.Say(text, TeamChat);
            }
            return true;
        }

        switch (key)
        {
            case Key.Enter or Key.KpEnter:
                _input.GrabFocus();
                return true;
            case Key.Q or Key.E when _info.Host:
                _actions.StepMap(key == Key.E ? 1 : -1);
                return true;
            case Key.Escape:
                _actions.ShowMenu();
                return true;
            default:
                return false;
        }
    }

    // Start a whisper to this pilot.
    private void WhisperTo(LobbyPilot pilot) => WhisperTo(pilot.Id, pilot.Name);

    public void WhisperTo(int id, string name)
    {
        _input.GrabFocus();
        Write(ChatEntry.To(id, name));
    }

    private void Write(string text)
    {
        _input.Text = text;
        _input.CaretColumn = text.Length;
        _suggestions.Refresh();
    }

    // ---- parts -------------------------------------------------------------------------------------------------------

    // What can be done with the pilot who is picked.
    private sealed partial class PilotActions : HBoxContainer
    {
        private readonly ILobbyActions _actions;

        private readonly Action<LobbyPilot> _whisper;

        public PilotActions(ILobbyActions actions, Action<LobbyPilot> whisper)
        {
            (_actions, _whisper) = (actions, whisper);
            CustomMinimumSize = new Vector2(0, 44);
            AddThemeConstantOverride("separation", 0);
        }

        public void Show(LobbyInfo info, LobbyPilot? pilot)
        {
            Clear(this);
            if (pilot is null or { Me: true })
                return;
            var name = UiKit.MakeLabel(pilot.Name, UiKit.TextStyle.Name);
            name.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            name.CustomMinimumSize = new Vector2(66, 0);
            name.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            AddChild(name);
            Add("Whisper", () => _whisper(pilot));
            Add(pilot.Muted ? "Unmute" : "Mute", () => _actions.SetMuted(pilot, !pilot.Muted));
            var me = info.Pilots.FirstOrDefault(p => p.Me);
            bool may = pilot.Team >= 0 && (info.Host || me is { Commander: true } && me.Team == pilot.Team);
            if (may && !pilot.Commander)
                Add("Make commander", () => _actions.MakeCommander(pilot));
            if (may && !pilot.Flying)
                Add("Remove", () => _actions.Remove(pilot));

            void Add(string text, Action pressed)
            {
                var button = UiKit.MakeButton(text, pressed);
                button.FocusMode = FocusModeEnum.None;
                button.SizeFlagsVertical = SizeFlags.ShrinkCenter;
                AddChild(button);
            }
        }
    }

    // The pilots who haven't picked a side, in one line. Any of them can be picked, to whisper to them or to mute them.
    private sealed partial class Undecided : HFlowContainer
    {
        private readonly Action<int> _pick;

        public Undecided(Action<int> pick)
        {
            _pick = pick;
            AddThemeConstantOverride("h_separation", 0);
            AddThemeConstantOverride("v_separation", 0);
        }

        public void Show(LobbyInfo info, int? picked)
        {
            Clear(this);
            var pilots = info.Pilots.Where(p => p.Team < 0).ToList();
            Visible = pilots.Count > 0;
            var caption = UiKit.MakeLabel("Choosing a side", UiKit.TextStyle.Label);
            caption.CustomMinimumSize = new Vector2(caption.GetMinimumSize().X + 8, 40);
            caption.VerticalAlignment = VerticalAlignment.Center;
            AddChild(caption);
            foreach (var pilot in pilots)
            {
                var name = UiKit.MakeButton(pilot.Me ? $"{pilot.Name} (you)" : pilot.Name, () => _pick(pilot.Id));
                name.FocusMode = FocusModeEnum.None;
                name.TextSize = DesignTokens.DataSize;
                name.Selected = pilot.Id == picked;
                AddChild(name);
            }
        }
    }

    // One side: its name, its pilots, and the way onto it.
    private sealed partial class TeamSide : Control
    {
        // The columns' shares of the width: while waiting, and while there is a match to count.
        private static readonly string[] WaitHeads = ["Pilot", "Ping", "State"];
        private static readonly float[] WaitShares = [57f, 15f, 28f];
        private static readonly string[] MatchHeads = ["Pilot", "Kills", "Ships lost", "Deaths", "Points"];
        private static readonly float[] MatchShares = [42f, 11f, 19f, 14f, 14f];

        private readonly int _team;
        private readonly ILobbyActions _actions;
        private readonly Action<int> _pick;
        private readonly Dictionary<int, PilotRow> _rows = [];
        private readonly VBoxContainer _all = new();
        private readonly HBoxContainer _head = new();
        private readonly HBoxContainer _heads = new();
        private readonly ScrollContainer _scroll = new();
        private readonly VBoxContainer _list = new();
        private readonly Label _nobody = UiKit.MakeLabel("Nobody yet", UiKit.TextStyle.Body, DesignTokens.Text2);
        private readonly PilotActions _picked;
        private readonly HBoxContainer _foot = new();
        private string[]? _shownHeads;
        private LineEdit? _name;
        private LobbyInfo _info = new();

        public bool Renaming => _name is not null;

        // Several sides share a column: what a side takes up beside its pilots goes into its first line.
        private bool Compact => _info.Teams.Length > 2;

        public TeamSide(int team, ILobbyActions actions, Action<int> pick, Action<LobbyPilot> whisper)
        {
            (_team, _actions, _pick) = (team, actions, pick);
            _picked = new PilotActions(actions, whisper);
            SizeFlagsVertical = SizeFlags.ExpandFill;
            CustomMinimumSize = new Vector2(0, 260);
            // The rows reach over the edges, so that their text starts where the headings do.
            _all.SetAnchorsAndOffsetsPreset(LayoutPreset.TopWide);
            _all.AddThemeConstantOverride("separation", 0);
            AddChild(_all);

            _head.CustomMinimumSize = new Vector2(0, 40);
            _head.AddThemeConstantOverride("separation", 12);
            _all.AddChild(_head);
            _heads.CustomMinimumSize = new Vector2(0, 28);
            _heads.AddThemeConstantOverride("separation", PilotRow.Gap);
            _all.AddChild(_heads);

            _scroll.HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled;
            _list.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            _list.AddThemeConstantOverride("separation", 0);
            _scroll.AddChild(_list);
            var hang = new MarginContainer();
            hang.AddThemeConstantOverride("margin_left", -ListRow.Side);
            hang.AddThemeConstantOverride("margin_right", -ListRow.Side);
            hang.AddChild(_scroll);
            _all.AddChild(hang);
            _nobody.CustomMinimumSize = new Vector2(0, 52);
            _nobody.VerticalAlignment = VerticalAlignment.Center;
            _all.AddChild(_nobody);

            _all.AddChild(_picked);
            _all.AddChild(new LineDivider());
            _foot.CustomMinimumSize = new Vector2(0, 50);
            _all.AddChild(_foot);
            Resized += FitList;
        }

        // As tall as its rows, until they no longer fit.
        private void FitList()
        {
            float rows = _list.GetCombinedMinimumSize().Y;
            float others = _all.GetCombinedMinimumSize().Y - _scroll.GetCombinedMinimumSize().Y;
            _scroll.CustomMinimumSize = new Vector2(0, Mathf.Max(0, Mathf.Min(rows, Size.Y - others)));
        }

        public void Show(LobbyInfo info, int? picked)
        {
            _info = info;
            bool match = info.Phase != MatchPhase.Lobby;
            var pilots = info.Pilots.Where(p => p.Team == _team).OrderBy(p => p.Id).ToList();
            var me = info.Pilots.FirstOrDefault(p => p.Me);
            bool ours = me?.Team == _team;
            CustomMinimumSize = new Vector2(0, Compact ? 124 : 260);
            _heads.Visible = info.Teams.Length <= 4 || _team < 2; // with three in a column, only over the first
            _foot.Visible = !Compact;
            _nobody.CustomMinimumSize = new Vector2(0, Compact ? 36 : 52);
            if (Renaming && !(ours && info.MayRename))
                _name = null;
            if (!Renaming)
                ShowHead(pilots.Count, ours);
            ShowHeads(match ? MatchHeads : WaitHeads, match ? MatchShares : WaitShares);

            foreach (int gone in _rows.Keys.Except(pilots.Select(p => p.Id)).ToArray())
            {
                _list.RemoveChild(_rows[gone]);
                _rows[gone].QueueFree();
                _rows.Remove(gone);
            }
            for (int i = 0; i < pilots.Count; i++)
            {
                int id = pilots[i].Id;
                if (!_rows.TryGetValue(id, out var row))
                {
                    _rows[id] = row = new PilotRow();
                    row.Picked += () => _pick(id);
                    _list.AddChild(row);
                }
                _list.MoveChild(row, i);
                row.Show(pilots[i], match, match ? MatchShares : WaitShares);
                row.Selected = id == picked;
            }
            _nobody.Visible = pilots.Count == 0;

            var chosen = pilots.FirstOrDefault(p => p.Id == picked);
            _picked.Visible = !Compact || chosen is not null;
            _picked.Show(info, chosen);
            ShowFoot();
            Callable.From(FitList).CallDeferred();
        }

        private void ShowHead(int count, bool ours)
        {
            Clear(_head);
            var name = UiKit.MakeLabel(_info.Teams[_team], UiKit.TextStyle.Title, DesignTokens.FactionText(_team));
            name.SizeFlagsVertical = SizeFlags.ShrinkCenter;
            _head.AddChild(name);
            var line = UiKit.MakeLabel(
                (
                    _info.Out.Contains(_team) ? "Out"
                    : count == 1 ? "1 pilot"
                    : $"{count} pilots"
                ) + (ours && !Compact ? ", your side" : ""),
                UiKit.TextStyle.Data,
                DesignTokens.Text2
            );
            line.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            line.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            _head.AddChild(line);
            if (ours && _info.MayRename)
            {
                var rename = UiKit.MakeButton("Rename", StartRenaming, ButtonVariant.Ghost);
                rename.FocusMode = FocusModeEnum.None;
                rename.TextSize = DesignTokens.LabelSize;
                _head.AddChild(rename);
            }
            if (Compact && JoinButton() is { } join)
            {
                join.TextSize = DesignTokens.LabelSize;
                _head.AddChild(join);
            }
            if (_info.Phase == MatchPhase.Lobby)
                return;
            var score = UiKit.MakeLabel(
                _info.Scores[_team].ToString("N0", CultureInfo.InvariantCulture),
                UiKit.TextStyle.Title
            );
            score.TooltipText = "The side's points in this match";
            score.MouseFilter = MouseFilterEnum.Stop;
            score.SizeFlagsVertical = SizeFlags.ShrinkCenter;
            _head.AddChild(score);
        }

        private void ShowHeads(string[] names, float[] shares)
        {
            if (_shownHeads == names)
                return;
            _shownHeads = names;
            Clear(_heads);
            for (int i = 0; i < names.Length; i++)
            {
                var head = UiKit.MakeLabel(names[i], UiKit.TextStyle.Label);
                head.SizeFlagsHorizontal = SizeFlags.ExpandFill;
                head.SizeFlagsStretchRatio = shares[i];
                head.ClipText = true;
                _heads.AddChild(head);
            }
        }

        private void ShowFoot()
        {
            Clear(_foot);
            if (JoinButton() is not { } button)
                return;
            var hint = UiKit.MakeLabel("", UiKit.TextStyle.Data, DesignTokens.Text2);
            hint.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            _foot.AddChild(hint);
            _foot.AddChild(button);
        }

        // Nothing to join once the match or this side is over.
        private FlatButton? JoinButton()
        {
            var me = _info.Pilots.FirstOrDefault(p => p.Me);
            bool sided = me is { Team: >= 0 },
                ours = me?.Team == _team;
            if (_info.Phase == MatchPhase.Ended || (!ours && _info.Out.Contains(_team)))
                return null;
            string text =
                ours ? "Leave"
                : sided ? "Switch"
                : "Join";
            string where =
                ours ? " this side"
                : sided ? " to this side"
                : " this side";
            var button = UiKit.MakeButton(
                Compact ? text : text + where,
                () => _actions.PickTeam(ours ? -1 : _team),
                sided ? ButtonVariant.Secondary : ButtonVariant.Primary
            );
            button.FocusMode = FocusModeEnum.None;
            button.SizeFlagsVertical = SizeFlags.ShrinkCenter;
            return button;
        }

        // ---- the side's name ----

        private void StartRenaming()
        {
            Clear(_head);
            _name = new LineEdit
            {
                Text = _info.Teams[_team],
                MaxLength = Wire.TeamNameMaxLength,
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
            };
            _head.AddChild(_name);
            Add("Save", SaveName);
            Add("Cancel", StopRenaming);
            _name.GrabFocus();
            _name.SelectAll();

            void Add(string text, Action pressed)
            {
                var button = UiKit.MakeButton(text, pressed);
                button.FocusMode = FocusModeEnum.None;
                _head.AddChild(button);
            }
        }

        public void SaveName()
        {
            string name = _name?.Text.Trim() ?? "";
            if (name.Length > 0)
                _actions.Rename(_team, name);
            StopRenaming();
        }

        public void StopRenaming()
        {
            _name = null;
            ShowHead(_rows.Count, ours: true);
        }
    }

    // A callsign, cut short where it doesn't fit, with "You" right behind our own.
    private sealed partial class NameLine : Control
    {
        private const string You = "You";
        private const float YouGap = 9f;

        private readonly TextLine _text = new() { TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis };
        private bool _me;
        private bool _muted;

        public NameLine()
        {
            MouseFilter = MouseFilterEnum.Ignore;
            CustomMinimumSize = new Vector2(0, UiFonts.Medium.GetHeight(DesignTokens.NameSize));
            Resized += QueueRedraw;
        }

        public void Show(LobbyPilot pilot)
        {
            _text.Clear();
            _text.AddString(pilot.Name, UiFonts.Medium, DesignTokens.NameSize);
            (_me, _muted) = (pilot.Me, pilot.Muted);
            QueueRedraw();
        }

        public override void _Draw()
        {
            float you = _me ? UiFonts.Regular.GetStringSize(You, fontSize: DesignTokens.LabelSize).X + YouGap : 0f;
            _text.Width = -1f;
            float width = Mathf.Min(_text.GetLineWidth(), Size.X - you);
            _text.Width = Mathf.Max(1f, width + 1f);
            _text.Draw(GetCanvasItem(), Vector2.Zero, _muted ? DesignTokens.TextDim : DesignTokens.TextHi);
            if (_me)
                DrawString(
                    UiFonts.Regular,
                    new Vector2(width + YouGap, _text.GetLineAscent()),
                    You,
                    fontSize: DesignTokens.LabelSize,
                    modulate: DesignTokens.Text2
                );
        }
    }

    // One pilot of a side.
    private sealed partial class PilotRow : ListRow
    {
        public const int Gap = 8;

        private readonly HBoxContainer _cells = new() { MouseFilter = MouseFilterEnum.Ignore };
        private readonly NameLine _name = new();
        private readonly Label _line = UiKit.MakeLabel("", UiKit.TextStyle.Label);
        private readonly VBoxContainer _who = new() { MouseFilter = MouseFilterEnum.Ignore };
        private readonly List<Label> _values = [];
        private readonly Dot _dot = new();
        private bool? _match;

        public PilotRow()
        {
            TakesFocus = false;
            CustomMinimumSize = new Vector2(0, 52);
            _cells.AddThemeConstantOverride("separation", Gap);
            AddChild(_cells);

            _who.Alignment = BoxContainer.AlignmentMode.Center;
            _who.AddThemeConstantOverride("separation", -4);
            _who.AddChild(_name);
            _line.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            _who.AddChild(_line);
            _cells.AddChild(_who);
        }

        public void Show(LobbyPilot pilot, bool match, float[] shares)
        {
            if (_match != match)
                Lay(match, shares);
            _name.Show(pilot);

            var (state, color) =
                pilot.Away ? ("Away", DesignTokens.Warn)
                : match ? (pilot.Flying ? "Flying" : "Not flying", pilot.Flying ? DesignTokens.Ok : DesignTokens.TextDim)
                : (pilot.Ready ? "Ready" : "Not ready", pilot.Ready ? DesignTokens.Ok : DesignTokens.TextDim);
            string ping = pilot.PingMs > 0 ? pilot.PingMs.ToString(CultureInfo.InvariantCulture) : "";
            string[] values = match
                ? pilot.Score is { } s
                    ? [Number(s.Kills), Number(s.Ejects), Number(s.Deaths), Number(s.Points)]
                    : ["0", "0", "0", "0"]
                : [ping, state];
            for (int i = 0; i < values.Length; i++)
                _values[i].Text = values[i];
            _dot.Color = color;

            List<string> line = [];
            if (pilot.Commander)
                line.Add("Commander");
            if (match)
            {
                line.Add(line.Count > 0 ? state.ToLowerInvariant() : state);
                if (ping.Length > 0)
                    line.Add($"{ping} ms");
            }
            else if (pilot.LadderPoints is int points)
                line.Add(points == 1 ? "1 point" : $"{Number(points)} points");
            if (pilot.Muted)
                line.Add(line.Count > 0 ? "muted" : "Muted");
            _line.Text = string.Join(", ", line);
            _line.Visible = line.Count > 0;

            static string Number(int value) => value.ToString("N0", CultureInfo.InvariantCulture);
        }

        private void Lay(bool match, float[] shares)
        {
            _match = match;
            _values.Clear();
            _dot.GetParent()?.RemoveChild(_dot);
            for (int i = _cells.GetChildCount() - 1; i > 0; i--)
            {
                var cell = _cells.GetChild(i);
                _cells.RemoveChild(cell);
                cell.QueueFree();
            }
            _who.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            _who.SizeFlagsStretchRatio = shares[0];
            for (int i = 1; i < shares.Length; i++)
            {
                var value = UiKit.MakeLabel("", UiKit.TextStyle.Body);
                value.MouseFilter = MouseFilterEnum.Ignore;
                value.ClipText = true;
                value.SizeFlagsHorizontal = SizeFlags.ExpandFill;
                _values.Add(value);
                if (match || i < shares.Length - 1)
                {
                    value.SizeFlagsStretchRatio = shares[i];
                    _cells.AddChild(value);
                    continue;
                }
                // The state, with its mark.
                var cell = new HBoxContainer
                {
                    MouseFilter = MouseFilterEnum.Ignore,
                    SizeFlagsHorizontal = SizeFlags.ExpandFill,
                };
                cell.AddThemeConstantOverride("separation", 8);
                cell.SizeFlagsStretchRatio = shares[i];
                cell.AddChild(_dot);
                cell.AddChild(value);
                _cells.AddChild(cell);
            }
        }
    }
}
