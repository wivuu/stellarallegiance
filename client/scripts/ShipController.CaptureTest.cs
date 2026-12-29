using System.Linq;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;
using StellarAllegiance.Ui;

// --capture-test: takes the nearest enemy station and launches from it, logging each step: fly to its sector, shoot
// its shield down, let the autopilot dock there, then spawn at it. Needs server content whose Scout has `can-capture`
// and a gun that hurts `station-shield`. Under fog it first looks for a station, sector by sector.
public partial class ShipController
{
    private bool _captureTest;
    private int _captureTestStep;
    private double _captureTestClock;
    private double _captureTestRetry;
    private int _captureTestTour;
    private ulong _captureTestBase;
    private byte _captureTestTeam;

    // What AutoInput flies: nothing (the autopilot does), except while it shoots the shield down.
    private ShipInputState CaptureTestInput()
    {
        if (
            _captureTestStep != 2
            || _world.Ships.LocalShip is not { } ship
            || _world.Bases.Info(_captureTestBase) is not { } target
        )
            return default;
        var (p, q, at) = (ship.GlobalPosition, ship.GlobalBasis.GetRotationQuaternion(), target.Node.GlobalPosition);
        float gap = p.DistanceTo(at) - _world.Bases.RadiusOf(_captureTestBase);
        bool close = gap < 200f;
        var input = AutoSteer.SteerToPoint(
            new Vec3(p.X, p.Y, p.Z),
            new Quat(q.X, q.Y, q.Z, q.W),
            new Vec3(at.X, at.Y, at.Z),
            turnGain: 3f,
            thrustWhenFacing: close ? 0f : 1f,
            avoid: (_, dir) => dir
        );
        input.Firing = close;
        if (gap < 130f)
            input.Thrust = -1f; // the autopilot can't dock from inside a bay
        return input;
    }

    private void TickCaptureTest(PredictionController pc, double delta)
    {
        _captureTestClock += delta;
        _captureTestRetry -= delta;
        if (_captureTestStep == 0 && _captureTestClock > 3)
        {
            var enemy = _world.Bases.Known().FirstOrDefault(b => b.Team != pc.Team && b.Alive);
            if (enemy.Id == 0)
            {
                // Fog: look for one in the other sectors, one after another.
                if (_captureTestRetry <= 0 && _world.MapSectors.OrderBy(x => x.SectorId).ToList() is { Count: > 0 } map)
                {
                    _captureTestRetry = 20;
                    _net!.SetAutopilot(1, 3, 0, map[++_captureTestTour % map.Count].SectorId, Vector3.Zero);
                }
                return;
            }
            (_captureTestBase, _captureTestTeam) = (enemy.Id, pc.Team);
            Next($"flying to station {enemy.Id} in sector {enemy.Sector}");
            _net!.SetAutopilot(1, 3, 0, enemy.Sector, Vector3.Zero);
            return;
        }
        if (_world.Bases.Info(_captureTestBase) is not { } target)
            return;
        if (_captureTestStep is 2 or 3)
            TargetMarkers.SetFocus(GameContent.BaseLockId(_captureTestBase)); // the pane shows it throughout
        bool there = _world.Bases.SectorOf(_captureTestBase) == _world.LocalSector;
        switch (_captureTestStep)
        {
            case 1 when there:
                DisengageAutopilot();
                LoadoutState.Shared.SelectedBaseId = _captureTestBase; // where the next launch goes, once it is ours
                Next("there");
                break;
            case 2 when target.ShieldDown:
                Next("shield down, docking");
                break;
            case 3 when target.Team == _captureTestTeam:
                Next(there ? "captured, and launched from it. DONE" : "captured, but launched elsewhere. FAILED");
                break;
            case 3 when _captureTestRetry <= 0:
                _captureTestRetry = 20;
                _net!.SetAutopilot(1, 1, _captureTestBase, 0, Vector3.Zero);
                break;
        }

        void Next(string what)
        {
            Log.Print(
                $"[capture-test] step {_captureTestStep}: {what} (sector {_world.LocalSector}, "
                    + $"{(_world.Bases.Info(_captureTestBase) is { } b ? $"team {b.Team}, hull {b.HealthFrac:P0}, shield {b.ShieldFrac:P0}" : "station unknown")}, reconciles {pc.ReconcileCount})"
            );
            _captureTestStep++;
            (_captureTestClock, _captureTestRetry) = (0, 0);
        }
    }
}
