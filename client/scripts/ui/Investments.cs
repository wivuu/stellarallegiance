using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using StellarAllegiance.Shared;

namespace StellarAllegiance.Ui;

public enum InvestmentState
{
    Open,
    Running,
    Next, // paid for, waiting for a free place
    Done,
    Locked,
}

// One thing a side can spend credits on, or has: a base, a drone, a piece of research, or an order that is on its way.
public sealed record Investment(string Id, string Name, InvestmentState State, string Status)
{
    public string Group { get; init; } = ""; // the heading it stands under
    public int Depth { get; init; } // how many of the ones above it have to come first
    public InvestmentLook? Look { get; init; }
    public string Description { get; init; } = "";
    public int? Price { get; init; }
    public float Seconds { get; init; }
    public float? Progress { get; init; } // 0 to 1, while something runs
    public IReadOnlyList<(string Name, bool Met)> Needs { get; init; } = [];
    public Func<IEnumerable<string>>? Unlocks { get; init; } // looked up only for the one that is picked
    public string Note { get; init; } = ""; // what the order does, or why there is none
    public (string Text, Action Do)? Order { get; init; }
    public (string Text, Action Do)? Cancel { get; init; }
}

public sealed record InvestmentTab(string Name, IReadOnlyList<Investment> Items);

// ── WHAT A SIDE CAN INVEST IN ────────────────────────────────────────────────
// Reads it all from what the server streams: the bases and drones to build, the research of each kind of base, and what is
// on its way. The server has the last word on every order; the checks here are the same as its own, so that a button that
// can be pressed also does something.
//
// The base an order goes to is the picked one where that can take it, and else the one of ours that can take it soonest.
public sealed class Investments(DefRegistry defs, WorldRenderer world, GameNetClient net)
{
    public const string Construction = "Construction";
    private const string OnTheWay = "On the way";

    private readonly record struct OwnBase(ulong Id, uint Sector, byte Type);

    // Which kind of base researches what. Worked out once the catalog is here, like the server does.
    private Dictionary<byte, byte>? _familyRoots;
    private Dictionary<ushort, byte> _techFamily = [];

    private readonly InvestmentLooks _looks = new(defs);

    // The base picked in the hangar; 0 = none.
    public ulong PickedBase { get; set; }

    private byte Team => world.LocalTeam ?? net.MyTeam;
    private TeamStateStore Side => world.TeamState;

    public static string Credits(int amount) => amount.ToString("N0", CultureInfo.InvariantCulture);

    public static string Clock(float seconds)
    {
        int s = (int)MathF.Ceiling(MathF.Max(0f, seconds));
        return $"{s / 60}:{s % 60:00}";
    }

    public static string Remaining(WorldRenderer world, uint start, uint ticks) =>
        Clock(((long)start + ticks - world.ServerTick) / (float)FlightModel.TickRate);

    // The tab that has the research of this kind of base.
    public string TabOf(byte baseType) => FamilyName(FamilyOf(baseType));

    public IReadOnlyList<InvestmentTab> Read(bool construction, bool research)
    {
        var tabs = new List<InvestmentTab>();
        if (defs.AllStationCatalog().Count == 0)
            return tabs;
        LearnFamilies();
        var ours = world
            .Bases.Known()
            .Where(b => b.Team == Team && b.Alive)
            .Select(b => new OwnBase(b.Id, b.Sector, b.TypeId))
            .ToList();
        if (construction)
            tabs.Add(new(Construction, [.. Orders(), .. Drones(ours), .. Stations(ours)]));
        if (research)
            tabs.AddRange(ResearchTabs(ours));
        return tabs;
    }

    // Why nobody but the commander gets a button; null for the commander.
    private string? NotYours =>
        net.IsCommander ? null
        : net.AiCommandsMyTeam ? "The AI commander decides what your side buys."
        : "Only your commander can order this.";

    private string? TooDear(int price) =>
        Side.CanAfford(Team, price) ? null : $"Your side is {Credits(price - Side.Credits(Team))} credits short.";

    private string Place(OwnBase b) => $"{defs.GetBaseDef(b.Type)?.Name ?? "the base"} in {world.SectorName(b.Sector)}";

    // ---- Construction ------------------------------------------------------------------------------------------------

