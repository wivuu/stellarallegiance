using System.Collections.Generic;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;
using StellarAllegiance.Ui;

// What the flight HUD says in words, each kind in its own place (HudLayout): warnings stacked over the gauge ring, a
// ripcord's countdown under the crosshair, and one short note under the ring, which also carries the news of our side. Also sounds
// the missile and out-of-bounds alarms, which belong to the same states, and has the ship's computer say what it can
// (Voice). Drawn over the zoom scope, so a warning is
// seen there too.
public partial class HudAlerts : Control
{
    private const double NoteSec = 2.0;
    private const double AlertSec = 4.0;
    private const int MaxWarnings = 3; // what fits under the chat
    private const double AlarmSec = 3.0; // a missile alarm repeats this often while its reason lasts
    private const double BoundsAlarmSec = 2.2; // Allegiance looped this one: the clip's length

    private WorldRenderer _world = null!;
    private GameNetClient _net = null!;
    private DefRegistry _defs = null!;
    private SalvageRenderer? _salvage; // the one subscribed to; the world may be rebuilt since

    // The short note. The latest one counts.
    private static string _note = "";
    private static Color _noteColor;
    private static double _noteUntil;

    private readonly List<(string Text, Color Color, float Hz)> _warnings = new(); // most urgent first
    private byte _threat; // an enemy missile lock on us: 1 building, 2 complete
    private double _lockAlarm,
        _missileAlarm,
        _boundsAlarm; // seconds until each may sound again; 0 = at once
    private bool _landed;
    private bool _autopilot;
    private bool _outside;
    private bool _noFuel;
    private readonly LowCue _energy = LowCue.Energy(),
        _fuel = LowCue.Fuel();
    private readonly RosterCue _roster = new();
    private int _gunners; // aboard the ship we command
    private int _counted; // the last second of a ripcord's countdown
    private readonly LoadCue _missiles = new(),
        _chaff = new(),
        _mines = new(),
        _probes = new();

    // The nearest missile homing on us, for the marker arrow.
    public Vector3? Inbound { get; private set; }

    public static void Say(string text, Color? color = null, double seconds = NoteSec)
    {
        _note = text;
        _noteColor = color ?? DesignTokens.TextHi;
        _noteUntil = Now + seconds;
    }

    private static double Now => Time.GetTicksMsec() / 1000.0;

    public void Init(WorldRenderer world, GameNetClient net, DefRegistry defs)
    {
        _world = world;
        _net = net;
        _defs = defs;
        _salvage = world.Salvage;
        _salvage.PickedUp += OnSalvage;
        _net.Alerted += OnAlert;
        _net.Spoken += OnSpoken;
        SetAnchorsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;
        UiFonts.EnsureLoaded();
    }

    public override void _ExitTree()
    {
        if (_salvage is not null)
            _salvage.PickedUp -= OnSalvage;
        _salvage = null;
        if (_net is not null)
        {
            _net.Alerted -= OnAlert;
            _net.Spoken -= OnSpoken;
        }
    }

    // Something happened to our side, maybe far away. The chat has the line too, and the sector map flashes (Minimap).
    private void OnAlert(AlertMessage alert)
    {
        if (Lobby.Active)
            return;
        Say(alert.Text, AlertKind.IsGood(alert.Kind) ? DesignTokens.Ok : DesignTokens.Warn, AlertSec);
        SfxManager.Instance?.PlayUi(SfxManager.SfxId.Alert);
        foreach (string line in VoiceLines.Of(alert, _defs.GetBaseDef(alert.About)?.ModelName))
            Voice.News(line);
    }

    private void OnSpoken(SpokenMessage said)
    {
        if (!Lobby.Active && VoiceLines.Of(said, _defs.GetBaseDef(said.About)?.ModelName) is { } line)
            Voice.News(line);
    }

    private static void OnSalvage(string label) => Say($"Salvaged {label}", DesignTokens.Ok);

    public override void _Process(double delta)
    {
        Visible = !MatchFinale.Active;
        _warnings.Clear();
        WatchMissiles(delta);
        WatchLock(delta);
        WatchBounds(delta);
        if (_world.Ships.LocalShip is { IsPod: true })
            _warnings.Add(("Ejected: reach a friendly base or wait for rescue", DesignTokens.Warn, 0f));
        if (_world.Fog.ContactLostActive)
            _warnings.Add(("Contact lost", DesignTokens.Warn, 0.6f));

        // Landed on a carrier: the ship flies on, so this is all that tells its pilot about the refit.
        bool landed = _net.SinceLanding < NoteSec;
        if (landed && !_landed)
        {
            Say("Repaired and rearmed", DesignTokens.Ok);
            SfxManager.Instance?.PlayCockpit(SfxManager.SfxId.Dock);
            Voice.Ship("repaired");
        }
        _landed = landed;

        // Whatever ended it: the key, a hand on the stick, arrival, or a target that is gone. A ripcord takes over from it.
        bool autopilot = ShipController.ApEngagedLocal;
        if (_autopilot != autopilot && ShipController.RipcordLeft == 0)
        {
            if (!autopilot)
                Say("Autopilot off");
            if (_world.Ships.LocalShip is not null)
                Voice.Ship(autopilot ? "autopilot_on" : "autopilot_off");
        }
        _autopilot = autopilot;
        WatchStores(landed);
        WatchCountdown();
        WatchPilots();
        QueueRedraw();
    }

