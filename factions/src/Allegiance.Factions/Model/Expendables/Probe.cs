namespace Allegiance.Factions.Model;

/// <summary>A deployable sensor / turret probe. Mirrors the C++ <c>DataProbeTypeIGC</c> (igc.h:2003).</summary>
public record Probe : Expendable
{
    /// <summary>How far the deployed probe sees on radar for its team, all round, in u (times the target's signature;
    /// projected onto WeaponDef.ProbeSightRadius).</summary>
    public double ScannerRange { get; set; }

    /// <summary>Seconds between an armed probe's shots.</summary>
    public double BurstTime { get; set; }

    /// <summary>Half-angle of the cone an armed probe's shots scatter in, in radians.</summary>
    public double Dispersion { get; set; }

    /// <summary>How much of its target's motion an armed probe leads by: 1 = all of it, 0 = it shoots at where the target is.</summary>
    public double Accuracy { get; set; }

    /// <summary>Shots an armed probe carries; it dies with the last one. -1 = endless.</summary>
    public int Ammo { get; set; }

    /// <summary>Projectile fired by an armed probe; references a projectile id. What it fires at is set by its
    /// <c>shoot-ships</c>, <c>shoot-missiles</c> and <c>shoot-stations</c> abilities: the closest one its own team sees
    /// inside its <see cref="ScannerRange"/>.</summary>
    public string? ProjectileId { get; set; }

    /// <summary>Seconds after deployment before ships may ripcord to the probe (projected onto WeaponDef.ProbeArmTicks).
    /// Only valid with the <c>ripcord</c> ability.</summary>
    public double RipcordTime { get; set; }

    // ---- StellarAllegiance runtime extension (omit-when-default; see RuntimeData.cs) -----------
    // Mirrors the shape of Mine.cs's runtime block. CargoId/Glyph/ChargesPerPack/ModelName already
    // live on the Expendable base (reused, not duplicated); Lifespan also already lives on the base.

    /// <summary>Server hit-sphere radius for bolts/blasts against the deployed probe, in u
    /// (projected onto WeaponDef.HitRadius). Required when hit-points &gt; 0 makes the
    /// probe destructible. HitPoints and Signature live on the Expendable base.</summary>
    public double HitRadius { get; set; }

    /// <summary>Seconds after deployment before an armed probe may shoot.</summary>
    public double ArmDelay { get; set; }

    /// <summary>What an armed probe's shot sounds like, as <see cref="Weapon.FireSound"/>.</summary>
    public string? FireSound { get; set; }

    /// <summary>Client visual normalization length for the probe model, in u (projected onto
    /// WeaponDef.ModelSize). 0/omitted keeps the client's guard default.</summary>
    public double ModelSize { get; set; }

    /// <summary>Ripcord-countdown multiplier for ships jumping to this probe. Only valid with the
    /// <c>ripcord</c> ability; 0/omitted takes the world's <c>ripcord.probe-multiplier</c>
    /// (projected onto WeaponDef.ProbeRipcordMult).</summary>
    public double RipcordMultiplier { get; set; }

    /// <summary>Energy the probe holds for ripcords; each arriving ship takes its hull's ripcord-cost. It
    /// deploys full. 0/omitted = it never runs out (projected onto WeaponDef.ProbeRipcordEnergy).</summary>
    public double RipcordEnergy { get; set; }

    /// <summary>Ripcord energy regained per second (projected onto WeaponDef.ProbeRipcordRecharge).</summary>
    public double RipcordRecharge { get; set; }
}
