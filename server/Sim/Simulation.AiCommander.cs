using Allegiance.Factions.Model;
using Allegiance.Factions.Resolution;
using StellarAllegiance.Shared;
using static StellarAllegiance.Shared.Vec3;

namespace SimServer.Sim;

// ================================================================================================
// The AI commander: runs a side with NO PILOTS while PIGs are on. Every think it places constructors,
// opens mining sectors, makes at most one purchase and assigns its drones. It acts through the same
// Enqueue* seams the hub uses for a human commander, so prices, tech gates, queue limits and caps all
// apply to it unchanged.
//
// It plays by the fog: it only acts on what its team has discovered (AiKnows*) or has radar contact on
// (TeamRadarSees). The order seams themselves don't check discovery for bases and rocks — a human can't
// click what the client never showed them — so the checks here are what keeps the AI honest.
//
// A pilot joining the side takes command within one brain tick (AiCommanderStep). Its drones' orders
// are dropped; purchases, research and constructors under way carry on under the new commander.
// ================================================================================================
public sealed partial class Simulation
{
    // Does this side have a pilot? Set by the hub (lobby roster); null = no AI commander at all, which
    // keeps the drone suites on plain PIG behaviour. Call it ONLY outside _qLock: the hub takes the lobby
    // lock and then _qLock (RosterSnapshot), so the reverse order here could deadlock.
    public Func<byte, bool>? TeamHasPilot;


    private sealed class AiCommander
    {
        public bool InCommand;
        public uint? EmptySince; // when the side was first seen without a pilot
        public uint NextThinkTick;
    }

    private AiCommander[] _aiCommanders = NewAiCommanders();

    private WorldAiCommanderTuning AiTuning => Content.World.AiCommander;

    private static AiCommander[] NewAiCommanders()
    {
        var all = new AiCommander[NumTeams];
        for (int i = 0; i < all.Length; i++)
            all[i] = new AiCommander();
        return all;
    }

    // Is the AI running this side right now?
    public bool AiCommands(byte team) => team < _aiCommanders.Length && _aiCommanders[team].InCommand;

    // StartMatch: a fresh match starts with nobody in command and nothing scouted.
    private void ResetAiCommanders(uint tick)
    {
        _aiCommanders = NewAiCommanders();
    }

    // Runs before PigBrainStep so a handover and the squad launch rules agree within the same tick.
    private void AiCommanderStep(uint tick)
    {
        if (tick % PigBrainEvery != 0)
            return;
        // The same "drones are live" gate PigBrainStep uses, plus the hub's roster.
        bool available = TeamHasPilot is not null && PigsEnabled && _clientInfo.Count > 0;
        for (byte team = 0; team < NumTeams; team++)
        {
            var cmd = _aiCommanders[team];
            if (!available || TeamHasPilot!(team))
            {
                StandDownAiCommander(team, cmd);
                continue;
            }
            cmd.EmptySince ??= tick;
            if (!cmd.InCommand)
            {
                if (tick - cmd.EmptySince.Value < SecondsToTicks(AiTuning.TakeoverSeconds))
                    continue;
                cmd.InCommand = true;
                Events.AiCommandChanges.Add((team, true));
                Log.AiCommanderTookOver(_log, team);
            }
            if (tick < cmd.NextThinkTick)
                continue;
            cmd.NextThinkTick = tick + Math.Max(1u, SecondsToTicks(AiTuning.ThinkSeconds));
            AiThink(team, cmd, tick);
        }
    }

    private void StandDownAiCommander(byte team, AiCommander cmd)
    {
        cmd.EmptySince = null;
        if (!cmd.InCommand)
            return;
        cmd.InCommand = false;
        // The new commander shouldn't inherit drones on errands they never ordered.
        foreach (var s in _order)
            if (s.IsPig && s.Team == team)
                _pigOrders.Remove(s.ShipId);
        Events.AiCommandChanges.Add((team, false));
        Log.AiCommanderStoodDown(_log, team);
    }

    private void AiThink(byte team, AiCommander cmd, uint tick)
    {
        // The economy and the drones' orders arrive in the next two commits.
    }
}
