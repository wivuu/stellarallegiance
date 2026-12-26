using System.Linq;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;

// --receiver-test: plays the whole ripcord path of a normal match as the commander, logging each step: research
// Ripcord Relays, scout the next sector for a rock, buy a constructor and send it there, ripcord to the finished
// receiver, then rearm with a ripcord probe, drop it in the third sector and ripcord to that. The autopilot does
// the flying, the trips home included: a garrison takes no ripcord. Written for the default three-sector map; about 6 minutes at the stock prices and times.
// --receiver-test=probe does only the probe part (about 1 minute); the server's content must own ripcord-1 already.
public partial class ShipController
{
    private const byte ReceiverBaseType = 8;
    private const uint RipcordProbeCargo = 7;
    private const uint ReceiverTestSite = 2; // where the receiver goes
    private const uint ReceiverTestProbe = 1; // where the probe goes

    private bool _receiverTest;
    private int _receiverTestStep;
    private double _receiverTestClock;
    private double _receiverTestTotal;
    private double _receiverTestRetry;
    private ulong _receiverTestRock;
    private ulong _receiverTestShip;
    private uint _receiverTestHome;
    private Vector3? _receiverTestLookAt;

    private bool ReceiverTestDropsProbe => _receiverTest && _receiverTestStep == 9;
    private bool ReceiverTestCarriesProbe => _receiverTest && _receiverTestStep >= 7;

    // What AutoInput flies during the test: nothing (the autopilot does), except the probe drop and the last look.
    private ShipInputState ReceiverTestInput()
    {
        if (_receiverTestLookAt is not { } at || _world.Ships.LocalShip is not { } ship)
            return new ShipInputState { DropProbe = ReceiverTestDropsProbe };
        var (p, q) = (ship.GlobalPosition, ship.GlobalBasis.GetRotationQuaternion());
        return AutoSteer.SteerToPoint(
            new Vec3(p.X, p.Y, p.Z),
            new Quat(q.X, q.Y, q.Z, q.W),
            new Vec3(at.X, at.Y, at.Z),
            turnGain: 3f,
            thrustWhenFacing: 0f,
            avoid: (_, dir) => dir
        );
    }

