using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;
using StellarAllegiance.Ui;

// Lobby + in-game chat overlay. Top-center message log with a hidden input box that opens on
// Enter; Tab steps through all, team and wing (or fills in a name after @), Esc cancels, Enter sends. The server relays chat
// (and enforces team scope), so this just renders whatever GameNetClient delivers. Created and
// wired by the Hud, like the Lobby.
//
// While the input box is open, `Capturing` is true and the flight-input pollers (ShipController,
// TargetMarkers) go neutral so typing never steers or fires the ship.
public partial class Chat : Control
{
    public static bool Capturing { get; private set; }

    private static readonly Color AllColor = DesignTokens.TextHi;

    private const float LogWidth = 760f;
    private const int Backlog = 50;
    private const double FadeDur = 1.0;
    private const float MinAlpha = 0.05f;

    private ConnectionManager _cm = null!;
    private WorldRenderer _world = null!;
    private GameNetClient _net = null!;

    private RichTextLabel _log = null!;
    private HBoxContainer _inputRow = null!;
    private Label _chip = null!;
    private LineEdit _entry = null!;

    // One rendered line: the wire chat plus its local arrival time (the wire carries no stamp).
    // System lines (slash-command output) are rendered locally and never sent to the server.
    private readonly List<(ChatLine Line, string Time, bool System)> _messages = new();
    private (int Lines, int TextSize) _shown; // what the settings ask for, as far as it fits this screen
    private byte _channel = ChatScope.All;
    private string? _completed; // the line as Tab left it
    private double _sinceLastMsg = double.MaxValue / 2;
    private Input.MouseModeEnum _savedMouseMode = Input.MouseModeEnum.Visible;

    // Whether there is anything to read up there, for the shading behind it.
    public bool LogShown => Visible && (_inputRow.Visible || (_messages.Count > 0 && _log.Modulate.A > 0.3f));

