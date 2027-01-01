using Godot;
using StellarAllegiance.Shared;

// Dynamic engine glow for a ship (.PLAN "Engine glow"). Built procedurally in C#
// like the rest of the world visuals (see Sun/AlephView), so there's no scene
// asset to keep in sync. Each ship node owns one EngineGlow and feeds it a
// throttle value every frame; the glow eases toward it so power ramps in/out
// smoothly instead of popping.
//
// A single throttle (0..1) drives the whole effect: per engine nozzle there's an
// emissive flame plume (the engine's HDR bloom — the existing WorldEnvironment
// glow pipeline does the actual blur/shader pass) and a hot inner core; an
// OmniLight3D washes nearby surfaces with engine light. Near full throttle an
// AFTERBURNER ("boost") kicks in: the plume stretches and shifts to a hotter
// blue-white, a smoke trail streams out, and the wash brightens — the visual
// payoff for holding the throttle pinned. The flight model has no separate boost input yet (that's the future "booster" backlog
// item); when it lands, route its level into SetThrottle's boost and the same
// afterburner path lights up on demand.
//
// Coordinates: the ship mesh points local +Z (FlightModel forward), so the
// engines sit at the rear (-Z) and the exhaust streams backward along -Z.
public partial class EngineGlow : Node3D
{
    private static readonly StringName ShownParam = "shown";

    // --- Per-ship configuration, set by WorldRenderer before AddChild. ---

    // Local positions of each engine nozzle (rear face of the hull). One for a
    // Scout's single thruster, two for a Fighter's heavier twin engines.
    public Vector3[] Nozzles = [Vector3.Zero];

    // Per-nozzle size multiplier, parallel to Nozzles (1 = full size). Lets a hull's
    // secondary Booster nozzles burn smaller than its main engine while sharing one
    // glow node/throttle. Null = every nozzle at full size.
    public float[]? NozzleScales;

    // Flame plume size at full throttle (before the afterburner stretch), for a
    // scale-1 nozzle; each nozzle multiplies in its own NozzleScales entry.
    public float NozzleRadius = 0.9f;
    public float PlumeLength = 5.5f;

    // Engine-light reach; scaled by throttle so an idling ship barely glows.
    public float LightRange = 14f;

    // Hot exhaust colour, tinted toward the ship's team hue so friend/foe still
    // reads at a glance. The afterburner blends this toward BoostColor.
    public Color CoreColor = new(0.6f, 0.8f, 1f);

    // --- Tuning ---------------------------------------------------------

    private const float IdleThrottle = 0.12f; // engines never go fully black while alive
    private const float EaseRate = 9f; // spool-UP rate: engines ramp in smoothly (1/s)
    private static readonly Color BoostColor = new(0.85f, 0.92f, 1f); // blue-white afterburner

    // ========================================================================
    //  BOOSTER SMOKE TUNING
    // ========================================================================
    // Each nozzle leaves a chain of motes hanging in space behind the ship. A mote is born as a thin,
    // smooth, glowing streak as long as the gap to the next one, so the fresh exhaust is one unbroken
    // jet even where the chase camera looks straight down it. As it ages it widens into a billow of the
    // explosions' own smoke, lit by the sector's sun, and tears open until nothing is left.
    // A missile leaves the same smoke, but all of them share one pool of motes (MissileSmoke).
    internal const int MotesPerNozzle = 84;
    public bool Smokes = true;
    private const float SmokeLifetime = 0.9f; // seconds; also how long smoke lingers after the boost ends
    internal const float SmokeSpeed = 4f; // how fast the exhaust itself moves back, units per second
    internal const float SmokeSpread = 5f; // how fast motes leave the nozzle's axis, in NozzleRadius per second
    private const float SmokeSwirl = 48f; // how hard the smoke is stirred, in NozzleRadius per second squared
    private const float SmokeBorn = 1.2f; // half width at birth, in NozzleRadius
    private const float SmokeGrown = 12f; // half width at death, in NozzleRadius
    private const int MaxSmokeNozzles = 8; // the shader's array size; more nozzles than this go without smoke
    private const float SmokeOpacity = 0.6f; // of one mote

    private EngineFlame _flame = null!;
    private GpuParticles3D? _smoke; // unless Smokes is off
    private float _smokeShown = 1f; // what the smoke shader last got

    // Compiled once: how the smoke moves (each ship has its own material for the uniforms) and how it
    // is drawn (one material for every trail in the sector).
    private static Shader _smokeMotion = null!;
    private static ShaderMaterial? _smokeLook;
    private static Vector3 _smokeSun; // the sun direction _smokeLook last got

