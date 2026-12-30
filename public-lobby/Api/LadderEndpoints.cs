using Orleans;
using PublicLobby.Data;
using PublicLobby.Grains;
using StellarAllegiance.Shared.Lobby;

namespace PublicLobby.Api;

// The ladder and a pilot's record for the game's Pilots screen. Open to everybody, like the pages that show the same
// (/ladder and /players/{name}).
static class LadderEndpoints
{
    const int RecentShown = 5;

    public static void MapLadderApi(this WebApplication app)
    {
        app.MapGet("/api/ladder", async (string? find, string? sort, int? page, int? pageSize, IGrainFactory grains) =>
        {
            var ladder = await grains.GetGrain<IQueryGrain>(0).LadderSearch(find, sort, page ?? 1, pageSize ?? 50);
            return new LadderDto([.. ladder.Rows.Select(Entry)], ladder.Total, ladder.Page);
        });

        app.MapGet("/api/pilots/{name}", async (string name, IGrainFactory grains) =>
        {
            var query = grains.GetGrain<IQueryGrain>(0);
            if (await query.PlayerByName(name) is not { Player: var p } view)
                return Results.NotFound();
            var (rank, of) = await query.LadderRank(p.Id);
            var pilot = new LadderEntryDto(
                rank,
                p.DisplayName,
                p.Points,
                p.Wins,
                p.Losses,
                p.Kills,
                p.Deaths,
                p.Ejects,
                p.MatchesPlayed
            );
            return Results.Ok(new PilotRecordDto(pilot, of, [.. view.Recent.Take(RecentShown).Select(Match)]));
        });
    }

    static LadderEntryDto Entry(LadderRow r) =>
        new(r.Rank, r.DisplayName, r.Points, r.Wins, r.Losses, r.Kills, r.Deaths, r.Ejects, r.MatchesPlayed);

    static PilotMatchDto Match(RecentMatchRow m) =>
        new(
            m.StartedAt,
            m.Map,
            m.GameServerName,
            m.Counted && m.Status == MatchStatus.Ended ? m.Won : null,
            m.Kills,
            m.Deaths,
            m.Points
        );
}