    // Where a constructor or a miner launches from. The server prefers a headquarters, whatever is picked.
    private OwnBase? Yard(List<OwnBase> ours) =>
        First(
            ours.Where(b => defs.BaseLaunchCapable(b.Type))
                .OrderBy(b => (defs.GetBaseDef(b.Type)?.Headquarters == true ? 0 : 2) + (b.Id == PickedBase ? 0 : 1))
        );

    private static OwnBase? First(IEnumerable<OwnBase> bases) => bases.Select(b => (OwnBase?)b).FirstOrDefault();

    private string? QueueFull(OwnBase at) =>
        Side.BuildQueueLimit > 0 && Side.BuildPipelineCountForBase(at.Id) >= Side.BuildQueueLimit
            ? $"{Place(at)} already has {Side.BuildQueueLimit} orders."
            : null;

    private IEnumerable<Investment> Stations(List<OwnBase> ours)
    {
        foreach (var s in defs.AllStationCatalog())
        {
            // The first garrison is given, and what has no kind of asteroid to stand on is an upgrade, which is research.
            if (s.BaseTypeId == 0 || (s.BaseTypeId >= 1 && s.BuildRockClass == 255))
                continue;
            var (state, status) = Availability(s.RequiredTechIdx, s.RequiredCaps, s.ObsoletedByTechIdx);
            string? why = null;
            (string, Action)? order = null;
            string rock = RockName(s.BuildRockClass);
            if (!IsConstructible(s))
                (state, status) = (InvestmentState.Locked, "Not in the game yet");
            else if (state == InvestmentState.Open)
            {
                var yard = Yard(ours);
                bool found = Side.RockClassDiscovered(Team, s.BuildRockClass);
                why = found
                    ? NotYours ?? TooDear(s.Price) ?? (yard is { } y ? QueueFull(y) : "No base of yours can launch it.")
                    : $"Nobody on your side has found a {rock} asteroid yet.";
                if (!found)
                    (state, status) = (InvestmentState.Locked, $"Needs a {rock} asteroid");
                if (why == null)
                {
                    order = ("Build a constructor", () => net.SendBuildConstructor((byte)s.BaseTypeId, yard!.Value.Id));
                    why = $"It launches from {Place(yard!.Value)}. Then send it to a {rock} asteroid on the map.";
                }
            }
            int coming = Side.ConstructorStates()
                .Count(c => c.Product == BuildProduct.Base && c.StationTypeId == s.BaseTypeId);
            int have = ours.Count(b => FamilyOf(b.Type) == s.BaseTypeId);
            if (state == InvestmentState.Open && coming > 0)
                status = coming > 1 ? $"{coming} on the way" : "One on the way";
            else if (state == InvestmentState.Open && order != null && have > 0)
                status = $"You have {have}";
            yield return new Investment(s.Id, s.Name, state, status)
            {
                Group = "Bases",
                Look = _looks.OfBase(s.BaseTypeId),
                Description = s.Description,
                Price = s.Price,
                Seconds = s.BuildTimeSeconds,
                Needs = Needs(s.RequiredTechIdx, s.RequiredCaps),
                Unlocks = () => UnlockedBy(s),
                Note = why ?? "",
                Order = order,
            };
        }
    }

