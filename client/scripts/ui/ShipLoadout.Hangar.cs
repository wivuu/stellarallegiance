using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;

namespace StellarAllegiance.Ui;

// ── THE HANGAR PAGE ──────────────────────────────────────────────────────────
// The ships to fly on the right, the picked one in the 3D hangar with its name and statistics under it. The middle is the
// loadout page's too. Below: the --hangar-demo harness, the shade over the 3D view, and the marks on the ship.
public partial class ShipLoadout
{
    private readonly List<(byte ClassId, ShipRow Row)> _shipRows = [];
    private readonly VBoxContainer _shipList = Rows();
    private int _builtShipCount = -1;
    private long _shipRowsSig = long.MinValue;

    private Control _shipColumn = null!;
    private Control _shipHeader = null!; // its name between two arrows, on the loadout page
    private Control _shipInfo = null!; // its name, role and description, on the hangar page
    private readonly Label _headerName = UiKit.MakeLabel("", UiKit.TextStyle.Hero);
    private readonly Label _nameLabel = UiKit.MakeLabel("", UiKit.TextStyle.Display);
    private readonly Label _roleLabel = UiKit.MakeLabel("", UiKit.TextStyle.Label);
    private readonly Label _descLabel = UiKit.MakeLabel("");
    private LoadoutPreview _preview = null!;
    private HangarShade _previewShade = null!;
    private HardpointMarkerOverlay _markers = null!;

    // Everything of the two pages with the ship in the room: [ middle | the page's right column ]. The loadout page's left
    // column and its strip along the bottom go beside and below that, into the frame.
    private Control BuildHangarContent()
    {
        // The hangar fills the screen, behind the bars and columns.
        _preview = new LoadoutPreview();
        _preview.Init(_defs, _world);
        _preview.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _previewShade = new HangarShade();
        _previewShade.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(_preview);
        AddChild(_previewShade);
        MoveChild(_preview, 1); // over the plain background
        MoveChild(_previewShade, 2);

        _body.AddChild(BuildWeaponsColumn());
        _body.MoveChild(_weaponsColumn, 0);
        _rows.AddChild(BuildPartStrip());
        _rows.MoveChild(_partStrip, _launchBar.GetIndex());

        var content = new HBoxContainer();
        content.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        content.AddThemeConstantOverride("separation", 0);
        content.AddChild(BuildMiddle());
        content.AddChild(BuildShipColumn());
        content.AddChild(BuildEquipColumn());
        content.AddChild(_crewColumn = BuildCrewColumn());
        return content;
    }

    private Control BuildMiddle()
    {
        var pad = new MarginContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        pad.AddThemeConstantOverride("margin_left", 20);
        pad.AddThemeConstantOverride("margin_right", 20);
        pad.AddThemeConstantOverride("margin_bottom", 6);
        var col = Rows();
        col.AddThemeConstantOverride("separation", 12);
        pad.AddChild(col);

        var header = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        _headerName.CustomMinimumSize = new Vector2(340, 0);
        _headerName.HorizontalAlignment = HorizontalAlignment.Center;
        header.AddChild(Arrow(UiIcons.Left, -1));
        header.AddChild(_headerName);
        header.AddChild(Arrow(UiIcons.Right, 1));
        col.AddChild(_shipHeader = header);

        // The gap where the ship shows through from behind. It takes the preview's input and draws the marks.
        _markers = new HardpointMarkerOverlay
        {
            SizeFlagsVertical = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0, 240),
        };
        _markers.Init(_preview, IsSlotFilled, TurretMarkerFor);
        _preview.Gap = _markers;
        _previewShade.Clear = _markers;
        _preview.HardpointClicked += OnMountClicked;
        col.AddChild(_markers);

        var info = Rows();
        info.AddThemeConstantOverride("separation", 0);
        foreach (Label l in new[] { _roleLabel, _nameLabel, _descLabel })
        {
            l.HorizontalAlignment = HorizontalAlignment.Center;
            info.AddChild(l);
        }
        _descLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _descLabel.CustomMinimumSize = new Vector2(0, 48); // two lines, so that nothing jumps from ship to ship
        col.AddChild(_shipInfo = info);
        col.AddChild(BuildStatistics());
        return pad;

