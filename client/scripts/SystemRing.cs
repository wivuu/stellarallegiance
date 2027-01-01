using System.Collections.Generic;
using Godot;
using StellarAllegiance.Shared.Net;
using StellarAllegiance.Ui;

// The gauge ring around the crosshair: armor and shield on the inner circle, thrust, fuel, ammo and energy on the outer
// one, where Allegiance had them. What runs down is drawn in blocks, what recovers or moves freely as a smooth arc. A
// gauge only shows on a ship that carries the thing it reads: shield part, afterburner, a gun or cloak that spends
// ammo or energy. Speed, signature and "Spotted" stand under the crosshair, the ship's states (autopilot, vector lock,
// cloak) outside the ring.
//
// A crew GUNNER gets the same ring for the hull they RIDE, centered on their turret's aim. Both seats resolve through
// HudSubject; what only the pilot knows (thrust, fuel pods) is left out for a gunner.
//
// Pure overlay: it draws a `RingReadout`, taken from the subject in flight (`FromSubject`) or fixed in the gallery
// (`SetMock`). Created and wired up by the Hud.
public partial class SystemRing : Control
{
    // Where each gauge starts filling and where it is full, in degrees (0 = right, clockwise). All fill from the bottom.
    private const float ArmorFrom = 153f,
        ArmorTo = 207f;
    private const float ShieldFrom = 27f,
        ShieldTo = -27f;
    private const float ThrustFrom = 195f,
        ThrustTo = 260f;
    private const float FuelFrom = -15f,
        FuelTo = -80f;
    private const float AmmoFrom = 100f,
        AmmoTo = 165f;
    private const float EnergyFrom = 80f,
        EnergyTo = 15f;

    private const float MinScale = 0.6f; // below this the texts run into each other
    private const float SweepInset = 10f; // a pack or pod loading: a thin arc this far inside its gauge
    private const float HitGap = 50f; // the arc toward a ship that is hitting us, outside the outer gauges and their texts
    private const float HitArcSec = 1.5f; // from a hit until its arc has faded out; it is dimming for the last two thirds
    private const float FuelLowFrac = 0.25f;
    private const float EnergyLowFrac = 0.10f;

    private WorldRenderer _world = null!;
    private Camera3D _camera = null!;
    private DefRegistry _defs = null!; // resolves the subject's bolt-weapon range for the reticle centre
    private GameNetClient _net = null!; // whether the enemy sees us

    // Whoever the HUD is about this frame (pilot or crew gunner), sampled in _Process so the gate and
    // the draw can never disagree about which hull they are reading.
    private HudSubject? _subject;

    // Showcase fixture: when set, _Draw reads this fixed snapshot and never consults a world.
    private RingReadout? _mock;

    private float _scale = 1f; // the player's ring size, and what of it fits on this canvas

    // Toward each ship hitting us: the bearing on screen (radians, 0 = right, clockwise) and how bright its arc still is.
    private readonly List<(float Bearing, float Alpha)> _hits = new();

    // The gauges' audible side: shield down / back up and the hull-critical alarm, edge-detected off the
    // same subject the arcs draw (so a gunner hears the hull they ride). Runs whether or not the ring
    // is drawn — the F3 map or the zoom scope hiding the gauges doesn't make the hull any safer.
    private readonly HullCues _cues = new();

    // The scope or a glance to the side replaces the gauges; the ship's states stay on screen.
    private static bool GaugesShown => !ZoomView.Active && !CameraRig.LookingAway;

    // A fully-resolved snapshot of everything the ring draws — the live path derives one from the HUD
    // subject each frame (FromSubject); the gallery hands one straight in via SetMock, so the drawing
    // code never has to know whether a live world exists.
    public readonly record struct RingReadout(
        float Health,
        float MaxHealth,
        float Shield,
        float MaxShield,
        float Fuel,
        float MaxFuel,
        bool HasAfterburner,
        bool FuelLoading,
        float FuelLoadFrac,
        int FuelPods,
        bool ShowEnergy,
        float Energy,
        float MaxEnergy,
        bool ShowAmmo,
        int Ammo,
        int MaxAmmo,
        int AmmoPacks,
        bool AmmoLoading,
        float AmmoLoadFrac,
        bool HasCloak,
        float CloakLevel,
        bool CloakEngaged,
        float? Thrust = null, // -1..1; null = not known (a gunner's captain) or nothing to show
        float HeldThrottle = 0f, // the tick on the thrust arc
        float Speed = 0f,
        bool Autopilot = false,
        bool VectorLock = false,
        bool BayOpen = false, // a carrier with its shield down
        Vector2 Stick = default,
        float Signature = 0f, // how far off we are seen, 1 = the listed ranges; 0 = nothing to show
        bool Seen = false // an enemy team has us on radar
    );