    private IEnumerable<Investment> Drones(List<OwnBase> ours)
    {
        if (defs.MinerShipDef() is { } miner && Side.MinerCap(Team) is > 0 and var cap)
        {
            int have = Side.MinerCount(Team);
            var yard = Yard(ours);
            // One without a build time is there at once, so it doesn't wait in a queue.
            string? why =
                have >= cap
                    ? "Your side has as many as it may have."
                    : NotYours ?? TooDear(miner.Cost) ?? (miner.OrderTimeSeconds > 0 && yard is { } y ? QueueFull(y) : null);
            byte hull = defs.BestHullOf(Team, miner.ClassId, Side);
            string model = defs.TryGetShipDef(hull, out var best) ? best.Name : miner.Name;
            yield return new Investment("miner", "Miner", InvestmentState.Open, $"{have} of {cap} in service")
            {
                Group = "Drones",
                Look = _looks.OfHull(hull),
                Description =
                    "Looks for helium-3 by itself, mines it and brings it to your bases, which pays your side. "
                    + $"A lost one is not replaced. You get a {model}.",
                Price = miner.Cost,
                Seconds = miner.OrderTimeSeconds,
                Note = why ?? "",
                Order = why == null ? ("Buy a miner", () => net.SendBuyMiner(yard?.Id ?? 0)) : null,
            };
        }

        var drones = defs.AllDrones();
        for (int i = 0; i < drones.Count; i++)
        {
            var d = drones[i];
            byte index = (byte)i;
            var (state, status) = Availability(d.RequiredTechIdx, d.RequiredCaps, d.ObsoletedByTechIdx);
            string? why = null;
            (string, Action)? order = null;
            if (state == InvestmentState.Open)
            {
                var yard = First(
                    ours.Where(b => defs.HullMayLaunchFrom(d.ClassId, b.Type) && defs.BaseLaunchCapable(b.Type))
                        .OrderBy(b => b.Id == PickedBase ? -1 : Side.BuildPipelineCountForBase(b.Id))
                );
                if (yard is { } y)
                    why = NotYours ?? TooDear(d.Price) ?? QueueFull(y);
                else
                    status = why = $"Launches from: {defs.LaunchMaskNames(d.ClassId)}";
                if (why == null)
                {
                    order = ($"Buy a {d.Name}", () => net.SendBuyDrone(index, yard!.Value.Id));
                    why = $"It launches from {Place(yard!.Value)}. Then send it where you want it on the map.";
                }
            }
            yield return new Investment("drone" + i, d.Name, state, status)
            {
                Group = "Drones",
                Look = _looks.OfHull(d.ClassId),
                Description = d.Description,
                Price = d.Price,
                Seconds = d.BuildTimeSeconds,
                Needs = Needs(d.RequiredTechIdx, d.RequiredCaps),
                Note = why ?? "",
                Order = order,
            };
        }
    }

    // What has been paid for and is being built, waits for its turn, or flies to where it is needed.
    private IEnumerable<Investment> Orders()
    {
        foreach (var c in Side.ConstructorStates())
        {
            ulong id = c.Id;
            string name = c.Product switch
            {
                BuildProduct.Miner => "Miner",
                BuildProduct.Base => defs.AllStationCatalog().FirstOrDefault(s => s.BaseTypeId == c.StationTypeId)?.Name
                    ?? "Base",
                _ => defs.GetDrone(c.StationTypeId)?.Name ?? "Drone",
            };
            bool forBase = c.Product == BuildProduct.Base;
            string left = Remaining(world, c.StartTick, c.DurationTicks);
            // The numbers are the server's ConstructorState.
            var (state, status, timed) = c.State switch
            {
                0 => (
                    InvestmentState.Running,
                    forBase ? $"Constructor ready in {left}" : $"In production, {left} left",
                    true
                ),
                1 => (InvestmentState.Open, forBase ? "Constructor waits for orders" : "Waits for orders", false),
                2 => (InvestmentState.Running, "Constructor on its way", false),
                3 => (InvestmentState.Running, $"On its way to {world.SectorName((uint)c.TargetId)}", false),
                4 => (InvestmentState.Running, "Lining up with the asteroid", true),
                5 => (InvestmentState.Running, "Closing in on the asteroid", false),
                6 => (InvestmentState.Running, "Digging into the asteroid", false),
                8 => (InvestmentState.Next, "Waits for its turn", false),
                _ => (InvestmentState.Running, $"Under construction, {left} left", true),
            };
            yield return new Investment("order" + id, name, state, status)
            {
                Group = OnTheWay,
                Look = c.Product switch
                {
                    BuildProduct.Miner => defs.MinerShipDef() is { } miner ? _looks.OfHull(miner.ClassId) : null,
                    BuildProduct.Base => _looks.OfBase(c.StationTypeId),
                    _ => defs.GetDrone(c.StationTypeId) is { } drone ? _looks.OfHull(drone.ClassId) : null,
                },
                Progress = timed ? Side.ConstructorProgress(c.StartTick, c.DurationTicks) : null,
                Note = c.State == 1 ? "Open the map, pick it and give it an order." : "",
                Cancel =
                    c.State is 0 or 8 && net.IsCommander
                        ? ("Cancel it for a refund", () => net.SendCancelConstructor(id))
                        : null,
            };
        }
    }

    // ---- Research ----------------------------------------------------------------------------------------------------

