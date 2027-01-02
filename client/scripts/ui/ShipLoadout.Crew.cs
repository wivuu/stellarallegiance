using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;

namespace StellarAllegiance.Ui;

// =====================================================================
//  ShipLoadout.Crew.cs — TURRET CREWS
//
//  The captain picks the guns of the turret stations in the hangar. Those picks don't wait for the launch: they go out
//  with MsgHangarIntent as they change, because teammates take the stations before the ship exists. Turret guns never count
//  as payload (LoadoutState.TurretGunsCountTowardPayload).
//
//  A gunner who took a station (the sidebar's "Crewed ships") sees the captain's ship on the hangar page, with only its
//  stations to click, the crew on the right, and "Leave crew" beside a Launch for their own ship. Every seat on show comes
//  from CrewStore, which only moves on a server frame.
// =====================================================================
public partial class ShipLoadout
{
    // ---- state ---------------------------------------------------------------

    // We hold a seat on a teammate's ship and have no ship of our own.
    private bool _crewMode;

    // Repaint gates: CrewStore.Version moves only on a structural roster change; _crewDirty is raised
    // when something OUTSIDE the store invalidates the paint (a callsign resolving on the lobby roster).
    private int _crewSig = int.MinValue;
    private bool _crewDirty = true;

    // The hull currently in the preview while crewing — the (expensive) model swap only runs when the
    // captain actually changes class.
    private byte? _crewPreviewClass;

    // A hangar intent is live on the server (so _ExitTree knows whether it has anything to retract).
    private bool _intentAdvertised;

    // UI-only double-click guard on seat changes (see CommandSidebar.SeatClickAllowed).
    private ulong _seatClickReadyMs;

    private Control _crewColumn = null!;
    private readonly VBoxContainer _crewList = Rows();
    private readonly Label _crewCount = UiKit.MakeLabel("", UiKit.TextStyle.Label);
    private readonly Label _seatName = UiKit.MakeLabel("", UiKit.TextStyle.Title);
    private readonly Label _seatStatus = UiKit.MakeLabel("");
    private Control _launchRow = null!;
    private Control _crewLaunchRow = null!;
    private FlatButton _crewLaunch = null!;
    private readonly Label _crewSeatLine = UiKit.MakeLabel("");

    // A gunner pressed "Launch my …": it goes once the seat is given up.
    private bool _launchAfterLeave;

    // ---- construction --------------------------------------------------------

    private Control BuildCrewColumn()
    {
        var mine = new MarginContainer();
        mine.AddThemeConstantOverride("margin_left", ListRow.Side);
        mine.AddThemeConstantOverride("margin_right", ListRow.Side);
        var words = Rows();
        words.AddThemeConstantOverride("separation", 4);
        _seatStatus.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        words.AddChild(_seatName);
        words.AddChild(_seatStatus);
        mine.AddChild(words);
        return SideColumn(SideWidth, Section("Your station", mine), Section("Turret crew", _crewList, _crewCount));
    }

    // Where a gunner sits, the way out, and their own ship one click away.
    private Control BuildCrewLaunchRow()
    {
        var row = new HBoxContainer { Visible = false };
        row.AddThemeConstantOverride("separation", 6);
        _crewSeatLine.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _crewSeatLine.VerticalAlignment = VerticalAlignment.Center;
        row.AddChild(_crewSeatLine);
        var leave = UiKit.MakeButton("Leave crew", OnLeaveCrew);
        _crewLaunch = UiKit.MakeButton("Launch", LaunchFromSeat, ButtonVariant.Primary);
        foreach (FlatButton b in new[] { leave, _crewLaunch })
        {
            b.CustomMinimumSize = new Vector2(190, 52);
            b.TextSize = DesignTokens.TitleSize;
            b.FocusMode = FocusModeEnum.None;
            row.AddChild(b);
        }
        return _crewLaunchRow = row;
    }

    // The seat goes first, and the launch follows as the pilot's own (SetCrewMode): only then does the server take the
    // guns picked for the ship's turrets.
    private void LaunchFromSeat()
    {
        if (_world.Crew.SeatOf(_net.LocalClientId) is not CrewStore.MySeat seat)
            return;
        _launchAfterLeave = _launchPending = true;
        _net.SendCrewSeat(0, seat.CaptainId, seat.SeatIndex);
    }