    // Wired up by the Hud (which already resolves these siblings).
    public void Init(WorldRenderer world, Camera3D camera, DefRegistry defs, GameNetClient net)
    {
        _world = world;
        _camera = camera;
        _defs = defs;
        _net = net;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect); // with offsets: it draws by its own Size
        MouseFilter = MouseFilterEnum.Ignore; // never eat clicks meant for the game
        UiFonts.EnsureLoaded(); // custom-draw node reads fonts directly, not via a Theme
    }

    // Render standalone from a fixed readout (UiShowcase). No world, no camera, no defs — Init is
    // never called on this path, so load fonts here instead (this custom-draw node reads them
    // directly, not via a Theme).
    public void SetMock(RingReadout readout, float? scale = null, params (float Bearing, float Alpha)[] hits)
    {
        _hits.AddRange(hits);
        UiFonts.EnsureLoaded();
        MouseFilter = MouseFilterEnum.Ignore;
        _mock = readout;
        _scale = scale ?? 1f;
        Visible = true;
        // Unlike the live path (which re-queues every _Process frame), a mock never ticks — so a
        // later resize (the gallery's container settling into its final layout, a window resize)
        // needs its own trigger to redraw at the new centre.
        Resized += QueueRedraw;
        QueueRedraw();
    }

    public override void _Process(double delta)
    {
        if (_mock is not null)
            return; // showcase fixture: fixed readout, always visible
        _subject = HudSubject.Resolve(_world, _defs);
        PlayHullCues();
        Visible = _subject is not null && !SectorOverview.Active;
        if (Visible)
            QueueRedraw();
    }

    private void PlayHullCues()
    {
        var s = _subject;
        var cue = _cues.Observe(s?.Node, s?.Health ?? 0f, s?.MaxHealth ?? 0f, s?.Shield ?? 0f, s?.MaxShield ?? 0f);
        if (cue == HullCues.Cue.None || SfxManager.Instance is not { } sfx)
            return;
        if ((cue & HullCues.Cue.ShieldDown) != 0)
        {
            sfx.PlayCockpit(SfxManager.SfxId.ShieldDown);
            Voice.Ship("shield_down");
        }
        if ((cue & HullCues.Cue.ShieldUp) != 0)
            sfx.PlayCockpit(SfxManager.SfxId.ShieldUp);
        if ((cue & HullCues.Cue.HullCritical) != 0)
        {
            sfx.PlayUi(SfxManager.SfxId.HullCritical);
            Voice.Ship("hull_critical");
        }
    }

    // Own-hull-only fields come straight off HudSubject, which already zeroes them for a gunner.
    private RingReadout FromSubject(in HudSubject s)
    {
        var seen = _defs.FogOfWar ? _net.Awareness : default; // without fog everyone always sees everyone
        bool flying = s.Pilot is not null;
        return new(
            s.Health,
            s.MaxHealth,
            s.Shield,
            s.MaxShield,
            s.Fuel,
            s.MaxFuel,
            s.HasAfterburner,
            s.Pilot?.FuelLoading ?? false,
            s.Pilot?.FuelLoadFrac ?? 0f,
            s.Pilot?.FuelPods ?? 0,
            s.ShowEnergy,
            s.Energy,
            s.MaxEnergy,
            s.ShowAmmo,
            s.Ammo,
            s.MaxAmmo,
            s.AmmoPacks,
            s.AmmoLoading,
            s.AmmoLoadFrac,
            s.HasCloak,
            s.CloakLevel,
            s.CloakEngaged,
            flying ? ShipController.ThrustNow : null,
            flying ? ShipController.HeldThrottle : 0f,
            s.Velocity.Length(),
            flying && ShipController.ApEngagedLocal,
            flying && ShipController.VectorLockOn,
            s.Pilot?.BayOpen ?? false,
            flying ? ShipController.HeldStick : Vector2.Zero,
            seen.Signature,
            (seen.Flags & AwarenessMessage.FlagSeen) != 0
        );
    }

    // Only ships in sight: a hit from one that isn't says nothing about where it is.
    private void FindHits(Camera3D cam, Vector2 c)
    {
        _hits.Clear();
        if (!UserPrefs.DamageDirection)
            return;
        foreach (var e in _world.Ships.EnemyShips())
        {
            float left = 1f - (float)(_net.SinceHitBy(e.ShipId) / HitArcSec);
            if (left <= 0f)
                continue;
            Vector3 at = e.GlobalPosition;
            Vector3 seen = cam.GlobalTransform.AffineInverse() * at;
            Vector2 toward = cam.IsPositionBehind(at) ? new Vector2(seen.X, -seen.Y) : cam.UnprojectPosition(at) - c;
            _hits.Add((toward.Angle(), Mathf.Min(1f, left * 1.5f)));
        }
    }

    public override void _Draw()
    {
        if (_mock is { } mock)
        {
            // Size, not the viewport: the gallery embeds the ring in a box.
            DrawHits(Size * 0.5f);
            DrawGauges(Size * 0.5f, mock);
            DrawStates(Size * 0.5f, HudLayout.RingOuter * _scale, mock);
            return;
        }
        if (_subject is not { } s)
            return;

        _scale = Mathf.Max(MinScale, UserPrefs.GaugeRingScale * HudLayout.Fit(Size));
        RingReadout now = FromSubject(s);
        Vector2 c = Size * 0.5f;
        if (!GaugesShown)
        {
            float radius = ZoomView.Active ? ZoomView.Radius(Size) : HudLayout.RingOuter * HudLayout.Fit(Size);
            DrawStates(c, radius, now);
            if (now.Seen)
                DrawSpotted(c + new Vector2(radius + 8f, radius * 0.66f));
            return;
        }
        // Around the crosshair: HudSubject.AimPoint is the very point TargetMarkers draws it on, in either seat.
        if (!_camera.IsPositionBehind(s.AimPoint))
            c = _camera.UnprojectPosition(s.AimPoint);
        FindHits(_camera, c);
        DrawHits(c);
        DrawGauges(c, now);
        DrawStates(c, HudLayout.RingOuter * _scale, now);
    }

    private void DrawHits(Vector2 c)
    {
        float radius = HudLayout.RingOuter * _scale + HitGap;
        foreach (var (bearing, alpha) in _hits)
        {
            Color red = new(DesignTokens.Danger, alpha);
            float half = Mathf.DegToRad(14f);
            DrawArc(c, radius, bearing - half, bearing + half, 24, red, 9f, true);
            DrawArc(c, radius + 8f, bearing - half * 0.5f, bearing + half * 0.5f, 12, red, 4f, true);
        }
    }

    private void DrawGauges(Vector2 c, in RingReadout r)
    {
        float inner = HudLayout.RingInner * _scale;
        float outer = HudLayout.RingOuter * _scale;
        // Names and numbers: beside the inner arcs, and above and below the ends of the outer ones.
        float side = inner + 14f;
        float topX = outer * 0.17f + 19f;
        float bottomX = outer * 0.2f + 18f;
        float topY = -outer - 10f;
        float bottomY = outer + 16f;

        float armor = Fraction(r.Health, r.MaxHealth);
        Color armorColor = HudDraw.Armor(armor);
        HudDraw.ArcBlocks(this, c, inner, ArmorFrom, ArmorTo, armor, armorColor);
        DrawStacked(c + new Vector2(-side, 0f), HudDraw.Percent(armor), "Armor", armorColor, rightAlign: true);

        if (r.MaxShield > 0f)
        {
            float shield = Fraction(r.Shield, r.MaxShield);
            HudDraw.Arc(this, c, inner, ShieldFrom, ShieldTo, shield, DesignTokens.GaugeShield);
            DrawStacked(
                c + new Vector2(side, 0f),
                HudDraw.Percent(shield),
                "Shield",
                DesignTokens.GaugeShield,
                rightAlign: false
            );
        }

        if (r.Thrust is { } thrust)
        {
            float push = Mathf.Abs(thrust);
            HudDraw.Arc(this, c, outer, ThrustFrom, ThrustTo, push, DesignTokens.GaugeFuel);
            if (r.HeldThrottle > 0f)
                DrawTick(c, outer, Mathf.Lerp(ThrustFrom, ThrustTo, r.HeldThrottle));
            string name = thrust < 0f ? "Reverse" : "Thrust";
            HudDraw.Reading(this, c + new Vector2(-topX, topY), HudDraw.Percent(push), name, DesignTokens.GaugeFuel, true);
        }

        if (r.HasAfterburner && r.MaxFuel > 0f)
        {
            float fuel = Fraction(r.Fuel, r.MaxFuel);
            Color color = fuel > FuelLowFrac ? DesignTokens.GaugeFuel : DesignTokens.GaugeCritical;
            HudDraw.ArcBlocks(this, c, outer, FuelFrom, FuelTo, fuel, color);
            // The burner is dead until a new pod has loaded.
            DrawSupply(
                c + new Vector2(topX, topY),
                HudDraw.Percent(fuel),
                "Fuel",
                color,
                r.FuelPods,
                r.FuelLoading ? r.FuelLoadFrac : null,
                rightAlign: false
            );
            if (r.FuelLoading)
                HudDraw.Arc(this, c, outer - SweepInset, FuelFrom, FuelTo, r.FuelLoadFrac, DesignTokens.Warn, 2f);
        }

        if (r.ShowAmmo && r.MaxAmmo > 0)
        {
            Color color = r.Ammo > 0 ? DesignTokens.GaugeAmmo : DesignTokens.GaugeCritical;
            HudDraw.ArcBlocks(this, c, outer, AmmoFrom, AmmoTo, Fraction(r.Ammo, r.MaxAmmo), color);
            DrawSupply(
                c + new Vector2(-bottomX, bottomY),
                $"{r.Ammo}",
                "Ammo",
                color,
                r.AmmoPacks,
                r.AmmoLoading ? r.AmmoLoadFrac : null,
                rightAlign: true
            );
            if (r.AmmoLoading)
                HudDraw.Arc(this, c, outer - SweepInset, AmmoFrom, AmmoTo, r.AmmoLoadFrac, DesignTokens.Warn, 2f);
        }

        if (r.ShowEnergy && r.MaxEnergy > 0f)
        {
            float energy = Fraction(r.Energy, r.MaxEnergy);
            Color color = energy > EnergyLowFrac ? DesignTokens.GaugeEnergy : DesignTokens.GaugeCritical;
            HudDraw.Arc(this, c, outer, EnergyFrom, EnergyTo, energy, color);
            HudDraw.Reading(this, c + new Vector2(bottomX, bottomY), HudDraw.Percent(energy), "Energy", color, false);
        }

        // Under the crosshair, clear of a countdown (HudLayout.Countdown).
        float speedY = Mathf.Max(inner * 0.76f, 82f);
        HudDraw.Text(
            this,
            c + new Vector2(0f, speedY),
            $"{r.Speed:0} u/s",
            DesignTokens.TextHi,
            HudDraw.NumberSize,
            HorizontalAlignment.Center,
            UiFonts.Light
        );
        if (r.Signature > 0f)
            HudDraw.Text(
                this,
                c + new Vector2(0f, speedY + 15f),
                $"Signature {r.Signature * 100f:0}%",
                DesignTokens.Text2,
                HudDraw.SmallSize,
                HorizontalAlignment.Center
            );
        if (r.Seen)
            DrawSpotted(c + new Vector2(-SpottedWidth * 0.5f, speedY + 32f));

        // Where a mouse stick that stays put is resting: the turn it commands, as a dot inside the ring.
        if (r.Stick != Vector2.Zero)
        {
            Vector2 dot = c + r.Stick * (inner - 14f);
            DrawLine(c, dot, new Color(DesignTokens.TextHi, 0.25f), 1f, true);
            DrawCircle(dot, 2.5f, DesignTokens.TextHi);
        }
    }

    // What the ship is doing, in the four corners just outside a circle of this radius.
    private void DrawStates(Vector2 c, float radius, in RingReadout r)
    {
        float x = radius + 8f;
        float y = radius * 0.66f;
        if (r.Autopilot)
            State(new Vector2(-x, -y), "Autopilot", DesignTokens.TextHi);
        if (r.VectorLock)
            State(new Vector2(x, -y), "Vector lock", DesignTokens.TextHi);
        if (r.BayOpen)
            State(new Vector2(-x, y), "Bay open, shield down", DesignTokens.Warn);
        else if (r.HasCloak && (r.CloakEngaged || r.CloakLevel > 0f))
        {
            // Swells while the cloak is still closing or opening.
            bool moving = r.CloakLevel < 0.995f;
            Color color =
                r.MaxEnergy > 0f && r.Energy <= r.MaxEnergy * EnergyLowFrac ? DesignTokens.Danger : DesignTokens.TextHi;
            State(new Vector2(-x, y), $"Cloaked {HudDraw.Percent(r.CloakLevel)}", moving ? HudDraw.Pulse(color) : color);
        }

        void State(Vector2 at, string text, Color color) =>
            HudDraw.Text(
                this,
                c + at,
                text,
                color,
                HudDraw.TextSize,
                at.X < 0f ? HorizontalAlignment.Right : HorizontalAlignment.Left
            );
    }

    private static float Fraction(float value, float max) => max > 0f ? Mathf.Clamp(value / max, 0f, 1f) : 0f;

    // Beside an inner arc: the number over the name.
    private void DrawStacked(Vector2 at, string number, string name, Color color, bool rightAlign)
    {
        var align = rightAlign ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        HudDraw.Text(this, at + new Vector2(0f, -3f), number, DesignTokens.TextHi, HudDraw.NumberSize, align, UiFonts.Light);
        HudDraw.Text(this, at + new Vector2(0f, 12f), name, color, HudDraw.SmallSize, align);
    }

    // A gauge with spares aboard: what is left and `+N` spares, or how far the next one has loaded.
    private void DrawSupply(Vector2 at, string number, string name, Color color, int spares, float? loading, bool rightAlign)
    {
        if (loading is { } done)
        {
            HudDraw.Reading(this, at, HudDraw.Percent(done), "Loading", DesignTokens.Warn, rightAlign);
            return;
        }
        float width = HudDraw.Reading(this, at, number, name, color, rightAlign) + 8f;
        if (spares > 0)
            HudDraw.Text(
                this,
                at + new Vector2(rightAlign ? -width : width, 0f),
                $"+{spares}",
                DesignTokens.Text2,
                HudDraw.SmallSize,
                rightAlign ? HorizontalAlignment.Right : HorizontalAlignment.Left
            );
    }

    // The throttle the pilot has set, across the thrust arc.
    private void DrawTick(Vector2 c, float radius, float degrees)
    {
        Vector2 dir = Vector2.FromAngle(Mathf.DegToRad(degrees));
        DrawLine(c + dir * (radius - 7f), c + dir * (radius + 7f), DesignTokens.TextHi, 2f, true);
    }

    // The enemy sees us: an eye and the word, from `at` to the right.
    private void DrawSpotted(Vector2 at)
    {
        DrawEye(at + new Vector2(6f, -4f), DesignTokens.Warn);
        HudDraw.Text(this, at + new Vector2(EyeWidth, 0f), Spotted, DesignTokens.Warn);
    }

    private const string Spotted = "Spotted";
    private const float EyeWidth = 17f; // with the gap after it

    private static float SpottedWidth => EyeWidth + HudDraw.Width(Spotted);

    // An open eye, 12 px wide.
    private void DrawEye(Vector2 eye, Color color)
    {
        const float half = 6f;
        const float lift = 3.5f; // of a lid's middle over the corners; each lid is an arc
        const float r = (half * half + lift * lift) / (2f * lift);
        float span = Mathf.Asin(half / r);
        DrawArc(eye + new Vector2(0f, r - lift), r, -Mathf.Pi / 2f - span, -Mathf.Pi / 2f + span, 12, color, 1.5f, true);
        DrawArc(eye - new Vector2(0f, r - lift), r, Mathf.Pi / 2f - span, Mathf.Pi / 2f + span, 12, color, 1.5f, true);
        DrawCircle(eye, 2f, color);
    }
}
