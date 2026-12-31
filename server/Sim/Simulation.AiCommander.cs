using Allegiance.Factions.Model;
using Allegiance.Factions.Resolution;
using StellarAllegiance.Shared;
using static StellarAllegiance.Shared.Vec3;

namespace SimServer.Sim;

// ================================================================================================
// The AI commander: runs a side with NO PILOTS while PIGs are on, or every side when the server says so
// (AiCommandersForAll). Every think it places constructors, opens mining sectors, makes at most one
// purchase and assigns its drones. It acts through the same
// Enqueue* seams the hub uses for a human commander, so prices, tech gates, queue limits and caps all
// apply to it unchanged.
//
// It plays by the fog: it only acts on what its team has discovered (AiKnows*) or has radar contact on
// (TeamRadarSees). The order seams themselves don't check discovery for bases and rocks — a human can't
// click what the client never showed them — so the checks here are what keeps the AI honest.
//
// A pilot joining the side takes command within one brain tick (AiCommanderStep). Its drones' orders
// are dropped; purchases, research and constructors under way carry on under the new commander.
// ================================================================================================
public sealed partial class Simulation
{
    // Does this side have a pilot? Set by the hub (lobby roster); null = no AI commander at all, which
    // keeps the drone suites on plain PIG behaviour. Call it ONLY outside _qLock: the hub takes the lobby
    // lock and then _qLock (RosterSnapshot), so the reverse order here could deadlock.
    public Func<byte, bool>? TeamHasPilot;

    // Let the AI command EVERY side, also those with pilots, who then only fly. Default OFF; set at boot
    // by --ai-commanders / SIM_AI_COMMANDERS, live by the host's /aicommanders (network thread, hence
    // volatile). It changes nothing while PIGs are off: see AiCommandsEverySide.
    public volatile bool AiCommandersForAll;

    // Is command out of the pilots' hands right now? The hub asks this before it lets a pilot command, so
    // turning PIGs off gives them their side back.
    public bool AiCommandsEverySide => AiCommandersForAll && PigsEnabled;

    public const string AiCommanderName = "AI Commander";
    private const int AiNoClient = -1; // orders and research need an issuer; notices to -1 go nowhere
    private const int AiFirstMiners = 2; // the income everything else waits for
    private const int AiPointsPerSweep = 3; // points a scout visits before it moves to another sector
    private const int AiDefendersPerThreat = 2;

    private sealed class AiCommander
    {
        public bool InCommand;
        public uint? EmptySince; // when the side was first seen without a pilot
        public uint NextThinkTick;
        public bool Attacking;
        public bool BomberLost; // the bomber was shot down since the last think (KillPigCombat)
        public uint NextAttackTick;
        public ulong TargetId; // the base the wave attacks
        public readonly Dictionary<uint, uint> ScoutedAt = []; // sector -> tick its last sweep finished
        public readonly Dictionary<ulong, (uint Sector, int PointsLeft)> Sweeps = []; // scout ShipId -> its sweep
    }

    private AiCommander[] _aiCommanders = NewAiCommanders();
    private uint _aiMatchStartTick;
    private readonly Dictionary<byte, HashSet<ushort>> _aiHullTierTechs = []; // hull -> AiHullTierTechs
    private static readonly byte[] DroneRoles = [FlightModel.ClassScout, FlightModel.ClassFighter, FlightModel.ClassBomber];

    private WorldAiCommanderTuning AiTuning => Content.World.AiCommander;

    private static AiCommander[] NewAiCommanders()
    {
        var all = new AiCommander[NumTeams];
        for (int i = 0; i < all.Length; i++)
            all[i] = new AiCommander();
        return all;
    }

    // Is the AI running this side right now?
    public bool AiCommands(byte team) => team < _aiCommanders.Length && _aiCommanders[team].InCommand;

    // Has the AI launched an attack wave for this side? (Its bomber stays home until then.)
    public bool AiAttacking(byte team) => AiCommands(team) && _aiCommanders[team].Attacking;

    // StartMatch: a fresh match starts with nobody in command and nothing scouted.
    private void ResetAiCommanders(uint tick)
    {
        _aiCommanders = NewAiCommanders();
        _aiMatchStartTick = tick;
    }

    // Runs before PigBrainStep so a handover and the squad launch rules agree within the same tick.
    private void AiCommanderStep(uint tick)
    {
        if (tick % PigBrainEvery != 0)
            return;
        // The same "drones are live" gate PigBrainStep uses, plus the hub's roster.
        bool available = TeamHasPilot is not null && DronesLive();
        bool everySide = AiCommandersForAll;
        for (byte team = 0; team < World.TeamCount; team++)
        {
            var cmd = _aiCommanders[team];
            if (!available || IsOut(team) || (!everySide && TeamHasPilot!(team)))
            {
                StandDownAiCommander(team, cmd);
                continue;
            }
            cmd.EmptySince ??= tick;
            if (!cmd.InCommand)
            {
                // The wait is for a dropped pilot to come back; with every side the AI's, there is none.
                if (!everySide && tick - cmd.EmptySince.Value < SecondsToTicks(AiTuning.TakeoverSeconds))
                    continue;
                cmd.InCommand = true;
                Events.AiCommandChanges.Add((team, true));
                Log.AiCommanderTookOver(_log, team);
            }
            if (tick < cmd.NextThinkTick)
                continue;
            cmd.NextThinkTick = tick + Math.Max(1u, SecondsToTicks(AiTuning.ThinkSeconds));
            AiThink(team, cmd, tick);
        }
    }