    private OmniLight3D _light = null!;

    private float _target; // requested throttle (0..1)
    private float _shown; // eased throttle actually rendered
    private float _targetBoost; // requested afterburner (0..1)
    private float _shownBoost; // eased afterburner actually rendered
    private float _flicker; // small per-instance phase so engines don't pulse in lockstep
    private float _smokeFade; // seconds of exhaust smoke still potentially in flight; keeps the node drawn while it ages out

    // Spatial audio, riding the ship for free since the players are children of this node. Driven off the EASED
    // throttle/boost in _Process so the sound spools with the glow rather than snapping on input. A loop plays only
    // while it can be heard.
    public enum HullSound : byte
    {
        None, // a missile
        Small,
        Capital,
    }

    public HullSound Hull;
    public float TurnRateDeg; // the hull's fastest turn, for how hard its thrusters work

    private Loop _engineSfx,
        _hullSfx,
        _turnSfx;
    private AudioStreamPlayer3D? _boostSfx;
    private const float EngineUnitSize = 50f;
    private const float EngineMaxDistance = 1400f;
    private const float HumReach = 12f; // times the distance at which a loop is at its loudest

    // Only the engines nearest to the camera are heard: in a crowd the others drown in them, and every playing loop
    // costs time even when it is silent.
    private const int MaxHeard = 16;
    private const float OwnShipDistance = 40f; // the camera is this close to the ship it follows

    // How far away the engine light still shows on the hull, in LightRange. Every light is matched against every mesh
    // around it, seen or not.
    private const float LightSeen = 30f;

    private const ulong ChooseEveryFrames = 10;
    private static readonly System.Collections.Generic.List<EngineGlow> _all = [];
    private static ulong _chosenAt;
    private float _rank;
    private bool _heard;
    private bool _audioBuilt;

    // The booster (EquipmentDef.InteriorSound/ExteriorSound): it ignites and burns on, and dies down at the end. A remote
    // ship's boost is guessed from its speed and hovers, hence the two thresholds and RelightSeconds.
    private const float BoostOn = 0.3f;
    private const float BoostOff = 0.05f;
    private const float BoostDb = -3.4f;
    private const double RelightSeconds = 0.5; // lit again this soon it just burns on
    private EquipmentDef? _booster;
    private bool _burning;
    private string _burnSound = "";
    private double _burntUntil = double.NegativeInfinity;

    private bool _inside;
    private Quaternion _facing = Quaternion.Identity;
    private float _turning; // 0..1, eased

    // The listener sits in this ship's cockpit or turret.
    public void SetInside(bool inside) => _inside = inside;

    public void SetBooster(EquipmentDef? booster) => _booster = booster;

    // Cloaked fraction of the ship's signature (0 = visible), fed every frame by the ship node beside
    // SetThrottle (equipment PR). The plume/smoke meshes fade with the rest of the model through
    // CloakFx's per-instance Transparency; the engine-wash LIGHT is no mesh, so it dims here — a
    // cloaked hull must not keep lighting up the rocks around it.
    public void SetCloak(float cloakLevel) => _cloakDim = 1f - Mathf.Clamp(cloakLevel, 0f, 1f);

    private float _cloakDim = 1f; // wash-light multiplier, 1 = uncloaked

    // Feed the current drive each frame. throttle (0..1) is forward thrust and
    // always glows the engines; boost (0..1) is the afterburner — a SEPARATE input
    // (the local pilot's afterburner key, a PIG's turn-burst, a remote ship near
    // top speed) that stretches/brightens the flame AND is the only thing that
    // lights the exhaust smoke. Both clamped; reverse thrust simply reads as idle.
    public void SetThrottle(float throttle, float boost)
    {
        // Render stress-test: the inert stress fleet feeds throttle 0, which would gate the whole
        // glow node dark (ApplyVisual) — so a parked ship costs nothing to draw and the measurement
        // lies about a real, moving fleet. Floor the plume lit so it renders like a ship under power.
        if (StressRender.ForceGlow)
            throttle = Mathf.Max(throttle, 0.9f);
        _target = Mathf.Clamp(throttle, 0f, 1f);
        _targetBoost = Mathf.Clamp(boost, 0f, 1f);
    }