    // ---- mode ----------------------------------------------------------------

    private void SetCrewMode(bool on)
    {
        if (_crewMode == on)
            return;
        _crewMode = on;
        _picked = null;
        _preview.SelectedKey = null;
        _crewPreviewClass = null;
        ApplyPage();
        if (on)
            SendHangarIntent(); // a gunner is not a captain: drop any hull we were advertising
        else if (_classId is byte cls)
        {
            SelectShip(cls); // everything on show was the captain's ship: write our own again, and advertise it
            if (_launchAfterLeave)
                OnLaunch();
        }
        _launchAfterLeave = false;
    }

    // ---- preview markers + selection ----------------------------------------

    // What the overlay should draw on station `hpIndex`: in crewing mode the captain's record, in the
    // hangar our own. An advertised-but-unseen station (no record yet) reads OPEN.
    private HardpointMarkerOverlay.TurretMarker TurretMarkerFor(byte hpIndex)
    {
        var open = new HardpointMarkerOverlay.TurretMarker(HardpointMarkerOverlay.TurretState.Open, "Open");
        if (_world == null || _net == null)
            return open;
        int me = _net.LocalClientId;
        CrewStore.CrewShip? record =
            _crewMode && _world.Crew.SeatOf(me) is CrewStore.MySeat seat
                ? _world.Crew.ShipOf(seat.CaptainId)
                : _world.Crew.ShipOf(me);
        if (record is not CrewStore.CrewShip ship)
            return open;
        foreach (CrewStore.CrewSeat s in ship.Seats)
        {
            if (s.SeatIndex != hpIndex)
                continue;
            if (s.IsOpen)
                return open;
            return s.GunnerId == me
                ? new HardpointMarkerOverlay.TurretMarker(HardpointMarkerOverlay.TurretState.Mine, "You")
                : new HardpointMarkerOverlay.TurretMarker(HardpointMarkerOverlay.TurretState.Manned, NameOf(s.GunnerId));
        }
        return open;
    }

    // A click on a mark. On our own ship it picks the mount; while crewing the hull is someone else's, so
    // clicking your own station LEAVES and clicking an open one MOVES.
    private void OnMountClicked(LoadoutPreview.MountKey key)
    {
        if (_crewMode)
        {
            if (key.Kind != HardpointKind.Turret || _world.Crew.SeatOf(_net.LocalClientId) is not CrewStore.MySeat seat)
                return;
            if (seat.SeatIndex == key.Index)
                OnLeaveCrew();
            else if (TurretMarkerFor(key.Index).State == HardpointMarkerOverlay.TurretState.Open)
                OnSeatJoin(seat.CaptainId, key.Index);
            return;
        }
        PickSlot(new Slot(key.Kind == HardpointKind.Turret ? SlotKind.Turret : SlotKind.Weapon, key.Index));
    }

    // ---- the captain's stations ----------------------------------------------

    // Every REAL crew station on a hull, in Index (= seat) order. An unauthored mesh HP_Turret node is
    // NonMountable and is not a station at all.
    private static List<HardpointDef> StationsOf(List<HardpointDef> hardpoints)
    {
        var list = new List<HardpointDef>();
        foreach (HardpointDef hp in hardpoints)
            if (hp.Kind == HardpointKind.Turret && hp.Mount != WeaponMountKind.NonMountable)
                list.Add(hp);
        list.Sort((a, b) => a.Index.CompareTo(b.Index));
        return list;
    }

    // Who mans station `hpIndex` on OUR advertised hull. Only a record for the same class counts — the
    // server's echo lags a hull swap by a frame and stale seats would paint the wrong stations.
    private (bool Occupied, string By) SeatOccupancy(byte classId, byte hpIndex)
    {
        if (_world.Crew.ShipOf(_net.LocalClientId) is not CrewStore.CrewShip ship || ship.ClassId != classId)
            return (false, "");
        foreach (CrewStore.CrewSeat s in ship.Seats)
            if (s.SeatIndex == hpIndex)
                return s.IsOpen ? (false, "") : (true, NameOf(s.GunnerId));
        return (false, "");
    }

