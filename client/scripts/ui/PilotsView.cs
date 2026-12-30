using System;
using System.Collections.Generic;
using System.Globalization;
using Godot;
using StellarAllegiance.Shared.Lobby;

namespace StellarAllegiance.Ui;

// ── PILOTS ───────────────────────────────────────────────────────────────────
// The ladder on the right, and the record of the pilot picked there on the left. It only shows and asks; PilotsLink gets
// the figures from the public lobby.
public sealed partial class PilotsView : HBoxContainer
{
    private static readonly (string Title, string Sort, float Share)[] Columns =
    [
        ("Rank", LadderSort.Points, 11f),
        ("Pilot", LadderSort.Name, 27f),
        ("Points", LadderSort.Points, 14f),
        ("Won", LadderSort.Wins, 10f),
        ("Lost", LadderSort.Losses, 10f),
        ("Kills", LadderSort.Kills, 10f),
        ("Deaths", LadderSort.Deaths, 12f),
        ("Played", LadderSort.Played, 11f),
    ];
    private const int CellGap = 8;
    private const double SearchPause = 0.3; // seconds without a new letter before the lobby is asked

    private readonly SortHeader[] _heads = new SortHeader[Columns.Length];
    private readonly List<LadderRow> _rows = [];
    private int _sorted; // the column
    private string _find = "";
    private int _page;
    private double _askIn;
    private string? _picked;

    private Label _name = null!;
    private Label _rank = null!;
    private Label _recentTitle = null!;
    private HBoxContainer _figures = null!;
    private HBoxContainer _recent = null!;
    private Control _record = null!;
    private SearchField _search = null!;
    private FlatButton _findMe = null!;
    private Label _nothing = null!;
    private VBoxContainer _list = null!;
    private ScrollContainer _scroll = null!;
    private FlatButton _more = null!;

    // The signed-in pilot; "" when nobody is.
    public string Me
    {
        get => field;
        set
        {
            field = value;
            _findMe.Visible = value.Length > 0;
        }
    } = "";

    public event Action<string, string, int>? LadderWanted; // the search, a LadderSort, the page from 1
    public event Action<string>? PilotWanted;

    public PilotsView()
    {
        UiFonts.EnsureLoaded();
        SizeFlagsVertical = SizeFlags.ExpandFill;
        AddThemeConstantOverride("separation", 72);
        AddChild(BuildRecord());
        AddChild(BuildLadder());
        MarkSorted();
    }

    // The screen has been opened: everything afresh, starting with ourselves.
    public void Open()
    {
        Ask();
        if (_picked is null && Me.Length > 0)
            Pick(Me);
    }

    public void ShowLadder(LadderDto ladder)
    {
        if (ladder.Page == 1)
        {
            foreach (var row in _rows)
                row.QueueFree();
            _rows.Clear();
        }
        _page = ladder.Page;
        foreach (var pilot in ladder.Pilots)
        {
            var row = new LadderRow(pilot) { Selected = Same(pilot.Name, _picked) };
            row.Picked += () => Pick(pilot.Name);
            _rows.Add(row);
            _list.AddChild(row);
        }
        _list.MoveChild(_more, -1);
        _more.Visible = _rows.Count < ladder.Total;
        Say(
            _rows.Count > 0 ? ""
            : _find.Length > 0 ? "No pilot by that name."
            : "Nobody has a ranked match yet."
        );
        if (_picked is null && _rows.Count > 0)
            Pick(_rows[0].Pilot.Name);
    }

    public void ShowPilot(PilotRecordDto record)
    {
        var p = record.Pilot;
        _record.Visible = true;
        _name.Text = p.Name;
        _rank.Text = p.Rank > 0 ? $"Rank {Number(p.Rank)} of {Number(record.Ranked)}" : "No ranked match yet";

        Clear(_figures);
        foreach (
            var (value, what) in new[]
            {
                (p.Points, "Points"),
                (p.Wins, "Won"),
                (p.Losses, "Lost"),
                (p.Kills, "Kills"),
                (p.Ejects, "Ships lost"),
                (p.Deaths, "Deaths"),
                (p.Played, "Played"),
            }
        )
        {
            var figure = Column(0);
            figure.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            figure.AddChild(UiKit.MakeLabel(Number(value), UiKit.TextStyle.Hero));
            figure.AddChild(UiKit.MakeLabel(what, UiKit.TextStyle.Label));
            _figures.AddChild(figure);
        }

        Clear(_recent);
        _recentTitle.Text = record.Recent.Length switch
        {
            0 => "",
            1 => "Last match",
            var n => $"Last {n} matches",
        };
        foreach (var match in record.Recent)
            _recent.AddChild(new MatchCell(match));
        for (int i = record.Recent.Length; i < 5; i++) // so that one match doesn't stretch over the whole width
            _recent.AddChild(new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill });

