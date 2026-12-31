using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Godot;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Lobby;

namespace StellarAllegiance.Ui;

// A pilot in a public game. Team is 0, 1, or -1 before they pick a side.
public sealed record BrowserPilot(string Name, int Team, bool Ready, bool Flying);

// One public game, as the list shows it. Game is null from a server that doesn't say what it plays, Ping until it is
// measured (never, for a server that is only reached through the lobby).
public sealed record BrowserGame(
    string Id,
    string Name,
    int Players,
    int Max,
    string? State,
    ListingGame? Game,
    ChartMap? Chart,
    int? Ping,
    bool Locked,
    bool Verified,
    string? Operator,
    IReadOnlyList<BrowserPilot> Pilots
)
{
    public bool Started => State is "in-progress" or "ended";
    public bool Full => Players >= Max;
    public string MapName => Game?.Map ?? "";

    public string StateText(DateTimeOffset now) =>
        State switch
        {
            "in-progress" => Game?.StartedAt is { } began ? $"Live {Clock(now - began)}" : "Live",
            "ended" => "Just ended",
            _ => Players == 0 ? "Empty" : "Waiting to start",
        };

    private static string Clock(TimeSpan played)
    {
        if (played < TimeSpan.Zero) // their clock is ahead of ours
            played = TimeSpan.Zero;
        return played.TotalHours >= 1
            ? $"{(int)played.TotalHours}:{played.Minutes:00}:{played.Seconds:00}"
            : $"{played.Minutes:00}:{played.Seconds:00}";
    }
}

// Find a match: the public games on the left, with search, filters and sorting; the chosen one on the right, with its
// map as a star chart, its rules and who is in it. It only shows and picks; whoever owns it feeds it the games and
// does the joining (ServerLobbyOverlay).
public sealed partial class MatchBrowser : VBoxContainer
{
    private enum Column
    {
        Game,
        Map,
        State,
        Pilots,
        Ping,
    }

    // The columns' shares of the width.
    private static readonly float[] Shares = [26f, 24f, 22f, 12f, 16f];
    private const int CellGap = 10;
    private const int MostNames = 28; // of all sides together, before "and 3 more"

    private readonly Dictionary<string, BrowserGame> _games = [];
    private readonly Dictionary<string, GameRow> _rows = [];
    private readonly List<string> _shown = []; // ids, in the order of the list

    // The order by ping holds still while the pings move a little: it follows the first measurement, until the
    // player sorts again.
    private readonly Dictionary<string, int> _pingOrder = [];

    private readonly SortHeader[] _heads = new SortHeader[Shares.Length];
    private Column _sort = Column.Ping;
    private bool _descending;
    private string _search = "";
    private bool _hasPilots;
    private bool _notStarted;
    private bool _room;
    private string? _chosen;
    private string _empty = "Looking for games…";
    private double _sinceTick;

    private SearchField _searchField = null!;
    private ScrollContainer _scroll = null!;
    private VBoxContainer _list = null!;
    private Label _nothing = null!;
    private Label _notice = null!;
    private Control _detail = null!;
    private Label _name = null!;
    private Label _line = null!;
    private Label _trust = null!;
    private HFlowContainer _rules = null!;
    private StarChart _chart = null!;
    private readonly SidePilots[] _sides = new SidePilots[Wire.MaxTeams];
    private Label _undecided = null!;
    private FlatButton _join = null!;
    private BrowserGame? _drawn;

    public event Action<string>? Joined; // with the game's id
    public event Action? ConnectPressed;

    public MatchBrowser()
    {
        UiFonts.EnsureLoaded();
        AddThemeConstantOverride("separation", 14);
        SizeFlagsVertical = SizeFlags.ExpandFill;

        var body = new HBoxContainer { SizeFlagsVertical = SizeFlags.ExpandFill };
        body.AddThemeConstantOverride("separation", 56);
        AddChild(body);
        body.AddChild(BuildList());
        body.AddChild(BuildDetail());
        AddChild(BuildFoot());
        SortBy(_sort, _descending);
        ShowChosen();
    }

    // ---- what it is given --------------------------------------------------------------------------------------------

