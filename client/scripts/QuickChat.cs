using System.Linq;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;
using StellarAllegiance.Ui;

// The quick chat menu: its key opens it, a digit picks a group and another one the call, while the ship flies on. A call
// can point at our target, at whoever hurts us most, or at us. Tab changes who hears it. Drawn at the left edge.
public sealed partial class QuickChat : Control
{
    private const float Row = 23f;

    private WorldRenderer _world = null!;
    private GameNetClient _net = null!;
    private bool _open;
    private QuickCalls.Menu? _menu;
    private byte _scope = ChatScope.Team; // kept for the next call
    private bool _letGo;
    private Key _held; // the key that closed it, until it is let go: it means something else in flight

    // It has the digits (InputGate.DigitsFree).
    public static bool Active { get; private set; }

    public static bool Takes(Key key) => key is >= Key.Key0 and <= Key.Key9 or >= Key.Kp0 and <= Key.Kp9;

    public void Init(WorldRenderer world, GameNetClient net)
    {
        (_world, _net) = (world, net);
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;
        UiFonts.EnsureLoaded();
    }

    public override void _ExitTree() => Active = false;

    // In flight, with the map over it too. Everywhere else there is the keyboard to type on.
    private bool Usable =>
        (_world.Ships.LocalShip is not null || _world.Ships.Riding)
        && InputGate.TargetInputFree
        && !MatchFinale.Active
        && !InputGate.Typing(this);

    public override void _Input(InputEvent @event)
    {
        if (@event is not InputEventKey { Pressed: true, Echo: false } key || !Usable)
            return;
        if (!_open)
        {
            if (!@event.IsActionPressed(InputNames.QuickChat))
                return;
            (_open, _menu, Active) = (true, null, true);
            if (_scope == ChatScope.Wing && Wing == Wings.None)
                _scope = ChatScope.Team;
            SfxManager.Instance?.PlayUi(SfxManager.SfxId.UiClick);
            GetViewport().SetInputAsHandled();
            return;
        }

        Key pressed = key.PhysicalKeycode != Key.None ? key.PhysicalKeycode : key.Keycode;
        int digit =
            pressed is >= Key.Key1 and <= Key.Key9 ? (int)(pressed - Key.Key1)
            : pressed is >= Key.Kp1 and <= Key.Kp9 ? (int)(pressed - Key.Kp1)
            : -1;
        if (digit >= 0)
            Choose(digit, pressed);
        else if (pressed is Key.Key0 or Key.Kp0)
        {
            if (_menu is null)
                Close(pressed);
            _menu = null;
        }
        else if (pressed == Key.Escape || @event.IsActionPressed(InputNames.QuickChat))
            Close(pressed);
        else
            return; // the ship's
        GetViewport().SetInputAsHandled();
    }

    // Who hears the next call, once the digit after the menus is pressed.
    private byte NextScope =>
        _scope switch
        {
            ChatScope.Team when Wing != Wings.None => ChatScope.Wing,
            ChatScope.Team or ChatScope.Wing => ChatScope.All,
            _ => ChatScope.Team,
        };

    private void Choose(int digit, Key pressed)
    {
        if (_menu is not { } menu)
        {
            if (digit < QuickCalls.Menus.Length)
                _menu = QuickCalls.Menus[digit];
            else if (digit == QuickCalls.Menus.Length)
                _scope = NextScope;
            return;
        }
        var calls = QuickCalls.In(menu);
        if (digit >= calls.Length)
            return;
        var (kind, id) = Target(calls[digit].Points);
        _net.SendCall(_scope, calls[digit].Id, kind, id);
        Close(pressed);
    }

    private void Close(Key pressed) => (_open, _menu, _held) = (false, null, pressed);

    private byte Wing =>
        _net.LobbyPlayers.Where(p => p.Id == _net.LocalClientId).Select(p => p.Wing).FirstOrDefault(Wings.None);

