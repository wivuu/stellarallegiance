using Microsoft.Extensions.Logging;

namespace SimServer;

// Sim-layer log messages: Simulation (1400–1409), World (1410), salvage (1411–1414), crew
// (1415–1419), equipment + cargo spawn validation (1420–1424), AI commander (1425–1427). See Log.Server.cs for the map.
internal static partial class Log
{
    [LoggerMessage(EventId = 1401, Level = LogLevel.Information, Message = "match started")]
    public static partial void MatchStarted(ILogger logger);

    [LoggerMessage(
        EventId = 1402,
        Level = LogLevel.Warning,
        Message = "spawn cargo {CargoId} is not a dispenser cargo — using hull default"
    )]
    public static partial void SpawnCargoNotDispenser(ILogger logger, uint cargoId);

    [LoggerMessage(
        EventId = 1403,
        Level = LogLevel.Warning,
        Message = "spawn cargo payload {Used} exceeds capacity {Capacity} — using hull default"
    )]
    public static partial void SpawnCargoPayloadExceeds(ILogger logger, float used, float capacity);

    [LoggerMessage(EventId = 1408, Level = LogLevel.Information, Message = "match ended")]
    public static partial void MatchEnded(ILogger logger);

    [LoggerMessage(
        EventId = 1404,
        Level = LogLevel.Information,
        Message = "match world: map '{Map}' seed={Seed} (reproduce this layout with --seed {Seed})"
    )]
    public static partial void MatchWorldSeed(ILogger logger, string map, ulong seed);

    [LoggerMessage(
        EventId = 1405,
        Level = LogLevel.Warning,
        Message = "spawn mount override hp {HpIndex} -> weapon {WeaponId} is invalid for class {Cls} — using authored loadout"
    )]
    public static partial void SpawnMountInvalid(ILogger logger, byte hpIndex, uint weaponId, byte cls);

    [LoggerMessage(
        EventId = 1406,
        Level = LogLevel.Warning,
        Message = "spawn mount override weapon {WeaponId} is tech-locked for team {Team} — using authored loadout"
    )]
    public static partial void SpawnMountTechLocked(ILogger logger, uint weaponId, byte team);

    [LoggerMessage(
        EventId = 1407,
        Level = LogLevel.Warning,
        Message = "spawn loadout payload {Used} exceeds capacity {Capacity} — using authored loadout"
    )]
    public static partial void SpawnLoadoutPayloadExceeds(ILogger logger, float used, float capacity);

    [LoggerMessage(
        EventId = 1416,
        Level = LogLevel.Warning,
        Message = "spawn with {Count} spares, more than hull {Cls} has room for — using authored loadout"
    )]
    public static partial void SpawnTooManySpares(ILogger logger, int count, byte cls);

    [LoggerMessage(
        EventId = 1417,
        Level = LogLevel.Warning,
        Message = "spawn spare invalid (kind={Kind} item={ItemId} on hull {Cls}) — using authored loadout"
    )]
    public static partial void SpawnSpareInvalid(ILogger logger, byte kind, uint itemId, byte cls);

    [LoggerMessage(
        EventId = 1409,
        Level = LogLevel.Warning,
        Message = "spawn cargo {CargoId} is fuel but class {Cls} has no fuel model — using authored loadout"
    )]
    public static partial void SpawnFuelCargoOnFuellessHull(ILogger logger, uint cargoId, byte cls);

    [LoggerMessage(EventId = 1410, Level = LogLevel.Information, Message = "rock hulls loaded: {Loaded}/{Total}")]
    public static partial void RockHullsLoaded(ILogger logger, int loaded, int total);

    // ---- Wreck salvage (Simulation.Salvage.cs) ----
    // Debug level: a busy match drops several items per kill, so these must not flood an
    // Information-level server log — the drop smoke turns them on deliberately.
    [LoggerMessage(
        EventId = 1411,
        Level = LogLevel.Debug,
        Message = "[salvage] drop ship={ShipId} sector={Sector} kind={Kind} item={ItemId} count={Count}"
    )]
    public static partial void SalvageDropped(ILogger logger, ulong shipId, uint sector, byte kind, uint itemId, byte count);

    [LoggerMessage(
        EventId = 1412,
        Level = LogLevel.Debug,
        Message = "[salvage] pickup ship={ShipId} item={SalvageId} kind={Kind} def={ItemId} count={Count}"
    )]
    public static partial void SalvagePickedUp(
        ILogger logger,
        ulong shipId,
        ulong salvageId,
        byte kind,
        uint itemId,
        byte count
    );

    [LoggerMessage(
        EventId = 1413,
        Level = LogLevel.Debug,
        Message = "[salvage] reject ship={ShipId} item={SalvageId}: {Reason}"
    )]
    public static partial void SalvageRejected(ILogger logger, ulong shipId, ulong salvageId, string reason);

    [LoggerMessage(
        EventId = 1414,
        Level = LogLevel.Debug,
        Message = "[salvage] sector {Sector} at cap {Cap} — expiring oldest item {SalvageId}"
    )]
    public static partial void SalvageSectorCap(ILogger logger, uint sector, ulong salvageId, int cap);

