namespace Allegiance.Factions.Model;

/// <summary>A deployable mine. Mirrors the C++ <c>DataMineTypeIGC</c> (igc.h:1990).</summary>
public record Mine : Expendable
{
    /// <summary>Trigger/blast radius of a single deployed mine, in u.</summary>
    public double Radius { get; set; }

    /// <summary>Damage per second dealt to an enemy inside the mine field, scaled by the victim's speed.</summary>
    public double Power { get; set; }

    /// <summary>Total damage a field can give before it is used up. What it gives weakens it: a field that has
    /// given half its endurance does only half its power. 0/omitted = it never wears out.</summary>
    public double Endurance { get; set; }

    /// <summary>The kind of damage this mine does; references a <see cref="Model.DamageType"/>. Omitted = plain damage, the same against everything.</summary>
    public string? DamageType { get; set; }

    // ---- StellarAllegiance runtime extension (omit-when-default; see RuntimeData.cs) -----------

    /// <summary>Radius of the pseudo-random cloud the field scatters its mines within, in u
    /// (projected onto WeaponDef.MineCloudRadius).</summary>
    public double CloudRadius { get; set; }

    /// <summary>How many mines a single deploy scatters into the field (projected onto
    /// WeaponDef.MineCloudCount; capped at 64 by the seed-based aliveMask wire).</summary>
    public int CloudCount { get; set; }

    /// <summary>Field arm delay, in seconds — mines are inert until this elapses (projected onto
    /// WeaponDef.MineArmTicks after ×TickRate tick conversion).</summary>
    public double ArmDelay { get; set; }
}