    public void Init(ConnectionManager cm, WorldRenderer world)
    {
        _cm = cm;
        _world = world;
        _net = GetNode<GameNetClient>("../../GameNetClient");

        SetAnchorsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;
        UiTheme.Apply(this); // themes the log + input box with the design fonts

        _log = new RichTextLabel
        {
            BbcodeEnabled = true,
            FitContent = true,
            ScrollActive = false,
            CustomMinimumSize = new Vector2(LogWidth, 0),
            Size = new Vector2(LogWidth, 0),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _log.AddThemeFontOverride("normal_font", UiFonts.Regular);
        _log.AddThemeFontSizeOverride("normal_font_size", HudDraw.TextSize);
        _log.AddThemeColorOverride("default_color", AllColor);
        _log.AddThemeColorOverride("font_outline_color", new Color(DesignTokens.Void, 0.6f));
        _log.AddThemeConstantOverride("outline_size", HudDraw.EdgeSize);
        AddChild(_log);

        _inputRow = new HBoxContainer { Visible = false };
        _inputRow.AddThemeConstantOverride("separation", 10);
        AddChild(_inputRow);

        _chip = new Label();
        _chip.AddThemeFontOverride("font", UiFonts.Semi);
        _chip.AddThemeFontSizeOverride("font_size", HudDraw.TextSize);
        _inputRow.AddChild(_chip);

        _entry = new LineEdit
        {
            CustomMinimumSize = new Vector2(680, 0),
            PlaceholderText = "Message (Tab: to whom, @name: whisper, Esc: cancel)",
            MaxLength = ChatScope.MaxText,
        };
        _entry.AddThemeFontSizeOverride("font_size", HudDraw.TextSize);
        _entry.TextSubmitted += OnSubmit;
        _entry.TextChanged += _ => UpdateChip();
        _inputRow.AddChild(_entry);

        _net.ChatReceived += OnChat;
        Render();
    }

    private void OnChat(ChatLine line)
    {
        if (ChatMutes.Mutes(line, _net.MyTeam))
            return;
        Push(line, system: false);
        // Chime for what someone ELSE said — one subscriber, so one chime on every screen (the Lobby's
        // comms panel renders the same line silently). Our own lines echo back through the relay, and the
        // server's "★" lines are mostly the fallout of our own commands or routine traffic (every miner
        // offload posts one), so neither sounds.
        bool ours = line.From == _net.LocalClientId || (line.Scope == ChatScope.Order && line.Name == OwnName);
        if (line.Name != ServerSender && !ours)
            SfxManager.Instance?.PlayUi(
                line.Scope == ChatScope.Whisper ? SfxManager.SfxId.WhisperReceived : SfxManager.SfxId.ChatReceived
            );
    }

    // The sender name the server's system lines carry (ClientHub.SystemTo / SystemToTeam).
    private const string ServerSender = "★";

    // A locally-generated system line (slash-command output, never relayed to the server).
    private void AddSystemLine(string text) => Push(new ChatLine(0, 0, "", text), system: true);

    private void Push(ChatLine line, bool system)
    {
        string time = DateTime.Now.ToString("HH:mm");
        _messages.Add((line, time, system));
        if (_messages.Count > Backlog)
            _messages.RemoveRange(0, _messages.Count - Backlog);
        _sinceLastMsg = 0;
        _log.Modulate = new Color(1f, 1f, 1f, 1f);
        Render();
    }

    // ---- input ---------------------------------------------------------

    // The Game Lobby overlay owns the screen — and its own comms panel — whenever we're
    // connected and not flying, so this floating overlay steps aside then (it stays the in-flight
    // chat unchanged).
    // ...except when a full-screen overlay covers/hides the Lobby (and its comms panel), leaving no
    // live chat handler underneath. Then this floating overlay takes over the comms role so Enter-
    // to-talk stays available on every connected screen:
    //   - F3 sector map pre-launch: the Lobby hides itself to uncover the overview camera (see
    //     Lobby._Process's `!SectorOverview.Active` show-gate).
    //   - the hangar / ship-loadout: it covers the Lobby (hidden when the spawn hangar is committed,
    //     or its comms box unfocused while ShipLoadout.Active) and binds no Enter of its own.
    //   - riding a teammate's turret: a gunner has no LocalShip but IS in flight (the Lobby is down),
    //     so without this the gunner had no chat at all — no Enter-to-talk and no log.
    // Once the match is over (WorldRenderer.MatchOver) nobody is in flight any more, hull or seat:
    // the Lobby is up (see its show-gate) and hosts comms, so this overlay steps aside there too.
    private bool LobbyOwnsScreen =>
        _cm.State == ConnectionManager.ConnState.Connected
        && (WorldRenderer.MatchOver || (_world.Ships.LocalShip == null && !_world.Ships.Riding))
        && !SectorOverview.Active
        && !ShipLoadout.Active;

    public override void _UnhandledInput(InputEvent @event)
    {
        if (_inputRow.Visible || _cm.State != ConnectionManager.ConnState.Connected || LobbyOwnsScreen)
            return;
        if (@event is InputEventKey k && k.Pressed && !k.Echo && (k.Keycode == Key.Enter || k.Keycode == Key.KpEnter))
        {
            OpenInput();
            GetViewport().SetInputAsHandled();
        }
    }

    public override void _Input(InputEvent @event)
    {
        if (!_inputRow.Visible)
            return;
        if (@event is InputEventKey k && k.Pressed && !k.Echo)
        {
            if (k.Keycode == Key.Tab)
            {
                if (_entry.Text.StartsWith('@'))
                    CompleteName();
                else
                    NextChannel();
                GetViewport().SetInputAsHandled();
            }
            else if (k.Keycode == Key.Escape)
            {
                CloseInput();
                GetViewport().SetInputAsHandled();
            }
        }
    }

    // Start a whisper, from a list of pilots. The lobby has its own (MatchLobby).
    public void WhisperTo(int id, string name)
    {
        if (!_inputRow.Visible)
            OpenInput();
        Write(ChatEntry.To(id, name));
    }

    private void CompleteName()
    {
        if (ChatEntry.Complete(_net, _entry.Text, _entry.Text == _completed) is { } line)
            Write(_completed = line);
    }

    private void Write(string text)
    {
        _entry.Text = text;
        _entry.CaretColumn = text.Length;
        UpdateChip();
    }

    private void OpenInput()
    {
        _channel = ChatScope.All;
        UpdateChip();
        _inputRow.Visible = true;
        SfxManager.Instance?.PlayUi(SfxManager.SfxId.UiClick);
        _entry.Clear();
        _entry.GrabFocus();
        _savedMouseMode = Input.MouseMode;
        Input.MouseMode = Input.MouseModeEnum.Visible;
        Capturing = true;
    }

    // sfx = the sound to play on close. Sending a message (Enter) uses the UI-click sound to match
    // buttons/tabs; an Escape cancel keeps the distinct menu-close sound.
    private void CloseInput(SfxManager.SfxId sfx = SfxManager.SfxId.MenuClose)
    {
        _inputRow.Visible = false;
        SfxManager.Instance?.PlayUi(sfx);
        _entry.Clear();
        _entry.ReleaseFocus();
        Capturing = false;
        Input.MouseMode = _savedMouseMode;
    }

    private void OnSubmit(string text)
    {
        text = text.Trim();
        if (text.StartsWith("/"))
            HandleCommand(text);
        else if (ChatEntry.Send(_net, text, _channel) is { } trouble)
            AddSystemLine(trouble);
        CloseInput(SfxManager.SfxId.UiClick);
    }

    // Local "/" slash-commands: barebones in-game introspection (money, score, team, server info).
    // Handled entirely client-side — the answer is rendered as a system line, never relayed.
    private void HandleCommand(string text)
    {
        string cmd = text.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)[0].ToLowerInvariant();
        switch (cmd)
        {
            case "/help":
                AddSystemLine(
                    "Commands:\n"
                        + "  /help — this list\n"
                        + "  @name text — whisper to one pilot (Tab fills in the name)\n"
                        + "  /r text — answer the last whisper\n"
                        + "  /wing name|none — join a wing of your team, or leave it\n"
                        + "  /mutiny — call a vote to make you the commander\n"
                        + "  /resign — call a vote to give up the match\n"
                        + "  /money (/credits) — your own credits and your team's\n"
                        + "  /score — both teams' scores\n"
                        + "  /team — which team you're on\n"
                        + "  /server — server address & connection info\n"
                        + "  /pigs on|off — toggle AI drone spawns (server-wide)\n"
                        + "  /aicommanders on|off — let the AI command every team (host only, needs /pigs on)\n"
                        + "  /conquest 51..100|off — share of all major stations that wins the match (host only)\n"
                        + "  /commander [name] — show the team commander / hand off command"
                );
                break;
            case "/pigs":
            case "/aicommanders":
            case "/conquest":
            case "/commander":
            case "/wing":
            case "/mutiny":
            case "/resign":
                // Server-side commands: relay the raw text so the sim acts on it and answers
                // via system chat. Scope is irrelevant — the server intercepts '/'-prefixed
                // chat before any relay.
                _net.SendChat(text, ChatScope.All);
                break;
            case "/r":
                if (ChatEntry.Send(_net, text, _channel) is { } trouble)
                    AddSystemLine(trouble);
                break;
            case "/money":
            case "/credits":
                AddSystemLine(
                    $"Credits: {_world.TeamState.Purse.Balance} of your own, {_world.TeamState.Credits(_net.MyTeam)} of the team"
                );
                break;
            case "/score":
                AddSystemLine(
                    "Score: "
                        + string.Join(
                            ", ",
                            Enumerable
                                .Range(0, _net.TeamCount)
                                .Select(t => $"{_net.TeamNameOf((byte)t)} {_world.TeamState.Score((byte)t)}")
                        )
                );
                break;
            case "/team":
                AddSystemLine(
                    _net.MyTeam < _net.TeamCount ? $"You are with {_net.TeamNameOf(_net.MyTeam)}." : "You have no side yet."
                );
                break;
            case "/server":
                AddSystemLine(
                    $"Server: {(_cm.ServerUrl.Length > 0 ? _cm.ServerUrl : "—")}  ·  {_cm.State}  ·  protocol v{GameNetClient.ProtocolVersion}  ·  phase {_world.Phase}"
                );
                break;
            default:
                AddSystemLine($"Unknown command '{cmd}'. Type /help.");
                break;
        }
    }

