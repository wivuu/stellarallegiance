using System.Collections.Generic;
using System.Linq;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;

namespace StellarAllegiance.Ui;

// What happens in the match, top right in flight: a line for every pilot shot down, and the score and the clock for a few
// seconds whenever the score changes. Each goes again by itself.
public sealed partial class MatchFeed : Control
{
    private const double ScoreSec = 6.0;
    private const double KillSec = 8.0;
    private const double FadeSec = 0.6;
    private const int MaxKills = 3;
    private const float LineStep = 20f;

    private readonly record struct Part(string Text, Color Color);

    private WorldRenderer _world = null!;
    private GameNetClient _net = null!;
    private DefRegistry _defs = null!;
    private readonly List<(Part[] Parts, double Until)> _kills = [];
    private double _fellAt;
    private int[]? _score;
    private double _scoreUntil;

    // How our last flight ended, for the lobby we land in; "" once we fly again.
    public static string Fell { get; private set; } = "";

    private static double Now => Time.GetTicksMsec() / 1000.0;

    public void Init(WorldRenderer world, GameNetClient net, DefRegistry defs)
    {
        (_world, _net, _defs) = (world, net, defs);
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;
        _net.Killed += OnKill;
    }

    public override void _ExitTree()
    {
        if (_net != null)
            _net.Killed -= OnKill;
    }

    private void OnKill(KillMessage kill)
    {
        bool pod = kill.VictimClass == DefRegistry.PodClassId;
        var victim = Who(kill.Victim, kill.VictimTeam, kill.VictimClass);
        var plain = new Part(kill.KillerTeam == Wire.NoTeam ? " crashed" : " shot down ", DesignTokens.Text2);
        Part[] line = kill.KillerTeam == Wire.NoTeam ? [victim, plain] : [Killer(), plain, victim];
        if (pod)
            line = [.. line, new Part(kill.KillerTeam == Wire.NoTeam ? " in a pod" : " in their pod", DesignTokens.Text2)];
        _kills.Add((line, Now + KillSec));
        if (_kills.Count > MaxKills)
            _kills.RemoveAt(0);

        if (kill.Victim == _net.LocalClientId)
        {
            string fate =
                kill.KillerTeam == Wire.NoTeam
                    ? "You crashed"
                    : $"You were killed by {(kill.Killer >= 0 ? "" : "an ")}{Killer().Text}";
            HudAlerts.Say(fate, DesignTokens.Danger, 5.0);
            if (!pod || Fell.Length == 0) // what became of the pod matters less than who shot the ship down
                (Fell, _fellAt) = (fate, Now);
        }

        Part Killer() => Who(kill.Killer, kill.KillerTeam, kill.KillerClass);
    }

    // A pilot by name, a ship without one by its hull.
    private Part Who(int client, byte team, byte type)
    {
        string name = client >= 0 ? NameOf(client) : HullName(type);
        return new Part(name, team < Wire.MaxTeams ? DesignTokens.FactionText(team) : DesignTokens.TextHi);
    }

    // Somebody who left since is still in the scores.
    private string NameOf(int client) =>
        _net.LobbyPlayers.Where(p => p.Id == client).Select(p => p.Name).FirstOrDefault()
        ?? _world.MatchStats.Pilots.Where(p => p.ClientId == client).Select(p => p.Name).FirstOrDefault()
        ?? $"#{client}";

    private string HullName(byte type)
    {
        string hull = _defs.TryGetShipDef(type, out var d) ? d.Name : "ship";
        return _defs.BuildableShips().Any(s => s.ClassId == type) ? $"AI {hull}" : hull;
    }

    public override void _Process(double delta)
    {
        byte[] teams = [.. Enumerable.Range(0, _net.TeamCount).Select(t => (byte)t)];
        if (_world.Phase == MatchPhase.Active && teams.All(_world.TeamState.HasState))
        {
            int[] score = [.. teams.Select(_world.TeamState.Score)];
            if (_score is { } before && !before.SequenceEqual(score))
                _scoreUntil = Now + ScoreSec;
            _score = score;
        }
        else
        {
            _score = null;
            _scoreUntil = 0;
        }
        // The ship is still there for a moment after the news.
        if (_world.Phase != MatchPhase.Active || (_world.Ships.LocalShip is { IsPod: false } && Now > _fellAt + 3))
            Fell = "";
        _kills.RemoveAll(k => k.Until <= Now);
        QueueRedraw();
    }

    public override void _Draw()
    {
        var end = new Vector2(
            Size.X - HudLayout.Side,
            // Under the gunner's lines or the map's name.
            HudLayout.Top
                + 12f
                + (_world.Ships.Riding || SectorOverview.Active ? HudLayout.TopTextHeight : 0f)
        );
        if (_score is { } score && _scoreUntil > Now)
        {
            // Two sides fit: with more it is ours and the best of the others.
            int[] shown = [.. Enumerable.Range(0, score.Length)];
            if (shown.Length > 2)
                shown = [.. shown.OrderByDescending(t => t == _net.MyTeam).ThenByDescending(t => score[t]).Take(2)];
            Line(
                [
                    .. shown.SelectMany(t =>
                        new Part[]
                        {
                            new(_net.TeamNameOf((byte)t), DesignTokens.FactionText(t)),
                            new($"  {score[t]}      ", DesignTokens.TextHi),
                        }
                    ),
                    new(GameStatePanel.MatchTime(_net.MatchSeconds), DesignTokens.Text2),
                ],
                _scoreUntil,
                HudDraw.NameSize
            );
            end.Y += 3f;
        }
        foreach (var (parts, until) in _kills)
            Line(parts, until, HudDraw.TextSize);

        // From the right edge, so the parts go down back to front.
        void Line(Part[] parts, double until, int size)
        {
            float alpha = Mathf.Min(1f, (float)((until - Now) / FadeSec));
            float x = end.X;
            foreach (var part in parts.Reverse())
            {
                HudDraw.Text(
                    this,
                    new Vector2(x, end.Y),
                    part.Text,
                    new Color(part.Color, alpha),
                    size,
                    HorizontalAlignment.Right
                );
                x -= HudDraw.Width(part.Text, size);
            }
            end.Y += LineStep;
        }
    }
}
