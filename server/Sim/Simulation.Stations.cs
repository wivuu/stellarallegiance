using System;
using System.Linq;
using StellarAllegiance.Shared;

namespace SimServer.Sim;

// Stations in play: their shields, how they mend, how they change hands, and how they decide the match. All
// Allegiance's rules, with the numbers in stations.yaml (per station) and world.yaml `stations:` (the rules' own).
//
// - A shield soaks a hit first and what it can't hold goes on to the hull (WeaponRules.Hit, as for ships).
// - A station mends its hull first; the shield charges only once the hull is whole. Neither waits for a quiet spell.
// - A hull with HullRoles.Capture that flies in through a dock door of an enemy station whose shield is down
//   (StationCanBeCapturedBy) takes it. Everything that reads BaseSite.Team follows by itself; CaptureBase hands
//   over the rest.
// - A side is out once it has no major station (`flag` ability) left; Outposts don't keep it in, though its pilots
//   could still launch from one. In a conquest game a side also wins by holding enough of all major stations.
public sealed partial class Simulation
{
    private readonly WorldStationTuning _stations; // world.yaml `stations:`

    // Share of all major stations that wins a conquest game, 0 = off. Starts at `conquest-percent`; the host's
    // /conquest changes it (network thread, hence volatile) from the next station lost or raised on.
    public volatile int ConquestPercent;

    private BaseDef? BaseDefOf(int baseIndex) => BaseDefForType(World.Bases[baseIndex].BaseTypeId);

    public string BaseTypeName(byte typeId) => BaseDefForType(typeId)?.Name ?? "base";

    // The garrison: where drones launch from. Losing it does not lose the match, see SettleMatch.
    private bool IsHeadquarters(byte typeId) => BaseDefForType(typeId)?.Headquarters ?? false;

    // Stations still standing that keep this side in the match.
    public int MajorStationsOf(byte team)
    {
        int n = 0;
        for (int i = 0; i < World.Bases.Count; i++)
            if (World.Bases[i].Team == team && World.BaseHealth[i] > 0f && BaseDefOf(i) is { Major: true })
                n++;
        return n;
    }

    // ---- Shield, hull and repair -------------------------------------------------------------------

    private float ShieldOfBase(int i) => ShieldsEnabled ? World.BaseShield[i] : 0f;

    // One hit on a station by attackerTeam. attackerClientId is the pilot behind it (-1 = a PIG / nobody): damage that reaches the
    // hull stamps base kill credit the way ApplyDamage stamps a ship's.
    private void ApplyBaseDamage(
        int baseIndex,
        float damage,
        uint tick,
        WeaponDef by,
        byte attackerTeam,
        int attackerClientId
    )
    {
        if (World.BaseHealth[baseIndex] <= 0f || damage <= 0f)
            return; // a wreck
        var def = BaseDefOf(baseIndex);
        float before = ShieldOfBase(baseIndex);
        float shield = before;
        float hullDamage = WeaponRules.Hit(
            damage,
            by.ShieldMult * by.Against(def?.ShieldDefenseType ?? WeaponRules.PlainDefense),
            by.Against(def?.DefenseType ?? WeaponRules.PlainDefense),
            ref shield
        );
        if (shield != before)
        {
            World.BaseShield[baseIndex] = shield;
            Events.BasesChanged = true;
            _matchDirty = true;
        }
        if ((shield != before || hullDamage > 0f) && attackerTeam != World.Bases[baseIndex].Team)
            Alerts.BaseHit(World.Bases[baseIndex], tick);
        if (hullDamage <= 0f)
            return; // the shield held, or this weapon does nothing to this kind of station
        float health = MathF.Max(0f, World.BaseHealth[baseIndex] - hullDamage);
        World.BaseHealth[baseIndex] = health;
        Events.BasesChanged = true;
        _matchDirty = true;
        // Keyed by the base's STABLE Id (World.Bases grows mid-match and the whole World is swapped at
        // StartMatch, so an index is not a durable key).
        if (attackerClientId >= 0)
            _baseLastHit[World.Bases[baseIndex].Id] = (attackerClientId, tick);
        if (health > 0f || Phase == PhaseEnded)
            return;
        World.BaseShield[baseIndex] = 0f;
        // Score the killing blow BEFORE the match can end: ScoreBaseKill guards on Phase == PhaseActive.
        ScoreBaseKill(baseIndex, attackerTeam, tick);
        Alerts.BaseLost(World.Bases[baseIndex], captured: false, attackerTeam);
        SettleMatch(baseIndex, World.Bases[baseIndex].Team, tick);
    }