    // Only the kinds of base the side has: without one, nothing in its tab could be ordered.
    private IEnumerable<InvestmentTab> ResearchTabs(List<OwnBase> ours)
    {
        var have = ours.Select(b => FamilyOf(b.Type)).ToHashSet();
        var devs = defs.AllDevelopments();
        foreach (
            var family in Enumerable
                .Range(0, devs.Count)
                .Select(i => (Index: (ushort)i, Dev: devs[i]))
                .GroupBy(d => HomeFamily(d.Dev))
                .Where(g => have.Contains(g.Key))
                .OrderBy(g => g.Key)
        )
            yield return new(
                FamilyName(family.Key),
                [
                    .. family
                        .GroupBy(d => d.Dev.Group.Length > 0 ? d.Dev.Group : "Research")
                        .SelectMany(g => InOrder([.. g]))
                        .Select(d => Research(d.Index, d.Dev, d.Depth, family.Key, ours)),
                ]
            );
    }

    // What has to come first stands above what it opens.
    private static List<(ushort Index, DevelopmentDef Dev, int Depth)> InOrder(
        List<(ushort Index, DevelopmentDef Dev)> group
    )
    {
        var parents = group.ToDictionary(
            d => d.Index,
            d =>
                group
                    .Where(p => p.Index != d.Index && p.Dev.GrantedTechIdx.Intersect(d.Dev.RequiredTechIdx).Any())
                    .Select(p => (ushort?)p.Index)
                    .FirstOrDefault()
        );
        var ordered = new List<(ushort, DevelopmentDef, int)>();
        Add(null, 0);
        // Two that need each other hang on neither end.
        ordered.AddRange(group.Where(d => !ordered.Exists(o => o.Item1 == d.Index)).Select(d => (d.Index, d.Dev, 0)));
        return ordered;

        void Add(ushort? parent, int depth)
        {
            foreach (var d in group.Where(d => parents[d.Index] == parent))
            {
                ordered.Add((d.Index, d.Dev, depth));
                Add(d.Index, depth + 1);
            }
        }
    }

    private Investment Research(ushort index, DevelopmentDef dev, int depth, byte family, List<OwnBase> ours)
    {
        var (state, status) = Availability(dev.RequiredTechIdx, dev.RequiredCaps, dev.ObsoletedByTechIdx);
        float? progress = null;
        string note = "";
        (string, Action)? order = null;
        (string, Action)? cancel = null;

        if (IsResearched(index, dev))
            (state, status) = (InvestmentState.Done, "Finished");
        else if (RunningAt(index) is var (at, start, ticks))
        {
            (state, status) = (InvestmentState.Running, $"In research, {Remaining(world, start, ticks)} left");
            progress = Side.ResearchProgress(start, ticks);
            note = $"At {NameOf(at)}.";
            if (net.IsCommander)
                cancel = ("Cancel it", () => net.SendResearch(1, at, index));
        }
        else if (
            Side.AllResearch().Where(r => r.Value.OnDeck == index).Select(r => (ulong?)r.Key).FirstOrDefault() is { } waits
        )
        {
            (state, status) = (InvestmentState.Next, "Next in line");
            note = $"At {NameOf(waits)}.";
            if (net.IsCommander)
                cancel = ("Take it out of the line", () => net.SendResearch(2, waits, index));
        }
        else if (state == InvestmentState.Open)
        {
            // An upgrade changes the very base it is researched at, so only the kind it applies to will do.
            var upgrade = dev.UpgradeScope == DevelopmentDef.UpgradeScopeSingle ? UpgradesFrom(dev) : null;
            var host = First(
                ours.Where(b => upgrade is var (type, _) ? b.Type == type : FamilyOf(b.Type) == family)
                    .OrderBy(b => (Load(b) == 2, b.Id != PickedBase, Load(b), b.Id))
            );
            if (host is not { } h)
            {
                state = InvestmentState.Locked;
                note = status = $"Needs a {(upgrade is var (_, name) ? name : FamilyName(family))}";
            }
            else if ((NotYours ?? TooDear(dev.Price)) is { } why)
                note = why;
            else if (Load(h) == 2)
                note = $"{Place(h)} is busy and has one waiting already.";
            else
            {
                order = (Load(h) == 0 ? "Start research" : "Research it next", () => net.SendResearch(0, h.Id, index));
                note =
                    (Load(h) == 0 ? $"At {Place(h)}." : $"{Place(h)} is busy and starts it after that.")
                    + (upgrade != null ? " That base gets the upgrade." : "");
            }
        }
        return new Investment("dev" + index, dev.Name, state, status)
        {
            Group = dev.Group.Length > 0 ? dev.Group : "Research",
            Depth = depth,
            Look = _looks.OfResearch(
                dev,
                dev.UpgradeScope == DevelopmentDef.UpgradeScopeSingle && UpgradesFrom(dev) is var (from, _)
                    ? defs.AllStationCatalog().First(s => s.BaseTypeId == from).SuccessorBaseTypeId
                    : -1
            ),
            Description = dev.Description,
            Price = dev.Price,
            Seconds = dev.BuildTimeSeconds,
            Progress = progress,
            Needs = Needs(dev.RequiredTechIdx, dev.RequiredCaps),
            Unlocks = () => UnlockedBy(dev),
            Note = note,
            Order = order,
            Cancel = cancel,
        };

        string NameOf(ulong id) => First(ours.Where(b => b.Id == id)) is { } b ? Place(b) : "another base";
    }