    public void SetGames(IEnumerable<BrowserGame> games)
    {
        _games.Clear();
        foreach (var game in games)
        {
            _games[game.Id] = game;
            if (game.Ping is int ping)
                _pingOrder.TryAdd(game.Id, ping);
        }
        Rebuild();
    }

    // What to say while there is no game at all: still looking, none up, or the lobby is out of reach.
    public void SetEmptyText(string text)
    {
        _empty = text;
        ShowNothing();
    }

    // A short line at the foot: what is happening with the join, or why it failed.
    public void SetNotice(string text, bool bad = false)
    {
        _notice.Text = text;
        _notice.AddThemeColorOverride("font_color", bad ? DesignTokens.Warn : DesignTokens.Text2);
    }

    // The screen's keys. False when the key means nothing here.
    public bool HandleKey(Key key)
    {
        switch (key)
        {
            case Key.J:
                QuickJoin();
                return true;
            case Key.C:
                ConnectPressed?.Invoke();
                return true;
            case Key.Enter or Key.KpEnter when _chosen is not null:
                Join();
                return true;
            case Key.Up or Key.Down when _shown.Count > 0:
                int at = _chosen is null ? -1 : _shown.IndexOf(_chosen);
                Choose(_shown[Mathf.Clamp(at + (key == Key.Down ? 1 : -1), 0, _shown.Count - 1)]);
                _scroll.EnsureControlVisible(_rows[_chosen!]);
                return true;
            default:
                return false;
        }
    }

    // ---- building ----------------------------------------------------------------------------------------------------

    private Control BuildList()
    {
        var side = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsStretchRatio = 0.86f };
        side.AddThemeConstantOverride("separation", 0);

        var tools = new HBoxContainer();
        tools.AddThemeConstantOverride("separation", 4);
        _searchField = new SearchField
        {
            Hint = "Search games, maps or pilots",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(220, 0),
        };
        _searchField.Changed += text =>
        {
            _search = text.Trim();
            Rebuild();
        };
        tools.AddChild(_searchField);
        tools.AddChild(new Control { CustomMinimumSize = new Vector2(14, 0) });
        AddFilter("Has pilots", on => _hasPilots = on);
        AddFilter("Not started", on => _notStarted = on);
        AddFilter("Room to join", on => _room = on);
        side.AddChild(tools);

        var heads = new MarginContainer();
        heads.AddThemeConstantOverride("margin_left", ListRow.Side);
        heads.AddThemeConstantOverride("margin_right", ListRow.Side);
        heads.AddThemeConstantOverride("margin_top", 14);
        var headRow = new HBoxContainer();
        headRow.AddThemeConstantOverride("separation", CellGap);
        heads.AddChild(headRow);
        for (int i = 0; i < Shares.Length; i++)
        {
            var column = (Column)i;
            _heads[i] = SortHeader.Create(column.ToString(), Shares[i], () => PickSort(column));
            headRow.AddChild(_heads[i]);
        }
        side.AddChild(heads);

        _nothing = UiKit.MakeLabel("", UiKit.TextStyle.Body, DesignTokens.Text2);
        _nothing.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _nothing.CustomMinimumSize = new Vector2(0, 70);
        _nothing.VerticalAlignment = VerticalAlignment.Center;
        var nothingBox = new MarginContainer();
        nothingBox.AddThemeConstantOverride("margin_left", ListRow.Side);
        nothingBox.AddChild(_nothing);
        side.AddChild(nothingBox);

        _scroll = new ScrollContainer
        {
            SizeFlagsVertical = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        };
        _list = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _list.AddThemeConstantOverride("separation", 0);
        _scroll.AddChild(_list);
        side.AddChild(_scroll);
        return side;

