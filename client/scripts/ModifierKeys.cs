using Godot;

// Keeps InputBindings told which of Ctrl, Shift and Alt are down, before the key pressed with them comes in.
public sealed partial class ModifierKeys : Node
{
    public override void _Ready() => ProcessMode = ProcessModeEnum.Always;

    public override void _Input(InputEvent @event)
    {
        if (@event is InputEventKey)
            Tell();
    }

    // Switching to another window lets go of them without an event.
    public override void _Process(double delta) => Tell();

    private static void Tell() =>
        InputBindings.Hold(
            (Input.IsKeyPressed(Key.Ctrl) ? KeyModifierMask.MaskCtrl : 0)
                | (Input.IsKeyPressed(Key.Shift) ? KeyModifierMask.MaskShift : 0)
                | (Input.IsKeyPressed(Key.Alt) ? KeyModifierMask.MaskAlt : 0)
        );
}
