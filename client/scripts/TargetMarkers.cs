using System.Collections.Generic;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;
using StellarAllegiance.Ui;
using Kind = StellarAllegiance.Ui.MarkerDraw.Kind;

// On-screen + off-screen HUD indicators for every relevant entity — friendly AND enemy
// ships AND bases — plus enemy target focus and a lead-indicator reticle.
//
// While flying, each tracked entity gets a marker: when it's on screen, enemies draw a
// bracket reticle (with a small class glyph) and friendlies/bases draw a subtle class
// glyph; when it's off screen (or behind the camera) it becomes an edge-clamped arrow +
// class glyph pinned to the viewport edge along its direction, so you always know which
// way to turn to face it. Color is the entity's TEAM color (blue team 0 / red team 1),
// the same palette as the 3D ship/base materials. The symbol encodes the class —
// base / scout / fighter / bomber / pod.
//
// A crew GUNNER gets the same overlay (v42 crews slice 2b): riding a captain's turret they have no
// hull, but they do have a firing line, so the brackets, the Tab cycle, the lead circle AND the aim
// reticle all solve from the STATION — muzzle at the mount, direction the turret's aim (which is the
// gunner's look itself), inherited velocity the captain's. That resolution lives in HudSubject, shared
// with the rest of the centre-screen HUD; nothing here knows which seat it is drawing for.
//
// Tab cycles the FOCUS through the enemies: it locks whatever enemy is nearest the aim
// reticle (the real firing line, which the chase camera offsets away from screen center),
// and re-pressing while already locked steps outward to the next nearest. The focused
// target is drawn larger/brighter, and once a forward firing solution exists within weapon
// range a lead circle marks where to aim so a shot fired now connects.
//
// This overlay is the SELECTION half: it decides which contacts get a marker (fog gating, the
// distance cap, the Tab focus, the missile/threat state) and hands each one to MarkerDraw, which
// owns every screen-space primitive and the projection behind it. It reads render transforms + the
// camera and draws, never touching authoritative state. It is created and wired up by the Hud.
public partial class TargetMarkers : Control
{
    // Beyond this range from the local ship, a FRIENDLY probe drops its off-screen edge marker so
    // your own distant probes don't crowd the screen edges — it still draws when you look right at
    // it (on screen). Enemy (radar-detected) probes are never suppressed. Hardcoded; tweak to taste.
    private const float ProbeEdgeMarkerRange = 500f;

    // No hand-mirrored muzzle numbers here: the aim line and lead solution read the SAME
    // streamed WeaponDef row the server's TryFire fires from (resolved once in HudSubject), so
    // ProjectileSpeed / muzzle offset / effective range can never drift out of sync with the
    // server. MaxLeadTime is derived per-gun as ProjectileLifeTicks × FlightModel.Dt.
    private const float DefaultAimRange = 500f; // aim-reticle anchor when no gun (pod/unarmed, or defs not streamed yet)

    // Team palette = the faction identity tokens (same colours as WorldRenderer's 3D ship/
    // base materials) so a marker reads as the SAME colour as the ship it points at.
    private static readonly Color Team0Color = DesignTokens.Faction0; // blue
    private static readonly Color Team1Color = DesignTokens.Faction1; // red

    // Warp gates are team-neutral navigation landmarks, so they get their own cyan tint
    // matching the AlephView vortex rather than a team color.
    private static readonly Color AlephColor = new(0.45f, 0.85f, 1f);

    // Asteroids are team-neutral navigation targets — a focused rock reads in the bright mono-data
    // chrome tint rather than a faction color (it's never a combat lock).
    private static readonly Color AsteroidFocusColor = DesignTokens.Data;

    private WorldRenderer _world = null!;
    private Camera3D _camera = null!;
    private GameNetClient _net = null!; // own missile ammo / lock state + the live missile set
    private DefRegistry _defs = null!; // resolves the local hull's missile mount (siege capability)

    // Every screen-space primitive (class glyphs, brackets, rings, bars, arrows, captions, banners)
    // renders through this collaborator onto this Control — see MarkerDraw, which also owns the
    // marker geometry sizes and the Kind glyph vocabulary aliased at the top of this file.
    // Constructed here rather than in Init so a _Draw that lands first still has one.
    private readonly MarkerDraw _mk;

    public TargetMarkers() => _mk = new MarkerDraw(this);

    // Missile HUD state, updated in _Process and read by _Draw. The lock tone fires on the rising
    // edge into a full lock; the incoming warning tracks the nearest missile homing on the local
    // ship (world position, null = none) and re-arms its sound on a cooldown while any is inbound.
    private bool _wasLocked;
    private Vector3? _inbound; // nearest inbound-missile world position, or null
    private bool _landed; // a carrier landing's note is up
    private double _warnCd; // seconds until the incoming-missile warning tone may re-fire

    // Being-locked warning (A2): the server-reported threat state on the local ship (0 none / 1 an
    // enemy lock is progressing / 2 a lock completed), cached in _Process and drawn as a banner.
    // The tone fires on the rising edge into a full lock (state 2), then re-arms on a cooldown while
    // still locked — the same idiom as the incoming-missile warning.
    private byte _threat;
    private byte _prevThreat;
    private double _lockWarnCd; // seconds until the lock-warning tone may re-fire

    // Autopilot HUD: an "AUTOPILOT" chrome banner while engaged (tracked from ShipController's
    // server-synced ApEngagedLocal flag), plus a brief "AUTOPILOT DISENGAGED" toast that fades on the
    // falling edge (any cause — voluntary T, manual override, or server-side arrival/target-loss).
    private bool _apPrevEngaged;
    private double _apToastUntil; // wall-clock seconds until the disengage toast fully fades
    private const double ApToastSec = 2.0;

    // Salvage pickup toast: the SalvageRenderer raises PickedUp(label) when the reliable gone frame
    // says the LOCAL ship collected an item, and that one-shot event is the only authority for the
    // banner (the stream can't distinguish "picked up" from "expired"). Latched here, faded in _Draw.
    private double _salvageToastUntil;
    private string _salvageToastText = "";
    private const double SalvageToastSec = 2.5;

    // The renderer this overlay's PickedUp handler is attached to (held so _ExitTree can detach from
    // the exact instance it subscribed to, even if the world was rebuilt since).
    private SalvageRenderer? _salvageSub;

    // The camera the indicators project through: the F3 overview camera while the sector
    // map is open (so every bracket / glyph / arrow reprojects onto the map), otherwise the
    // flight chase camera. Resolved per-access so it follows the F3 toggle live.
    private Camera3D Cam => SectorOverview.ActiveCamera ?? _camera;

    private ulong? _focused; // ShipId of the focused enemy, or null
    private bool _tabHeld; // edge-detect Tab so a held key cycles once

    // The current Tab-focused target id (0 = none), mirrored to a static each frame so other
    // overlays / ShipController can read it without an ownership chain to this overlay — the same
    // cross-overlay idiom as Chat.Capturing / SectorOverview.Active. Encoding: a raw ship id, a
    // base id flagged with GameContent.BaseLockFlag (bit 63), or an asteroid id flagged with
    // GameContent.AsteroidFocusFlag (bit 62). Cleared to 0 whenever focus drops (no ship / target).
    public static ulong FocusedId { get; private set; }

    // Whether the current focus is a same-team (friendly) SHIP. All ships are now Tab-targetable (to
    // fly to / autopilot-follow a teammate), but a friendly ship must never reach the missile-lock
    // wire slot — the server rejects a same-team lock anyway, this just keeps the intent clean. Set in
    // _Process alongside FocusedId; read by WireLockId. (Autopilot-follow still uses the raw FocusedId,
    // which has no team filter server-side, so a friendly focus still flies there.)
    private static bool _focusFriendlyShip;

    // The id to pack into the input frame's missile-lock slot: the focus id EXCEPT an asteroid-
    // encoded focus OR a friendly-ship focus, which both strip to 0. Rock ids and ship ids come from
    // independent counters and can collide numerically, so a rock focus must never reach the
    // server-authoritative missile lock; bases already flow through the lock path (BaseLockFlag
    // disambiguates), so they pass unchanged.
    public static ulong WireLockId => GameContent.IsAsteroidFocus(FocusedId) || _focusFriendlyShip ? 0UL : FocusedId;

    // Navigation waypoint dropped from the F3 sector map (Has, its sector, and world position). A
    // static so SectorOverview can set it and ShipController can resolve it for an autopilot engage
    // without a node reference — the same cross-overlay idiom as FocusedId. Drawn as a diamond marker
    // tagged "NAV" (below) only while its sector matches the viewed/local sector.
    public static (bool Has, uint Sector, Vector3 Pos) Waypoint { get; private set; }

    // Arrive band shared by every waypoint dismissal (own-ship NAV here, commander goto markers in
    // SectorOverview): inside this of the mark, the unit has reached it. Purely a client-cosmetic
    // dismissal band, hand-tuned to look right against the server's own arrive bands (miner
    // ProspectArriveRange 50, pig patrol-arrive + wobble) — it is NOT streamed/shared with the
    // server and can drift from those values without anything enforcing agreement.
    public const float WaypointArriveRange = 50;

    // Whether `shipPos` has reached `pointPos` (within the shared arrive band). One place so the
    // own-ship waypoint and commander goto markers dismiss on the same rule.
    public static bool ReachedWaypoint(Vector3 shipPos, Vector3 pointPos) =>
        shipPos.DistanceSquaredTo(pointPos) <= WaypointArriveRange * WaypointArriveRange;

    // Set / clear the navigation waypoint (called by SectorOverview on an F3 empty-space click).
    public static void SetWaypoint(uint sector, Vector3 pos) => Waypoint = (true, sector, pos);

    public static void ClearWaypoint() => Waypoint = (false, 0, Vector3.Zero);

    // Drop the own-ship waypoint once the ship reaches it — same arrive rule the commander goto
    // markers use. Called every frame by ShipController with the live own-ship sector + position so
    // the "NAV" diamond vanishes on arrival whether or not the F3 map is open.
    public static void DismissWaypointIfReached(uint shipSector, Vector3 shipPos)
    {
        if (Waypoint.Has && Waypoint.Sector == shipSector && ReachedWaypoint(shipPos, Waypoint.Pos))
            ClearWaypoint();
    }

    // Set the Tab focus directly from another overlay (SectorOverview's F3 pick). `encodedId` is the
    // same encoding as FocusedId (raw ship / BaseLockId / AsteroidFocusId); 0 clears it. Persists
    // through HandleFocusCycle's per-frame revalidation as long as the target stays in view.
    private static TargetMarkers? _instance;

    public static void SetFocus(ulong encodedId)
    {
        if (encodedId != 0 && encodedId != FocusedId)
            PlayRetargetCue();
        FocusedId = encodedId;
        if (_instance != null)
            _instance._focused = encodedId == 0 ? (ulong?)null : encodedId;
    }

    // Allegiance's new-target tick, for a focus the PLAYER picked (Tab, or an F3 map pick) — not for the
    // automatic hand-off when a focused ship dies, and not for clearing focus.
    private static void PlayRetargetCue() => SfxManager.Instance?.PlayUi(SfxManager.SfxId.TargetCycle);

    // Scratch for the focus cycle: visible targets, each with a GROUP RANK (0 enemy ships, 1 enemy
    // bases, 2 friendly bases, 3 friendly ships, 4 asteroids) and their distance (px²) from the AIM
    // RETICLE (the firing line). Sorted by rank then nearest-first, so Tab steps enemy ships → enemy
    // bases → friendly bases → friendly ships → asteroids, each ordered by what you're pointing at.
    // Ids carry the FocusedId encoding (raw ship / BaseLockId / AsteroidFocusId).
    private readonly List<(int Rank, float AimDist2, ulong Id)> _visible = new();