    private void TickReceiverTest(PredictionController pc, double delta)
    {
        uint sector = _world.LocalSector;
        Vector3 pos = pc.GlobalPosition;
        _receiverTestClock += delta;
        _receiverTestTotal += delta;
        _receiverTestRetry -= delta;
        ulong homeBase = _world.Bases.Known().FirstOrDefault(b => b.Team == pc.Team && b.TypeId == 0).Id;
        ulong receiver = _world
            .Bases.Known()
            .FirstOrDefault(b => b.Team == pc.Team && b.TypeId == ReceiverBaseType && b.Alive)
            .Id;
        switch (_receiverTestStep)
        {
            case 0 when _receiverTestClock > 3 && homeBase != 0:
                _receiverTestHome = sector;
                ushort dev = (ushort)_defs!.AllDevelopments().ToList().FindIndex(d => d.Id == "dev-ripcord");
                _net!.SendResearch(0, homeBase, dev);
                FlyTo(ReceiverTestSite);
                Next($"researching {_defs.GetDevelopment(dev)?.Name}, flying to sector {ReceiverTestSite}");
                break;
            case 1 when sector == ReceiverTestSite:
                Next("arrived to look for a rock");
                break;
            case 2 when _receiverTestClock > 15 && NearestRegolith() is { } rock:
                _receiverTestRock = rock.AsteroidId;
                Next($"picked rock {rock.AsteroidId}, going home");
                break;
            case 3:
                if (Flown(_receiverTestHome))
                    Next("home");
                break;
            case 4 when _defs!.GetDevelopment(DevIndex()) is { } done && done.GrantedTechIdx.All(Owned):
                _net!.SendBuildConstructor(ReceiverBaseType, homeBase);
                Next("research complete, constructor ordered");
                break;
            case 5 when _world.Ships.FriendlyShips().Find(s => s.IsConstructor) is { } drone:
                _net!.SendOrder(drone.ShipId, 2, _receiverTestRock, ReceiverTestSite, Vector3.Zero);
                Next($"constructor {drone.ShipId} launched and sent to the rock");
                break;
            case 6 when receiver != 0:
                if (Jumped(ReceiverTestSite))
                {
                    Next($"arrived at the receiver, {Gap(_world.Bases.List.First(b => b.Id == receiver).Node)}");
                    _receiverTestShip = pc.ShipId;
                }
                break;
            case 7 when _receiverTestClock > 5:
                if (_receiverTestShip == 0)
                    _receiverTestHome = sector; // --receiver-test=probe starts here
                if (sector != _receiverTestHome)
                    Flown(_receiverTestHome);
                else if (pc.ShipId == _receiverTestShip && _receiverTestRetry <= 0)
                {
                    _receiverTestRetry = 20;
                    _net!.SetAutopilot(1, 1, homeBase, 0, Vector3.Zero); // dock, and launch again with the probe
                }
                else if (pc.ShipId != _receiverTestShip)
                {
                    FlyTo(ReceiverTestProbe);
                    Next($"relaunched carrying {_net!.LocalProbeAmmo} probe(s), flying to sector {ReceiverTestProbe}");
                }
                break;
            case 8 when sector == ReceiverTestProbe && _receiverTestClock > 5:
                Next("dropping the probe");
                break;
            case 9 when MyProbe() != null:
                Next("probe down, going home");
                break;
            case 10:
                if (Flown(_receiverTestHome))
                    Next("home");
                break;
            case 11 when _receiverTestClock > 5:
                if (Jumped(ReceiverTestProbe))
                    Next($"arrived at the probe, {(MyProbe() is { } p ? Gap(p) : "which is gone")}");
                break;
            case 12 when _receiverTestClock > 1 && MyProbe() is { } used:
                _receiverTestLookAt = used.GlobalPosition; // turn around and look at it
                Next($"the probe is at {used.RipcordCharge}% energy. DONE");
                break;
        }

        void Next(string what)
        {
            Log.Print(
                $"[receiver-test] {_receiverTestTotal:0}s step {_receiverTestStep}: {what} "
                    + $"(sector {sector}, speed {pc.Speed:0}, hull {pc.Health:0}, reconciles {pc.ReconcileCount})"
            );
            _receiverTestStep++;
            (_receiverTestClock, _receiverTestRetry) = (0, 0);
        }

        void FlyTo(uint to) => _net!.SetAutopilot(1, 3, 0, to, Vector3.Zero);

        // Let the autopilot fly there; true once we are there.
        bool Flown(uint to)
        {
            if (sector != to && _receiverTestRetry <= 0)
            {
                _receiverTestRetry = 20;
                FlyTo(to);
            }
            return sector == to;
        }

        // Ask until the countdown runs; true once we are there.
        bool Jumped(uint to)
        {
            if (sector == to)
                return true;
            if (RipcordLeft == 0 && _receiverTestRetry <= 0)
            {
                _receiverTestRetry = 5;
                DisengageAutopilot();
                RequestRipcord(RipcordMessage.ModeSector, to);
                Log.Print($"[receiver-test] ripcord to sector {to}, can={CanRipcordTo(to)}");
            }
            return false;
        }

        ushort DevIndex() => (ushort)_defs!.AllDevelopments().ToList().FindIndex(d => d.Id == "dev-ripcord");
        bool Owned(ushort tech) => _world.TeamState.OwnsTech(pc.Team, tech);
        string Gap(Node3D node) => $"{node.GlobalPosition.DistanceTo(pos):0} u from it";
        ProbeView? MyProbe() => _world.Probes.Nodes.Values.FirstOrDefault(p => p.Team == pc.Team && p.RipcordMult > 0f);
        Asteroid? NearestRegolith() =>
            _world
                .Asteroids.Nodes.Keys.Select(_world.Asteroids.GetAsteroid)
                .Where(a => a is { RockClass: (byte)RockClass.Regolith } && a.SectorId == ReceiverTestSite)
                .MinBy(a => new Vector3(a!.PosX, a.PosY, a.PosZ).DistanceTo(pos));
    }
}
