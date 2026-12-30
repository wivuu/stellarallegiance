using System;
using Godot;

namespace StellarAllegiance.Ui;

// Asks for a server's password: before joining one that is listed as locked, and again after it refused the last one.
// It only collects it. The caller passes it on (ConnectionManager.SetJoinSecret) and the server checks.
public sealed partial class PasswordDialog : Dialog
{
    private static bool _open;

    private string _server = "";
    private Action<string> _onSubmit = _ => { };
    private bool _refused;
    private LineEdit _password = null!;
    private Label _error = null!;

    // refused: the server has just turned a password down.
    public static void Open(Node context, string server, Action<string> onSubmit, bool refused = false)
    {
        if (_open)
            return;
        Mount(
            context,
            new PasswordDialog
            {
                _server = server,
                _onSubmit = onSubmit,
                _refused = refused,
            }
        );
    }

    protected override string Title => _server.Length > 0 ? _server : "This server is locked";

    public override void _EnterTree() => _open = true;

    public override void _ExitTree() => _open = false;

    protected override void Build()
    {
        _password = AddField("Its password, from whoever runs it", secret: true);
        _password.TextChanged += _ => _error.Text = "";
        _password.TextSubmitted += _ => Submit();
        _error = UiKit.MakeLabel(_refused ? "That wasn't the password." : "", UiKit.TextStyle.Data, DesignTokens.Danger);
        Body.AddChild(_error);
        AddFoot("Join", Submit);
    }

    protected override void Opened() => _password.GrabFocus();

    private void Submit()
    {
        string password = _password.Text.Trim();
        if (password.Length == 0)
        {
            _error.Text = "Type the password first.";
            _password.GrabFocus();
            return;
        }
        Close();
        _onSubmit(password);
    }
}
