using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Godot;

// Central audio service for the client. Built procedurally in C# like the rest of
// the world (Sun, EngineGlow, ExplosionEffect) — no scene asset to keep in sync.
//
// Five playback paths:
//   - PlayAt(id, worldPos)  -> pooled AudioStreamPlayer3D on the "SFX" bus, for
//     one-shot positional events (weapon fire, impact, explosion).
//   - PlayCockpit(id)       -> pooled AudioStreamPlayer on the "SFX" bus, for our OWN
//     hull's events (dock, launch, warp, shields): part of the world mix, but with no
//     stable point to hang a 3D player on — the ship docks, teleports, or IS the listener.
//   - PlayUi(id)            -> pooled AudioStreamPlayer on the "UI" bus, for
//     non-positional interface sounds (clicks, chime, menu blips) and cockpit alerts.
//   - Voice                 -> the spoken lines, queued, on the "Voice" bus.
//   - the ambient bed       -> one looping AudioStreamPlayer on the "Ambient" bus.
// Per-ship engine/booster loops live on EngineGlow (so they follow the ship);
// EngineGlow pulls those streams from GetStream().
//
// Streams are Ogg Vorbis files in client/assets/audio/, most of them Allegiance's own cues
// copied verbatim from pick-assets/sound-effects (audio-index.md names the engine event each
// one played). The SfxId -> filename map below is the contract. Loop mode is
// set here at load time rather than via per-file .import config (those .import
// files are gitignored, matching the GLB convention).
//
// A static Instance lets any script fire a sound without a node lookup. Following
// the client's no-fallback discipline: if a stream failed to load we simply skip
// it (guarded), never crash and never substitute.
public partial class SfxManager : Node
{
    public static SfxManager? Instance { get; private set; }

    public enum SfxId
    {
        AmbientHum,
        EngineLoop,
        BoosterLoop,
        BoosterStart,
        WeaponFire,
        Explosion,
        Impact,
        UiClick,
        MenuOpen,
        MenuClose,
        Collision,
        AsteroidAmbient,
        ProbePing,
        DeployObject,
        DeployMine,
        ReloadStart,
        ShieldImpact,
        MissileLaunch,
        MissileLock,
        MissileWarning,
        MissileEmpty,
        LockWarning,
        ContactEnemy,
        ContactNeutral,
        MiningLoop,
        PickupPart,
        Dock,
        Launch,
        Warp,
        RipcordCharge,
        RipcordJump,
        ShieldDown,
        ShieldUp,
        HullCritical,
        OutOfBounds,
        TargetCycle,
        ChatReceived,
        Payday,
        ActionDenied,
        MatchStart,
        CloakOn,
        CloakOff,
        OutOfAmmo,
        Alert,
        OrderReceived,
        WhisperReceived,
    }

