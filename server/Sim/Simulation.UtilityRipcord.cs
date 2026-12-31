using StellarAllegiance.Shared;

namespace SimServer.Sim;

// Miners and constructors ripcord by themselves, by Allegiance's rules for its drones (shipIGC.cpp
// bShouldUseRipcord): only to a STATION with a receiver, never a probe or a ship, and to whichever is the fewest gates
// from where they are going, provided that is closer than they are now. They don't weigh the countdown against the
// flight. It is a long one (30 s, the hulls' ripcord-multiplier), it can't be steered, and damage doesn't stop it.
public sealed partial class Simulation
{
    // The leg of a drone that has to change sector. True = it is counting down, and `input` flies the countdown.
    private bool UtilityRipcord(ShipSim s, uint destSector, uint tick, out ShipInputState input)
    {
        input = default;
        if (s.RipEndTick != 0)
        {
            // The receiver fell, or an order changed the way there: drop it and choose again.
            if (!FindRipcordTarget(s, out var current) || GatesTo(current.Sector) >= GatesTo(s.SectorId))
                ClearRipcord(s);
        }
        if (s.RipEndTick == 0)
        {
            if (!RipcordEnabled || !Content.World.Ripcord.Enabled || RipcordHullMult(s) <= 0f)
                return false;
            RipcordTarget? best = null;
            var bestKey = (gates: GatesTo(s.SectorId), mult: 0f, id: 0ul);
            foreach (var t in RipcordTargets(s))
            {
                var key = (gates: GatesTo(t.Sector), mult: t.Mult, id: t.Id);
                if (
                    t.Kind != RipcordReceiver.Base
                    || t.Sector == s.SectorId
                    || key.gates >= GatesTo(s.SectorId)
                    || key.CompareTo(bestKey) >= 0
                )
                    continue;
                (best, bestKey) = (t, key);
            }
            if (best is not { } target)
                return false;
            s.RipStartTick = tick;
            s.RipEndTick = tick + RipcordTicks(s, target);
            SetRipcordTarget(s, target);
        }
        input = RipcordInput(s, tick);
        s.RipHelmTick = tick;
        return true;

        // Gates between a sector and the destination. No route is further than any.
        int GatesTo(uint sector) => RoutesFor(s.Team).Hops(sector, destSector) is >= 0 and int n ? n : int.MaxValue;
    }

    // After a miner's or constructor's brain has flown this tick: a countdown it didn't ask for again is one it has no
    // use for any more (it arrived by gate, or its order was dropped).
    private ShipInputState EndUnwantedRipcord(ShipSim s, uint tick, ShipInputState input)
    {
        if (s.RipEndTick != 0 && s.RipHelmTick != tick)
            ClearRipcord(s);
        return input;
    }
}
