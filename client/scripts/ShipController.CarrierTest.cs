using System.Linq;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;

// --carrier-test (add --fighter to burn fuel too, where the team has the Enh Fighter): buys a Carrier drone as the
// commander, orders it off across the sector, and flies through its bay while it moves, logging how far the prediction
// strayed on the way and what the landing gave back. Then it leaves through a gate and ripcords back to the carrier.
// About 5 minutes at the stock prices and times. With a friendly carrier already flying, a drone's or a pilot's whose
// shield is down, it lands on that one instead.
// --carrier-test=fly launches an Attack Carrier (the server's content must sell it), waits, and lowers its shield.
public partial class ShipController
{
    private bool _carrierTest;
    private bool _carrierTestFlies; // =fly
    private int _carrierTestStep;
    private double _carrierTestClock;
    private double _carrierTestTotal;
    private double _carrierTestRetry;
    private ulong _carrierTestId;
    private uint _carrierTestSector;
    private bool _carrierTestBoost;
    private Vector3? _carrierTestAim; // null = hands off
    private int _carrierTestReconciles;
    private float _carrierTestWorst;
    private float _carrierTestOffAxis;
    private int _carrierTestSeen;
    private ulong _carrierTestShip;
    private int _carrierTestPasses;

    private ShipInputState CarrierTestInput()
    {
        if (_carrierTestAim is not { } at || _world.Ships.LocalShip is not { } ship)
            return default;
        var (p, q) = (ship.GlobalPosition, ship.GlobalBasis.GetRotationQuaternion());
        var input = AutoSteer.SteerToPoint(
            new Vec3(p.X, p.Y, p.Z),
            new Quat(q.X, q.Y, q.Z, q.W),
            new Vec3(at.X, at.Y, at.Z),
            turnGain: 3f,
            thrustWhenFacing: 1f,
            avoid: (_, dir) => dir
        );
        input.Firing = _carrierTestBoost; // spend something for the landing to give back
        return input;
    }

