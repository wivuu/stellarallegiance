namespace Allegiance.Factions.Model;

/// <summary>A guided missile. Mirrors the C++ <c>DataMissileTypeIGC</c> (igc.h:1960).</summary>
public record Missile : Expendable
{
    /// <summary>The room one takes in a hull's <c>magazine-capacity</c> (IGC <c>expendableSize</c>). 0/omitted = its rack
    /// holds the launcher's <c>amount</c> on every hull.</summary>
    public double Size { get; set; }

    /// <summary>Thrust acceleration once fired, in u/s².</summary>
    public double Acceleration { get; set; }

    /// <summary>Guidance turn-rate limit, in degrees/second.</summary>
    public double TurnRate { get; set; }

    /// <summary>Speed the missile launches at, in u/s.</summary>
    public double InitialSpeed { get; set; }

    /// <summary>Seconds a full lock takes with the target dead ahead. 0 with <see cref="MaxLock"/> 0: it needs no lock.</summary>
    public double LockTime { get; set; }

    /// <summary>Seconds it coasts after the launch before it steers and its engine lights (projected onto WeaponDef.MissileReadyTime).</summary>
    public double ReadyTime { get; set; }

    /// <summary>How much of a moving target's speed a full lock leads, 0..1: at 1 the missile aims where the target will be.
    /// 0 = it needs no lock and never leads. The range of a lock is not authored: it is how far the missile flies.</summary>
    public double MaxLock { get; set; }

    /// <summary>How strongly the missile resists being decoyed by chaff (compared against chaff strength).</summary>
    public double ChaffResistance { get; set; }

    /// <summary>How far off the ship's nose missiles leave, in radians: a rack that fires several at once fans them out over
    /// it, and one alone leaves at a random angle of up to three quarters of it.</summary>
    public double Dispersion { get; set; }

    /// <summary>Lock-on cone half-angle, in radians.</summary>
    public double LockAngle { get; set; }

    /// <summary>Damage dealt to what it hits.</summary>
    public double Power { get; set; }

    /// <summary>Splash damage dealt to others within the blast radius of the detonation. 0/omitted = none.</summary>
    public double BlastPower { get; set; }

    /// <summary>Splash-damage cutoff radius around the detonation point, in u; serializes as <c>blast-radius</c>.</summary>
    public double BlastRadius { get; set; }

    /// <summary>Proximity-fuse trigger margin, in u.</summary>
    public double Width { get; set; }

    /// <summary>The kind of damage the warhead does, direct hit and splash; references a <see cref="Model.DamageType"/>. Omitted = plain damage, the same against everything.</summary>
    public string? DamageType { get; set; }

    /// <summary>True if the warhead is directional (shaped) rather than radial.</summary>
    public bool Directional { get; set; }

    // ---- StellarAllegiance runtime extension (omit-when-default; see RuntimeData.cs) -----------

    /// <summary>Radius of the sphere shots and blasts hit the missile by, in u (projected onto
    /// WeaponDef.HitRadius). Required when hit-points &gt; 0 lets it be shot down.</summary>
    public double HitRadius { get; set; }

    /// <summary>Smoke-trail plume lifetime, in seconds (client EngineGlow tuning).</summary>
    public double TrailLifetime { get; set; }

    /// <summary>Smoke-trail plume size scale (client EngineGlow tuning).</summary>
    public double TrailScale { get; set; }

    /// <summary>Smoke-trail tint as a 6- or 8-digit hex string (RRGGBB[AA]); parsed to u32 at projection.</summary>
    public string? TrailColor { get; set; }

    /// <summary>Client visual normalization length of the missile model, in u (projected onto WeaponDef.ModelSize).
    /// 0/omitted keeps the client's default.</summary>
    public double ModelSize { get; set; }

    /// <summary>Gate bombs only (the <c>warp-bomb-dual</c> and <c>warp-bomb-single</c> abilities): seconds from flying
    /// into a gate to the blast (projected onto WeaponDef.GateFuseTicks).</summary>
    public double FuseDelay { get; set; }

    /// <summary>True if this missile's warhead applies damage to bases (station siege ordnance).</summary>
    public bool CanDamageBase { get; set; }
}