    // Names: <group>_<thing>[_<number>][_<event>], see GLOSSARY.md, Spatial Audio.
    private static readonly Dictionary<SfxId, string> Files = new()
    {
        { SfxId.AmbientHum, "ship_small_interior_loop.ogg" },
        { SfxId.EngineLoop, "ship_engine_loop.ogg" },
        { SfxId.BoosterLoop, "ship_booster_loop.ogg" },
        { SfxId.BoosterStart, "ship_booster_start.ogg" },
        { SfxId.WeaponFire, "weapon_gat_gun_1_fire.ogg" },
        { SfxId.Explosion, "explosion_large.ogg" },
        { SfxId.Impact, "hit_hull_1.ogg" },
        { SfxId.UiClick, "ui_click.ogg" },
        { SfxId.MenuOpen, "ui_menu_open.ogg" },
        { SfxId.MenuClose, "ui_menu_close.ogg" },
        { SfxId.Collision, "hit_collision.ogg" },
        { SfxId.AsteroidAmbient, "world_asteroid_loop.ogg" },
        { SfxId.ProbePing, "world_probe_ping.ogg" },
        // Expendable deploy/reload cues. One wave covers chaff AND probes because a puff and a buoy
        // leave the same dispenser — the sound is the hold opening, not the payload.
        { SfxId.DeployObject, "ship_deploy_object.ogg" },
        { SfxId.DeployMine, "ship_deploy_mine.ogg" },
        { SfxId.ReloadStart, "cockpit_reload.ogg" },
        { SfxId.ShieldImpact, "hit_shield_1.ogg" },
        { SfxId.MissileLaunch, "weapon_missile_fire.ogg" },
        { SfxId.MissileLock, "cockpit_missile_lock.ogg" },
        { SfxId.MissileWarning, "cockpit_missile_warning.ogg" },
        { SfxId.MissileEmpty, "cockpit_missile_empty.ogg" },
        { SfxId.LockWarning, "cockpit_missile_lock_warning.ogg" },
        { SfxId.ContactEnemy, "cockpit_contact_enemy.ogg" },
        { SfxId.ContactNeutral, "cockpit_contact_neutral.ogg" },
        { SfxId.MiningLoop, "world_mining_loop.ogg" },
        // Salvage collected — Allegiance's own pickUpPart cue (the vacuum "hoover" swallow).
        { SfxId.PickupPart, "ship_pickup_part.ogg" },
        // Own-ship moments and cockpit alerts (issue #105). The comment on each names the Allegiance
        // sound it is: file in pick-assets/sound-effects = logical sound in sounddef.mdl.
        { SfxId.Dock, "ship_dock.ogg" }, // landed = dockedSound
        // SfxId.Launch: no sound selected yet, so its hook (ShipRenderer.InsertShip) plays nothing until an
        // entry lands here. Allegiance's own undock cue (pwrup = undockSound) was tried: an ~18 s swell.
        { SfxId.Warp, "ship_warp.ogg" }, // jumpin = jumpSound / personalJumpSound
        { SfxId.RipcordCharge, "ship_ripcord_charge_loop.ogg" }, // ripcordon, looped while a ship counts down
        { SfxId.RipcordJump, "ship_ripcord_jump.ogg" }, // ripcord, at both ends
        { SfxId.ShieldDown, "ship_shield_down.ogg" }, // noshld = fastShieldDeactivate
        { SfxId.ShieldUp, "ship_shield_up.ogg" }, // shieldup = fastShieldActivate
        // Allegiance only voiced the hull alarm. We do too (Voice), after its critical-message tone
        // (criticalmessage = newCriticalMsgSound), which is heard with the voices off as well.
        { SfxId.HullCritical, "cockpit_hull_critical.ogg" },
        { SfxId.OutOfBounds, "cockpit_out_of_bounds.ogg" }, // boundsalert = outOfBoundsLoopSound
        { SfxId.TargetCycle, "cockpit_target_cycle.ogg" }, // newtargetneutral = newTargetSound
        { SfxId.ChatReceived, "chat_receive.ogg" }, // receivechat = newChatMsgSound
        { SfxId.Payday, "ui_payday.ogg" }, // payday = paydaySound
        { SfxId.ActionDenied, "ui_denied.ogg" }, // ef03 = errorSound
        // No Allegiance match-start cue exists; this is its countdownStartingSound (countdownstart).
        { SfxId.MatchStart, "ui_match_start.ogg" },
        // Cloak engage/disengage (equipment PR): pick-assets/sound-effects/cloakon.ogg / cloakoff.ogg
        // (Voice says the vo_sal_cloakengage / vo_sal_cloakdisengage pair to go with them).
        { SfxId.CloakOn, "ship_cloak_on.ogg" },
        { SfxId.CloakOff, "ship_cloak_off.ogg" },
        // Ammo-gate dry-fire (equipment PR): outofammo.ogg (Voice says vo_sal_noammo).
        { SfxId.OutOfAmmo, "cockpit_ammo_empty.ogg" },
        // The team (issue #143). Voice says what happened.
        { SfxId.Alert, "cockpit_alert.ogg" }, // noncriticalmessage = newNonCriticalMsgSound
        { SfxId.OrderReceived, "chat_receive_order.ogg" }, // receivedobjective = newCommandMsgSound
        { SfxId.WhisperReceived, "chat_receive_whisper.ogg" }, // receivepersonalchat = newPersonalMsgSound
    };

