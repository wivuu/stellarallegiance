using System.Collections.Generic;
using System.Linq;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;
using StellarAllegiance.Ui;

// What the mouse is on in the command map: a sector of the small map, a ship, base or rock (as in TargetMarkers.FocusedId),
// a gate, or just a place on the grid. Nothing of that = the empty sky.
public readonly record struct MapAim(uint? Sector = null, ulong Entity = 0, bool Gate = false, bool Place = false);

// The command map in words: our ship and our target for the panels at its left edge, and what a right-click would order.
// The refusals are the server's own (Simulation.Orders), said before the click.
internal sealed class MapWords(WorldRenderer world, GameNetClient net, DefRegistry defs)
{
    private enum Role
    {
        Pilot,
        Fighter,
        Miner,
        Constructor,
        Layer,
        Carrier,
    }

    // ---- The panels ---------------------------------------------------------

    public MapReadout.Panel? OurShip()
    {
        if (HudSubject.Resolve(world, defs) is not { } me)
            return null;
        var gauges = new List<MapReadout.Gauge> { Armor(me.Health, me.MaxHealth) };
        if (me.MaxShield > 0f)
            gauges.Add(Share("Shield", me.Shield, me.MaxShield, DesignTokens.GaugeShield));
        if (me.ShowEnergy)
            gauges.Add(Share("Energy", me.Energy, me.MaxEnergy, DesignTokens.GaugeEnergy));
        if (me.HasAfterburner && me.MaxFuel > 0f)
            gauges.Add(Share("Fuel", me.Fuel, me.MaxFuel, DesignTokens.GaugeFuel, blocks: true));
        if (me.ShowAmmo && me.MaxAmmo > 0)
            gauges.Add(new("Ammo", (float)me.Ammo / me.MaxAmmo, $"{me.Ammo}", DesignTokens.GaugeAmmo, Blocks: true));
        string hull =
            me.IsPod ? "Escape pod"
            : defs.TryGetShipDef(me.ClassId, out ShipClassDef def) ? def.Name
            : "";
        var facts = new List<(string, string)> { ("Speed", $"{me.Velocity.Length():0} u/s") };
        if (me.Pilot is not null && ShipController.ApEngagedLocal)
            facts.Add(("Autopilot", "On"));
        return new(
            me.IsGunner ? "The ship you ride" : "Your ship",
            hull,
            "",
            DesignTokens.FactionText(ShipRenderer.ShipTeamOf(me.Node)),
            gauges,
            facts
        );
    }

    public MapReadout.Panel? OurTarget()
    {
        ulong id = TargetMarkers.FocusedId;
        const string title = "Your target";
        if (id == 0)
            return null;
        if (GameContent.IsBaseLock(id))
        {
            if (world.Bases.Info(GameContent.BaseIdOf(id)) is not { } b || defs.GetBaseDef(b.TypeId) is not { } def)
                return null;
            var gauges = new List<MapReadout.Gauge> { Armor(b.HealthFrac, 1f) };
            if (def.MaxShield > 0f)
                gauges.Add(Share("Shield", b.ShieldFrac, 1f, DesignTokens.GaugeShield));
            return new(title, def.Name, net.TeamNameOf(b.Team), DesignTokens.FactionText(b.Team), gauges, Range(b.Node));
        }
        if (GameContent.IsAsteroidFocus(id))
        {
            ulong rockId = GameContent.AsteroidIdOf(id);
            if (
                !world.Asteroids.Nodes.TryGetValue(rockId, out var node)
                || world.Asteroids.GetAsteroid(rockId) is not { } rock
            )
                return null;
            var gauges = new List<MapReadout.Gauge>();
            if (rock.RockClass == (byte)RockClass.Helium3 && rock.OreCapacity > 0f)
                gauges.Add(Share("Ore", rock.OrePct, 100f, MarkerDraw.RockGlyphColor(rock.RockClass), blocks: true));
            var facts = Range(node);
            int miners = world.Mining.MinersOn(rockId);
            if (miners > 0)
                facts.Add(("Miners", $"{miners} at work"));
            return new(title, TargetMarkers.RockClassName(rock.RockClass), "asteroid", DesignTokens.TextHi, gauges, facts);
        }
        if (!world.Ships.Nodes.TryGetValue(id, out var n) || n is not RemoteShip ship)
            return null;
        var state = new List<MapReadout.Gauge>();
        if (ship.MaxHealth > 0f)
            state.Add(Armor(ship.Health, ship.MaxHealth));
        if (ship.MaxShield > 0f)
            state.Add(Share("Shield", ship.Shield, ship.MaxShield, DesignTokens.GaugeShield));
        var about = Range(ship);
        about.Add(("Speed", $"{ship.Velocity.Length():0} u/s"));
        return new(
            title,
            TargetPane.NameOf(ship, defs),
            TargetPane.HullOf(ship, defs),
            DesignTokens.FactionText(ship.Team),
            state,
            about
        );
    }