    // AssetPreloader calls this before its threaded loads begin: the smoke loads textures.
    internal static void WarmShaders()
    {
        if (_smokeLook != null)
            return;
        _smokeMotion = new Shader { Code = SmokeMotionCode };
        _smokeLook = NewSmokeLook(new Shader { Code = SmokeLookCode }, SmokeBorn, SmokeGrown, SmokeOpacity, 0.55f, 0f);
        var pooled = new Shader { Code = SmokeLookCode.Replace("render_mode", "#define POOLED\nrender_mode") };
        MissileSmokeLook = NewSmokeLook(pooled, SmokeBorn, SmokeGrown, SmokeOpacity, 0.55f, 0f);
        MissileSmokeLook.SetShaderParameter("swirl", SmokeSwirl);
        DamageSmokeLook = NewSmokeLook(_smokeLook.Shader, 0.6f, 5.5f, 0.85f, 0.24f, 1f);
        RockDustLook = NewSmokeLook(_smokeLook.Shader, 0.8f, 6f, 1f, 0.2f, 0.35f);

        static ShaderMaterial NewSmokeLook(Shader shader, float born, float grown, float opacity, float grey, float wispy)
        {
            var look = new ShaderMaterial { Shader = shader };
            foreach (string map in new[] { "six_a", "six_b" })
                look.SetShaderParameter(map, GD.Load<TextureLayered>($"res://assets/fx/explosion_{map}.png"));
            look.SetShaderParameter("born", born);
            look.SetShaderParameter("grown", grown);
            look.SetShaderParameter("opacity", opacity);
            look.SetShaderParameter("grey", grey);
            look.SetShaderParameter("wispy", wispy);
            return look;
        }
    }

    // The same smoke rising from a damaged hull (HullDamage).
    internal static ShaderMaterial DamageSmokeLook { get; private set; } = null!;

    // The smoke of a ship's booster, for motes that are not particles (MissileSmoke).
    internal static ShaderMaterial MissileSmokeLook { get; private set; } = null!;

    // And the dust of rock being cut or ground (RockSpray).
    internal static ShaderMaterial RockDustLook { get; private set; } = null!;

    // One sun per sector, so this moves only on a sector change.
    internal static void LightSmoke()
    {
        if (_smokeSun == Sun.SkyDirection)
            return;
        _smokeSun = Sun.SkyDirection;
        _smokeLook!.SetShaderParameter("sun_dir", _smokeSun);
        MissileSmokeLook.SetShaderParameter("sun_dir", _smokeSun);
        DamageSmokeLook.SetShaderParameter("sun_dir", _smokeSun);
        RockDustLook.SetShaderParameter("sun_dir", _smokeSun);
    }

    public override void _Ready()
    {
        WarmShaders();
        _flicker = GD.Randf() * Mathf.Tau;

        var avg = Vector3.Zero;
        var scales = new float[Nozzles.Length];
        for (int i = 0; i < Nozzles.Length; i++)
        {
            avg += Nozzles[i];
            scales[i] = NozzleScale(i);
        }
        _flame = EngineFlame.Create(Nozzles, scales, NozzleRadius, PlumeLength, CoreColor);
        AddChild(_flame);
        avg /= Nozzles.Length;
        if (Smokes)
        {
            _smoke = BuildSmoke();
            AddChild(_smoke);
        }

        // One engine-wash light for the whole ship, parked just behind the nozzles.
        _light = new OmniLight3D
        {
            Position = avg + new Vector3(0f, 0f, -PlumeLength * 0.3f),
            OmniRange = LightRange,
            LightColor = CoreColor,
            LightEnergy = 0f,
            // Diffuse wash only. This close to a metal hull the highlight is a mirror image of the light,
            // and it bloomed into a second pair of "engines" on the Bomber's tail fins.
            LightSpecular = 0f,
            ShadowEnabled = false,
            DistanceFadeEnabled = true,
            DistanceFadeBegin = LightRange * LightSeen * 0.6f,
            DistanceFadeLength = LightRange * LightSeen * 0.4f,
        };
        AddChild(_light);

        ApplyVisual(0f, 0f); // start dark; _Process lights it once throttle is fed
    }

    private AudioStreamPlayer3D NewPlayer(float near, float reach)
    {
        var player = new AudioStreamPlayer3D
        {
            Bus = "Engines",
            UnitSize = near,
            MaxDistance = reach,
            Position = new Vector3(0f, 0f, -PlumeLength * 0.3f), // behind the hull, with the wash light
        };
        AddChild(player);
        return player;
    }

    private struct Loop
    {
        private AudioStreamPlayer3D? _player;
        private SfxManager.SfxId? _sound;
        private bool _playing;

        // `near` = how far away it is still at full volume.
        public void Play(EngineGlow on, SfxManager.SfxId sound, float db, float near, float reach, float pitch = 1f)
        {
            if (db < -50f || on._rank > reach * reach)
            {
                Stop();
                return;
            }
            _player ??= on.NewPlayer(near, reach);
            if (_sound != sound)
            {
                _player.Stream = SfxManager.Instance?.GetStream(sound);
                (_player.UnitSize, _player.MaxDistance) = (near, reach);
                (_sound, _playing) = (sound, false);
            }
            _player.VolumeDb = db;
            _player.PitchScale = pitch;
            if (!_playing)
                _player.Play();
            _playing = true;
        }

