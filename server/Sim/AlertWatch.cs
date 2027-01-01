using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;

namespace SimServer.Sim;

// Tells each side what its pilots should hear about wherever they are: a base, miner or constructor under fire, a
// bomber or capital ship on radar, a sector won or lost. After Allegiance's sector warnings (GetClusterWarning): one
// threat per sector, told again only when it gets worse. Never more than the side's own radar knows.
public sealed class AlertWatch(Simulation sim)
{
    // An attack, or a threat, has to be gone this long before it is news again.
    public const uint QuietTicks = 30 * Simulation.TickHz;

    private readonly Dictionary<ulong, uint> _shipHit = new(); // when each was last hit
    private readonly Dictionary<ulong, uint> _baseHit = new();
    private readonly Dictionary<(byte Team, uint Sector), (AlertThreat Level, uint Seen)> _threats = new();
    private Dictionary<ulong, uint> _sectorThen = new(); // where each threat was at the last sweep
    private readonly Dictionary<byte, HashSet<uint>> _secured = new(); // the sectors each side holds alone

    public void Reset()
    {
        _shipHit.Clear();
        _baseHit.Clear();
        _threats.Clear();
        _sectorThen.Clear();
        _secured.Clear();
    }

    // ---- what the sim reports ----

    public void ShipHit(Simulation.ShipSim ship, uint tick)
    {
        if (
            ship.Kind is not (ShipKind.Miner or ShipKind.Constructor or ShipKind.Carrier)
            || !News(_shipHit, ship.ShipId, tick)
        )
            return;
        Say(
            ship.Team,
            ship.Kind switch
            {
                ShipKind.Miner => AlertKind.MinerAttacked,
                ShipKind.Carrier => AlertKind.CarrierAttacked,
                _ => AlertKind.ConstructorAttacked,
            },
            ship.SectorId,
            $"Our {sim.ClassNameOf(ship.Class)} is under attack in {SectorName(ship.SectorId)}.",
            ship: ship.ShipId,
            about: sim.BuildsBaseType(ship)
        );
    }

    public void BaseHit(World.BaseSite site, uint tick)
    {
        if (News(_baseHit, site.Id, tick))
            Say(
                site.Team,
                AlertKind.BaseAttacked,
                site.SectorId,
                $"Our {sim.BaseTypeName(site.BaseTypeId)} is under attack in {SectorName(site.SectorId)}.",
                station: site.Id,
                about: site.BaseTypeId
            );
    }

    // `site` as it was: destroyed by side `by`, or in its hands now.
    public void BaseLost(World.BaseSite site, bool captured, byte by)
    {
        _baseHit.Remove(site.Id);
        string name = sim.BaseTypeName(site.BaseTypeId),
            fate = captured ? "captured" : "destroyed",
            what = $"our {name} was {fate}";
        bool sectorGone = !HasBaseIn(site.Team, site.SectorId);
        Say(
            site.Team,
            sectorGone ? AlertKind.SectorLost : AlertKind.BaseLost,
            site.SectorId,
            sectorGone
                ? $"{SectorName(site.SectorId)} is lost: {what}."
                : $"{char.ToUpperInvariant(what[0])}{what[1..]} in {SectorName(site.SectorId)}.",
            station: site.Id,
            about: site.BaseTypeId,
            captured: captured
        );
        if (by != site.Team && sim.World.TeamStates.ContainsKey(by))
            Say(
                by,
                AlertKind.EnemyBaseLost,
                site.SectorId,
                $"Enemy {name} {fate} in {SectorName(site.SectorId)}.",
                station: site.Id,
                chat: !captured, // everybody's chat has that one
                about: site.BaseTypeId,
                captured: captured
            );
    }

    // The chat already has a line for the rest of these.
    public void ResearchDone(byte team, string name, uint sector, ulong station) =>
        Say(team, AlertKind.ResearchDone, sector, $"Research complete: {name}", station: station, chat: false);

    public void ConstructorLost(Simulation.ShipSim ship, string name) =>
        Say(
            ship.Team,
            ship.Kind == ShipKind.Carrier ? AlertKind.CarrierLost : AlertKind.ConstructorLost,
            ship.SectorId,
            $"{name} lost in {SectorName(ship.SectorId)}",
            chat: false,
            about: sim.BuildsBaseType(ship)
        );

    public void MinerLost(Simulation.ShipSim ship) =>
        Say(
            ship.Team,
            AlertKind.MinerLost,
            ship.SectorId,
            $"{sim.ClassNameOf(ship.Class)} lost in {SectorName(ship.SectorId)}",
            chat: false
        );

