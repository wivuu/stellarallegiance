using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Godot;
using StellarAllegiance.Shared;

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
// Guns are played by PlayShot, by the file names their defs carry. Per-ship engine/booster loops live on EngineGlow (so
// they follow the ship), which pulls its streams from GetStream() and BoosterOf(). What hums in one place in the world is
// a WorldLoop.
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
        WeaponFire,
        Explosion,
        ExplosionMedium,
        ExplosionSmall,
        Impact,
        ShipImpact,
        RockImpact,
        UiClick,
        UiHover,
        UiAccept,
        UiCancel,
        UiInvest,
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
        CommanderChat,
        ChatOpen,
        ChatKey,
        ChatSend,
        CapitalThrust,
        CapitalInterior,
        ShipExterior,
        TurnThruster,
        AlephLoop,
        ConstructionLoop,
        StationInterior,
        StationStatic,
        StationClank,
        FuelLow,
        FuelEmpty,
        VectorLock,
        TurretLimit,
        PartUnmount,
        LoadoutChange,
    }

    // Names: <group>_<thing>[_<number>][_<event>], see GLOSSARY.md, Spatial Audio.
    private static readonly Dictionary<SfxId, string> Files = new()
    {
        { SfxId.AmbientHum, "ship_small_interior_loop.ogg" },
        { SfxId.EngineLoop, "ship_engine_loop.ogg" },
        { SfxId.WeaponFire, "weapon_gat_gun_1_fire.ogg" }, // for a gun whose def names no sound
        // explosionshockwave, ef24, ef120 = large/medium/smallExplosionSound
        { SfxId.Explosion, "explosion_large.ogg" },
        { SfxId.ExplosionMedium, "explosion_medium.ogg" },
        { SfxId.ExplosionSmall, "explosion_small.ogg" },
        // What a shot does to a hull sounds different on our own ship (hitmearmor = myHullHitSound) and on another, or a
        // station (ef120 = otherHullHitSound).
        { SfxId.Impact, "hit_hull_1.ogg" },
        { SfxId.ShipImpact, "explosion_small.ogg" },
        { SfxId.RockImpact, "hit_rock.ogg" }, // hitrock = rockHitSound
        { SfxId.UiClick, "ui_click.ogg" },
        { SfxId.UiHover, "ui_hover.ogg" }, // mouseover
        { SfxId.UiAccept, "ui_accept.ogg" }, // accept = positiveButtonClickSound / acceptCommandSound
        { SfxId.UiCancel, "ui_cancel.ogg" }, // cancel = negativeButtonClickSound
        { SfxId.UiInvest, "ui_invest.ogg" }, // invest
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
        { SfxId.CommanderChat, "chat_receive_commander.ogg" }, // receivedcomchat = newChatMsgFromCommanderSound
        { SfxId.ChatOpen, "chat_open.ogg" }, // enttxt = composeChatMsgSound
        { SfxId.ChatKey, "chat_key.ogg" }, // text = chatKeySound
        { SfxId.ChatSend, "chat_send.ogg" }, // send = sendChatMsgSound
        // Ships (EngineGlow). accelcapital, lshipint, shipout, adjust.
        { SfxId.CapitalThrust, "ship_capital_thrust_loop.ogg" },
        { SfxId.CapitalInterior, "ship_capital_interior_loop.ogg" },
        { SfxId.ShipExterior, "ship_exterior_loop.ogg" },
        { SfxId.TurnThruster, "ship_turn_thruster_loop.ogg" },
        { SfxId.AlephLoop, "world_aleph_loop.ogg" }, // alephloop = alephSound
        { SfxId.ConstructionLoop, "world_construction_loop.ogg" }, // constructionsound = buildSound
        { SfxId.StationInterior, "station_interior_loop.ogg" }, // shipint, under ILStarbaseInternalSound
        { SfxId.StationStatic, "station_static_1.ogg" }, // static1 and clank in ILStationExternalSound
        { SfxId.StationClank, "station_clank.ogg" },
        { SfxId.FuelLow, "cockpit_fuel_low.ogg" }, // fuellow
        { SfxId.FuelEmpty, "cockpit_fuel_empty.ogg" }, // nofuel = outOfFuelSound
        { SfxId.VectorLock, "cockpit_vector_lock.ogg" }, // vector
        { SfxId.TurretLimit, "cockpit_turret_limit.ogg" }, // collisionmedium = turretLimitSound
        { SfxId.PartUnmount, "cockpit_part_unmount.ogg" }, // unmount = mountedSound / unmountSound
        { SfxId.LoadoutChange, "cockpit_loadout_change.ogg" }, // loadoutship = changeLoadoutSound
    };

    // More recordings of the same thing: one of them all is played, at random.
    private static readonly Dictionary<SfxId, string[]> MoreTakes = new()
    {
        { SfxId.Impact, ["hit_hull_2.ogg", "hit_hull_3.ogg"] },
        { SfxId.ShieldImpact, ["hit_shield_2.ogg", "hit_shield_3.ogg"] },
        { SfxId.StationStatic, ["station_static_2.ogg"] },
    };

    // Streams that should play as seamless loops (engine bed, ambience).
    private static readonly HashSet<SfxId> Loops = new()
    {
        SfxId.AmbientHum,
        SfxId.EngineLoop,
        SfxId.AsteroidAmbient,
        SfxId.MiningLoop,
        SfxId.RipcordCharge,
        SfxId.CapitalThrust,
        SfxId.CapitalInterior,
        SfxId.ShipExterior,
        SfxId.TurnThruster,
        SfxId.AlephLoop,
        SfxId.ConstructionLoop,
        SfxId.StationInterior,
    };

    // What a fight plays many times a second. Godot sets up a new decoder each time it plays an Ogg stream, which
    // took 0.7 ms of the frame for every shot, so these are decoded once, at startup, and the guns' when their defs arrive.
    private static readonly SfxId[] Frequent =
    [
        SfxId.WeaponFire,
        SfxId.Impact,
        SfxId.ShipImpact,
        SfxId.RockImpact,
        SfxId.ShieldImpact,
        SfxId.Collision,
        SfxId.Explosion,
        SfxId.ExplosionMedium,
        SfxId.ExplosionSmall,
        SfxId.MissileLaunch,
    ];

    // One recording: the Ogg stream, until the decoded one replaces it.
    private sealed class Take(AudioStream stream)
    {
        public AudioStream Stream = stream;
    }

    private readonly ConcurrentQueue<Action> _decoded = new(); // what to do with each, on the main thread
    private int _decoding;

    private const int Pool3DSize = 48;
    private const int GunPlayers = 16; // the first of them, for guns and what they hit; the rest never plays those
    private const int PoolUiSize = 6;
    private const int PoolCockpitSize = 4;
    private const string AssetDir = "res://assets/audio/";

    private readonly Dictionary<SfxId, Take[]> _streams = new();
    private readonly Dictionary<string, Take?> _byName = new(); // the guns'; null = there is no such file
    private readonly Dictionary<string, BoosterSound?> _boosters = new(); // null = still decoding, or no such file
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
    private readonly (SfxId Id, ulong StartedMs, float Loudness, Gun? Gun)[] _playing3D = new (SfxId, ulong, float, Gun?)[
        Pool3DSize
    ];

    // The guns firing lately, by who fires them and what they sound like.
    private sealed class Gun
    {
        public int Player = -1;
        public ulong LastMs;
    }

    private readonly Dictionary<(ulong Owner, string Sound), Gun> _guns = new();
    private const ulong SalvoMs = 20; // shots this close together come from several barrels at once
    private const float BarrelDb = 3f; // each barrel more in a salvo makes it this much louder,
    private const float SalvoDb = 6f; // up to this
    private const float SpinUpReach = 0.2f; // Allegiance: only from close by, so mostly for the pilot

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
        _ambient.Stream = GetStream(SfxId.StationInterior);
        _ambient.PitchScale = 0.5f; // as in Allegiance
    }

    // Start/stop the looping ambient hum, and the announcements over it (Voice). Currently driven by the hangar
    // (ShipLoadout): the bed plays only while the player is in the ship-select/loadout screen.
    public void StartAmbient()
    {
        if (_ambient is { Stream: not null, Playing: false })
            _ambient.Play();
        Voice.InHangar(true);
    }

    public void StopAmbient()
    {
        _ambient?.Stop();
        Voice.InHangar(false);
    }

    private void LoadStreams()
    {
        foreach (var (id, file) in Files)
        {
            var takes = new List<Take>();
            foreach (string name in (string[])[file, .. MoreTakes.GetValueOrDefault(id, [])])
                if (Load(name) is { } stream)
                {
                    // .ogg imports as AudioStreamOggVorbis; flip loopers to loop here so we
                    // don't have to hand-maintain per-file .import loop settings.
                    if (Loops.Contains(id) && stream is AudioStreamOggVorbis ogg)
                        ogg.Loop = true;
                    takes.Add(new Take(stream));
                }
            if (takes.Count > 0)
                _streams[id] = [.. takes];
        }
    }

    private static AudioStream? Load(string file)
    {
        var stream = ResourceLoader.Exists(AssetDir + file) ? ResourceLoader.Load<AudioStream>(AssetDir + file) : null;
        if (stream == null)
            Log.Warn($"[SfxManager] missing audio asset: {file}");
        return stream;
    }

    private void DecodeFrequent()
    {
        foreach (var id in Frequent)
        foreach (var take in _streams.GetValueOrDefault(id, []))
            Decode(take);
    }

    private void Decode(Take take) => Decode(take.Stream, samples => take.Stream = ToWav(samples));

    // `done` runs on the main thread; until then the Ogg stream plays.
    private void Decode(AudioStream stream, Action<short[]> done)
    {
        float rate = AudioServer.GetMixRate();
        _decoding++;
        SetProcess(true);
        Task.Run(() =>
        {
            short[] samples = Samples(stream, rate);
            _decoded.Enqueue(() => done(samples));
        });
    }

    public override void _Process(double delta)
    {
        while (_decoded.TryDequeue(out var take))
        {
            take();
            _decoding--;
        }
        if (_decoding == 0)
            SetProcess(false);
    }

    // The sounds this server's guns and boosters name. Called when the defs arrive.
    public void Prepare(IEnumerable<WeaponDef> weapons, IEnumerable<EquipmentDef> equipment)
    {
        foreach (var w in weapons)
        {
            ByName(w.FireSound);
            ByName(w.SpinUpSound);
        }
        foreach (var e in equipment)
        {
            BoosterOf(e.InteriorSound);
            BoosterOf(e.ExteriorSound);
        }
    }

    private Take? ByName(string name)
    {
        if (name == "")
            return null;
        if (!_byName.TryGetValue(name, out var take))
        {
            _byName[name] = take = FromServer(name) is { } stream ? new Take(stream) : null;
            if (take is not null)
                Decode(take);
        }
        return take;
    }

    // A name that came over the wire: a plain file name and nothing else.
    private static AudioStream? FromServer(string name)
    {
        foreach (char c in name)
            if (!char.IsAsciiLetterOrDigit(c) && c != '_')
                return null;
        return Load(name + ".ogg");
    }

    // A booster's recording is one piece: it ignites, burns, and dies down. `Run` ignites and then burns on,
    // `Tail` is the end.
    public sealed record BoosterSound(AudioStreamWav Run, AudioStreamWav Tail, float BurnAt);

    // Where the burning part begins and how long it is, in seconds (the ASRSound numbers in Allegiance's sounddef.mdl: one
    // pair for all its interior recordings, one for the exterior).
    private static (float At, float Length) BurnOf(string name) =>
        name.EndsWith("exterior_loop") ? (2.357211f, 2.490862f) : (2.093878f, 1.514421f);

    // Null = silent, for now or for good.
    public BoosterSound? BoosterOf(string name)
    {
        if (name == "" || _boosters.TryGetValue(name, out var sound))
            return _boosters.GetValueOrDefault(name);
        _boosters[name] = null;
        if (FromServer(name) is { } stream)
            Decode(stream, samples =>
            {
                var (at, length) = BurnOf(name);
                float rate = AudioServer.GetMixRate();
                int from = Math.Min((int)(at * rate), samples.Length),
                    to = Math.Min((int)((at + length) * rate), samples.Length);
                var run = ToWav(samples);
                (run.LoopMode, run.LoopBegin, run.LoopEnd) = (AudioStreamWav.LoopModeEnum.Forward, from, to);
                _boosters[name] = new BoosterSound(run, ToWav(samples[to..]), at);
            });
        return null;
    }

    // `rate` = the mixer's own, so that playing the sound needs no conversion.
    private static short[] Samples(AudioStream stream, float rate)
    {
        var playback = stream.InstantiatePlayback();
        playback.Start();
        Vector2[] frames = playback.MixAudio(1f, (int)(stream.GetLength() * rate));
        var samples = new short[frames.Length];
        for (int i = 0; i < frames.Length; i++) // every positional sound is mono
            samples[i] = (short)MathF.Round(Math.Clamp((frames[i].X + frames[i].Y) * 0.5f, -1f, 1f) * short.MaxValue);
        return samples;
    }

    private static AudioStreamWav ToWav(short[] samples) =>
        new()
        {
            Format = AudioStreamWav.FormatEnum.Format16Bits,
            MixRate = (int)AudioServer.GetMixRate(),
            Data = MemoryMarshal.AsBytes<short>(samples).ToArray(),
        };

    // The stream behind an id (already loop-configured), for callers that own their
    // own player — e.g. EngineGlow's per-ship engine/booster loops.
    public AudioStream? GetStream(SfxId id) => _streams.TryGetValue(id, out var takes) ? takes[0].Stream : null;

    private AudioStream? Any(SfxId id) =>
        _streams.TryGetValue(id, out var takes) ? takes[GD.RandRange(0, takes.Length - 1)].Stream : null;

    // The blast of something this big, in units of radius. Allegiance's steps.
    public static SfxId BlastOf(float radius) =>
        radius > 100f ? SfxId.Explosion
        : radius > 10f ? SfxId.ExplosionMedium
        : SfxId.ExplosionSmall;

    // One-shot positional sound at a world position. pitch jitters the playback rate
    // for variety; volumeDb offsets the per-event level.
    public void PlayAt(SfxId id, Vector3 worldPos, float pitch = 1f, float volumeDb = 0f)
    {
        if (Any(id) is not { } stream)
            return;
        bool gunfire = IsGunfire(id);
        float distance = DistanceTo(worldPos);
        if (gunfire && distance > GunRange)
            return;
        float loudness = volumeDb - Faded(distance, gunfire);
        int pick = PickPlayer(id, gunfire, loudness);
        if (pick >= 0)
            Play3D(pick, id, stream, worldPos, pitch, volumeDb, loudness);
    }

    // A shot of `owner`'s gun, a ship's or a probe's. The next shot of the same gun takes over the player of the last one:
    // its beginning repeats while the gun fires and the rest of the recording is heard when it stops, as in Allegiance.
    public void PlayShot(ulong owner, WeaponDef weapon, Vector3 worldPos)
    {
        float distance = DistanceTo(worldPos);
        if (distance > GunRange || (ByName(weapon.FireSound)?.Stream ?? GetStream(SfxId.WeaponFire)) is not { } stream)
            return;
        ulong now = Time.GetTicksMsec();
        if (!_guns.TryGetValue((owner, weapon.FireSound), out var gun))
        {
            if (_guns.Count >= 200)
                foreach (var (key, old) in _guns)
                    if (now - old.LastMs > 10_000)
                        _guns.Remove(key);
            _guns[(owner, weapon.FireSound)] = gun = new Gun();
        }
        ulong since = now - gun.LastMs;
        bool firing = gun.LastMs != 0 && since < 300 + weapon.FireIntervalTicks * 1.5f * MatchClock.MsPerTick;
        bool mine = gun.Player >= 0 && _playing3D[gun.Player].Gun == gun && _pool3D[gun.Player].Playing;
        gun.LastMs = now;
        if (mine && since < SalvoMs)
        {
            _pool3D[gun.Player].VolumeDb = Mathf.Min(_pool3D[gun.Player].VolumeDb + BarrelDb, SalvoDb);
            return;
        }

        if (!firing && distance < GunRange * SpinUpReach && ByName(weapon.SpinUpSound) is { } spinUp)
        {
            float quieter = -Faded(distance / SpinUpReach, gunfire: true);
            if (PickPlayer(SfxId.WeaponFire, gun: true, quieter) is >= 0 and var beside)
                Play3D(beside, SfxId.WeaponFire, spinUp.Stream, worldPos, 1f, 0f, quieter, reach: SpinUpReach);
        }
        float loudness = -Faded(distance, gunfire: true);
        mine &= _playing3D[Math.Max(gun.Player, 0)].Gun == gun; // the spin-up may have taken it
        int pick = mine ? gun.Player : PickPlayer(SfxId.WeaponFire, gun: true, loudness);
        gun.Player = pick;
        if (pick >= 0)
            Play3D(pick, SfxId.WeaponFire, stream, worldPos, 0.97f + GD.Randf() * 0.06f, 0f, loudness, gun);
    }

    private float DistanceTo(Vector3 worldPos) =>
        GetViewport().GetCamera3D() is { } ear ? ear.GlobalPosition.DistanceTo(worldPos) : 0f;

    // How many dB quieter it is from there.
    private static float Faded(float distance, bool gunfire) =>
        (gunfire ? 40f : 20f) * Mathf.Log(Mathf.Max(distance / WorldUnit, 1f)) / Mathf.Log(10f);

    private void Play3D(
        int pick,
        SfxId id,
        AudioStream stream,
        Vector3 worldPos,
        float pitch,
        float volumeDb,
        float loudness,
        Gun? gun = null,
        float reach = 1f
    )
    {
        bool gunfire = IsGunfire(id);
        var p = _pool3D[pick];
        if (FrameProbe.Enabled && (gun is null || _playing3D[pick].Gun != gun))
            Count(p, _playing3D[pick].Id, _playing3D[pick].StartedMs);
        _playing3D[pick] = (id, Time.GetTicksMsec(), loudness, gun);
        p.Stream = stream;
        p.AttenuationModel = gunfire
            ? AudioStreamPlayer3D.AttenuationModelEnum.InverseSquareDistance
            : AudioStreamPlayer3D.AttenuationModelEnum.InverseDistance;
        p.UnitSize = WorldUnit * reach;
        p.MaxDistance = (gunfire ? GunRange : WorldRange) * reach;
        p.GlobalPosition = worldPos;
        p.PitchScale = pitch;
        p.VolumeDb = volumeDb;
        p.Play();
    }

    private static bool IsGunfire(SfxId id) =>
        id is SfxId.WeaponFire or SfxId.Impact or SfxId.ShipImpact or SfxId.RockImpact or SfxId.ShieldImpact;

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
            var (playing, startedMs, heard, _) = _playing3D[i];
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

    private static void Count(AudioStreamPlayer3D player, SfxId before, ulong startedMs)
    {
        Started++;
        if (!player.Playing)
            return;
        CutOff++;
        if (
            before is SfxId.Explosion or SfxId.ExplosionMedium or SfxId.MissileLaunch
            && Time.GetTicksMsec() - startedMs < 1000
        )
            CutOffBig++;
    }

    // Non-positional interface sound.
    public void PlayUi(SfxId id, float pitch = 1f) => Play2D(_poolUi, ref _nextUi, id, pitch);

    // Non-positional sound for an event on our own hull, mixed with the world effects (SFX bus) rather
    // than the interface — so turning the UI slider down doesn't mute docking or warping.
    public void PlayCockpit(SfxId id, float pitch = 1f) => Play2D(_poolCockpit, ref _nextCockpit, id, pitch);

    private void Play2D(List<AudioStreamPlayer> pool, ref int next, SfxId id, float pitch)
    {
        if (Any(id) is not { } stream)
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
