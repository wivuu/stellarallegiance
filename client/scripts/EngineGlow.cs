using Godot;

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
    // The amount and lifetime can be set before AddChild: a missile asks for its own (MissileView).
    public int SmokeAmount = 84; // motes per nozzle
    public float SmokeLifetime = 0.9f; // seconds; also how long smoke lingers after the boost ends
    private const float SmokeSpeed = 4f; // how fast the exhaust itself moves back, units per second
    private const float SmokeSpread = 5f; // how fast motes leave the nozzle's axis, in NozzleRadius per second
    private const float SmokeSwirl = 48f; // how hard the smoke is stirred, in NozzleRadius per second squared
    private const float SmokeBorn = 1.2f; // half width at birth, in NozzleRadius
    private const float SmokeGrown = 12f; // half width at death, in NozzleRadius
    private const int MaxSmokeNozzles = 8; // the shader's array size; more nozzles than this go without smoke
    private const float SmokeOpacity = 0.6f; // of one mote

    // Per-nozzle visuals we modulate every frame. Materials/particles are unique
    // per EngineGlow instance so one ship's throttle never bleeds into another's.
    private readonly System.Collections.Generic.List<StandardMaterial3D> _plumeMats = new();
    private readonly System.Collections.Generic.List<StandardMaterial3D> _innerMats = new();
    private readonly System.Collections.Generic.List<Node3D> _plumeHolders = new();
    private readonly System.Collections.Generic.List<Node3D> _innerHolders = new();
    private readonly System.Collections.Generic.List<StandardMaterial3D> _coreMats = new();
    private GpuParticles3D _smoke = null!;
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

    // Spatial engine audio. Both loops are children of this node, so they ride the
    // ship's world transform for free (this covers local, remote, and AI ships —
    // everything flows through SetThrottle). Driven off the EASED throttle/boost in
    // _Process so the sound spools with the glow rather than snapping on input.
    private AudioStreamPlayer3D? _engineSfx;
    private AudioStreamPlayer3D? _boostSfx;
    private AudioStreamPlayer3D? _boostStartSfx;
    private const float EngineUnitSize = 50f;
    private const float EngineMaxDistance = 1400f;

    // Rising/falling-edge detection on the eased boost level, so the ignition one-shot
    // fires exactly once per afterburner engagement and the sustain loop gets a brief
    // release fade instead of an instant cut. See _Process/BuildAudio.
    private const float BoostEdgeThreshold = 0.05f;
    private const float BoostReleaseRate = 12f; // release fade rate (1/s); ~0.25s to settle near -80dB
    private bool _boosting;
    private float _boostAudioDb = -80f; // actual played volume for _boostSfx: tracks DriveToDb on the

    // way up (riding the existing spool-up ramp) but eases independently on the way down, since
    // _shownBoost itself snaps straight to 0 (EaseToward cuts down instantly for the visual flame).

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

    // And the dust of rock being cut or ground (RockSpray).
    internal static ShaderMaterial RockDustLook { get; private set; } = null!;

    // One sun per sector, so this moves only on a sector change.
    internal static void LightSmoke()
    {
        if (_smokeSun == Sun.SkyDirection)
            return;
        _smokeSun = Sun.SkyDirection;
        _smokeLook!.SetShaderParameter("sun_dir", _smokeSun);
        DamageSmokeLook.SetShaderParameter("sun_dir", _smokeSun);
        RockDustLook.SetShaderParameter("sun_dir", _smokeSun);
    }

    public override void _Ready()
    {
        WarmShaders();
        _flicker = GD.Randf() * Mathf.Tau;

        // Soft radial mote for the hot cores: an 8-bit shape only — the HDR brightness
        // that drives bloom comes from emission energy.
        var dot = VfxTextures.RadialDot();
        var avg = Vector3.Zero;
        for (int i = 0; i < Nozzles.Length; i++)
        {
            avg += Nozzles[i];
            BuildNozzle(Nozzles[i], NozzleScale(i), dot);
        }
        avg /= Nozzles.Length;
        _smoke = BuildSmoke();
        AddChild(_smoke);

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
        };
        AddChild(_light);

        ApplyVisual(0f, 0f); // start dark; _Process lights it once throttle is fed

        BuildAudio();
    }

    // Engine hum + afterburner whoosh, both looping and parked behind the hull with
    // the wash light. Volume/pitch are modulated every frame in _Process. Guarded:
    // if the audio service or its streams aren't up, the ship simply runs silent.
    private void BuildAudio()
    {
        var sfx = SfxManager.Instance;
        if (sfx == null)
            return;
        Vector3 rear = new(0f, 0f, -PlumeLength * 0.3f);
        var engine = sfx.GetStream(SfxManager.SfxId.EngineLoop);
        if (engine != null)
        {
            _engineSfx = new AudioStreamPlayer3D
            {
                Stream = engine,
                Bus = "Engines",
                UnitSize = EngineUnitSize,
                MaxDistance = EngineMaxDistance,
                Position = rear,
                VolumeDb = -80f, // silent until throttle drives it up
            };
            AddChild(_engineSfx);
            _engineSfx.Play();
        }
        var boost = sfx.GetStream(SfxManager.SfxId.BoosterLoop);
        if (boost != null)
        {
            _boostSfx = new AudioStreamPlayer3D
            {
                Stream = boost,
                Bus = "Engines",
                UnitSize = EngineUnitSize,
                MaxDistance = EngineMaxDistance,
                Position = rear,
                VolumeDb = -80f, // silent until the afterburner fires
            };
            AddChild(_boostSfx);
            _boostSfx.Play();
        }
        // Ignition one-shot: a second, non-looping player so ramping up the afterburner
        // gets a distinct "kick" (the recorded attack transient) instead of the sustain
        // loop's steady middle re-firing that attack every loop restart. Fired once per
        // rising edge in _Process; the sustain loop (_boostSfx) keeps ramping in underneath
        // via the existing DriveToDb mapping.
        var boostStart = sfx.GetStream(SfxManager.SfxId.BoosterStart);
        if (boostStart != null)
        {
            _boostStartSfx = new AudioStreamPlayer3D
            {
                Stream = boostStart,
                Bus = "Engines",
                UnitSize = EngineUnitSize,
                MaxDistance = EngineMaxDistance,
                Position = rear,
            };
            AddChild(_boostStartSfx);
        }
    }

    // Map an eased 0..1 drive level onto a playable VolumeDb, fading to silence at 0.
    // Endpoints toned down ~1.4 dB (a 15% quieter linear amplitude) from the original -26/-2.
    private static float DriveToDb(float level) =>
        level <= 0.001f ? -80f : Mathf.Lerp(-27.4f, -3.4f, Mathf.Clamp(level, 0f, 1f));

    private float NozzleScale(int i) => NozzleScales != null && i < NozzleScales.Length ? NozzleScales[i] : 1f;

    private void BuildNozzle(Vector3 pos, float scale, Texture2D dot)
    {
        // This nozzle's built size: the shared per-ship base × its own multiplier (a
        // Booster burns smaller than the main engine). ApplyVisual's per-frame holder
        // scales are relative, so they ride on top unchanged.
        float radius = NozzleRadius * scale;
        float plumeLength = PlumeLength * scale;

        // Holder sits at the nozzle, axis-aligned with the hull, so scaling its Z
        // stretches the plume backward (afterburner) while pinning the wide end to
        // the hull. 90° child rotations keep the basis axis-aligned, so this
        // non-uniform parent scale stays shear-free.
        var holder = new Node3D { Position = pos };
        AddChild(holder);
        _plumeHolders.Add(holder);

        // Flame plume: wide at the nozzle, narrowing to a CUT-OFF tail (a frustum, not a
        // sharp spike) so it reads as a jet-exhaust mouth rather than a needle. ApplyVisual
        // jitters its length/width every frame for the licking-flame turbulence.
        var plumeMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            AlbedoColor = CoreColor,
            EmissionEnabled = true,
            Emission = CoreColor,
            EmissionEnergyMultiplier = 3f,
        };
        _plumeMats.Add(plumeMat);
        holder.AddChild(
            new MeshInstance3D
            {
                Mesh = new CylinderMesh
                {
                    TopRadius = radius * 0.22f, // cut-off tail (exhaust mouth, not a point)
                    BottomRadius = radius, // wide at the nozzle
                    Height = plumeLength,
                    RadialSegments = 12,
                },
                MaterialOverride = plumeMat,
                // +Y wide-end -> -Z (backward); offset back by half-length so the wide end sits
                // on the nozzle and growth extends behind the ship.
                RotationDegrees = new Vector3(-90f, 0f, 0f),
                Position = new Vector3(0f, 0f, -plumeLength * 0.5f),
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            }
        );

        // Hotter, shorter INNER plume in its OWN holder so ApplyVisual can stretch it
        // out of phase with the outer flame — the two layers writhe independently, which
        // is what sells a fluid jet instead of a single rigid cone.
        var innerHolder = new Node3D { Position = pos };
        AddChild(innerHolder);
        _innerHolders.Add(innerHolder);

        var innerMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            CullMode = BaseMaterial3D.CullModeEnum.Disabled,
            AlbedoColor = CoreColor,
            EmissionEnabled = true,
            Emission = CoreColor,
            EmissionEnergyMultiplier = 5f,
        };
        _innerMats.Add(innerMat);
        float innerLen = plumeLength * 0.55f;
        innerHolder.AddChild(
            new MeshInstance3D
            {
                Mesh = new CylinderMesh
                {
                    TopRadius = radius * 0.1f,
                    BottomRadius = radius * 0.55f,
                    Height = innerLen,
                    RadialSegments = 12,
                },
                MaterialOverride = innerMat,
                RotationDegrees = new Vector3(-90f, 0f, 0f),
                Position = new Vector3(0f, 0f, -innerLen * 0.5f),
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            }
        );

        // Hot inner core right at the nozzle mouth (a bright billboarded mote).
        var coreMat = new StandardMaterial3D
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
            BlendMode = BaseMaterial3D.BlendModeEnum.Add,
            AlbedoTexture = dot,
            EmissionEnabled = true,
            EmissionTexture = dot,
            Emission = Colors.White,
            EmissionEnergyMultiplier = 4f,
            BillboardMode = BaseMaterial3D.BillboardModeEnum.Enabled,
            BillboardKeepScale = true,
        };
        _coreMats.Add(coreMat);
        // The core hangs off the EngineGlow (not the holder) so the afterburner length-scale
        // only stretches the flame cone, never the billboard.
        AddChild(
            new MeshInstance3D
            {
                Mesh = new QuadMesh { Size = new Vector2(radius * 2.2f, radius * 2.2f) },
                MaterialOverride = coreMat,
                Position = pos,
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            }
        );
    }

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
        var flow = new SmokeFlow(SmokeAmount * count, SmokeLifetime, SmokeSpeed, SmokeSpread, SmokeSwirl, billowing);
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
        if (_smokeShown != 1f - _smoke.Transparency)
        {
            // Godot does not apply Transparency (a cloak, or a ship fading in or out) to this shader.
            _smokeShown = 1f - _smoke.Transparency;
            _smoke.SetInstanceShaderParameter(ShownParam, _smokeShown);
        }
        LightSmoke();

        // Engine pitch rises with throttle; both loops fade in with their drive level
        // (boost only audible while the afterburner is lit).
        if (_engineSfx != null)
        {
            _engineSfx.VolumeDb = DriveToDb(_shown);
            _engineSfx.PitchScale = Mathf.Lerp(0.8f, 1.4f, _shown);
        }
        if (_boostSfx != null)
        {
            // Rising/falling edge on the eased boost level: fire the ignition one-shot once
            // per engagement, and let the sustain loop release with a brief fade rather than
            // snapping silent the instant the pilot lets off (EaseToward cuts _shownBoost down
            // instantly for the visual flame, so the loop's volume can't just follow it).
            bool boostingNow = _shownBoost > BoostEdgeThreshold;
            if (boostingNow && !_boosting)
            {
                _boostStartSfx?.Play();
            }
            else if (!boostingNow && _boosting)
            {
                if (_boostStartSfx is { Playing: true })
                    _boostStartSfx.Stop();
            }
            _boosting = boostingNow;

            float targetDb = DriveToDb(_shownBoost);
            _boostAudioDb =
                targetDb > _boostAudioDb
                    ? targetDb // ride the existing spool-up ramp on the way in
                    : Mathf.Lerp(_boostAudioDb, targetDb, 1f - Mathf.Exp(-BoostReleaseRate * dt)); // ease out (~0.25s)
            _boostSfx.VolumeDb = _boostAudioDb;
            _boostSfx.PitchScale = Mathf.Lerp(0.9f, 1.3f, _shownBoost);
        }
        PerfBuckets.Add(PerfBuckets.Glow, t0);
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
        // Folds into every emission energy, every additive-plume ALBEDO alpha, and the wash
        // light, so at glow 0 the flame draws nothing even though the node stays alive.
        float glow = Mathf.Clamp(Mathf.Max(throttle / IdleThrottle, boost), 0f, 1f);

        // Smoke must outlive the flame. The instant boost drops, the hot plume cuts out
        // (EaseToward snaps boost down), but the exhaust already in the air should keep
        // drifting and fading over its full lifetime — not blink out. So while boosting we
        // keep topping up a lingering-smoke window, and the node stays drawn until BOTH the
        // flame is dark AND that window has elapsed. (Hard-hiding the node on `glow` is
        // exactly what used to kill the live smoke particles mid-flight.)
        bool burning = boost > 0.02f;
        if (burning)
            _smokeFade = SmokeLifetime;
        // First person hides the glow too — via the parent "ShipModel" container (ancestor
        // visibility beats this per-frame recompute), not a flag here, so its own exhaust glare
        // can't wash out the cockpit view.
        Visible = glow > 0.001f || _smokeFade > 0f;
        if (!Visible)
        {
            _light.LightEnergy = 0f;
            _smoke.Emitting = false;
            return;
        }

        // Tiny brightness flicker so the flame lives a little; deeper at low power.
        float flick = 1f + (0.04f + 0.03f * (1f - throttle)) * Mathf.Sin(_flicker);

        // Turbulence: layered out-of-phase sines breathe the plume's length (and a touch
        // of width) so the exhaust licks like a fluid jet instead of holding a rigid cone.
        // Amplitude is kept gentle and the harmonics low so it flows rather than blinks;
        // it still grows with throttle so an idling engine stays calm. The inner layer
        // uses a different phase/frequency so the two cones writhe independently — the
        // offset between them is what reads as turbulent flow.
        float turbAmp = 0.08f + 0.2f * throttle;
        float outerTurb = 0.6f * Mathf.Sin(_flicker * 1.7f) + 0.4f * Mathf.Sin(_flicker * 3.1f + 1.3f);
        float innerTurb = 0.6f * Mathf.Sin(_flicker * 2.3f + 2.1f) + 0.4f * Mathf.Sin(_flicker * 3.9f);
        float widthTurb = 1f + turbAmp * 0.4f * Mathf.Sin(_flicker * 2.5f + 0.7f);

        Color plumeColor = CoreColor.Lerp(BoostColor, boost);
        // Short base plume; the afterburner is the only thing that really stretches it.
        float baseLen = Mathf.Lerp(0.3f, 0.7f, throttle) + boost * 0.55f;
        float lengthScale = baseLen * (1f + turbAmp * outerTurb);
        float innerLength = baseLen * 0.8f * (1f + turbAmp * 1.4f * innerTurb); // shorter + livelier
        float widthScale = Mathf.Lerp(0.7f, 1f, throttle) * widthTurb;
        float plumeEnergy = (1.4f + 4.6f * throttle + 2.5f * boost) * flick * glow;
        float coreEnergy = (1f + 5f * throttle + 3f * boost) * flick * glow;
        // Inner jet runs hotter and biases toward white; brightest under afterburner.
        Color innerColor = plumeColor.Lerp(Colors.White, 0.5f);
        float innerEnergy = (2f + 6f * throttle + 4f * boost) * flick * glow;

        for (int i = 0; i < _plumeHolders.Count; i++)
        {
            // Wispier outer flame (lower alpha) so it reads as gas, not a solid shell. All
            // albedo alphas are scaled by `glow` so the additive flame fully stops drawing
            // at glow 0 (the node may still be alive for lingering smoke).
            _plumeHolders[i].Scale = new Vector3(widthScale, widthScale, lengthScale);
            _plumeMats[i].Emission = plumeColor;
            _plumeMats[i].AlbedoColor = new Color(
                plumeColor.R,
                plumeColor.G,
                plumeColor.B,
                Mathf.Lerp(0.15f, 0.45f, throttle) * glow
            );
            _plumeMats[i].EmissionEnergyMultiplier = plumeEnergy;
            _innerHolders[i].Scale = new Vector3(widthScale * 0.9f, widthScale * 0.9f, innerLength);
            _innerMats[i].Emission = innerColor;
            _innerMats[i].AlbedoColor = new Color(
                innerColor.R,
                innerColor.G,
                innerColor.B,
                Mathf.Lerp(0.25f, 0.6f, throttle) * glow
            );
            _innerMats[i].EmissionEnergyMultiplier = innerEnergy;
            _coreMats[i].Emission = Colors.White.Lerp(plumeColor, 0.4f * (1f - boost));
            _coreMats[i].AlbedoColor = new Color(1f, 1f, 1f, glow);
            _coreMats[i].EmissionEnergyMultiplier = coreEnergy;
        }

        // Exhaust smoke is the afterburner's tell: it only EMITS while boosting, but motes
        // already in the air keep aging out and fading after boost ends (see _smokeFade).
        _smoke.Emitting = burning;

        _light.LightColor = plumeColor;
        _light.LightEnergy = (0.4f + 2.6f * throttle + 1.5f * boost) * flick * glow * _cloakDim;
        _light.OmniRange = LightRange * (0.7f + 0.3f * throttle);
    }

    // Where the motes go. CUSTOM.xyz is half a mote's length along the trail, CUSTOM.w its life so far
    // (0..1); the basis carries the nozzle radius, COLOR the engine's tint, and COLOR.a
    // whether it becomes a billow; those are fixed at birth.
    private const string SmokeMotionCode = """
        shader_type particles;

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

        // Neighbouring motes are pushed almost the same way, so the trail bends instead of scattering.
        vec3 stir(vec3 p) {
            return sin(p.yzx * vec3(0.31, 0.27, 0.35) + p.zxy * vec3(0.23, 0.33, 0.29) + vec3(0.0, 2.0, 4.0))
                + 0.6 * sin(p.zxy * vec3(0.83, 0.71, 0.93) - p.yzx * vec3(0.67, 0.89, 0.61) + vec3(1.0, 5.0, 3.0));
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
    private const string SmokeLookCode = """
        shader_type spatial;
        render_mode unshaded, blend_mix, depth_draw_never, cull_disabled, shadows_disabled, skip_vertex_transform;

        uniform sampler2DArray six_a : filter_linear_mipmap; // lit from right, top, back; opacity
        uniform sampler2DArray six_b : filter_linear_mipmap; // lit from left, bottom, front
        uniform vec3 sun_dir = vec3(0.0, 1.0, 0.0);
        uniform float born;
        uniform float grown;
        uniform float opacity;
        uniform float grey; // of the smoke itself, before the engine's tint
        uniform float wispy; // 0 = a full trail, 1 = torn into wisps with gaps between them
        instance uniform float shown = 1.0;

        varying flat vec4 mote;   // life so far, half width, opacity, where its billow tears first
        varying flat vec3 sun_in; // sun direction in the picture's own right/up/toward-camera frame
        varying flat vec3 cell;   // the billow: column, row, burst

        void vertex() {
            float t = INSTANCE_CUSTOM.w;
            uvec3 h = uvec3(uint(INSTANCE_ID)) * uvec3(1597334677u, 3812015801u, 2798796415u);
            h = (h ^ (h >> 15u)) * 2246822519u;
            h ^= h >> 13u;
            vec3 r = vec3(h >> 8u) / 16777215.0;

            float size = length(MODEL_MATRIX[0].xyz) * mix(born, grown * (0.7 + 0.6 * r.x), sqrt(t));
            vec3 centre = MODELVIEW_MATRIX[3].xyz;
            // The streak's direction in the picture, and how much of its length faces the camera.
            vec3 half_length = mat3(VIEW_MATRIX) * INSTANCE_CUSTOM.xyz * mix(1.0, 0.25, smoothstep(0.0, 0.4, t));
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
            vec3 w = MODEL_MATRIX[3].xyz;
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