    private void StandDownAiCommander(byte team, AiCommander cmd)
    {
        cmd.EmptySince = null;
        if (!cmd.InCommand)
            return;
        cmd.InCommand = false;
        cmd.Attacking = false;
        cmd.Sweeps.Clear();
        // The new commander shouldn't inherit drones on errands they never ordered.
        foreach (var s in _order)
            if (s.IsPig && s.Team == team)
                _pigOrders.Remove(s.ShipId);
        Events.AiCommandChanges.Add((team, false));
        Log.AiCommanderStoodDown(_log, team);
    }

    private void AiThink(byte team, AiCommander cmd, uint tick)
    {
        if (!World.TeamStates.TryGetValue(team, out var ts))
            return;
        if (ResolveConstructorLaunchBase(team, 0) is World.BaseSite garrison)
        {
            AiPlaceConstructors(team, garrison);
            AiOpenMiningSector(team, ts, garrison);
            AiSpend(team, ts, garrison);
            AiDirectDrones(team, cmd, garrison, tick);
        }
    }

    // ---- What the team knows (fog off = everything) ------------------------------------------------

    private bool AiKnowsBase(byte team, ulong baseId) =>
        !FogEnabled || (VisionFor(team) is { } tv && tv.DiscoveredBases.Contains(baseId));

    private bool AiKnowsRock(byte team, ulong rockId) =>
        !FogEnabled || (VisionFor(team) is { } tv && tv.DiscoveredRocks.Contains(rockId));

    private bool AiKnowsSector(byte team, uint sector) =>
        !FogEnabled || (VisionFor(team) is { } tv && tv.DiscoveredSectors.Contains(sector));

    private bool AiKnowsEnemyBaseIn(byte team, uint sector)
    {
        for (int i = 0; i < World.Bases.Count; i++)
        {
            var b = World.Bases[i];
            if (b.SectorId == sector && b.Team != team && World.BaseHealth[i] > 0f && AiKnowsBase(team, b.Id))
                return true;
        }
        return false;
    }

    private bool AiHasBaseIn(byte team, uint sector)
    {
        for (int i = 0; i < World.Bases.Count; i++)
            if (World.Bases[i].SectorId == sector && World.Bases[i].Team == team && World.BaseHealth[i] > 0f)
                return true;
        return false;
    }

    // ---- Economy -----------------------------------------------------------------------------------

    // One purchase per think, in priority order. A goal returns true when it bought something OR is
    // only short of credits (so the team saves up for it instead of spending on a lesser goal), and
    // false when it is done or blocked by anything else.
    private void AiSpend(byte team, World.TeamState ts, World.BaseSite garrison)
    {
        bool pipelineFull = BuildPipelineCountForBase(garrison.Id) >= World.Build.QueueLimit;
        _ =
            StartResearch(dev => AiUnlocksReceiver(ts, dev))
            || BuyStation(AiWantedReceiver(team, ts, garrison)) // the way home for scouts when it is attacked
            || (!AiResearchingReceiver(team, ts) && BuyStation(AiWantedOutpost(team, ts, garrison, goal: 1)))
            || BuyMiner(AiFirstMiners)
            || BuyStation(AiWantedResearchStation(team, ts, garrison))
            || StartResearch(dev => AiUnlocksDroneHull(ts, dev)) // no Bomber, no attack
            || BuyMiner(Math.Min(AiTuning.TargetMiners, AiKnownOreRocks(team)))
            || BuyStation(AiWantedOutpost(team, ts, garrison, AiTuning.MaxOutposts))
            || StartResearch(dev => AiHelpsDrones(team, ts, dev) || TriggeredUpgrades(dev).Count > 0);

        bool BuyMiner(int goal)
        {
            int cls = MinerClassId;
            if (!MinersEnabled || pipelineFull || cls < 0 || !ts.UnlockedClasses.Contains((byte)cls))
                return false;
            if (MinerCount(team) >= Math.Min(Math.Min(goal, AiTuning.TargetMiners), _mining.MaxMinersPerTeam))
                return false;
            if (ts.Credits < ShipDefs[(byte)cls].Cost)
                return true;
            EnqueueMinerBuy(team, garrison.Id);
            Log.AiCommanderDecision(_log, team, "buy a miner");
            return true;
        }

        bool BuyStation(StationCatalogDef? station)
        {
            if (station is null || !ConstructorsEnabled || pipelineFull || ConstructorClassId < 0)
                return false;
            if (ts.Credits < station.Price)
                return true;
            EnqueueConstructorBuy(team, (byte)station.BaseTypeId, garrison.Id);
            Log.AiCommanderDecision(_log, team, $"build {station.Name}");
            return true;
        }

        bool StartResearch(Func<DevelopmentDef, bool> useful)
        {
            if (AiNextResearch(team, ts, useful) is not (ushort devIndex, ulong hostId))
                return false;
            var dev = Content.Developments[devIndex];
            if (ts.Credits < dev.Price)
                return true;
            EnqueueResearchOp(AiNoClient, team, ResearchOpStart, hostId, devIndex);
            Log.AiCommanderDecision(_log, team, $"research {dev.Name}");
            return true;
        }
    }