    // The target keys, one per family (InputBindings' TARGETING group).
    private static readonly (string Action, TargetFamily Family)[] FamilyKeys =
    {
        ("target_enemy", TargetFamily.Enemy),
        ("target_enemy_fighter", TargetFamily.EnemyFighter),
        ("target_enemy_bomber", TargetFamily.EnemyBomber),
        ("target_enemy_miner", TargetFamily.EnemyMiner),
        ("target_enemy_constructor", TargetFamily.EnemyConstructor),
        ("target_enemy_base", TargetFamily.EnemyBase),
        ("target_friendly", TargetFamily.Friendly),
        ("target_friendly_fighter", TargetFamily.FriendlyFighter),
        ("target_friendly_bomber", TargetFamily.FriendlyBomber),
        ("target_friendly_miner", TargetFamily.FriendlyMiner),
        ("target_friendly_constructor", TargetFamily.FriendlyConstructor),
        ("target_friendly_pod", TargetFamily.FriendlyPod),
        ("target_friendly_base", TargetFamily.FriendlyBase),
    };

    // Everything targetable in sight, rebuilt when a target key is pressed.
    private readonly List<TargetContact> _contacts = new();

    // What came of a key that changed nothing in view, fading like the autopilot toast.
    private string _note = "";
    private Color _noteColor;
    private double _noteUntil;

    // How much gets marked and named, in flight and on the F3 map (UserPrefs has them across runs).
    private static readonly UserPrefs.LabelMode[] _labels = { UserPrefs.Labels(map: false), UserPrefs.Labels(map: true) };
    private static UserPrefs.LabelMode Labels => _labels[SectorOverview.Active ? 1 : 0];

    // The known bases of the kind a base key wants, when this sector has none.
    private readonly List<(ulong Id, int Jumps)> _remoteBases = new();

    private const double HitFlashSec = 0.25; // a ship's marker flashes for this long when it hits us
    private const double HitMarkSec = 2.5; // and stays marked, with its type, for this long

    // Scratch for the asteroid proximity-label pass (nearest few in-view rocks near the local ship get
    // a dim class/ore caption). Reused each frame so the pass allocates nothing.
    private readonly List<(float Dist, ulong Id, Vector3 Pos)> _nearRocks = new();

    // Same idiom for the salvage caption pass (nearest few dropped items get their item name). Reused
    // each frame; the label strings are resolved once per item by SalvageView, never built here.
    private readonly List<(float Dist, Vector3 Pos, string Label)> _nearSalvage = new();

    // In flight, only items within this range of the local ship earn a caption — a wreck field can
    // scatter dozens and naming every one would bury the HUD. Matches the rock labels' outer clamp.
    private const float SalvageLabelRange = 400f;

    // Distance-based flight-HUD marker cap: only the nearest N ship contacts draw while flying, so a
    // huge contact count (100+ ships) can't flood the HUD. Applies to the flight HUD only — the F3
    // tactical map (commander full-picture) stays uncapped — and the focused/locked target is always
    // drawn even beyond the cap. Override at runtime with --marker-cap=N (N enemy / N*3/4 friendly;
    // 0 = uncapped) via ShipController.MarkerCap. Tab targeting is unaffected (the cap is draw-only).
    private const int MaxEnemyMarkers = 50;
    private const int MaxFriendlyMarkers = 50;

    // Scratch for the marker-cap distance sort (squared distance to the anchor, nearest-first). Reused
    // across the friendly and enemy passes each frame so the cap allocates nothing — same idiom as
    // _nearRocks. RemoteShip refs are stable nodes, so caching them across the shared FriendlyShips()/
    // EnemyShips() scratch (which a second call would clear) is safe.
    private readonly List<(float D2, RemoteShip S)> _shipSort = new();

    // Wired up by the Hud (which already resolves these siblings).
    public void Init(WorldRenderer world, Camera3D camera, GameNetClient net, DefRegistry defs)
    {
        _world = world;
        _camera = camera;
        _net = net;
        _defs = defs;
        _instance = this;
        // The pickup banner's only trigger: the renderer raises this when the reliable gone frame
        // names the local ship as the collector. Released in _ExitTree — the renderer outlives this
        // overlay across a world rebuild, and invoking a handler on a freed Control would throw.
        _salvageSub = world.Salvage;
        _salvageSub.PickedUp += OnSalvagePickedUp;
        SetAnchorsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore; // never eat clicks meant for the game
        UiFonts.EnsureLoaded(); // mono font for the focused-target tag, read directly (no Theme)
    }

    public override void _ExitTree()
    {
        if (_salvageSub is not null)
            _salvageSub.PickedUp -= OnSalvagePickedUp;
        _salvageSub = null;
    }

    // One collected item — latch the banner. Upper-cased here (once per pickup) rather than in _Draw.
    private void OnSalvagePickedUp(string label)
    {
        _salvageToastText = label.ToUpperInvariant();
        _salvageToastUntil = Time.GetTicksMsec() / 1000.0 + SalvageToastSec;
    }

    public override void _Process(double delta)
    {
        var t0 = PerfBuckets.Now();
        // Stay visible in the F3 sector map too — the markers reproject through the overview
        // camera (see Cam) so the same indicators track each entity over the map. Hidden while
        // the telescopic scope is up: brackets/reticle/lead project through the MAIN camera and
        // would sit wrong over the magnified image.
        Visible = !ZoomView.Active && !MatchFinale.Active;
        HandleHudKeys();
        EndFinishedOrder();
        HandleFocusCycle();
        FocusedId = _focused ?? 0; // publish for ShipController's missile-lock input
        // Flag a same-team ship focus so WireLockId strips it from the missile-lock slot (a friendly
        // is a fly-to / follow target, never a missile lock). Bases/asteroids handled by their flags.
        _focusFriendlyShip =
            _focused is ulong ff && !GameContent.IsBaseLock(ff) && !GameContent.IsAsteroidFocus(ff) && IsFriendlyShipId(ff);
        UpdateMissileHud(delta);
        QueueRedraw();
        PerfBuckets.Add(PerfBuckets.MkProc, t0);
    }

    private static Color TeamColor(byte team) => team == 0 ? Team0Color : Team1Color;

    // The focused/locked target's chrome (bracket, glyph, TARGET tag, lock ring) is drawn in a
    // brightened SHADE of the target's team color, so it reads as the SAME faction as the ship it
    // wraps while still popping hotter than the plain team marker. Replaces the old fixed amber /
    // red so a target indicator never carries a color unrelated to whose side it's on.
    private static Color FocusTint(byte team) => TeamColor(team).Lightened(0.35f);

    // The screen point of the aim reticle (the real firing line): the muzzle projected
    // forward along the ship's nose. The chase camera is offset above/behind the ship, so
    // this is NOT screen center — Tab-targeting ranks enemies by closeness to THIS point so
    // "aim at it, press Tab" locks what's actually under your guns. Falls back to screen
    // center if the point is somehow behind the camera.
    private Vector2 AimReticleScreenPoint(in HudSubject sh)
    {
        Vector3 pt = sh.AimPoint;
        Camera3D cam = Cam;
        if (cam.IsPositionBehind(pt))
            return GetViewportRect().Size * 0.5f;
        return cam.UnprojectPosition(pt);
    }

    // Whoever this client is shooting with right now, or null when it is neither flying nor manning a
    // gun (pre-launch, spectating, an unseated rider). Both seats resolve through the shared HUD
    // subject, so the brackets, the Tab cycle, the lead solve and the centre gauges are all measured
    // from ONE firing line — the pilot's nose, or the gunner's turret aim.
    private HudSubject? ResolveShooter() => HudSubject.Resolve(_world, _defs);

    // Tab focus through the enemies, ranked by distance from the aim reticle. The first
    // press (or any press that finds a different enemy nearest your guns) locks that enemy;
    // pressing again while already locked onto the nearest steps outward to the next, and
    // past the last wraps to none → nearest. When the focused ship dies/leaves, focus jumps
    // to the nearest remaining enemy so combat focus carries to the next threat (a living
    // focus that merely drifts behind the camera is kept, not dropped).
    private void HandleFocusCycle()
    {
        // While the chat box is open, Tab switches chat channel — swallow it here so it
        // doesn't also cycle the target focus (and mark it held so releasing won't fire).
        if (Chat.Capturing)
        {
            _tabHeld = true;
            return;
        }

        bool tab = Input.IsActionPressed(InputNames.CycleTarget);
        bool pressed = tab && !_tabHeld;
        _tabHeld = tab;

        // The pilot's hull OR the crew gunner's station — a seated gunner cycles targets exactly like a
        // pilot (the projection already runs through the main camera, which IS their gun cam), and the
        // ranking point is their own firing line rather than the captain's nose.
        if (ResolveShooter() is not { } shooter)
        {
            _focused = null;
            return;
        }

        // EnemyShips() / Bases.LockableEnemy() each return a shared scratch list — read once and
        // don't re-call mid-use (a second call clears it). Bases are ALWAYS in the cycle now
        // (targeting is navigation, not just siege): the siege gate moved to lock-arc rendering
        // only, so any hull can focus an enemy base to fly to it.
        var enemies = _world.Ships.EnemyShips();
        var bases = _world.Bases.LockableEnemy();

        // If the focus is no longer valid — a focused SHIP died/left, a focused BASE fell out of
        // sector/was destroyed, or a focused ASTEROID left the view — auto-target the nearest
        // remaining enemy ship instead of dropping focus outright.
        if (_focused is ulong f)
        {
            if (!InSight(f, enemies, bases))
                _focused = NearestEnemy(enemies, shooter.Origin);
        }

        HandleTargetKeys(shooter, enemies, bases);

        if (!pressed)
            return;

        // Build the combined cycle list only on a Tab press: enemy ships (rank 0), enemy bases
        // (rank 1), FRIENDLY bases (rank 2 — dock/navigation destinations), FRIENDLY ships (rank 3 —
        // fly-to / follow a teammate), then asteroids in view (rank 4), each ordered within its group
        // by how close it projects to the aim reticle — so Tab reads as "what I'm pointing at first,
        // then outward, enemy ships before enemy bases before friendly bases before friendly ships
        // before rocks." Gated behind the press so the potentially large asteroid set is only
        // projected when actually cycling.
        Vector2 aimPt = AimReticleScreenPoint(shooter);
        Camera3D cam = Cam;
        _visible.Clear();
        foreach (var e in enemies)
            if (!cam.IsPositionBehind(e.GlobalPosition))
            {
                float d2 = (cam.UnprojectPosition(e.GlobalPosition) - aimPt).LengthSquared();
                _visible.Add((0, d2, e.ShipId));
            }
        foreach (var (id, pos) in bases)
            if (!cam.IsPositionBehind(pos))
            {
                float d2 = (cam.UnprojectPosition(pos) - aimPt).LengthSquared();
                _visible.Add((1, d2, GameContent.BaseLockId(id)));
            }
        // Friendly bases (rank 2): every visible same-team base, same BaseLockId encoding as an enemy
        // base. A friendly base can't be locked/damaged (no lock arc — see _Draw), it's purely a
        // navigation/auto-dock destination, so it ranks above rocks but below hostile targets.
        if (_world.LocalTeam is byte lt)
            foreach (var (id, pos, team) in _world.Bases.AllVisible())
                if (team == lt && !cam.IsPositionBehind(pos))
                {
                    float d2 = (cam.UnprojectPosition(pos) - aimPt).LengthSquared();
                    _visible.Add((2, d2, GameContent.BaseLockId(id)));
                }
        // Friendly ships (rank 3): every visible teammate, EXCLUDING pods (symmetry with the enemy set
        // — a drifting pod isn't a useful target) but INCLUDING miners (fly out to escort a harvester).
        // Raw ship-id encoding, same as enemies. FriendlyShips() uses a separate scratch from `enemies`.
        foreach (var fr in _world.Ships.FriendlyShips())
            if (!fr.IsPod && !cam.IsPositionBehind(fr.GlobalPosition))
            {
                float d2 = (cam.UnprojectPosition(fr.GlobalPosition) - aimPt).LengthSquared();
                _visible.Add((3, d2, fr.ShipId));
            }
        foreach (var (id, node) in _world.Asteroids.InView())
        {
            if (_world.IsRockUnderConstruction(id))
                continue; // a rock being built into a base is no longer a Tab/lock target
            Vector3 pos = node.GlobalPosition;
            if (!cam.IsPositionBehind(pos))
            {
                float d2 = (cam.UnprojectPosition(pos) - aimPt).LengthSquared();
                _visible.Add((4, d2, GameContent.AsteroidFocusId(id)));
            }
        }
        _visible.Sort(static (a, b) => a.Rank != b.Rank ? a.Rank.CompareTo(b.Rank) : a.AimDist2.CompareTo(b.AimDist2));

        if (_visible.Count == 0)
        {
            _focused = null;
            return;
        }

        // Aim-priority: the nearest target in the earliest group. If that isn't already our focus,
        // lock it — this makes "point at something and press Tab" reliable. If we're already on it,
        // step outward to the next (wrapping past the last to none → nearest).
        ulong nearest = _visible[0].Id;
        if (_focused != nearest)
        {
            _focused = nearest;
            PlayRetargetCue();
            return;
        }
        int idx = VisibleIndexOf(nearest);
        _focused = idx + 1 < _visible.Count ? _visible[idx + 1].Id : (ulong?)null;
        if (_focused != null)
            PlayRetargetCue(); // stepped outward; wrapping past the last to "none" stays quiet
    }

