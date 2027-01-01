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

    public static bool IsGood(byte kind) => kind is SectorSecured or ResearchDone;
}
