namespace StellarAllegiance.Shared;

// What an AlertMessage is about.
public static class AlertKind
{
    public const byte BaseAttacked = 0;
    public const byte MinerAttacked = 1;
    public const byte ConstructorAttacked = 2;
    public const byte ThreatSpotted = 3; // a bomber, transport, carrier or capital ship
    public const byte SectorSecured = 4;
    public const byte SectorLost = 5;
    public const byte ResearchDone = 6;
    public const byte ConstructorLost = 7;
    public const byte BaseLost = 8;
    public const byte CarrierAttacked = 9;
    public const byte CarrierLost = 10;
    public const byte MinerLost = 11;
    public const byte EnemyBaseLost = 12; // we destroyed or took it

    public static bool IsGood(byte kind) => kind is SectorSecured or ResearchDone or EnemyBaseLost;
}

// How bad an enemy ship on radar is, worst last. Allegiance's order.
public enum AlertThreat : byte
{
    None,
    Bomber,
    Carrier,
    Capital,
    Transport,
}
