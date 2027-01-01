using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;

namespace SimServer.Sim;

// Everything the sim reports to the hub about ONE step: the one-shot events that become frames
// (deaths, gone-events, chaff pops, lost contacts, reclaims, new bases), the change flags that gate
// the low-rate streams, and the system-chat notices addressed to a team or a pilot. Written by the
// sim during Step(), read by ClientHub.AfterStep() on the same thread once Step() has returned, and
// cleared as a unit at the top of the next Step() — the sim/hub contract is this one object, so a
// new event kind is one field here (plus its producer and consumer), and a test can fabricate a
// step's events without driving the whole sim.
//
// Tuple element names are load-bearing: consumers read them by name (g.reason, g.byShipId, ...).
public sealed class StepEvents
{
    // ---- one-shot events (each becomes a reliable/lossy frame in AfterStep) ----

    // Ships that died this step: (id, reason) with reason = Simulation.GoneDestroyed / GoneClean.
    public readonly List<(ulong id, byte reason)> Deaths = new();

    // Fog: a ship that left a team's streamed union this vision apply (reason-2 quiet fade to that team).
    public readonly List<(byte team, ulong shipId)> LostContacts = new();

    // Missile detonation / expiry FX: reason 0 expired, 1 impact.
    public readonly List<(ulong id, byte reason, uint sector, Vec3 pos)> MissileGone = new();

    // Chaff puffs ejected this step (one-shot spawn broadcast; the client expires them locally).
    public readonly List<Simulation.ChaffSim> ChaffSpawned = new();

    // A ripcord's two flashes, where the ship left and where it appeared (phase = RipcordFxMessage.Phase*).
    public readonly List<(ulong shipId, byte team, uint sector, Vec3 pos, byte phase)> RipcordFx = new();

    // Gate mouths a resonator is about to blow up, told once a second (secondsLeft 0 = it just did).
    public readonly List<(uint sector, Vec3 pos, float radius, byte secondsLeft)> GateBlasts = new();

    // Single mines that popped: per-mine FX + aliveMask reconcile.
    public readonly List<(ulong fieldId, byte mineIndex, byte reason, uint sector, Vec3 pos)> MineGone = new();

    // Probes removed: reason 0 expired, 1 match cleanup, 2 destroyed by enemy fire.
    public readonly List<(ulong id, byte reason, byte team, uint sector, Vec3 pos)> ProbeGone = new();

    // Armed probes that shot this step, and the direction each aimed in (before the shot's scatter).
    public readonly List<(Simulation.ProbeSim probe, Vec3 aim)> ProbeShots = new();

    // Salvage items that left the world: reason 0 expired, 1 match cleanup, 2 picked up by byShipId.
    public readonly List<(ulong id, byte reason, uint sector, Vec3 pos, ulong byShipId)> SalvageGone = new();

    // Reconnect reclaims resolved this step: (old client id, new client id) — the scoreboard memo
    // drops the old id BEFORE building a frame so a reclaimed pilot never shows twice.
    public readonly List<(int oldClientId, int newClientId)> Reclaims = new();

    // Bases created this step (constructor completions): fog-off broadcasts a one-slice reveal.
    public readonly List<ulong> BasesCreated = new();

    // Bases that changed sides this step, and the pilot who took each (-1 = a drone).
    public readonly List<(ulong id, byte from, byte to, int byClient)> BasesCaptured = new();

    // Crew turrets (v42): the ships whose turret state changed this step — a gunner's aim moved, a
    // station fired, or a vacated seat swung back to rest. Collected at the very end of Step from
    // ShipSim.TurretDirty (which is reset as each ship is added); the hub turns each into the MANNED
    // TurretRecords of one ship and AOI-filters them per client (MsgTurrets, lossy).
    public readonly List<Simulation.ShipSim> TurretUpdates = new();

    // ---- change flags (the low-rate streams' cadence gates: "changed OR coarse keepalive") ----

    public bool MinefieldsChanged;
    public bool ProbesChanged;
    public bool BasesChanged;

    // Kills with a pilot on either side, for the kill lines.
    public readonly List<KillMessage> Kills = new();

    // The station whose fall, capture or completion ended the match this step.
    public (ulong BaseId, bool Destroyed, bool Conquest, bool Resigned)? MatchDecided;
    public bool TeamStateChanged;
    public bool LoadoutsChanged;

