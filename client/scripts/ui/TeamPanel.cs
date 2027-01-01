using System.Collections.Generic;
using System.Linq;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;

namespace StellarAllegiance.Ui;

// Everybody in the match, side by side: what each has done, and what they fly and where, as far as we can see it. The wide
// view has all of it, the small one leaves room to fly. Under it is what we can do about our side (TeamTools).
public sealed partial class TeamPanel : SidePanel, ITeamToolActions
{
    private const float RowHeight = 28f;
    private const float RefreshEvery = 0.25f;

    private readonly record struct Column(string Title, float Width, bool AtLeft = false);

    private readonly record struct Pilot(
        int Id,
        string Name,
        bool Here,
        int Points,
        int Kills,
        int Lost,
        int Deaths,
        string Ship,
        string Sector,
        string Wing,
        string Ping
    );

    private static readonly Column[] WideColumns =
    [
        new("Pilot", 0f, true),
        new("Points", 74f),
        new("Kills", 64f),
        new("Ships lost", 92f),
        new("Deaths", 74f),
        new("Ship", 160f, true),
        new("Sector", 160f, true),
        new("Wing", 92f, true),
        new("Ping", 60f),
    ];
    private static readonly Column[] SmallColumns =
    [
        new("Pilot", 0f, true),
        new("Points", 60f),
        new("Kills", 50f),
        new("Ship", 130f, true),
    ];

    private static bool _small;

    private readonly WorldRenderer _world;
    private readonly GameNetClient _net;
    private readonly DefRegistry _defs;
    private readonly Control _table = new() { MouseFilter = MouseFilterEnum.Pass };
    private readonly List<List<Pilot>> _sides = [];
    private readonly List<(float Top, int Id)> _rows = []; // where a pilot who is here was drawn
    private readonly TeamTools _tools;
    private readonly System.Action<int, string> _whisper;
    private int? _picked;
    private readonly Label _time = UiKit.MakeLabel("", UiKit.TextStyle.Title);
    private FlatButton _size = null!;
    private float _wait;

    public TeamPanel(WorldRenderer world, GameNetClient net, DefRegistry defs, System.Action<int, string> whisper)
    {
        (_world, _net, _defs, _whisper) = (world, net, defs, whisper);
        _tools = new TeamTools(this);
    }

    protected override bool AtLeft => false;
    protected override float Wide => _small ? 440f : 1000f;
    protected override float Darkness => _small ? 0.9f : 0.96f;
    protected override string OwnKey => InputNames.ScreenTeam;

    protected override void Build()
    {
        var head = AddHead("Pilots");
        head.AddChild(_time);
        _size = UiKit.MakeButton("", Resize);
        _size.FocusMode = FocusModeEnum.None;
        head.AddChild(_size);
        var scroll = new ScrollContainer
        {
            SizeFlagsVertical = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        };
        _table.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _table.Draw += DrawTable;
        _table.Resized += _table.QueueRedraw;
        _table.GuiInput += OnTableInput;
        scroll.AddChild(_table);
        Body.AddChild(scroll);
        Body.AddChild(_tools);
        ShowSize();
        Refresh();
    }

    private void Resize()
    {
        _small = !_small;
        ShowSize();
        Place();
        _table.QueueRedraw();
    }

    private void ShowSize()
    {
        _size.Text = _small ? "All figures" : "Fewer figures";
        _tools.Visible = !_small;
    }

