using System.Collections.Generic;
using StellarAllegiance.Shared;

namespace SimServer.Sim;

// Asteroids that can be shot apart. A rock takes damage only from weapons whose damage type names the asteroids'
// defense type (world.yaml `combat:`, damage.yaml), and only from the shot or missile that hits it: a blast
// nearby does nothing to it. It doesn't shrink or heal; it stands until its last hit point is gone and then breaks
// up for good. A miner, constructor or order that was after it finds it gone the way it does when a base used
// it up.
public sealed partial class Simulation
{
    private readonly byte _rockDefense; // the asteroids' column of the damage table; PlainDefense = nothing hurts them
    private readonly Dictionary<ulong, float> _rockDamage = new(); // damage taken so far, by rock id

    // `dmg` has the damage table applied already.
    private void DamageRock(ulong rockId, float dmg)
    {
        if (dmg <= 0f || World.RockById(rockId) is not World.Rock rock)
            return;
        float before = _rockDamage.GetValueOrDefault(rockId);
        float hitPoints = RockHitPoints(rock);
        _rockDamage[rockId] = before + dmg;
        // Only the hit that crosses the line breaks it: with fog on it stays standing until the vision worker is
        // idle (CommitPendingRockRemovals), and may be hit again before that.
        if (before < hitPoints && before + dmg >= hitPoints)
            _pendingRockRemovals.Add((rockId, true));
    }

    private float RockHitPoints(in World.Rock rock) =>
        rock.Radius * (World.RockClassOf(rock.Id) == RockClass.Helium3 ? _combat.He3RockHitPoints : _combat.RockHitPoints);

    // What an asteroid can still take before it breaks up.
    private float RockStrength(in World.Rock rock) =>
        MathF.Max(0f, RockHitPoints(rock) - _rockDamage.GetValueOrDefault(rock.Id));
}
