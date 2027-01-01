using System;
using System.Collections.Generic;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;
using StellarAllegiance.Ui;

// Whom we don't want to hear: pilots, until the game closes (by name, which is what a chat line carries), and with a
// setting everybody who isn't on our side.
public static class ChatMutes
{
    private static readonly HashSet<string> Names = new(StringComparer.OrdinalIgnoreCase);

    public static event Action? Changed;

    public static bool Has(string name) => Names.Contains(name);

    public static void Set(string name, bool muted)
    {
        if (muted ? Names.Add(name) : Names.Remove(name))
            Changed?.Invoke();
    }

    public static IReadOnlyCollection<string> All => Names;

    // Whether to leave this line out. A commander's orders, the server's own lines and what we whispered always show.
    public static bool Mutes(ChatLine line, int myTeam) =>
        line.Scope != ChatScope.Order
        && !line.Sent
        && !ChatFormat.FromServer(line)
        && (Has(line.Name) || (UserPrefs.ChatTeamOnly && line.FromTeam != myTeam));
}
