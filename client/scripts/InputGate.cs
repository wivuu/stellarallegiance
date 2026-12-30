using Godot;
using StellarAllegiance.Ui;

// Shared cross-overlay "inputFree" idiom: true only when no full-screen/modal overlay owns the
// keyboard/mouse (chat capture, the F3 sector overview, the hangar, Esc menu, or Settings) and the
// match is still being played (WorldRenderer.MatchOver: once it ends, the post-match board and the
// lobby own the screen while the server sweeps the finished match away). CameraRig, ZoomView, Hud, the
// turret gunner and the cloak key all gate on this one predicate — single-sourced here so the flag
// set can't drift between the sites.
public static class InputGate
{
    // Whether a text field has the keyboard, so that a letter is a letter.
    public static bool Typing(Node node) => node.GetViewport().GuiGetFocusOwner() is LineEdit;

    public static bool FlightInputFree => TargetInputFree && !SectorOverview.Active;

    // The target keys also work over the F3 map.
    public static bool TargetInputFree =>
        !Chat.Capturing && !ShipLoadout.Active && !EscapeMenu.Active && !SettingsDialog.Active && !WorldRenderer.MatchOver;
}