    private bool BaseNeedsRepair(int i) =>
        World.BaseHealth[i] is > 0f and var health
        && health < World.BaseMaxHealthOf(World.Bases[i].BaseTypeId, World.Bases[i].Team);

    // An ER Nanite hit on one of its own team's stations: hull only, scaled by the damage table like any hit.
    private void RepairBase(int baseIndex, float power, WeaponDef by)
    {
        power *= by.Against(BaseDefOf(baseIndex)?.DefenseType ?? WeaponRules.PlainDefense);
        if (!BaseNeedsRepair(baseIndex) || power <= 0f)
            return;
        float max = World.BaseMaxHealthOf(World.Bases[baseIndex].BaseTypeId, World.Bases[baseIndex].Team);
        World.BaseHealth[baseIndex] = MathF.Min(max, World.BaseHealth[baseIndex] + power);
        Events.BasesChanged = true;
    }

    // Every live station mends its hull, then charges its shield. Clients hear of it at the vision cadence.
    private void StationStep(uint tick, float dt)
    {
        bool mended = false;
        for (int i = 0; i < World.Bases.Count; i++)
        {
            float health = World.BaseHealth[i];
            if (health <= 0f || BaseDefOf(i) is not { } def)
                continue;
            byte team = World.Bases[i].Team;
            float maxHealth = World.BaseMaxHealthOf(def.BaseTypeId, team);
            if (health < maxHealth)
            {
                float rate =
                    def.HullRegen * TeamAttr(team, Allegiance.Factions.Model.GameAttribute.ArmorRegenerationStation);
                World.BaseHealth[i] = MathF.Min(maxHealth, health + rate * dt);
                mended |= rate > 0f;
                continue;
            }
            float maxShield = World.BaseMaxShieldOf(def.BaseTypeId, team);
            if (World.BaseShield[i] < maxShield)
            {
                float rate = ShieldRegenOf(def, team);
                World.BaseShield[i] = MathF.Min(maxShield, World.BaseShield[i] + rate * dt);
                mended |= rate > 0f;
            }
        }
        if (mended && tick % VisionEvery == 0)
            Events.BasesChanged = true;
    }

    private float ShieldRegenOf(BaseDef def, byte team) =>
        def.ShieldRegen * TeamAttr(team, Allegiance.Factions.Model.GameAttribute.ShieldRegenerationStation);

    // ---- Docking and capture -----------------------------------------------------------------------

    private bool StationCanBeCapturedBy(ShipSim s, int baseIndex) =>
        Phase == PhaseActive
        && !s.IsPod
        && World.Bases[baseIndex].Team != s.Team
        && World.BaseHealth[baseIndex] > 0f
        && (HullDefFor(s).Roles & HullRoles.Capture) != 0
        && BaseDefOf(baseIndex) is { Capturable: true }
        && (!ShieldsEnabled || World.BaseShieldFraction(baseIndex) < _stations.ShieldDownFraction);

    // Will this station's doors let the ship in? Its own side's, unless wrecked, or one it can capture. A hull
    // restricted to certain station classes finds the others fully solid; a pod docks anywhere there is a bay.
    // The client predicts the same through Collide.LetsIn.
    private bool DoorsOpenTo(ShipSim s, int baseIndex)
    {
        var b = World.Bases[baseIndex];
        return World.BaseHealth[baseIndex] > 0f
            && (b.Team == s.Team || StationCanBeCapturedBy(s, baseIndex))
            && DockRules.ClassAllowed(DockMaskOf(s), StationClassOfBaseType(b.BaseTypeId));
    }

    private ushort DockMaskOf(ShipSim s) =>
        s.Kind == ShipKind.Carrier ? CarrierDockMask : LaunchClassMaskFor(s.IsPod ? GameContent.PodClassId : s.Class);

