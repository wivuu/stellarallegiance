using Godot;
using StellarAllegiance.Ui;

// A sound that goes on at one place in the world, such as a gate's hum. It plays while its parent is in view and near
// enough to be heard, and not while a menu covers the world.
public partial class WorldLoop : AudioStreamPlayer3D
{
    private bool _ended;

    // `near` = how far away it is still at full volume.
    public static WorldLoop Of(SfxManager.SfxId sound, float near, string bus = "Ambient", float pitch = 1f) =>
        new()
        {
            Name = "WorldLoop",
            Stream = SfxManager.Instance?.GetStream(sound),
            Bus = bus,
            UnitSize = near,
            MaxDistance = near * 12f,
            PitchScale = pitch,
        };

    // Fade out and stay silent.
    public void End()
    {
        if (_ended)
            return;
        _ended = true;
        CreateTween().TweenProperty(this, "volume_db", -60f, 1.5f);
    }

    public override void _Process(double delta)
    {
        bool heard =
            GetViewport().GetCamera3D() is { } ear
            && !(_ended && VolumeDb <= -60f)
            && IsVisibleInTree()
            && !Lobby.Active
            && !ShipLoadout.Active
            && ear.GlobalPosition.DistanceSquaredTo(GlobalPosition) < MaxDistance * MaxDistance;
        if (heard && !Playing && Stream is not null)
            Play(GD.Randf() * (float)Stream.GetLength()); // not all in step
        else if (!heard && Playing)
            Stop();
    }
}
