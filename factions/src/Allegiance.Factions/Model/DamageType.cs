namespace Allegiance.Factions.Model;

/// <summary>
/// One row of the damage table: how much a kind of damage does to each kind of target. Projectiles, missiles
/// and mines name one as their <c>damage-type</c>; hulls, shields, stations and probes name one of
/// <see cref="Core.DefenseTypes"/>. Mirrors the C++ damage constants (<c>GetDamageConstant</c>, igc.h:2751).
/// </summary>
public record DamageType
{
    /// <summary>Stable, unique id a <c>damage-type</c> refers to (kebab-case, e.g. "gat").</summary>
    public string Id { get; set; } = "";

    /// <summary>
    /// Damage multiplier by defense type (e.g. <c>{ heavy: 0.5, station: 0 }</c>); 0 = no effect. A defense type
    /// left out takes the plain damage (1). A healing gun's repairs scale the same way.
    /// </summary>
    public Dictionary<string, double> Versus { get; set; } = new();
}