    private static MapReadout.Gauge Armor(float value, float full)
    {
        float share = full > 0f ? value / full : 0f;
        return new("Armor", share, HudDraw.Percent(share), HudDraw.Armor(share), Blocks: true);
    }

    private static MapReadout.Gauge Share(string name, float value, float full, Color color, bool blocks = false)
    {
        float share = full > 0f ? value / full : 0f;
        return new(name, share, HudDraw.Percent(share), color, blocks);
    }

    // How far, or in which sector it is: each has its own center.
    private List<(string Name, string Text)> Range(Node3D node)
    {
        uint sector = SectorView.SectorOf(node, world.LocalSector);
        if (sector != world.LocalSector)
            return [("Sector", world.SectorName(sector))];
        return HudSubject.Resolve(world, defs) is { } me
            ? [("Range", $"{me.Origin.DistanceTo(node.GlobalPosition):0} u")]
            : [];
    }

    // ---- The orders ---------------------------------------------------------

    // Who gets it, what a right-click at `aim` tells them, and whether they would refuse.
    public (string Who, string What, bool Refused) Order(
        IReadOnlyList<ulong> ids,
        bool me,
        in MapAim aim,
        OrderVerb verb,
        bool ripcord
    )
    {
        var ships = ids.Select(world.Ships.FriendlyShipById).OfType<RemoteShip>().ToList();
        if (ships.Count == 0)
            return ("Your ship", ToUs(aim, ripcord), false);
        string who =
            ships.Count == 1 ? TargetPane.NameOf(ships[0], defs)
            : ships.All(s => s.IsMiner) ? $"{ships.Count} miners"
            : $"{ships.Count} ships";
        if (me)
            who = $"You and {(ships.Count == 1 ? who : $"the {who}")}";
        if (!net.IsCommander && ships.Any(s => RoleOf(s) != Role.Pilot))
            return (who, "Only your commander gives orders to AI ships", true);
        var roles = ships.Select(RoleOf).Distinct().ToList();
        var (what, refused) = ToThem(roles.Count == 1 ? roles[0] : Role.Pilot, ships[0], aim, verb);
        return (who, what, refused);
    }

    private Role RoleOf(RemoteShip s) =>
        s.PilotName.Length > 0 ? Role.Pilot
        : s.IsMiner ? Role.Miner
        : s.Kind == ShipKind.Carrier ? Role.Carrier
        : !s.IsConstructor ? Role.Fighter
        : world.TeamState.DroneIndexForShip(s.ShipId) is byte drone && defs.GetDrone(drone)?.Product == BuildProduct.Layer
            ? Role.Layer
        : Role.Constructor;

    private string ToUs(in MapAim aim, bool ripcord)
    {
        if (aim.Sector is { } sector)
            return ripcord ? $"ripcord to {world.SectorName(sector)}" : $"fly to {world.SectorName(sector)}";
        if (aim.Entity == 0)
            return aim.Place ? "fly here" : "";
        if (GameContent.IsBaseLock(aim.Entity) && world.Bases.Info(GameContent.BaseIdOf(aim.Entity)) is { } b)
        {
            bool dock =
                world.Ships.LocalShip is { } ship
                && ship.Team == b.Team
                && defs.HullMayLaunchFrom(ship.IsPod ? DefRegistry.PodClassId : (byte)ship.Class, b.TypeId);
            return $"{(dock ? "dock at" : "fly to")} {BaseName(b.TypeId)}";
        }
        return GameContent.IsAsteroidFocus(aim.Entity) ? $"fly to {RockName(aim.Entity)}" : $"follow {ShipName(aim.Entity)}";
    }