    // `by` has flown into an enemy station with its shield down: the station changes sides, damaged by the
    // fighting inside, with a little of its shield back. Launching, docking, ripcording, orders, miners, fog and the
    // AI all read BaseSite.Team, so they follow by themselves. What was under way inside passes over with it.
    private void CaptureBase(int baseIndex, ShipSim by, uint tick)
    {
        var site = World.Bases[baseIndex];
        byte type = site.BaseTypeId,
            loser = site.Team,
            taker = by.Team;
        float hull = World.BaseHealth[baseIndex] / World.BaseMaxHealthOf(type, loser);
        World.Bases[baseIndex] = site with { Team = taker };
        World.BaseHealth[baseIndex] =
            MathF.Min(hull, 1f) * _stations.CaptureHullFraction * World.BaseMaxHealthOf(type, taker);
        World.BaseShield[baseIndex] = MathF.Min(
            World.BaseMaxShieldOf(type, taker),
            BaseDefOf(baseIndex) is { } def ? ShieldRegenOf(def, taker) * _stations.CaptureShieldSeconds : 0f
        );
        _baseLastHit.Remove(site.Id); // stamped by the side that owns it now
        Events.BasesChanged = true;
        _matchDirty = true;

        GrantCapturedStationUnlocks(taker, type);
        HandOverResearch(baseIndex, taker);
        HandOverBuilds(site.Id, taker);

        // Both sides learn of it at once, fog or not.
        foreach (byte team in World.TeamStates.Keys)
            RestreamBase(team, site.Id);
        Events.BasesCaptured.Add((site.Id, loser, taker, by.OwnerClientId));
        Alerts.BaseLost(site, captured: true, taker);
        ScoreBaseCapture(by);
        SettleMatch(baseIndex, loser, tick);
    }

    // The techs a side has from owning this station: its own, and those of the tiers it was upgraded from. The old
    // owner keeps what it had, as it does when a station is destroyed.
    private void GrantCapturedStationUnlocks(byte team, byte type)
    {
        if (!World.TeamStates.TryGetValue(team, out var ts))
            return;
        var tier = StationCatalogFor(type);
        for (int steps = 0; tier is not null && steps < Content.StationCatalog.Count; steps++)
        {
            short tierType = tier.BaseTypeId;
            var below = Content.StationCatalog.FirstOrDefault(s => s.BaseTypeId >= 0 && s.SuccessorBaseTypeId == tierType);
            if (below is not null)
                foreach (ushort t in tier.RequiredTechIdx) // the upgrade that made it this tier
                    ts.OwnedTechs.Add(Content.Techs[t].Id);
            GrantStationUnlocks(team, (byte)tierType);
            tier = below;
        }
        ResolveTeamUnlocks();
        Events.TeamStateChanged = true;
    }

    // Research under way carries on for the new owner, who paid nothing for it. What it already has, or is
    // researching at another of its stations, is dropped.
    private void HandOverResearch(int baseIndex, byte taker)
    {
        var state = World.ResearchByBase[baseIndex];
        if (state.Active.Count == 0 && state.OnDeck is null)
            return;
        state.Active.RemoveAll(a => Pointless(a.DevIndex));
        if (state.OnDeck is ushort queued && Pointless(queued))
            state.OnDeck = null;
        Events.ResearchChanged = true;

        bool Pointless(ushort dev)
        {
            if (World.TeamStates.TryGetValue(taker, out var ts) && ts.CompletedDevs.Contains(dev))
                return true;
            for (int i = 0; i < World.Bases.Count; i++)
                if (
                    i != baseIndex
                    && World.Bases[i].Team == taker
                    && World.ResearchByBase[i] is var other
                    && (other.OnDeck == dev || other.Active.Exists(a => a.DevIndex == dev))
                )
                    return true;
            return false;
        }
    }

    // Constructors and miners still being built inside belong to the new owner. A miner beyond its fleet cap is
    // scrapped. Drones that already launched stay with the side that built them.
    private void HandOverBuilds(ulong baseId, byte taker)
    {
        for (int i = _constructors.Count - 1; i >= 0; i--)
        {
            var slot = _constructors[i];
            if (slot.LaunchBaseId != baseId || slot.State is not (ConstructorState.Queued or ConstructorState.Producing))
                continue;
            if (slot.ProducesMiner && MinerCount(taker) >= _mining.MaxMinersPerTeam)
                _constructors.RemoveAt(i);
            else
                slot.Team = taker;
            Events.ConstructorChanged = true;
            Events.TeamStateChanged = true; // the miner counts of both sides
        }
    }

    // ---- Winning -----------------------------------------------------------------------------------

