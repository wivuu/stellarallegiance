using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;
using StellarAllegiance.Ui;

// The match lobby: the screen a pilot sees after joining a server and whenever they aren't flying (before a match,
// after it, or when they joined one and haven't launched yet). They pick a side, talk, and say they are ready.
//
// It feeds MatchLobby, which draws the screen, from the server's roster (GameNetClient), the match phase, score and
// board (WorldRenderer) and the chat, and turns what is pressed there into messages to the server, which decides.
// Created by the Hud.
//
// Launching is the way into the game: into the hangar while a match is on, else it says we are ready.
public partial class Lobby : Control, ILobbyActions
{
    private const int Backlog = 60;

    private ConnectionManager _cm = null!;
    private WorldRenderer _world = null!;
    private GameNetClient _net = null!;
    private MatchLobby _screen = null!;
    private ChatCommands _commands = null!;

    private readonly List<(ChatLine Line, string Time)> _messages = [];
    private bool _dirty = true;

    // The last frame's phase, to see the match start and send everybody with a side into the hangar, not just the pilot
    // who pressed Ready. Starts at Lobby, so a match that was already on when we joined doesn't count as a start.
    private MatchPhase _prevPhase = MatchPhase.Lobby;

    public void Init(ConnectionManager cm, WorldRenderer world)
    {
        _cm = cm;
        _world = world;
        _net = GetNode<GameNetClient>("../../GameNetClient");

        _commands = new ChatCommands(_net, _world, _cm);

        // Anchors AND offsets: anchors alone leave the control at 0×0.
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Stop;
        UiTheme.Apply(this);

        AddChild(new MenuSky { TextAtRight = true });
        _screen = new MatchLobby(this);
        AddChild(_screen);
        _screen.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _screen.ChannelChanged += ShowLog;

        _net.LobbyChanged += MarkDirty;
        _net.MapListChanged += MarkDirty;
        _net.DefsReceived += MarkDirty; // they carry the faction's name
        _net.MatchStatsChanged += MarkDirty;
        _net.ServerNoticeChanged += MarkDirty;
        _net.ChatReceived += OnChat;
        ChatMutes.Changed += OnMutesChanged;
    }

    public override void _ExitTree()
    {
        Active = false;
        _net.LobbyChanged -= MarkDirty;
        _net.MapListChanged -= MarkDirty;
        _net.DefsReceived -= MarkDirty;
        _net.MatchStatsChanged -= MarkDirty;
        _net.ServerNoticeChanged -= MarkDirty;
        _net.ChatReceived -= OnChat;
        ChatMutes.Changed -= OnMutesChanged;
    }

    private void MarkDirty() => _dirty = true;

    // ---- what the screen shows ---------------------------------------------------------------------------------------

    private LobbyInfo Gather()
    {
        bool playing = _net.PlayedMap.Length > 0;
        var map = playing ? _net.MapNamed(_net.PlayedMap) : _net.CurrentMap;
        var host = _net.LobbyPlayers.FirstOrDefault(p => p.Id == _net.HostId);
        var notice = _net.ServerNotice;
        int team = _net.MyTeam;
        byte[] teams = [.. Enumerable.Range(0, _net.TeamCount).Select(t => (byte)t)];
        return new LobbyInfo
        {
            Server = _cm.ServerDisplayName.Length > 0 ? _cm.ServerDisplayName : _cm.ServerAddress,
            Phase = _world.Phase,
            Winner = _world.Winner ?? Wire.NoTeam,
            Seconds = _net.MatchSeconds,
            StartsIn = _net.StartsInSeconds,
            Teams = [.. teams.Select(_net.TeamNameOf)],
            Scores = [.. teams.Select(_world.TeamState.Score)],
            Out = [.. teams.Where(_world.IsSideOut).Select(t => (int)t)],
            Pilots = [.. _net.LobbyPlayers.OrderBy(p => p.Id).Select(PilotOf)],
            Map = playing ? _net.PlayedMap : map?.Name ?? "",
            Chart = map?.Layout,
            NextMap = playing && _net.SelectedMap != _net.PlayedMap ? _net.SelectedMap : "",
            Host = _net.IsHost,
            HostName = host.Name ?? "",
            // The server lets only the pilot who has been on the side longest rename it.
            MayRename =
                team < _net.TeamCount
                && _net.LobbyPlayers.Where(p => p.Team == team).Select(p => p.Id).DefaultIfEmpty(-1).Min()
                    == _net.LocalClientId,
            Rules = Rules(map),
            Notice = notice.IsUpdatePending
                ? $"This server restarts for an update{(notice.Version.Length > 0 ? $" ({notice.Version})" : "")} once everyone has left"
                : "",
            Fell = MatchFeed.Fell,
            HasScores = _world.Phase switch
            {
                MatchPhase.Active => _world.MatchStats.Pilots.Count > 0,
                MatchPhase.Ended => false, // the result is up already
                _ => _world.Winner is not null, // the server keeps it until the next match
            },
        };
    }