    // Streams that should play as seamless loops (engine bed, ambience).
    private static readonly HashSet<SfxId> Loops = new()
    {
        SfxId.AmbientHum,
        SfxId.EngineLoop,
        SfxId.BoosterLoop,
        SfxId.AsteroidAmbient,
        SfxId.MiningLoop,
        SfxId.RipcordCharge,
    };

    // What a fight plays many times a second. Godot sets up a new decoder each time it plays an Ogg stream, which
    // took 0.7 ms of the frame for every shot, so these are decoded once, at startup.
    private static readonly SfxId[] Frequent =
    [
        SfxId.WeaponFire,
        SfxId.Impact,
        SfxId.ShieldImpact,
        SfxId.Collision,
        SfxId.Explosion,
        SfxId.MissileLaunch,
    ];
    private readonly ConcurrentQueue<(SfxId Id, AudioStream Stream)> _decoded = new();
    private int _decoding;

    private const int Pool3DSize = 48;
    private const int GunPlayers = 16; // the first of them, for guns and what they hit; the rest never plays those
    private const int PoolUiSize = 6;
    private const int PoolCockpitSize = 4;
    private const string AssetDir = "res://assets/audio/";

    private readonly Dictionary<SfxId, AudioStream> _streams = new();
    private readonly List<AudioStreamPlayer3D> _pool3D = new();
    private readonly List<AudioStreamPlayer> _poolUi = new();
    private readonly List<AudioStreamPlayer> _poolCockpit = new();
    private AudioStreamPlayer _ambient = null!;

    // For FrameProbe: positional sounds started, those that cut off one still playing, and how many of the cut ones
    // were explosions or missile launches in their first second (the rest is a quiet tail). Only counted while it runs.
    public static int Started { get; private set; }
    public static int CutOff { get; private set; }
    public static int CutOffBig { get; private set; }

    // What each positional player is busy with. Loudness is in dB, as it was heard when it started.
    private readonly (SfxId Id, ulong StartedMs, float Loudness)[] _playing3D = new (SfxId, ulong, float)[Pool3DSize];

    // World sounds: full volume up to WorldUnit, then fading with the distance. Guns and what they hit fade twice as
    // fast and are not played at all beyond GunRange: there are hundreds a second in a big fight.
    private const float WorldUnit = 60f;
    private const float WorldRange = 2200f;
    private const float GunRange = 700f;
    private int _nextUi;
    private int _nextCockpit;

    public override void _EnterTree() => Instance = this;

    public override void _ExitTree()
    {
        if (Instance == this)
            Instance = null;
    }