    // Helium-3 rocks the team knows of that still hold ore, outside sectors with a known enemy base.
    private int AiKnownOreRocks(byte team)
    {
        int n = 0;
        foreach (var rock in World.Asteroids)
            if (AiUsableOreRock(team, rock) && !AiKnowsEnemyBaseIn(team, rock.SectorId))
                n++;
        return n;
    }

    private bool AiUsableOreRock(byte team, in World.Rock rock) =>
        World.RockOre.TryGetValue(rock.Id, out var ore)
        && ore.Class == RockClass.Helium3
        && WorthATrip(team, ore)
        && AiKnowsRock(team, rock.Id);

    // With more miners than rocks they may work, open the nearest safe sector where the team has found
    // helium-3. The miners pick rocks there by themselves (PickRock).
    private void AiOpenMiningSector(byte team, World.TeamState ts, World.BaseSite garrison)
    {
        int miners = 0,
            usable = 0;
        foreach (var m in _miners)
            if (m.Team == team)
                miners++;
        (int hops, uint sector)? best = null;
        foreach (var rock in World.Asteroids)
        {
            if (!AiUsableOreRock(team, rock))
                continue;
            if (ts.AuthorizedMiningSectors.Contains(rock.SectorId))
            {
                usable++;
                continue;
            }
            int hops = RoutesFor(team).Hops(garrison.SectorId, rock.SectorId);
            if (hops < 0 || AiKnowsEnemyBaseIn(team, rock.SectorId))
                continue;
            if (best is null || (hops, rock.SectorId).CompareTo(best.Value) < 0)
                best = (hops, rock.SectorId);
        }
        if (miners <= usable || best is not (_, uint open))
            return;
        AuthorizeMiningSector(team, open);
        Log.AiCommanderDecision(_log, team, $"mine in {World.SectorName(open)}");
    }

    // A buildable station whose base family hosts useful research the team can't run anywhere yet.
    private StationCatalogDef? AiWantedResearchStation(byte team, World.TeamState ts, World.BaseSite garrison)
    {
        StationCatalogDef? best = null;
        foreach (var st in Content.StationCatalog)
        {
            if (!AiCanBuild(ts, st) || (best is not null && st.Price >= best.Price))
                continue;
            byte family = FamilyRoot((byte)st.BaseTypeId);
            if (AiHasFamily(team, family) || AiConstructorsFor(team, t => FamilyRoot(t) == family) > 0)
                continue;
            if (AiOpensResearch(team, ts, family) && AiFindBuildSite(team, st, garrison, []) is not null)
                best = st;
        }
        return best;
    }

    private bool AiIsReceiver(StationCatalogDef st) => st.BaseTypeId >= 0 && _ripcordMultByBaseType[st.BaseTypeId] > 0f;

    // The cheapest station ships can ripcord to, while the garrison's sector has nothing like it.
    private StationCatalogDef? AiWantedReceiver(byte team, World.TeamState ts, World.BaseSite garrison)
    {
        if (!RipcordEnabled || !Content.World.Ripcord.Enabled)
            return null;
        for (int i = 0; i < World.Bases.Count; i++)
        {
            var b = World.Bases[i];
            bool receiver = World.BaseHealth[i] > 0f && _ripcordMultByBaseType[b.BaseTypeId] > 0f;
            if (receiver && b.Team == team && b.SectorId == garrison.SectorId)
                return null;
        }
        if (AiConstructorsFor(team, t => _ripcordMultByBaseType[t] > 0f) > 0)
            return null;
        StationCatalogDef? best = null;
        foreach (var st in Content.StationCatalog)
            if (
                AiCanBuild(ts, st)
                && AiIsReceiver(st)
                && (best is null || st.Price < best.Price)
                && AiFindBuildSite(team, st, garrison, []) is not null
            )
                best = st;
        return best;
    }

    // Does it grant a tech that a buildable receiver is still locked behind? Not once the team can build one.
    private bool AiUnlocksReceiver(World.TeamState ts, DevelopmentDef dev)
    {
        if (!RipcordEnabled || !Content.World.Ripcord.Enabled)
            return false;
        bool unlocks = false;
        foreach (var st in Content.StationCatalog)
        {
            if (!AiIsReceiver(st) || st.BuildRockClass == 255)
                continue;
            if (AiCanBuild(ts, st))
                return false;
            unlocks |= Array.Exists(dev.GrantedTechIdx, t => Array.IndexOf(st.RequiredTechIdx, t) >= 0);
        }
        return unlocks;
    }

    // While that research runs, the first outpost waits: its credits are for the receiver.
    private bool AiResearchingReceiver(byte team, World.TeamState ts)
    {
        for (int i = 0; i < World.Bases.Count; i++)
        {
            if (World.Bases[i].Team != team || World.BaseHealth[i] <= 0f)
                continue;
            var state = World.ResearchByBase[i];
            if (state.Active.Any(a => AiUnlocksReceiver(ts, Content.Developments[a.DevIndex])))
                return true;
            if (state.OnDeck is ushort queued && AiUnlocksReceiver(ts, Content.Developments[queued]))
                return true;
        }
        return false;
    }

