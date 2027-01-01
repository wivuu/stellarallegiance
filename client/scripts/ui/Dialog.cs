using System;
using Godot;

namespace StellarAllegiance.Ui;

// The frame of a dialog: the screen behind it dims, and a panel with a title sits in the middle. Esc, the cross and a
// click beside the panel close it. A dialog fills Body in Build, and opens itself with Mount.
public abstract partial class Dialog : Control
{
    private bool _closing;

    protected abstract string Title { get; }

    protected virtual float Width => 460f;

    // The title is above it. Rows go in here.
    protected VBoxContainer Body { get; } = new();

    protected abstract void Build();

    // Called once it is on screen, such as to put the cursor in a field.
    protected virtual void Opened() { }

    protected static void Mount(Node context, Dialog dialog) => ModalHost.Ensure(context).AddChild(dialog);

    public override void _Ready()
    {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Stop;
        UiTheme.Apply(this);

        var scrim = new ColorRect { Color = DesignTokens.Scrim, MouseFilter = MouseFilterEnum.Stop };
        scrim.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        scrim.GuiInput += ev =>
        {
            if (ev is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left })
                Close();
        };
        AddChild(scrim);

        var center = new CenterContainer { MouseFilter = MouseFilterEnum.Ignore };
        center.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(center);
        var panel = new SoftPanel { FillOverride = DesignTokens.PanelDeep, CustomMinimumSize = new Vector2(Width, 0) };
        center.AddChild(panel);
        Body.AddThemeConstantOverride("separation", 12);
        panel.AddChild(Body);

        var head = new HBoxContainer();
        var title = UiKit.MakeLabel(Title, UiKit.TextStyle.Hero);
        title.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        title.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        head.AddChild(title);
        var cross = UiKit.MakeButton("", Close, ButtonVariant.Icon);
        cross.Symbol = UiIcons.Close;
        cross.FocusMode = FocusModeEnum.None;
        head.AddChild(cross);
        Body.AddChild(head);

        Build();
        SfxManager.Instance?.PlayUi(SfxManager.SfxId.MenuOpen);
        Callable.From(Opened).CallDeferred();
    }

    // _Input, so that Esc closes this and nothing behind it hears the key.
    public override void _Input(InputEvent @event)
    {
        if (@event is not InputEventKey { Pressed: true, Echo: false, Keycode: Key.Escape })
            return;
        Close();
        GetViewport().SetInputAsHandled();
    }

    protected void Close()
    {
        if (_closing)
            return;
        _closing = true;
        SfxManager.Instance?.PlayUi(SfxManager.SfxId.MenuClose);
        QueueFree();
    }

    // A caption with a field to type in under it.
    protected LineEdit AddField(string caption, string text = "", string hint = "", bool secret = false)
    {
        var group = new VBoxContainer();
        group.AddThemeConstantOverride("separation", 0);
        group.AddChild(UiKit.MakeLabel(caption, UiKit.TextStyle.Label));
        var field = new LineEdit
        {
            Text = text,
            PlaceholderText = hint,
            Secret = secret,
            CustomMinimumSize = new Vector2(0, 42),
        };
        group.AddChild(field);
        Body.AddChild(group);
        return field;
    }

    // The buttons at the foot: Cancel at the left, the thing to do at the right.
    protected FlatButton AddFoot(string text, Action onPressed)
    {
        var foot = new HBoxContainer();
        var cancel = UiKit.MakeButton("Cancel", Close, ButtonVariant.Ghost);
        cancel.PressSound = SfxManager.SfxId.UiCancel;
        foot.AddChild(cancel);
        foot.AddChild(new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill });
        var go = UiKit.MakeButton(text, onPressed, ButtonVariant.Primary);
        go.Keys = "Enter";
        go.CustomMinimumSize = new Vector2(170, 46);
        foot.AddChild(go);
        Body.AddChild(foot);
        return go;
    }
}