    private void OnTableInput(InputEvent @event)
    {
        if (@event is not InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true } click)
            return;
        foreach (var (top, id) in _rows)
            if (click.Position.Y >= top && click.Position.Y < top + RowHeight && id != _net.LocalClientId)
            {
                _picked = _picked == id ? null : id;
                _table.AcceptEvent();
                Refresh();
            }
    }

    private void ShowTools()
    {
        var purse = _world.TeamState.Purse;
        byte team = _net.MyTeam,
            wing = Wings.None;
        PickedPilot? picked = null;
        foreach (var p in _net.LobbyPlayers)
            if (p.Id == _net.LocalClientId)
                wing = p.Wing;
            else if (p.Id == _picked)
                picked = new PickedPilot(p.Id, p.Name, ChatMutes.Has(p.Name), p.Team == team, p.Wing);
        if (picked is null)
            _picked = null;
        bool playing = _world.Phase == MatchPhase.Active && !_world.IsSideOut(team);
        _tools.Show(
            new TeamToolsInfo(
                picked,
                _net.IsCommander,
                wing,
                purse.Balance,
                purse.Donates,
                purse.MayKeep,
                MayMutiny: playing && _net.CommanderIdOf(team) is var boss && boss >= 0 && boss != _net.LocalClientId,
                MayResign: playing
            )
        );
    }

    void ITeamToolActions.Whisper(PickedPilot pilot) => _whisper(pilot.Id, pilot.Name);

    void ITeamToolActions.SetMuted(string name, bool muted) => ChatMutes.Set(name, muted);

    void ITeamToolActions.SetWing(int? pilot, byte wing) => _net.SetWing(pilot ?? _net.LocalClientId, wing);

    void ITeamToolActions.Give(int? pilot, int amount) => _net.Give(pilot ?? PayMessage.Team, amount);

    void ITeamToolActions.AskForMoney(int amount) => _net.AskForMoney(amount);

    void ITeamToolActions.SetDonates(bool on) => _net.SetDonates(on);

    void ITeamToolActions.Propose(bool resign) => _net.Propose(resign);

    public override void _Process(double delta)
    {
        base._Process(delta);
        if ((_wait -= (float)delta) > 0f)
            return;
        Refresh();
    }

    private void Refresh()
    {
        _wait = RefreshEvery;
        _time.Text = GameStatePanel.MatchTime(_net.MatchSeconds);
        while (_sides.Count < _net.TeamCount)
            _sides.Add([]);
        _sides.RemoveRange(_net.TeamCount, _sides.Count - _net.TeamCount);
        for (byte team = 0; team < _sides.Count; team++)
        {
            var stats = _world.MatchStats.Pilots.Where(p => p.Team == team).ToDictionary(p => p.ClientId);
            var side = _sides[team];
            side.Clear();
            foreach (var p in _net.LobbyPlayers.Where(p => p.Team == team))
            {
                stats.Remove(p.Id, out var s);
                var (ship, sector) = Whereabouts(p);
                side.Add(
                    new(
                        p.Id,
                        p.Name,
                        true,
                        s.Points,
                        s.Kills,
                        s.Ejects,
                        s.Deaths,
                        ship,
                        sector,
                        team == _net.MyTeam && p.Wing != Wings.None ? Wings.NameOf(p.Wing) : "",
                        p.PingMs > 0 ? $"{p.PingMs}" : "–"
                    )
                );
            }
            // Who left keeps what they did.
            foreach (var s in stats.Values)
                side.Add(new(s.ClientId, s.Name, false, s.Points, s.Kills, s.Ejects, s.Deaths, "Left", "", "", ""));
            side.Sort((a, b) => a.Points != b.Points ? b.Points.CompareTo(a.Points) : string.CompareOrdinal(a.Name, b.Name));
        }
        ShowTools();
        _table.CustomMinimumSize = new Vector2(0, _sides.Sum(s => 2 + Mathf.Max(1, s.Count)) * RowHeight + 20f);
        _table.QueueRedraw();
    }

    // The ship and sector of a pilot. Those of the other side only while we see them, like on the map.
    private (string Ship, string Sector) Whereabouts(LobbyPlayer p)
    {
        if (p.ShipId == 0)
            return _world.Crew.SeatOf(p.Id) is { } seat ? ($"Gunner, {HullName(seat.ClassId)}", "") : ("In base", "");
        if (_world.Ships.LocalShip is { } own && own.ShipId == p.ShipId)
            return (HullName((byte)own.Class, own.IsPod), _world.SectorName(_world.LocalSector));
        bool hidden = p.Team != (_world.LocalTeam ?? _net.MyTeam) && _defs.FogOfWar && !_world.IsRadarVisible(p.ShipId);
        if (hidden || !_world.Ships.Nodes.TryGetValue(p.ShipId, out var node) || node is not RemoteShip ship)
            return ("Not in sight", "");
        return (HullName((byte)ship.Class, ship.IsPod), _world.SectorName(SectorView.SectorOf(ship)));
    }

    private string HullName(byte type, bool pod = false) =>
        _defs.TryGetShipDef(pod ? DefRegistry.PodClassId : type, out var d) && d.Name.Length > 0 ? d.Name : "Unknown";

    private void DrawTable()
    {
        var columns = _small ? SmallColumns : WideColumns;
        float free = _table.Size.X - columns.Sum(c => c.Width) - 24f;
        float y = 0f;
        _rows.Clear();
        for (byte team = 0; team < _sides.Count; team++)
        {
            float middle = y + RowHeight * 0.5f;
            var side = _sides[team];
            UiDraw.TextMiddle(
                _table,
                new Vector2(12f, middle),
                _net.TeamNameOf(team),
                DesignTokens.FactionText(team),
                DesignTokens.NameSize
            );
            float right = _table.Size.X - 12f;
            HudDraw.Text(
                _table,
                new Vector2(right, middle + 6f),
                $"{(_world.IsSideOut(team) ? "Out,  " : "")}{_world.TeamState.Score(team)} points",
                DesignTokens.TextHi,
                DesignTokens.NameSize,
                HorizontalAlignment.Right
            );
            y += RowHeight;
            Cells(y, i => columns[i].Title, _ => DesignTokens.Text2, DesignTokens.CaptionSize);
            y += RowHeight;
            _table.DrawRect(new Rect2(0f, y - 1f, _table.Size.X, 1f), DesignTokens.BorderHi);
            if (side.Count == 0)
            {
                UiDraw.TextMiddle(
                    _table,
                    new Vector2(12f, y + RowHeight * 0.5f),
                    "Nobody",
                    DesignTokens.TextDim,
                    DesignTokens.DataSize
                );
                y += RowHeight;
            }
            foreach (var p in side)
            {
                bool me = p.Id == _net.LocalClientId;
                if (p.Here)
                    _rows.Add((y, p.Id));
                if (me || p.Id == _picked)
                    _table.DrawRect(
                        new Rect2(0f, y, _table.Size.X, RowHeight),
                        me ? DesignTokens.Hover : DesignTokens.Selected
                    );
                if (p.Id == _net.CommanderIdOf(team))
                    UiDraw.Diamond(_table, new Vector2(4f, y + RowHeight * 0.5f), 4f, DesignTokens.Warn);
                Cells(
                    y,
                    i => Cell(p, columns[i].Title),
                    i =>
                        !p.Here || (i > 0 && Cell(p, columns[i].Title) is "Not in sight" or "In base")
                            ? DesignTokens.TextDim
                            : DesignTokens.TextHi,
                    DesignTokens.DataSize
                );
                y += RowHeight;
            }
            y += 20f;
        }

        void Cells(float top, System.Func<int, string> text, System.Func<int, Color> color, int size)
        {
            float x = 12f;
            for (int i = 0; i < columns.Length; i++)
            {
                float width = columns[i].Width > 0f ? columns[i].Width : free;
                string shown = Fit(text(i), width - 10f, size);
                var at = new Vector2(
                    columns[i].AtLeft ? x + (i > 0 ? 18f : 0f) : x + width,
                    top + RowHeight * 0.5f + size * 0.35f
                );
                HudDraw.Text(
                    _table,
                    at,
                    shown,
                    color(i),
                    size,
                    columns[i].AtLeft ? HorizontalAlignment.Left : HorizontalAlignment.Right
                );
                x += width;
            }
        }

        static string Fit(string text, float width, int size)
        {
            if (HudDraw.Width(text, size) <= width)
                return text;
            while (text.Length > 1 && HudDraw.Width(text + "…", size) > width)
                text = text[..^1];
            return text.TrimEnd() + "…";
        }

        static string Cell(in Pilot p, string column) =>
            column switch
            {
                "Pilot" => p.Name,
                "Points" => p.Points.ToString(),
                "Kills" => p.Kills.ToString(),
                "Ships lost" => p.Lost.ToString(),
                "Deaths" => p.Deaths.ToString(),
                "Ship" => p.Ship,
                "Sector" => p.Sector,
                "Wing" => p.Wing,
                _ => p.Ping,
            };
    }
}