    // 0 = has a free place, 1 = busy but can take one more to start next, 2 = full.
    private int Load(OwnBase b)
    {
        var at = Side.ResearchAt(b.Id);
        int places = Math.Max(1, (int)(defs.GetBaseDef(b.Type)?.ResearchSlots ?? 1));
        return (at?.Active.Length ?? 0) < places ? 0
            : at?.OnDeck == null ? 1
            : 2;
    }

    private bool IsResearched(ushort index, DevelopmentDef dev) =>
        Side.HasCompleted(Team, index)
        // One that only opens things is no longer on offer once the side has them all, from the start or from a base.
        || (
            dev.TechOnly
            && (dev.GrantedTechIdx.Length > 0 || dev.GrantedCaps.Length > 0)
            && Side.HasAll(Team, dev.GrantedTechIdx, dev.GrantedCaps)
        );

    private (ulong Base, uint Start, uint Ticks)? RunningAt(ushort index)
    {
        foreach (var (id, research) in Side.AllResearch())
        foreach (var a in research.Active)
            if (a.DevIndex == index)
                return (id, a.StartTick, a.DurationTicks);
        return null;
    }

    // ---- What it takes and what it opens -----------------------------------------------------------------------------

    // Whether this side can build the base now.
    public static bool IsAvailable(TeamStateStore side, byte team, StationCatalogDef s) =>
        !s.ObsoletedByTechIdx.Any(t => side.OwnsTech(team, t)) && side.HasAll(team, s.RequiredTechIdx, s.RequiredCaps);

    // Whether the game has the base at all, and not only its entry in the catalog.
    public static bool IsConstructible(StationCatalogDef s) => s.BaseTypeId >= 1;

    private (InvestmentState, string) Availability(ushort[] techs, byte[] caps, ushort[] obsoletedBy)
    {
        if (obsoletedBy.Any(t => Side.OwnsTech(Team, t)))
            return (InvestmentState.Done, "Replaced by something better");
        string? missing = Needs(techs, caps).Where(n => !n.Met).Select(n => n.Name).FirstOrDefault();
        return missing == null ? (InvestmentState.Open, "") : (InvestmentState.Locked, $"Needs {missing}");
    }

    private List<(string Name, bool Met)> Needs(ushort[] techs, byte[] caps) =>
        [
            .. techs.Select(t => (defs.GetTech(t)?.Name ?? $"Tech {t}", Side.OwnsTech(Team, t))),
            // That there is a base goes without saying.
            .. caps.Where(c => c != (byte)CapabilityId.Base || !Side.OwnsCap(Team, c))
                .Select(c => (CapName(c), Side.OwnsCap(Team, c))),
        ];

    private IEnumerable<string> UnlockedBy(StationCatalogDef s) =>
        s
            .GrantedCaps.Select(CapName)
            .Concat(
                defs.AllStationCatalog()
                    .Where(o =>
                        o.Id != s.Id
                        && (Opens(s.GrantedTechIdx, o.RequiredTechIdx) || o.RequiredCaps.Intersect(s.GrantedCaps).Any())
                    )
                    .Select(o => o.Name)
            )
            .Concat(defs.BuildableShips().Where(h => Opens(s.GrantedTechIdx, h.RequiredTechIdx)).Select(h => h.Name))
            .Distinct();