    // Whether a focus id names something that can be targeted right now.
    private bool InSight(ulong f, List<RemoteShip> enemies, List<(ulong Id, Vector3 Pos)> bases)
    {
        if (GameContent.IsBaseLock(f))
        {
            // A focused base stays valid whether enemy (health-filtered Bases.LockableEnemy) OR
            // friendly (any visible same-team base — a navigation/dock destination), so a Tab-focused
            // friendly base isn't dropped and re-aimed at the nearest enemy each frame.
            ulong bid = GameContent.BaseIdOf(f);
            return ContainsBaseId(bases, bid) || ContainsFriendlyBaseId(bid);
        }
        if (GameContent.IsAsteroidFocus(f))
        {
            // A rock a constructor has claimed for a base is no longer a nav/lock target — drop
            // it the moment construction begins (it'll be consumed into a base shortly).
            ulong rid = GameContent.AsteroidIdOf(f);
            return !_world.IsRockUnderConstruction(rid) && ContainsRockId(_world.Asteroids.InView(), rid);
        }
        // A raw ship-id focus stays valid whether it's an ENEMY (combat) or a same-team FRIENDLY
        // (fly-to / follow) ship — else a focused teammate would be dropped and re-aimed at the
        // nearest enemy every frame. FriendlyShips() uses a separate scratch from `enemies`.
        return ContainsId(enemies, f) || IsFriendlyShipId(f);
    }

    // The keys that go straight to a kind of target. A key that finds nobody leaves the target alone.
    private void HandleTargetKeys(in HudSubject shooter, List<RemoteShip> enemies, List<(ulong Id, Vector3 Pos)> bases)
    {
        if (!InputGate.TargetInputFree)
            return;
        ulong current = _focused ?? 0;
        if (Input.IsActionJustPressed(InputNames.TargetClear))
            SetFocus(0);
        else if (Input.IsActionJustPressed(InputNames.TargetOrder))
            TargetMyOrder(enemies, bases);
        else if (Input.IsActionJustPressed(InputNames.TargetAttacker))
        {
            GatherContacts(shooter, enemies, bases);
            var seen = _net.Awareness;
            Take(TargetPicker.Attacker(_contacts, seen.WorstAttacker, seen.NextAttacker, current));
        }
        else if (Input.IsActionJustPressed(InputNames.TargetReticle))
        {
            GatherContacts(shooter, enemies, bases);
            Take(TargetPicker.UnderReticle(_contacts));
        }
        else
            foreach (var (action, family) in FamilyKeys)
                if (Input.IsActionJustPressed(action))
                {
                    GatherContacts(shooter, enemies, bases);
                    var step =
                        Input.IsActionPressed(InputNames.TargetNearest) ? TargetStep.Nearest
                        : Input.IsActionPressed(InputNames.TargetPrevious) ? TargetStep.Previous
                        : TargetStep.Next;
                    ulong id = TargetPicker.Pick(_contacts, family, step, current);
                    if (id == 0 && family is TargetFamily.EnemyBase or TargetFamily.FriendlyBase)
                        SeekBase(family == TargetFamily.FriendlyBase, step);
                    else
                        Take(id);
                    break;
                }

        void Take(ulong id)
        {
            if (id != 0)
                SetFocus(id);
        }
    }

    private void GatherContacts(HudSubject shooter, List<RemoteShip> enemies, List<(ulong Id, Vector3 Pos)> bases)
    {
        _contacts.Clear();
        foreach (var e in enemies)
            AddShip(e, friendly: false);
        foreach (var fr in _world.Ships.FriendlyShips())
            if (fr.ShipId != _world.Ships.RidingShipId) // a gunner's own ride
                AddShip(fr, friendly: true);
        foreach (var (id, pos) in bases)
            Add(GameContent.BaseLockId(id), false, ContactKind.Base, 0, pos);
        if (_world.LocalTeam is byte lt)
            foreach (var (id, pos, team) in _world.Bases.AllVisible())
                if (team == lt)
                    Add(GameContent.BaseLockId(id), true, ContactKind.Base, 0, pos);
        foreach (var (id, node) in _world.Asteroids.InView())
            if (!_world.IsRockUnderConstruction(id))
                Add(GameContent.AsteroidFocusId(id), false, ContactKind.Rock, 0, node.GlobalPosition);

        void AddShip(RemoteShip s, bool friendly)
        {
            var kind =
                s.IsPod ? ContactKind.Pod
                : s.IsMiner ? ContactKind.Miner
                : s.IsConstructor ? ContactKind.Constructor
                : ContactKind.Ship;
            byte roles = _defs.TryGetShipDef((byte)s.Class, out var def) ? def.Roles : (byte)0;
            Add(s.ShipId, friendly, kind, roles, s.GlobalPosition);
        }

        void Add(ulong id, bool friendly, ContactKind kind, byte roles, Vector3 pos) =>
            _contacts.Add(
                new TargetContact(
                    id,
                    friendly,
                    kind,
                    roles,
                    shooter.Origin.DistanceSquaredTo(pos),
                    (pos - shooter.Muzzle).Normalized().Dot(shooter.Fwd)
                )
            );
    }

    // No such base in this sector: put the NAV waypoint on the closest one the team knows of elsewhere, or on the
    // next one out when it is there already.
    private void SeekBase(bool friendly, TargetStep step)
    {
        _remoteBases.Clear();
        ulong current = 0;
        foreach (var (id, sector, team, alive, _) in _world.Bases.Known())
            if (alive && team == _world.LocalTeam == friendly && RouteTo(sector) is { } way)
            {
                _remoteBases.Add((id, way.Jumps));
                if (Waypoint == (true, sector, PlaceOf(id)))
                    current = id;
            }
        ulong found = TargetPicker.RemoteBase(_remoteBases, step, current);
        if (found == 0)
        {
            Note(friendly ? "NO FRIENDLY BASE KNOWN" : "NO ENEMY BASE KNOWN", DesignTokens.Warn);
            return;
        }
        foreach (var (id, sector, _, _, _) in _world.Bases.Known())
            if (id == found)
            {
                SetFocus(0); // autopilot prefers a focus to the waypoint
                SetWaypoint(sector, PlaceOf(id));
                Note(
                    $"NAV SET TO {BaseName(id)}  ·  {_world.SectorName(sector)}".ToUpperInvariant(),
                    DesignTokens.TeamAccent
                );
            }

        Vector3 PlaceOf(ulong id) => _world.Bases.Info(id)!.Value.Node.GlobalPosition;
    }

    private string BaseName(ulong id) =>
        _world.Bases.Info(id) is { } b && _defs.GetBaseDef(b.TypeId) is { } def ? def.Name : "";

    private (int Jumps, uint First)? RouteTo(uint sector) =>
        TargetPicker.Route(_world.Alephs.Links, _world.LocalSector, sector);

    // Keys that work with or without a ship.
    private void HandleHudKeys()
    {
        if (!InputGate.TargetInputFree)
            return;
        if (Input.IsActionJustPressed(InputNames.CycleLabels))
        {
            bool map = SectorOverview.Active;
            var next = (UserPrefs.LabelMode)(((int)Labels + 1) % 4);
            _labels[map ? 1 : 0] = next;
            UserPrefs.SetLabels(map, next);
            Note($"{(map ? "MAP LABELS" : "LABELS")}  {next.ToString().ToUpperInvariant()}", DesignTokens.TeamAccent);
        }
        if (Input.IsActionJustPressed(InputNames.DropOrder))
        {
            Note(_net.Order is null ? "NO ORDER" : "ORDER DROPPED", DesignTokens.Warn);
            _net.DropOrder();
        }
    }

    // Whether the label mode leaves a ship its marker and name. Our target, our order's target and whoever is
    // hitting us always keep theirs.
    public static bool Marks(RemoteShip ship) => _instance?.Marked(ship) ?? true;

    private bool Marked(RemoteShip s) =>
        Labels switch
        {
            UserPrefs.LabelMode.None => false,
            UserPrefs.LabelMode.Target => s.Team != _world.LocalTeam,
            _ => true,
        }
        || s.ShipId == _focused
        || (_net.Order is { TargetKind: PilotOrderMessage.KindShip } order && order.TargetId == s.ShipId)
        || _net.SinceHitBy(s.ShipId) < HitMarkSec;

    // An order is over when its base has fallen, when we are where it sent us, or with the match. (One about a ship
    // ends with that ship: FrameApplier.)
    private void EndFinishedOrder()
    {
        if (_net.Order is not { } order)
            return;
        bool there = _world.Ships.LocalShip is not null && _world.LocalSector == order.Sector;
        bool done = order.TargetKind switch
        {
            PilotOrderMessage.KindBase => _world.Bases.Info(order.TargetId) is { HealthFrac: <= 0f },
            PilotOrderMessage.KindPoint => there
                && ReachedWaypoint(_world.Ships.LocalShip!.GlobalPosition, ShipMath.ToGodot(order.Pos)),
            PilotOrderMessage.KindSector => there,
            _ => false,
        };
        if (done || _world.Phase != MatchPhase.Active)
            _net.DropOrder();
    }

    // Where our order's target is, as far as we know. A place in the order itself is the commander's word, but the
    // one of a base or rock only counts once the team has found it.
    private (uint Sector, Vector3 Pos)? OrderPlace(in PilotOrderMessage order)
    {
        ulong id = order.TargetId;
        switch (order.TargetKind)
        {
            case PilotOrderMessage.KindShip:
                if (_world.Ships.FriendlyShipById(id) is { } mate) // in any sector
                    return (SectorView.SectorOf(mate), mate.GlobalPosition);
                foreach (var e in _world.Ships.EnemyShips())
                    if (e.ShipId == id)
                        return (_world.ViewSector, e.GlobalPosition);
                return null;
            case PilotOrderMessage.KindBase when _world.Bases.Info(id) is null:
            case PilotOrderMessage.KindRock when _world.Asteroids.GetAsteroid(id) is null:
                return null;
            default:
                return (order.Sector, ShipMath.ToGodot(order.Pos));
        }
    }

    // Our order, at the bottom of the view until it is done, withdrawn or dropped: what it is, and how far.
    private void DrawOrder(Vector2 view)
    {
        if (_net.Order is not { } order || _world.Ships.LocalShip is not { } ship)
            return;
        string far = "OUT OF SIGHT";
        if (OrderPlace(order) is { } place)
        {
            far = _world.SectorName(place.Sector).ToUpperInvariant();
            if (place.Sector == _world.LocalSector)
                far += $"  ·  {ship.GlobalPosition.DistanceTo(place.Pos):0} u";
            else if (RouteTo(place.Sector) is { } way)
                far += way.Jumps == 1 ? "  ·  1 JUMP" : $"  ·  {way.Jumps} JUMPS";
        }
        // Over the F3 map's hint line.
        var at = new Vector2(view.X * 0.5f, view.Y - (SectorOverview.Active ? 62f : 24f));
        _mk.OrderLine(at, order.Text, far);
    }

