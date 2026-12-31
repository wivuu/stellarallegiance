namespace PublicLobby.Data.Entities;

// One team's tally within a Match (plan §3.3 MatchTeamResult, persisted verbatim). Composite key
// (MatchId, Team) — one row for each side the map had, two to six.
public class MatchTeam
{
    public Guid MatchId { get; init; }
    public int Team { get; init; }

    public int GarrisonsDestroyed { get; set; }
    public int OutpostsDestroyed { get; set; }
    public long Score { get; set; }
}