        void AddFilter(string text, Action<bool> set)
        {
            var filter = UiKit.MakeButton(text, null);
            filter.FocusMode = FocusModeEnum.None;
            filter.CustomMinimumSize = new Vector2(0, 44);
            filter.Pressed += () =>
            {
                filter.Selected = !filter.Selected;
                set(filter.Selected);
                _searchField.Release();
                Rebuild();
            };
            tools.AddChild(filter);
        }
    }

    private Control BuildDetail()
    {
        var side = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        side.AddThemeConstantOverride("separation", 2);
        _detail = side;

        _name = Centered(UiKit.TextStyle.Display);
        _line = Centered(UiKit.TextStyle.Name);
        _line.AddThemeFontOverride("font", UiFonts.Regular);
        _rules = new HFlowContainer
        {
            Alignment = FlowContainer.AlignmentMode.Center,
            CustomMinimumSize = new Vector2(0, 24),
        };
        _rules.AddThemeConstantOverride("h_separation", 18);
        side.AddChild(_rules);
        _trust = Centered(UiKit.TextStyle.Label);
        _trust.AddThemeColorOverride("font_color", DesignTokens.Warn);
        _trust.Text = "This server is not verified: the match won't count for the ladder.";

        var map = new ChartView();
        side.AddChild(map);
        _chart = map.Chart;

        var sides = new GridContainer { Columns = 2 };
        sides.AddThemeConstantOverride("h_separation", 40);
        sides.AddThemeConstantOverride("v_separation", 10);
        for (int i = 0; i < _sides.Length; i++)
            sides.AddChild(_sides[i] = new SidePilots(i));
        side.AddChild(new Control { CustomMinimumSize = new Vector2(0, 8) });
        side.AddChild(sides);
        _undecided = Centered(UiKit.TextStyle.Label);
        return side;

        Label Centered(UiKit.TextStyle style)
        {
            var label = UiKit.MakeLabel("", style);
            label.HorizontalAlignment = HorizontalAlignment.Center;
            label.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            side.AddChild(label);
            return label;
        }
    }

    private Control BuildFoot()
    {
        var foot = new HBoxContainer();
        foot.AddThemeConstantOverride("separation", 4);
        // The first button's text starts at the list's edge; its fill hangs over.
        var hang = new MarginContainer();
        hang.AddThemeConstantOverride("margin_left", -14);
        hang.AddChild(foot);
        AddKey("J", "Quick join", QuickJoin);
        AddKey("C", "Connect to…", () => ConnectPressed?.Invoke());
        _notice = UiKit.MakeLabel("", UiKit.TextStyle.Data, DesignTokens.Text2);
        _notice.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _notice.HorizontalAlignment = HorizontalAlignment.Right;
        _notice.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        foot.AddChild(_notice);
        foot.AddChild(new Control { CustomMinimumSize = new Vector2(16, 0) });
        _join = UiKit.MakeButton("Join", Join, ButtonVariant.Primary);
        _join.Keys = "Enter";
        _join.TextSize = DesignTokens.TitleSize;
        _join.CustomMinimumSize = new Vector2(260, 60);
        _join.FocusMode = FocusModeEnum.None;
        foot.AddChild(_join);
        return hang;

        void AddKey(string key, string text, Action pressed)
        {
            var button = UiKit.MakeButton(text, pressed);
            button.Keys = key;
            button.FocusMode = FocusModeEnum.None;
            button.CustomMinimumSize = new Vector2(0, 44);
            button.SizeFlagsVertical = SizeFlags.ShrinkCenter;
            foot.AddChild(button);
        }
    }

    // ---- the list ----------------------------------------------------------------------------------------------------

    private void PickSort(Column column)
    {
        if (column == Column.Ping || _sort == Column.Ping)
        {
            _pingOrder.Clear();
            foreach (var game in _games.Values)
                if (game.Ping is int ping)
                    _pingOrder[game.Id] = ping;
        }
        // The other way round on a second press; the fullest game first.
        SortBy(column, column == _sort ? !_descending : column == Column.Pilots);
        Rebuild();
    }

    private void SortBy(Column column, bool descending)
    {
        (_sort, _descending) = (column, descending);
        for (int i = 0; i < _heads.Length; i++)
            _heads[i].Set(i == (int)column, descending);
    }

    private bool Matches(BrowserGame game)
    {
        if ((_hasPilots && game.Players == 0) || (_notStarted && game.Started) || (_room && (game.Full || game.Locked)))
            return false;
        return _search.Length == 0
            || Has(game.Name)
            || Has(game.MapName)
            || (game.Operator is { } host && Has(host))
            || game.Pilots.Any(p => Has(p.Name));

        bool Has(string text) => text.Contains(_search, StringComparison.OrdinalIgnoreCase);
    }

    private List<BrowserGame> Sorted()
    {
        var games = _games.Values.Where(Matches).ToList();
        games.Sort(
            (a, b) =>
            {
                int order = _sort switch
                {
                    Column.Map => string.Compare(a.MapName, b.MapName, StringComparison.OrdinalIgnoreCase),
                    Column.State => Stage(a).CompareTo(Stage(b)),
                    Column.Pilots => a.Players.CompareTo(b.Players),
                    Column.Ping => Known(a).CompareTo(Known(b)),
                    _ => 0,
                };
                if (_descending)
                    order = -order;
                if (order == 0)
                    order =
                        string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase)
                        * (_sort == Column.Game && _descending ? -1 : 1);
                return order != 0 ? order : string.CompareOrdinal(a.Id, b.Id);
            }
        );
        return games;

        // Games you can still get into from the start come first.
        static int Stage(BrowserGame game) =>
            game.State switch
            {
                "in-progress" => 1,
                "ended" => 3,
                _ => game.Players > 0 ? 0 : 2,
            };

        // A game without a ping goes last, whichever way the column is sorted.
        int Known(BrowserGame game) =>
            _pingOrder.TryGetValue(game.Id, out int ping) ? ping
            : _descending ? -1
            : int.MaxValue;
    }

    private void Rebuild()
    {
        var games = Sorted();
        _shown.Clear();
        _shown.AddRange(games.Select(g => g.Id));
        foreach (string gone in _rows.Keys.Except(_shown).ToArray())
        {
            _rows[gone].QueueFree();
            _rows.Remove(gone);
        }

        // The choice stays while its game is in the list, and falls to the first one when it is not.
        if (_chosen is null || !_shown.Contains(_chosen))
            _chosen = _shown.Count > 0 ? _shown[0] : null;

        var now = DateTimeOffset.UtcNow;
        for (int i = 0; i < games.Count; i++)
        {
            var game = games[i];
            if (!_rows.TryGetValue(game.Id, out var row))
            {
                _rows[game.Id] = row = new GameRow();
                string id = game.Id;
                row.Picked += () =>
                {
                    _searchField.Release();
                    Choose(id);
                };
                row.Opened += Join;
                _list.AddChild(row);
            }
            _list.MoveChild(row, i);
            row.Show(game, now);
            row.Selected = game.Id == _chosen;
        }
        ShowNothing();
        ShowChosen();
    }

    private void ShowNothing()
    {
        _nothing.Text =
            _shown.Count > 0 ? ""
            : _games.Count > 0 ? "No game matches. Clear a filter, or host one yourself."
            : _empty;
        _nothing.GetParent<Control>().Visible = _shown.Count == 0;
    }

    private void Choose(string id)
    {
        if (_chosen == id)
            return;
        if (_chosen is not null && _rows.TryGetValue(_chosen, out var before))
            before.Selected = false;
        _chosen = id;
        _rows[id].Selected = true;
        SetNotice("");
        ShowChosen();
    }

    public override void _Process(double delta)
    {
        _sinceTick += delta;
        if (_sinceTick < 1.0 || !IsVisibleInTree())
            return;
        _sinceTick = 0;
        var now = DateTimeOffset.UtcNow;
        foreach (string id in _shown)
            if (_games[id].State == "in-progress")
                _rows[id].Show(_games[id], now);
        if (_drawn is { State: "in-progress" } game)
            _line.Text = LineOf(game, now);
    }

    // ---- the chosen game ---------------------------------------------------------------------------------------------

    private void ShowChosen()
    {
        var game = _chosen is null ? null : _games.GetValueOrDefault(_chosen);
        _join.Disabled = game is null;
        _join.Symbol = game is { Locked: true } ? UiIcons.Lock : null;
        // Hidden without giving up its width, or the list would jump.
        _detail.Modulate = game is null ? Colors.Transparent : Colors.White;
        if (game is null || game == _drawn)
        {
            _drawn = game;
            return;
        }
        _drawn = game;

        _name.Text = game.Name;
        _line.Text = LineOf(game, DateTimeOffset.UtcNow);
        _trust.Visible = !game.Verified;
        ShowRules(game);
        _chart.SetMap(game.Chart);
        int count = Math.Clamp(game.Game?.Teams?.Length ?? 0, 2, _sides.Length);
        for (int i = 0; i < _sides.Length; i++)
        {
            _sides[i].Visible = i < count;
            if (i < count)
                _sides[i].Show(game, count);
        }
        string undecided = string.Join(", ", game.Pilots.Where(p => p.Team < 0).Select(p => p.Name));
        _undecided.Text = undecided.Length > 0 ? $"Choosing a side: {undecided}" : "";
        _undecided.Visible = undecided.Length > 0;
    }

    private static string LineOf(BrowserGame game, DateTimeOffset now)
    {
        string state = game.StateText(now);
        if (game.MapName.Length == 0)
            return state;
        return game.Chart is { } chart
            ? $"{game.MapName}, {chart.Sectors.Count} {(chart.Sectors.Count == 1 ? "sector" : "sectors")}. {state}"
            : $"{game.MapName}. {state}";
    }

    private void ShowRules(BrowserGame game)
    {
        foreach (var child in _rules.GetChildren())
        {
            _rules.RemoveChild(child);
            child.QueueFree();
        }
        if (game.Game?.Rules is { } rules)
        {
            if (rules.Win is { Length: > 0 } win)
                Add("Win by", win);
            Add("Credits", rules.Credits.ToString("N0", CultureInfo.InvariantCulture));
            Add("Fog of war", OnOff(rules.Fog));
            Add("Drones", OnOff(rules.Drones));
        }
        if (!string.IsNullOrEmpty(game.Operator))
            Add("Host", game.Operator);

        static string OnOff(bool on) => on ? "On" : "Off";

        void Add(string name, string value)
        {
            var pair = new HBoxContainer();
            pair.AddThemeConstantOverride("separation", 6);
            pair.AddChild(UiKit.MakeLabel(name, UiKit.TextStyle.Data, DesignTokens.Text2));
            pair.AddChild(UiKit.MakeLabel(value, UiKit.TextStyle.Data));
            _rules.AddChild(pair);
        }
    }

    // ---- joining -----------------------------------------------------------------------------------------------------

    private void Join()
    {
        if (_chosen is not null)
            Joined?.Invoke(_chosen);
    }

    // Into the best open game: one with pilots, near, and the fullest of those about as near.
    private void QuickJoin()
    {
        var best = _games
            .Values.Where(g => g is { Locked: false, Full: false, State: not "ended" })
            .OrderByDescending(g => g.Players > 0)
            .ThenBy(g => (g.Ping ?? 200) / 40)
            .ThenByDescending(g => g.Players)
            .ThenBy(g => g.Name, StringComparer.Ordinal)
            .FirstOrDefault();
        if (best is null)
        {
            SetNotice("There is no open game to join right now.", bad: true);
            return;
        }
        if (_shown.Contains(best.Id))
            Choose(best.Id);
        Joined?.Invoke(best.Id);
    }

    // ---- parts -------------------------------------------------------------------------------------------------------

    private sealed partial class GameRow : ListRow
    {
        private readonly Label _name = Cell(UiKit.TextStyle.Name, 0);
        private readonly Label _map = Cell(UiKit.TextStyle.Body, 1);
        private readonly Label _state = Cell(UiKit.TextStyle.Body, 2);
        private readonly Label _pilots = Cell(UiKit.TextStyle.Body, 3);
        private readonly Label _ping = Cell(UiKit.TextStyle.Body, 4);
        private readonly TextureRect _lock = UiIcons.Make(UiIcons.Lock, 15, DesignTokens.TextIdle);
        private readonly Dot _dot = new();

        public GameRow()
        {
            TakesFocus = false;
            CustomMinimumSize = new Vector2(0, 50);
            var cells = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            cells.AddThemeConstantOverride("separation", CellGap);
            AddChild(cells);
            foreach (var cell in new[] { _name, _map, _state, _pilots })
                cells.AddChild(cell);

            var last = new HBoxContainer
            {
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                SizeFlagsStretchRatio = Shares[4],
                MouseFilter = MouseFilterEnum.Ignore,
            };
            last.AddThemeConstantOverride("separation", 8);
            last.AddChild(_dot);
            last.AddChild(_ping);
            last.AddChild(_lock);
            cells.AddChild(last);
        }

        private static Label Cell(UiKit.TextStyle style, int column)
        {
            var label = UiKit.MakeLabel("", style);
            label.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            label.SizeFlagsStretchRatio = Shares[column];
            label.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            label.MouseFilter = MouseFilterEnum.Ignore;
            return label;
        }

        public void Show(BrowserGame game, DateTimeOffset now)
        {
            _name.Text = game.Name;
            _map.Text = game.MapName;
            _state.Text = game.StateText(now);
            _pilots.Text = $"{game.Players}/{game.Max}";
            _pilots.AddThemeColorOverride("font_color", game.Full ? DesignTokens.Warn : DesignTokens.TextHi);
            _ping.Text = game.Ping?.ToString(CultureInfo.InvariantCulture) ?? "";
            _lock.Visible = game.Locked;
            _dot.Color = game.Ping switch
            {
                null => Colors.Transparent,
                < 60 => DesignTokens.Ok,
                < 120 => DesignTokens.Warn,
                _ => DesignTokens.Danger,
            };
        }
    }

    // One side of the chosen game: its name, how many of its places are taken, and who is there.
    private sealed partial class SidePilots : VBoxContainer
    {
        private static readonly string[] Names = ["Iron Coil", "Ash Syndicate"]; // until the server says otherwise

        private readonly int _team;
        private readonly Label _title;
        private readonly Label _count = UiKit.MakeLabel("", UiKit.TextStyle.Label);
        private readonly HFlowContainer _pilots = new();

        public SidePilots(int team)
        {
            _team = team;
            SizeFlagsHorizontal = SizeFlags.ExpandFill;
            AddThemeConstantOverride("separation", 2);
            bool right = team % 2 == 1;

            _title = UiKit.MakeLabel("", UiKit.TextStyle.Name, DesignTokens.FactionText(team));
            var head = new HBoxContainer
            {
                Alignment = right ? BoxContainer.AlignmentMode.End : BoxContainer.AlignmentMode.Begin,
            };
            head.AddThemeConstantOverride("separation", 10);
            head.AddChild(right ? _count : _title);
            head.AddChild(right ? _title : _count);
            AddChild(head);

            _pilots.Alignment = right ? FlowContainer.AlignmentMode.End : FlowContainer.AlignmentMode.Begin;
            _pilots.AddThemeConstantOverride("h_separation", 16);
            _pilots.AddThemeConstantOverride("v_separation", 0);
            _pilots.CustomMinimumSize = new Vector2(0, 24);
            AddChild(_pilots);
        }

        public void Show(BrowserGame game, int sides)
        {
            var here = game.Pilots.Where(p => p.Team == _team).ToList();
            _title.Text = game.Game?.Teams is { } names && _team < names.Length ? names[_team] : Names[_team];
            _count.Text = $"{here.Count} of {Math.Max(game.Max / sides, here.Count)}";
            int most = MostNames / sides;

            foreach (var child in _pilots.GetChildren())
            {
                _pilots.RemoveChild(child);
                child.QueueFree();
            }
            foreach (var pilot in here.Take(most))
            {
                // Bright: in the fight, or ready for it.
                bool set = game.Started ? pilot.Flying : pilot.Ready;
                var name = UiKit.MakeLabel(
                    pilot.Name,
                    UiKit.TextStyle.Body,
                    set ? DesignTokens.TextHi : DesignTokens.TextDim
                );
                name.MouseFilter = MouseFilterEnum.Stop;
                name.TooltipText =
                    pilot.Flying ? "Flying"
                    : pilot.Ready ? "Ready"
                    : "In the lobby";
                _pilots.AddChild(name);
            }
            if (here.Count > most)
                _pilots.AddChild(UiKit.MakeLabel($"and {here.Count - most} more", UiKit.TextStyle.Body, DesignTokens.Text2));
        }
    }
}
