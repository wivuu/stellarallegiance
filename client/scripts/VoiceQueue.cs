using System.Collections.Generic;

// Spoken lines wait their turn here, so that one speaker never talks over itself. As in Allegiance, a line already being
// said or waiting isn't taken again, and one that waited too long is old news and dropped. Pure (no Godot): Voice plays
// what comes out, and tests/VoiceTest drives it.
public sealed class VoiceQueue
{
    public const double KeepSec = 10.0;

    private readonly List<(string Line, double Until, bool Urgent)> _waiting = [];
    private string? _saying;

    // An urgent line goes ahead of those that aren't.
    public void Add(string line, double now, bool urgent = false)
    {
        if (line == _saying || _waiting.Exists(w => w.Line == line))
            return;
        int at = urgent ? _waiting.FindIndex(w => !w.Urgent) : -1;
        _waiting.Insert(at < 0 ? _waiting.Count : at, (line, now + KeepSec, urgent));
    }

    // The last line is over: what to say now, or null.
    public string? Next(double now)
    {
        _saying = null;
        while (_saying is null && _waiting.Count > 0)
        {
            var (line, until, _) = _waiting[0];
            _waiting.RemoveAt(0);
            if (now <= until)
                _saying = line;
        }
        return _saying;
    }
}
