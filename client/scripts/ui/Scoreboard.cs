using System.Linq;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;

namespace StellarAllegiance.Ui;

// ── THE RESULT OF A MATCH ────────────────────────────────────────────────────
// Who won, how, and what every pilot did, over the whole screen. The Hud opens it when a match ends, and the lobby opens it
// again as long as there is a result. During the match the pilots are in the TeamPanel.
//
// It keeps its own copy of the finished match: a server that plays on starts the next one seconds after the win, which
// wipes the live figures while they are still being read.
public sealed partial class Scoreboard : Control
{
    private const float Left = 50f;
    private const float Top = 160f;
    private const float FootHeight = 96f;
    private const float FiguresWidth = 380f;

    private static readonly (string Title, MatchStatsStore.SortKey Key, float Ratio)[] Columns =
    [
        ("Pilot", MatchStatsStore.SortKey.Name, 3.4f),
        ("Points", MatchStatsStore.SortKey.Points, 1f),
        ("Kills", MatchStatsStore.SortKey.Kills, 1f),
        ("Ships lost", MatchStatsStore.SortKey.Ejects, 1f),
        ("Deaths", MatchStatsStore.SortKey.Deaths, 1f),
    ];

    private WorldRenderer _world = null!;
    private GameNetClient _net = null!;
    private ConnectionManager _connection = null!;

    private readonly MatchStatsStore _result = new();
    private int _resultVersion = -1; // of the live figures it was copied from
    private byte? _winner;
    private bool _conquest;
    private bool _resigned;
    private double? _seconds; // how long the match has been on
    private double? _length; // how long the finished one was

    private MatchStatsStore.SortKey _sort = MatchStatsStore.SortKey.Points;
    private bool _descending = true;
    private byte _side = MatchStatsStore.AllTeams;
    private bool _dirty = true;

    private readonly HBoxContainer _title = new();
    private readonly Label _how = UiKit.MakeLabel("", UiKit.TextStyle.Label);
    private readonly HFlowContainer _filters = new(); // all pilots, or those of one side
    private string[] _teams = []; // of the result: the next map may have others
    private readonly SortHeader[] _heads = new SortHeader[Columns.Length];
    private readonly VBoxContainer _rows = new();
    private readonly Label _names = UiKit.MakeLabel("");
    private readonly Label _namesRight = UiKit.MakeLabel("");
    private readonly TeamBar _score = new("Score", large: true);
    private readonly TeamBar _kills = new("Kills");
    private readonly TeamBar _lost = new("Ships lost");
    private readonly TeamBar _garrisons = new("Garrisons destroyed");
    private readonly TeamBar _outposts = new("Other bases destroyed");
    private readonly TeamBar _captures = new("Bases taken");
    private readonly VBoxContainer _two = new(); // two sides against each other
    private readonly SidesTable _more = new("Score", "Kills", "Lost", "Razed", "Taken"); // or a line for each of more
    private readonly Label _best = UiKit.MakeLabel("", UiKit.TextStyle.Label);

    // While it is up it has the mouse and Esc.
    public static bool Active { get; private set; }

    // Whether there is a finished match to show.
    public bool HasResult => _world.Winner is not null || _winner is not null;

    public void Init(WorldRenderer world, GameNetClient net, ConnectionManager connection)
    {
        (_world, _net, _connection) = (world, net, connection);
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Stop;
        UiTheme.Apply(this);
        UiFonts.EnsureLoaded();
        Visible = false;
        BuildScreen();
        _net.MatchStatsChanged += MarkDirty;
        _net.LobbyChanged += MarkDirty;
        UserPrefs.Changed += MarkDirty; // the team colors
    }

    public override void _ExitTree()
    {
        Active = false;
        UserPrefs.Changed -= MarkDirty;
        if (_net == null)
            return;
        _net.MatchStatsChanged -= MarkDirty;
        _net.LobbyChanged -= MarkDirty;
    }

    private void MarkDirty() => _dirty = true;

    public void Open()
    {
        if (_result.Pilots.Count == 0)
            KeepResult(); // no finished match (--ui-open)
        Active = Visible = true;
        _dirty = true;
        // It comes up while the mouse still flies the ship, or while a field of the lobby has the keyboard.
        SidePanel.Dismiss();
        Input.MouseMode = Input.MouseModeEnum.Visible;
        GetViewport()?.GuiReleaseFocus();
        SfxManager.Instance?.PlayUi(SfxManager.SfxId.UiClick);
    }

    public void Close()
    {
        if (!Active)
            return;
        Active = Visible = false;
        SfxManager.Instance?.PlayUi(SfxManager.SfxId.UiClick);
    }

    public void Toggle()
    {
        if (Active)
            Close();
        else
            Open();
    }

    public override void _Process(double delta)
    {
        // Hidden too: it wants the length of a match that nobody opened this during.
        if (_world.Phase == MatchPhase.Active)
            _seconds = _net.MatchSeconds ?? _seconds;
        // The tick is 0 while the world is being rebuilt, and the phase only a placeholder then.
        else if (_world.ServerTick > 0 && _world.MatchStats.Pilots.Count > 0)
            if (_resultVersion != _world.MatchStats.Version || _winner != _world.Winner)
                KeepResult();

        if (!Visible || !_dirty)
            return;
        _dirty = false;
        Refresh();
    }