    // The cheapest garrison-class station a constructor can raise, while the team has fewer than `goal`.
    private StationCatalogDef? AiWantedOutpost(byte team, World.TeamState ts, World.BaseSite garrison, int goal)
    {
        if (AiConstructorsFor(team, IsForwardBase) > 0)
            return null; // one at a time: the next site depends on where this one ends up
        int have = 0;
        for (int i = 0; i < World.Bases.Count; i++)
            if (World.Bases[i].Team == team && World.BaseHealth[i] > 0f && IsForwardBase(World.Bases[i].BaseTypeId))
                have++;
        if (have >= Math.Min(goal, AiTuning.MaxOutposts))
            return null;
        StationCatalogDef? best = null;
        foreach (var st in Content.StationCatalog)
            if (
                AiCanBuild(ts, st)
                && IsForwardBase((byte)st.BaseTypeId)
                && (best is null || st.Price < best.Price)
                && AiFindBuildSite(team, st, garrison, []) is not null
            )
                best = st;
        return best;
    }

    private bool AiCanBuild(World.TeamState ts, StationCatalogDef st) =>
        st.BaseTypeId >= 0 && st.BuildRockClass != 255 && StationAvailableTo(ts, st);

    private bool IsForwardBase(byte baseType) =>
        StationClassOfBaseType(baseType) == (byte)StationClassId.Garrison && !IsHeadquarters(baseType);

    // Is a constructor of the team on its way to raise something in this sector?
    private bool AiBuildsIn(byte team, uint sector, HashSet<ulong> alsoClaimed) =>
        _constructors.Exists(c =>
            c.Team == team && c.TargetRockId != 0 && World.RockById(c.TargetRockId)?.SectorId == sector
        ) || alsoClaimed.Any(id => World.RockById(id)?.SectorId == sector);

    private bool AiHasFamily(byte team, byte family)
    {
        for (int i = 0; i < World.Bases.Count; i++)
            if (World.Bases[i].Team == team && World.BaseHealth[i] > 0f && FamilyRoot(World.Bases[i].BaseTypeId) == family)
                return true;
        return false;
    }

    private int AiConstructorsFor(byte team, Func<byte, bool> stationType)
    {
        int n = 0;
        foreach (var c in _constructors)
            if (c.Team == team && c.Product == BuildProduct.Base && stationType(c.BuildStationTypeId))
                n++;
        return n;
    }

    private bool AiOpensResearch(byte team, World.TeamState ts, byte family)
    {
        foreach (var dev in Content.Developments)
            if (AiHelpsDrones(team, ts, dev) && HomeBaseFamilyRoot(dev) == family && !AiOwnsAll(ts, dev.GrantedTechIdx))
                return true;
        return false;
    }

    private bool AiOwnsAll(World.TeamState ts, ushort[] techs)
    {
        foreach (ushort t in techs)
            if (t >= Content.Techs.Count || !ts.OwnedTechs.Contains(Content.Techs[t].Id))
                return false;
        return techs.Length > 0;
    }

    // The cheapest useful development a base of the team can start now, and the base to run it at. Only
    // bases with a free slot count: queueing on deck would lock up credits for nothing.
    private (ushort Dev, ulong BaseId)? AiNextResearch(byte team, World.TeamState ts, Func<DevelopmentDef, bool> useful)
    {
        var running = new HashSet<ushort>();
        var hosts = new List<World.BaseSite>();
        for (int i = 0; i < World.Bases.Count; i++)
        {
            if (World.Bases[i].Team != team || World.BaseHealth[i] <= 0f)
                continue;
            var state = World.ResearchByBase[i];
            foreach (var active in state.Active)
                running.Add(active.DevIndex);
            if (state.OnDeck is ushort queued)
                running.Add(queued);
            else if (state.Active.Count < SlotsFor(i))
                hosts.Add(World.Bases[i]);
        }
        if (hosts.Count == 0)
            return null;

        var offered = BuildableResolver
            .GetBuildables(Content.Catalog, ts.OwnedTechs, ts.OwnedCapabilities)
            .OfType<Development>()
            .Select(d => d.Id)
            .ToHashSet();
        (ushort Dev, ulong BaseId)? best = null;
        int bestPrice = int.MaxValue;
        for (int d = 0; d < Content.Developments.Count; d++)
        {
            var dev = Content.Developments[d];
            if (dev.Price >= bestPrice || running.Contains((ushort)d) || !offered.Contains(dev.Id))
                continue;
            if (ts.CompletedDevs.Contains((ushort)d))
                continue; // a finished stat upgrade stays on offer, but the sim refuses to run it twice
            if (HostFor(dev) is not ulong hostId)
                continue;
            best = ((ushort)d, hostId);
            bestPrice = dev.Price;
        }
        return best;

        // Where the team would run this development, or null when it isn't useful or no free base may.
        // Mirrors the host rules ApplyResearchOp enforces.
        ulong? HostFor(DevelopmentDef dev)
        {
            var upgrades = TriggeredUpgrades(dev);
            bool upgradesHost = upgrades.Count > 0 && dev.UpgradeScope == DevelopmentDef.UpgradeScopeSingle;
            if (!useful(dev))
                return null;
            foreach (var host in hosts)
                if (
                    upgradesHost
                        ? upgrades.Exists(u => u.FromType == host.BaseTypeId)
                        : FamilyRoot(host.BaseTypeId) == HomeBaseFamilyRoot(dev)
                )
                    return host.Id;
            return null;
        }
    }

