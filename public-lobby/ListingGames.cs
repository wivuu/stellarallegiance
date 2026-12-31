using StellarAllegiance.Shared.Lobby;

namespace PublicLobby;

// What a server says about its game (map, rules, match start) goes out to every browser, so it is checked and
// capped here like the rest of a listing: a map is a few dozen sectors, never a payload.
public static class ListingGames
{
    const int MaxSectors = 48;
    const int MaxLinks = 128;
    const float MaxRadius = 100_000f;
    const float MaxPlace = 10f; // chart places run roughly -1..1
    public const int MaxTeams = 6; // the most sides a map may have

    public static ListingGame? Clean(ListingGame? game)
    {
        if (game is null)
            return null;

        // A chart with sectors missing would be a wrong chart: too large a map keeps only its name.
        var sectors = game.Sectors is { Length: > 0 and <= MaxSectors } given ? given.Select(Clean).ToArray() : null;
        return new ListingGame(
            InMemoryServerRegistry.CleanShortText(game.Map, 40),
            sectors,
            sectors is null ? null : CleanLinks(game.Links, sectors.Length),
            game.StartedAt,
            game.Rules is { } rules
                ? rules with
                {
                    Win = InMemoryServerRegistry.CleanShortText(rules.Win, 24),
                    Credits = Math.Clamp(rules.Credits, 0, 1_000_000),
                }
                : null,
            game.Teams is { Length: >= 2 and <= MaxTeams } teams
                ? [.. teams.Select(t => InMemoryServerRegistry.CleanShortText(t, 32) ?? "?")]
                : null
        );
    }

    static ListingSector Clean(ListingSector? sector) =>
        sector is null
            ? new ListingSector("?", 1f)
            : sector with
            {
                Name = InMemoryServerRegistry.CleanShortText(sector.Name, 32) ?? "?",
                Radius = Number(sector.Radius, 1f, MaxRadius),
                // Half a place is no place.
                X = sector is { X: { } x, Y: not null } ? Number(x, -MaxPlace, MaxPlace) : null,
                Y = sector is { X: not null, Y: { } y } ? Number(y, -MaxPlace, MaxPlace) : null,
                Home = sector.Home is >= 0 and < MaxTeams ? sector.Home : null,
                Asteroids = Math.Clamp(sector.Asteroids, 0, 255),
                Rocks = Math.Clamp(sector.Rocks, 0, 10_000),
                Dust = Number(sector.Dust, 0f, 1f),
                Sun = sector.Sun & 0xFFFFFF,
                Sky = sector.Sky & 0xFFFFFF,
                DustColor = sector.DustColor & 0xFFFFFF,
                Planet = Math.Clamp(sector.Planet, 0, 255),
                PlanetColor = sector.PlanetColor & 0xFFFFFF,
            };

    static float Number(float value, float least, float most) =>
        float.IsFinite(value) ? Math.Clamp(value, least, most) : least;

    static int[] CleanLinks(int[]? links, int sectors)
    {
        if (links is null)
            return [];
        var kept = new List<int>();
        for (int i = 0; i + 1 < links.Length && kept.Count < MaxLinks * 2; i += 2)
            if (links[i] != links[i + 1] && InRange(links[i]) && InRange(links[i + 1]))
                kept.AddRange([links[i], links[i + 1]]);
        return [.. kept];

        bool InRange(int index) => index >= 0 && index < sectors;
    }

    // Value-compare: the records hold arrays, which compare by reference.
    public static bool Same(ListingGame? a, ListingGame? b)
    {
        if (ReferenceEquals(a, b))
            return true;
        return a is not null
            && b is not null
            && a.Map == b.Map
            && a.StartedAt == b.StartedAt
            && a.Rules == b.Rules
            && SameItems(a.Sectors, b.Sectors)
            && SameItems(a.Links, b.Links)
            && SameItems(a.Teams, b.Teams);

        static bool SameItems<T>(T[]? x, T[]? y) =>
            ReferenceEquals(x, y) || (x is not null && y is not null && x.AsSpan().SequenceEqual(y));
    }
}
