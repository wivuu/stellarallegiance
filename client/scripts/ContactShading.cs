using Godot;

// The soft darkening where surfaces meet (Godot's SSAO), for the views that use it: on or off with the player's setting,
// also while the view is up. It costs 0.7 to 0.9 ms of GPU time per frame at 2560x1440 on an M2 Pro.
public static class ContactShading
{
    // From here until `view` leaves the tree. `view` is in the tree already.
    public static void Follow(Node view, Environment air)
    {
        Apply();
        UserPrefs.Changed += Apply;
        view.Connect(
            Node.SignalName.TreeExiting,
            Callable.From(() => UserPrefs.Changed -= Apply),
            (uint)GodotObject.ConnectFlags.OneShot
        );

        void Apply() => air.SsaoEnabled = UserPrefs.ContactShading;
    }
}
