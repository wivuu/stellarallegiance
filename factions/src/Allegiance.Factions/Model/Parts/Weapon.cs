namespace Allegiance.Factions.Model;

/// <summary>A gun. Mirrors the C++ <c>DataWeaponTypeIGC</c> (igc.h:1833).</summary>
public record Weapon : Part
{
    /// <summary>Cooldown between shots/bursts, in seconds (<c>dtimeReady</c>).</summary>
    public double ReloadTime { get; set; }

    /// <summary>Duration of a burst, in seconds (<c>dtimeBurst</c>).</summary>
    public double BurstTime { get; set; }

    /// <summary>
    /// Energy drawn from the ship's <see cref="Hull.MaxEnergy"/> pool per shot; a shot the pool
    /// can't cover doesn't fire. 0 = free. Our guns fire at their own cadence, so the stock value
    /// keeps Allegiance's drain per SECOND: IGC energyPerShot × fire-interval-ticks ÷
    /// (30 × IGC dtimeBurst). Must be &gt;= 0 and fit the pool of every hull that mounts it.
    /// </summary>
    public double EnergyPerShot { get; set; }

    /// <summary>Random aiming spread applied to each shot, in radians.</summary>
    public double Dispersion { get; set; }

    /// <summary>
    /// Rounds drawn from the ship's <see cref="Hull.MaxAmmo"/> magazine per shot; a shot the
    /// magazine can't cover doesn't fire. 0 = no ammo. Same per-second rule as
    /// <see cref="EnergyPerShot"/> (IGC cAmmoPerShot × fire-interval-ticks ÷ (30 × dtimeBurst),
    /// rounded up to a whole round). Must be in 0..65535 and fit the magazine of every hull that
    /// mounts it.
    /// </summary>
    public int AmmoPerShot { get; set; }

    /// <summary>The projectile this weapon fires; references a projectile id.</summary>
    public string? ProjectileId { get; set; }

    // ---- StellarAllegiance runtime extension (omit-when-default; see RuntimeData.cs) -----------

    /// <summary>
    /// Stable wire weapon id a hull hardpoint references (Scout 0 / Fighter 1 / Bomber 2). Null =
    /// not a runtime-fired weapon. Authored explicitly (the game's content id constants depend on it).
    /// </summary>
    public uint? WeaponId { get; set; }

    /// <summary>How a shot travels: <see cref="RuntimeWeaponKind.Bolt"/> flies, <see cref="RuntimeWeaponKind.Beam"/>
    /// arrives at once.</summary>
    public RuntimeWeaponKind Kind { get; set; }

    /// <summary>How far a beam reaches, in world units. Beam guns only; a bolt's reach is its speed times its life.</summary>
    public double BeamRange { get; set; }

    /// <summary>How far a beam keeps its full damage, in world units; from there it drops evenly to nothing at
    /// <see cref="BeamRange"/>, and its light with it. Equal to the range = no drop.</summary>
    public double BeamFullRange { get; set; }

    /// <summary>Tick-domain ballistics, authored directly to avoid seconds→tick rounding drift.</summary>
    public uint FireIntervalTicks { get; set; }

    /// <summary>How many ticks a fired projectile survives before expiring.</summary>
    public uint ProjectileLifeTicks { get; set; }

    /// <summary>True if this weapon's shots/warheads apply damage to bases (station siege ordnance).</summary>
    public bool CanDamageBase { get; set; }

    /// <summary>
    /// True if this weapon's shots HEAL rather than damage: a bolt striking a same-team ship restores
    /// hull (clamped to max, shields untouched); an enemy hit does nothing. The ER Nanite gun line.
    /// Mutually exclusive with <see cref="CanDamageBase"/> (a healing shot never sieges a base).
    /// </summary>
    public bool IsHealing { get; set; }

    /// <summary>What a shot sounds like: a file in client/assets/audio without its extension
    /// (<c>singleShotSound</c>). Null = the plain gunshot.</summary>
    public string? FireSound { get; set; }

    /// <summary>What the gun sounds like as the trigger is pulled, named like <see cref="FireSound"/>
    /// (<c>activateSound</c>). Null = nothing.</summary>
    public string? SpinUpSound { get; set; }
}