    private void WatchCountdown()
    {
        int seconds = Mathf.CeilToInt(ShipController.RipcordLeft * 0.2f);
        if (seconds != _counted && seconds is > 0 and <= 10)
            Voice.Count(seconds);
        _counted = seconds;
    }

    private void WatchPilots()
    {
        byte? side = _world.Phase == MatchPhase.Active && _net.MyTeam < _net.TeamCount ? _net.MyTeam : null;
        int ours = 0,
            enemies = 0;
        foreach (var p in _net.LobbyPlayers)
            if (p.Team == side)
                ours++;
            else if (p.Team < _net.TeamCount)
                enemies++;
        var news = _roster.Observe(side, ours, enemies, _net.IsCommander);
        if (news.HasFlag(RosterCue.Cue.MadeCommander))
            Voice.News("alert_made_commander");
        if (news.HasFlag(RosterCue.Cue.Recruits))
            Voice.News("alert_recruits_arrived");
        if (news.HasFlag(RosterCue.Cue.EnemyJoined))
            Voice.News("alert_enemy_joined");
        if (news.HasFlag(RosterCue.Cue.EnemyLeft))
            Voice.News("alert_enemy_left");

        int gunners = 0;
        foreach (var ship in _world.Crew.Ships)
            if (ship.CaptainId == _net.LocalClientId)
                foreach (var seat in ship.Seats)
                    gunners += seat.IsOpen ? 0 : 1;
        if (gunners > _gunners)
            Voice.News("alert_gunner_aboard");
        _gunners = gunners;
    }

    // What our own ship runs out of, and what it loads from the hold.
    private void WatchStores(bool landed)
    {
        var ship = _world.Ships.LocalShip;
        if (_energy.Observe(ship, ship?.Energy ?? 0f, ship?.MaxEnergy ?? 0f))
            Voice.Ship("energy_low");
        if (_fuel.Observe(ship, ship?.Fuel ?? 0f, ship?.MaxFuel ?? 0f))
            SfxManager.Instance?.PlayCockpit(SfxManager.SfxId.FuelLow);
        Load(_missiles, _net.LocalMissileAmmo, "missiles");
        Load(_chaff, _net.LocalChaffAmmo, "chaff");
        Load(_mines, _net.LocalMineAmmo, "dispenser");
        Load(_probes, _net.LocalProbeAmmo, "dispenser");

        bool noFuel =
            ship is { MaxFuel: > 0f, Fuel: <= 0f, FuelLoading: false }
            && InputGate.FlightInputFree
            && InputGate.Pressed(InputNames.Afterburner);
        if (noFuel && !_noFuel)
        {
            SfxManager.Instance?.PlayCockpit(SfxManager.SfxId.FuelEmpty);
            Voice.Ship("fuel_empty");
        }
        _noFuel = noFuel;

        void Load(LoadCue cue, int left, string what)
        {
            var news = cue.Observe(ship, left);
            if (news != LoadCue.Cue.None && !landed) // a refit says so itself
                Voice.Ship(news == LoadCue.Cue.Empty ? $"{what}_empty" : $"{what}_reload");
        }
    }

    // The ship we fly, or the one we ride as a gunner: its dangers are ours too. Null between ships.
    private (ulong Id, Vector3 At)? OwnShip() =>
        _world.Ships.LocalShip is { } local ? (local.ShipId, local.GlobalPosition)
        : TurretController.Active && _world.Ships.RidingNode is { } ride ? (_world.Ships.RidingShipId, ride.GlobalPosition)
        : null;

    // Missile rows carry the last snapshot's places, good enough for a direction. Every missile aimed at us is
    // streamed at any range, so this sees one the moment it launches.
    private void WatchMissiles(double delta)
    {
        Inbound = null;
        if (OwnShip() is var (id, here))
        {
            float nearest = float.MaxValue;
            foreach (var m in _net.MissileRows.Values)
            {
                if (m.TargetShipId != id)
                    continue;
                var at = new Vector3(m.PosX, m.PosY, m.PosZ);
                float d2 = at.DistanceSquaredTo(here);
                if (d2 < nearest)
                    (nearest, Inbound) = (d2, at);
            }
        }
        Sound(ref _missileAlarm, Inbound is not null, AlarmSec, SfxManager.SfxId.MissileWarning, delta);
        if (Inbound is not null)
            _warnings.Add(("Incoming missile", DesignTokens.Danger, 1.3f));
    }