        public void Stop()
        {
            if (_playing)
                _player!.Stop();
            _playing = false;
        }
    }

    // Map an eased 0..1 drive level onto a playable VolumeDb, fading to silence at 0.
    // Endpoints toned down ~1.4 dB (a 15% quieter linear amplitude) from the original -26/-2.
    private static float DriveToDb(float level) =>
        level <= 0.001f ? -80f : Mathf.Lerp(-27.4f, -3.4f, Mathf.Clamp(level, 0f, 1f));

    private float NozzleScale(int i) => NozzleScales != null && i < NozzleScales.Length ? NozzleScales[i] : 1f;

    // One emitter serves every nozzle, taking them in turn: a Fighter has five, and an emitter costs far
    // more than its motes. World-anchored: a mote keeps its own path once emitted and the ship flies away
    // from it, so the trail stays put when the ship turns.
    private GpuParticles3D BuildSmoke()
    {
        int count = Mathf.Min(Nozzles.Length, MaxSmokeNozzles);
        var nozzles = new Vector4[MaxSmokeNozzles]; // where, and how big
        for (int i = 0; i < count; i++)
            nozzles[i] = new Vector4(Nozzles[i].X, Nozzles[i].Y, Nozzles[i].Z, NozzleRadius * NozzleScale(i));
        // Trails side by side merge as they widen, so a ship with more nozzles needs fewer billows from each.
        float billowing = 1f / Mathf.Sqrt(count);
        var flow = new SmokeFlow(MotesPerNozzle * count, SmokeLifetime, SmokeSpeed, SmokeSpread, SmokeSwirl, billowing);
        return NewSmoke(nozzles, count, flow, CoreColor, _smokeLook!);
    }

    // How smoke leaves its nozzles; speeds as in SmokeSpeed, SmokeSpread and SmokeSwirl.
    internal readonly record struct SmokeFlow(
        int Amount,
        float Lifetime,
        float Speed,
        float Spread,
        float Swirl,
        float Billowing
    );

    // A smoke trail out of `nozzles` (place and radius), blown toward the emitter's -Z. Damaged hulls use it too.
    internal static GpuParticles3D NewSmoke(Vector4[] nozzles, int count, SmokeFlow flow, Color tint, ShaderMaterial look)
    {
        var motion = new ShaderMaterial { Shader = _smokeMotion };
        motion.SetShaderParameter("nozzles", nozzles);
        motion.SetShaderParameter("count", count);
        motion.SetShaderParameter("billowing", flow.Billowing);
        motion.SetShaderParameter("life_s", flow.Lifetime);
        motion.SetShaderParameter("gap_s", flow.Lifetime * count / flow.Amount);
        motion.SetShaderParameter("speed", flow.Speed);
        motion.SetShaderParameter("spread", flow.Spread);
        motion.SetShaderParameter("swirl", flow.Swirl);
        motion.SetShaderParameter("tint", tint);
        return new GpuParticles3D
        {
            Amount = flow.Amount,
            Lifetime = flow.Lifetime,
            LocalCoords = false,
            ProcessMaterial = motion,
            DrawPass1 = new QuadMesh { Size = new Vector2(2f, 2f) }, // corners at ±1; the shader places them
            MaterialOverride = look,
            FixedFps = 0, // Sample the moving nozzle every frame to reduce gaps at speed.
            Emitting = false, // until the owner says so
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            // Room for the whole trail, turns included: it must not vanish when the ship leaves the picture.
            // It still sorts by the ship, so the flame stays in front of it.
            VisibilityAabb = new Aabb(new Vector3(-90f, -90f, -300f), new Vector3(180f, 180f, 310f)),
            SortingUseAabbCenter = false,
        };
    }