    public override void _Ready()
    {
        LoadStreams();
        DecodeFrequent();

        // Apply persisted volume settings before any sound plays (the ambient bed starts below).
        UserPrefs.ApplyAudioPrefs();

        // Register the rebindable InputMap actions (defaults + saved overrides) before the first
        // frame reads input. This _Ready runs during the boot _Ready pass, ahead of any _Process.
        InputBindings.Apply(this);

        for (int i = 0; i < Pool3DSize; i++)
        {
            var p = new AudioStreamPlayer3D
            {
                Bus = "SFX",
                // World units are large here (ships range over hundreds of units), so
                // stretch the distance model accordingly. Placeholder values — tune later.
                UnitSize = WorldUnit,
                MaxDistance = WorldRange,
                AttenuationModel = AudioStreamPlayer3D.AttenuationModelEnum.InverseDistance,
            };
            AddChild(p);
            _pool3D.Add(p);
        }

        for (int i = 0; i < PoolUiSize; i++)
        {
            var p = new AudioStreamPlayer { Bus = "UI" };
            AddChild(p);
            _poolUi.Add(p);
        }

        for (int i = 0; i < PoolCockpitSize; i++)
        {
            var p = new AudioStreamPlayer { Bus = "SFX" };
            AddChild(p);
            _poolCockpit.Add(p);
        }

        AddChild(new Voice { Name = "Voice" });

        // The ambient bed is created here but does NOT start at boot — the hum is a
        // hangar-only atmosphere, gated by StartAmbient/StopAmbient (see ShipLoadout's
        // enter/exit). Menus, the lobby, and flight run silent of it.
        _ambient = new AudioStreamPlayer { Bus = "Ambient" };
        AddChild(_ambient);
        if (_streams.TryGetValue(SfxId.AmbientHum, out var hum))
            _ambient.Stream = hum;
    }

    // Start/stop the looping ambient hum. Currently driven by the hangar (ShipLoadout):
    // the bed plays only while the player is in the ship-select/loadout screen.
    public void StartAmbient()
    {
        if (_ambient is { Stream: not null, Playing: false })
            _ambient.Play();
    }

    public void StopAmbient() => _ambient?.Stop();

    private void LoadStreams()
    {
        foreach (var (id, file) in Files)
        {
            var stream = ResourceLoader.Load<AudioStream>(AssetDir + file);
            if (stream == null)
            {
                Log.Warn($"[SfxManager] missing audio asset: {file}");
                continue;
            }
            // .ogg imports as AudioStreamOggVorbis; flip loopers to loop here so we
            // don't have to hand-maintain per-file .import loop settings.
            if (Loops.Contains(id) && stream is AudioStreamOggVorbis ogg)
                ogg.Loop = true;
            _streams[id] = stream;
        }
    }

    private void DecodeFrequent()
    {
        float rate = AudioServer.GetMixRate();
        foreach (var id in Frequent)
            if (_streams.TryGetValue(id, out var stream))
            {
                _decoding++;
                Task.Run(() => _decoded.Enqueue((id, Decode(stream, rate))));
            }
    }

    // Takes the decoded sounds as they come in; until then the Ogg streams play.
    public override void _Process(double delta)
    {
        while (_decoded.TryDequeue(out var sound))
        {
            _streams[sound.Id] = sound.Stream;
            _decoding--;
        }
        if (_decoding == 0)
            SetProcess(false);
    }

    // `rate` = the mixer's own, so that playing the sound needs no conversion.
    private static AudioStreamWav Decode(AudioStream stream, float rate)
    {
        var playback = stream.InstantiatePlayback();
        playback.Start();
        Vector2[] frames = playback.MixAudio(1f, (int)(stream.GetLength() * rate));
        var samples = new short[frames.Length];
        for (int i = 0; i < frames.Length; i++) // every positional sound is mono
            samples[i] = (short)MathF.Round(Math.Clamp((frames[i].X + frames[i].Y) * 0.5f, -1f, 1f) * short.MaxValue);
        return new AudioStreamWav
        {
            Format = AudioStreamWav.FormatEnum.Format16Bits,
            MixRate = (int)rate,
            Data = MemoryMarshal.AsBytes<short>(samples).ToArray(),
        };
    }

    // The stream behind an id (already loop-configured), for callers that own their
    // own player — e.g. EngineGlow's per-ship engine/booster loops.
    public AudioStream? GetStream(SfxId id) => _streams.TryGetValue(id, out var s) ? s : null;