    // What a side is told wherever its pilots are (AlertWatch), and whether the chat says it too.
    public readonly List<(byte Team, AlertMessage Alert, bool Chat)> Alerts = new();

    // Lines to say aloud: to one pilot, or to the whole side (To = null).
    public readonly List<(byte Team, int? To, SpokenMessage Line)> Spoken = new();

    // Pilots whose wallet changed, and the gifts that went through (To below 0 = to the side).
    public readonly HashSet<int> WalletsChanged = new();
    public readonly List<(int From, int To, int Amount)> Gifts = new();

    // A pilot asks their side for what is missing for a ship, or no longer does (Amount 0).
    public readonly List<(int Pilot, byte Team, byte ClassId, int Amount)> MoneyRequests = new();

    // Sides that lost their last major station this step: announced to everyone.
    public readonly List<(byte Team, bool Resigned)> SidesOut = new();

    // Hangar crews: a captain advertised/retracted a crewable hull, a seat changed hands, a crew
    // launched or dissolved (Simulation.Crew.cs). Gates the per-team MsgCrew stream.
    public bool CrewChanged;
    public bool StatsChanged;
    public bool ResearchChanged;
    public bool ConstructorChanged;

    // Salvage changes are PER SECTOR (items drift for seconds after a kill; a global flag would
    // re-stream every other sector every tick for the whole burst).
    public readonly HashSet<uint> SalvageChangedSectors = new();
    public bool SalvageChanged => SalvageChangedSectors.Count > 0;

    // ---- notices (system chat), drained in AfterStep in a stable order ----

    public readonly List<(byte Team, string Text)> MinerNotices = new();
    public readonly List<(byte Team, string Text)> ConstructorNotices = new();
    public readonly List<(byte Team, string Text)> ResearchTeamNotices = new();
    public readonly List<(int ClientId, string Text)> ResearchNotices = new();
    public readonly List<(int ClientId, string Text)> PilotNotices = new();
    public readonly List<(int ClientId, string Text)> OrderNotices = new();

    // A pilot's ship was refitted by a carrier (Simulation.Carriers.cs): told to that pilot alone.
    public readonly List<(int ClientId, ulong CarrierId)> CarrierLandings = new();

    // The AI commander took (true) or gave up (false) a side: announced to everyone.
    public readonly List<(byte Team, bool InCommand)> AiCommandChanges = new();

    // Team-wide GOLD directives (MsgChatRelay scope 2) once the sim has validated a commander order.
    public readonly List<(byte Team, string Issuer, string Text)> OrderDirectives = new();

    // Reset at the top of Step(). (World.RocksChangedThisStep / RocksRemovedThisStep / RocksBrokenThisStep live on World and
    // are cleared beside this call — they are world state the sim mutates, not sim events.)
    public void Clear()
    {
        Deaths.Clear();
        LostContacts.Clear();
        MissileGone.Clear();
        ChaffSpawned.Clear();
        RipcordFx.Clear();
        MineGone.Clear();
        GateBlasts.Clear();
        MinefieldsChanged = false;
        ProbeGone.Clear();
        ProbeShots.Clear();
        ProbesChanged = false;
        SalvageGone.Clear();
        SalvageChangedSectors.Clear();
        PilotNotices.Clear();
        CarrierLandings.Clear();
        BasesChanged = false;
        MatchDecided = null;
        SidesOut.Clear();
        Alerts.Clear();
        Spoken.Clear();
        WalletsChanged.Clear();
        Gifts.Clear();
        MoneyRequests.Clear();
        Kills.Clear();
        TeamStateChanged = false;
        LoadoutsChanged = false;
        CrewChanged = false;
        StatsChanged = false;
        Reclaims.Clear();
        MinerNotices.Clear();
        ConstructorNotices.Clear();
        BasesCreated.Clear();
        BasesCaptured.Clear();
        TurretUpdates.Clear();
        OrderNotices.Clear();
        OrderDirectives.Clear();
        AiCommandChanges.Clear();
        ResearchChanged = false;
        ResearchNotices.Clear();
        ResearchTeamNotices.Clear();
        ConstructorChanged = false;
    }
}
