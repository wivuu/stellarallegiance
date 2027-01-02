namespace Allegiance.Factions.Model;

/// <summary>
/// One kind of armor or shield: what a <c>defense-type</c> can name, and a column of the damage table
/// (<see cref="DamageType"/>). Its words are what the hangar says a weapon is good and bad against.
/// </summary>
public record DefenseType
{
    /// <summary>Stable, unique id a <c>defense-type</c> refers to (kebab-case, e.g. "heavy").</summary>
    public string Id { get; set; } = "";

    /// <summary>What one is called on its own, as a ship's armor class or a shield's class (e.g. "Heavy").</summary>
    public string Name { get; set; } = "";

    /// <summary>What they are called as targets, in the middle of a sentence (e.g. "heavy ships").</summary>
    public string Targets { get; set; } = "";

    /// <summary>
    /// The plural for all types of this group (e.g. "ships"), said instead of every one of them. A type without a
    /// group is only mentioned by weapons that are good against it.
    /// </summary>
    public string? Group { get; set; }
}
