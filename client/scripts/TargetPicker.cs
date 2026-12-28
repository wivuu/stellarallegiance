using System.Collections.Generic;
using StellarAllegiance.Shared;

// Which of the pilot's target keys pick what. Allegiance's families (TK_Target* in WinTrek.cpp), except that its
// fighter key also finds bombers, miners and pods: here each of those has a key of its own.
public enum TargetFamily : byte
{
    Enemy, // any enemy ship but a pod
    EnemyFighter,
    EnemyBomber,
    EnemyMiner,
    EnemyConstructor,
    EnemyBase,
    Friendly, // any friendly ship but a pod
    FriendlyFighter,
    FriendlyBomber,
    FriendlyMiner,
    FriendlyConstructor,
    FriendlyPod,
    FriendlyBase,
}

public enum TargetStep : byte
{
    Next,
    Previous,
    Nearest,
}

public enum ContactKind : byte
{
    Ship,
    Miner,
    Constructor,
    Pod,
    Base,
    Rock,
}

// One thing the pilot could target. Id is the focus id (TargetMarkers.FocusedId), Roles its hull's HullRoles, Dist2
// the squared distance from our ship, and Ahead the cosine of its angle off the firing line.
public readonly record struct TargetContact(ulong Id, bool Friendly, ContactKind Kind, byte Roles, float Dist2, float Ahead);

// The choice behind the target keys. Godot-free, so tests/TargetPickerTest runs it as it is.
public static class TargetPicker
{
    // The target a family's key goes to from `current`, or 0 when nobody in sight is in the family. Next and
    // Previous walk the family in id order, which is stable while everything moves, and wrap; from a target outside
    // the family they start at the nearest. Nearest skips the current target unless it is the only one.
    public static ulong Pick(List<TargetContact> contacts, TargetFamily family, TargetStep step, ulong current)
    {
        TargetContact? nearest = null;
        ulong first = 0,
            last = 0,
            above = 0,
            below = 0;
        bool onIt = false;
        foreach (var c in contacts)
        {
            if (!In(family, c))
                continue;
            if (first == 0 || c.Id < first)
                first = c.Id;
            if (c.Id > last)
                last = c.Id;
            if (c.Id == current)
            {
                onIt = true;
                continue;
            }
            if (c.Id > current && (above == 0 || c.Id < above))
                above = c.Id;
            if (c.Id < current && c.Id > below)
                below = c.Id;
            if (nearest is not { } n || c.Dist2 < n.Dist2)
                nearest = c;
        }
        if (nearest is not { } other)
            return onIt ? current : 0;
        if (!onIt || step == TargetStep.Nearest)
            return other.Id;
        if (step == TargetStep.Next)
            return above != 0 ? above : first;
        return below != 0 ? below : last;
    }

    // Who is hurting us most: the worst attacker in sight, the next one when that is already the target, and the
    // nearest enemy when neither can be seen.
    public static ulong Attacker(List<TargetContact> contacts, ulong worst, ulong next, ulong current)
    {
        bool seeWorst = Sees(worst),
            seeNext = Sees(next);
        if (seeWorst && (worst != current || !seeNext))
            return worst;
        return seeNext ? next : Pick(contacts, TargetFamily.Enemy, TargetStep.Nearest, current);

        bool Sees(ulong id) => id != 0 && contacts.Exists(c => c.Id == id);
    }

    // The base a base key goes to when this sector has none of its kind: the fewest jumps away, then outward (or
    // back) from `current`. 0 when there is none to go to.
    public static ulong RemoteBase(List<(ulong Id, int Jumps)> bases, TargetStep step, ulong current)
    {
        if (bases.Count == 0)
            return 0;
        bases.Sort(static (a, b) => (a.Jumps, a.Id).CompareTo((b.Jumps, b.Id)));
        int at = bases.FindIndex(b => b.Id == current);
        if (at < 0 || step == TargetStep.Nearest)
            return bases[0].Id;
        int by = step == TargetStep.Next ? 1 : bases.Count - 1;
        return bases[(at + by) % bases.Count].Id;
    }

    // The shortest way from one sector to another through the gates we know: how many jumps, and where the first
    // gate leads. Null when there is no way.
    public static (int Jumps, uint First)? Route(List<(uint Sector, uint Dest)> gates, uint from, uint to)
    {
        if (from == to)
            return (0, to);
        var reached = new HashSet<uint> { from };
        var open = new Queue<(uint Sector, int Jumps, uint First)>();
        open.Enqueue((from, 0, 0));
        while (open.TryDequeue(out var at))
            foreach (var (sector, dest) in gates)
            {
                if (sector != at.Sector || !reached.Add(dest))
                    continue;
                uint first = at.Jumps == 0 ? dest : at.First;
                if (dest == to)
                    return (at.Jumps + 1, first);
                open.Enqueue((dest, at.Jumps + 1, first));
            }
        return null;
    }

    // Whatever is closest to the firing line, of any kind and side; 0 when nothing is ahead.
    public static ulong UnderReticle(List<TargetContact> contacts)
    {
        ulong best = 0;
        float ahead = 0f;
        foreach (var c in contacts)
            if (c.Ahead > ahead)
                (best, ahead) = (c.Id, c.Ahead);
        return best;
    }

    private static bool In(TargetFamily family, in TargetContact c)
    {
        bool bomber = c.Kind == ContactKind.Ship && (c.Roles & HullRoles.ThreatToStation) != 0;
        bool fighter = c.Kind == ContactKind.Ship && !bomber && (c.Roles & HullRoles.Fighter) != 0;
        bool any = c.Kind is ContactKind.Ship or ContactKind.Miner or ContactKind.Constructor;
        return family switch
        {
            TargetFamily.Enemy => !c.Friendly && any,
            TargetFamily.EnemyFighter => !c.Friendly && fighter,
            TargetFamily.EnemyBomber => !c.Friendly && bomber,
            TargetFamily.EnemyMiner => !c.Friendly && c.Kind == ContactKind.Miner,
            TargetFamily.EnemyConstructor => !c.Friendly && c.Kind == ContactKind.Constructor,
            TargetFamily.EnemyBase => !c.Friendly && c.Kind == ContactKind.Base,
            TargetFamily.Friendly => c.Friendly && any,
            TargetFamily.FriendlyFighter => c.Friendly && fighter,
            TargetFamily.FriendlyBomber => c.Friendly && bomber,
            TargetFamily.FriendlyMiner => c.Friendly && c.Kind == ContactKind.Miner,
            TargetFamily.FriendlyConstructor => c.Friendly && c.Kind == ContactKind.Constructor,
            TargetFamily.FriendlyPod => c.Friendly && c.Kind == ContactKind.Pod,
            TargetFamily.FriendlyBase => c.Friendly && c.Kind == ContactKind.Base,
            _ => false,
        };
    }
}
