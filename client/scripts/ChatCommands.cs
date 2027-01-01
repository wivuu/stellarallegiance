using System;
using System.Collections.Generic;
using System.Linq;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;

// One way to go on with a line that starts with "/": what the line becomes, what the list shows for it, and what it does.
public readonly record struct ChatSuggestion(string Fill, string Label, string What);

// The slash commands, for the chat in flight and the lobby's. A few are answered here; the server carries out the rest and
// answers in the chat (ClientHub.HandleCommand).
public sealed class ChatCommands(GameNetClient net, WorldRenderer world, ConnectionManager cm)
{
    private enum For : byte
    {
        Everyone,
        Sided, // pilots who picked a side
        Host,
    }

    private readonly record struct Command(string Name, string Args, string What, For For = For.Everyone);

    private static readonly Command[] All =
    [
        new("/help", "", "this list"),
        new("/r", "text", "answer the last whisper"),
        new("/wing", "name|none", "join a wing of your team, or leave it", For.Sided),
        new("/commander", "[name]", "who commands your team, or hand command over", For.Sided),
        new("/mutiny", "", "call a vote to make you the commander", For.Sided),
        new("/resign", "", "call a vote to give up the match", For.Sided),
        new("/money", "", "your own credits and your team's", For.Sided),
        new("/score", "", "every team's score"),
        new("/team", "", "which team you're on"),
        new("/server", "", "server address and connection"),
        new("/pigs", "on|off", "AI drones, for everyone on the server"),
        new("/aicommanders", "on|off", "let the AI command every team (needs /pigs on)", For.Host),
        new("/conquest", "51..100|off", "share of all major stations that wins the match", For.Host),
    ];

    // Ways to go on with the line, best first. None when it is complete, or no command of this pilot's starts like it.
    public IReadOnlyList<ChatSuggestion> Suggest(string line)
    {
        if (!line.StartsWith('/'))
            return [];
        int space = line.IndexOf(' ');
        var all = space < 0 ? All.Where(MayUse).Select(Whole) : Arguments(line[..space].ToLowerInvariant());
        var fits = all.Where(s => s.Fill.StartsWith(line, StringComparison.OrdinalIgnoreCase)).ToList();
        return fits.Any(s => s.Fill.Equals(line, StringComparison.OrdinalIgnoreCase)) ? [] : fits;

        static ChatSuggestion Whole(Command c) =>
            c.Args.Length == 0 ? new(c.Name, c.Name, c.What) : new($"{c.Name} ", $"{c.Name} {c.Args}", c.What);
    }

    private bool MayUse(Command c) =>
        c.For switch
        {
            For.Sided => net.MyTeam < net.TeamCount,
            For.Host => net.IsHost,
            _ => true,
        };

    private IEnumerable<ChatSuggestion> Arguments(string command)
    {
        return command switch
        {
            "/wing" =>
            [
                .. Wings.Names.Select(n =>
                    With(n, $"{net.LobbyPlayers.Count(p => Mate(p) && Wings.NameOf(p.Wing) == n)} in it")
                ),
                With("none", "leave your wing"),
            ],
            "/pigs" => Switch(net.Rules.Drones),
            "/aicommanders" => Switch(net.Rules.AiCommanders),
            "/conquest" =>
            [
                With("60", "percent of all major stations"),
                With("80", "percent of all major stations"),
                With("100", "every major station"),
                With("off", "no win by conquest"),
            ],
            "/commander" when net.IsCommander =>
            [
                .. net
                    .LobbyPlayers.Where(p => Mate(p) && p.Id != net.LocalClientId)
                    .Select(p => With(p.Name, "hand command over")),
            ],
            _ => [],
        };

        ChatSuggestion With(string argument, string what) => new($"{command} {argument}", argument, what);

        ChatSuggestion[] Switch(bool on) => [With("on", on ? "as it is now" : ""), With("off", on ? "" : "as it is now")];

        bool Mate(LobbyPlayer p) => p.Team == net.MyTeam;
    }

    // Carries the line out. What to tell the pilot, or null when the server answers.
    public string? Run(string line, byte scope)
    {
        string name = line.Split(' ', 2)[0].ToLowerInvariant();
        switch (name)
        {
            case "/help":
                return "Commands:\n  @name text: whisper to one pilot (Tab fills in the name)"
                    + string.Concat(
                        All.Select(c =>
                            $"\n  {c.Name}{(c.Args.Length > 0 ? " " : "")}{c.Args}: {c.What}{(c.For == For.Host ? " (host only)" : "")}"
                        )
                    );
            case "/r":
                return ChatEntry.Send(net, line, scope);
            case "/money" or "/credits":
                return $"Credits: {world.TeamState.Purse.Balance} of your own, {world.TeamState.Credits(net.MyTeam)} of the team";
            case "/score":
                return "Score: "
                    + string.Join(
                        ", ",
                        Enumerable
                            .Range(0, net.TeamCount)
                            .Select(t => $"{net.TeamNameOf((byte)t)} {world.TeamState.Score((byte)t)}")
                    );
            case "/team":
                return net.MyTeam < net.TeamCount ? $"You are with {net.TeamNameOf(net.MyTeam)}." : "You have no side yet.";
            case "/server":
                return $"Server: {(cm.ServerUrl.Length > 0 ? cm.ServerUrl : "—")}  ·  {cm.State}  ·  protocol v{GameNetClient.ProtocolVersion}  ·  phase {world.Phase}";
        }
        if (!All.Any(c => c.Name == name))
            return $"Unknown command '{name}'. Type /help.";
        net.SendChat(line, ChatScope.All); // the server takes it out of the chat, whatever the scope
        return null;
    }
}