    // Focus what our order is about. A place, or a base or rock that is out of sight, becomes the NAV waypoint
    // instead; a ship we can't see is nowhere we know of.
    private void TargetMyOrder(List<RemoteShip> enemies, List<(ulong Id, Vector3 Pos)> bases)
    {
        if (_net.Order is not { } order)
        {
            Note("NO ORDER", DesignTokens.Warn);
            return;
        }
        ulong id = order.TargetKind switch
        {
            PilotOrderMessage.KindShip => order.TargetId,
            PilotOrderMessage.KindBase => GameContent.BaseLockId(order.TargetId),
            PilotOrderMessage.KindRock => GameContent.AsteroidFocusId(order.TargetId),
            _ => 0,
        };
        if (id != 0 && InSight(id, enemies, bases))
            SetFocus(id);
        else if (order.TargetKind == PilotOrderMessage.KindShip || OrderPlace(order) is not { } place)
            Note("ORDER TARGET OUT OF SIGHT", DesignTokens.Warn);
        else
        {
            SetFocus(0); // autopilot prefers a focus to the waypoint
            SetWaypoint(place.Sector, place.Pos);
            Note("NAV SET TO YOUR ORDER", DesignTokens.TeamAccent);
        }
    }

    private void Note(string text, Color color)
    {
        _note = text;
        _noteColor = color;
        _noteUntil = Now + ApToastSec;
    }

    private void DrawNote(Vector2 view)
    {
        if (Now < _noteUntil)
            _mk.CenterBanner(view, 0.76f, _note, 13, new Color(_noteColor, (float)((_noteUntil - Now) / ApToastSec)));
    }

    // Index of a ShipId within the aim-distance-sorted _visible list, or -1.
    private int VisibleIndexOf(ulong id)
    {
        for (int i = 0; i < _visible.Count; i++)
            if (_visible[i].Id == id)
                return i;
        return -1;
    }

    private static bool ContainsId(List<RemoteShip> enemies, ulong id)
    {
        foreach (var e in enemies)
            if (e.ShipId == id)
                return true;
        return false;
    }

    private static bool ContainsBaseId(List<(ulong Id, Vector3 Pos)> bases, ulong baseId)
    {
        foreach (var (id, _) in bases)
            if (id == baseId)
                return true;
        return false;
    }

    // Whether `baseId` names a visible FRIENDLY base (same team as the local ship). Used to keep a
    // Tab-focused friendly base (a dock/navigation destination) valid across frames — Bases.LockableEnemy
    // only carries hostile bases, so friendly focus must be revalidated against Bases.AllVisible + team.
    private bool ContainsFriendlyBaseId(ulong baseId)
    {
        if (_world.LocalTeam is not byte lt)
            return false;
        foreach (var (id, _, team) in _world.Bases.AllVisible())
            if (id == baseId && team == lt)
                return true;
        return false;
    }

    // Whether `id` names a visible FRIENDLY (same-team) ship. Used both to keep a focused teammate valid across
    // frames and to strip a friendly focus from the missile-lock wire slot. Pods count: Tab skips them, but they
    // have a target key of their own.
    private bool IsFriendlyShipId(ulong id)
    {
        foreach (var fr in _world.Ships.FriendlyShips())
            if (fr.ShipId == id)
                return true;
        return false;
    }

    private static bool ContainsRockId(List<(ulong Id, Node3D Node)> rocks, ulong rockId)
    {
        foreach (var (id, _) in rocks)
            if (id == rockId)
                return true;
        return false;
    }

    // Whether the local ship ACTUALLY mounts a CanDamageBase missile weapon (D3, loadout-aware:
    // a rack emptied in the hangar removes the capability) — the gate on offering the enemy
    // base as a Tab-cycle lock target. Pods carry no weapons. Mirrors Hud.cs's local-missile-def
    // resolution (WeaponDef? via DefRegistry.MissileMount), which picks the ship's first
    // effective Missile-kind slot the same way the server's ship-aware MissileMountFor does.
    // Shared with the TargetPane's base LOCK row.
    internal static bool HasSiegeCapability(DefRegistry defs, PredictionController local) =>
        !local.IsPod && defs.MissileMount((byte)local.Class, local.LoadoutIds) is { CanDamageBase: true };

    // The enemy closest to the shooter, or null if there are none. Used to pick a
    // fresh focus when the current target dies — nearest is the most useful next threat.
    private static ulong? NearestEnemy(List<RemoteShip> enemies, Vector3 p)
    {
        if (enemies.Count == 0)
            return null;
        ulong? best = null;
        float bestSq = float.MaxValue;
        foreach (var e in enemies)
        {
            float dSq = (e.GlobalPosition - p).LengthSquared();
            if (dSq < bestSq)
            {
                bestSq = dSq;
                best = e.ShipId;
            }
        }
        return best;
    }

    // Drive the missile HUD's audio + threat tracking each frame (the visuals are drawn in _Draw
    // from the state cached here). Two channels: the lock tone on the rising edge into a full
    // lock (LocalLockState bit7), and the incoming-missile warning when any live missile is homing
    // on the local ship — the nearest one's world position feeds the off-screen threat arrow.
    private void UpdateMissileHud(double delta)
    {
        var local = _world.Ships.LocalShip;

        // Lock tone: fire once when the server confirms a full lock (bit7). Resets naturally when
        // the lock drops (progress zeroed server-side), re-arming the tone for the next lock.
        bool locked = local != null && (_net.LocalLockState & 0x80) != 0;
        if (locked && !_wasLocked)
            SfxManager.Instance?.PlayUi(SfxManager.SfxId.MissileLock);
        _wasLocked = locked;

        // Incoming warning: the nearest live missile whose target is our ship. Missile rows carry
        // last-snapshot positions (good enough for a threat-direction arrow); AOI streams any
        // missile aimed at us at every range, so this catches a seeker the moment it launches.
        _inbound = null;
        if (local != null)
        {
            ulong myId = local.ShipId;
            Vector3 me = local.GlobalPosition;
            float bestSq = float.MaxValue;
            foreach (var m in _net.MissileRows.Values)
                if (m.TargetShipId == myId)
                {
                    Vector3 p = new(m.PosX, m.PosY, m.PosZ);
                    float d2 = (p - me).LengthSquared();
                    if (d2 < bestSq)
                    {
                        bestSq = d2;
                        _inbound = p;
                    }
                }
        }

        // Warning tone: re-fires on a cooldown while any missile stays inbound; cleared to fire
        // immediately when a fresh threat appears after a lull.
        if (_warnCd > 0)
            _warnCd -= delta;
        if (_inbound.HasValue)
        {
            if (_warnCd <= 0)
            {
                SfxManager.Instance?.PlayUi(SfxManager.SfxId.MissileWarning);
                _warnCd = 3.0;
            }
        }
        else
        {
            _warnCd = 0;
        }

        // Being-locked warning: the server raises LocalThreatLock on us while an enemy is locking
        // (1) or has locked (2). Play the alarm on the rising edge into a full lock (a fresh 2), then
        // re-fire on a cooldown while the lock holds. State drops to 0 the tick the lock breaks.
        _threat = local != null ? _net.LocalThreatLock : (byte)0;
        if (_lockWarnCd > 0)
            _lockWarnCd -= delta;
        if (_threat >= 2)
        {
            if (_prevThreat < 2 || _lockWarnCd <= 0)
            {
                SfxManager.Instance?.PlayUi(SfxManager.SfxId.LockWarning);
                _lockWarnCd = 3.0;
            }
        }
        else
        {
            _lockWarnCd = 0;
        }
        _prevThreat = _threat;

        // Landed on a carrier: the ship flies on, so this is all that tells its pilot about the refit.
        bool landed = _net.SinceLanding < ApToastSec;
        if (landed && !_landed)
        {
            Note("REPAIRED AND REARMED", DesignTokens.Data);
            SfxManager.Instance?.PlayCockpit(SfxManager.SfxId.Dock);
        }
        _landed = landed;

        // Autopilot engaged/disengaged edges: on the falling edge start the disengage toast. The flag
        // is server-authoritative (WorldRenderer syncs it from ShipFlagAutopilot), so this fires for a
        // server-initiated disengage (arrival / target loss / override) as well as a voluntary one.
        bool apEngaged = ShipController.ApEngagedLocal;
        if (_apPrevEngaged && !apEngaged && ShipController.RipcordLeft == 0) // a ripcord takes over from it
            _apToastUntil = Time.GetTicksMsec() / 1000.0 + ApToastSec;
        _apPrevEngaged = apEngaged;
    }

    public override void _Draw()
    {
        var t0 = PerfBuckets.Now();
        // Use the viewport rect (what UnprojectPosition is relative to) rather than this
        // Control's own Size: a code-created Control under a CanvasLayer doesn't reliably
        // resolve its rect to the viewport, which would misplace the edge-clamped arrows.
        Vector2 view = GetViewportRect().Size;

        // Who is shooting (a pilot's hull, a crew gunner's station, or nobody) — resolved once here and
        // carried through every pass that needs a firing line or a point to measure ranges from.
        HudSubject? shooter = ResolveShooter();
        Vector3? rangeFrom = shooter is { } s0 ? s0.Origin : null;

        var (focusedBasePos, focusedBaseTeam, focusedBaseEnemy) = ResolveFocusedBase();

        // Bases first (drawn under the ships), then the focused base/asteroid bright treatment,
        // then the ambient rock-class labels — all reproject through Cam so they draw in every
        // state (hangar, F3, in flight), before the local-ship gate below.
        DrawBasesPass(view, focusedBasePos);
        DrawFocusedBaseAndAsteroid(view, focusedBasePos, focusedBaseTeam, focusedBaseEnemy, rangeFrom);
        DrawRockLabelsPass(view);

        // Reprojects through the F3 cam too, so it shows on both.
        DrawWaypoint(view);

        DrawAlephsPass(view);
        DrawProbesPass(view);
        DrawMinefieldsPass(view);
        DrawSalvagePass(view);

        // Fog last-known ghost contacts (HUD glyph only, never a 3D mesh) + the brief "CONTACT LOST"
        // note when one just faded. Drawn before the local-ship gate so they still read pre-spawn /
        // in the F3 overview (which reprojects through Cam like everything else here).
        DrawGhosts(view);
        DrawContactLost(view);

        // The ship glyphs, brackets, and focus tags below reproject through Cam and need no own ship,
        // so they draw in EVERY state (hangar, F3, in flight); that's why a miner or teammate shows on
        // the F3 map and in the pre-launch peek, matching the in-flight HUD.
        var (focusedFriendly, focusedShip) = DrawShipsPass(view);

        DrawFocusTagsPass(view, focusedShip, focusedFriendly, rangeFrom);

        // The firing-line reticule (aim reticle + lead crosshair) is meaningless in the F3 orbit view or while
        // looking away from the nose, and impossible with nothing to shoot with — skip it there and pre-launch.
        // A crew GUNNER has a shooter without a hull, so this is gated on the resolved shooter, not on the own ship.
        if (!SectorOverview.Active && !CameraRig.LookingAway && shooter is { } sh)
            DrawFiringSolution(view, sh, focusedShip);

        // The missile / autopilot readouts are OWN-HULL state: a gunner carries no launcher, is never
        // locked as a ship and never flies an autopilot, so these stay pilot-only.
        if (_world.Ships.LocalShip != null && !SectorOverview.Active)
        {
            DrawIncomingWarning(view);
            DrawLockWarning(view);
            if (!RipcordStatusShown)
                DrawAutopilotStatus(view);
        }
        // Shown over the F3 map as well: a right-click there is one of the ways to start it.
        if (_world.Ships.LocalShip != null)
        {
            DrawRipcordStatus(view);
            DrawCarrierStatus(view);
        }

        // Pickup feedback, drawn last so the banner sits over every marker. Not gated on the own ship:
        // the gone frame can land the same tick the collector dies, and a toast that vanished mid-fade
        // would read as a bug.
        DrawSalvageToast(view);
        DrawNote(view);
        DrawOrder(view);
        PerfBuckets.Add(PerfBuckets.MkDraw, t0);
    }