    private LobbyPilot PilotOf(LobbyPlayer p)
    {
        string name = string.IsNullOrEmpty(p.Name) ? $"Pilot{p.Id}" : p.Name;
        bool sided = p.Team < _net.TeamCount;
        var score = _world.MatchStats.For(p.Id) is { } s ? new PilotScore(s.Kills, s.Deaths, s.Ejects, s.Points) : null;
        return new LobbyPilot(
            p.Id,
            name,
            sided ? p.Team : -1,
            p.Id == _net.LocalClientId,
            sided && p.Id == _net.CommanderIdOf(p.Team),
            p.Ready,
            p.HasShip,
            p.Away && !p.HasShip,
            p.PingMs,
            p.LadderPoints,
            score,
            ChatMutes.Has(name)
        );
    }

    private List<(string, string)> Rules(MapInfo? map)
    {
        var rules = _net.Rules;
        List<(string, string)> list =
        [
            (
                "Win by",
                rules.ConquestPercent > 0 ? $"{map?.Mode ?? "Conquest"}, {rules.ConquestPercent}%" : map?.Mode ?? "Conquest"
            ),
            ("Faction", _net.FactionName.Length > 0 ? _net.FactionName : "Unknown"),
            ("Credits", rules.StartingCredits.ToString("N0", CultureInfo.InvariantCulture)),
            ("Commanders", rules.AiCommanders ? "AI" : "Pilots"),
            ("Fog of war", OnOff(rules.Fog)),
            ("Drones", OnOff(rules.Drones)),
        ];
        if (map is not null)
        {
            int[] homes =
            [
                .. map
                    .Layout.Sectors.Select(s => s.HomeTeam)
                    .OfType<int>()
                    .CountBy(team => team)
                    .OrderBy(h => h.Key)
                    .Select(h => h.Value),
            ];
            list.Add(("Garrisons", homes.Distinct().Count() == 1 ? $"{homes[0]} each" : string.Join(" against ", homes)));
            list.Add(("Sectors", map.Layout.Sectors.Count.ToString(CultureInfo.InvariantCulture)));
        }
        return list;

        static string OnOff(bool on) => on ? "On" : "Off";
    }

    // ---- chat --------------------------------------------------------------------------------------------------------