    private void TickCarrierTest(PredictionController pc, double delta)
    {
        const int Passes = 2;
        _carrierTestClock += delta;
        _carrierTestTotal += delta;
        _carrierTestRetry -= delta;
        Vector3 pos = pc.GlobalPosition;
        if (_carrierTestFlies)
        {
            if (_carrierTestStep == 0 && _carrierTestClock > 8)
            {
                _net!.SendShieldSwitch(true);
                Input.ParseInputEvent(new InputEventAction { Action = InputNames.ViewOrbit, Pressed = true });
                Next($"shield {pc.Shield:0}, lowering it");
            }
            else if (_carrierTestStep == 1 && pc.BayOpen)
                Next($"bay open, shield {pc.Shield:0}");
            return;
        }

        var carrier = _world
            .Ships.Nodes.Values.OfType<RemoteShip>()
            .FirstOrDefault(s =>
                s.Team == pc.Team
                && (_carrierTestId == 0 ? s.BayOpen : s.ShipId == _carrierTestId)
                && _defs!.TryGetShipDef((byte)s.Class, out var d)
                && (d.Roles & HullRoles.Carrier) != 0
            );
        if (_carrierTestShip != _net!.LocalShipId)
        {
            // A new ship (the last one was lost, or docked): line up again.
            if (_carrierTestShip != 0)
                Log.Print($"[carrier-test] {_carrierTestTotal:0}s a new ship, at step {_carrierTestStep}");
            _carrierTestShip = _net.LocalShipId;
            _carrierTestReconciles = pc.ReconcileCount;
            if (_carrierTestStep is 2 or 3)
                _carrierTestStep = 1;
        }
        if (_carrierTestStep > 1 && carrier is null)
            return;
        if (pc.ReconcileCount != _carrierTestSeen)
        {
            _carrierTestSeen = pc.ReconcileCount;
            if (_carrierTestSeen > 0)
                Log.Print(
                    $"[carrier-test] {_carrierTestTotal:0.0}s correction of {pc.LastReconcileError:0.00} u at step {_carrierTestStep}, "
                        + $"{pc.Speed:0} u/s, hull {pc.Health:0}, {(carrier is null ? -1 : pos.DistanceTo(carrier.GlobalPosition)):0} u from the carrier, "
                        + $"{FromBase(pos):0} u from a base"
                );
        }
        switch (_carrierTestStep)
        {
            case 0 when carrier is not null:
            case 1 when carrier is not null:
                _carrierTestId = carrier.ShipId;
                _carrierTestSector = _world.LocalSector;
                // Straight on, or back through the middle from far out: beyond the edge the pilot would take damage.
                float inside = _world.LocalSectorRadius * 0.7f;
                Vector3 from = carrier.GlobalPosition;
                Vector3 far = from.Length() < inside / 2 ? from + carrier.GlobalBasis.Z * 9000f : from * -9f;
                _net!.SendOrder(carrier.ShipId, 3, 0, _carrierTestSector, far.LimitLength(inside));
                _carrierTestStep = 1;
                Next($"carrier {carrier.ShipId} is there and ordered across the sector");
                break;
            case 0 or 1 when FromBase(pos) < 400f: // out of the way of what launches here
                _carrierTestAim = pos + pc.GlobalBasis.Z * 100f;
                break;
            case 0 when _carrierTestClock > 3:
                _carrierTestAim = null;
                int index = _defs!.AllDrones().ToList().FindIndex(d => d.Product == BuildProduct.Carrier);
                _net!.SendBuyDrone((byte)index, 0);
                Next("carrier drone ordered");
                break;
            case 2
                when FromBase(carrier!.GlobalPosition) < 400f
                    || carrier.Velocity.Dot(carrier.GlobalBasis.Z) is > 3f and < 35f:
                _carrierTestAim = null; // it is still leaving the base, or turning
                _carrierTestClock = 0;
                break;
            case 2: // around to a point astern, burning fuel and ammo on the way
            {
                Vector3 back = -carrier!.GlobalBasis.Z;
                Vector3 astern = Axis(carrier) + back * 350f;
                bool beside = (pos - carrier.GlobalPosition).Dot(back) < 120f;
                // Not straight through it: out to the side first.
                _carrierTestAim = beside ? astern + carrier.GlobalBasis.X * 160f : astern;
                _carrierTestBoost = _carrierTestClock < 12;
                if (!beside && pos.DistanceTo(astern) < 60f)
                {
                    _carrierTestReconciles = pc.ReconcileCount;
                    _carrierTestWorst = _carrierTestOffAxis = 0f;
                    Next(
                        $"lined up {pos.DistanceTo(carrier.GlobalPosition):0} u astern, fuel {pc.Fuel:0.00}, energy {pc.Energy:0}, ammo {pc.Ammo}"
                    );
                }
                break;
            }
            case 3: // down the bay's axis
            {
                Vector3 fwd = carrier!.GlobalBasis.Z;
                float along = (pos - carrier.GlobalPosition).Dot(fwd);
                // Steer back to the axis, and against the drift across it.
                Vector3 off = pos - Axis(carrier) - fwd * (pos - Axis(carrier)).Dot(fwd);
                Vector3 drift = pc.Velocity - carrier.Velocity;
                drift -= fwd * drift.Dot(fwd);
                _carrierTestAim = pos + fwd * 100f - (off + drift * 1.5f).LimitLength(80f);
                _carrierTestBoost = false;
                if (pc.ReconcileCount > _carrierTestReconciles)
                    _carrierTestWorst = Mathf.Max(_carrierTestWorst, pc.LastReconcileError);
                // The ship is drawn ahead of the carrier in time, so this is the pilot's view of it, not the server's.
                if (Mathf.Abs(along) < 40f)
                    _carrierTestOffAxis = Mathf.Max(_carrierTestOffAxis, off.Length());
                if (along < 90f)
                    break;
                string what =
                    $"out of the bow at {pc.Speed:0} u/s beside a carrier at {carrier.Velocity.Length():0}: landed "
                    + $"{(_net!.SinceLanding < 5 ? $"{_net.SinceLanding:0.0} s ago" : "NO")}, fuel {pc.Fuel:0.00}, energy {pc.Energy:0}, ammo {pc.Ammo}, "
                    + $"{_carrierTestOffAxis:0.0} u off the axis, {pc.ReconcileCount - _carrierTestReconciles} corrections, worst {_carrierTestWorst:0.00} u";
                if (++_carrierTestPasses < Passes)
                    _carrierTestStep = 1;
                Next(what);
                break;
            }
            case 4:
                _carrierTestAim = null;
                _net!.SendOrder(_carrierTestId, 255, 0, 0, Vector3.Zero); // hold there
                Next("carrier told to hold, leaving through the gate");
                break;
            case 5:
                uint other = _world.Alephs.Visible().Count > 0 ? _world.Alephs.Visible()[0].Dest : 0;
                if (_world.LocalSector != _carrierTestSector)
                    Next("in the next sector");
                else if (_carrierTestRetry <= 0)
                {
                    _carrierTestRetry = 20;
                    _net!.SetAutopilot(1, 3, 0, other, Vector3.Zero);
                }
                break;
            case 6 when _world.LocalSector == _carrierTestSector && _carrierTestClock > 3:
                Next(
                    $"back beside the carrier, {pos.DistanceTo(carrier!.GlobalPosition):0} u from it, its energy {carrier.Pools.Energy:0}. DONE"
                );
                break;
            case 6 when _carrierTestClock > 3 && RipcordLeft == 0 && _carrierTestRetry <= 0:
                _carrierTestRetry = 5;
                DisengageAutopilot();
                Log.Print(
                    $"[carrier-test] ripcord to the carrier, can={CanRipcordTo(_carrierTestSector)}, energy {carrier!.Pools.Energy:0}"
                );
                RequestRipcord(RipcordMessage.ModeSector, _carrierTestSector);
                break;
        }

        // The middle of the bay is a little above the hull's centre.
        static Vector3 Axis(RemoteShip s) => s.GlobalPosition + s.GlobalBasis.Y * 2.5f;

        float FromBase(Vector3 at) =>
            _world.Bases.Visible().Select(b => at.DistanceTo(b.Pos)).DefaultIfEmpty(float.MaxValue).Min();

        void Next(string what)
        {
            Log.Print($"[carrier-test] {_carrierTestTotal:0}s step {_carrierTestStep}: {what}");
            _carrierTestStep++;
            (_carrierTestClock, _carrierTestRetry) = (0, 0);
        }
    }
}
