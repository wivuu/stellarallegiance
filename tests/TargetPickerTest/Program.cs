// The pilot's target keys (client/scripts/TargetPicker.cs): who each family holds, the next / previous / nearest
// walk, who is hurting us, and what is under the reticle. Console PASS/FAIL in the repo's test idiom; exits
// non-zero on any failure.
using StellarAllegiance.Shared;

int failures = 0;
void Equal<T>(T got, T want, string label)
{
    bool ok = EqualityComparer<T>.Default.Equals(got, want);
    Console.WriteLine(ok ? $"PASS: {label}" : $"FAIL: {label}: got {got}, want {want}");
    if (!ok)
        failures++;
}

const byte Fighter = HullRoles.Fighter,
    Bomber = HullRoles.Fighter | HullRoles.ThreatToStation,
    Capital = HullRoles.ThreatToStation;

// Ids out of order on purpose: the walk goes by id, not by how the list came.
List<TargetContact> field =
[
    new(30, false, ContactKind.Ship, Fighter, Dist2: 100f, Ahead: 0.2f),
    new(10, false, ContactKind.Ship, Fighter, Dist2: 900f, Ahead: 0.99f),
    new(20, false, ContactKind.Ship, Bomber, Dist2: 400f, Ahead: -0.5f),
    new(25, false, ContactKind.Ship, Capital, Dist2: 500f, Ahead: 0f),
    new(40, false, ContactKind.Miner, Fighter, Dist2: 50f, Ahead: 0.1f),
    new(50, false, ContactKind.Constructor, 0, Dist2: 60f, Ahead: 0.1f),
    new(60, false, ContactKind.Base, 0, Dist2: 10f, Ahead: 0.5f),
    new(11, true, ContactKind.Ship, Fighter, Dist2: 5f, Ahead: 0.3f),
    new(12, true, ContactKind.Ship, Bomber, Dist2: 6f, Ahead: 0.3f),
    new(13, true, ContactKind.Miner, Fighter, Dist2: 7f, Ahead: 0.3f),
    new(14, true, ContactKind.Constructor, 0, Dist2: 8f, Ahead: 0.3f),
    new(15, true, ContactKind.Pod, Fighter, Dist2: 1f, Ahead: 0.3f),
    new(16, true, ContactKind.Base, 0, Dist2: 2f, Ahead: 0.3f),
    new(70, false, ContactKind.Rock, 0, Dist2: 1f, Ahead: 0.995f),
];

// ---- Who is in each family: walk it from nowhere until it comes round ----
string Family(TargetFamily family)
{
    var ids = new List<ulong>();
    ulong at = TargetPicker.Pick(field, family, TargetStep.Next, 0);
    while (at != 0 && !ids.Contains(at))
    {
        ids.Add(at);
        at = TargetPicker.Pick(field, family, TargetStep.Next, at);
    }
    return string.Join(" ", ids.Order());
}
foreach (
    var (family, want) in new[]
    {
        (TargetFamily.Enemy, "10 20 25 30 40 50"),
        (TargetFamily.EnemyFighter, "10 30"),
        (TargetFamily.EnemyBomber, "20 25"),
        (TargetFamily.EnemyMiner, "40"),
        (TargetFamily.EnemyConstructor, "50"),
        (TargetFamily.EnemyBase, "60"),
        (TargetFamily.Friendly, "11 12 13 14"),
        (TargetFamily.FriendlyFighter, "11"),
        (TargetFamily.FriendlyBomber, "12"),
        (TargetFamily.FriendlyMiner, "13"),
        (TargetFamily.FriendlyConstructor, "14"),
        (TargetFamily.FriendlyPod, "15"),
        (TargetFamily.FriendlyBase, "16"),
    }
)
    Equal(Family(family), want, $"{family} holds {want}");

// ---- The steps ----
ulong Enemy(TargetStep step, ulong from) => TargetPicker.Pick(field, TargetFamily.Enemy, step, from);
Equal(Enemy(TargetStep.Next, 0), 40ul, "with no target, next is the nearest");
Equal(Enemy(TargetStep.Previous, 11), 40ul, "from a target outside the family, previous is the nearest too");
Equal(Enemy(TargetStep.Next, 20), 25ul, "next goes up the ids");
Equal(Enemy(TargetStep.Next, 50), 10ul, "and wraps");
Equal(Enemy(TargetStep.Previous, 20), 10ul, "previous goes down them");
Equal(Enemy(TargetStep.Previous, 10), 50ul, "and wraps");
Equal(Enemy(TargetStep.Nearest, 30), 40ul, "nearest from anywhere");
Equal(Enemy(TargetStep.Nearest, 40), 50ul, "nearest skips the one we have");
foreach (var step in Enum.GetValues<TargetStep>())
{
    Equal(TargetPicker.Pick(field, TargetFamily.EnemyMiner, step, 40), 40ul, $"{step} keeps the only one there is");
    Equal(TargetPicker.Pick([], TargetFamily.Enemy, step, 40), 0ul, $"{step} finds nobody in an empty sky");
}

// ---- Who is hurting us ----
Equal(TargetPicker.Attacker(field, 20, 30, 0), 20ul, "the worst attacker");
Equal(TargetPicker.Attacker(field, 20, 30, 20), 30ul, "the next one when that is already the target");
Equal(TargetPicker.Attacker(field, 20, 0, 20), 20ul, "still the worst when there is no other");
Equal(TargetPicker.Attacker(field, 99, 30, 0), 30ul, "one we can't see is passed over");
Equal(TargetPicker.Attacker(field, 0, 0, 0), 40ul, "nobody: the nearest enemy");

// ---- A base key with no such base in this sector ----
ulong Remote(TargetStep step, ulong from) => TargetPicker.RemoteBase([(9, 2), (4, 3), (7, 1), (3, 2)], step, from);
Equal(Remote(TargetStep.Next, 0), 7ul, "the base the fewest jumps away");
Equal(Remote(TargetStep.Next, 7), 3ul, "then outward, by id among equals");
Equal(Remote(TargetStep.Next, 4), 7ul, "and wraps");
Equal(Remote(TargetStep.Previous, 7), 4ul, "previous goes the other way");
Equal(Remote(TargetStep.Nearest, 9), 7ul, "nearest starts over");
Equal(TargetPicker.RemoteBase([], TargetStep.Next, 7), 0ul, "nobody has one");

// 0 - 1 - 2 - 3 and a long way round by 4 and 5; 6 can be left but not entered.
List<(uint Sector, uint Dest)> gates = [(0, 4), (0, 1), (1, 0), (1, 2), (2, 1), (2, 3), (4, 5), (5, 3), (4, 0), (6, 0)];
Equal(TargetPicker.Route(gates, 0, 0), (0, 0u), "no jumps to where we are");
Equal(TargetPicker.Route(gates, 0, 2), (2, 1u), "the shortest way, by the gate it starts with");
Equal(TargetPicker.Route(gates, 5, 1), null, "a gate we haven't found leads nowhere");
Equal(TargetPicker.Route(gates, 6, 3), (4, 0u), "a long way");
Equal(TargetPicker.Route(gates, 0, 6), null, "no way in");

// ---- Under the reticle ----
Equal(TargetPicker.UnderReticle(field), 70ul, "the closest to the firing line, whatever it is");
Equal(TargetPicker.UnderReticle([field[2]]), 0ul, "nothing behind us is under it");

Console.WriteLine(failures == 0 ? "\nALL TARGET PICKER TESTS PASSED" : $"\n{failures} FAILURES");
return failures == 0 ? 0 : 1;