    // The focused base's world position, or null if focus isn't a base right now. Resolved via
    // Bases.AllVisible() (ANY team, carries id + team) rather than Bases.LockableEnemy() so a
    // FRIENDLY base focused for navigation (an autopilot dock destination) also draws its bracket.
    // Used both to skip it in the dim pass below (it gets the bright focused treatment instead) and
    // to draw the marker/lock arc against the same position. The lock arc is enemy-only (below).
    private (Vector3? pos, byte team, bool enemy) ResolveFocusedBase()
    {
        Vector3? focusedBasePos = null;
        byte focusedBaseTeam = 1;
        bool focusedBaseEnemy = false;
        if (_focused is ulong bf && GameContent.IsBaseLock(bf))
        {
            ulong baseId = GameContent.BaseIdOf(bf);
            foreach (var (id, pos, team) in _world.Bases.AllVisible())
                if (id == baseId)
                {
                    focusedBasePos = pos;
                    focusedBaseTeam = team;
                    focusedBaseEnemy = _world.LocalTeam is byte lt && team != lt;
                    break;
                }
        }
        return (focusedBasePos, focusedBaseTeam, focusedBaseEnemy);
    }

    // Bases first (drawn under the ships). Bases + their damage bars are drawn even when
    // the local ship is gone (pre-spawn / death overview) so a base under attack still reads.
    // The focused base is skipped here — it's drawn bright/bracketed below instead.
    private void DrawBasesPass(Vector2 view, Vector3? focusedBasePos)
    {
        ulong orderBase = _net.Order is { TargetKind: PilotOrderMessage.KindBase } order ? order.TargetId : 0;
        bool none = Labels == UserPrefs.LabelMode.None;
        foreach (var (pos, team, dead, id) in _world.Bases.Visible())
            if (none && id != orderBase)
                continue;
            else if (focusedBasePos is Vector3 fbp && pos == fbp)
            {
                /* focused base: skip the dim pass; drawn bright/bracketed below */
            }
            else if (dead)
                // Fog stale memory: a destroyed base still remembered on the team map draws as a
                // dim hollow marker (no health bar — Bases.VisibleHealth() skips it) so it reads as
                // wreckage, not a live station.
                _mk.StaleBase(Cam, view, pos, TeamColor(team));
            else
                _mk.Entity(
                    Cam,
                    view,
                    pos,
                    Kind.Base,
                    TeamColor(team),
                    focused: false,
                    friendly: true,
                    label: Labels == UserPrefs.LabelMode.All ? BaseName(id) : "",
                    hideOffScreen: Labels == UserPrefs.LabelMode.Target && team == _world.LocalTeam
                );
        if (!none)
            foreach (var (pos, frac, shield) in _world.Bases.VisibleHealth())
                _mk.BaseHealthBar(Cam, view, pos, frac, shield);
    }

    // The focused base itself: same bright bracket + TARGET tag treatment as a focused ship, in
    // a shade of its team color. No lead indicator — a base is a static target. The missile
    // lock-progress arc draws ONLY when the local hull can actually siege the base (mounts a
    // CanDamageBase weapon); a non-siege hull still focuses it for navigation, just without a
    // lock arc it can't fill.
    //
    // The focused asteroid: a neutral-chrome bracket + range tag, resolved from the in-view rock
    // set. Never a lock arc or lead circle — a rock is a pure navigation target. Drawn here (with
    // the bases, before the local-ship gate) so it also reprojects onto the F3 map.
    private void DrawFocusedBaseAndAsteroid(
        Vector2 view,
        Vector3? focusedBasePos,
        byte focusedBaseTeam,
        bool focusedBaseEnemy,
        Vector3? rangeFrom
    )
    {
        if (focusedBasePos is Vector3 fp)
        {
            _mk.Entity(Cam, view, fp, Kind.Base, FocusTint(focusedBaseTeam), focused: true, friendly: false);
            DrawFocusTag(view, fp, FocusTint(focusedBaseTeam), rangeFrom);
            // Lock arc ONLY for an enemy base the local hull can actually siege — never for a friendly
            // base (a dock destination), which focuses for navigation but can't be locked/damaged.
            if (focusedBaseEnemy && _world.Ships.LocalShip is { } ls && HasSiegeCapability(_defs, ls))
                DrawLockArc(fp, focusedBaseTeam);
        }

        if (_focused is ulong rf && GameContent.IsAsteroidFocus(rf))
        {
            ulong rockId = GameContent.AsteroidIdOf(rf);
            foreach (var (id, node) in _world.Asteroids.InView())
                if (id == rockId)
                {
                    Vector3 rp = node.GlobalPosition;
                    _mk.Entity(Cam, view, rp, Kind.Asteroid, AsteroidFocusColor, focused: true, friendly: false);
                    DrawFocusTag(view, rp, AsteroidFocusColor, rangeFrom);
                    DrawRockDetail(view, rp, rockId);
                    break;
                }
        }
    }

    // Asteroid type labels: a dim mono caption (class name + He3 ore readout) at each rock so you
    // can read what's out there without focusing it. Two modes, same RockLabel text:
    //   • Labels at Default — anchored to your ship: only the nearest 3 rocks you're flying close to (surface
    //     distance under clamp(3·radius, 80, 400)), so a dense field never floods the cockpit HUD.
    //   • Labels at All (the F3 map's own default) — anchored to the CAMERA: the whole sector's He3 + special
    //     rocks up to a cap, so the map reads rock types like the in-ship view (and works pre-launch,
    //     where there's no own ship).
    // The focused rock is skipped (it shows its detail via DrawRockDetail); fog gating is free
    // (undiscovered rocks never reach the client).
    private void DrawRockLabelsPass(Vector2 view)
    {
        Camera3D rockCam = Cam;
        bool every = Labels == UserPrefs.LabelMode.All;
        PredictionController? rockAnchorShip = _world.Ships.LocalShip;
        if (every || (Labels == UserPrefs.LabelMode.Default && rockAnchorShip != null))
        {
            const int MaxRockLabels = 14; // cap total captions so a huge field never floods
            ulong focusedRockId =
                _focused is ulong rfl && GameContent.IsAsteroidFocus(rfl) ? GameContent.AsteroidIdOf(rfl) : 0UL;
            Vector3 anchor = every ? rockCam.GlobalPosition : rockAnchorShip!.GlobalPosition;
            _nearRocks.Clear();
            foreach (var (id, node) in _world.Asteroids.InView())
            {
                if (id == focusedRockId || _world.Asteroids.GetAsteroid(id) is not { } rock)
                    continue;
                // Only the valuable classes (He3/U/Si/C) earn a caption — common Regolith rocks are
                // the overwhelming majority and reading "Regolith" on every one is pure clutter, so
                // they're left unlabeled in both the in-flight HUD and the F3 overview.
                if (!IsSpecialRock(rock.RockClass))
                    continue;
                Vector3 rp = node.GlobalPosition;
                float surfDist = (anchor - rp).Length() - rock.CurrentRadius;
                if (every || surfDist < Mathf.Clamp(3f * rock.CurrentRadius, 80f, 400f))
                    _nearRocks.Add((surfDist, id, rp));
            }
            _nearRocks.Sort(static (a, b) => a.Dist.CompareTo(b.Dist));
            int shown = 0,
                cap = every ? MaxRockLabels : 3;
            foreach (var (_, id, rp) in _nearRocks)
            {
                if (shown >= cap)
                    break;
                if (rockCam.IsPositionBehind(rp) || _world.Asteroids.GetAsteroid(id) is not { } rock)
                    continue;
                Vector2 sp = rockCam.UnprojectPosition(rp);
                if (!new Rect2(Vector2.Zero, view).HasPoint(sp))
                    continue;
                const float labelDy = MarkerDraw.GlyphSize + 12f;
                float w = _mk.CenteredText(sp, labelDy, RockLabel(rock), 10, DesignTokens.Text2);
                // Special rocks (He3/U/Si/C) get a distinctive material-tinted glyph just left of the
                // label so the valuable classes read at a glance; commons draw text only.
                if (IsSpecialRock(rock.RockClass))
                {
                    const float rg = 5.5f;
                    _mk.RockGlyph(
                        sp + new Vector2(-w * 0.5f - rg - 4f, labelDy - 3f),
                        rock.RockClass,
                        rg,
                        MarkerDraw.RockGlyphColor(rock.RockClass)
                    );
                }
                shown++;
            }
        }
    }

    // Warp gates: neutral landmarks shown like friendly markers (subtle on-screen glyph,
    // edge arrow off-screen) so the way to the nearest aleph always reads. Labelled with the
    // destination sector name so the gate reads as "goes to X" at a glance.
    // Label with the destination sector's name (SectorName returns "" for an unknown/nameless
    // sector, which DrawEntity's label.Length gate then suppresses). Do NOT special-case dest==0:
    // sector id 0 is a real sector (the stock map's home hub), not a "no destination" sentinel.
    private void DrawAlephsPass(Vector2 view)
    {
        if (Labels == UserPrefs.LabelMode.None)
            return;
        uint? nav = NavGate;
        foreach (var (pos, dest, blastIn) in _world.Alephs.Visible())
        {
            string label = Labels == UserPrefs.LabelMode.Target ? "" : _world.SectorName(dest);
            if (dest == nav)
                label = label.Length == 0 ? "NAV" : $"NAV · {label}";
            if (blastIn >= 0)
                label = $"{label}  BLAST {blastIn}".TrimStart(); // a resonator is in it: stay clear
            _mk.Entity(Cam, view, pos, Kind.Aleph, AlephColor, focused: false, friendly: true, label: label);
        }
    }

    // Recon probes: a subtle team-tinted beacon glyph, drawn like the neutral gate markers
    // (friendly: true = quiet glyph). The streamed set is already fog-filtered (own team +
    // radar-detected enemy). In flight, a friendly probe beyond ProbeEdgeMarkerRange drops its
    // off-screen edge marker so your own distant probes don't crowd the screen edges — but it
    // still draws when it's actually on screen. Enemy probes are never suppressed. In the F3
    // overview the edge-declutter is switched off entirely: the map should show every probe,
    // matching how alephs/ghosts fully render there.
    private void DrawProbesPass(Vector2 view)
    {
        if (Labels == UserPrefs.LabelMode.None)
            return;
        PredictionController? probeRef = _world.Ships.LocalShip;
        foreach (var probe in _world.Probes.Visible())
        {
            var (pos, team) = (probe.GlobalPosition, probe.Team);
            bool friendlyProbe = probeRef != null && team == probeRef.Team;
            if (friendlyProbe && Labels == UserPrefs.LabelMode.Target)
                continue;
            bool beyondRange =
                probeRef != null
                && pos.DistanceSquaredTo(probeRef.GlobalPosition) > ProbeEdgeMarkerRange * ProbeEdgeMarkerRange;
            _mk.Entity(
                Cam,
                view,
                pos,
                Kind.Probe,
                TeamColor(team),
                focused: false,
                friendly: true,
                hideOffScreen: friendlyProbe && beyondRange && !SectorOverview.Active
            );
            if (friendlyProbe && probe.RipcordEnergy > 0f)
                DrawRipcordCharge(probe, pos, probeRef!, view);
        }
    }

