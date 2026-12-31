using System.Collections.Generic;
using Godot;

// Ghostly team-coloured ribbon trailing each ship (.PLAN "more fx"). Reinforces
// friend/foe at a glance and gives motion a sense of flow: a translucent ribbon in
// the team hue traces the ship's recent flight path and fades out after a short time.
//
// Each frame we sample the ship's world position into a short buffer; TrailField draws the ribbon through the samples,
// with every other ship's. It is a mesh node without a mesh so that a cloak or a quiet exit can fade it like the rest of
// the ship (Transparency).
public partial class TeamTrail : MeshInstance3D
{
    // How long a sample lingers before it's dropped — the ribbon's lifetime. Short, per
    // the brief; still a clearly visible streak at flight speeds.
    private const double TrailSeconds = 1;
    private const float MinSampleDist = 0.8f; // don't pile up samples while ~stationary
    private const float WarpDist = 200f; // a jump this big is a warp: reset, don't draw a streak across sectors
    private const int MaxSamples = 64;
    private const double SmoothTau = 0.14; // s — low-pass the anchor so tiny control wiggles don't show in the spine

    // Set by WorldRenderer before AddChild. The team hue and the ribbon's half-width.
    public Color TeamColor = new(0.6f, 0.8f, 1f);
    public float Width = 0.4f;

    private struct Sample
    {
        public Vector3 Pos;
        public double Time;
    }

    private readonly List<Sample> _samples = new();
    private Vector3 _smoothPos; // low-passed anchor we actually sample from
    private bool _hasSmooth;
    private double _now; // seconds since it was made
    private TrailField? _field;

    public override void _ExitTree() => _field = null;

    public override void _Process(double delta)
    {
        var t0 = PerfBuckets.Now();
        double now = _now += delta;
        Vector3 raw = GlobalPosition; // rear anchor: ShipModelLoader offsets this node behind the hull

        // Low-pass the anchor before sampling: an exponential lag toward the raw position
        // damps the constant attitude jitter from tiny control adjustments, so the ribbon
        // traces the ship's overall flow instead of mirroring every twitch.
        if (!_hasSmooth)
        {
            _smoothPos = raw;
            _hasSmooth = true;
        }
        else if (raw.DistanceTo(_smoothPos) > WarpDist)
        {
            _smoothPos = raw; // warp/respawn — snap the anchor and start a fresh ribbon
            _samples.Clear();
        }
        else
        {
            float k = 1f - Mathf.Exp(-(float)delta / (float)SmoothTau);
            _smoothPos = _smoothPos.Lerp(raw, k);
        }
        Vector3 pos = _smoothPos;

        // Record a new sample once we've moved far enough (keeps the spine clean at rest).
        if (_samples.Count == 0 || pos.DistanceTo(_samples[^1].Pos) > MinSampleDist)
            _samples.Add(new Sample { Pos = pos, Time = now });

        // Age out the tail (samples are in insertion/time order, so expired ones are at the front).
        int cutoff = 0;
        while (cutoff < _samples.Count && now - _samples[cutoff].Time > TrailSeconds)
            cutoff++;
        if (cutoff > 0)
            _samples.RemoveRange(0, cutoff);
        if (_samples.Count > MaxSamples)
            _samples.RemoveRange(0, _samples.Count - MaxSamples);

        if (_samples.Count > 1 && IsVisibleInTree())
            Show(now);
        PerfBuckets.Add(PerfBuckets.Trail, t0);
    }

    private void Show(double now)
    {
        if (!IsInstanceValid(_field))
            _field = TrailField.For(this);
        var color = new Color(TeamColor, 1f - Transparency);
        int last = _samples.Count - 1;
        Vector3 along = Along(last);
        for (int i = last; i > 0; i--)
        {
            Vector3 before = Along(i - 1);
            _field!.Put(_samples[i].Pos, _samples[i - 1].Pos, along, before, Age(i), Age(i - 1), color, Width);
            along = before;
        }

        float Age(int i) => (float)((now - _samples[i].Time) / TrailSeconds);

        // Tangent along the path (forward difference at the ends).
        Vector3 Along(int i)
        {
            Vector3 way = _samples[Mathf.Min(i + 1, last)].Pos - _samples[Mathf.Max(i - 1, 0)].Pos;
            return way.LengthSquared() < 1e-6f ? Vector3.Forward : way.Normalized();
        }
    }
}
