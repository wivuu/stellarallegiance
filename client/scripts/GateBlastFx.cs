using Godot;

// A gate with a resonator in it (GateBlastMessage), at each of its mouths. The white star at the end of the throat
// throbs, slowly at first, then further and faster until the blast, and lights up the streams of the whirlpool with it.
// Then that is blown outwards as a shockwave (AlephView.Wave) round a black hole, which bursts open and dissolves, and
// a new whirlpool grows out of the star. AlephRenderer parents this to the gate, so it shows and hides with it, and it
// removes itself when the gate is whole again.
public partial class GateBlast : Node3D
{
    private const float Fuse = 15f; // seconds over which the throbbing builds up
    private const float WaveTime = 1.3f; // seconds the shockwave takes to the edge of the blast radius
    private const float BendTime = 1.1f; // and until the view is straight again
    private const float HoleTime = 0.65f; // seconds in which the black hole bursts open and dissolves
    private const float RegrowFrom = 0.5f;
    private const float RegrowTime = 1.2f;

    private AlephView _gate = null!;
    private AlephView.Wave? _wave;
    private float? _left; // seconds to the blast, null when none is coming
    private float _beat;
    private float _age; // seconds since the blast
    private float _radius;

    // Whole seconds until it goes off, -1 when nothing is in the gate.
    public int BlastIn => _left is { } left ? Mathf.Max(0, Mathf.CeilToInt(left)) : -1;

    // The server's once-a-second countdown; it is counted down here in between. A gate can hold two at once:
    // show the first.
    public void Count(float secondsLeft)
    {
        if (_left is not { } left || secondsLeft < left + 1.5f)
            _left = secondsLeft;
    }

    public void GoOff(float radius)
    {
        _left = null;
        _beat = 0f;
        _age = 0f;
        _radius = radius;
        _wave?.QueueFree();
        AddChild(_wave = _gate.MakeWave());
        Advance();
    }

    public override void _EnterTree() => _gate = GetParent<AlephView>();

    public override void _Process(double delta)
    {
        _age += (float)delta;
        if (_left is { } left)
        {
            _left = left -= (float)delta;
            // From a beat every three seconds or so to nearly two a second. Never more than three: a big light
            // flashing faster than that can harm.
            _beat += (float)delta * 0.3f * Mathf.Pow(6f, Built(left));
            if (left < -3f)
                _left = null; // the blast never came: the match ended first
        }
        Advance();
    }

    private static float Built(float left) => 1f - Mathf.Clamp(left / Fuse, 0f, 1f);

    private void Advance()
    {
        float star = 1f,
            glow = 1f,
            grown = 1f,
            lit = 0f;
        if (_left is { } left)
        {
            // Swells quickly, sinks back slowly, a little below its own size.
            float built = Built(left);
            float beat = Mathf.PosMod(_beat, 1f);
            float pulse = beat < 0.35f ? Mathf.SmoothStep(0f, 0.35f, beat) : 1f - Mathf.SmoothStep(0.35f, 1f, beat);
            star = Mathf.Lerp(0.7f + 2f * built, 6f + 15f * built, pulse);
            glow = Mathf.Lerp(0.8f, 1.4f + 0.8f * built, pulse);
            lit = pulse * (0.4f + 0.6f * built);
        }
        if (_wave != null)
        {
            float t = Mathf.Min(_age / WaveTime, 1f);
            // It never stands still: it spreads all the time, and thins out as it does.
            float burst = Mathf.Min(_age / HoleTime, 1f);
            float spread = 1f - Mathf.Pow(1f - burst, 2f);
            float hole = burst < 1f ? (85f + 0.07f * _radius) * spread : 0f;
            float bend = Mathf.Clamp(1f - _age / BendTime, 0f, 1f);
            _wave.Set(
                _radius * (1f - Mathf.Pow(1f - t, 2.2f)),
                t,
                bend * bend * (3f - 2f * bend),
                hole,
                1f - Mathf.SmoothStep(0.25f, 1f, burst),
                1f - spread,
                _age
            );
            grown = 1f - Mathf.Pow(1f - Mathf.Clamp((_age - RegrowFrom) / RegrowTime, 0f, 1f), 3f); // springs open, then settles
            // The black hole swallows the star; it flares up where that was, and burns brighter until the whirlpool is back.
            float flare = Mathf.Exp(-3.5f * Mathf.Abs(_age - RegrowFrom));
            star = Mathf.Max(star, 1f + 1.4f * (1f - grown) + 3f * flare);
            glow = Mathf.Max(glow, 1f + 0.8f * (1f - grown) + 1.5f * flare);
            lit = 0.8f * (1f - grown);
            if (_age >= RegrowFrom + RegrowTime)
            {
                _wave.QueueFree();
                _wave = null;
            }
        }
        if (_wave != null && _age < RegrowFrom)
            star *= Mathf.Max(1f - _age / 0.2f, Mathf.SmoothStep(RegrowFrom - 0.2f, RegrowFrom, _age));
        _gate.Show(grown, star, glow, lit);
        if (_left is null && _wave is null)
            QueueFree();
    }
}