    // A ripcord probe's energy under its glyph, amber while it can't take the hull we fly.
    private void DrawRipcordCharge(ProbeView probe, Vector3 pos, PredictionController ship, Vector2 view)
    {
        if (Cam.IsPositionBehind(pos))
            return;
        Vector2 at = Cam.UnprojectPosition(pos);
        if (!new Rect2(Vector2.Zero, view).HasPoint(at))
            return;
        bool ready = _defs.TryGetShipDef((byte)ship.Class, out var hull) && probe.RipcordReady(hull.RipcordCost);
        string text = $"RIPCORD {probe.RipcordCharge}%";
        _mk.CenteredText(at, MarkerDraw.GlyphSize + 12f, text, 10, ready ? DesignTokens.Text2 : DesignTokens.Warn);
    }

    // Deployed minefields: a hazard-burst glyph over any visible field (own always; enemy once
    // radar/LOS-revealed — the feed is already fog-filtered). In-view only: hideOffScreen draws
    // the glyph solely when the field projects on-screen and suppresses the off-screen edge
    // arrow, so a field off to the side or behind never clutters. friendly: true = quiet glyph.
    private void DrawMinefieldsPass(Vector2 view)
    {
        if (Labels == UserPrefs.LabelMode.None)
            return;
        foreach (var (pos, team) in _world.Minefields.VisibleMinefields())
            _mk.Entity(Cam, view, pos, Kind.Mine, TeamColor(team), focused: false, friendly: true, hideOffScreen: true);
    }

    // Dropped salvage: a quiet crate glyph over every visible item (the stream is already anchor-sector
    // and fog scoped, so whatever the renderer holds is exactly what the pilot may see), plus item-name
    // captions on a few of them. In-view only (hideOffScreen) — a wreck can scatter a dozen pieces and
    // edge arrows for all of them would ring the viewport. Colour is the Ok status token for EVERY
    // item, regardless of whose wreck it came from: salvage is a reward, not a contact, and tinting it
    // by the dead ship's team would read as a live enemy marker.
    //
    // Captions use the rock-label idiom: with labels at Default the nearest few items within SalvageLabelRange
    // of the local ship (or the camera pre-launch); at All every item up to a cap, so the map reads what is lying
    // around the sector. At Target the items beyond that range go unmarked. Both sort a reused scratch — no per-frame allocation.
    private void DrawSalvagePass(Vector2 view)
    {
        const int MaxSalvageLabels = 14; // so a heavy wreck field never floods the view
        const int NearSalvageLabels = 3; // only what you could actually turn toward
        var labels = Labels;
        if (labels == UserPrefs.LabelMode.None)
            return;

        var items = _world.Salvage.Visible(); // shared scratch — consumed before anything else calls it
        if (items.Count == 0)
            return;

        Camera3D cam = Cam;
        bool every = labels == UserPrefs.LabelMode.All;
        PredictionController? anchorShip = _world.Ships.LocalShip;
        Vector3 anchor = !SectorOverview.Active && anchorShip != null ? anchorShip.GlobalPosition : cam.GlobalPosition;

        _nearSalvage.Clear();
        foreach (var (pos, _, label) in items)
        {
            float dist = (anchor - pos).Length();
            if (labels == UserPrefs.LabelMode.Target && dist > SalvageLabelRange)
                continue;
            _mk.Entity(cam, view, pos, Kind.Salvage, DesignTokens.Ok, focused: false, friendly: true, hideOffScreen: true);
            if (every || (labels == UserPrefs.LabelMode.Default && dist <= SalvageLabelRange))
                _nearSalvage.Add((dist, pos, label));
        }

        _nearSalvage.Sort(static (a, b) => a.Dist.CompareTo(b.Dist));
        int shown = 0,
            cap = every ? MaxSalvageLabels : NearSalvageLabels;
        foreach (var (_, pos, label) in _nearSalvage)
        {
            if (shown >= cap)
                break;
            if (label.Length == 0 || cam.IsPositionBehind(pos))
                continue;
            Vector2 sp = cam.UnprojectPosition(pos);
            if (!new Rect2(Vector2.Zero, view).HasPoint(sp))
                continue;
            _mk.CenteredText(sp, MarkerDraw.GlyphSize + 12f, label, 10, DesignTokens.Text2);
            shown++;
        }
    }

    // "SALVAGED <ITEM>" under the autopilot banner's slot, fading over SalvageToastSec in the Ok status
    // token (a collection is a gain, not chrome or a threat). Suppressed on the post-match scoreboard,
    // which owns the screen once the match is decided. A rejected pickup gets no banner and no chime —
    // the ricochet plus the server's system-chat line already say it.
    private void DrawSalvageToast(Vector2 view)
    {
        if (_salvageToastText.Length == 0 || Scoreboard.PostMatchActive)
            return;
        double now = Time.GetTicksMsec() / 1000.0;
        if (now >= _salvageToastUntil)
            return;
        float alpha = Mathf.Clamp((float)((_salvageToastUntil - now) / SalvageToastSec), 0f, 1f);
        _mk.CenterBanner(view, 0.72f, $"SALVAGED  {_salvageToastText}", 14, new Color(DesignTokens.Ok, alpha));
    }

    // Friendly ships: a subtle team glyph, or — when Tab-focused — the same bright focus bracket as
    // an enemy (in a shade of the team color), so a focused teammate reads distinctly. A focused
    // friendly draws with friendly:false so DrawEntity paints the bracket; the lock arc is added
    // enemy-only below.
    private (RemoteShip? focusedFriendly, RemoteShip? focusedShip) DrawShipsPass(Vector2 view)
    {
        // With labels at All (the F3 map's own default) every contact gets a text type caption ("Miner",
        // "Shipyard Constructor", the hull name) so roles read at a glance — the shared miner/constructor
        // glyphs are ambiguous at map scale. The flight HUD's default stays uncluttered: only the focused
        // ship is tagged there, via DrawFocusTagsPass.
        bool named = Labels == UserPrefs.LabelMode.All;

        // Distance-cap anchor: the local ship while flying, else the active camera (pre-launch / F3
        // orbit). Squared distance to this point ranks which contacts survive the cap (nearest kept).
        // The cap applies to the flight HUD only — F3 (commander full-picture) and the --marker-cap=0
        // A/B knob stay uncapped. focusedShip / focusedFriendly are still resolved from the FULL lists
        // below so a beyond-cap focused target keeps its focus tag + firing solution, and the focused
        // ship is always drawn even past the cap. Tab targeting is untouched — this is draw-only.
        Vector3 anchor = _world.Ships.LocalShip?.GlobalPosition ?? Cam.GlobalPosition;
        int cap = ShipController.MarkerCap;
        bool capped = !SectorOverview.Active && cap != 0;
        int enemyCap = cap > 0 ? cap : MaxEnemyMarkers;
        int friendlyCap = cap > 0 ? cap * 3 / 4 : MaxFriendlyMarkers;

        // ---- Friendly ships ----
        RemoteShip? focusedFriendly = null;
        _shipSort.Clear();
        foreach (var fr in _world.Ships.FriendlyShips())
        {
            if (_focused is ulong ff && ff == fr.ShipId)
                focusedFriendly = fr;
            if (capped)
                _shipSort.Add(((fr.GlobalPosition - anchor).LengthSquared(), fr));
            else
                DrawFriendlyShip(view, named, fr);
        }
        if (capped)
            DrawNearestCapped(view, named, friendlyCap, focusedFriendly, friendly: true);

        // ---- Enemy ships ---- (already fog-filtered by EnemyShips(), so the cap can only hide, not leak)
        RemoteShip? focusedShip = null;
        _shipSort.Clear();
        foreach (var e in _world.Ships.EnemyShips())
        {
            if (_focused is ulong f && f == e.ShipId)
                focusedShip = e;
            if (capped)
                _shipSort.Add(((e.GlobalPosition - anchor).LengthSquared(), e));
            else
                DrawEnemyShip(view, named, e);
        }
        if (capped)
            DrawNearestCapped(view, named, enemyCap, focusedShip, friendly: false);

        return (focusedFriendly, focusedShip);
    }

    // Draw the nearest `limit` ships from the pre-filled _shipSort (squared distance, nearest-first),
    // plus the focused/locked target if it fell beyond the cap (exemption). One pass over the shared
    // scratch; `friendly` picks the friendly vs enemy per-ship draw. Called only in the capped path.
    private void DrawNearestCapped(Vector2 view, bool named, int limit, RemoteShip? focusedExempt, bool friendly)
    {
        _shipSort.Sort(static (a, b) => a.D2.CompareTo(b.D2));
        int n = Mathf.Min(limit, _shipSort.Count);
        bool focusDrawn = false;
        for (int i = 0; i < n; i++)
        {
            RemoteShip s = _shipSort[i].S;
            if (friendly)
                DrawFriendlyShip(view, named, s);
            else
                DrawEnemyShip(view, named, s);
            focusDrawn |= ReferenceEquals(s, focusedExempt);
        }
        // Exemption: the focused/locked target always draws, even past the cap, so its bracket/tag/lock
        // arc never vanishes just because it's the (N+1)th-nearest contact.
        if (focusedExempt != null && !focusDrawn)
        {
            if (friendly)
                DrawFriendlyShip(view, named, focusedExempt);
            else
                DrawEnemyShip(view, named, focusedExempt);
        }
    }

    // Draw one friendly ship's marker (subtle team glyph, or the bright focus bracket when Tab-focused).
    // `named` adds a type caption under each non-focused contact (the focused one is tagged by
    // DrawFocusTagsPass — skip it here so it isn't double-labelled).
    private void DrawFriendlyShip(Vector2 view, bool named, RemoteShip fr)
    {
        if (!Marked(fr))
            return;
        bool focused = _focused is ulong ff && ff == fr.ShipId;
        Color color = focused ? FocusTint(fr.Team) : TeamColor(fr.Team);
        _mk.Entity(Cam, view, fr.GlobalPosition, KindOf(fr), color, focused, friendly: !focused, GlyphOf(fr));
        if (named && !focused)
            _mk.TypeLabel(Cam, view, fr.GlobalPosition, ShipTypeLabel(fr), TeamColor(fr.Team));
    }

    // Draw one enemy ship's marker (bracket reticle + class glyph, brighter when Tab-focused). Same
    // type-caption rule as the friendly draw above. One that is hitting us flashes with its hits and shows its type.
    private void DrawEnemyShip(Vector2 view, bool named, RemoteShip e)
    {
        if (!Marked(e))
            return;
        bool focused = _focused is ulong f && f == e.ShipId;
        double sinceHit = _net.SinceHitBy(e.ShipId);
        Color color = focused ? FocusTint(e.Team) : TeamColor(e.Team);
        if (sinceHit < HitFlashSec)
            color = color.Lightened(0.75f);
        _mk.Entity(Cam, view, e.GlobalPosition, KindOf(e), color, focused, friendly: false, GlyphOf(e));
        if ((named || sinceHit < HitMarkSec) && !focused)
            _mk.TypeLabel(Cam, view, e.GlobalPosition, ShipTypeLabel(e), TeamColor(e.Team));
    }

    // The human-readable ship type for the F3 map caption. Utility drones read as their role (the
    // map is where "which of these is my constructor / miner" matters most, and their glyphs are
    // ambiguous there); combat hulls read as their authored hull name (Scout/Fighter/Bomber/...).
    // Pods stay unlabelled — transient escape capsules with no tactical value on the map.
    private string ShipTypeLabel(RemoteShip s) =>
        s.Kind switch
        {
            ShipKind.Miner => "Miner",
            ShipKind.Constructor when !_defs.IsDroneHull((byte)s.Class) => ConstructorLabel(s.ShipId),
            ShipKind.Pod => "",
            _ => _defs.TryGetShipDef((byte)s.Class, out ShipClassDef def) && def.Name.Length > 0 ? def.Name : "",
        };

    // Every constructor flies the SAME chassis, so the useful caption is the STATION it is delivering
    // ("Shipyard Constructor") — resolved through our team's roster (MsgConstructorState carries the
    // station type per launched drone) against the streamed station catalog. An enemy drone is not in
    // that roster and a name can't be invented for it, so it reads as a plain "Constructor".
    private string ConstructorLabel(ulong shipId)
    {
        if (_world.TeamState.ConstructorStationTypeForShip(shipId) is byte stationType)
            foreach (var st in _defs.AllStationCatalog())
                if (st.BaseTypeId == stationType && st.Name.Length > 0)
                    return $"{st.Name} Constructor";
        return "Constructor";
    }