    public override void _Process(double delta)
    {
        var t0 = PerfBuckets.Now();
        // Ease the rendered throttle toward the request (frame-rate independent) so
        // power ramps smoothly. A ship sitting at zero throttle eases to true zero and
        // goes fully dark (ApplyVisual) — no idle pilot glow on a parked engine.
        float dt = (float)delta;
        _shown = EaseToward(_shown, _target, dt);
        _shownBoost = EaseToward(_shownBoost, _targetBoost, dt);
        _flicker += dt * 12f; // slow enough that turbulence reads as flow, not a strobe
        _smokeFade = Mathf.Max(0f, _smokeFade - dt); // count down the lingering-smoke window
        ApplyVisual(_shown, _shownBoost);
        if (_smoke != null && _smokeShown != 1f - _smoke.Transparency)
        {
            // Godot does not apply Transparency (a cloak, or a ship fading in or out) to this shader.
            _smokeShown = 1f - _smoke.Transparency;
            _smoke.SetInstanceShaderParameter(ShownParam, _smokeShown);
        }
        LightSmoke();

        ChooseNearest();
        if (_heard)
            DriveAudio(dt);
        PerfBuckets.Add(PerfBuckets.Glow, t0);
    }

    public override void _EnterTree() => _all.Add(this);

    public override void _ExitTree() => _all.Remove(this);

    // Which engines are heard and which of their lights are seen, for all of them at once.
    private void ChooseNearest()
    {
        ulong frame = Engine.GetProcessFrames();
        if (frame - _chosenAt < ChooseEveryFrames || GetViewport().GetCamera3D() is not { } camera)
            return;
        _chosenAt = frame;
        Vector3 ear = camera.GlobalPosition;
        foreach (var glow in _all)
        {
            glow._rank = ear.DistanceSquaredTo(glow.GlobalPosition);
            float seen = glow.LightRange * LightSeen;
            glow._light.Visible = glow._rank < seen * seen;
            bool silent = glow._shown <= 0.001f && glow._shownBoost <= 0.001f;
            // Our own must be ready to start at once.
            float audible = silent ? Mathf.Max(OwnShipDistance, glow.HumNear * HumReach) : EngineMaxDistance;
            if (glow._rank > audible * audible)
                glow._rank = float.PositiveInfinity;
        }
        _all.Sort((a, b) => a._rank.CompareTo(b._rank));
        for (int i = 0; i < _all.Count; i++)
            _all[i].SetHeard(i < MaxHeard && _all[i]._rank < float.PositiveInfinity);
    }

    private void SetHeard(bool heard)
    {
        if (_heard == heard)
            return;
        _heard = heard;
        _burning = false;
        if (heard)
        {
            _facing = GlobalBasis.GetRotationQuaternion();
            if (_shownBoost > BoostOn)
                _burntUntil = Now; // it was lit before we heard it: no ignition
            return;
        }
        _engineSfx.Stop();
        _hullSfx.Stop();
        _turnSfx.Stop();
        _boostSfx?.Stop();
    }

    private static double Now => Time.GetTicksMsec() / 1000.0;

    private void DriveAudio(float dt)
    {
        bool capital = Hull == HullSound.Capital;
        _engineSfx.Play(
            this,
            capital ? SfxManager.SfxId.CapitalThrust : SfxManager.SfxId.EngineLoop,
            DriveToDb(_shown),
            EngineUnitSize,
            EngineMaxDistance,
            pitch: capital ? Mathf.Lerp(0.9f, 1.1f, _shown) : Mathf.Lerp(0.8f, 1.4f, _shown)
        );
        DriveBooster();
        if (Hull == HullSound.None)
            return;

        // The rest is mixed as in Allegiance: the hum of the ship around us, or of one close by, and the thrusters that
        // turn it.
        if (_inside)
            _hullSfx.Play(
                this,
                capital ? SfxManager.SfxId.CapitalInterior : SfxManager.SfxId.AmbientHum,
                db: -15f,
                EngineUnitSize,
                EngineMaxDistance
            );
        else
            _hullSfx.Play(
                this,
                SfxManager.SfxId.ShipExterior,
                db: 0f,
                HumNear,
                HumNear * HumReach,
                pitch: capital ? 0.5f : 1f
            );

        Quaternion facing = GlobalBasis.GetRotationQuaternion();
        float turned = Mathf.RadToDeg(facing.AngleTo(_facing)) / Mathf.Max(dt, 1e-3f);
        _facing = facing;
        float level = TurnRateDeg > 0f ? Mathf.Min(turned / TurnRateDeg, 1f) : 0f;
        _turning = Mathf.Lerp(_turning, level, 1f - Mathf.Exp(-10f * dt));
        _turnSfx.Play(
            this,
            SfxManager.SfxId.TurnThruster,
            _turning < 0.05f ? -80f : (1f - _turning) * -40f - (_inside ? 4f : 0f),
            60f,
            60f * HumReach,
            pitch: 0.5f + _turning / 3f
        );
    }

    private float HumNear =>
        Hull switch
        {
            HullSound.Capital => 60f,
            HullSound.Small => 20f,
            _ => 0f,
        };

