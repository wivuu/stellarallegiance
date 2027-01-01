using System;
using System.Collections.Generic;
using System.Linq;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;

// What a typed chat line means, in flight and in the lobby: `@name text` whispers to that pilot and `/r text` answers
// the last whisper. Anything else goes to whoever the chat is set to.
public static class ChatEntry
{
    // Who the name in the line stands for, when it was picked and not typed: names needn't be unique.
    private static (string Start, int Id)? _picked;

    // The start of a whisper to this pilot.
    public static string To(int id, string name)
    {
        _picked = ($"@{name} ", id);
        return _picked.Value.Start;
    }

    // Sends it. What to tell the pilot when it can't be sent, or null.
    public static string? Send(GameNetClient net, string text, byte scope)
    {
        text = text.Trim();
        if (
            text.StartsWith("/r ", StringComparison.OrdinalIgnoreCase)
            || text.Equals("/r", StringComparison.OrdinalIgnoreCase)
        )
        {
            if (net.Link.LastWhisperer is not int last)
                return "Nobody has whispered to you.";
            Whisper(last, text[2..]);
            return null;
        }
        if (!text.StartsWith('@'))
        {
            if (text.Length > 0)
                net.SendChat(text, scope);
            return null;
        }
        if (Addressee(Others(net), text) is not var (pilot, rest))
            return "No pilot by that name. Tab after @ fills one in.";
        Whisper(pilot.Id, rest);
        return null;

        void Whisper(int to, string said)
        {
            if (said.Trim() is { Length: > 0 } words)
                net.SendChat(words, ChatScope.Whisper, to);
        }
    }

    // The line with the name after its @ filled in, or null when none fits. `again` = it stands there from the last
    // Tab, and the next pilot is wanted.
    public static string? Complete(GameNetClient net, string text, bool again)
    {
        var others = Others(net).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        if (others.Count == 0)
            return null;
        if (again && Addressee(others, text) is var (now, _))
            return Line(others[(others.FindIndex(p => p.Id == now.Id) + 1) % others.Count]);
        string typed = text.TrimStart()[1..];
        int at = others.FindIndex(p => p.Name.StartsWith(typed, StringComparison.OrdinalIgnoreCase));
        return at < 0 ? null : Line(others[at]);

        static string Line(LobbyPlayer p) => To(p.Id, p.Name);
    }

    private static IEnumerable<LobbyPlayer> Others(GameNetClient net) =>
        net.LobbyPlayers.Where(p => p.Id != net.LocalClientId);

    // Names have spaces in them, so it is the longest one the line starts with.
    private static (LobbyPlayer Pilot, string Words)? Addressee(IEnumerable<LobbyPlayer> pilots, string text)
    {
        text = text.TrimStart();
        if (_picked is var (start, id) && (text + " ").StartsWith(start, StringComparison.Ordinal))
            foreach (var p in pilots)
                if (p.Id == id)
                    return (p, text[Math.Min(start.Length, text.Length)..]);
        string line = text[1..];
        var fits = pilots
            .Where(p =>
                p.Name.Length > 0
                && line.StartsWith(p.Name, StringComparison.OrdinalIgnoreCase)
                && (line.Length == p.Name.Length || line[p.Name.Length] is ' ' or ':' or ',')
            )
            .OrderByDescending(p => p.Name.Length)
            .ToList();
        return fits.Count == 0 ? null : (fits[0], line[fits[0].Name.Length..].TrimStart(' ', ':', ','));
    }
}