    private (string Text, bool Refused) ToThem(Role role, RemoteShip first, in MapAim aim, OrderVerb verb)
    {
        if (role is not (Role.Pilot or Role.Fighter) && verb == OrderVerb.Defend)
            verb = OrderVerb.GoTo; // the others only go there
        if (aim.Sector is { } sector)
            return (
                role == Role.Miner ? $"mine in {world.SectorName(sector)}"
                : verb == OrderVerb.Defend ? $"defend {world.SectorName(sector)}"
                : $"go to {world.SectorName(sector)}",
                false
            );
        if (aim.Entity == 0)
            return (
                !aim.Place ? ""
                : role == Role.Miner ? "fly here and mine what is near"
                : role != Role.Layer ? (verb == OrderVerb.Defend ? "defend this place" : "go here")
                : aim.Gate ? "set up at this gate"
                : "set up here",
                false
            );
        if (GameContent.IsAsteroidFocus(aim.Entity))
            return ToRock(role, first, aim.Entity, verb);

        bool isBase = GameContent.IsBaseLock(aim.Entity);
        var site = isBase ? world.Bases.Info(GameContent.BaseIdOf(aim.Entity)) : null;
        string name = site is { } b ? BaseName(b.TypeId) : ShipName(aim.Entity);
        bool ours = site is { } at ? at.Team == first.Team : world.Ships.FriendlyShipById(aim.Entity) != null;
        return (role, isBase, ours) switch
        {
            (Role.Miner, true, true) => ($"unload at {name}", false),
            (Role.Miner, _, false) => ("Miners don't fight", true),
            (Role.Miner, _, _) => ("Miners only mine and unload", true),
            (Role.Constructor or Role.Layer, _, _) => ("Constructors only build and move", true),
            (Role.Carrier, _, false) => ("Carriers don't attack", true),
            (Role.Carrier, true, true) => ($"hold at {name}", false),
            (Role.Carrier, _, _) => ($"form up on {name}", false),
            (Role.Fighter, _, _) when verb == OrderVerb.Capture => ("Only a transport can capture a station", true),
            (Role.Fighter, _, _) when verb == OrderVerb.Repair => ("AI fighters have no nanite gun to repair with", true),
            _ => ($"{OrderVerbs.NameOf(verb).ToLowerInvariant()} {name}", false),
        };
    }

    private (string Text, bool Refused) ToRock(Role role, RemoteShip first, ulong entity, OrderVerb verb)
    {
        var rock = world.Asteroids.GetAsteroid(GameContent.AsteroidIdOf(entity));
        string name = RockName(entity);
        if (role == Role.Miner)
            return rock?.RockClass != (byte)RockClass.Helium3 ? ("Miners only take Helium-3", true)
                : rock.OreCapacity > 0f && rock.OrePct <= 0 ? ("This asteroid is mined out", true)
                : ($"mine {name}", false);
        if (role != Role.Constructor)
            return (
                verb == OrderVerb.Defend ? $"defend {name}"
                : role == Role.Pilot ? $"go to {name}"
                : $"hold near {name}",
                false
            );
        var station = world
            .TeamState.ConstructorStates()
            .Where(c => c.ShipId == first.ShipId)
            .Select(c => defs.AllStationCatalog().FirstOrDefault(s => s.BaseTypeId == c.StationTypeId))
            .FirstOrDefault();
        if (station is null)
            return ("build here", false);
        return station.BuildRockClass != 255 && station.BuildRockClass != rock?.RockClass
            ? ($"{station.Name} needs a {TargetMarkers.RockClassName(station.BuildRockClass)} asteroid", true)
            : ($"build {station.Name} here", false);
    }

    private string BaseName(byte type) => defs.GetBaseDef(type) is { Name.Length: > 0 } def ? def.Name : "this station";

    private string ShipName(ulong id) =>
        world.Ships.Nodes.TryGetValue(id, out var n) && n is RemoteShip s ? TargetPane.NameOf(s, defs) : "this ship";

    private string RockName(ulong entity) =>
        world.Asteroids.GetAsteroid(GameContent.AsteroidIdOf(entity)) is { } rock
            ? $"this {TargetMarkers.RockClassName(rock.RockClass)} asteroid"
            : "this asteroid";
}
