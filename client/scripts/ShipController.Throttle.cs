using Godot;
using StellarAllegiance.Shared;
using StellarAllegiance.Ui;

// Allegiance's engine controls, beside W/S (which still mean full / reverse while held): a held throttle
// that keeps the speed you set, matching the target's speed, and vector lock (keep your velocity while you
// turn). All of it ends up in the ordinary input: the throttle as Thrust, vector lock as its own flag.
public partial class ShipController
{
    private const float ThrottleNotches = 10f; // steps from stop to full speed

    // What the HUD shows (SystemRing). Stick is where the mouse stick rests, in screen directions; zero
    // unless it is set to stay where you leave it.
    public static float HeldThrottle { get; private set; }
    public static float ThrustNow { get; private set; } // -1..1, what the engine is pushing
    public static bool VectorLockOn { get; private set; }
    public static Vector2 HeldStick { get; private set; }

    private float _thrustAxis; // this frame's W/S (or trigger), before the held throttle joins in

    // Notches arrive as events, not polled state: a wheel click is a press and release within one frame.
    private void HandleThrottleInput(InputEvent e)
    {
        if (_world.Ships.LocalShip is not { } pc)
            return;
        if (e.IsActionPressed(InputNames.ThrottleUp, allowEcho: true))
            StepThrottle(1);
        else if (e.IsActionPressed(InputNames.ThrottleDown, allowEcho: true))
            StepThrottle(-1);
        else if (e.IsActionPressed(InputNames.ThrottleZero))
            SetThrottle(pc, 0f);
        else if (e.IsActionPressed(InputNames.ThrottleThird))
            SetThrottle(pc, 1f / 3f);
        else if (e.IsActionPressed(InputNames.ThrottleTwoThirds))
            SetThrottle(pc, 2f / 3f);
        else if (e.IsActionPressed(InputNames.ThrottleFull))
            SetThrottle(pc, 1f);
        else if (e.IsActionPressed(InputNames.MatchSpeed) && TargetSpeed() is null)
            SfxManager.Instance?.PlayUi(SfxManager.SfxId.ActionDenied);
        else if (e.IsActionPressed(InputNames.VectorLock) && !ApEngagedLocal && RipcordLeft == 0)
        {
            VectorLockOn = !VectorLockOn;
            SfxManager.Instance?.PlayUi(SfxManager.SfxId.VectorLock);
        }

        // From the autopilot, step from the speed it left us at.
        void StepThrottle(int notches)
        {
            float from = ApEngagedLocal && pc.MaxSpeed > 0f ? pc.Speed / pc.MaxSpeed : HeldThrottle;
            SetThrottle(pc, (Mathf.Round(Mathf.Min(from, 1f) * ThrottleNotches) + notches) / ThrottleNotches);
        }
    }

    // Setting the throttle is flying: it takes over from the autopilot and ends a ripcord.
    private void SetThrottle(PredictionController pc, float value)
    {
        if (ApEngagedLocal)
            DisengageAutopilot();
        if (RipcordLeft > 0)
            CancelRipcord(pc);
        HeldThrottle = Mathf.Clamp(value, 0f, 1f);
    }

    // Hands off: throttle and vector lock off and the mouse stick centered, from this frame's input on.
    private void ReleaseControls()
    {
        HeldThrottle = 0f;
        VectorLockOn = false;
        _input.Thrust = _thrustAxis;
        _input.VectorLock = false;
        if (_stickHold)
        {
            _input.Yaw = _input.Pitch = 0f;
            _stickYaw = _stickPitch = 0f;
        }
    }