    // Does a development make this side's drones stronger? It unlocks a hull they fly, grants a tier they
    // migrate to at launch, or boosts a team-wide stat.
    // Everything else (other hulls, nanite guns, mines, ...) only helps pilots, and the AI leaves it out.
    private bool AiHelpsDrones(byte team, World.TeamState ts, DevelopmentDef dev)
    {
        if (dev.Attributes.Length > 0)
            return true;
        if (AiUnlocksDroneHull(ts, dev) || AiImproves(MinerClassId) || AiImproves(ConstructorClassId))
            return true;
        foreach (byte role in DroneRoles)
            if (DroneHullFor(team, role) is byte hull && Array.Exists(dev.GrantedTechIdx, AiHullTierTechs(hull).Contains))
                return true;
        return false;

        // A better model of its miners or constructors, still locked (Simulation.Successors.cs).
        bool AiImproves(int cls)
        {
            for (int n = 0; n < ShipClassDef.MaxSuccessors && cls >= 0 && ShipDefs.TryGetValue((byte)cls, out var d); n++)
            {
                cls = d.SuccessorClassId;
                if (
                    cls >= 0
                    && !ts.UnlockedClasses.Contains((byte)cls)
                    && ShipDefs.TryGetValue((byte)cls, out var next)
                    && Array.Exists(dev.GrantedTechIdx, t => Array.IndexOf(next.RequiredTechIdx, t) >= 0)
                )
                    return true;
            }
            return false;
        }
    }

    // Does it grant a tech that a hull its drones should fly is still locked behind?
    private bool AiUnlocksDroneHull(World.TeamState ts, DevelopmentDef dev)
    {
        foreach (byte role in DroneRoles)
            if (
                !ts.UnlockedClasses.Contains(role)
                && ShipDefs.TryGetValue(role, out var hull)
                && Array.Exists(dev.GrantedTechIdx, t => Array.IndexOf(hull.RequiredTechIdx, t) >= 0)
            )
                return true;
        return false;
    }

    // Every tech that upgrades something a drone in this hull launches with and USES: its guns, its rack,
    // its probes, its shield and its afterburner. Drones never cloak or drop chaff or mines, so those lines
    // are left out.
    private HashSet<ushort> AiHullTierTechs(byte cls)
    {
        if (_aiHullTierTechs.TryGetValue(cls, out var techs))
            return techs;
        const int maxChain = 8; // WeaponTier's guard against an authored succession cycle
        _aiHullTierTechs[cls] = techs = [];
        ShipDefs.TryGetValue(cls, out var hull);
        var weapons = (cls < ClassMuzzles.Length ? ClassMuzzles[cls] : []).Select(m => WeaponDefOrNull(m.WeaponId));
        if (hull is not null)
            weapons = weapons.Concat(hull.DefaultCargo.Select(c => _dispenserByCargo.GetValueOrDefault(c.CargoId)));
        foreach (var first in weapons)
        {
            var w = first;
            for (int i = 0; i < maxChain && w is not null; i++)
            {
                if (w.IsHealing || !(w.Kind.IsGun() || w.Kind is WeaponKind.Missile or WeaponKind.Probe))
                    break;
                var next = WeaponDefOrNull(w.SucceededByWeaponId);
                if (next is null || next.Mass > w.Mass)
                    break; // never migrated to (WeaponTier.Migrate)
                techs.UnionWith(w.ObsoletedByTechIdx);
                w = next;
            }
        }
        if (hull is null)
            return techs;
        foreach (byte slot in new[] { EquipmentDef.SlotShield, EquipmentDef.SlotAfterburner })
        {
            var part = EquipmentDefOf(hull.DefaultEquipmentFor(slot));
            for (int i = 0; i < maxChain && part is not null; i++)
            {
                if (EquipmentDefOf(part.SucceededById) is not { } next)
                    break;
                techs.UnionWith(part.ObsoletedByTechIdx);
                part = next;
            }
        }
        return techs;
    }

    // ---- Constructors ------------------------------------------------------------------------------

    // A launched constructor holds station until somebody names a rock: name one.
    private void AiPlaceConstructors(byte team, World.BaseSite garrison)
    {
        var claimed = new HashSet<ulong>();
        foreach (var c in _constructors)
        {
            if (
                c.Team != team
                || c.Product != BuildProduct.Base
                || c.State != ConstructorState.Idle
                || c.Ship is not { Alive: true } ship
            )
                continue;
            if (StationCatalogFor(c.BuildStationTypeId) is not { } station)
                continue;
            if (AiFindBuildSite(team, station, garrison, claimed) is not World.Rock rock)
                continue; // nothing suitable known yet: it waits, and the scouts keep looking
            claimed.Add(rock.Id);
            EnqueueCommandOrder(
                AiNoClient,
                AiCommanderName,
                team,
                ship.ShipId,
                OrderTargetRock,
                rock.Id,
                rock.SectorId,
                default
            );
            Log.AiCommanderDecision(_log, team, $"raise {station.Name} in {World.SectorName(rock.SectorId)}");
        }
    }

