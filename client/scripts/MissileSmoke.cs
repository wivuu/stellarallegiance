using System;
using Godot;

// The smoke behind every missile in view, drawn in one go. It looks like the smoke of a ship's booster (EngineGlow),
// but a mote is written once, when it leaves the missile, and the shader flies it from there: an emitter for each
// missile took a tenth of the frame in a fight of a hundred ships.
public partial class MissileSmoke : MultiMeshInstance3D
{
    private const int Capacity = 16384; // 84 for each missile; past it the oldest go early

    private static readonly StringName NowParam = "now";

    private readonly MultiMesh _motes = new()
    {
        Mesh = new QuadMesh { Size = Vector2.One * 2f }, // corners at ±1; the shader places them
        TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
        UseColors = true,
        InstanceCount = Capacity,
        VisibleInstanceCount = 0,
        CustomAabb = new Aabb(Vector3.One * -1e5f, Vector3.One * 2e5f), // anywhere in the sector
    };
    private int _next;
    private float _now; // seconds; starts over whenever the last mote is gone, to stay precise
    private float _lastDies;

    public MissileSmoke()
    {
        Name = "MissileSmoke";
        EngineGlow.WarmShaders();
        Multimesh = _motes;
        MaterialOverride = EngineGlow.MissileSmokeLook;
        CastShadow = ShadowCastingSetting.Off;
        SortingOffset = -1e5f; // it has one place in the drawing order: first, so that no fire is behind it
        ProcessPriority = -1; // the clock goes on before the missiles add to it
        Visible = false;
    }

    // One frame of a missile's exhaust. `nozzle` is where it is now; it got there at `velocity`. `due` keeps the time
    // left over until its next mote.
    public void Trail(Vector3 nozzle, Vector3 velocity, float radius, float lifetime, Color tint, float dt, ref float due)
    {
        float gap = lifetime / EngineGlow.MotesPerNozzle;
        Vector3 backward = -velocity.Normalized();
        Vector3 side = backward.Cross(Mathf.Abs(backward.Y) < 0.99f ? Vector3.Up : Vector3.Right).Normalized();
        Vector3 up = backward.Cross(side);
        for (due += Mathf.Min(dt, 0.1f); due >= gap; due -= gap)
        {
            // `due - gap` is how long before this frame the mote left: put it where the missile was then, so motes are
            // evenly spaced at any frame rate.
            float age = due - gap;
            float angle = Random.Shared.NextSingle() * Mathf.Tau;
            Vector3 outward = (side * Mathf.Cos(angle) + up * Mathf.Sin(angle)) * radius;
            Vector3 drift = backward * EngineGlow.SmokeSpeed + outward * EngineGlow.SmokeSpread * Random.Shared.NextSingle();
            Vector3 streak = (drift - velocity) * gap;
            Vector3 at = nozzle - velocity * age + outward * 0.3f * Random.Shared.NextSingle() + streak * 0.7f;
            // Not a real transform: the columns carry what the shader needs to fly the mote.
            var made = new Vector3(_now - age, lifetime, radius);
            _motes.SetInstanceTransform(_next, new Transform3D(new Basis(drift, streak, made), at));
            _motes.SetInstanceColor(_next, tint);
            _next = (_next + 1) % Capacity;
            if (_motes.VisibleInstanceCount < Capacity)
                _motes.VisibleInstanceCount = _next == 0 ? Capacity : Mathf.Max(_next, _motes.VisibleInstanceCount);
        }
        _lastDies = Mathf.Max(_lastDies, _now + lifetime);
        Visible = true;
    }

    // Drop every mote in the air: the view has gone to another sector, which has the same coordinates.
    public void Clear()
    {
        _motes.VisibleInstanceCount = 0;
        _next = 0;
        _now = _lastDies = 0f;
        Visible = false;
    }

    public override void _Process(double delta)
    {
        if (!Visible)
            return;
        _now += (float)delta;
        if (_now >= _lastDies)
            Clear();
        else
            EngineGlow.MissileSmokeLook.SetShaderParameter(NowParam, _now);
    }
}