    // ---- what it sees for itself, after each radar sweep ----

    public void Step(uint tick)
    {
        foreach (byte team in sim.World.TeamStates.Keys)
        {
            if (sim.IsOut(team))
                continue;
            WatchRadar(team, tick);
            WatchSectors(team);
        }
        _sectorThen = sim.Ships.Where(s => ThreatOf(s) > AlertThreat.None).ToDictionary(s => s.ShipId, s => s.SectorId);
    }

    private void WatchRadar(byte team, uint tick)
    {
        Dictionary<uint, (AlertThreat Level, Simulation.ShipSim Ship)>? seen = null;
        foreach (var ship in sim.Ships)
        {
            if (!ship.Alive || ship.Team == team || ThreatOf(ship) is not (> AlertThreat.None and var level))
                continue;
            if (!sim.TeamRadarSees(team, ship.ShipId))
                continue;
            // The radar is one sweep behind: a ship that has warped since was seen in the sector it left.
            if (_sectorThen.GetValueOrDefault(ship.ShipId, ship.SectorId) != ship.SectorId)
                continue;
            seen ??= new();
            if (!seen.TryGetValue(ship.SectorId, out var worst) || level > worst.Level)
                seen[ship.SectorId] = (level, ship);
        }
        if (seen is null)
            return;
        foreach (var (sector, (level, ship)) in seen)
        {
            var known = _threats.GetValueOrDefault((team, sector));
            if (tick - known.Seen >= QuietTicks)
                known.Level = AlertThreat.None;
            _threats[(team, sector)] = (level > known.Level ? level : known.Level, tick);
            if (level > known.Level)
                Say(
                    team,
                    AlertKind.ThreatSpotted,
                    sector,
                    $"Enemy {sim.ClassNameOf(ship.Class)} spotted in {SectorName(sector)}.",
                    ship: ship.ShipId,
                    about: (byte)level
                );
        }
    }

    private AlertThreat ThreatOf(Simulation.ShipSim ship)
    {
        if (ship.Kind is not (ShipKind.Combat or ShipKind.Carrier))
            return AlertThreat.None;
        byte roles = sim.RolesOf(ship);
        return (roles & HullRoles.Capture) != 0 ? AlertThreat.Transport
            : (roles & HullRoles.Carrier) != 0 ? AlertThreat.Carrier
            : (roles & HullRoles.Fighter) == 0 ? AlertThreat.Capital
            : (roles & HullRoles.ThreatToStation) != 0 ? AlertThreat.Bomber
            : AlertThreat.None;
    }

    // Losing a sector is told as its last base goes (BaseLost).
    private void WatchSectors(byte team)
    {
        var held = new HashSet<uint>();
        foreach (var site in Standing())
            if (site.Team == team)
                held.Add(site.SectorId);
        foreach (var site in sim.World.Bases)
            if (site.Team != team && held.Contains(site.SectorId) && sim.TeamThinksBaseStands(team, site.Id))
                held.Remove(site.SectorId);
        // What a side starts with is no news.
        if (_secured.TryGetValue(team, out var before))
            foreach (uint sector in held.Where(s => !before.Contains(s)))
                Say(team, AlertKind.SectorSecured, sector, $"{SectorName(sector)} is secured.");
        _secured[team] = held;
    }

    // ---- helpers ----

    private IEnumerable<World.BaseSite> Standing() => sim.World.Bases.Where((_, i) => sim.World.BaseHealth[i] > 0f);

    private bool HasBaseIn(byte team, uint sector) => Standing().Any(b => b.Team == team && b.SectorId == sector);

    private string SectorName(uint sector) => sim.World.SectorName(sector);

    private static bool News(Dictionary<ulong, uint> last, ulong id, uint tick)
    {
        bool news = !last.TryGetValue(id, out uint at) || tick - at >= QuietTicks;
        last[id] = tick;
        return news;
    }

    private void Say(
        byte team,
        byte kind,
        uint sector,
        string text,
        ulong ship = 0,
        ulong station = 0,
        bool chat = true,
        byte about = AlertMessage.NoBase,
        bool captured = false
    ) =>
        sim.Events.Alerts.Add(
            (
                team,
                new AlertMessage
                {
                    Kind = kind,
                    Sector = (ushort)sector,
                    TargetKind =
                        ship != 0 ? PilotOrderMessage.KindShip
                        : station != 0 ? PilotOrderMessage.KindBase
                        : PilotOrderMessage.KindClear,
                    TargetId = ship != 0 ? ship : station,
                    About = about,
                    Captured = captured,
                    Text = text,
                },
                chat
            )
        );
}