    // A layer is built and ordered like a constructor, but goes by its hull's name.
    private string ConstructorRole(RemoteShip s) =>
        _defs.IsDroneHull((byte)s.Class) && _defs.TryGetShipDef((byte)s.Class, out ShipClassDef def)
            ? def.Name.ToUpperInvariant()
            : "CONSTRUCTOR";

    // A mono "TARGET" tag + range over the focused enemy — a light echo of the design's
    // target chrome — plus the missile lock-progress arc on its bracket, filling as the
    // server-authoritative lock timer runs and snapping to a steady ring once locked.
    //
    // A focused FRIENDLY ship gets the target tag + health arc + MINER role tag, but NEVER a lock
    // arc — a teammate is a fly-to / escort target, not a missile lock. (WireLockId already strips
    // a friendly focus from the wire lock slot.)
    private void DrawFocusTagsPass(Vector2 view, RemoteShip? focusedShip, RemoteShip? focusedFriendly, Vector3? rangeFrom)
    {
        if (focusedShip != null)
        {
            DrawFocusTag(view, focusedShip, rangeFrom);
            DrawLockArc(focusedShip);
            DrawTargetHealthArc(view, focusedShip);
            // A non-combat drone reads as its role under its bracket so it's obvious at focus.
            if (focusedShip.IsMiner)
                _mk.RoleTag(Cam, view, focusedShip.GlobalPosition, "MINER");
            else if (focusedShip.IsConstructor)
                _mk.RoleTag(Cam, view, focusedShip.GlobalPosition, ConstructorRole(focusedShip));
        }

        if (focusedFriendly != null)
        {
            DrawFocusTag(view, focusedFriendly, rangeFrom);
            DrawTargetHealthArc(view, focusedFriendly);
            if (focusedFriendly.IsMiner)
                _mk.RoleTag(Cam, view, focusedFriendly.GlobalPosition, "MINER");
            else if (focusedFriendly.IsConstructor)
                _mk.RoleTag(Cam, view, focusedFriendly.GlobalPosition, ConstructorRole(focusedFriendly));
        }
    }

    // The shot leaves the MUZZLE along the shooter's firing line, not the camera's view axis — the
    // pilot's chase camera is offset above/behind the hull and the gunner's gun cam sits above and
    // behind the mount, so in neither seat is screen center where shots go. Draw an aim reticle on the
    // real firing line so the player has something to line up on the lead circle. The gun is resolved
    // from the SAME streamed WeaponDef row the shot is fired from (PredictionController's slot for the
    // pilot, the seat's station gun for the gunner), so the muzzle and the lead solve always match the
    // shots that actually get fired.
    private void DrawFiringSolution(Vector2 view, in HudSubject sh, RemoteShip? focusedShip)
    {
        if (sh.Gun is not { } gun)
        {
            // No gun (a pod, an unarmed hull, a station whose def hasn't streamed): the server won't
            // fire either, so there's no lead solution — just a visual anchor on the firing line.
            Vector3 anchor = sh.Muzzle + sh.Fwd * DefaultAimRange;
            if (!Cam.IsPositionBehind(anchor))
                _mk.AimReticle(Cam.UnprojectPosition(anchor), ClampTint());
            return;
        }

        // Lead indicator for the focused target: TryLead returns the world point to aim the firing
        // line at (the target's position led by the RELATIVE velocity, so the shot's inherited ship
        // velocity carries it onto the target). The aim reticle is ranged to match
        // (gun.ProjectileSpeed·t), so overlaying the reticle on the lead circle is a hit; with no
        // target it sits at the gun's effective range just to show the aim line.
        float aimRange = sh.AimRange;
        if (gun.Kind == WeaponKind.Beam)
        {
            // A beam needs no lead for flight time, but the target is drawn a little in the past: aim at where it
            // will be when the server fires the shot.
            if (focusedShip != null)
            {
                double lateMs = System.Math.Max(sh.ShotTick, _world.ServerTick) * MatchClock.MsPerTick - focusedShip.DrawnMs;
                float late = Mathf.Clamp((float)(lateMs / 1000.0), 0f, 1f);
                Vector3 beamAt = focusedShip.GlobalPosition + focusedShip.Velocity * late;
                float away = sh.Muzzle.DistanceTo(beamAt);
                if (away <= gun.BeamRange)
                {
                    aimRange = away;
                    MarkLead(beamAt);
                }
            }
        }
        else if (
            focusedShip != null
            && TryLead(
                sh.Muzzle,
                ShipMath.ToGodot(gun.CarriedVelocity(ShipMath.ToShared(sh.Velocity))),
                focusedShip.GlobalPosition,
                focusedShip.Velocity,
                gun.ProjectileSpeed,
                gun.ProjectileLifeTicks * FlightModel.Dt,
                out Vector3 aimPoint,
                out float t
            )
        )
        {
            aimRange = gun.ProjectileSpeed * t;
            MarkLead(aimPoint);
        }

        Vector3 reticlePoint = sh.Muzzle + sh.Fwd * aimRange;
        if (!Cam.IsPositionBehind(reticlePoint))
            _mk.AimReticle(Cam.UnprojectPosition(reticlePoint), ClampTint());

        void MarkLead(Vector3 at)
        {
            if (Cam.IsPositionBehind(at))
                return;
            Vector2? targetSp = Cam.IsPositionBehind(focusedShip.GlobalPosition)
                ? null
                : Cam.UnprojectPosition(focusedShip.GlobalPosition);
            _mk.LeadIndicator(targetSp, Cam.UnprojectPosition(at));
        }
    }

    // The ONE gunner-specific thing about the gunner's reticle: Warn while the mount is pinned against
    // its firing arc, so the input that is going nowhere says so instead of silently vanishing. Null
    // (the cyan chrome) in every other state and in the pilot's seat, where Clamped is never set.
    private static Color? ClampTint() => TurretController.Clamped ? DesignTokens.Warn : null;

    // Autopilot flight-HUD readout: a steady "◈ AUTOPILOT" chrome banner low-center while engaged, and
    // a brief "AUTOPILOT DISENGAGED" toast that fades over ApToastSec on the falling edge. Cyan chrome
    // family (DesignTokens.TeamAccent) per the design system — not a threat colour. Kept clear of the
    // top-center missile/lock banners by sitting in the lower third.
    private void DrawAutopilotStatus(Vector2 view)
    {
        if (ShipController.ApEngagedLocal)
        {
            // Gentle breathing pulse so it reads as an active, hands-off state (not an alarm).
            float pulse = 0.7f + 0.3f * Mathf.Sin(Time.GetTicksMsec() / 1000f * 2.2f);
            _mk.CenterBanner(view, 0.66f, "◈  AUTOPILOT", 14, new Color(DesignTokens.TeamAccent, pulse));
            return;
        }
        double now = Time.GetTicksMsec() / 1000.0;
        if (now < _apToastUntil)
        {
            float alpha = Mathf.Clamp((float)((_apToastUntil - now) / ApToastSec), 0f, 1f); // fade out
            _mk.CenterBanner(view, 0.66f, "AUTOPILOT DISENGAGED", 13, new Color(DesignTokens.TeamAccent, alpha));
        }
    }

    private static bool RipcordStatusShown =>
        ShipController.RipcordLeft > 0
        || (ShipController.RipcordToast.Length > 0 && Now - ShipController.RipcordToastAt < ApToastSec);
    private static double Now => Time.GetTicksMsec() / 1000.0;

    // Ripcord readout in the autopilot banner's place: the seconds left over a bar that fills toward the
    // jump, or why it ended / didn't start, fading like the autopilot toast.
    private void DrawRipcordStatus(Vector2 view)
    {
        const float yFrac = 0.66f;
        if (ShipController.RipcordLeft is > 0 and var left)
        {
            int seconds = Mathf.CeilToInt(left * 0.2f);
            _mk.CenterPlate(view, yFrac, 176f); // the third-person engine glow sits right behind it
            _mk.CenterBanner(view, yFrac, $"◈  RIPCORD  {seconds}", 14, DesignTokens.TeamAccent);
            _mk.CenterMeter(view, yFrac, 1f - left / (float)ShipController.RipcordTotal, DesignTokens.TeamAccent);
        }
        else if (RipcordStatusShown)
        {
            float alpha = 1f - (float)((Now - ShipController.RipcordToastAt) / ApToastSec);
            _mk.CenterBanner(view, yFrac, ShipController.RipcordToast, 13, new Color(DesignTokens.Warn, alpha));
        }
    }

    // Flying a carrier: whether ships can land on us, which is also whether our shield is down.
    private void DrawCarrierStatus(Vector2 view)
    {
        if (_world.Ships.LocalShip is { BayOpen: true })
            _mk.CenterBanner(view, 0.71f, "◈  BAY OPEN · SHIELD DOWN", 13, DesignTokens.Warn);
    }

    // The being-locked warning banner (A2): "⚠ MISSILE LOCK" flashing amber (state 1, a lock is
    // progressing) or red (state 2, an enemy has a full lock and can launch a guided missile). Sits
    // just below the incoming-missile banner so the two never overlap. State cached in _Process.
    private void DrawLockWarning(Vector2 view)
    {
        if (_threat == 0)
            return;

        bool locked = _threat >= 2;
        Color baseColor = locked ? DesignTokens.Danger : DesignTokens.Warn;
        // Pulse faster/harder once locked so a completed lock reads as more urgent than a progressing
        // one. Same throb idiom as the incoming banner (no timer node).
        float hz = locked ? 8f : 5f;
        float pulse = 0.55f + 0.45f * Mathf.Sin(Time.GetTicksMsec() / 1000f * hz);
        string txt = locked ? "⚠  MISSILE LOCK" : "⚠  MISSILE LOCKING";
        _mk.CenterBanner(view, 0.37f, txt, 15, new Color(baseColor, pulse));
    }

    // The missile lock-progress arc wrapping the focused target's bracket, driven by the local
    // ship's own LockState (bits 0-6 = progress 0..100, bit7 = locked). A partial cyan arc grows
    // clockwise from the top while the lock timer runs; once locked it snaps to a full steady red
    // ring with a LOCK tag in a shade of the target's team color. Skipped when there's no lock
    // activity or the target is behind us.
    private void DrawLockArc(RemoteShip ship) => DrawLockArc(ship.GlobalPosition, ship.Team);

    // Position-based overload so a locked BASE (a static target with no RemoteShip) can share
    // the same lock-progress arc as a locked ship.
    private void DrawLockArc(Vector3 worldPos, byte team)
    {
        (bool locked, int progress) = WeaponsPanel.DecodeLockState(_net.LocalLockState);
        if (!locked && progress == 0)
            return;
        _mk.LockRing(Cam, worldPos, locked, progress, FocusTint(team));
    }

    // The focused target's condition indicator: a bottom-left quarter arc wrapping the bracket that
    // drains and shifts green→amber→red as its hull falls, with a thin cyan shield band just outside
    // (shielded hulls only) — the design's target HP arc. Uses the same tiered colours as the local
    // SystemRing gauge so the target and own-ship readouts agree. Only drawn when the target is on
    // screen and has taken damage, so a pristine target stays uncluttered.
    private void DrawTargetHealthArc(Vector2 view, RemoteShip ship)
    {
        if (ship.MaxHealth <= 0f)
            return; // class def not streamed yet — no baked fallback, hold off until it lands

        bool hasShield = ship.MaxShield > 0f;
        _mk.TargetHealthArc(
            Cam,
            view,
            ship.GlobalPosition,
            Mathf.Clamp(ship.Health / ship.MaxHealth, 0f, 1f),
            hasShield,
            hasShield ? Mathf.Clamp(ship.Shield / ship.MaxShield, 0f, 1f) : 0f
        );
    }