    // ---- crew roster repaint -------------------------------------------------

    // Everything that shows the crews: the mode itself, the sidebar's list, and whichever page is up. Called when CrewStore
    // moved or a name became known.
    private void RefreshCrewViews()
    {
        if (_world == null || _net == null || _defs == null)
            return;
        _crewSig = _world.Crew.Version;
        _crewDirty = false;

        int me = _net.LocalClientId;
        CrewStore.MySeat? mySeat = _world.Crew.SeatOf(me);
        // Riding starts at launch; until then a seated gunner waits HERE. Once we have a hull of our
        // own the seat is gone server-side anyway (spawning auto-vacates), so never crew over a ship.
        SetCrewMode(mySeat != null && _world.Ships.LocalShip == null);

        var ships = new List<CommandSidebar.CrewShipEntry>();
        foreach (CrewStore.CrewShip s in _world.Crew.Ships)
        {
            if (s.CaptainId == me)
                continue; // our own hull is the TURRET STATIONS column, not a join target
            var seats = new List<CommandSidebar.CrewSeatEntry>();
            foreach (CrewStore.CrewSeat seat in s.Seats)
                seats.Add(
                    new CommandSidebar.CrewSeatEntry(
                        seat.SeatIndex,
                        CrewStore.SeatId(seat.SeatIndex),
                        GunNameOf(seat.WeaponId),
                        seat.GunnerId,
                        seat.IsOpen ? "" : NameOf(seat.GunnerId)
                    )
                );
            ships.Add(
                new CommandSidebar.CrewShipEntry(s.CaptainId, NameOf(s.CaptainId), ClassNameOf(s.ClassId), s.ShipId, seats)
            );
        }
        _sidebar.SetCrewData(ships, mySeat is CrewStore.MySeat ms ? (ms.CaptainId, ms.SeatIndex) : null);

        if (_crewMode && mySeat is CrewStore.MySeat seated)
            ShowCrew(seated);
        else if (MyGunners() is var gunners && gunners != _shownGunners)
        {
            _shownGunners = gunners;
            RefreshLoadoutViews(); // the stations say who mans them
        }

        // Who is in which seat of our own ship. The other ships change more often, and a new list would close the details
        // of the part the mouse is on.
        string MyGunners() =>
            _world.Crew.ShipOf(me) is CrewStore.CrewShip mine
                ? $"{mine.ClassId}|" + string.Join("|", mine.Seats.Select(s => s.IsOpen ? "" : NameOf(s.GunnerId)))
                : "";
    }

    private string _shownGunners = "";

    // The captain's ship and its crew, as the gunner in one of its seats sees them.
    private void ShowCrew(in CrewStore.MySeat seat)
    {
        string captain = NameOf(seat.CaptainId);
        string gun = GunNameOf(seat.WeaponId);
        _nameLabel.Text = ClassNameOf(seat.ClassId);
        _roleLabel.Text = $"{captain}'s ship";
        _descLabel.Text = $"You are its gunner at {CrewStore.SeatId(seat.SeatIndex)}. {captain} launches and flies.";
        if (_crewPreviewClass != seat.ClassId)
        {
            _crewPreviewClass = seat.ClassId;
            _preview.ShowShip(_defs, seat.ClassId, turretsOnly: true);
        }

        _crewSeatLine.Text = $"Gunner on {captain}'s {_nameLabel.Text}, {CrewStore.SeatId(seat.SeatIndex)}";
        _seatName.Text = $"{CrewStore.SeatId(seat.SeatIndex)}, {gun}";
        // Docked is also a ship that came back in: its crew stays seated.
        _seatStatus.Text =
            seat.ShipId != 0 ? $"{captain} is flying." : $"Docked. When {captain} launches, you take the gun.";

        CrewStore.CrewSeat[] seats = _world.Crew.ShipOf(seat.CaptainId) is CrewStore.CrewShip r ? r.Seats : [];
        _crewCount.Text = $"{CrewStore.MannedCount(seats)} of {seats.Length} manned";
        Empty(_crewList);
        int me = _net.LocalClientId;
        foreach (CrewStore.CrewSeat s in seats)
            _crewList.AddChild(
                new PartRow(
                    GunNameOf(s.WeaponId),
                    CrewStore.SeatId(s.SeatIndex),
                    s.GunnerId == me ? "You"
                        : s.IsOpen ? "Open"
                        : NameOf(s.GunnerId),
                    s.IsOpen ? DesignTokens.Text2 : DesignTokens.TextHi
                )
                {
                    Pickable = false,
                    Selected = s.GunnerId == me,
                }
            );
    }