    // An order we gave comes from the server, with our name on it.
    private string? OwnName => _net.LobbyPlayers.FirstOrDefault(p => p.Id == _net.LocalClientId).Name;

    private byte OwnWing =>
        _net.LobbyPlayers.FirstOrDefault(p => p.Id == _net.LocalClientId) is { Name: not null } me ? me.Wing : Wings.None;

    private void NextChannel()
    {
        _channel = _channel switch
        {
            ChatScope.All => ChatScope.Team,
            ChatScope.Team when OwnWing != Wings.None => ChatScope.Wing,
            _ => ChatScope.All,
        };
        UpdateChip();
    }

    private void UpdateChip()
    {
        // "@name" and "/r" go to one pilot, whatever the channel is.
        bool whisper = _entry.Text.StartsWith('@') || _entry.Text.StartsWith("/r ", StringComparison.OrdinalIgnoreCase);
        _chip.Text = _channel switch
        {
            _ when whisper => "Whisper",
            ChatScope.Team => "To the team",
            ChatScope.Wing => $"To {Wings.NameOf(OwnWing)} wing",
            _ => "To all",
        };
        _chip.AddThemeColorOverride(
            "font_color",
            whisper || _channel == ChatScope.All ? AllColor : DesignTokens.FactionText(_net.MyTeam)
        );
    }

