namespace StellarAllegiance.Shared;

// Who hears a line or a quick call (ChatMessage.Scope, ChatRelayMessage.Scope, QuickCallMessage.Scope).
public static class ChatScope
{
    public const byte All = 0;
    public const byte Team = 1;
    public const byte Order = 2; // a commander's order, read out to the side; only the server sends it
    public const byte Wing = 3;
    public const byte Whisper = 4; // one pilot, on any side

    public const int MaxText = 240;

    // What a pilot may send. Anything else would let a modified client speak as the commander.
    public static bool FromPilot(byte scope) => scope is All or Team or Wing or Whisper;
}

// A side's pilots can split into wings, each with its own chat. The names are Allegiance's (c_pszWingName).
public static class Wings
{
    public const byte None = 0xFF; // where every pilot starts

    public static readonly string[] Names =
    [
        "Command",
        "Attack",
        "Defend",
        "Escort",
        "Search",
        "Alpha",
        "Bravo",
        "Charlie",
        "Delta",
        "Echo",
    ];

    public static bool Valid(byte wing) => wing < Names.Length || wing == None;

    public static string NameOf(byte wing) => wing < Names.Length ? Names[wing] : "No wing";

    // By name or the start of one; "none" leaves the wing.
    public static byte? Find(string name)
    {
        if (name.Length == 0)
            return null;
        if (name.Equals("none", StringComparison.OrdinalIgnoreCase))
            return None;
        int at = Array.FindIndex(Names, n => n.StartsWith(name, StringComparison.OrdinalIgnoreCase));
        return at < 0 ? null : (byte)at;
    }
}