    // ---- seat actions --------------------------------------------------------

    private void OnSeatJoin(int captainId, byte seatIndex)
    {
        if (!SeatClickAllowed())
            return;
        _net.SendCrewSeat(1, captainId, seatIndex);
    }

    private void OnLeaveCrew()
    {
        if (_world.Crew.SeatOf(_net.LocalClientId) is not CrewStore.MySeat seat || !SeatClickAllowed())
            return;
        _net.SendCrewSeat(0, seat.CaptainId, seat.SeatIndex);
    }

    private bool SeatClickAllowed()
    {
        ulong now = Time.GetTicksMsec();
        if (now < _seatClickReadyMs)
            return false;
        _seatClickReadyMs = now + 500;
        return true;
    }

    // ---- hangar intent -------------------------------------------------------

    // Whether we are a GUNNER rather than a captain right now — the same condition RefreshCrewViews
    // drives `_crewMode` from, asked directly because the mode itself lags it by one repaint. A
    // freshly-built hangar selects a hull (and would advertise it) in the _Process BEFORE the first
    // crew refresh flips the mode, so a gunner whose captain just docked — the hangar re-opens with
    // the seat still held (v42 slice 2b) — would advertise a hull of their own for one round trip and
    // retract it a frame later. Gating the send on the seat, not on the painted mode, never sends it.
    private bool Crewing =>
        _crewMode
        || (
            _net != null
            && _world != null
            && _world.Ships.LocalShip == null
            && _world.Crew.SeatOf(_net.LocalClientId) != null
        );

    // Advertise (or retract) the hull we intend to launch so teammates can claim its stations. Only a
    // pilot who is actually picking a ship advertises: a browse-while-flying hangar (F4) must not
    // dissolve the crew of the ship we're flying.
    private void SendHangarIntent(bool retract = false)
    {
        if (_net == null || _world == null || !OpenedForSpawn || _world.Ships.LocalShip != null)
            return;
        if (retract || Crewing || _classId is not byte classId || _defs.GetHardpoints(classId) is not List<HardpointDef> hps)
        {
            if (!_intentAdvertised)
                return;
            _net.SendHangarIntent(0xFF, Array.Empty<(byte, uint)>());
            _intentAdvertised = false;
            return;
        }
        _net.SendHangarIntent(classId, _state.TurretPicksFor(classId, hps));
        _intentAdvertised = true;
    }

    // ---- lookups -------------------------------------------------------------

    private void OnLobbyChanged() => _crewDirty = true; // a callsign resolved — repaint the crew names

    // Callsign for a client id from the lobby roster (crew frames carry ids only) — the Scoreboard's
    // live-cell lookup. Falls back to the raw id so a row never reads blank.
    private string NameOf(int clientId)
    {
        foreach (LobbyPlayer p in _net.LobbyPlayers)
            if (p.Id == clientId && !string.IsNullOrEmpty(p.Name))
                return p.Name;
        return $"#{clientId}";
    }

    private string GunNameOf(uint weaponId) => _defs.GetWeapon(weaponId)?.Name ?? "—";

    private string ClassNameOf(byte classId) =>
        _defs.TryGetShipDef(classId, out ShipClassDef d) ? d.Name : $"Class {classId}";

    // =====================================================================
    //  --crew-demo=captain:<dir> / --crew-demo=gunner:<dir> — the TWO-CLIENT crew harness.
    //
    //  The single-client --hangar-demo can't prove a crew: a seat needs a second pilot. These two
    //  roles are the halves of one scripted run against a shared server (same team via AUTOFLY_TEAM,
    //  both raising deploy intent through ShipController's demo path). The captain researches the
    //  bomber, assigns a turret gun and launches once a seat is manned; the gunner waits for the
    //  advertisement, claims T1 from the Crewed ships list and rides along. Every step drives the
    //  REAL widgets through Input.ParseInputEvent, exactly like RunDemo, and each side snapshots its
    //  own directory. Wait steps re-enter themselves until a server frame satisfies them, so the two
    //  processes need no clock coupling — only a timeout that snaps the stall before quitting.
    // =====================================================================

