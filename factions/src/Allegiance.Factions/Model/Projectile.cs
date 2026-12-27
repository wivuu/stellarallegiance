namespace Allegiance.Factions.Model;

/// <summary>
/// A gun/probe projectile definition. Mirrors the C++ <c>DataProjectileTypeIGC</c> (igc.h:1924).
/// Referenced by <see cref="Weapon.ProjectileId"/> and <see cref="Probe.ProjectileId"/>.
/// </summary>
public record Projectile
{
    /// <summary>Stable, unique id used for references (kebab-case by convention, e.g. "scout-bolt").</summary>
    public string Id { get; set; } = "";

    /// <summary>Human-readable display name.</summary>
    public string Name { get; set; } = "";

    /// <summary>Damage dealt on impact; projects onto the owning weapon's damage.</summary>
    public double Power { get; set; }

    /// <summary>Bolt travel speed, in world units/second.</summary>
    public double Speed { get; set; }

    /// <summary>Legacy Core seconds-before-expiry stat; the owning weapon's tick-domain projectile-life-ticks governs runtime lifespan instead.</summary>
    public double Lifespan { get; set; }

    /// <summary>Collision radius of the bolt, in world units; projects onto the weapon's projectile radius.</summary>
    public double Width { get; set; }

    /// <summary>The kind of damage a shot does; references a <see cref="Model.DamageType"/>. Omitted = plain damage, the same against everything.</summary>
    public string? DamageType { get; set; }

    /// <summary>Splash damage a shot does where it ends, on top of <see cref="Power"/>, to every enemy within
    /// <see cref="BlastRadius"/>: all of it at a target's surface, none at the edge. The thing it hits always takes
    /// the full amount. 0 = the shot doesn't explode.</summary>
    public double BlastPower { get; set; }

    /// <summary>Reach of the splash, in world units; needs <see cref="BlastPower"/>.</summary>
    public double BlastRadius { get; set; }

    /// <summary>True if the shot flies at its own speed along the aim, without the motion of the ship that fired it
    /// (Allegiance's <c>absoluteF</c>).</summary>
    public bool IgnoreShipVelocity { get; set; }

    // --- StellarAllegiance runtime extension (omit-when-default) ---
    /// <summary>What a shot looks like in flight; folded into WeaponDef and streamed. Visual only: hits are
    /// resolved from speed and width. Null = a plain gold bolt.</summary>
    public BoltLook? Bolt { get; set; }
}

/// <summary>The kinds of shot a gun can draw. Mirrors the game's <c>BoltShape</c> (shared/Defs.cs)
/// value-for-value; APPEND-ONLY.</summary>
public enum RuntimeBoltShape : byte
{
    /// <summary>A smooth tracer: hot core, thin tail, soft glow.</summary>
    Bolt,

    /// <summary>A thin core with glowing strands wound around it.</summary>
    Twist,

    /// <summary>A solid round with twisted ridges, like a drill bit.</summary>
    Drill,

    /// <summary>Thin rings one behind the other, largest in front, with nothing inside them.</summary>
    Rings,

    /// <summary>A short star with its points around the line of flight and hardly any tail.</summary>
    Star,

    /// <summary>A straight line of light from the gun to whatever it hit. Beam guns only.</summary>
    Beam,
}

/// <summary>How one projectile is drawn (the <c>bolt:</c> block in projectiles.yaml).</summary>
public record BoltLook
{
    /// <summary>The kind of shot.</summary>
    public RuntimeBoltShape Shape { get; set; }

    /// <summary>Radius of the body in world units (for rings: of the largest ring).</summary>
    public double Radius { get; set; } = 0.22;

    /// <summary>Length from tail to nose in world units (for rings: from the last ring to the first).</summary>
    public double Length { get; set; } = 2.2;

    /// <summary>Color of the glow, strands and ridges, as RRGGBB hex without '#'.</summary>
    public string Color { get; set; } = "ffd24d";

    /// <summary>Color of the hot middle of the body, as RRGGBB hex without '#'.</summary>
    public string CoreColor { get; set; } = "fff6d8";

    /// <summary>Brightness multiplier; above 1 blooms more.</summary>
    public double Glow { get; set; } = 1;

    /// <summary>Radius of the soft glow around the body, as a multiple of the body's radius (for rings: of each
    /// ring's thickness).</summary>
    public double Halo { get; set; } = 2.5;

    /// <summary>How much of what is behind the body it hides: 1 = solid, 0 = pure light.</summary>
    public double Opacity { get; set; } = 1;

    /// <summary>Turns per second around the line of flight; negative turns the other way.</summary>
    public double Spin { get; set; }

    /// <summary>Number of strands, ridges, rings or points (unused by a plain bolt).</summary>
    public int Count { get; set; } = 3;

    /// <summary>Thickness of a strand or ring, as a fraction of the radius (unused by the other shapes).</summary>
    public double Thickness { get; set; } = 0.2;

    /// <summary>For a beam: how long it stays where it was fired, fading out, in seconds.</summary>
    public double AfterImage { get; set; } = 0.5;
}