    private void OnChat(ChatLine line)
    {
        _messages.Add((line, DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture)));
        if (_messages.Count > Backlog)
            _messages.RemoveRange(0, _messages.Count - Backlog);
        if (Visible)
            ShowLog();
    }

    private void OnMutesChanged()
    {
        _dirty = true;
        ShowLog();
    }

    private void ShowLog()
    {
        var text = new StringBuilder();
        foreach (var (line, time) in _messages)
            if (Shows(line))
                text.Append(ChatFormat.ToBbcode(line, time)).Append('\n');
        _screen.SetLog(text.ToString());

        // All shows everything. Our own side's channel leaves out what was said to all, but keeps the commander's orders
        // and the server's lines.
        bool Shows(ChatLine line) =>
            !ChatMutes.Mutes(line, _net.MyTeam)
            && (!_screen.TeamChat || line.Scope != ChatScope.All || ChatFormat.FromServer(line));
    }

    // The vote on our side, which the HUD shows everywhere else (AnswerPrompt, which also has its keys).
    private string VoteLine()
    {
        if (_net.Link.Ballot is not var (vote, left))
            return "";
        string what = vote.Kind == BallotMessage.KindResign ? "to give up the match" : "to be the commander";
        string keys = vote.Voted
            ? $"{vote.Yes} yes, {vote.No} no"
            : $"{InputBindings.KeyOf("answer_yes")}: yes, {InputBindings.KeyOf("answer_no")}: no";
        return $"{vote.Proposer} calls a vote {what}. {keys} ({Mathf.CeilToInt((float)left)} s)";
    }

    // ---- what the pilot does -----------------------------------------------------------------------------------------

    void ILobbyActions.PickTeam(int team) =>
        _net.SetTeam(team >= 0 && team < _net.TeamCount ? (byte)team : GameNetClient.NoTeam);

    void ILobbyActions.Launch()
    {
        if (_net.MyTeam >= _net.TeamCount || _world.IsSideOut(_net.MyTeam))
            return;
        var hud = GetParent<Hud>();
        switch (_world.Phase)
        {
            case MatchPhase.Active:
                hud?.RequestDeploy();
                break;
            case MatchPhase.Lobby:
                // The wish to launch carries over the start of the match, straight into the hangar.
                bool ready = !_net.LobbyPlayers.Any(p => p.Id == _net.LocalClientId && p.Ready);
                _net.SetReady(ready);
                hud?.RequestDeploy(ready);
                break;
        }
    }

    void ILobbyActions.Rename(int team, string name) => _net.SetTeamName((byte)team, name);

    void ILobbyActions.StepMap(int by)
    {
        if (!_net.IsHost || _net.Maps.Count == 0)
            return;
        int at = 0;
        for (int i = 0; i < _net.Maps.Count; i++)
            if (_net.Maps[i].Name == _net.SelectedMap)
                at = i;
        _net.SetMap(_net.Maps[(at + by + _net.Maps.Count) % _net.Maps.Count].Name);
    }

    void ILobbyActions.ShowMaps() =>
        MapDialog.Open(
            this,
            _net.Maps,
            _net.SelectedMap,
            _net.IsHost ? _net.SetMap : null,
            _net.LobbyPlayers.FirstOrDefault(p => p.Id == _net.HostId).Name ?? ""
        );

    void ILobbyActions.SetMuted(LobbyPilot pilot, bool muted) => ChatMutes.Set(pilot.Name, muted);

    void ILobbyActions.MakeCommander(LobbyPilot pilot) => _net.MakeCommander(pilot.Id);

    void ILobbyActions.Remove(LobbyPilot pilot) => _net.RemovePilot(pilot.Id);

    // To our side, which is the others without one while we have none, or to everybody.
    void ILobbyActions.Say(string text, bool teamOnly)
    {
        byte scope = teamOnly ? ChatScope.Team : ChatScope.All;
        if ((text.StartsWith('/') ? _commands.Run(text, scope) : ChatEntry.Send(_net, text, scope)) is { } answer)
            OnChat(new ChatLine(ChatScope.All, Wire.NoTeam, "", answer));
    }

    IReadOnlyList<ChatSuggestion> ILobbyActions.Suggest(string text) => _commands.Suggest(text);

    public void WhisperTo(int id, string name) => _screen.WhisperTo(id, name);

    string? ILobbyActions.CompleteName(string text, bool again) => ChatEntry.Complete(_net, text, again);

    void ILobbyActions.ShowScores() => GetParent<Hud>()?.ToggleTeam();

    void ILobbyActions.ShowMenu() => EscapeMenu.Open(this, EscapeMenu.Context.Lobby);

    void ILobbyActions.ShowSettings() => SettingsDialog.Open(this);

    void ILobbyActions.Leave() => _cm.Leave();

    // _Input, before the field that has the cursor: see MatchLobby.HandleKey.
    public override void _Input(InputEvent @event)
    {
        if (
            @event is not InputEventKey { Pressed: true } key
            || (key.Echo && key.Keycode is Key.Enter or Key.KpEnter or Key.Escape)
            || !Visible
            || ShipLoadout.Active
            || Chat.Capturing
            // The result screen stands on top of this and takes Esc while it is up. (A live board must never stop the
            // steering, so InputGate.FlightInputFree doesn't look at Scoreboard.Active.)
            || Scoreboard.Active
            || ModalHost.AnyOpen(this)
        )
            return;
        if (_screen.HandleKey(key.Keycode))
            GetViewport().SetInputAsHandled();
    }

    // The lobby has the screen: see _Process.
    public static bool Active { get; private set; }

    // ---- every frame -------------------------------------------------------------------------------------------------

    public override void _Process(double delta)
    {
        // The match starts: everybody on a side goes into the hangar, ready or not. Only on that edge, so a pilot who joins
        // a running match presses Launch. A match that rolled straight on from the last one lands in the lobby.
        var phase = _world.Phase;
        if (
            phase == MatchPhase.Active
            && _prevPhase != MatchPhase.Active
            && !_world.RolledOver
            && _net.LobbyPlayers.Any(p => p.Id == _net.LocalClientId && p.Team < _net.TeamCount)
        )
            GetParent<Hud>()?.RequestDeploy();
        if (phase != _prevPhase)
            _dirty = true;
        _prevPhase = phase;

        // The lobby has the screen whenever we are connected and not flying; in flight the HUD and ConnectLinkModal do.
        //
        // "Not flying" includes a finished match (WorldRenderer.MatchOver): our hull may outlive the win by the step before
        // the server sweeps it away, but from the end on this comes up under the result screen, so closing that lands here
        // and not back in the cockpit. Flight input is off from that moment too (InputGate / ShipController).
        //
        // Once the pilot has launched for the first time, the hangar has the screen between two ships for the rest of the
        // match, or the lobby would flash up while the death cam runs. The Hud takes the wish back when the match ends.
        //
        // The F3 map may be opened from here before launching. This would cover it, so it steps aside while the map is up.
        bool launched = phase == MatchPhase.Active && Hud.DeployRequested;
        bool show =
            _cm.State == ConnectionManager.ConnState.Connected
            && (_world.Ships.LocalShip == null || WorldRenderer.MatchOver)
            && !launched
            && !MatchFinale.Active // the last garrison is still blowing up
            && !SectorOverview.Active;
        Active = show;
        if (!show)
        {
            Visible = false;
            return;
        }

        if (!Visible)
        {
            Visible = true;
            _dirty = true;
            ShowLog();
        }
        if (_dirty)
        {
            _dirty = false;
            _screen.Show(Gather());
        }
        _screen.ShowTime(_net.MatchSeconds, _net.StartsInSeconds);
        _screen.ShowVote(VoteLine());
    }
}
