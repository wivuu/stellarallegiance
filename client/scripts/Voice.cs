using System.Collections.Generic;
using Godot;

// The spoken lines (VoiceLines), on a bus of their own: the ship's computer, which also has the news of our side, and
// the pilots' quick calls on the radio. As in Allegiance each has its own queue, so a call can sound during an alert. The
// countdown to a ripcord and the announcements in a station wait for nobody.
// A child of SfxManager.
public partial class Voice : Node
{
    private const string Bus = "Voice";
    private const float QuietDb = -7f; // Allegiance mixed all but the ship's own warnings and the radio that much lower

    private const int Announcements = 13; // voice_hangar_1 and so on
    private const double AnnouncementHalfLife = 10; // seconds in which there is an even chance of one

    private static Voice? _instance;

    private sealed class Speaker(AudioStreamPlayer player)
    {
        public readonly AudioStreamPlayer Player = player;
        public readonly VoiceQueue Queue = new();
    }

    private Speaker _computer = null!,
        _radio = null!;
    private AudioStreamPlayer _count = null!,
        _station = null!;
    private double _nextAnnouncement;
    private int _lastAnnouncement;
    private readonly Dictionary<string, AudioStream?> _streams = new(); // null = there is no such recording

    public override void _EnterTree() => _instance = this;

    public override void _ExitTree()
    {
        if (_instance == this)
            _instance = null;
    }

    public override void _Ready()
    {
        _computer = Add();
        _radio = Add();
        _count = NewPlayer(QuietDb);
        _station = NewPlayer(QuietDb);

        Speaker Add() => new(NewPlayer(0f));

        AudioStreamPlayer NewPlayer(float db)
        {
            var player = new AudioStreamPlayer { Bus = Bus, VolumeDb = db };
            AddChild(player);
            return player;
        }
    }

    // About our own ship: goes ahead of the news.
    public static void Ship(string line) => _instance?.Say(_instance._computer, "ship_" + line, urgent: true);

    // Everything else it says, by the line's whole name.
    public static void News(string line) => _instance?.Say(_instance._computer, line, urgent: line.StartsWith("ship_"));

    // The seconds left, from ten down: each at once, over everything else.
    public static void Count(int seconds)
    {
        if (_instance is not { } voice || voice.StreamOf($"ship_countdown_{seconds}") is not { } stream)
            return;
        voice._count.Stream = stream;
        voice._count.Play();
    }

    // While we are in a station its loudspeakers are heard now and then.
    public static void InHangar(bool inside)
    {
        if (_instance is not { } voice)
            return;
        voice._nextAnnouncement = inside ? Now + Wait() : 0;
        if (!inside)
            voice._station.Stop();
    }

    private static double Wait() => AnnouncementHalfLife * -Mathf.Log(1f - GD.Randf() * 0.99f) / Mathf.Log(2f);

    private void Announce()
    {
        if (_nextAnnouncement == 0 || Now < _nextAnnouncement || _station.Playing)
            return;
        _nextAnnouncement = Now + Wait();
        int pick = GD.RandRange(1, Announcements - 1); // any but the last one
        if (pick >= _lastAnnouncement)
            pick++;
        _lastAnnouncement = pick;
        _station.Stream = StreamOf($"hangar_{pick}");
        _station.Play();
    }

    // False = nobody will hear it: there is no such line, or the voices are turned off.
    public static bool Radio(string? line) =>
        line is not null && _instance is { } voice && voice.Say(voice._radio, line) && UserPrefs.GetBusVolume(Bus) > 0f;

    private bool Say(Speaker who, string line, bool urgent = false)
    {
        if (StreamOf(line) is null)
            return false;
        who.Queue.Add(line, Now, urgent);
        return true;
    }

    // Loaded when first needed: a match uses a handful of them.
    private AudioStream? StreamOf(string line)
    {
        if (!_streams.TryGetValue(line, out var stream))
        {
            string path = $"res://assets/audio/voice_{line}.ogg";
            _streams[line] = stream = ResourceLoader.Exists(path) ? ResourceLoader.Load<AudioStream>(path) : null;
        }
        return stream;
    }

    private static double Now => Time.GetTicksMsec() / 1000.0;

    public override void _Process(double delta)
    {
        Speak(_computer);
        Speak(_radio);
        Announce();
    }

    private void Speak(Speaker who)
    {
        if (who.Player.Playing || who.Queue.Next(Now) is not { } line)
            return;
        who.Player.Stream = StreamOf(line);
        who.Player.VolumeDb = line.StartsWith("alert_") || line.StartsWith("drone_") ? QuietDb : 0f;
        who.Player.Play();
    }
}
