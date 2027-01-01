namespace StellarAllegiance.Shared;

// What a SpokenMessage says: lines that belong to no alert (AlertKind) and no quick call (QuickCalls). The chat has the
// same in writing. The client picks the recording (VoiceLines).
public enum SpokenLine : byte
{
    // To one pilot, about their own ship.
    HoldFull,
    NoRipcord, // nothing to ripcord to

    // To the pilot who gave a drone an order.
    DroneUnderstood,
    DroneOnItsWay,
    DroneCannot,
    ConstructorWrongRock,

    // To the whole side.
    MinerReady,
    MinerWantsRock,
    MinerDamaged, // on its way home
    ConstructorWantsRock, // About = the RockClass it builds on, AnyRock = it doesn't care
    ConstructorNoSite, // its rock is gone
    LayerWantsPlace, // About = the WeaponKind it lays
    BaseBuilt, // About = the base type
    MinefieldLaid,
}