    // The nearest known free rock this station can stand on, by gate hops from the garrison. Skips
    // sectors with a known enemy base. An outpost claims an EMPTY sector: none of the team's bases in it, or
    // on their way to it. A receiver stands in the garrison's own.
    private World.Rock? AiFindBuildSite(
        byte team,
        StationCatalogDef station,
        World.BaseSite garrison,
        HashSet<ulong> alsoClaimed
    )
    {
        bool forward = IsForwardBase((byte)station.BaseTypeId);
        bool receiver = AiIsReceiver(station);
        World.Rock? best = null;
        (int hops, float d2, ulong id) bestKey = default;
        foreach (var rock in World.Asteroids)
        {
            if ((byte)World.RockClassOf(rock.Id) != station.BuildRockClass || !AiKnowsRock(team, rock.Id))
                continue;
            if (_rocksWithBase.Contains(rock.Id) || alsoClaimed.Contains(rock.Id))
                continue;
            int hops = RoutesFor(team).Hops(garrison.SectorId, rock.SectorId);
            if (hops < 0)
                continue;
            // Positions are sector-local, so only a same-sector rock has a distance to the garrison.
            float d2 = hops == 0 ? (rock.Pos - garrison.Pos).LengthSquared() : rock.Pos.LengthSquared();
            var key = (hops, d2, rock.Id);
            if (best is not null && key.CompareTo(bestKey) >= 0)
                continue;
            if (receiver ? rock.SectorId != garrison.SectorId : AiKnowsEnemyBaseIn(team, rock.SectorId))
                continue;
            if (forward && (AiHasBaseIn(team, rock.SectorId) || AiBuildsIn(team, rock.SectorId, alsoClaimed)))
                continue;
            if (_constructors.Exists(c => c.TargetRockId == rock.Id))
                continue;
            best = rock;
            bestKey = key;
        }
        return best;
    }

    // ---- Drones ------------------------------------------------------------------------------------

    // Give every live drone a job: save the garrison, the wave, defence, then scouting. A drone left
    // without one is released to its own judgement (the PigDecide chain).
    private void AiDirectDrones(byte team, AiCommander cmd, World.BaseSite garrison, uint tick)
    {
        PigSlot? bomber = null;
        var free = new List<PigSlot>(); // scouts + fighters without a job yet
        foreach (var p in _pigs)
        {
            if (p.Team != team || p.Ship is not { Alive: true, IsPod: false })
                continue;
            if (p.IsBomberSlot)
                bomber = p;
            else
                free.Add(p);
        }
        AiPruneSweeps(cmd, free);
        int escorts = free.Count;
        AiDefend(team, free, onlySiege: true); // a base it can't do without comes first, wave or no wave

        if (AiPlanWave(team, cmd, garrison, escorts, tick) is World.BaseSite target)
        {
            if (bomber is not null)
                AiOrder(team, bomber, OrderAttackBase, target.Id, target.SectorId, default);
            // One scout keeps the map fresh; everyone else escorts the bomber.
            var lookout = free.Find(p => p.Class == FlightModel.ClassScout);
            foreach (var p in free)
                if (p != lookout)
                {
                    var (sector, post) = AiEscortPost(target, bomber, garrison, p);
                    AiOrder(team, p, OrderGoto, 0, sector, post);
                }
            free.RemoveAll(p => p != lookout);
        }
        else if (bomber is not null)
            AiRelease(team, bomber);

        AiDefend(team, free, onlySiege: false);

        foreach (var p in free)
            if (p.Class != FlightModel.ClassScout || !AiScout(team, cmd, p, tick))
                AiRelease(team, p);
    }

    // The base to attack this think, or null while there is no wave. Starts a wave once the build-up
    // time has passed, the team has the Bomber, an enemy base is known and enough drones are up; ends it
    // when the bomber is shot down (then regroups) or nothing is left to attack.
    private World.BaseSite? AiPlanWave(byte team, AiCommander cmd, World.BaseSite garrison, int escorts, uint tick)
    {
        bool bomberLost = cmd.BomberLost;
        cmd.BomberLost = false;
        // A wave finishes what it started: a half-dead station mends once it is left alone.
        var target = AiAttackTarget(team, garrison, cmd.Attacking ? cmd.TargetId : 0);
        cmd.TargetId = target?.Id ?? 0;
        if (cmd.Attacking)
        {
            if (target is not null && !bomberLost)
                return target;
            cmd.Attacking = false;
            cmd.NextAttackTick = tick + SecondsToTicks(AiTuning.AttackCooldownSeconds);
            Log.AiCommanderDecision(_log, team, "break off the attack and regroup");
            AiTellTeam(team, "The attack is over, regroup");
            return null;
        }
        if (
            target is not World.BaseSite site
            || DroneHullFor(team, FlightModel.ClassBomber) is null
            || escorts < AiTuning.AttackMinDrones
            || tick < cmd.NextAttackTick
            || tick - _aiMatchStartTick < SecondsToTicks(AiTuning.AttackAfterSeconds)
        )
            return null;
        cmd.Attacking = true;
        Log.AiCommanderDecision(_log, team, $"attack the base in {World.SectorName(site.SectorId)}");
        AiTellTeam(team, $"Attack the {World.SectorName(site.SectorId)} base, escort our bomber");
        return target;
    }