        FlatButton Arrow(Texture2D icon, int step)
        {
            var b = UiKit.MakeButton("", () => StepShip(step), ButtonVariant.Icon);
            b.Symbol = icon;
            b.FocusMode = FocusModeEnum.None;
            return b;
        }
    }

    private Control BuildShipColumn()
    {
        _shipList.AddChild(new PartRow("Waiting for the ships…", "", dim: true) { Pickable = false });
        return _shipColumn = SideColumn(Section("Ships", _shipList, UiKit.MakeLabel("Cost", UiKit.TextStyle.Label)));
    }

    private void BuildShipRows(List<ShipClassDef> ships)
    {
        Empty(_shipList);
        _shipRows.Clear();
        foreach (ShipClassDef def in ships)
        {
            byte classId = def.ClassId;
            var row = new ShipRow(def.Name, FlavorOf(classId).Role, def.Cost);
            row.Picked += () => SelectShip(classId);
            _shipList.AddChild(row);
            _shipRows.Add((classId, row));
        }
        _shipRowsSig = long.MinValue;
    }

    // The list has only what can fly from here: hulls the team has unlocked (a better model takes the place of the one it
    // replaces) and the picked base can launch. One the team can't afford now stays: credits come and go.
    private bool Listed(byte classId) =>
        _defs.Offered(Team, classId, _world.TeamState)
        && (_sidebar.SelectedBaseId == 0 || _defs.HullMayLaunchFrom(classId, _sidebar.SelectedBaseType));

    private void RefreshShipRows(byte team)
    {
        byte selBaseType = _sidebar.SelectedBaseType;
        bool haveBase = _sidebar.SelectedBaseId != 0;
        long sig = team + 1L + (long)_world.TeamState.Credits(team) * 131L + (haveBase ? (selBaseType + 2L) * 65537L : 0L);
        foreach (var (classId, _) in _shipRows)
            if (_world.TeamState.CheckSpawnGate(team, classId) == TeamStateStore.SpawnGate.Locked)
                sig ^= (long)(classId + 1) * 1000003L;
        if (sig == _shipRowsSig)
            return;
        _shipRowsSig = sig;

        int number = 0;
        foreach (var (classId, row) in _shipRows)
        {
            row.Visible = Listed(classId);
            if (!row.Visible)
                continue;
            row.Number = ++number <= 9 ? number : 0;
            row.TooDear = _world.TeamState.CheckSpawnGate(team, classId) == TeamStateStore.SpawnGate.TooPoor;
        }

        // The picked hull can go under us: another base was picked, a better model was researched, or the last ship of an
        // earlier match turned out to be locked. Its best model then, else the hull the screen would open on.
        if (_classId is byte sel && !Listed(sel))
        {
            byte next = _defs.BestHullOf(team, sel, _world.TeamState);
            if (!Listed(next))
                next = DefaultShipClassId(_defs.BuildableShips());
            if (Listed(next))
                SelectShip(next);
        }
    }

    // ---- --hangar-demo=<dir>: scripted self-drive for screenshot verification --------
    // Synthesizes real mouse events through Input.ParseInputEvent (the normal viewport
    // input pipeline — SubViewport routing, drag/click logic, the hardpoint raycast, the
    // Control buttons), snapshotting after each step. Pair with --hangar; quits when done.

    private string? _demoDir;
    private int _demoStep;
    private double _demoWait = 1.2; // let the first hull + defs settle

    private void RunDemo(double delta)
    {
        _demoWait -= delta;
        if (_demoWait > 0 || _classId == null)
            return;
        _demoWait = 0.8;
        switch (_demoStep++)
        {
            case 0:
                Snap("01-open");
                break;
            case 1:
                ClickShipRow(1);
                break;
            case 2:
                ClickSidebarBase(0);
                break;
            case 3:
                Snap("02-card-and-base");
                break;
            case 4:
                DragPreview(new Vector2(150, -40));
                break;
            case 5:
                Snap("03-rotated");
                break;
            // A mount on the ship leads to the loadout page, where the unresearched heavy cannon is not offered at all.
            case 6:
                ClickFirstMarker();
                break;
            case 7:
                Snap("04-slot-selected");
                break;
            case 8:
                ClickArsenalRow();
                break;
            case 9:
                Snap("05-equipped");
                break;
            case 10:
                ClickFirstCargoPlus();
                break;
            case 11:
                ClickFirstCargoPlus();
                break;
            case 12:
                Snap("06-overcap");
                break;
            case 13:
                ClickAt(_reset.GetGlobalRect().GetCenter());
                break;
            case 14:
                Snap("07-reset");
                break;
            // Research tab: switch to it, pick the first available node, authorize it (we are solo =
            // commander), watch it complete, then confirm the bomber unlocks back in the hangar.
            case 15:
                ClickTab("Research");
                break;
            case 16:
                Snap("08-research-tab");
                break;
            case 17:
                ClickResearchNode();
                break;
            case 18:
                Snap("09-node-detail");
                break;
            case 19:
                ClickAuthorize();
                _demoWait = 1.5;
                break; // let the MsgResearchState frame land
            case 20:
                Snap("10-authorized");
                _demoWait = 10.0;
                break; // wait out the shortened research
            case 21:
                Snap("11-complete");
                break;
            case 22:
                ClickTab("Hangar");
                break;
            case 23:
                Snap("12-bomber-unlocked");
                break;
            // Build tab: snap the construction-catalog grid, then select a card so the shared detail
            // panel fills with the always-disabled CONSTRUCTORS OFFLINE footer.
            case 24:
                ClickTab("Build");
                break;
            case 25:
                Snap("13-build-catalog");
                break;
            case 26:
                ClickBuildCard();
                break;
            case 27:
                Snap("14-build-selected");
                break;
            // Back to a weapon slot, at the end of the list of what fits: still no heavy cannon.
            case 28:
                ClickTab("Loadout");
                break;
            case 29:
                ClickFirstMarker();
                break;
            case 30:
                ScrollArsenalToEnd();
                break;
            case 31:
                Snap("15-arsenal-bottom");
                break;
            // A ship with a cloak (found by content, so a reorder of the hulls can't pick the wrong one): its cloak and the
            // shimmer on the ship, then its shield.
            case 32:
                ClickTab("Hangar");
                _demoWait = 0.4;
                GetTree().CreateTimer(0.2).Timeout += ClickShipRowWithCloak;
                break;
            case 33:
                ClickTab("Loadout");
                GetTree().CreateTimer(0.4).Timeout += () => ClickEquipRow(EquipmentDef.SlotCloak);
                break;
            case 34:
                Snap("16-cloak-selected");
                break;
            case 35:
                ClickArsenalRow();
                break;
            case 36:
                Snap("17-cloak-equipped");
                break;
            case 37:
                ClickEquipRow(EquipmentDef.SlotShield);
                break;
            case 38:
                Snap("18-shield-selected");
                break;
            // The room: the camera halfway to the next bay, the longest hull that fits in there, and one that
            // doesn't, which gets the plain view.
            case 39:
                ClickTab("Hangar");
                GetTree().CreateTimer(0.4).Timeout += () => ClickShipRowAtLimit(fits: true);
                _demoWait = 0.85;
                break;
            case 40:
                Snap("19-turning");
                _demoWait = 2.5;
                break;
            case 41:
                Snap("20-long-hull");
                ClickFirstMarker();
                _demoWait = 1.5;
                break;
            case 42:
                Snap("21-long-hull-mount");
                ClickTab("Hangar");
                GetTree().CreateTimer(0.4).Timeout += () => ClickShipRowAtLimit(fits: false);
                _demoWait = 1.6;
                break;
            case 43:
                Snap("22-plain-view");
                ClickShipRow(0);
                _demoWait = 1.5;
                break;
            case 44:
                Snap("23-back-in-the-room");
                _demoLaunched = true;
                ClickAt(_launch.GetGlobalRect().GetCenter());
                break;
            // Only reached if the spawn never landed — the ship spawning closes this
            // screen first and DemoAfterLaunch takes the final shot instead.
            case 45:
                Snap("25-launch-stuck");
                GetTree().Quit();
                break;
        }
    }

    private void ClickShipRowWithCloak()
    {
        foreach ((byte classId, ShipRow row) in _shipRows)
            if (row.Visible && _defs.HasEquipmentSlot(classId, EquipmentDef.SlotCloak))
            {
                ScrollAndClick(row);
                return;
            }
        GD.PrintErr("HANGAR_DEMO: no ship with a cloak slot");
    }

    // The longest hull that fits in the hangar, or the shortest that doesn't.
    private void ClickShipRowAtLimit(bool fits)
    {
        ShipRow? found = null;
        float length = 0f;
        foreach ((byte classId, ShipRow row) in _shipRows)
            if (
                row.Visible
                && _defs.TryGetShipDef(classId, out ShipClassDef def)
                && def.ModelLength <= HangarRing.MaxShipLength == fits
                && (found == null || def.ModelLength > length == fits)
            )
                (found, length) = (row, def.ModelLength);
        if (found != null)
            ScrollAndClick(found);
        else
            GD.Print($"HANGAR_DEMO: no hull listed at this base {(fits ? "fits" : "is too long for")} the hangar");
    }

    // Click a row of a list that may have to scroll for it first.
    private void ScrollAndClick(Control row)
    {
        Node? n = row.GetParent();
        while (n is not (null or ScrollContainer))
            n = n.GetParent();
        (n as ScrollContainer)?.EnsureControlVisible(row);
        GetTree().CreateTimer(0.1).Timeout += () => ClickAt(row.GetGlobalRect().GetCenter());
    }

    private void ClickSlot(Slot slot)
    {
        if (_slotRows.TryGetValue(slot, out ListRow? row))
            ScrollAndClick(row);
        else
            GD.PrintErr($"HANGAR_DEMO: no row for {slot}");
    }

    private void ClickEquipRow(byte slot) => ClickSlot(new Slot(SlotKind.Equipment, slot));

    private void ClickFirstCargoPlus()
    {
        if (_slotRows.Values.OfType<CargoRow>().FirstOrDefault() is { } row)
            ClickAt(row.More.GetGlobalRect().GetCenter());
    }

    private void ClickBuildCard()
    {
        ClickInvestment(0);
    }

    // Scroll the list of what fits to its end.
    private void ScrollArsenalToEnd()
    {
        if (_options.GetParent() is ScrollContainer sc)
            sc.ScrollVertical = (int)sc.GetVScrollBar().MaxValue;
    }

    // Click a top-bar tab button by its caption (Hangar / BUILD / RESEARCH).
    private void ClickTab(string name)
    {
        var btn = FindButtonByText(this, name);
        if (btn != null)
            ClickAt(btn.GetGlobalRect().GetCenter());
        else
            GD.PrintErr($"HANGAR_DEMO: tab '{name}' not found");
    }

    private static FlatButton? FindButtonByText(Node node, string text)
    {
        foreach (Node child in node.GetChildren())
        {
            if (child is FlatButton cb && cb.Text == text)
                return cb;
            if (FindButtonByText(child, text) is FlatButton found)
                return found;
        }
        return null;
    }

    private void ClickResearchNode()
    {
        ClickInvestment(1);
    }

    private void ClickInvestment(int tab)
    {
        if (_investmentViews[tab]?.FirstOpen is { } at)
            ClickAt(at);
        else
            GD.PrintErr($"HANGAR_DEMO: nothing to invest in on tab {tab}");
    }

    private void ClickAuthorize()
    {
        if (_investmentViews[1]?.OrderButton is { } at)
            ClickAt(at);
        else
            GD.PrintErr("HANGAR_DEMO: no order button");
    }

    private bool _demoLaunched;

    // The demo's Launch landed: this hangar was auto-closed by the Hud, so the final
    // "back in flight" frame is captured from the surviving tree, then quit.
    private void DemoAfterLaunch()
    {
        if (_demoDir is not string dir || !_demoLaunched)
            return;
        SceneTree tree = GetTree();
        SceneTreeTimer t = tree.CreateTimer(1.0);
        t.Timeout += () =>
        {
            tree.Root.GetTexture().GetImage().SavePng($"{dir}/24-after-launch.png");
            GD.Print("HANGAR_DEMO_SHOT:24-after-launch");
            if (_crewDemoRole != CrewDemoRole.Captain)
            {
                tree.Quit();
                return;
            }
            // The crew harness's GUNNER shoots the ride-along after this launch. A captain that quit
            // here would leave the lobby roster (and the ship behind in reconnect grace), so every
            // gunner-side callsign would fall back to the raw client id. Stay connected until the
            // other client has taken its shots.
            // Slice 2: the gunner starts sweeping + firing ~2 s into the ride; catch the barrel and
            // the rebuilt turret bolts from the captain's chase cam, with the client's turret readout.
            ulong mine = _world?.Ships.LocalShip?.ShipId ?? 0;
            WorldRenderer? world = _world;
            void Later(double after, string name, bool leave)
            {
                SceneTreeTimer lt = tree.CreateTimer(after);
                lt.Timeout += () =>
                {
                    tree.Root.GetTexture().GetImage().SavePng($"{dir}/{name}.png");
                    GD.Print($"HANGAR_DEMO_SHOT:{name}");
                    GD.Print($"CREW_DEMO[{name}]: {world?.Ships.TurretDebug(mine)}");
                    if (!leave)
                        return;
                    // CAPTAIN PROMOTION (v42 crews): the captain LEAVES the match rather than killing
                    // the process, so the server sees a clean MsgBye and promotes the seated gunner in
                    // the lowest station to captain of this hull. QuitGracefully is the existing
                    // graceful path (Bye → 0.3 s drain → quit); a bare tree.Quit() would drop the
                    // socket instead and park a 5 s reconnect-grace orphan, and the gunner would never
                    // be promoted. The gunner client's g6/g7 steps then observe the hand-over.
                    GD.Print("CREW_DEMO[c6-leaving]: captain leaving the match (MsgBye)");
                    tree.Root.GetNodeOrNull<ConnectionManager>("Main/ConnectionManager")?.QuitGracefully();
                };
            }
            Later(6.0, "c5-crew-firing", false);
            Later(10.0, "c6-crew-firing-later", true);
        };
    }

    private void Snap(string name)
    {
        if (_demoDir is null) // --turret-test runs the crew roles with no snapshot directory
            return;
        GetViewport().GetTexture().GetImage().SavePng($"{_demoDir}/{name}.png");
        GD.Print($"HANGAR_DEMO_SHOT:{name}");
    }

    private static void ClickAt(Vector2 pos)
    {
        Input.ParseInputEvent(
            new InputEventMouseButton
            {
                ButtonIndex = MouseButton.Left,
                Pressed = true,
                Position = pos,
                GlobalPosition = pos,
            }
        );
        Input.ParseInputEvent(
            new InputEventMouseButton
            {
                ButtonIndex = MouseButton.Left,
                Pressed = false,
                Position = pos,
                GlobalPosition = pos,
            }
        );
    }

    // Click the Nth ship shown in the list.
    private void ClickShipRow(int idx)
    {
        if (_shipRows.Where(s => s.Row.Visible).ElementAtOrDefault(idx).Row is { } row)
            ScrollAndClick(row);
    }

    // Click the Nth friendly base row in the CommandSidebar (guarded — none pre-world).
    private void ClickSidebarBase(int idx)
    {
        var rows = new List<Control>();
        CollectBaseRows(_sidebar, rows);
        if (idx >= 0 && idx < rows.Count)
            ClickAt(rows[idx].GetGlobalRect().GetCenter());
    }

    private static void CollectBaseRows(Node node, List<Control> outRows)
    {
        foreach (Node child in node.GetChildren())
        {
            if (child.GetType().Name == "BaseRow" && child is Control c)
                outRows.Add(c);
            CollectBaseRows(child, outRows);
        }
    }

    private void DragPreview(Vector2 total)
    {
        Vector2 c = _preview.GetGlobalRect().GetCenter();
        Input.ParseInputEvent(
            new InputEventMouseButton
            {
                ButtonIndex = MouseButton.Left,
                Pressed = true,
                Position = c,
                GlobalPosition = c,
            }
        );
        const int steps = 10;
        for (int i = 1; i <= steps; i++)
        {
            Vector2 p = c + total * i / steps;
            Input.ParseInputEvent(
                new InputEventMouseMotion
                {
                    Position = p,
                    GlobalPosition = p,
                    Relative = total / steps,
                }
            );
        }
        Vector2 end = c + total;
        Input.ParseInputEvent(
            new InputEventMouseButton
            {
                ButtonIndex = MouseButton.Left,
                Pressed = false,
                Position = end,
                GlobalPosition = end,
            }
        );
    }

    // The demo drives the WEAPON loadout, so it must skip turret stations (which are also assignable
    // markers now but open the crew-station arsenal instead of the weapon arsenal).
    private void ClickFirstMarker()
    {
        foreach (LoadoutPreview.Mount m in _preview.Mounts)
            if (m.Assignable && m.Hp.Kind == HardpointKind.Weapon && _preview.MountScreenPos(m) is Vector2 sp)
            {
                ClickAt(_preview.GetGlobalRect().Position + sp);
                return;
            }
        GD.PrintErr("HANGAR_DEMO: no assignable marker on screen");
    }

    // Put another part in the picked slot: the first that isn't in it yet.
    private void ClickArsenalRow()
    {
        if (_options.GetChildren().OfType<ListRow>().FirstOrDefault(r => !r.Selected) is { } row)
            ClickAt(row.GetGlobalRect().GetCenter());
        else
            GD.PrintErr("HANGAR_DEMO: nothing else fits the slot");
    }
}

