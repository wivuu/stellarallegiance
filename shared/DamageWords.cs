using System.Collections.Generic;
using System.Linq;

namespace StellarAllegiance.Shared;

// What a weapon is good and bad against, in words: its row of the damage table, with the words of damage.yaml.
// "Good against heavy ships. Weak against utility ships. No effect on stations."
public static class DamageWords
{
    private const int MostListed = 3; // of one group; with one more, all but one of them is said the short way

    // "" for a weapon that does its plain damage to everything.
    public static string Describe(WeaponDef w, IReadOnlyList<DefenseTypeDef> types)
    {
        // A repair never touches a shield.
        List<(DefenseTypeDef Type, float Mult)> targets = types
            .Select((t, i) => (Type: t, Mult: Multiplier(w, t, (byte)i)))
            .Where(t => !(w.IsHealing && t.Type.Shield))
            .ToList();
        string against = w.IsHealing ? "on" : "against";
        string good = List(mult => mult > 1f, "and", alsoUngrouped: true),
            weak = List(mult => mult is > 0f and < 1f, "and"),
            none = List(mult => mult <= 0f, "or");
        List<string> sentences = [];
        if (good.Length > 0)
            sentences.Add($"Good {against} {good}.");
        if (weak.Length > 0)
            sentences.Add($"Weak {against} {weak}.");
        if (none.Length > 0)
            sentences.Add($"No effect on {none}.");
        return string.Join(" ", sentences);

        // Parts of a group first and "all but" last, so that no adjective can be read into the wrong half.
        string List(System.Predicate<float> match, string and, bool alsoUngrouped = false)
        {
            List<string> whole = [],
                some = [],
                ungrouped = [],
                allBut = [];
            foreach (var group in targets.Where(t => t.Type.Group.Length > 0).GroupBy(t => t.Type.Group))
            {
                var hit = group.Where(t => match(t.Mult)).Select(t => t.Type.Targets).ToList();
                if (hit.Count == group.Count())
                    whole.Add(group.Key);
                else if (hit.Count >= MostListed && hit.Count == group.Count() - 1)
                    allBut.Add($"all but {group.First(t => !match(t.Mult)).Type.Targets}");
                else if (hit.Count > 0)
                    some.Add(Join(Shortened(hit, " " + group.Key), and));
            }
            if (alsoUngrouped)
                ungrouped.AddRange(
                    targets.Where(t => t.Type.Group.Length == 0 && match(t.Mult)).Select(t => t.Type.Targets)
                );
            return Join([.. some, .. whole, .. ungrouped, .. allBut], and);
        }
    }

    // What the server multiplies this weapon's damage by against a target of this type.
    private static float Multiplier(WeaponDef w, DefenseTypeDef type, byte index) =>
        type.Station && !w.CanDamageBase && !w.IsHealing ? 0f : w.Against(index) * (type.Shield ? w.ShieldMult : 1f);

    // "medium ships", "heavy ships" -> "medium", "heavy ships"
    private static List<string> Shortened(List<string> names, string ending) =>
        names.TrueForAll(n => n.EndsWith(ending))
            ? names.Select((n, i) => i < names.Count - 1 ? n[..^ending.Length] : n).ToList()
            : names;

    private static string Join(List<string> names, string and) =>
        names.Count < 2 ? string.Concat(names) : $"{string.Join(", ", names.SkipLast(1))} {and} {names[^1]}";
}