    // Folds the held throttle and vector lock into this frame's input, after SampleInput. Both survive an open
    // chat or map, so the ship flies on while you type.
    private void TickThrottle(PredictionController pc)
    {
        _thrustAxis = _input.Thrust;
        if (ApEngagedLocal || RipcordLeft > 0)
        {
            HeldThrottle = 0f;
            VectorLockOn = false;
        }
        if (
            !_autoFly
            && InputGate.FlightInputFree
            && Input.IsActionPressed(InputNames.MatchSpeed)
            && pc.MaxSpeed > 0f
            && TargetSpeed() is { } speed
        )
            SetThrottle(pc, speed / pc.MaxSpeed);

        if (ShipLoadout.Active || WorldRenderer.MatchOver)
            return;
        if (_thrustAxis >= 0f)
            _input.Thrust = Mathf.Max(_thrustAxis, HeldThrottle);
        _input.VectorLock = VectorLockOn && _thrustAxis == 0f; // W and S push while held
    }

    // While the server flies us its thrust isn't sent, so the speed it keeps stands in for it.
    private void ShowThrust(PredictionController pc) =>
        ThrustNow =
            !pc.AutopilotActive ? Mathf.Clamp(_input.Thrust, -1f, 1f)
            : pc.MaxSpeed > 0f ? Mathf.Clamp(pc.Speed / pc.MaxSpeed, 0f, 1f)
            : 0f;

    private float? TargetSpeed() =>
        _world.Ships.Nodes.TryGetValue(TargetMarkers.FocusedId, out var node)
        && node is RemoteShip { Visible: true } ship
        && SectorView.InSector(ship, _world.LocalSector)
            ? ship.Velocity.Length()
            : null;

    // Allegiance's squared response: gentle near the center, full at the edge. Keys (-1/0/1) are unaffected.
    private float Curve(float v) => _stickCurve ? v * Mathf.Abs(v) : v;

    // A stick that stays put needs a small dead spot, or "straight ahead" can't be found again.
    private float StickAxis(float v)
    {
        const float dead = 0.04f;
        if (_stickHold)
            v = Mathf.Abs(v) <= dead ? 0f : (v - Mathf.Sign(v) * dead) / (1f - dead);
        return Curve(v);
    }

    // ---- Gamepad rumble: hits, and the afterburner's kick ----
    private float _rumbleHealth;
    private bool _rumbleBoost;

    private void TickRumble(PredictionController pc)
    {
        float health = pc.Health + pc.Shield;
        float lost = _rumbleHealth - health;
        bool kick = _input.Boost && !_rumbleBoost && pc.MaxFuel > 0f;
        _rumbleHealth = health;
        _rumbleBoost = _input.Boost;
        if (_autoFly || !UserPrefs.Rumble || (lost < 0.5f && !kick))
            return;
        float strong = lost >= 0.5f ? Mathf.Clamp(lost / 25f, 0.25f, 1f) : 0f;
        foreach (int pad in Input.GetConnectedJoypads())
            Input.StartJoyVibration(pad, 0.4f, strong, 0.2f);
    }

    // --throttle-test: half throttle with missiles away (the ship gets lighter), then vector lock through a
    // turn (the speed must hold while the nose swings off the path), then a full stop.
    private bool _throttleTest;
    private double _throttleTestLog;

    private ShipInputState ThrottleTestInput()
    {
        float t = _stepsSinceSpawn * FlightModel.Dt;
        return new ShipInputState { Firing2 = t is > 3f and < 9f, Yaw = t is > 11f and < 14f ? 0.6f : 0f };
    }

    private void TickThrottleTest(PredictionController pc, double delta)
    {
        float t = _stepsSinceSpawn * FlightModel.Dt;
        HeldThrottle = t is > 2f and < 16f ? 0.5f : 0f;
        VectorLockOn = t is > 10f and < 16f;
        _throttleTestLog += delta;
        if (_throttleTestLog < 1)
            return;
        _throttleTestLog = 0;
        float off = pc.Speed > 1f ? Mathf.RadToDeg(pc.Velocity.AngleTo(pc.GlobalBasis.Z)) : 0f;
        Log.Print(
            $"[throttle-test] t={t:0.0} throttle={HeldThrottle:0.0} vlock={VectorLockOn} speed={pc.Speed:0.0} "
                + $"off-nose={off:0}deg mass={pc.Mass:0.00} reconciles={pc.ReconcileCount}"
        );
    }
}
