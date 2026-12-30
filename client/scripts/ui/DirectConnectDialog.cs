using System;
using Godot;

namespace StellarAllegiance.Ui;

// Join a server by its address, without the public list. Works signed out too.
public sealed partial class DirectConnectDialog : Dialog
{
    private static string _lastAddress = "localhost:8090"; // for the rest of this run

    private Action<string, string> _onConnect = (_, _) => { };
    private LineEdit _address = null!;
    private LineEdit _password = null!;
    private Label _error = null!;

    // onConnect gets the address and the password ("" for none).
    public static void Open(Node context, Action<string, string> onConnect) =>
        Mount(context, new DirectConnectDialog { _onConnect = onConnect });

    protected override string Title => "Connect to a server";

    protected override void Build()
    {
        _address = AddField("Address", _lastAddress, "Host name or IP address, and port");
        _password = AddField("Password, if it has one", secret: true);
        _address.TextSubmitted += _ => Submit();
        _password.TextSubmitted += _ => Submit();
        _error = UiKit.MakeLabel("Enter an address, like example.com:8090.", UiKit.TextStyle.Data, DesignTokens.Danger);
        _error.Visible = false;
        Body.AddChild(_error);
        AddFoot("Connect", Submit);
    }

    protected override void Opened()
    {
        _address.GrabFocus();
        _address.SelectAll();
    }

    private void Submit()
    {
        string address = _address.Text.Trim();
        if (address.Length == 0)
        {
            _error.Visible = true;
            _address.GrabFocus();
            return;
        }
        _lastAddress = address;
        string password = _password.Text;
        Close();
        _onConnect(address, password);
    }
}
