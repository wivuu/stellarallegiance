using System.Collections.Generic;
using Godot;

// The spoken lines (VoiceLines), on a bus of their own: the ship's computer, which also has the news of our side, and
// the pilots' quick calls on the radio. As in Allegiance each has its own queue, so a call can sound during an alert.
// A child of SfxManager.
public partial class Voice : Node
{
    private const string Bus = "Voice";
    private const float AlertDb = -7f; // Allegiance mixed the news of the side that much below the ship's own warnings

    private static Voice? _instance;

    private sealed class Speaker(AudioStreamPlayer player)
    {
        public readonly AudioStreamPlayer Player = player;
        public readonly VoiceQueue Queue = new();
    }

    private Speaker _computer = null!,
        _radio = null!;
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

        Speaker Add()
        {
            var player = new AudioStreamPlayer { Bus = Bus };
            AddChild(player);
            return new Speaker(player);
        }
    }

    // About our own ship: goes ahead of the news.
    public static void Ship(string line) => _instance?.Say(_instance._computer, "ship_" + line, urgent: true);

    public static void News(string line) => _instance?.Say(_instance._computer, line);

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
    }

    private void Speak(Speaker who)
    {
        if (who.Player.Playing || who.Queue.Next(Now) is not { } line)
            return;
        who.Player.Stream = StreamOf(line);
        who.Player.VolumeDb = line.StartsWith("alert_") ? AlertDb : 0f;
        who.Player.Play();
    }
}