    // What the call is about: what we have targeted, if that is the kind it wants. The server looks again.
    private (byte Kind, ulong Id) Target(QuickCalls.Points points)
    {
        (byte, ulong) nothing = (PilotOrderMessage.KindClear, 0);
        ulong own = _world.Ships.LocalShip?.ShipId ?? _world.Ships.RidingShipId;
        switch (points)
        {
            case QuickCalls.Points.Nothing:
                return nothing;
            case QuickCalls.Points.Caller:
                return (PilotOrderMessage.KindShip, own);
            case QuickCalls.Points.Attacker:
                return _net.Awareness.WorstAttacker is > 0 and var foe ? (PilotOrderMessage.KindShip, foe) : nothing;
        }
        ulong id = TargetMarkers.FocusedId;
        if (id == 0)
            return nothing;
        if (GameContent.IsAsteroidFocus(id))
            return points == QuickCalls.Points.AnyTarget
                ? (PilotOrderMessage.KindRock, GameContent.AsteroidIdOf(id))
                : nothing;
        bool site = GameContent.IsBaseLock(id);
        ulong raw = site ? GameContent.BaseIdOf(id) : id;
        bool ours = site
            ? _world.Bases.Info(raw) is { } b && b.Team == _net.MyTeam
            : _world.Ships.FriendlyShipById(id) is not null;
        bool fits = points == QuickCalls.Points.AnyTarget || ours == (points == QuickCalls.Points.FriendlyTarget);
        return !fits ? nothing : (site ? PilotOrderMessage.KindBase : PilotOrderMessage.KindShip, raw);
    }

    public override void _Process(double delta)
    {
        if (_open && !Usable)
            Close(Key.None);
        if (_open)
            _letGo = false;
        else if (Active && !Input.IsPhysicalKeyPressed(_held))
            (Active, _letGo) = (!_letGo, true); // a frame later: in this one the press may still count
        QueueRedraw();
    }

    public override void _Draw()
    {
        if (!_open)
            return;
        Vector2 view = GetViewportRect().Size;
        DrawMenu(this, new Vector2(HudLayout.Side, view.Y * 0.5f - 5f * Row), _menu, Name(_scope), Name(NextScope));

        string Name(byte scope) =>
            scope switch
            {
                ChatScope.Team => "the team",
                ChatScope.Wing => $"{Wings.NameOf(Wing)} wing",
                _ => "everybody",
            };
    }

    public static void DrawMenu(CanvasItem ci, Vector2 at, QuickCalls.Menu? menu, string to, string next)
    {
        HudDraw.Text(
            ci,
            at,
            menu is null ? $"Say to {to}" : $"{NameOf(menu.Value)}, to {to}",
            DesignTokens.TextHi,
            HudDraw.NameSize
        );
        string[] lines = menu is { } m ? [.. QuickCalls.In(m).Select(c => c.Text)] : [.. QuickCalls.Menus.Select(NameOf)];
        at.Y += 8f;
        for (int i = 0; i < lines.Length; i++)
            Line($"{i + 1}", lines[i], DesignTokens.TextHi);
        at.Y += 6f;
        if (menu is null)
            Line($"{lines.Length + 1}", $"To {next} instead", DesignTokens.Text2);
        Line("0", menu is null ? "Close" : "Back", DesignTokens.Text2);

        void Line(string key, string text, Color color)
        {
            at.Y += Row;
            float cap = UiDraw.KeyCap(ci, at - new Vector2(0f, 5f), key);
            HudDraw.Text(ci, at + new Vector2(cap + 9f, 0f), text, color);
        }
    }

    private static string NameOf(QuickCalls.Menu menu) =>
        menu switch
        {
            QuickCalls.Menu.Attack => "Attack",
            QuickCalls.Menu.Defend => "Defend",
            QuickCalls.Menu.Need => "I need",
            QuickCalls.Menu.Found => "I found",
            QuickCalls.Menu.Tactics => "Tactics",
            _ => "Answer",
        };
}