    private void DriveBooster()
    {
        bool burn = _shownBoost > (_burning ? BoostOff : BoostOn);
        string name = (_inside ? _booster?.InteriorSound : _booster?.ExteriorSound) ?? "";
        if (burn == _burning && (!burn || name == _burnSound))
            return;
        if (SfxManager.Instance?.BoosterOf(name) is not { } sound)
            return;
        bool lit = _burning || Now - _burntUntil < RelightSeconds;
        if (!burn)
            _burntUntil = Now;
        (_burning, _burnSound) = (burn, name);
        _boostSfx ??= NewPlayer(EngineUnitSize, EngineMaxDistance);
        _boostSfx.VolumeDb = BoostDb;
        _boostSfx.Stream = burn ? sound.Run : sound.Tail;
        _boostSfx.Play(burn && lit ? sound.BurnAt : 0f);
    }

    // Spool UP smoothly; cut DOWN instantly. The flame must die the frame the pilot drops
    // throttle, not linger bright on a hull coasting under drag, so a falling target snaps
    // straight through (no ease) while a rising one ramps in.
    private static float EaseToward(float cur, float target, float dt) =>
        target <= cur ? target : Mathf.Lerp(cur, target, 1f - Mathf.Exp(-EaseRate * dt));

    // Map the current throttle + afterburner onto every modulated visual.
    private void ApplyVisual(float throttle, float boost)
    {
        // Master on/off envelope: the engine is fully dark at rest and ramps to full
        // glow by IdleThrottle, so a parked ship (throttle 0, no boost) shows nothing.
        // Folds into the flame's every brightness and alpha (EngineFlame) and the wash light, so at glow 0
        // the flame draws nothing even though the node stays alive.
        float glow = Mathf.Clamp(Mathf.Max(throttle / IdleThrottle, boost), 0f, 1f);

        // Smoke must outlive the flame. The instant boost drops, the hot plume cuts out
        // (EaseToward snaps boost down), but the exhaust already in the air should keep
        // drifting and fading over its full lifetime — not blink out. So while boosting we
        // keep topping up a lingering-smoke window, and the node stays drawn until BOTH the
        // flame is dark AND that window has elapsed. (Hard-hiding the node on `glow` is
        // exactly what used to kill the live smoke particles mid-flight.)
        bool burning = boost > 0.02f;
        if (burning)
            _smokeFade = SmokeLifetime * 1.25f; // a little more than the last mote needs
        // First person hides the glow too — via the parent "ShipModel" container (ancestor
        // visibility beats this per-frame recompute), not a flag here, so its own exhaust glare
        // can't wash out the cockpit view.
        Visible = glow > 0.001f || _smokeFade > 0f;
        if (!Visible)
        {
            _light.LightEnergy = 0f;
            if (_smoke != null)
                _smoke.Emitting = _smoke.Visible = false;
            return;
        }

        // Tiny brightness flicker so the flame lives a little; deeper at low power.
        float flick = 1f + (0.04f + 0.03f * (1f - throttle)) * Mathf.Sin(_flicker);

        Color plumeColor = CoreColor.Lerp(BoostColor, boost);
        _flame.Burn(throttle, boost, glow, _flicker);

        // Exhaust smoke is the afterburner's tell: it only EMITS while boosting, but motes
        // already in the air keep aging out and fading after boost ends (see _smokeFade).
        // Hidden once they are gone: an emitter costs as much as a hull even when it has nothing to show, because
        // its big box is matched against every light around.
        if (_smoke != null)
        {
            _smoke.Emitting = burning;
            _smoke.Visible = _smokeFade > 0f;
        }

        _light.LightColor = plumeColor;
        _light.LightEnergy = (0.4f + 2.6f * throttle + 1.5f * boost) * flick * glow * _cloakDim;
        _light.OmniRange = LightRange * (0.7f + 0.3f * throttle);
    }

    // Neighbouring motes are pushed almost the same way, so the trail bends instead of scattering.
    private const string StirCode = """
        vec3 stir(vec3 p) {
            return sin(p.yzx * vec3(0.31, 0.27, 0.35) + p.zxy * vec3(0.23, 0.33, 0.29) + vec3(0.0, 2.0, 4.0))
                + 0.6 * sin(p.zxy * vec3(0.83, 0.71, 0.93) - p.yzx * vec3(0.67, 0.89, 0.61) + vec3(1.0, 5.0, 3.0));
        }
        """;