// Darkens the hangar behind the bars and columns, so that their text stays readable, and leaves the ship clear.
public partial class HangarShade : Control
{
    private const float Side = 0.88f; // how dark, behind the columns
    private const float Top = 0.8f;
    private const float Bottom = 0.86f;
    private const float Fade = 180f; // px, into the clear part
    private const float EdgeFade = 60f; // px, to both sides of its top and bottom edge

    // The part to leave clear.
    public Control Clear = null!;

    public override void _Ready() => MouseFilter = MouseFilterEnum.Ignore;

    public override void _Process(double delta) => QueueRedraw();

    public override void _Draw()
    {
        if (Clear is not { } clear)
            return;
        var gap = new Rect2(clear.GlobalPosition - GlobalPosition, clear.Size);
        float left = gap.Position.X - 24f;
        float right = gap.End.X + 24f;
        Across(0f, left, Side, Side);
        Across(left, left + Fade, Side, 0f);
        Across(right - Fade, right, 0f, Side);
        Across(right, Size.X, Side, Side);
        Down(0f, gap.Position.Y - EdgeFade, Top, Top * 0.75f);
        Down(gap.Position.Y - EdgeFade, gap.Position.Y + EdgeFade, Top * 0.75f, 0f);
        Down(gap.End.Y - EdgeFade, gap.End.Y + EdgeFade, 0f, Bottom);
        Down(gap.End.Y + EdgeFade, Size.Y, Bottom, Bottom);

        void Across(float from, float to, float a, float b) =>
            Quad(new Vector2(from, 0f), new Vector2(from, Size.Y), new Vector2(to, Size.Y), new Vector2(to, 0f), a, b);

        void Down(float from, float to, float a, float b) =>
            Quad(new Vector2(0f, from), new Vector2(Size.X, from), new Vector2(Size.X, to), new Vector2(0f, to), a, b);

        // Darkness `a` along the first two corners and `b` along the others.
        void Quad(Vector2 p0, Vector2 p1, Vector2 p2, Vector2 p3, float a, float b)
        {
            Color from = new(DesignTokens.Void, a);
            Color to = new(DesignTokens.Void, b);
            DrawPolygon([p0, p1, p2, p3], [from, from, to, to]);
        }
    }
}