    private enum CrewDemoRole
    {
        None,
        Captain,
        Gunner,
    }

    private CrewDemoRole _crewDemoRole;

    // --turret-test=captain|gunner|auto (scripts/turret-test.ps1): the SAME two roles, but as a
    // feel-testing rig rather than a screenshot run — no snapshots, no scripted sweep, nobody leaves.
    // The captain launches the bomber and sits still; the gunner claims T1 and the mouse is the
    // human's (auto: TurretTestProbe scripts it and quits with a verdict). The launcher pre-unlocks
    // the bomber (faction `base-techs`), so the 120 s research is skipped when it isn't needed.
    private bool _turretTest;
    private bool _turretTestAuto;
    private double _crewDemoHold; // seconds spent re-entering the current wait step
    private bool _rideShotsScheduled;

    private const byte DemoBomberClass = (byte)ShipClass.Bomber;

    private void ParseCrewDemoArg(string spec)
    {
        int colon = spec.IndexOf(':');
        if (colon <= 0)
        {
            GD.PrintErr($"CREW_DEMO: expected --crew-demo=captain|gunner:<dir>, got '{spec}'");
            return;
        }
        string role = spec[..colon];
        _demoDir = spec[(colon + 1)..];
        _crewDemoRole = role switch
        {
            "captain" => CrewDemoRole.Captain,
            "gunner" => CrewDemoRole.Gunner,
            _ => CrewDemoRole.None,
        };
        if (_crewDemoRole == CrewDemoRole.None)
            GD.PrintErr($"CREW_DEMO: unknown role '{role}' (expected captain|gunner)");
    }

    private void ParseTurretTestArg(string role)
    {
        _turretTest = true;
        _turretTestAuto = role == "auto";
        _crewDemoRole = role switch
        {
            "captain" => CrewDemoRole.Captain,
            "gunner" or "auto" => CrewDemoRole.Gunner,
            _ => CrewDemoRole.None,
        };
        if (_crewDemoRole == CrewDemoRole.None)
        {
            _turretTest = false;
            GD.PrintErr($"TURRET_TEST: unknown role '{role}' (expected captain|gunner|auto)");
        }
    }

    private void RunCrewDemo(double delta)
    {
        _demoWait -= delta;
        if (_demoWait > 0 || _classId == null)
            return;
        _demoWait = _turretTest ? 0.4 : 0.8;
        if (_turretTest && _crewDemoRole == CrewDemoRole.Captain)
            RunTurretTestCaptain();
        else if (_turretTest)
            RunTurretTestGunner();
        else if (_crewDemoRole == CrewDemoRole.Captain)
            RunCaptainDemo();
        else
            RunGunnerDemo();
    }

    // ---- turret-test roles (the quick path: no shots, no gun re-assignment) ----

    private void RunTurretTestCaptain()
    {
        switch (_demoStep++)
        {
            // Pre-unlocked by the launcher's content; otherwise research it the way the crew demo does.
            case 0:
                if (BomberUnlocked())
                    _demoStep = 4;
                else
                    ClickTab("Research");
                break;
            case 1:
                ClickResearchNode();
                break;
            case 2:
                ClickAuthorize();
                _demoWait = 1.5;
                break;
            case 3:
                CrewWaitFor(BomberUnlocked(), 180, "bomber-research");
                break;
            case 4:
                ClickTab("Hangar");
                break;
            case 5:
                ClickShipTileOfClass(DemoBomberClass);
                break;
            case 6:
                CrewWaitFor(MannedSeatCount() > 0, 300, "gunner-never-joined");
                break;
            case 7:
                GD.Print("TURRET_TEST: station manned — launching");
                ClickAt(_launch.GetGlobalRect().GetCenter());
                break;
        }
    }

    private int _joinAttempts;

