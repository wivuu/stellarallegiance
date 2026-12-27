using Allegiance.Factions.Model;
using Allegiance.Factions.Resolution;
using StellarAllegiance.Shared;
using static StellarAllegiance.Shared.Vec3;

namespace SimServer.Sim;

// ================================================================================================
// The AI commander: runs a side with NO PILOTS while PIGs are on. Every think it places constructors,
// opens mining sectors, makes at most one purchase and assigns its drones. It acts through the same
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

    private const string AiCommanderName = "AI Commander";
    private const int AiNoClient = -1; // orders and research need an issuer; notices to -1 go nowhere
    private const int AiFirstMiners = 2; // the income everything else waits for

    private sealed class AiCommander
    {
        public bool InCommand;
        public uint? EmptySince; // when the side was first seen without a pilot
        public uint NextThinkTick;
    }

    private AiCommander[] _aiCommanders = NewAiCommanders();
    private HashSet<ushort>? _aiDroneTierTechs;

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

    // StartMatch: a fresh match starts with nobody in command and nothing scouted.
    private void ResetAiCommanders(uint tick)
    {
        _aiCommanders = NewAiCommanders();
    }

    // Runs before PigBrainStep so a handover and the squad launch rules agree within the same tick.
    private void AiCommanderStep(uint tick)
    {
        if (tick % PigBrainEvery != 0)
            return;
        // The same "drones are live" gate PigBrainStep uses, plus the hub's roster.
        bool available = TeamHasPilot is not null && PigsEnabled && _clientInfo.Count > 0;
        for (byte team = 0; team < NumTeams; team++)
        {
            var cmd = _aiCommanders[team];
            if (!available || TeamHasPilot!(team))
            {
                StandDownAiCommander(team, cmd);
                continue;
            }
            cmd.EmptySince ??= tick;
            if (!cmd.InCommand)
            {
                if (tick - cmd.EmptySince.Value < SecondsToTicks(AiTuning.TakeoverSeconds))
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
            BuyMiner(AiFirstMiners)
            || BuyStation(AiWantedResearchStation(team, ts, garrison))
            || BuyMiner(Math.Min(AiTuning.TargetMiners, AiKnownOreRocks(team)))
            || BuyStation(AiWantedOutpost(team, ts, garrison))
            || StartResearch();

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

        bool StartResearch()
        {
            if (AiNextResearch(team, ts) is not (ushort devIndex, ulong hostId))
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
        && ore.OreRemaining > 0f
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
            int hops = World.SectorHops(garrison.SectorId, rock.SectorId);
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
            if (AiOpensResearch(ts, family) && AiFindBuildSite(team, st, garrison, []) is not null)
                best = st;
        }
        return best;
    }

    // The cheapest garrison-class station a constructor can raise, while the team is short of outposts.
    private StationCatalogDef? AiWantedOutpost(byte team, World.TeamState ts, World.BaseSite garrison)
    {
        if (AiConstructorsFor(team, IsForwardBase) > 0)
            return null; // one at a time: the next site depends on where this one ends up
        int have = 0;
        for (int i = 0; i < World.Bases.Count; i++)
            if (World.Bases[i].Team == team && World.BaseHealth[i] > 0f && IsForwardBase(World.Bases[i].BaseTypeId))
                have++;
        if (have >= AiTuning.MaxOutposts)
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
        StationClassOfBaseType(baseType) == (byte)StationClassId.Garrison && !IsWinConditionBase(baseType);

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
            if (c.Team == team && !c.ProducesMiner && stationType(c.BuildStationTypeId))
                n++;
        return n;
    }

    private bool AiOpensResearch(World.TeamState ts, byte family)
    {
        foreach (var dev in Content.Developments)
            if (AiHelpsDrones(dev) && HomeBaseFamilyRoot(dev) == family && !AiOwnsAll(ts, dev.GrantedTechIdx))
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
    private (ushort Dev, ulong BaseId)? AiNextResearch(byte team, World.TeamState ts)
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
            if (upgrades.Count == 0 && !AiHelpsDrones(dev))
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

    // Does a development make this side's drones stronger? It grants a tier they migrate to at launch,
    // or a team-wide stat boost. Everything else (hulls, nanite guns, mines, ripcord, ...) only helps
    // pilots, and an AI-run side has none.
    private bool AiHelpsDrones(DevelopmentDef dev)
    {
        if (dev.Attributes.Length > 0)
            return true;
        _aiDroneTierTechs ??= AiDroneTierTechs();
        foreach (ushort t in dev.GrantedTechIdx)
            if (_aiDroneTierTechs.Contains(t))
                return true;
        return false;
    }

    // Every tech that upgrades something a combat drone launches with and USES: its guns, its rack and
    // its shield. Drones never dispense, boost or cloak, so those lines are left out.
    private HashSet<ushort> AiDroneTierTechs()
    {
        const int maxChain = 8; // WeaponTier's guard against an authored succession cycle
        var techs = new HashSet<ushort>();
        foreach (byte cls in new[] { FlightModel.ClassScout, FlightModel.ClassFighter, FlightModel.ClassBomber })
        {
            foreach (var mount in cls < ClassMuzzles.Length ? ClassMuzzles[cls] : [])
            {
                var w = WeaponDefOrNull(mount.WeaponId);
                for (int i = 0; i < maxChain && w is not null; i++)
                {
                    if (w.IsHealing || !(w.Kind.IsGun() || w.Kind == WeaponKind.Missile))
                        break;
                    var next = WeaponDefOrNull(w.SucceededByWeaponId);
                    if (next is null || next.Mass > w.Mass)
                        break; // never migrated to (WeaponTier.Migrate)
                    techs.UnionWith(w.ObsoletedByTechIdx);
                    w = next;
                }
            }
            if (!ShipDefs.TryGetValue(cls, out var hull))
                continue;
            var part = EquipmentDefOf(hull.DefaultEquipmentFor(EquipmentDef.SlotShield));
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
            if (c.Team != team || c.ProducesMiner || c.State != ConstructorState.Idle || c.Ship is not { Alive: true } ship)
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
    // sectors with a known enemy base; an outpost also skips sectors the team already has a base in.
    private World.Rock? AiFindBuildSite(
        byte team,
        StationCatalogDef station,
        World.BaseSite garrison,
        HashSet<ulong> alsoClaimed
    )
    {
        bool forward = IsForwardBase((byte)station.BaseTypeId);
        World.Rock? best = null;
        (int hops, float d2, ulong id) bestKey = default;
        foreach (var rock in World.Asteroids)
        {
            if ((byte)World.RockClassOf(rock.Id) != station.BuildRockClass || !AiKnowsRock(team, rock.Id))
                continue;
            if (_rocksWithBase.Contains(rock.Id) || alsoClaimed.Contains(rock.Id))
                continue;
            int hops = World.SectorHops(garrison.SectorId, rock.SectorId);
            if (hops < 0)
                continue;
            // Positions are sector-local, so only a same-sector rock has a distance to the garrison.
            float d2 = hops == 0 ? (rock.Pos - garrison.Pos).LengthSquared() : rock.Pos.LengthSquared();
            var key = (hops, d2, rock.Id);
            if (best is not null && key.CompareTo(bestKey) >= 0)
                continue;
            if (AiKnowsEnemyBaseIn(team, rock.SectorId) || (forward && AiHasBaseIn(team, rock.SectorId)))
                continue;
            if (_constructors.Exists(c => c.TargetRockId == rock.Id))
                continue;
            best = rock;
            bestKey = key;
        }
        return best;
    }
}