    // A gold commander line for the pilots on an AI-run side. Only attacks are worth one: its drones get
    // new orders every few seconds, so ApplyPigCommandOrder doesn't announce those.
    private void AiTellTeam(byte team, string text) => Events.OrderDirectives.Add((team, AiCommanderName, text));

    // A known enemy base: `current` while it is one, else the nearest by gates that keeps its side in the match
    // (they all have to go), its garrison first among equals. `garrison` is where our bomber launches.
    private World.BaseSite? AiAttackTarget(byte team, World.BaseSite garrison, ulong current)
    {
        World.BaseSite? best = null;
        (int rank, int hops, bool forward, ulong id) bestKey = default;
        for (int i = 0; i < World.Bases.Count; i++)
        {
            var b = World.Bases[i];
            if (b.Team == team || IsOut(b.Team) || World.BaseHealth[i] <= 0f || !AiKnowsBase(team, b.Id))
                continue;
            int hops = RoutesFor(team).Hops(garrison.SectorId, b.SectorId);
            if (hops < 0)
                continue;
            if (b.Id == current)
                return b;
            var key = (BaseDefOf(i) is { Major: true } ? 0 : 1, hops, !IsHeadquarters(b.BaseTypeId), b.Id);
            if (best is null || key.CompareTo(bestKey) < 0)
            {
                best = b;
                bestKey = key;
            }
        }
        return best;
    }

    // Where an escort holds during a wave. The bomber is much slower than its escorts, so they wait for
    // it at each gate on the way (at the home gate while it launches or rearms) and only take up their
    // posts at the target once it is in that sector: arriving ahead of it, they'd die one by one.
    // TryObeyOrder engages attackers around the post.
    private (uint Sector, Vec3 Post) AiEscortPost(
        World.BaseSite target,
        PigSlot? bomber,
        World.BaseSite garrison,
        PigSlot escort
    )
    {
        uint at = bomber?.Ship?.SectorId ?? garrison.SectorId;
        if (RoutesFor(garrison.Team).NextGateTo(at, target.SectorId) is World.Gate gate)
            return (at, Post(gate.Pos, PigPatrolArrive * 2f)); // clear of the gate mouth
        return (target.SectorId, Post(target.Pos, World.BaseRadiusOf(target.BaseTypeId) * 1.5f + PigStandoff));

        // On the open side of the anchor (toward the sector center), spread sideways by slot.
        Vec3 Post(Vec3 anchor, float distance)
        {
            Vec3 inward = NormalizeOr(anchor * -1f, new Vec3(1f, 0f, 0f));
            Vec3 side = NormalizeOr(Vec3.Cross(new Vec3(0f, 1f, 0f), inward), new Vec3(0f, 0f, 1f));
            return anchor + inward * distance + side * (((escort.PigId % 3) - 1f) * PigStandoff);
        }
    }

    // Send the nearest free drones at enemies in a sector the team has something to lose in. Scouts only
    // answer for a sector holding a base the side can't do without: a garrison, or its last major station.
    // onlySiege looks no further than ships that destroy or capture bases in that sector.
    // Drones that got a target leave `free`.
    private void AiDefend(byte team, List<PigSlot> free, bool onlySiege)
    {
        if (free.Count == 0)
            return;
        bool lastMajor = MajorStationsOf(team) == 1;
        var threats = new List<(int rank, ulong id, ShipSim ship, bool atGarrison)>();
        foreach (var s in _order)
        {
            if (s.Team == team || !s.Alive || s.IsPod || !TeamRadarSees(team, s.ShipId))
                continue;
            bool siege = s.Class == FlightModel.ClassBomber || (HullDefFor(s).Roles & HullRoles.Capture) != 0;
            bool atGarrison = false,
                holds = false;
            for (int i = 0; i < World.Bases.Count; i++)
                if (World.Bases[i].Team == team && World.Bases[i].SectorId == s.SectorId && World.BaseHealth[i] > 0f)
                {
                    holds = true;
                    atGarrison |= BaseDefOf(i) is { } def && (def.Headquarters || (def.Major && lastMajor));
                }
            holds |= _miners.Exists(m => m.Team == team && m.Ship?.SectorId == s.SectorId);
            holds |= _constructors.Exists(c => c.Team == team && c.Ship?.SectorId == s.SectorId);
            if (!holds || (onlySiege && !(atGarrison && siege)))
                continue;
            int rank = (siege ? 0 : 2) + (atGarrison ? 0 : 1);
            threats.Add((rank, s.ShipId, s, atGarrison));
        }
        threats.Sort((a, b) => (a.rank, a.id).CompareTo((b.rank, b.id)));

        foreach (var (_, _, threat, atGarrison) in threats)
            for (int n = 0; n < AiDefendersPerThreat; n++)
            {
                PigSlot? best = null;
                (int onIt, int hops, float d2, ulong id) bestKey = default;
                foreach (var p in free)
                {
                    if (p.Class == FlightModel.ClassScout && !atGarrison)
                        continue;
                    int hops = RoutesFor(team).Hops(p.Ship!.SectorId, threat.SectorId);
                    if (hops < 0)
                        continue;
                    if (hops > 1 && RipcordHullMult(p.Ship) > 0f && PickRipcordTarget(p.Ship, threat.SectorId, out _, out _))
                        hops = 1; // it can jump there
                    // A drone already on this target keeps it, so two drones never trade targets.
                    bool onIt =
                        _pigOrders.TryGetValue(p.Ship.ShipId, out var o)
                        && o.Kind == OrderAttackShip
                        && o.TargetShipId == threat.ShipId;
                    float d2 = hops == 0 ? (p.Ship.State.Pos - threat.State.Pos).LengthSquared() : 0f;
                    var key = (onIt ? 0 : 1, hops, d2, p.PigId);
                    if (best is null || key.CompareTo(bestKey) < 0)
                    {
                        best = p;
                        bestKey = key;
                    }
                }
                if (best is null)
                    break;
                AiOrder(team, best, OrderAttackShip, threat.ShipId, threat.SectorId, default);
                free.Remove(best);
            }
    }