// Backdrop of the plain ship view: the design's diagonal hatch, radial glow, and sweeping scanline,
// drawn behind the (transparent-background) 3D viewport.
public partial class HoloBackdrop : Control
{
    private float _scan; // 0..1 sweep position

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        ClipContents = true;
    }

    public override void _Process(double delta)
    {
        _scan = (_scan + (float)delta / 4f) % 1.2f; // 4 s sweep + a beat off-screen
        QueueRedraw();
    }

    public override void _Draw()
    {
        // Radial glow, approximated with a few concentric alpha circles.
        var center = new Vector2(Size.X * 0.5f, Size.Y * 0.6f);
        float radius = Mathf.Min(Size.X, Size.Y) * 0.55f;
        for (int i = 3; i >= 1; i--)
            DrawCircle(center, radius * i / 3f, new Color(DesignTokens.Accent, 0.022f));

        // Diagonal hatch — the hairline blue at a whisper of alpha.
        var hatch = new Color(DesignTokens.BorderHi, 0.045f);
        for (float x = -Size.Y; x < Size.X; x += 16f)
            DrawLine(new Vector2(x, 0), new Vector2(x + Size.Y, Size.Y), hatch, 6f);

        // Scanline sweep.
        float y = _scan * Size.Y * 1.2f - Size.Y * 0.1f;
        const float band = 40f;
        for (int i = 0; i < 4; i++)
        {
            float a = 0.05f * (4 - i) / 4f;
            DrawRect(new Rect2(0, y + i * band / 4f, Size.X, band / 4f), new Color(DesignTokens.Accent, a), filled: true);
        }
    }
}

