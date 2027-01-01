using Godot;
using StellarAllegiance.Ui;

// What a station sounds like from outside, after Allegiance's ILStationExternalSound: a deep hum, and now and then a burst
// of radio static or a clank. A child of the station; gone when the station is.
public partial class StationSounds : Node3D
{
    private const float Near = 120f;
    private const double HalfLife = 5; // seconds in which there is an even chance to hear something
    private const float NowAndThenDb = -7f;
    private const float ClankShare = 0.3f / 2.3f;

    private double _next = Wait();

    public override void _Ready() => AddChild(WorldLoop.Of(SfxManager.SfxId.ShipExterior, Near, pitch: 0.5f));

    public override void _Process(double delta)
    {
        if (!IsVisibleInTree() || Lobby.Active || ShipLoadout.Active)
            return;
        _next -= delta;
        if (_next > 0)
            return;
        _next = Wait();
        SfxManager.Instance?.PlayAt(
            GD.Randf() < ClankShare ? SfxManager.SfxId.StationClank : SfxManager.SfxId.StationStatic,
            GlobalPosition,
            volumeDb: NowAndThenDb
        );
    }

    // Not while the last one still plays.
    private static double Wait() => 2.5 + HalfLife * -Mathf.Log(1f - GD.Randf() * 0.99f) / Mathf.Log(2f);
}