    // Flashing "incoming missile" banner + an edge-clamped arrow pointing toward the nearest
    // missile homing on the local ship. No-op when nothing is inbound (_inbound set in _Process).
    private void DrawIncomingWarning(Vector2 view)
    {
        if (_inbound is not Vector3 threat)
            return;

        // Pulse the alpha so the warning flashes (a ~4 Hz throb) without a per-frame timer node.
        float pulse = 0.55f + 0.45f * Mathf.Sin(Time.GetTicksMsec() / 1000f * 8f);
        Color c = new(DesignTokens.Danger, pulse);
        _mk.CenterBanner(view, 0.32f, "⚠  INCOMING MISSILE", 15, c);

        // Edge arrow toward the threat, reusing the off-screen clamp path (points the way to turn
        // even when the missile is on screen — a threat indicator, not just an off-screen marker).
        _mk.EdgeArrowTo(Cam, view, threat, c);
    }

    // Map a ship to its HUD glyph. The ship's ROLE (ShipKind) wins first: a pod uses the pod symbol
    // and a miner its own pentagon (the miner hull carries no distinct ShipClass value — its class
    // byte resolves to the Fighter default below — so the role is what gives it a distinct marker).
    // A combat hull falls through to a per-ShipClass glyph. (Constructor has no glyph yet — reserved.)
    private static Kind KindOf(RemoteShip s) =>
        s.Kind switch
        {
            ShipKind.Pod => Kind.Pod,
            ShipKind.Miner => Kind.Miner,
            ShipKind.Carrier => Kind.Miner, // a non-combat drone too
            ShipKind.Constructor => Kind.Miner, // a non-combat drone; reuses the miner glyph (v37)
            _ => s.Class switch
            {
                ShipClass.Scout => Kind.Scout,
                ShipClass.Bomber => Kind.Bomber,
                _ => Kind.Fighter,
            },
        };

    // The hull's authored marker glyph (ShipClassDef.Glyph), rendered as text by DrawClassGlyph.
    // Empty for a pod (keeps the drawn circle) or a hull that authored none (drawn silhouette).
    private string GlyphOf(RemoteShip s) =>
        !s.IsPod && _defs.TryGetShipDef((byte)s.Class, out ShipClassDef def) ? def.Glyph : "";

    // Fog last-known enemy ghosts in the current view sector, each drawn as a dimmed memory glyph
    // (MarkerDraw.GhostMarker). WorldRenderer.GhostContacts(sector) has already applied the
    // radar-visible / live-row-nearby suppression, so whatever it returns is safe to draw straight.
    private void DrawGhosts(Vector2 view)
    {
        if (Labels == UserPrefs.LabelMode.None)
            return;
        foreach (var g in _world.Fog.GhostContacts(_world.ViewSector))
            _mk.GhostMarker(
                Cam,
                view,
                g.Pos,
                KindOfClass(g.Cls),
                TeamColor(g.Team),
                _defs.TryGetShipDef(g.Cls, out ShipClassDef def) ? def.Glyph : ""
            );
    }

    // A brief "CONTACT LOST" note when an enemy just slipped out of the team's streamed set (fog
    // lost-contact). Mono, DesignTokens.Warn (an information change, not a Danger threat), sat above
    // the missile banners so it never collides with them. Time-gated by WorldRenderer.ContactLostActive.
    private void DrawContactLost(Vector2 view)
    {
        if (!_world.Fog.ContactLostActive)
            return;
        float pulse = 0.5f + 0.4f * Mathf.Sin(Time.GetTicksMsec() / 1000f * 4f);
        _mk.CenterBanner(view, 0.27f, "CONTACT LOST", 13, new Color(DesignTokens.Warn, pulse));
    }

    // Map a ship class byte (ghost contacts carry the raw class, not a RemoteShip) to its HUD glyph
    // kind. Ghosts are enemy hulls — pods don't leave ghosts — so no pod case is needed.
    private static Kind KindOfClass(byte cls) =>
        (ShipClass)cls switch
        {
            ShipClass.Scout => Kind.Scout,
            ShipClass.Bomber => Kind.Bomber,
            _ => Kind.Fighter,
        };

    // The focused target's "▣ TARGET" tag above its marker and range below, in mono. Only
    // drawn when the focus is on screen; skipped when behind the camera or off-screen (the
    // edge arrow already points the way). Range is in world units, matching the HUD's u/s.
    private void DrawFocusTag(Vector2 view, RemoteShip ship, Vector3? rangeFrom) =>
        DrawFocusTag(view, ship.GlobalPosition, FocusTint(ship.Team), rangeFrom);

    // Position-based overload so a focused BASE or ASTEROID (no RemoteShip) shares the same TARGET
    // tag + range readout as a focused ship. `tint` colors the tag; `rangeFrom` is the shooter's own
    // point (the pilot's hull, or the hull a crew gunner rides). The range line is skipped when there
    // is nothing to measure from (pre-spawn / spectating), and when the viewed sector isn't the
    // shooter's — a focus tag only draws for a target in ViewSector, and each sector is an
    // origin-centered frame, so subtracting a position across sectors (e.g. an F3/commander view of
    // another sector) yields a meaningless distance.
    private void DrawFocusTag(Vector2 view, Vector3 worldPos, Color tint, Vector3? rangeFrom) =>
        _mk.FocusTag(Cam, view, worldPos, tint, _world.LocalSector == _world.ViewSector ? rangeFrom : null);

    // Resource class name for a rock class byte (mirrors Shared.RockClass). Only Helium-3 is
    // harvestable; Regolith are the common majority, the rest are rare cosmetic specials today
    // (future refinery/shipyard hooks).
    // The four "special"/high-value resource classes that earn a HUD glyph (and an always-on F3
    // label); Regolith and Ice are commons. Single definition shared by the near/F3 label predicate
    // and the glyph draw sites so "special" is defined in exactly one place.
    internal static bool IsSpecialRock(byte cls) =>
        (RockClass)cls is RockClass.Helium3 or RockClass.Uranium or RockClass.Silicon or RockClass.Carbonaceous;

    internal static string RockClassName(byte cls) =>
        (RockClass)cls switch
        {
            RockClass.Helium3 => "Helium-3",
            RockClass.Uranium => "Uranium",
            RockClass.Silicon => "Silicon",
            RockClass.Carbonaceous => "Carbonaceous",
            _ => "Regolith",
        };

    // The label for a rock: its class name, plus for a He3 rock with a known capacity (OreCapacity > 0)
    // the "remaining/capacity" ore readout (remaining = round(OrePct/100 × OreCapacity)), or "DEPLETED"
    // once mined out. Non-He3 rocks (and any rock with no capacity readout) show just the class name.
    private static string RockLabel(Asteroid rock)
    {
        string label = RockClassName(rock.RockClass);
        if (rock.RockClass == (byte)RockClass.Helium3 && rock.OreCapacity > 0f)
        {
            if (rock.OrePct <= 0)
                label += "  DEPLETED";
            else
                label += $"  {Mathf.RoundToInt(rock.OrePct / 100f * rock.OreCapacity)}/{Mathf.RoundToInt(rock.OreCapacity)}";
        }
        return label;
    }

    // A focused rock's resource class under its TARGET tag, with the He3 remaining/capacity ore
    // readout (or "DEPLETED" when mined out). Neutral data chrome, minimal text — no new panel. Drawn
    // a line below DrawFocusTag's range readout.
    private void DrawRockDetail(Vector2 view, Vector3 worldPos, ulong rockId)
    {
        if (_world.Asteroids.GetAsteroid(rockId) is not { } rock)
            return;
        // Commons (Regolith) carry no caption even when focused — a "Regolith" readout is noise; the
        // focus bracket alone marks the target. Only the valuable classes get the class/ore detail
        // (and, from MarkerDraw, the material-tinted glyph beside it that matches the near/F3 labels).
        if (!IsSpecialRock(rock.RockClass))
            return;
        _mk.RockDetail(Cam, view, worldPos, RockLabel(rock), rock.RockClass, AsteroidFocusColor);
    }

    // The navigation waypoint: a hollow cyan (chrome) diamond with a center dot at the dropped point, or on the
    // gate that leads there while it is in another sector. On screen it sits at the point; off
    // screen (or behind the camera) it clamps to the viewport edge with an arrow pointing the way —
    // the same edge treatment as live entities. Distinct from the enemy-red brackets and the amber
    // focus chrome so a nav destination never reads as a threat.
    private void DrawWaypoint(Vector2 view)
    {
        if (!Waypoint.Has)
            return;
        if (Waypoint.Sector == _world.ViewSector)
            _mk.WaypointMarker(Cam, view, Waypoint.Pos);
        else if (NavGate is { } gate)
            foreach (var (pos, dest, _) in _world.Alephs.Visible())
                if (dest == gate)
                {
                    // The gate's own label says NAV, unless labels are off.
                    _mk.WaypointMarker(Cam, view, pos, Labels == UserPrefs.LabelMode.None ? "NAV" : "");
                    break;
                }
    }

    // Where the gate to take leads, for a waypoint in another sector; null when there is no such waypoint or way.
    private uint? NavGate =>
        Waypoint.Has && Waypoint.Sector != _world.ViewSector && _world.ViewSector == _world.LocalSector
            ? RouteTo(Waypoint.Sector)?.First
            : null;

    // Solve the constant-velocity intercept in the SHOOTER's frame and return the world
    // point the player must aim the nose at to hit. Everything is relative to the
    // shooter: the projectile leaves at projectileSpeed along the chosen aim AND inherits
    // the shooter's velocity, so relative to the shooter it travels at projectileSpeed in
    // the aim direction while the target drifts at vrel = targetVel - shooterVel. Find the
    // earliest t > 0 where a projectileSpeed·t sphere reaches the target's relative path,
    // then the aim point is targetPos + vrel·t. Note this is NOT the absolute meeting
    // point (targetPos + targetVel·t): because the shot carries the shooter's velocity,
    // you point the nose at the relative-lead point and the shot's inherited drift carries
    // it onto the target. projectileSpeed/maxLeadTime come from the local ship's resolved
    // WeaponDef (the same row the server fires from), not a hand-mirrored constant. Returns
    // false if there's no forward solution within range.
    private static bool TryLead(
        Vector3 shooterPos,
        Vector3 shooterVel,
        Vector3 targetPos,
        Vector3 targetVel,
        float projectileSpeed,
        float maxLeadTime,
        out Vector3 aimPoint,
        out float t
    )
    {
        aimPoint = default;
        t = 0f;
        Vector3 d = targetPos - shooterPos;
        Vector3 vrel = targetVel - shooterVel;

        // (s² - |vrel|²) t² - 2(d·vrel) t - |d|² = 0
        float a = projectileSpeed * projectileSpeed - vrel.LengthSquared();
        float b = 2f * d.Dot(vrel);
        float c = d.LengthSquared();

        if (Mathf.Abs(a) < 1e-3f)
        {
            // Target closing/opening at ~muzzle speed: equation is linear (-b t - c = 0).
            if (Mathf.Abs(b) < 1e-6f)
                return false;
            t = -c / b;
        }
        else
        {
            // a t² - b t - c = 0  →  t = (b ± √(b² + 4ac)) / 2a; take the smallest t > 0.
            float disc = b * b + 4f * a * c;
            if (disc < 0f)
                return false;
            float root = Mathf.Sqrt(disc);
            float t1 = (b - root) / (2f * a);
            float t2 = (b + root) / (2f * a);
            t = SmallestPositive(t1, t2);
        }

        if (t <= 0f || t > maxLeadTime)
            return false;
        aimPoint = targetPos + vrel * t;
        return true;
    }

    private static float SmallestPositive(float x, float y)
    {
        if (x > 0f && y > 0f)
            return Mathf.Min(x, y);
        if (x > 0f)
            return x;
        return y; // y>0 or both ≤0 (caller rejects ≤0)
    }
}