    // ---- rendering & fade ---------------------------------------------

    public override void _Process(double delta)
    {
        // Hidden while the Game Lobby is up (it hosts its own comms panel); shown when a full-screen
        // overlay hides the Lobby (F3 map / hangar), so this floating chat carries comms there.
        if (LobbyOwnsScreen)
        {
            if (_inputRow.Visible)
                CloseInput();
            Visible = false;
            return;
        }
        Visible = true;

        _sinceLastMsg += delta;

        Vector2 vp = GetViewportRect().Size;
        int textSize = UserPrefs.ChatTextSize;
        int lines = HudLayout.ChatLines(vp, UserPrefs.ChatLines, textSize);
        if (_shown != (lines, textSize))
        {
            _shown = (lines, textSize);
            _log.AddThemeFontSizeOverride("normal_font_size", textSize);
            Render();
        }
        // The docked screen has its tabs up there: between them and the credits then.
        bool docked = ShipLoadout.Active && !SectorOverview.Active;
        float logX = docked ? 800f : (vp.X - LogWidth) * 0.5f;
        float width = docked ? Mathf.Min(LogWidth, vp.X - logX - 290f) : LogWidth;
        if (_log.CustomMinimumSize.X != width)
        {
            _log.CustomMinimumSize = new Vector2(width, 0);
            _log.Size = new Vector2(width, 0);
        }
        _log.Position = new Vector2(logX, HudLayout.ChatTop);
        if (_inputRow.Visible) // under the log, where it covers nothing else
            _inputRow.Position = new Vector2((vp.X - _inputRow.Size.X) * 0.5f, _log.Position.Y + _log.Size.Y + 6f);

        // Pinned open whenever there's no flight to watch — but riding a teammate's turret IS flight
        // (the gunner is looking at the live sector), so the log fades there like it does in a cockpit.
        bool keepVisible = _inputRow.Visible || (_world.Ships.LocalShip == null && !_world.Ships.Riding);
        float target;
        int fade = UserPrefs.ChatFade; // 0 = never
        if (keepVisible || fade == 0 || _sinceLastMsg < fade)
            target = 1f;
        else
        {
            float t = (float)Math.Clamp((_sinceLastMsg - fade) / FadeDur, 0.0, 1.0);
            target = Mathf.Lerp(1f, MinAlpha, t);
        }

        Color m = _log.Modulate;
        m.A = Mathf.MoveToward(m.A, target, (float)delta * 4f);
        _log.Modulate = m;
    }

    private void Render()
    {
        int start = Math.Max(0, _messages.Count - _shown.Lines);
        var sb = new StringBuilder();
        for (int i = start; i < _messages.Count; i++)
            sb.Append(ChatFormat.ToBbcode(_messages[i].Line, _messages[i].Time, _messages[i].System)).Append('\n');
        _log.Text = sb.ToString();
    }
}