    public override void _UnhandledKeyInput(InputEvent @event)
    {
        if (!Active || EscapeMenu.Active || SettingsDialog.Active)
            return;
        if (@event is InputEventKey { Keycode: Key.Escape or Key.Enter or Key.KpEnter, Pressed: true, Echo: false })
        {
            Close();
            GetViewport().SetInputAsHandled();
        }
    }

    private void KeepResult()
    {
        _resultVersion = _world.MatchStats.Version;
        _result.CopyFrom(_world.MatchStats);
        _winner = _world.Winner;
        _teams = [.. Enumerable.Range(0, _net.TeamCount).Select(t => _net.TeamNameOf((byte)t))];
        _side = MatchStatsStore.AllTeams;
        _conquest = _world.WonByConquest;
        _resigned = _world.WonByResigning;
        _length = _seconds; // a server that plays on counts the next match's time soon
        _dirty = true;
    }

    // ---- Layout ------------------------------------------------------------------------------------------------------

    private void BuildScreen()
    {
        AddChild(new MenuBackdrop());

        _title.AddThemeConstantOverride("separation", 12);
        _title.Position = new Vector2(Left + ListRow.Side, 40f);
        AddChild(_title);
        _how.Position = new Vector2(Left + ListRow.Side, 98f);
        AddChild(_how);

        var body = new HBoxContainer();
        body.AddThemeConstantOverride("separation", 60);
        body.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        (body.OffsetLeft, body.OffsetTop, body.OffsetRight, body.OffsetBottom) = (Left, Top, -Left, -FootHeight);
        AddChild(body);
        body.AddChild(BuildTable());
        body.AddChild(BuildFigures());

        var foot = new HBoxContainer();
        foot.AddThemeConstantOverride("separation", 6);
        foot.SetAnchorsAndOffsetsPreset(LayoutPreset.BottomLeft);
        foot.GrowVertical = GrowDirection.Begin;
        foot.OffsetLeft = Left + ListRow.Side;
        foot.OffsetTop = foot.OffsetBottom = -28f;
        AddChild(foot);
        foot.AddChild(Button("To the lobby", "Enter", Close, ButtonVariant.Primary));
        foot.AddChild(Button("Settings", "", () => SettingsDialog.Open(this), ButtonVariant.Secondary));
        foot.AddChild(Button("Leave this server", "", () => _connection.Leave(), ButtonVariant.Danger));

        static FlatButton Button(string text, string key, System.Action onPressed, ButtonVariant variant)
        {
            var b = UiKit.MakeButton(text, onPressed, variant);
            b.Keys = key;
            b.FocusMode = FocusModeEnum.None;
            b.CustomMinimumSize = new Vector2(b.CustomMinimumSize.X, 46);
            return b;
        }
    }

    private VBoxContainer BuildTable()
    {
        var table = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        table.AddThemeConstantOverride("separation", 0);
        table.AddChild(_filters);

        var heads = new HBoxContainer();
        var pad = new MarginContainer();
        pad.AddThemeConstantOverride("margin_left", ListRow.Side);
        pad.AddThemeConstantOverride("margin_right", ListRow.Side);
        pad.AddChild(heads);
        table.AddChild(pad);
        for (int i = 0; i < Columns.Length; i++)
        {
            var key = Columns[i].Key;
            _heads[i] = SortHeader.Create(Columns[i].Title, Columns[i].Ratio, () => SortBy(key));
            heads.AddChild(_heads[i]);
        }

        var scroll = new ScrollContainer
        {
            SizeFlagsVertical = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        };
        _rows.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _rows.AddThemeConstantOverride("separation", 0);
        scroll.AddChild(_rows);
        table.AddChild(scroll);
        return table;
    }

    private VBoxContainer BuildFigures()
    {
        var figures = new VBoxContainer { CustomMinimumSize = new Vector2(FiguresWidth, 0) };
        figures.AddThemeConstantOverride("separation", 10);
        var names = new HBoxContainer();
        _names.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        names.AddChild(_names);
        names.AddChild(_namesRight);
        _two.AddThemeConstantOverride("separation", 10);
        _two.AddChild(names);
        foreach (var bar in new[] { _score, _kills, _lost, _garrisons, _outposts, _captures })
            _two.AddChild(bar);
        figures.AddChild(_two);
        figures.AddChild(_more);
        _best.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        figures.AddChild(new Control { CustomMinimumSize = new Vector2(0, 8) });
        figures.AddChild(_best);
        return figures;
    }

    private void SortBy(MatchStatsStore.SortKey key)
    {
        // Figures start with the largest, names with the letter A.
        _descending = _sort == key ? !_descending : key != MatchStatsStore.SortKey.Name;
        _sort = key;
        _dirty = true;
    }

    // ---- Content -----------------------------------------------------------------------------------------------------

