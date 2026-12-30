using System;
using System.Collections.Generic;
using StellarAllegiance.Net;

// The pilots we don't want to hear, until the game closes. By name, which is what a chat line carries.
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

    // Whether to leave this line out. A commander's orders always show.
    public static bool Mutes(ChatLine line) => line.Scope != 2 && Has(line.Name);
}