// The marks on the ship in the hangar: a dot with a tag for each gun mount and a triangle for each missile mount (filled = a
// weapon is in it, a pulsing ring = picked), a diamond with the seat and its gunner for each turret station, and faint dots
// for engines and the like. It lies
// over the 3D view and follows its camera every frame. The loadout page explains them; a gunner sees only the stations of
// their captain's ship, and clicks one to change seats or leave.
public partial class HardpointMarkerOverlay : Control
{
    public enum Mode
    {
        Hangar,
        Loadout,
        Crewing,
    }

    // How one station reads on the hull: unmanned, manned by someone else, or MINE (the seat the
    // local pilot holds). Mine is the only state that gets the accent + pulse.
    public enum TurretState
    {
        Open,
        Manned,
        Mine,
    }

    // One station's marker text: its state plus the by-line under the seat id ("You" / a callsign /
    // "Open"). The owner resolves callsigns — the overlay never touches the roster.
    public readonly record struct TurretMarker(TurretState State, string By);

    private const int TagSize = DesignTokens.CaptionSize;
    private const int BySize = DesignTokens.MicroSize;
    private const float LineStep = 18f;
    private const float Overhang = 24f; // px above and below the gap where mounts are still marked

    public Mode DisplayMode = Mode.Hangar;

    private LoadoutPreview _preview = null!;
    private Func<byte, bool> _isFilled = _ => false;
    private Func<byte, TurretMarker> _turretState = _ => new TurretMarker(TurretState.Open, "Open");

