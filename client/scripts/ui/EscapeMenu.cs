using Godot;

namespace StellarAllegiance.Ui;

// The escape menu: resume, settings, keys, leave the match, quit. Top left over whatever is there: the flight, the match
// lobby or the list of games. Nothing pauses, the match is on the server and runs on.
//
// The settings come up over this and it stays open beneath them.
public sealed partial class EscapeMenu : SidePanel
{
    public enum Context
    {
        Flight,
        Lobby,
        Browser,
    }

    private Context _context;
    private ConnectionManager? _connection;

    public static bool Active => Showing<EscapeMenu>();

    protected override bool AtLeft => true;
    protected override float Wide => 250f;
    protected override string OwnKey => "";

    // Does nothing where it, or the settings, are open. The gallery has no connection: nothing to leave there.
    public static void Open(Node context, Context where)
    {
        if (Active || SettingsDialog.Active)
            return;
        Open(
            ModalHost.Ensure(context),
            new EscapeMenu
            {
                _context = where,
                _connection = context.GetTree().Root.GetNodeOrNull<ConnectionManager>("Main/ConnectionManager"),
                // It takes two presses of Esc to get here, and the first one freed the mouse.
                GiveMouseBack = where == Context.Flight,
            }
        );
    }

    protected override void Build()
    {
        AddHead("Menu");
        var list = new VBoxContainer();
        list.AddThemeConstantOverride("separation", 2);
        Body.AddChild(list);

        Add(_context == Context.Browser ? "Close" : "Resume", Dismiss, ButtonVariant.Primary);
        Add("Settings", () => SettingsDialog.Open(this));
        Add("Your keys", () => KeyCard.Toggle(this));
        list.AddChild(new Control { CustomMinimumSize = new Vector2(0, 14) });
        if (_connection is { State: ConnectionManager.ConnState.Connected } connection)
            Add(
                "Leave match",
                () =>
                {
                    Dismiss();
                    connection.Leave();
                },
                ButtonVariant.Danger
            );
        Add("Quit to desktop", () => _connection?.QuitGracefully()).Disabled = _connection == null;

        FlatButton Add(string text, System.Action onPressed, ButtonVariant variant = ButtonVariant.Secondary)
        {
            var b = UiKit.MakeButton(text, onPressed, variant);
            b.Alignment = HorizontalAlignment.Left;
            b.FocusMode = FocusModeEnum.None; // the arrow keys fly the ship
            b.CustomMinimumSize = new Vector2(0, 44);
            list.AddChild(b);
            return b;
        }
    }
}
