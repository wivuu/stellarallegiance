using SimServer.Content;
using StellarAllegiance.Shared.Lobby;

namespace SimServer.Net;

// Builders for the live per-team roster and the game (map, rules, match start) this server advertises
// to the public lobby's server browser. Pure shaping, no transport — LobbyRegistrar owns when/how these go over the wire. The
// lobby binds JSON case-insensitively, so these records serialize with default (PascalCase)
// options just fine.
public static class LobbyStatus
{
    // PlayerId (WP2.1): the public lobby's durable Player id once a join carried a verified join
    // token (public-lobby/CONTEXT.md "Player"); null for an Anonymous Join. Always null until
    // WP2.2 wires ClientHub.RosterSnapshot's playerIdOf — see LobbyEntry / Lobby.Snapshot.
    public sealed record RosterDto(string Name, int Team, bool Ready, bool Flying, Guid? PlayerId = null);

    // Sorted (Team, Name, Id) so equal lobby states always produce the same list — both the
    // registrar's change signature and the lobby's SequenceEqual dedup depend on stable order
    // (the underlying lobby dictionary iterates in no particular order).
    public static List<RosterDto> BuildRoster(List<LobbyEntry> snapshot) =>
        snapshot
            .OrderBy(e => e.Team)
            .ThenBy(e => e.Name, StringComparer.Ordinal)
            .ThenBy(e => e.Id)
            .Select(e => new RosterDto(Truncate(e.Name, 24), e.Team, e.Ready, e.HasShip, e.PlayerId))
            .ToList();

    // Compact change-detection key for WsSendLoop — cheaper to compare than the list itself.
    public static string RosterSignature(List<RosterDto> roster) =>
        string.Join("\u001f", roster.Select(r => $"{r.Team}:{r.Name}:{r.Ready}:{r.Flying}:{r.PlayerId}"));

    // What the browser's star chart and rules line show. Which side calls a sector home is public, like in
    // the in-game map list; where a base stands is not, so that never leaves the server.
    public static ListingGame BuildGame(
        string mapName,
        MapCatalogEntry? map,
        DateTimeOffset? startedAt,
        ListingRules rules,
        string[] teams
    )
    {
        if (map is null)
            return new ListingGame(mapName, StartedAt: startedAt, Rules: rules, Teams: teams);

        var index = new Dictionary<uint, int>(map.Sectors.Count);
        foreach (var sector in map.Sectors)
            index[sector.Id] = index.Count;
        return new ListingGame(
            map.Name,
            [
                .. map.Sectors.Select(s => new ListingSector(
                    s.Name,
                    s.Radius,
                    s.HasMapPos ? s.MapX : null,
                    s.HasMapPos ? s.MapY : null,
                    HomeOf(s),
                    (int)s.Asteroids,
                    s.Rocks,
                    MathF.Round(s.Dust, 2),
                    s.SunColor,
                    s.SkyColor,
                    s.DustColor,
                    s.Planet,
                    s.PlanetColor
                )),
            ],
            [
                .. map
                    .Links.Where(l => index.ContainsKey(l.A) && index.ContainsKey(l.B))
                    .SelectMany(l => new[] { index[l.A], index[l.B] }),
            ],
            startedAt,
            rules,
            teams
        );

        // One side's garrisons make a sector its home; a sector both sides start in is nobody's.
        static int? HomeOf(MapCatalogSector sector) =>
            sector.Bases.Select(b => (int)b.Team).Distinct().ToArray() is [var team] ? team : null;
    }

    static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