    private void RunTurretTestGunner()
    {
        switch (_demoStep++)
        {
            case 0:
                CrewWaitFor(OpenSeatOffered(), 300, "no-seat-offered");
                break;
            // The Crewed ships card is rebuilt on the roster frame that offered the seat; its Join
            // button has no settled rect until the next layout pass, so give it a beat before clicking.
            case 1:
                _demoWait = 1.0;
                break;
            // The rig tests AIMING, not the hangar's widgets, so the seat is claimed through the same
            // handler the Join button raises rather than through a synthetic click (which proved
            // layout-fragile here; --crew-demo still covers the real button).
            case 2:
                JoinFirstOpenSeat();
                _demoWait = 1.5;
                break;
            // A request the server dropped (e.g. the captain re-advertised) is simply retried.
            case 3:
                if (_crewMode && _world.Crew.SeatOf(_net.LocalClientId) != null)
                {
                    GD.Print("TURRET_TEST: seated — waiting for the captain to launch");
                    break;
                }
                if (++_joinAttempts >= 10)
                {
                    GD.PrintErr("TURRET_TEST: FAIL — the seat was never granted");
                    GetTree().Quit(1);
                    break;
                }
                _demoStep = OpenSeatOffered() ? 2 : 0;
                break;
        }
    }

    private void JoinFirstOpenSeat()
    {
        int me = _net.LocalClientId;
        foreach (CrewStore.CrewShip ship in _world.Crew.Ships)
        {
            if (ship.CaptainId == me || !ship.Docked)
                continue;
            foreach (CrewStore.CrewSeat seat in ship.Seats)
                if (seat.IsOpen)
                {
                    GD.Print($"TURRET_TEST: claiming {CrewStore.SeatId(seat.SeatIndex)} on captain {ship.CaptainId}'s hull");
                    OnSeatJoin(ship.CaptainId, seat.SeatIndex);
                    return;
                }
        }
    }

    // The ride started (this hangar is closing): hand the rest to TurretTestProbe, which lives on the
    // tree root — it draws the aim readout and, in auto mode, scripts the mouse and quits.
    private void TurretTestAfterRideStart()
    {
        if (!_turretTest || _crewDemoRole != CrewDemoRole.Gunner || _rideShotsScheduled)
            return;
        if (_world == null || !_world.Ships.Riding)
            return;
        _rideShotsScheduled = true;
        GD.Print("TURRET_TEST: riding — the gun is yours");
        GetTree().Root.AddChild(new TurretTestProbe { Auto = _turretTestAuto });
    }

    // Hold the current step until `ready`, re-entering it every 0.4 s. Returns true once satisfied;
    // on timeout it snaps the stall and quits so a two-process run can never hang a window.
    private bool CrewWaitFor(bool ready, double limitSeconds, string timeoutShot)
    {
        if (ready)
        {
            _crewDemoHold = 0;
            return true;
        }
        _demoStep--; // stay on this step
        _demoWait = 0.4;
        _crewDemoHold += 0.4;
        if (_crewDemoHold > limitSeconds)
        {
            GD.PrintErr($"CREW_DEMO: timed out waiting ({timeoutShot})");
            Snap(timeoutShot);
            GetTree().Quit(_turretTest ? 1 : 0);
        }
        return false;
    }

    // ---- captain ------------------------------------------------------------

    private void RunCaptainDemo()
    {
        switch (_demoStep++)
        {
            // Research the bomber — the only hull in the stock tree with turret stations that a solo
            // team can unlock (we are the commander, so AUTHORIZE is ours to click).
            case 0:
                ClickTab("Research");
                break;
            case 1:
                ClickResearchNode();
                break;
            case 2:
                ClickAuthorize();
                _demoWait = 1.5;
                break;
            case 3:
                CrewWaitFor(BomberUnlocked(), 90, "c9-timeout");
                break;
            case 4:
                ClickTab("Hangar");
                break;
            case 5:
                ClickShipTileOfClass(DemoBomberClass);
                break;
            // Its turret stations are in the left column, with a diamond for each on the ship.
            case 6:
                Snap("c1-turret-stations");
                break;
            case 7:
                ClickTurretRow(0);
                break;
            case 8:
                break;
            case 9:
                Snap("c2-turret-arsenal");
                break;
            case 10:
                ClickArsenalAssignRow(1); // second gun the station accepts (PW Mini-Gun 1)
                break;
            case 11:
                Snap("c3-assigned");
                break;
            // Now wait for the gunner client to claim a seat — the whole point of the run.
            case 12:
                CrewWaitFor(MannedSeatCount() > 0, 120, "c9-timeout");
                break;
            case 13:
                break;
            case 14:
                Snap("c4-station-manned");
                break;
            case 15:
                _demoLaunched = true;
                ClickAt(_launch.GetGlobalRect().GetCenter());
                break;
            // Only reached if the spawn never landed — the ship spawning closes this screen and
            // DemoAfterLaunch takes the final shot instead.
            case 16:
                Snap("c8-launch-stuck");
                GetTree().Quit();
                break;
        }
    }