    [LoggerMessage(
        EventId = 1415,
        Level = LogLevel.Warning,
        Message = "turret station {Slot} pick {WeaponId} is invalid for class {Cls} — using the authored gun"
    )]
    public static partial void TurretPickInvalid(ILogger logger, int slot, uint weaponId, byte cls);

    [LoggerMessage(
        EventId = 1416,
        Level = LogLevel.Warning,
        Message = "turret station pick {WeaponId} on class {Cls} is not researched — using the authored gun"
    )]
    public static partial void TurretPickTechLocked(ILogger logger, uint weaponId, byte cls);

    [LoggerMessage(
        EventId = 1417,
        Level = LogLevel.Information,
        Message = "[crew] captain {OldClientId} left — client {NewClientId} (T{Seat}) promoted to captain of ship {ShipId}"
    )]
    public static partial void CrewCaptainPromoted(ILogger logger, int oldClientId, int newClientId, int seat, ulong shipId);

    [LoggerMessage(
        EventId = 1418,
        Level = LogLevel.Information,
        Message = "[crew] captain {OldClientId} left ship {ShipId}: no promotion ({Reason})"
    )]
    public static partial void CrewCaptainLeftNoPromotion(ILogger logger, int oldClientId, ulong shipId, string reason);

    [LoggerMessage(
        EventId = 1419,
        Level = LogLevel.Information,
        Message = "[crew] captain {CaptainClientId} crew unbound from ship {ShipId}: {Reason}"
    )]
    public static partial void CrewUnbound(ILogger logger, int captainClientId, ulong shipId, string reason);

    // ---- Equipment + ammo spawn validation (Simulation.Equipment.cs / ResolveLoadout) ----
    // Warnings like the mount/cargo rejections above: only a hacked or buggy client sends these (the
    // hangar gates slot, part, tech and hull before it sends), and each reverts the WHOLE loadout.
    [LoggerMessage(
        EventId = 1420,
        Level = LogLevel.Warning,
        Message = "spawn equipment slot {Slot} -> part {EquipmentId} is invalid for class {Cls} — using authored loadout"
    )]
    public static partial void SpawnEquipmentInvalid(ILogger logger, byte slot, ushort equipmentId, byte cls);

    [LoggerMessage(
        EventId = 1421,
        Level = LogLevel.Warning,
        Message = "spawn equipment part {EquipmentId} is tech-locked for team {Team} — using authored loadout"
    )]
    public static partial void SpawnEquipmentTechLocked(ILogger logger, ushort equipmentId, byte team);

    [LoggerMessage(
        EventId = 1422,
        Level = LogLevel.Warning,
        Message = "spawn cargo {CargoId} is ammo but class {Cls} has no magazine — using authored loadout"
    )]
    public static partial void SpawnAmmoCargoOnAmmolessHull(ILogger logger, uint cargoId, byte cls);

    [LoggerMessage(
        EventId = 1423,
        Level = LogLevel.Warning,
        Message = "spawn cargo {CargoId} is tech-locked for team {Team} — using authored loadout"
    )]
    public static partial void SpawnCargoTechLocked(ILogger logger, uint cargoId, byte team);

    [LoggerMessage(
        EventId = 1424,
        Level = LogLevel.Warning,
        Message = "spawn cargo {First} and {Second} both need the one probe bay — using authored loadout"
    )]
    public static partial void SpawnTwoProbeCargoes(ILogger logger, uint first, uint second);

    [LoggerMessage(
        EventId = 1428,
        Level = LogLevel.Warning,
        Message = "spawn cargo {First} and {Second} both need the one mine bay — using authored loadout"
    )]
    public static partial void SpawnTwoMineCargoes(ILogger logger, uint first, uint second);

    [LoggerMessage(
        EventId = 1429,
        Level = LogLevel.Warning,
        Message = "spawn cargo {CargoId} doesn't fit class {Class} — using authored loadout"
    )]
    public static partial void SpawnCargoNotAccepted(ILogger logger, uint cargoId, byte @class);

    [LoggerMessage(
        EventId = 1480,
        Level = LogLevel.Warning,
        Message = "spawn cargo {First} and {Second} both need the one chaff dispenser — using authored loadout"
    )]
    public static partial void SpawnTwoChaffCargoes(ILogger logger, uint first, uint second);

    [LoggerMessage(EventId = 1425, Level = LogLevel.Information, Message = "AI commander took over team {Team}")]
    public static partial void AiCommanderTookOver(ILogger logger, byte team);

    [LoggerMessage(EventId = 1426, Level = LogLevel.Information, Message = "AI commander stood down from team {Team}")]
    public static partial void AiCommanderStoodDown(ILogger logger, byte team);

    [LoggerMessage(EventId = 1427, Level = LogLevel.Information, Message = "AI commander (team {Team}): {Decision}")]
    public static partial void AiCommanderDecision(ILogger logger, byte team, string decision);
}