    private IEnumerable<string> UnlockedBy(DevelopmentDef dev) =>
        dev
            .Attributes.Select(m => $"{InvestmentLooks.AttributeName(m.Attr)} {MathF.Round((m.Mult - 1f) * 100f):+0;-0;+0}%")
            .Concat(
                defs.AllDevelopments()
                    .Where(d => d.Id != dev.Id && Opens(dev.GrantedTechIdx, d.RequiredTechIdx))
                    .Select(d => d.Name)
            )
            .Concat(defs.AllStationCatalog().Where(s => Opens(dev.GrantedTechIdx, s.RequiredTechIdx)).Select(s => s.Name))
            .Concat(defs.BuildableShips().Where(h => Opens(dev.GrantedTechIdx, h.RequiredTechIdx)).Select(h => h.Name))
            .Concat(defs.AllWeapons().Where(w => Opens(dev.GrantedTechIdx, w.RequiredTechIdx)).Select(w => w.Name))
            .Concat(defs.AllEquipment().Where(e => Opens(dev.GrantedTechIdx, e.RequiredTechIdx)).Select(e => e.Name))
            .Distinct();

    private static bool Opens(ushort[] granted, ushort[] required) => required.Any(granted.Contains);

    public static string CapName(byte cap) =>
        (CapabilityId)cap switch
        {
            CapabilityId.Base => "a base",
            CapabilityId.ShipyardAllowed => "Shipyard",
            CapabilityId.ExpansionAllowed => "Expansion",
            CapabilityId.TacticalAllowed => "Tactical",
            CapabilityId.SupremacyAllowed => "Supremacy",
            _ => $"Capability {cap}",
        };

    private static string RockName(byte rock) =>
        rock switch
        {
            0 => "carbonaceous",
            1 => "silicon",
            2 => "uranium",
            3 => "helium-3",
            4 => "regolith",
            _ => "suitable",
        };

    // ---- Which kind of base researches what (the same as Simulation.Research.cs) --------------------------------------

    private byte FamilyOf(byte type) => _familyRoots?.GetValueOrDefault(type, type) ?? type;

    private string FamilyName(byte root) => defs.GetBaseDef(root)?.Name ?? "Research";

    // A family is a base type and everything it can be upgraded to.
    private void LearnFamilies()
    {
        if (_familyRoots != null)
            return;
        var catalog = defs.AllStationCatalog().Where(s => s.BaseTypeId >= 0).ToList();
        var before = new Dictionary<byte, byte>();
        foreach (var s in catalog.Where(s => s.SuccessorBaseTypeId >= 0))
            before[(byte)s.SuccessorBaseTypeId] = (byte)s.BaseTypeId;
        _familyRoots = [];
        foreach (var s in catalog)
        {
            byte root = (byte)s.BaseTypeId;
            var seen = new HashSet<byte> { root };
            while (before.TryGetValue(root, out byte earlier) && seen.Add(earlier))
                root = earlier;
            _familyRoots[(byte)s.BaseTypeId] = root;
        }

        // A tech belongs to the family that gives it: with the base itself, or with an upgrade researched there.
        _techFamily = [];
        foreach (var s in catalog)
        foreach (ushort t in s.GrantedTechIdx)
            _techFamily[t] = FamilyOf((byte)s.BaseTypeId);
        foreach (var d in defs.AllDevelopments().Where(d => d.UpgradeScope == DevelopmentDef.UpgradeScopeSingle))
            if (UpgradesFrom(d) is var (type, _))
                foreach (ushort t in d.GrantedTechIdx)
                    _techFamily[t] = FamilyOf(type);
    }

    // What needs nothing but a base is garrison research.
    private byte HomeFamily(DevelopmentDef dev)
    {
        if (dev.UpgradeScope == DevelopmentDef.UpgradeScopeSingle && UpgradesFrom(dev) is var (type, _))
            return FamilyOf(type);
        foreach (ushort t in dev.RequiredTechIdx)
            if (_techFamily.TryGetValue(t, out byte family))
                return family;
        return 0;
    }

    // The kind of base an upgrade applies to: the one whose next tier needs what this gives.
    private (byte Type, string Name)? UpgradesFrom(DevelopmentDef dev)
    {
        var catalog = defs.AllStationCatalog();
        foreach (var from in catalog.Where(s => s.BaseTypeId >= 0 && s.SuccessorBaseTypeId >= 0))
            if (
                catalog.Any(to => to.BaseTypeId == from.SuccessorBaseTypeId && Opens(dev.GrantedTechIdx, to.RequiredTechIdx))
            )
                return ((byte)from.BaseTypeId, from.Name);
        return null;
    }
}
