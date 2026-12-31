using System.Linq;
using Godot;
using StellarAllegiance.Net;

namespace StellarAllegiance.Ui;

// How far each side is from winning, and how long the match has been on.
public sealed partial class GameStatePanel : SidePanel
{
    private readonly WorldRenderer _world;
    private readonly GameNetClient _net;
    private readonly Label _names = UiKit.MakeLabel("");
    private readonly Label _namesRight = UiKit.MakeLabel("");
    private readonly Label _goal = UiKit.MakeLabel("", UiKit.TextStyle.Label);
    private readonly TeamBar _bases = new("Main bases", large: true);
    private readonly TeamBar _score = new("Score");
    private readonly TeamBar _kills = new("Kills");
    private readonly TeamBar _lost = new("Ships lost");
    private readonly TeamBar _taken = new("Bases destroyed or taken");
    private readonly VBoxContainer _two = new(); // two sides against each other
    private readonly SidesTable _more = new("Bases", "Score", "Kills", "Lost", "Taken"); // or a line for each of more
    private readonly Label _time = UiKit.MakeLabel("", UiKit.TextStyle.Title);

    public GameStatePanel(WorldRenderer world, GameNetClient net) => (_world, _net) = (world, net);

    protected override bool AtLeft => true;
    protected override float Wide => 380f;
    protected override float Bottom => 260f;
    protected override string OwnKey => InputNames.ScreenGame;

    protected override void Build()
    {
        AddHead("State of the game");
        var sides = new HBoxContainer();
        _names.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _names.AddThemeColorOverride("font_color", DesignTokens.FactionText0);
        _namesRight.AddThemeColorOverride("font_color", DesignTokens.FactionText1);
        sides.AddChild(_names);
        sides.AddChild(_namesRight);
        _two.AddThemeConstantOverride("separation", Body.GetThemeConstant("separation"));
        _two.AddChild(sides);
        _two.AddChild(_bases);
        foreach (var bar in new[] { _score, _kills, _lost, _taken })
            _two.AddChild(bar);
        Body.AddChild(_two);
        Body.AddChild(_more);
        _goal.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        Body.AddChild(_goal);
        Body.AddChild(new LineDivider());
        var time = new HBoxContainer();
        var caption = UiKit.MakeLabel(
            _net.PlayedMap.Length > 0 ? $"Time played on {_net.PlayedMap}" : "Time played",
            UiKit.TextStyle.Label
        );
        caption.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        time.AddChild(caption);
        time.AddChild(_time);
        Body.AddChild(time);
        Refresh();
    }

    public override void _Process(double delta)
    {
        base._Process(delta);
        Refresh();
    }

    private void Refresh()
    {
        var state = _world.TeamState;
        var stats = _world.MatchStats;
        _time.Text = MatchTime(_net.MatchSeconds);
        _two.Visible = _net.TeamCount <= 2;
        _more.Visible = !_two.Visible;
        if (_more.Visible)
        {
            _goal.Text =
                (_net.Rules.ConquestPercent is > 0 and var share ? $"A side wins with {share}% of the main bases. " : "")
                + "A side without a main base is out, and the last one left wins.";
            _more.Set([
                .. Enumerable
                    .Range(0, _net.TeamCount)
                    .Select(t => (byte)t)
                    .Select(t => new SidesTable.Side(
                        t,
                        _net.TeamNameOf(t),
                        _world.IsSideOut(t),
                        [state.MajorStations(t), state.Score(t), stats.TeamKills(t), stats.TeamEjects(t), Taken(t)]
                    )),
            ]);
            return;
        }
        _names.Text = _net.TeamNameOf(0);
        _namesRight.Text = _net.TeamNameOf(1);
        var (a, b) = (state.MajorStations(0), state.MajorStations(1));
        int percent = _net.Rules.ConquestPercent;
        _bases.Set((Held(a, a + b, percent), a), (Held(b, a + b, percent), b), percent / 100f);
        _goal.Text =
            percent > 0
                ? $"A side wins with {percent}% of the main bases, or when the other has none left."
                : "A side wins when the other has no main base left.";
        _score.Set(state.Score(0), state.Score(1));
        _kills.Set(stats.TeamKills(0), stats.TeamKills(1));
        _lost.Set(stats.TeamEjects(0), stats.TeamEjects(1));
        _taken.Set(Taken(0), Taken(1));

        int Taken(byte team) => stats.Garrisons(team) + stats.Outposts(team) + stats.Captures(team);

        static string Held(int bases, int all, int goal) =>
            goal > 0 && all > 0 ? $"{bases}  ({bases * 100 / all}%)" : bases.ToString();
    }

    public static string MatchTime(double? seconds) => seconds is { } s ? $"{(int)s / 60}:{(int)s % 60:00}" : "--:--";
}
