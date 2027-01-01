namespace Allegiance.Factions.Model;

/// <summary>Countermeasure chaff. Mirrors the C++ <c>DataChaffTypeIGC</c> (igc.h:1998).</summary>
public record Chaff : Expendable
{
    /// <summary>How strongly it draws the missiles that are after the ship that drops it, against their chaff resistance.</summary>
    public double ChaffStrength { get; set; }
}