    public void Init(LoadoutPreview preview, Func<byte, bool> isFilled, Func<byte, TurretMarker>? turretState = null)
    {
        _preview = preview;
        _isFilled = isFilled;
        if (turretState != null)
            _turretState = turretState;
    }

    public override void _Ready() => MouseFilter = MouseFilterEnum.Stop;

    public override void _GuiInput(InputEvent @event)
    {
        _preview.HandleInput(@event.XformedBy(Transform2D.Identity.Translated(PreviewOffset)));
        if (@event is InputEventMouseButton or InputEventMagnifyGesture)
            AcceptEvent();
    }

    // From this control's coords to the preview's.
    private Vector2 PreviewOffset => GlobalPosition - _preview.GlobalPosition;

    public override void _Process(double delta) => QueueRedraw();

    public override void _Draw()
    {
        DrawLegend();

        if (_preview == null)
            return;
        if (_preview.CameraCaption is { Length: > 0 } caption)
            DrawCameraCaption(caption);
        foreach (LoadoutPreview.Mount m in _preview.Mounts)
        {
            if (_preview.MountScreenPos(m) is not Vector2 onPreview)
                continue;
            Vector2 sp = onPreview - PreviewOffset;
            if (sp.X < 0f || sp.X > Size.X || sp.Y < -Overhang || sp.Y > Size.Y + Overhang)
                continue; // up close, it would show on top of the columns and bars
            if (!m.Assignable)
            {
                DrawCircle(sp, 2f, new Color(DesignTokens.TextDim, 0.5f));
                continue;
            }
            if (m.Hp.Kind == HardpointKind.Turret)
                DrawStation(sp, m.Hp.Index);
            else
                DrawWeaponMount(sp, m);
        }
    }