    // Where the motes go. CUSTOM.xyz is half a mote's length along the trail, CUSTOM.w its life so far
    // (0..1); the basis carries the nozzle radius, COLOR the engine's tint, and COLOR.a
    // whether it becomes a billow; those are fixed at birth.
    private const string SmokeMotionCode =
        """
            shader_type particles;

            """
        + StirCode
        + """

            uniform float billowing; // the share of motes that live on as smoke; the rest only feed the fresh jet
            uniform float life_s;
            uniform float gap_s; // time between one mote and the next
            uniform vec4 nozzles[8]; // where on the ship, and its radius
            uniform int count;
            uniform float speed;
            uniform float spread;
            uniform float swirl;
            uniform vec4 tint : source_color;

            float hash11(float p) {
                p = fract(p * 0.1031);
                p *= p + 33.33;
                p *= p + p;
                return fract(p);
            }

            void start() {
                vec4 nozzle = nozzles[int(NUMBER) % count];
                float radius = nozzle.w;
                float n = float(NUMBER);
                vec3 backward = normalize(mat3(EMISSION_TRANSFORM) * vec3(0.0, 0.0, -1.0));
                vec3 side = normalize(cross(backward, abs(backward.y) < 0.99 ? vec3(0.0, 1.0, 0.0) : vec3(1.0, 0.0, 0.0)));
                float angle = hash11(n * 1.7) * 6.2831853;
                vec3 outward = side * cos(angle) + cross(backward, side) * sin(angle);

                TRANSFORM[0].xyz = vec3(radius, 0.0, 0.0);
                TRANSFORM[1].xyz = vec3(0.0, radius, 0.0);
                TRANSFORM[2].xyz = vec3(0.0, 0.0, radius);
                TRANSFORM[3].xyz = (EMISSION_TRANSFORM * vec4(nozzle.xyz, 1.0)).xyz + outward * radius * 0.3 * hash11(n * 7.3);
                // DELTA is how long before this frame the mote was due: put it where the ship was then, so motes
                // are evenly spaced at any frame rate. Ignore jumps from respawns or corrections.
                bool flying = length(EMITTER_VELOCITY) < 1000.0;
                if (flying)
                    TRANSFORM[3].xyz -= EMITTER_VELOCITY * DELTA;
                VELOCITY = backward * speed + outward * spread * radius * hash11(n * 5.1);
                vec3 left_behind = VELOCITY - (flying ? EMITTER_VELOCITY : vec3(0.0));
                CUSTOM = vec4(left_behind * gap_s, 0.0);
                TRANSFORM[3].xyz += CUSTOM.xyz * 0.7; // most of the streak starts behind the nozzle, not in the hull
                COLOR = vec4(tint.rgb, fract(n * 0.618034) < billowing ? 1.0 : 0.0);
            }

            void process() {
                CUSTOM.w = min(CUSTOM.w + DELTA / life_s, 1.0);
                VELOCITY += stir(TRANSFORM[3].xyz) * swirl * length(TRANSFORM[0].xyz) * DELTA;
            }
            """;