        static void Clear(Node box)
        {
            foreach (var child in box.GetChildren())
                child.QueueFree();
        }
    }

    // Why there is no list: the lobby is out of reach, or too old to have one.
    public void ShowTrouble(string text) => Say(text);

    public bool HandleKey(Key key)
    {
        switch (key)
        {
            case Key.F when Me.Length > 0:
                FindMe();
                return true;
            case Key.Up or Key.Down when _rows.Count > 0:
                int at = _rows.FindIndex(r => r.Selected);
                var row = _rows[Mathf.Clamp(at + (key == Key.Down ? 1 : -1), 0, _rows.Count - 1)];
                Pick(row.Pilot.Name);
                _scroll.EnsureControlVisible(row);
                return true;
            default:
                return false;
        }
    }

    public override void _Process(double delta)
    {
        if (_askIn <= 0)
            return;
        _askIn -= delta;
        if (_askIn <= 0)
            Ask();
    }

    private void Ask(int page = 1) => LadderWanted?.Invoke(_find, Columns[_sorted].Sort, page);

    private void Pick(string name)
    {
        _picked = name;
        foreach (var row in _rows)
            row.Selected = Same(row.Pilot.Name, name);
        PilotWanted?.Invoke(name);
    }

    private void FindMe()
    {
        Pick(Me);
        if (_rows.Find(r => r.Selected) is { } row)
            _scroll.EnsureControlVisible(row);
    }

    private void Say(string text)
    {
        _nothing.Text = text;
        _nothing.Visible = text.Length > 0;
    }

    private void MarkSorted()
    {
        for (int i = 0; i < _heads.Length; i++)
            _heads[i].Set(i == _sorted, descending: Columns[i].Sort != LadderSort.Name && i != 0);
    }

    private static bool Same(string a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string Number(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    private static VBoxContainer Column(int gap)
    {
        var column = new VBoxContainer();
        column.AddThemeConstantOverride("separation", gap);
        return column;
    }

    private Control BuildRecord()
    {
        var side = Column(0);
        side.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _record = side;
        side.Visible = false;

        _name = UiKit.MakeLabel("", UiKit.TextStyle.Display);
        _name.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        side.AddChild(_name);
        _rank = UiKit.MakeLabel("", UiKit.TextStyle.Body, DesignTokens.Text2);
        side.AddChild(_rank);
        Space(44);
        _figures = new HBoxContainer();
        side.AddChild(_figures);
        Space(44);
        _recentTitle = UiKit.MakeLabel("", UiKit.TextStyle.Label);
        side.AddChild(_recentTitle);
        Space(8);
        _recent = new HBoxContainer();
        _recent.AddThemeConstantOverride("separation", 14);
        side.AddChild(_recent);
        return side;

        void Space(float height) => side.AddChild(new Control { CustomMinimumSize = new Vector2(0, height) });
    }

    private Control BuildLadder()
    {
        var side = Column(0);
        side.CustomMinimumSize = new Vector2(660, 0);

        var tools = new HBoxContainer();
        tools.AddThemeConstantOverride("separation", 8);
        var title = UiKit.MakeLabel("Ladder", UiKit.TextStyle.Hero);
        title.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        tools.AddChild(title);
        _search = new SearchField { Hint = "Find a pilot", CustomMinimumSize = new Vector2(220, 0) };
        _search.Changed += text =>
        {
            _find = text.Trim();
            _askIn = SearchPause;
        };
        tools.AddChild(_search);
        _findMe = UiKit.MakeButton("Find me", FindMe);
        _findMe.Keys = "F";
        _findMe.FocusMode = FocusModeEnum.None;
        _findMe.Visible = false;
        tools.AddChild(_findMe);
        side.AddChild(tools);

        var heads = new MarginContainer();
        heads.AddThemeConstantOverride("margin_left", ListRow.Side);
        heads.AddThemeConstantOverride("margin_right", ListRow.Side);
        heads.AddThemeConstantOverride("margin_top", 10);
        var headRow = new HBoxContainer();
        headRow.AddThemeConstantOverride("separation", CellGap);
        heads.AddChild(headRow);
        for (int i = 0; i < Columns.Length; i++)
        {
            int column = i;
            _heads[i] = SortHeader.Create(Columns[i].Title, Columns[i].Share, () =>
            {
                _sorted = column;
                MarkSorted();
                Ask();
            });
            headRow.AddChild(_heads[i]);
        }
        side.AddChild(heads);

        _nothing = UiKit.MakeLabel("Asking the lobby…", UiKit.TextStyle.Body, DesignTokens.Text2);
        _nothing.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _nothing.CustomMinimumSize = new Vector2(0, 70);
        _nothing.VerticalAlignment = VerticalAlignment.Center;
        side.AddChild(_nothing);

        _scroll = new ScrollContainer
        {
            SizeFlagsVertical = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        };
        _list = Column(0);
        _list.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _more = UiKit.MakeButton("Show more", () => Ask(_page + 1));
        _more.FocusMode = FocusModeEnum.None;
        _more.Visible = false;
        _list.AddChild(_more);
        _scroll.AddChild(_list);
        side.AddChild(_scroll);
        return side;
    }

    private sealed partial class LadderRow : ListRow
    {
        public LadderEntryDto Pilot { get; } = null!;

        public LadderRow() { }

        public LadderRow(LadderEntryDto pilot)
        {
            Pilot = pilot;
            TakesFocus = false;
            CustomMinimumSize = new Vector2(0, 44);
            var cells = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
            cells.AddThemeConstantOverride("separation", CellGap);
            AddChild(cells);
            string[] texts =
            [
                Number(pilot.Rank),
                pilot.Name,
                Number(pilot.Points),
                Number(pilot.Wins),
                Number(pilot.Losses),
                Number(pilot.Kills),
                Number(pilot.Deaths),
                Number(pilot.Played),
            ];
            for (int i = 0; i < texts.Length; i++)
            {
                var cell = UiKit.MakeLabel(
                    texts[i],
                    i == 1 ? UiKit.TextStyle.Name : UiKit.TextStyle.Data,
                    i == 0 ? DesignTokens.Text2 : null
                );
                cell.SizeFlagsHorizontal = SizeFlags.ExpandFill;
                cell.SizeFlagsStretchRatio = Columns[i].Share;
                cell.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
                cell.MouseFilter = MouseFilterEnum.Ignore;
                cells.AddChild(cell);
            }
        }
    }

    // One of the last matches: how it went, where, and what the pilot did in it.
    private sealed partial class MatchCell : VBoxContainer
    {
        public MatchCell() { }

        public MatchCell(PilotMatchDto match)
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill;
            AddThemeConstantOverride("separation", 2);
            AddChild(new ColorRect { Color = DesignTokens.BorderLo, CustomMinimumSize = new Vector2(0, 1) });
            var (text, color) = match.Won switch
            {
                true => ("Won", DesignTokens.Ok),
                false => ("Lost", DesignTokens.Danger),
                null => ("No result", DesignTokens.Text2),
            };
            Add(text, UiKit.TextStyle.Body, color);
            Add(match.Map, UiKit.TextStyle.Body, DesignTokens.TextHi);
            Add($"{Number(match.Points)} points", UiKit.TextStyle.Label, DesignTokens.Text2);
            Add($"{Count(match.Kills, "kill")}, {Count(match.Deaths, "death")}", UiKit.TextStyle.Label, DesignTokens.Text2);
            Add(
                match.StartedAt.LocalDateTime.ToString("d MMM", CultureInfo.InvariantCulture),
                UiKit.TextStyle.Label,
                DesignTokens.Text2
            );
        }

        private static string Count(int n, string what) => n == 1 ? $"1 {what}" : $"{n} {what}s";

        private void Add(string text, UiKit.TextStyle style, Color color)
        {
            var label = UiKit.MakeLabel(text, style, color);
            label.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            AddChild(label);
        }
    }
}