    // What the marks mean, and what the mouse does.
    private void DrawLegend()
    {
        var at = new Vector2(14, 20);
        if (DisplayMode == Mode.Crewing)
        {
            Line("◆ Your station", DesignTokens.TextHi);
            Line("◆ Manned", DesignTokens.Text2);
            Line("◇ Open", DesignTokens.TextDim);
            Hint("Click your station to leave, an open one to change to it");
            return;
        }
        if (DisplayMode == Mode.Loadout)
        {
            if (Has(HardpointKind.Weapon, missiles: false))
                Line("● Gun mount", DesignTokens.TextHi);
            if (Has(HardpointKind.Weapon, missiles: true))
                Line("▲ Missile mount", DesignTokens.TextHi);
            if (Has(HardpointKind.Turret, missiles: false))
                Line("◆ Turret station", DesignTokens.TextHi);
            Line("· Engines and the rest", DesignTokens.Text2);
        }
        Hint($"{(_preview is { InYard: true } ? "Drag to look around" : "Drag to turn")}, scroll to zoom, click a mount");

        bool Has(HardpointKind kind, bool missiles)
        {
            if (_preview != null)
                foreach (LoadoutPreview.Mount m in _preview.Mounts)
                    if (m.Hp.Kind == kind && m.Hp.Mount == WeaponMountKind.Missile == missiles)
                        return true;
            return false;
        }

        void Line(string text, Color color)
        {
            Write(at, text, color);
            at.Y += LineStep;
        }

        void Hint(string text) =>
            Write(new Vector2((Size.X - HudDraw.Width(text, TagSize)) * 0.5f, Size.Y - 8f), text, DesignTokens.Text2);
    }

    // Which outside camera this is, in the top right corner of its picture.
    private void DrawCameraCaption(string caption)
    {
        float width = UiFonts.Regular.GetStringSize(caption, HorizontalAlignment.Left, -1, TagSize).X;
        var at = new Vector2(Size.X - 14f - width, 20f);
        Write(at, caption, DesignTokens.Text2);
        DrawCircle(at + new Vector2(-10f, -4f), 3f, new Color(DesignTokens.Warn, 0.4f + 0.6f * Pulse()));
    }

    // Text on the picture itself, with a dark edge: what is behind it can be bright.
    private void Write(Vector2 at, string text, Color color, int size = TagSize)
    {
        DrawStringOutline(
            UiFonts.Regular,
            at,
            text,
            HorizontalAlignment.Left,
            -1,
            size,
            6,
            new Color(DesignTokens.Void, 0.75f)
        );
        DrawString(UiFonts.Regular, at, text, HorizontalAlignment.Left, -1, size, color);
    }