    private void WatchLock(double delta)
    {
        _threat =
            _world.Ships.LocalShip != null ? _net.LocalThreatLock
            : OwnShip() is var (id, _) && _world.Ships.TryLastRow(id, out var row) ? row.ThreatLock
            : (byte)0;
        Sound(ref _lockAlarm, _threat >= 2, AlarmSec, SfxManager.SfxId.LockWarning, delta);
        if (_threat >= 2)
            _warnings.Add(("Missile lock on you", DesignTokens.Danger, 1.3f));
        else if (_threat == 1)
            _warnings.Add(("Enemy is locking on", DesignTokens.Warn, 0.8f));
    }

    // Past the sector's edge the server wears the hull down.
    private void WatchBounds(double delta)
    {
        float over = 0f;
        if (OwnShip() is var (_, here) && _world.LocalSectorRadius > 0f)
            over = here.DistanceTo(_world.LocalSectorCenter) - _world.LocalSectorRadius;
        Sound(ref _boundsAlarm, over > 0f, BoundsAlarmSec, SfxManager.SfxId.OutOfBounds, delta);
        if (over > 0f && !_outside)
            Voice.Ship("out_of_bounds");
        _outside = over > 0f;
        if (over > 0f)
            _warnings.Add(($"Leaving the sector, hull failing: turn back {over:0} u", DesignTokens.Danger, 0f));
    }

    // At once when the reason appears, then again and again while it lasts.
    private static void Sound(ref double wait, bool on, double every, SfxManager.SfxId sound, double delta)
    {
        wait = on ? wait - delta : 0;
        if (!on || wait > 0)
            return;
        SfxManager.Instance?.PlayUi(sound);
        wait = every;
    }

    public override void _Draw()
    {
        Vector2 view = GetViewportRect().Size;
        bool map = SectorOverview.Active;
        if (!map)
            for (int i = 0; i < Mathf.Min(_warnings.Count, MaxWarnings); i++)
                DrawWarning(HudLayout.Warning(view, i), _warnings[i]);
        // Over the F3 map as well: a right-click there is one of the ways to start one.
        if (_world.Ships.LocalShip != null)
            DrawRipcord(HudLayout.Countdown(view));
        if (Now < _noteUntil && !Scoreboard.Active)
            HudDraw.Text(
                this,
                HudLayout.Note(view),
                _note,
                new Color(_noteColor, Mathf.Min(1f, (float)(_noteUntil - Now) * 1.5f)),
                align: HorizontalAlignment.Center
            );
    }

    private void DrawWarning(Vector2 at, (string Text, Color Color, float Hz) w)
    {
        const int size = HudDraw.NumberSize;
        float swell = w.Hz > 0f ? 0.7f + 0.3f * Mathf.Sin((float)Now * w.Hz * Mathf.Tau) : 1f;
        var color = new Color(w.Color, swell);
        float half = HudDraw.Text(this, at, w.Text, color, size, HorizontalAlignment.Center) * 0.5f;
        // A small warning triangle on its left: the font has none.
        Vector2 mark = at + new Vector2(-half - 17f, -6f);
        Vector2[] triangle = [mark + new Vector2(0f, -7f), mark + new Vector2(8f, 6f), mark + new Vector2(-8f, 6f)];
        DrawPolyline([.. triangle, triangle[0]], new Color(DesignTokens.Void, 0.6f * swell), 5f, true);
        DrawPolyline([.. triangle, triangle[0]], color, 1.75f, true);
        DrawLine(mark + new Vector2(0f, -2.5f), mark + new Vector2(0f, 2f), color, 1.75f, true);
        DrawCircle(mark + new Vector2(0f, 4.5f), 1f, color);
    }

    // The seconds left over a bar that fills toward the jump, or why it ended or didn't start.
    private void DrawRipcord(Vector2 at)
    {
        const float width = 120f;
        if (ShipController.RipcordLeft is > 0 and var left)
        {
            int seconds = Mathf.CeilToInt(left * 0.2f);
            HudDraw.Text(
                this,
                at,
                $"Ripcord in {seconds}",
                DesignTokens.TextHi,
                HudDraw.NameSize,
                HorizontalAlignment.Center
            );
            float done = 1f - left / (float)ShipController.RipcordTotal;
            HudDraw.Bar(
                this,
                new Rect2(at + new Vector2(-width * 0.5f, 8f), new Vector2(width, 2f)),
                done,
                DesignTokens.TextHi
            );
            return;
        }
        float age = (float)(Now - ShipController.RipcordToastAt);
        if (ShipController.RipcordToast.Length > 0 && age < NoteSec)
            HudDraw.Text(
                this,
                at,
                ShipController.RipcordToast,
                new Color(DesignTokens.Warn, 1f - age / (float)NoteSec),
                align: HorizontalAlignment.Center
            );
    }
}