    // One-shot positional sound at a world position. pitch jitters the playback rate
    // for variety; volumeDb offsets the per-event level.
    public void PlayAt(SfxId id, Vector3 worldPos, float pitch = 1f, float volumeDb = 0f)
    {
        if (!_streams.TryGetValue(id, out var stream))
            return;
        bool gun = IsGunfire(id);
        float distance = GetViewport().GetCamera3D() is { } ear ? ear.GlobalPosition.DistanceTo(worldPos) : 0f;
        if (gun && distance > GunRange)
            return;
        float loudness = volumeDb - (gun ? 40f : 20f) * Mathf.Log(Mathf.Max(distance / WorldUnit, 1f)) / Mathf.Log(10f);
        int pick = PickPlayer(id, gun, loudness);
        if (pick < 0)
            return;
        var p = _pool3D[pick];
        if (FrameProbe.Enabled)
            Count(p, _playing3D[pick]);
        _playing3D[pick] = (id, Time.GetTicksMsec(), loudness);
        p.Stream = stream;
        p.AttenuationModel = gun
            ? AudioStreamPlayer3D.AttenuationModelEnum.InverseSquareDistance
            : AudioStreamPlayer3D.AttenuationModelEnum.InverseDistance;
        p.MaxDistance = gun ? GunRange : WorldRange;
        p.GlobalPosition = worldPos;
        p.PitchScale = pitch;
        p.VolumeDb = volumeDb;
        p.Play();
    }

    private static bool IsGunfire(SfxId id) => id is SfxId.WeaponFire or SfxId.Impact or SfxId.ShieldImpact;

    // A free player of its kind, else the one that is quietest by now. A second blast at practically the same moment
    // is heard as one with the first, so the louder of the two plays. -1 = drowned out.
    private int PickPlayer(SfxId id, bool gun, float loudness)
    {
        const ulong sameMomentMs = 80;
        const float fadePerSecond = 12f; // dB
        ulong now = Time.GetTicksMsec();
        int free = -1,
            quietest = -1;
        float level = float.MaxValue;
        for (int i = gun ? 0 : GunPlayers; i < (gun ? GunPlayers : Pool3DSize); i++)
        {
            if (!_pool3D[i].Playing)
            {
                free = i;
                continue;
            }
            var (playing, startedMs, heard) = _playing3D[i];
            if (!gun && playing == id && now - startedMs < sameMomentMs)
                return loudness > heard ? i : -1;
            heard -= (now - startedMs) / 1000f * fadePerSecond;
            if (heard < level)
                (quietest, level) = (i, heard);
        }
        if (free >= 0)
            return free;
        return loudness >= level ? quietest : -1;
    }

    private static void Count(AudioStreamPlayer3D player, (SfxId Id, ulong StartedMs, float Loudness) before)
    {
        Started++;
        if (!player.Playing)
            return;
        CutOff++;
        if (before.Id is SfxId.Explosion or SfxId.MissileLaunch && Time.GetTicksMsec() - before.StartedMs < 1000)
            CutOffBig++;
    }

    // Non-positional interface sound.
    public void PlayUi(SfxId id, float pitch = 1f) => Play2D(_poolUi, ref _nextUi, id, pitch);

    // Non-positional sound for an event on our own hull, mixed with the world effects (SFX bus) rather
    // than the interface — so turning the UI slider down doesn't mute docking or warping.
    public void PlayCockpit(SfxId id, float pitch = 1f) => Play2D(_poolCockpit, ref _nextCockpit, id, pitch);

    private void Play2D(List<AudioStreamPlayer> pool, ref int next, SfxId id, float pitch)
    {
        if (!_streams.TryGetValue(id, out var stream))
            return;
        // Prefer an idle player, oldest-first from the cursor, so a multi-second cue (a shield
        // recharge, a warp) isn't cut short while another player sits free; only a full pool steals.
        int pick = next;
        for (int i = 0; i < pool.Count; i++)
        {
            int j = (next + i) % pool.Count;
            if (!pool[j].Playing)
            {
                pick = j;
                break;
            }
        }
        next = (pick + 1) % pool.Count;
        var p = pool[pick];
        p.Stream = stream;
        p.PitchScale = pitch;
        p.Play();
    }
}