    // Sides that have lost their last major station: out for the rest of the match, whatever minor stations they
    // still have. Nothing of theirs flies, launches or gets built any more (as in Allegiance).
    private readonly bool[] _out = new bool[World.MaxSupportedTeams];

    // Raised when a side goes out, which is mid-pass; the next Step takes its ships out of the world.
    private bool _outTeardownPending;

    public bool IsOut(byte team) => team < _out.Length && _out[team];

    private bool InPlay(byte team) => Phase == PhaseActive && !IsOut(team);

    // Decide the match after a station was lost by `loser` (destroyed or captured), or raised (null). A side
    // without a major station is out, and the last side in wins; in a conquest game a big enough share of all
    // major stations wins too.
    private void SettleMatch(int baseIndex, byte? loser, uint tick)
    {
        Events.TeamStateChanged = true; // every side sees how many major stations each holds
        if (Phase != PhaseActive)
            return;
        if (loser is byte team && !IsOut(team) && MajorStationsOf(team) == 0)
            PutOut(team, baseIndex, resigned: false, tick);
        if (Phase == PhaseActive && ConquestWinner() is byte winner)
            EndMatch(winner, baseIndex, conquest: true, resigned: false, tick);
    }

    // The side is out for the rest of the match, which ends here if that leaves one.
    private void PutOut(byte team, int baseIndex, bool resigned, uint tick)
    {
        _out[team] = true;
        _outTeardownPending = true;
        Events.TeamStateChanged = true;
        Events.SidesOut.Add((team, resigned));
        byte[] left = [.. World.TeamStates.Keys.Where(t => !IsOut(t))];
        if (left.Length <= 1)
            EndMatch(left.Length == 1 ? left[0] : NoWinner, baseIndex, conquest: false, resigned, tick);
    }

    private void ResetSidesOut()
    {
        Array.Clear(_out);
        _outTeardownPending = false;
    }

    // Everything a side that is out still had flying or in the works. Its stations, probes and mines stay.
    private void SweepSidesOut()
    {
        if (!_outTeardownPending)
            return;
        _outTeardownPending = false;
        foreach (var s in _order.Where(s => IsOut(s.Team)).ToArray())
        {
            _byClient.Remove(s.OwnerClientId);
            RemoveShipNow(s, GoneSideOut);
        }
        foreach (int captain in _crewByCaptain.Where(c => IsOut(c.Value.Team)).Select(c => c.Key).ToArray())
            DissolveCrewCaptainedBy(captain);
        foreach (var slot in _pigs.Where(p => IsOut(p.Team)))
        {
            slot.Ship = null;
            slot.State = PigState.Idle;
            slot.TargetShipId = null;
        }
        _miners.RemoveAll(m => IsOut(m.Team));
        _constructors.RemoveAll(c => IsOut(c.Team));
        for (int i = 0; i < World.Bases.Count; i++)
            if (IsOut(World.Bases[i].Team))
            {
                World.ResearchByBase[i].Active.Clear();
                World.ResearchByBase[i].OnDeck = null;
            }
        Events.ResearchChanged = true;
        Events.ConstructorChanged = true;
        Events.TeamStateChanged = true;
    }

    private byte? ConquestWinner()
    {
        int goal = ConquestPercent;
        if (goal <= 0)
            return null;
        int all = 0;
        var held = new int[World.MaxSupportedTeams];
        for (int i = 0; i < World.Bases.Count; i++)
            if (World.BaseHealth[i] > 0f && BaseDefOf(i) is { Major: true })
            {
                all++;
                if (!IsOut(World.Bases[i].Team)) // a side that resigned leaves its stations standing
                    held[World.Bases[i].Team]++;
            }
        // Several sides can reach a goal of half or less at once: the largest share wins, and a tie plays on.
        int most = held.Max();
        if (most == 0 || most * 100 < goal * all || held.Count(n => n == most) > 1)
            return null;
        return (byte)Array.IndexOf(held, most);
    }

    private void EndMatch(byte winner, int decidedBy, bool conquest, bool resigned, uint tick)
    {
        Events.MatchDecided = (World.Bases[decidedBy].Id, World.BaseHealth[decidedBy] <= 0f, conquest, resigned);
        Winner = winner;
        Phase = PhaseEnded;
        JustEnded = true;
        _returnToLobbyAtTick = tick + EndedToLobbyTicks;
        _endTeardownPending = true; // next Step despawns the world (we are mid-pass here)
    }
}