    // Keep a scout sweeping: a few random points in one known sector, then on to the sector nobody has
    // swept for the longest. False when there is nowhere to go.
    private bool AiScout(byte team, AiCommander cmd, PigSlot slot, uint tick)
    {
        var ship = slot.Ship!;
        bool sweeping = cmd.Sweeps.TryGetValue(ship.ShipId, out var sweep);
        if (sweeping && _pigOrders.TryGetValue(ship.ShipId, out var o) && o.Kind == OrderGoto && o.Sector == sweep.Sector)
        {
            if (!o.Holding)
                return true; // still on its way
            sweep.PointsLeft--;
        }
        if (sweeping && sweep.PointsLeft <= 0)
        {
            cmd.ScoutedAt[sweep.Sector] = tick;
            cmd.Sweeps.Remove(ship.ShipId);
            sweeping = false;
        }
        if (!sweeping)
        {
            (uint at, int hops, uint sector)? best = null;
            foreach (var s in World.Sectors)
            {
                int hops = RoutesFor(team).Hops(ship.SectorId, s.Id);
                if (hops < 0 || !AiKnowsSector(team, s.Id) || cmd.Sweeps.Values.Any(other => other.Sector == s.Id))
                    continue;
                var key = (cmd.ScoutedAt.GetValueOrDefault(s.Id), hops, s.Id);
                if (best is null || key.CompareTo(best.Value) < 0)
                    best = key;
            }
            if (best is not (_, _, uint next))
                return false;
            sweep = (next, AiPointsPerSweep);
        }
        cmd.Sweeps[ship.ShipId] = sweep;
        AiOrder(team, slot, OrderGoto, 0, sweep.Sector, RandomPatrolPoint(sweep.Sector));
        return true;
    }

    // Is this drone on a sweep? It flies those (it looks around on the way); it only ripcords in earnest.
    private bool AiSweeping(ShipSim s) => AiCommands(s.Team) && _aiCommanders[s.Team].Sweeps.ContainsKey(s.ShipId);

    // Forget the sweeps of scouts that are gone, so their sectors come up for scouting again.
    private static void AiPruneSweeps(AiCommander cmd, List<PigSlot> live)
    {
        foreach (ulong id in cmd.Sweeps.Keys.ToList())
            if (!live.Exists(p => p.Ship!.ShipId == id))
                cmd.Sweeps.Remove(id);
    }

    // Order a drone, unless it is already doing exactly that (re-sending would restart its approach).
    private void AiOrder(byte team, PigSlot slot, byte kind, ulong targetId, uint sector, Vec3 pos)
    {
        ulong shipId = slot.Ship!.ShipId;
        if (_pigOrders.TryGetValue(shipId, out var o) && o.Kind == kind)
        {
            bool same = kind switch
            {
                OrderAttackShip => o.TargetShipId == targetId,
                OrderAttackBase => o.TargetBaseId == targetId,
                _ => o.Sector == sector && !o.EntryHold && (o.Pos - pos).LengthSquared() < 1f,
            };
            if (same)
                return;
        }
        byte targetKind = kind switch
        {
            OrderAttackShip => OrderTargetShip,
            OrderAttackBase => OrderTargetBase,
            _ => OrderTargetPoint,
        };
        EnqueueCommandOrder(AiNoClient, AiCommanderName, team, shipId, targetKind, targetId, sector, pos);
    }

    private void AiRelease(byte team, PigSlot slot)
    {
        ulong shipId = slot.Ship!.ShipId;
        if (_pigOrders.ContainsKey(shipId))
            EnqueueCommandOrder(AiNoClient, AiCommanderName, team, shipId, OrderTargetClear, 0, 0, default);
    }
}
