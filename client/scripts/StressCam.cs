using Godot;

// The camera of a performance run (--stress-cam): it looks at the middle of all ships on screen, or of the stations when
// there are none, from close enough to have the fight around it. Without it a scripted pilot mostly looks away
// from what is being measured. Our own ship hangs still, and nothing holds the frame rate back.
public static class StressCam
{
    public static bool Enabled { get; private set; }
    public static bool OpenMap { get; set; } // --stress-map: show the command map as soon as the crowd is there

    private static Vector3 _middle;
    private static float _distance;

    public static void Enable()
    {
        Enabled = true;
        Engine.MaxFps = 0;
        DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Disabled);
    }

    // False while there is nothing to look at.
    public static bool Pose(WorldRenderer world, double delta, out Transform3D pose)
    {
        pose = Transform3D.Identity;
        var sum = Vector3.Zero;
        float squares = 0f;
        int count = 0;
        foreach (var node in world.Ships.Nodes.Values)
            if (node is RemoteShip)
                Add(node);
        if (OpenMap && count > 4)
        {
            OpenMap = false;
            SectorOverview.RequestOpen();
        }
        if (count == 0)
            foreach (var node in world.Bases.Nodes.Values)
                Add(node);
        if (count == 0)
            return false;
        var middle = sum / count;
        float spread = Mathf.Sqrt(Mathf.Max(0f, squares / count - middle.LengthSquared()));
        float distance = spread + 50f;
        float ease = _distance == 0f ? 1f : 1f - Mathf.Exp(-(float)delta);
        _middle = _middle.Lerp(middle, ease);
        _distance = Mathf.Lerp(_distance, distance, ease);
        pose = new Transform3D(Basis.Identity, _middle + new Vector3(0.75f, 0.35f, 0.56f) * _distance).LookingAt(_middle);
        return true;

        void Add(Node3D node)
        {
            if (!node.Visible)
                return;
            var at = node.GlobalPosition;
            sum += at;
            squares += at.LengthSquared();
            count++;
        }
    }
}