    private bool BomberUnlocked() =>
        _world.TeamState.CheckSpawnGate(Team, DemoBomberClass) != TeamStateStore.SpawnGate.Locked;

    private int MannedSeatCount() =>
        _world.Crew.ShipOf(_net.LocalClientId) is CrewStore.CrewShip s ? CrewStore.MannedCount(s) : 0;

    private void ClickShipTileOfClass(byte classId)
    {
        foreach ((byte id, ShipTile row) in _shipTiles)
            if (id == classId && row.Visible)
            {
                ScrollAndClick(row);
                return;
            }
        GD.PrintErr($"CREW_DEMO: no ship of class {classId} in the list");
    }

    private void ClickTurretRow(int idx) =>
        ClickSlot(
            new Slot(
                SlotKind.Turret,
                _slotRows.Keys.Where(s => s.Kind == SlotKind.Turret).Select(s => s.Id).ElementAtOrDefault(idx)
            )
        );

    // Click the Nth part offered for the picked slot.
    private void ClickArsenalAssignRow(int idx)
    {
        if (_options.GetChildren().OfType<ListRow>().ElementAtOrDefault(idx) is { } row)
            ClickAt(row.GetGlobalRect().GetCenter());
        else
            GD.PrintErr($"CREW_DEMO: no part {idx} offered for the station");
    }

    // ---- gunner -------------------------------------------------------------

    private void RunGunnerDemo()
    {
        switch (_demoStep++)
        {
            case 0:
                CrewWaitFor(OpenSeatOffered(), 90, "g9-timeout");
                break;
            case 1:
                Snap("g1-crewed-ships");
                // A beat before claiming: the captain advertises the hull as soon as they select it,
                // so without this the join can land BEFORE they finish assigning the station's gun and
                // the crewing view opens on the authored default.
                _demoWait = 3.0;
                break;
            case 2:
                ClickFirstJoin();
                break;
            case 3:
                CrewWaitFor(_crewMode && _world.Crew.SeatOf(_net.LocalClientId) != null, 30, "g9-timeout");
                break;
            case 4:
                Snap("g2-crewing-view");
                break;
            // The captain launches → the seat binds to a live ship → ShipRenderer starts riding and the
            // Hud frees this screen. The ride-along shots are taken from the surviving tree in
            // DemoAfterRideStart (this node is gone by then).
            case 5:
                CrewWaitFor(_world.Ships.Riding, 90, "g9-timeout");
                break;
            case 6:
                Snap("g8-ride-stuck");
                GetTree().Quit();
                break;
        }
    }

    // A teammate is advertising a docked crewable hull with at least one open station.
    private bool OpenSeatOffered()
    {
        int me = _net.LocalClientId;
        foreach (CrewStore.CrewShip s in _world.Crew.Ships)
        {
            if (s.CaptainId == me || !s.Docked)
                continue;
            foreach (CrewStore.CrewSeat seat in s.Seats)
                if (seat.IsOpen)
                    return true;
        }
        return false;
    }

    private void ClickFirstJoin()
    {
        if (_sidebar.DemoFirstJoinCenter() is Vector2 c)
            ClickAt(c);
        else
            GD.PrintErr("CREW_DEMO: no ＋ JOIN button in the CREWED SHIPS list");
    }