    // Round for a gun, a triangle for a missile.
    private void DrawWeaponMount(Vector2 sp, LoadoutPreview.Mount mount)
    {
        bool selected = _preview.SelectedKey == mount.Key;
        bool hovered = _preview.HoverKey == mount.Key;
        bool filled = _isFilled(mount.Hp.Index);
        Color c = DesignTokens.Accent;
        float r =
            selected ? 9f
            : hovered ? 8f
            : 6.5f;
        if (selected)
        {
            // Pulsing halo, the design's saMarker glow.
            float pulse = Pulse();
            DrawCircle(sp, r + 4f + pulse * 3f, new Color(c, 0.12f + 0.10f * pulse));
        }
        Color inside = filled ? c : new Color(DesignTokens.Void, 0.75f);
        if (mount.Hp.Mount == WeaponMountKind.Missile)
        {
            float side = r * 1.1f; // looks as big as the dot
            Vector2 top = sp + new Vector2(0, -1.15f * side),
                right = sp + new Vector2(side, 0.75f * side),
                left = sp + new Vector2(-side, 0.75f * side);
            DrawColoredPolygon([top, right, left], inside);
            DrawPolyline([top, right, left, top, right], c, 2f, true); // the last side again, to close the corner
        }
        else
        {
            DrawCircle(sp, r, inside);
            DrawArc(sp, r, 0, Mathf.Tau, 24, c, 2f, true);
        }
        DrawTag(sp, r, mount.Tag, selected || hovered ? c : DesignTokens.Text2, TagSize, null, default);
    }

    // A crew-served station: a DIAMOND (the shape is what separates a station from the pilot's own
    // mounts at a glance), with the seat id and who mans it stacked underneath.
    private void DrawStation(Vector2 sp, byte index)
    {
        var key = new LoadoutPreview.MountKey(HardpointKind.Turret, index);
        bool selected = _preview.SelectedKey == key;
        bool hovered = _preview.HoverKey == key;
        TurretMarker mk = _turretState(index);
        bool mine = mk.State == TurretState.Mine;
        Color c = mk.State switch
        {
            TurretState.Mine => DesignTokens.Accent,
            TurretState.Manned => DesignTokens.Text2,
            _ => DesignTokens.TextDim,
        };
        float r =
            mine || selected ? 9f
            : hovered ? 8f
            : 7f;

        // Your own seat always pulses (it's the "you are here" marker); on the loadout page the captain's
        // SELECTED station pulses too, matching the weapon mounts' selection halo.
        if (mine || (selected && DisplayMode != Mode.Crewing))
        {
            float pulse = Pulse();
            UiDraw.Diamond(this, sp, r + 5f + pulse * 3f, new Color(c, 0.12f + 0.10f * pulse));
        }

        if (mk.State == TurretState.Open)
            DashedDiamond(sp, r, c);
        else
            UiDraw.Diamond(this, sp, r, c);

        Color tagCol =
            mine ? DesignTokens.Accent
            : selected || hovered ? DesignTokens.TextHi
            : DesignTokens.TextHi;
        DrawTag(sp, r, CrewStore.SeatId(index), tagCol, TagSize, mk.By, c);
    }

    // Hollow dashed diamond — the "open seat" outline (four dashed edges, no fill).
    private void DashedDiamond(Vector2 c, float r, Color color)
    {
        Vector2 top = c + new Vector2(0, -r),
            right = c + new Vector2(r, 0),
            bottom = c + new Vector2(0, r),
            left = c + new Vector2(-r, 0);
        DrawDashedLine(top, right, color, 1.5f, 3f);
        DrawDashedLine(right, bottom, color, 1.5f, 3f);
        DrawDashedLine(bottom, left, color, 1.5f, 3f);
        DrawDashedLine(left, top, color, 1.5f, 3f);
    }

    // The tag under a mark; `second` adds a smaller line below it.
    private void DrawTag(Vector2 sp, float r, string tag, Color color, int size, string? second, Color secondColor)
    {
        Write(sp + new Vector2(-HudDraw.Width(tag, size) * 0.5f, r + 15f), tag, color, size);
        if (!string.IsNullOrEmpty(second))
            Write(sp + new Vector2(-HudDraw.Width(second, BySize) * 0.5f, r + 29f), second, secondColor, BySize);
    }

    private static float Pulse() => 0.5f + 0.5f * Mathf.Sin(Time.GetTicksMsec() / 220f);
}
