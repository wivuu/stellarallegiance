namespace Allegiance.Factions.Model;

/// <summary>
/// Base for a mountable ship component. Mirrors the C++ <c>DataPartTypeIGC</c> (igc.h:1822).
/// Concrete part kinds (<see cref="Weapon"/>, <see cref="Shield"/>, …) live in their own
/// catalog collections on <see cref="Core"/>, so no YAML type discriminator is required.
/// </summary>
public abstract record Part : Buildable
{
    /// <summary>
    /// Mass of the part. A mounted gun or launcher counts it against the hull's payload capacity;
    /// for EQUIPMENT (shield / afterburner / cloak) equipment costs no payload, but its mass
    /// makes the ship heavier in flight.
    /// </summary>
    public double Mass { get; set; }

    /// <summary>
    /// Additive radar-signature bias (radar-signature units) this part gives the ship while
    /// equipped. Stock content leaves it unset: Allegiance authors part signatures but never applies
    /// them (a ship's signature is its hull's × (1 − cloaking), shipIGC.h:270).
    /// </summary>
    public double Signature { get; set; }

    /// <summary>
    /// Which hull slot this part occupies. Informational: the runtime decides a part's slot by its
    /// catalog (a <c>shields:</c> entry fills the shield slot), and <c>allowed-parts</c> checks the
    /// part's kind, not this field.
    /// </summary>
    public EquipmentSlot Slot { get; set; }

    /// <summary>
    /// Part upgrade target; references another part id of the same kind (no cycles). A tier whose
    /// <see cref="Buildable.ObsoletedByTechs"/> is owned migrates to it; a hull that allows a part
    /// implicitly allows its whole successor chain.
    /// </summary>
    public string? SuccessorPartId { get; set; }

    // ---- StellarAllegiance runtime extension (omit-when-default; see RuntimeData.cs) -----------

    /// <summary>
    /// For a runtime WEAPON (a <see cref="Weapon"/> gun or a <see cref="Launcher"/> missile/mine):
    /// extra multiplier on the damage this weapon deals to an energy SHIELD, on top of its damage type's
    /// (<see cref="DamageType"/>). Null = default 1.0 (omit-when-default). Projected onto
    /// <c>WeaponDef.ShieldMult</c>; ignored for non-weapon parts.
    /// </summary>
    public double? ShieldDamageMultiplier { get; set; }

    /// <summary>
    /// For a gun or a missile rack: the kind of mount it needs (kebab-case, e.g. <c>standard-gun</c>), as in
    /// Allegiance's part masks. A hull that lists what its mounts take (<see cref="Hull.Accepts"/>) takes it only if
    /// the family is listed; a hull that lists nothing takes everything. Every tier of a line shares one.
    /// On a dispenser (chaff / mine / probe launcher) it names who may carry its cargo: only hulls whose own list has
    /// it. A dispenser without one fits every hull.
    /// </summary>
    public string? MountFamily { get; set; }
}