    // How a mote looks. The billows come from the explosions' flipbooks (see ExplosionLayers): how the
    // smoke is lit from each of six sides, and its opacity. A mote keeps one cell for life.
    private const string SmokeLookCode =
        """
            shader_type spatial;
            render_mode unshaded, blend_mix, depth_draw_never, cull_disabled, shadows_disabled, skip_vertex_transform;

            """
        + StirCode
        + """

            uniform sampler2DArray six_a : filter_linear_mipmap; // lit from right, top, back; opacity
            uniform sampler2DArray six_b : filter_linear_mipmap; // lit from left, bottom, front
            uniform vec3 sun_dir = vec3(0.0, 1.0, 0.0);
            uniform float born;
            uniform float grown;
            uniform float opacity;
            uniform float grey; // of the smoke itself, before the engine's tint
            uniform float wispy; // 0 = a full trail, 1 = torn into wisps with gaps between them
            instance uniform float shown = 1.0;

            // MissileSmoke's motes: where they are follows from when they were made.
            uniform float now;
            uniform float swirl;

            varying flat vec4 mote;   // life so far, half width, opacity, where its billow tears first
            varying flat vec3 sun_in; // sun direction in the picture's own right/up/toward-camera frame
            varying flat vec3 cell;   // the billow: column, row, burst

            void vertex() {
            #ifdef POOLED
                float flown = now - MODEL_MATRIX[2].x;
                float t = min(flown / MODEL_MATRIX[2].y, 1.0);
                float radius = MODEL_MATRIX[2].z;
                vec3 streak = MODEL_MATRIX[1].xyz;
                vec3 w = MODEL_MATRIX[3].xyz + MODEL_MATRIX[0].xyz * flown;
                w += stir(w) * swirl * radius * 0.5 * flown * flown;
            #else
                float t = INSTANCE_CUSTOM.w;
                float radius = length(MODEL_MATRIX[0].xyz);
                vec3 streak = INSTANCE_CUSTOM.xyz;
                vec3 w = MODEL_MATRIX[3].xyz;
            #endif
                uvec3 h = uvec3(uint(INSTANCE_ID)) * uvec3(1597334677u, 3812015801u, 2798796415u);
                h = (h ^ (h >> 15u)) * 2246822519u;
                h ^= h >> 13u;
                vec3 r = vec3(h >> 8u) / 16777215.0;

                float size = radius * mix(born, grown * (0.7 + 0.6 * r.x), sqrt(t));
                vec3 centre = (VIEW_MATRIX * vec4(w, 1.0)).xyz;
                // The streak's direction in the picture, and how much of its length faces the camera.
                vec3 half_length = mat3(VIEW_MATRIX) * streak * mix(1.0, 0.25, smoothstep(0.0, 0.4, t));
                vec2 across_view = half_length.xy - centre.xy * half_length.z / min(centre.z, -0.01);
                float seen = length(across_view);
                vec2 along = seen > 1e-4 ? across_view / seen : vec2(1.0, 0.0);
                vec2 side = vec2(-along.y, along.x);
                VERTEX = centre + half_length * VERTEX.x + vec3(along * VERTEX.x + side * VERTEX.y, 0.0) * size;

                // End on, many motes line up behind each other: thin them, or they would wall off the view.
                float end_on = 1.0 - clamp(seen / max(length(half_length), 1e-4), 0.0, 1.0);
                float fade = smoothstep(0.0, 0.015, t) * max(pow(1.0 - t, 1.6) - 0.05, 0.0) * mix(1.0, 0.3, smoothstep(0.2, 0.75, end_on));
                if (COLOR.a < 0.5)
                    fade *= 1.0 - smoothstep(0.12, 0.3, t); // only feeds the jet
                mote = vec4(t, size, opacity * shown * fade, r.y);
                // Some stretches of the trail are thicker than others: motes near each other agree on it.
                float clump = sin(dot(w, vec3(0.41, 0.53, 0.47))) + sin(dot(w, vec3(-0.83, 0.67, 0.92)) + 1.7);
                mote.z *= mix(1.0, 0.45 + 0.55 * smoothstep(-1.6, 1.1, clump), smoothstep(0.05, 0.4, t));
                if (fade <= 0.0 || -centre.z < 0.4 * size)
                    VERTEX = vec3(0.0, 0.0, 1e6); // nothing left to see: behind the camera
                float page = 20.0 + floor(r.z * 18.0);
                cell = vec3(mod(page, 8.0), floor(page / 8.0), float(INSTANCE_ID % 3));

                vec3 sun = mat3(VIEW_MATRIX) * sun_dir;
                sun_in = vec3(dot(sun.xy, along), dot(sun.xy, side), sun.z);
            }

            void fragment() {
                vec2 p = UV * 2.0 - 1.0;
                float t = mote.x;
                float streak = (1.0 - p.y * p.y) * (1.0 - p.y * p.y) * (1.0 - p.x * p.x);

                // The smoke fills only the middle of its cell.
                vec3 at = vec3((cell.xy + 0.5 + p * 0.27) / 8.0, cell.z);
                vec4 a = texture(six_a, at, 1.0);
                vec3 b = texture(six_b, at, 1.0).rgb;
                float cut = 0.03 + 0.4 * t * t + 0.1 * mote.w * t + wispy * (0.02 + 0.2 * mote.w);
                float billow = smoothstep(cut, cut + 0.7, a.a) * 1.7 * smoothstep(1.0, 0.7, max(abs(p.x), abs(p.y)));
                // A little haze between the billows holds the trail together.
                streak *= 1.0 - 0.6 * wispy;
                float density = mix(streak * 0.23, billow + streak * 0.14, smoothstep(0.02, 0.25, t)) * mote.z;
                density *= smoothstep(0.4, 2.5, -VERTEX.z / mote.y); // gone before it can fill the camera
                density *= mix(0.4, 1.0, smoothstep(5.0, 18.0, -VERTEX.z)); // thin under the pilot's own chase camera

                float lit = dot(mix(b, a.rgb, step(0.0, sun_in)), sun_in * sun_in);
                vec3 smoke = mix(vec3(grey), COLOR.rgb, 0.6) * (0.2 + 1.6 * lit * lit);
                vec3 jet = COLOR.rgb * 1.7;
                ALBEDO = mix(smoke, jet, exp(-t * 14.0));
                ALPHA = min(density, 1.0);
            }
            """;
}