    // The gunner's hangar closed itself because the ride started: capture the flight view (camera
    // chasing the captain's hull + the GunnerStrip) from the surviving tree, twice, then quit.
    private void DemoAfterRideStart()
    {
        if (_crewDemoRole != CrewDemoRole.Gunner || _demoDir is not string dir || _rideShotsScheduled)
            return;
        if (_world == null || !_world.Ships.Riding)
            return;
        _rideShotsScheduled = true;
        SceneTree tree = GetTree();
        WorldRenderer world = _world; // this node is freed the moment the ride starts; the world isn't
        void Shot(double after, string name, bool quit)
        {
            SceneTreeTimer t = tree.CreateTimer(after);
            t.Timeout += () =>
            {
                tree.Root.GetTexture().GetImage().SavePng($"{dir}/{name}.png");
                GD.Print($"HANGAR_DEMO_SHOT:{name}");
                if (quit)
                    tree.Quit();
            };
        }
        void Say(string tag)
        {
            var tc = tree.Root.GetNodeOrNull<TurretController>("Main/TurretController");
            GD.Print($"CREW_DEMO[{tag}]: {TurretController.Describe(tc)}");
        }
        // CAPTAIN PROMOTION (v42 crews): the one readout that proves the RIDING → FLYING hand-over.
        // Every flag the transition has to move is on one line: the hull we now predict, the ride that
        // ended, the seat that let go, whether the spawn hangar flashed back open, and where the camera
        // landed (both gun-cam first person and the pilot's cockpit must read false right after —
        // the promoted pilot inherits their normal chase view, no launch cinematic).
        void Readout(string tag)
        {
            ulong local = world.Ships.LocalShip?.ShipId ?? 0;
            GD.Print(
                $"CREW_DEMO[{tag}]: local={local} riding={world.Ships.RidingShipId} "
                    + $"seat={TurretController.Active} flying={local != 0} hangar={Active} "
                    + $"cam={CameraRig.FirstPersonActive}/{CameraRig.TurretFirstPerson}"
            );
        }
        SceneTreeTimer drive = tree.CreateTimer(2.0);
        drive.Timeout += () => TurretController.DemoDrive = true; // slice 2: sweep the gun and hold fire
        Shot(1.5, "g3-riding", false);
        // Traverse: sample the actual-vs-desired gap shortly after the sweep starts, then at the pole.
        SceneTreeTimer s3 = tree.CreateTimer(2.6);
        s3.Timeout += () => Say("g3+0.6s");
        Shot(4.0, "g4a-through-pole", false);
        SceneTreeTimer s4 = tree.CreateTimer(4.1);
        s4.Timeout += () => Say("g4a");
        Shot(5.5, "g4-riding-later", false);
        SceneTreeTimer s5 = tree.CreateTimer(5.6);
        s5.Timeout += () => Say("g4");
        // Wind the wheel in past the tightest gun cam: the gunner sits INSIDE the turret for g5.
        SceneTreeTimer inside = tree.CreateTimer(6.5);
        inside.Timeout += () =>
            Input.ParseInputEvent(new InputEventMouseButton { ButtonIndex = MouseButton.WheelDown, Pressed = true });
        Shot(9.0, "g5-firing", false);
        SceneTreeTimer s6 = tree.CreateTimer(9.1);
        s6.Timeout += () => Say("g5");
        // CAPTAIN PROMOTION (v42 crews). Both clients hang their timers off the SAME event — the
        // captain's launch, which is what starts this ride — so these offsets are directly comparable
        // with the captain's, except that DemoAfterLaunch wraps its Later() steps in a 1 s settle
        // timer. The captain's Later(10.0) leave therefore lands at launch+11 s, so g6 at 13.5 s sits
        // 2.5 s past it: comfortably clear of the MsgBye → promote → YouAre + snapshot round trip
        // while still inside the crew demo's 240 s failsafe.
        Shot(13.5, "g6-promoted", false);
        SceneTreeTimer s7 = tree.CreateTimer(13.6);
        s7.Timeout += () =>
        {
            Readout("g6-promoted");
            Say("g6");
        };
        // …and again once the promoted pilot has actually been flying for a couple of seconds, so the
        // shot shows a settled cockpit rather than the first frame after the hand-over.
        Shot(16.0, "g7-flying", false);
        SceneTreeTimer s8 = tree.CreateTimer(16.1);
        s8.Timeout += () =>
        {
            Readout("g7-flying");
            tree.Quit();
        };
    }
}
