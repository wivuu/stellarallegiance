using StellarAllegiance.Shared;

namespace SimServer.Sim;

// Replacement models: a hull may name the one that takes its place (`successor-hull-id` in hulls.yaml, streamed as
// ShipClassDef.SuccessorClassId). A team's miners and constructors launch as the best model it can build. As in
// Allegiance one already flying changes when it docks: a miner is relaunched after every offload, so it does; a
// constructor never comes back, so it keeps its hull. The price stays the first model's: the order buys the drone.
public sealed partial class Simulation
{
    // The furthest model down the chain from `cls` this team can build, or `cls` itself. A link the team lacks doesn't
    // end the walk (Allegiance's GetSuccessor).
    public byte BestHullOf(byte team, byte cls)
    {
        byte best = cls;
        if (!World.TeamStates.TryGetValue(team, out var ts))
            return best;
        for (int guard = 0; guard < ShipClassDef.MaxSuccessors; guard++)
        {
            if (!ShipDefs.TryGetValue(cls, out var def) || def.SuccessorClassId < 0)
                break;
            cls = (byte)def.SuccessorClassId;
            if (ts.UnlockedClasses.Contains(cls))
                best = cls;
        }
        return best;
    }
}