    private void Refresh()
    {
        foreach (Node child in _title.GetChildren())
            child.QueueFree();
        bool won = _winner < _teams.Length;
        if (won)
            _title.AddChild(
                UiKit.MakeLabel(_teams[_winner!.Value], UiKit.TextStyle.Display, DesignTokens.FactionText(_winner.Value))
            );
        _title.AddChild(UiKit.MakeLabel(won ? "wins" : "No winner", UiKit.TextStyle.Display));

        string map = _net.PlayedMap.Length > 0 ? _net.PlayedMap : _net.CurrentMap?.Name ?? "";
        string how =
            !won ? ""
            : _resigned && _teams.Length == 2 ? $"{_teams[1 - _winner!.Value]} gave up. "
            : _resigned ? "The last other side gave up. "
            : _conquest ? "It holds enough of the main bases. "
            : _teams.Length == 2 ? $"{_teams[1 - _winner!.Value]} has no main base left. "
            : "No other side has a main base left. ";
        _how.Text = $"{how}{map}, {GameStatePanel.MatchTime(_length)}";

        foreach (Node child in _filters.GetChildren())
            child.QueueFree();
        Filter(MatchStatsStore.AllTeams, "All pilots");
        for (byte team = 0; team < _teams.Length; team++)
            Filter(team, _teams[team]);
        for (int i = 0; i < Columns.Length; i++)
            _heads[i].Set(Columns[i].Key == _sort, _descending);

        foreach (Node child in _rows.GetChildren())
            child.QueueFree();
        var pilots = _result.Sorted(_side, _sort, _descending);
        if (pilots.Count == 0)
            _rows.AddChild(UiKit.MakeLabel("Nobody flew for this side.", UiKit.TextStyle.Label));
        foreach (var p in pilots)
            _rows.AddChild(Row(p));

        _best.Text =
            _result.TopGun() is { } best && best.Kills > 0 && best.Team < _teams.Length
                ? $"Most kills: {best.Name} of {_teams[best.Team]}, with {best.Kills}"
                : "";
        _two.Visible = _teams.Length == 2;
        _more.Visible = _teams.Length > 2;
        _more.Set([
            .. _teams.Select(
                (name, i) =>
                {
                    byte t = (byte)i;
                    return new SidesTable.Side(
                        t,
                        name,
                        false,
                        [
                            _result.TeamPoints(t),
                            _result.TeamKills(t),
                            _result.TeamEjects(t),
                            _result.Garrisons(t) + _result.Outposts(t),
                            _result.Captures(t),
                        ]
                    );
                }
            ),
        ]);
        if (!_two.Visible)
            return;
        _names.Text = _teams[0];
        _names.AddThemeColorOverride("font_color", DesignTokens.FactionText0);
        _namesRight.Text = _teams[1];
        _namesRight.AddThemeColorOverride("font_color", DesignTokens.FactionText1);
        _score.Set(_result.TeamPoints(0), _result.TeamPoints(1));
        _kills.Set(_result.TeamKills(0), _result.TeamKills(1));
        _lost.Set(_result.TeamEjects(0), _result.TeamEjects(1));
        _garrisons.Set(_result.Garrisons(0), _result.Garrisons(1));
        _outposts.Set(_result.Outposts(0), _result.Outposts(1));
        _captures.Set(_result.Captures(0), _result.Captures(1));
        foreach (var bar in new[] { _score, _kills, _lost, _garrisons, _outposts, _captures })
            bar.QueueRedraw(); // the colors may have changed

        void Filter(byte side, string name)
        {
            var b = UiKit.MakeButton($"{name}  {_result.PilotCount(side)}", () =>
            {
                _side = side;
                _dirty = true;
            });
            b.FocusMode = FocusModeEnum.None;
            b.Selected = side == _side;
            _filters.AddChild(b);
        }
    }

    private ListRow Row(MatchStatsStore.PilotStat p)
    {
        var row = new ListRow
        {
            Pickable = false,
            Selected = p.ClientId == _net.LocalClientId,
            CustomMinimumSize = new Vector2(0, 38),
        };
        var cells = new HBoxContainer();
        row.AddChild(cells);

        var name = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsStretchRatio = Columns[0].Ratio,
        };
        name.AddThemeConstantOverride("separation", 10);
        name.AddChild(new Dot(DesignTokens.Faction(p.Team)));
        name.AddChild(UiKit.MakeLabel(p.Name, UiKit.TextStyle.Name, p.Connected ? null : DesignTokens.Text2));
        if (!p.Connected)
            name.AddChild(UiKit.MakeLabel("Left", UiKit.TextStyle.Label));
        else if (p.ClientId == _net.CommanderIdOf(p.Team))
            name.AddChild(UiKit.MakeLabel("Commander", UiKit.TextStyle.Label, DesignTokens.Warn));
        cells.AddChild(name);

        foreach (var (value, column) in new[] { p.Points, p.Kills, p.Ejects, p.Deaths }.Zip(Columns.Skip(1)))
        {
            var cell = UiKit.MakeLabel(value.ToString());
            cell.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            cell.SizeFlagsStretchRatio = column.Ratio;
            cells.AddChild(cell);
        }
        return row;
    }
}
