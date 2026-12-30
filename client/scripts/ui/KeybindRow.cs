using System;
using System.Linq;
using Godot;

namespace StellarAllegiance.Ui;

// One control and its keys, in the settings' key list. A click on the keys makes the row listen ("Press a key"): the
// settings screen then hands the next input to InputBindings.Rebind.
public partial class KeybindRow : MarginContainer
{
    private readonly FlatButton _keys = UiKit.MakeButton("", null);
    private bool _listening;

    public InputBindings.Action Action { get; }

    public KeybindRow(InputBindings.Action action, Action<KeybindRow>? onPicked)
    {
        Action = action;
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
        AddThemeConstantOverride("margin_left", ListRow.Side);
        CustomMinimumSize = new Vector2(0, 42);

        var line = new HBoxContainer();
        line.AddThemeConstantOverride("separation", 6);
        var name = UiKit.MakeLabel(action.Display, UiKit.TextStyle.Data);
        name.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        name.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        line.AddChild(name);
        _keys.TextSize = DesignTokens.DataSize;
        _keys.Pressed += () => onPicked?.Invoke(this);
        line.AddChild(_keys);
        AddChild(line);
        Refresh();
    }

    public void Listen(bool on)
    {
        _listening = on;
        _keys.Selected = on;
        Refresh();
    }

    public void Refresh()
    {
        _keys.Text = _listening ? "Press a key" : InputBindings.Describe(Action.Id);
        _keys.TooltipText = $"Change the key for: {Action.Display}";
    }

    // What the search finds: a control by its name or its group, or by a key it is on. One letter only means a key.
    public bool Matches(string search) =>
        search.Length == 0
        || InputBindings.Labels(Action.Id).Any(k => k.Equals(search, StringComparison.OrdinalIgnoreCase))
        || (
            search.Length > 1
            && $"{Action.Cat} {Action.Display} {InputBindings.Describe(Action.Id)}".Contains(
                search,
                StringComparison.OrdinalIgnoreCase
            )
        );

    public override void _Draw() => DrawRect(new Rect2(0, 0, Size.X, 1), DesignTokens.BorderLo);
}
