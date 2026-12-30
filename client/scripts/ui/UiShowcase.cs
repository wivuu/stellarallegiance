using System;
using System.Linq;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Lobby;

namespace StellarAllegiance.Ui;

// Every shared part of the UI on one page, to look at and to compare screenshots of: F9 in the game, or boot with
// `--ui-showcase`. DESIGN.md has the rules. No game state.
public partial class UiShowcase : Control
{
    public override void _Ready()
    {
        SetAnchorsPreset(LayoutPreset.FullRect);
        UiFonts.EnsureLoaded();
        UiTheme.Apply(this);

        var bg = new ColorRect { Color = DesignTokens.Void };
        bg.SetAnchorsPreset(LayoutPreset.FullRect);
        AddChild(bg);

        var scroll = new ScrollContainer();
        scroll.SetAnchorsPreset(LayoutPreset.FullRect);
        AddChild(scroll);
        _scroll = scroll;

        var page = new MarginContainer();
        page.AddThemeConstantOverride("margin_left", 48);
        page.AddThemeConstantOverride("margin_right", 48);
        page.AddThemeConstantOverride("margin_top", 36);
        page.AddThemeConstantOverride("margin_bottom", 96);
        page.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        scroll.AddChild(page);

        var col = new VBoxContainer { CustomMinimumSize = new Vector2(1180, 0) };
        col.AddThemeConstantOverride("separation", 14);
        page.AddChild(col);

        Masthead(col);
        Foundations(col);
        Surfaces(col);
        Buttons(col);
        Controls(col);
        Lists(col);
        DataAndFeedback(col);
        GameElements(col);
        Research(col);
        Build(col);
        Modals(col);
        Backgrounds(col);
        ScoreboardStates(col);

        MaybeCaptureAndQuit();
    }

    private ScrollContainer? _scroll;

    // `--ui-shot[=path]` renders one frame and saves a PNG, for screenshot verification.
    // `--ui-scroll=<px>` scrolls the gallery down first so below-the-fold sections land in shot.
    // `--ui-open=settings|controls|escape|password|password-error|signin|account|browser|connect` opens that modal before the shot
    // (dialog verification).
    private void MaybeCaptureAndQuit()
    {
        string? outPath = null;
        int scrollTo = 0;
        string? openModal = null;
        foreach (string a in OS.GetCmdlineUserArgs())
        {
            if (a == "--ui-shot")
                outPath = "user://ui_showcase.png";
            else if (a.StartsWith("--ui-shot="))
                outPath = a.Substring("--ui-shot=".Length);
            else if (a.StartsWith("--ui-scroll=") && int.TryParse(a.Substring("--ui-scroll=".Length), out var px))
                scrollTo = px;
            else if (a.StartsWith("--ui-open="))
                openModal = a.Substring("--ui-open=".Length);
        }
        if (outPath == null)
            return;
        // Scroll first, then capture on a later frame so the scrolled layout is what renders.
        var scrollTimer = GetTree().CreateTimer(0.8);
        scrollTimer.Timeout += () =>
        {
            if (scrollTo > 0 && _scroll != null)
                _scroll.ScrollVertical = scrollTo;
            if (openModal == "settings")
                SettingsDialog.Open(this);
            else if (openModal == "controls")
                SettingsDialog.Open(this, 2); // CONTROLS tab — for verifying the rebind list
            else if (openModal == "escape")
                EscapeMenu.Open(this, EscapeMenu.Context.Browser);
            else if (openModal == "password")
                PasswordDialog.Open(this, "Iron Veil Bastion", _ => { });
            else if (openModal == "password-error")
                PasswordDialog.Open(this, "Iron Veil Bastion", _ => { }, refused: true);
            else if (openModal == "signin")
                SignInDialog.Open(this);
            else if (openModal == "account")
                AccountDialog.Open(this);
            else if (openModal == "browser")
                OpenBrowser(this);
            else if (openModal == "maps")
                OpenMaps(this);
            else if (openModal is "lobby" or "lobby-live")
                OpenLobby(this, live: openModal == "lobby-live");
            else if (openModal == "connect")
                DirectConnectDialog.Open(this, (_, _) => { });
            var shotTimer = GetTree().CreateTimer(0.2);
            shotTimer.Timeout += () =>
            {
                Image img = GetViewport().GetTexture().GetImage();
                img.SavePng(outPath);
                GD.Print("UI_SHOT_SAVED:" + ProjectSettings.GlobalizePath(outPath));
                GetTree().Quit();
            };
        };
    }

    private static void Masthead(VBoxContainer col)
    {
        col.AddChild(UiKit.MakeLabel("The parts of the UI", UiKit.TextStyle.Display));
        col.AddChild(UiKit.MakeLabel("F9 opens and closes this gallery. DESIGN.md has the rules.", UiKit.TextStyle.Label));
    }

    private static VBoxContainer Section(VBoxContainer parent, string heading)
    {
        var tag = new HBoxContainer();
        tag.AddThemeConstantOverride("separation", 14);
        tag.AddChild(UiKit.MakeLabel(heading, UiKit.TextStyle.Title));
        tag.AddChild(
            new ColorRect
            {
                Color = DesignTokens.BorderHi,
                CustomMinimumSize = new Vector2(0, 1),
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                SizeFlagsVertical = SizeFlags.ShrinkCenter,
            }
        );

        var spacer = new Control { CustomMinimumSize = new Vector2(0, 14) };
        parent.AddChild(spacer);
        parent.AddChild(tag);
        var body = new VBoxContainer();
        body.AddThemeConstantOverride("separation", 12);
        parent.AddChild(body);
        return body;
    }

    private static void Foundations(VBoxContainer parent)
    {
        var s = Section(parent, "Foundations");
        var swatches = new HFlowContainer();
        swatches.AddThemeConstantOverride("h_separation", 12);
        swatches.AddThemeConstantOverride("v_separation", 12);
        foreach (
            var (name, color) in new[]
            {
                ("Void", DesignTokens.Void),
                ("PanelDeep", DesignTokens.PanelDeep),
                ("Panel", DesignTokens.Panel),
                ("Hover", DesignTokens.Hover),
                ("Selected", DesignTokens.Selected),
                ("TextHi", DesignTokens.TextHi),
                ("TextIdle", DesignTokens.TextIdle),
                ("Text2", DesignTokens.Text2),
                ("TextDim", DesignTokens.TextDim),
                ("Ok", DesignTokens.Ok),
                ("Warn", DesignTokens.Warn),
                ("Danger", DesignTokens.Danger),
                ("Faction0", DesignTokens.Faction0),
                ("Faction1", DesignTokens.Faction1),
                ("FactionText0", DesignTokens.FactionText0),
                ("FactionText1", DesignTokens.FactionText1),
                ("GaugeArmor", DesignTokens.GaugeArmor),
                ("GaugeShield", DesignTokens.GaugeShield),
                ("GaugeFuel", DesignTokens.GaugeFuel),
                ("GaugeAmmo", DesignTokens.GaugeAmmo),
                ("GaugeEnergy", DesignTokens.GaugeEnergy),
            }
        )
        {
            var cell = new VBoxContainer();
            cell.AddChild(new ColorRect { Color = color, CustomMinimumSize = new Vector2(98, 44) });
            cell.AddChild(UiKit.MakeLabel(name, UiKit.TextStyle.Caption));
            swatches.AddChild(cell);
        }
        s.AddChild(swatches);

        s.AddChild(UiKit.MakeLabel("Cold Harbor", UiKit.TextStyle.Display));
        s.AddChild(UiKit.MakeLabel("Settings", UiKit.TextStyle.Hero));
        s.AddChild(UiKit.MakeLabel("Iron Coil", UiKit.TextStyle.Title, DesignTokens.FactionText0));
        s.AddChild(UiKit.MakeLabel("Lumen", UiKit.TextStyle.Name));
        s.AddChild(UiKit.MakeLabel("A fast, steady cannon that uses ammo.", UiKit.TextStyle.Body));
        s.AddChild(UiKit.MakeLabel("Alpha, 2,530 points", UiKit.TextStyle.Data));
        s.AddChild(UiKit.MakeLabel("Pilots", UiKit.TextStyle.Label));
        s.AddChild(UiKit.MakeLabel("What a setting does, under its name", UiKit.TextStyle.Caption));
        s.AddChild(UiKit.MakeLabel("Symbols come from the second font: ★ ▲ ◆ ▸ ✕", UiKit.TextStyle.Micro));
    }

    private static void Surfaces(VBoxContainer parent)
    {
        var s = Section(parent, "Surfaces");
        var row = Row(24);

        var dialog = new SoftPanel { FillOverride = DesignTokens.PanelDeep, CustomMinimumSize = new Vector2(320, 150) };
        var column = Column(6);
        column.AddChild(UiKit.MakeLabel("Leave the match?", UiKit.TextStyle.Hero));
        column.AddChild(UiKit.MakeLabel("SoftPanel as a dialog", UiKit.TextStyle.Body, DesignTokens.Text2));
        dialog.AddChild(column);
        row.AddChild(dialog);

        var section = new SectionPanel { Title = "Weapons", CustomMinimumSize = new Vector2(320, 150) };
        section.AddChild(UiKit.MakeLabel("SectionPanel: a heading and a line", UiKit.TextStyle.Body));
        row.AddChild(section);

        var well = new InsetWell { CustomMinimumSize = new Vector2(320, 150) };
        var inWell = Column(0);
        inWell.AddChild(UiKit.MakeLabel("InsetWell", UiKit.TextStyle.Body));
        inWell.AddChild(new LineDivider());
        inWell.AddChild(UiKit.MakeLabel("LineDivider between two groups", UiKit.TextStyle.Body, DesignTokens.Text2));
        well.AddChild(inWell);
        row.AddChild(well);

        s.AddChild(row);
    }

    private static void Buttons(VBoxContainer parent)
    {
        var s = Section(parent, "Buttons");
        var row = Row(8);
        var join = UiKit.MakeButton("Join", null, ButtonVariant.Primary);
        join.Keys = "Enter";
        join.TextSize = DesignTokens.TitleSize;
        join.CustomMinimumSize = new Vector2(220, 56);
        row.AddChild(join);
        row.AddChild(UiKit.MakeButton("Primary", null, ButtonVariant.Primary));
        var off = UiKit.MakeButton("Primary, off", null, ButtonVariant.Primary);
        off.Disabled = true;
        row.AddChild(off);
        var quick = UiKit.MakeButton("Quick join", null);
        quick.Keys = "J";
        row.AddChild(quick);
        row.AddChild(UiKit.MakeButton("Secondary", null));
        var chosen = UiKit.MakeButton("Selected", null);
        chosen.Selected = true;
        row.AddChild(chosen);
        var disabled = UiKit.MakeButton("Disabled", null);
        disabled.Disabled = true;
        row.AddChild(disabled);
        row.AddChild(UiKit.MakeButton("Ghost", null, ButtonVariant.Ghost));
        row.AddChild(UiKit.MakeButton("Remove", null, ButtonVariant.Danger));
        var close = UiKit.MakeButton("", null, ButtonVariant.Icon);
        close.Symbol = UiIcons.Close;
        row.AddChild(close);
        foreach (var node in row.GetChildren())
            ((Control)node).SizeFlagsVertical = SizeFlags.ShrinkCenter;
        s.AddChild(row);
    }

    private static void Controls(VBoxContainer parent)
    {
        var s = Section(parent, "Controls");
        var row = Row(24);

        var picks = new SectionPanel { Title = "Pick one", CustomMinimumSize = new Vector2(380, 0) };
        var v1 = Column(10);
        v1.AddChild(UiKit.MakeSegmented(["Hangar", "Build", "Research"], 0, null));
        v1.AddChild(Choice.Create(["Full", "Less", "Least"], 0, null));
        v1.AddChild(Choice.Create(["Off", "On"], 1, null));
        picks.AddChild(v1);
        row.AddChild(picks);

        var values = new SectionPanel { Title = "Values", CustomMinimumSize = new Vector2(400, 0) };
        var v2 = Column(14);
        v2.AddChild(UiKit.MakeSliderRow("Music", 0, 1, 0.01, 0.72, null));
        v2.AddChild(UiKit.MakeSliderRow("Mouse", 0.1, 3.0, 0.05, 1.0, null, true, v => $"{v:0.00}×"));
        v2.AddChild(UiKit.MakeCheckbox("Show locked", true, null));
        v2.AddChild(UiKit.MakeCheckbox("Show finished", false, null));
        values.AddChild(v2);
        row.AddChild(values);

        var fields = new SectionPanel { Title = "Fields and keys", CustomMinimumSize = new Vector2(380, 0) };
        var v3 = Column(12);
        v3.AddChild(new SearchField { Hint = "Search games, maps or pilots" });
        v3.AddChild(new LineEdit { Text = "Lark" });
        v3.AddChild(new KeybindRow { ActionId = "fire_primary", Display = "Fire guns" });
        var armed = new KeybindRow { ActionId = "afterburner", Display = "Afterburner" };
        v3.AddChild(armed);
        fields.AddChild(v3);
        row.AddChild(fields);

        s.AddChild(row);
        armed.SetCapturing(true); // waiting for a key
    }

    private static void Lists(VBoxContainer parent)
    {
        var s = Section(parent, "Lists");
        var list = Column(0);
        list.CustomMinimumSize = new Vector2(760, 0);
        list.SizeFlagsHorizontal = SizeFlags.ShrinkBegin;
        s.AddChild(list);

        (string Title, float Ratio)[] columns = [("Game", 26), ("Map", 24), ("State", 22), ("Pilots", 12), ("Ping", 16)];
        var heads = Row(0);
        for (int i = 0; i < columns.Length; i++)
        {
            var head = SortHeader.Create(columns[i].Title, columns[i].Ratio, () => { });
            head.Set(i == 4, false);
            heads.AddChild(head);
        }
        var headRow = new ListRow { Pickable = false, Line = false };
        headRow.AddChild(heads);
        list.AddChild(headRow);

        (string Name, string Map, string State, string Pilots, string Ping, StatusPill.Kind Kind)[] games =
        [
            ("Night Shift", "Brimstone Gambit", "Live 24:18", "11/16", "17", StatusPill.Kind.Ok),
            ("Cold Harbor", "Kestrel Cross", "Waiting to start", "8/16", "34", StatusPill.Kind.Ok),
            ("Far Lantern", "Vesper Crown", "Starts at 6 pilots", "4/16", "112", StatusPill.Kind.Warn),
            ("Test Range", "Brimstone Gambit", "Empty", "0/8", "146", StatusPill.Kind.Danger),
        ];
        var rows = new System.Collections.Generic.List<ListRow>();
        foreach (var game in games)
        {
            var row = new ListRow { CustomMinimumSize = new Vector2(0, 54), Selected = rows.Count == 1 };
            var cells = Row(0);
            void Cell(Control cell)
            {
                cell.SizeFlagsHorizontal = SizeFlags.ExpandFill;
                cell.SizeFlagsStretchRatio = columns[cells.GetChildCount()].Ratio;
                cell.SizeFlagsVertical = SizeFlags.ShrinkCenter;
                cells.AddChild(cell);
            }
            Cell(UiKit.MakeLabel(game.Name, UiKit.TextStyle.Name));
            Cell(UiKit.MakeLabel(game.Map));
            Cell(UiKit.MakeLabel(game.State));
            Cell(UiKit.MakeLabel(game.Pilots));
            var ping = new StatusPill();
            ping.Configure(game.Ping, game.Kind);
            Cell(ping);
            row.AddChild(cells);
            row.Picked += () =>
            {
                foreach (var other in rows)
                    other.Selected = other == row;
            };
            rows.Add(row);
            list.AddChild(row);
        }
    }

    private static void DataAndFeedback(VBoxContainer parent)
    {
        var s = Section(parent, "Values and states");
        var row = Row(24);

        var stats = new SectionPanel { Title = "Values", CustomMinimumSize = new Vector2(320, 0) };
        var scol = Column(14);
        var statRow = Row(10);
        foreach (
            var (value, name, color) in new (string, string, Color?)[]
            {
                ("14", "Kills", null),
                ("7", "Assists", null),
                ("2", "Deaths", DesignTokens.Danger),
            }
        )
        {
            var stat = new StatReadout { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            stat.Set(value, name, color);
            statRow.AddChild(stat);
        }
        scol.AddChild(statRow);
        var hull = new SegmentedBar { Segments = 10, Fill = DesignTokens.GaugeArmor };
        hull.Set(8);
        scol.AddChild(hull);
        stats.AddChild(scol);
        row.AddChild(stats);

        var states = new SectionPanel { Title = "States", CustomMinimumSize = new Vector2(220, 0) };
        var pcol = Column(8);
        foreach (
            var (text, kind, pulse) in new[]
            {
                ("Ready", StatusPill.Kind.Ok, false),
                ("Away", StatusPill.Kind.Warn, false),
                ("Missile lock", StatusPill.Kind.Danger, true),
                ("Connecting", StatusPill.Kind.Accent, true),
                ("Not ready", StatusPill.Kind.Neutral, false),
            }
        )
        {
            var pill = new StatusPill();
            pill.Configure(text, kind, pulse);
            pcol.AddChild(pill);
        }
        states.AddChild(pcol);
        row.AddChild(states);

        var feedback = Column(12);
        feedback.CustomMinimumSize = new Vector2(380, 0);
        var alert = new AlertBox();
        alert.Configure("Garrison under attack", "Brimstone, armor 41%, 3 enemies", StatusPill.Kind.Danger);
        feedback.AddChild(alert);
        var notice = new AlertBox();
        notice.Configure(
            "Server update v0.0.14 is waiting",
            "This server restarts once everyone has left. Rejoin from the list of games afterwards.",
            StatusPill.Kind.Warn
        );
        feedback.AddChild(notice);
        row.AddChild(feedback);

        var connect = new SectionPanel { Title = "Connecting", CustomMinimumSize = new Vector2(260, 0) };
        var ccol = Column(12);
        var radar = new LinkRadar { SizeFlagsHorizontal = SizeFlags.ShrinkCenter };
        radar.SetProgress(0.62f);
        ccol.AddChild(radar);
        var sweep = new ProgressSweepBar { Sweep = true };
        sweep.Set(0.62f, DesignTokens.Accent);
        ccol.AddChild(sweep);
        connect.AddChild(ccol);
        row.AddChild(connect);

        s.AddChild(row);
    }

    private static HBoxContainer Row(int separation)
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", separation);
        return row;
    }

    private static VBoxContainer Column(int separation)
    {
        var column = new VBoxContainer();
        column.AddThemeConstantOverride("separation", separation);
        return column;
    }

    private static ChartMap SampleMap()
    {
        ChartSector Sector(
            uint id,
            string name,
            float radius,
            Vector2 at,
            int? home,
            AsteroidKind rocks,
            int count,
            float dust,
            string sun,
            string sky,
            string clouds
        ) => new(id, name, radius, at, home, rocks, count, dust, new Color(sun), new Color(sky), new Color(clouds));
        const AsteroidKind None = AsteroidKind.None,
            Belt = AsteroidKind.Belt,
            Field = AsteroidKind.Field;
        return new(
            [
                Sector(0, "Talonmoor", 3800, new(-1f, 0f), 0, Field, 210, 0f, "C7DBFF", "405A9E", "332B24"),
                Sector(1, "Emberhold", 3800, new(1f, 0f), 1, Field, 200, 0f, "FFCC99", "803D4D", "332B24"),
                Sector(2, "The Crossing", 2600, new(0f, 0f), null, None, 0, 0f, "FFFAF0", "454F6B", "332B24"),
                Sector(3, "Aerie Spur", 1900, new(0f, 1f), null, Belt, 90, 0.8f, "B8C4E0", "4A5CA8", "5A68A8"),
                Sector(4, "Cinder Spur", 1900, new(0f, -1f), null, Field, 120, 0.5f, "F0A880", "9E4A48", "A06058"),
            ],
            [(0, 2), (1, 2), (3, 2), (4, 2)]
        );
    }

    private static void GameElements(VBoxContainer parent)
    {
        var s = Section(parent, "Game elements");

        s.AddChild(UiKit.MakeLabel("Star chart, whole and as a small picture", UiKit.TextStyle.Label));
        var mapRow = Row(18);
        var chartColumn = Column(10);
        var chart = new StarChart { CustomMinimumSize = new Vector2(760, 640) };
        chart.SetMap(SampleMap());
        chartColumn.AddChild(chart);
        chartColumn.AddChild(ChartLegend.Row());
        mapRow.AddChild(chartColumn);
        var small = Column(18);
        var picture = new StarChart
        {
            Framed = false,
            Names = false,
            CustomMinimumSize = new Vector2(340, 150),
        };
        picture.SetMap(SampleMap());
        small.AddChild(picture);
        var named = new StarChart
        {
            Framed = false,
            HighlightSector = 0,
            CustomMinimumSize = new Vector2(340, 240),
        };
        named.SetMap(SampleMap());
        small.AddChild(named);
        small.AddChild(new StarChart { Framed = false, CustomMinimumSize = new Vector2(340, 90) });
        mapRow.AddChild(small);
        s.AddChild(mapRow);

        // Docked-screen ship-class card strip: normal / selected / tech-locked / unaffordable states.
        s.AddChild(UiKit.MakeLabel("Docked screen, ship class strip", UiKit.TextStyle.Data, DesignTokens.TextDim));
        var cardRow = new HBoxContainer();
        cardRow.AddThemeConstantOverride("separation", 10);
        var c1 = new ShipLoadout.ShipCard();
        c1.Configure("◆", "Interceptor", "Strike, 120 credits");
        var c2 = new ShipLoadout.ShipCard { Selected = true };
        c2.Configure("▲", "Fighter", "Line, 180 credits");
        var c3 = new ShipLoadout.ShipCard();
        c3.Configure("⬟", "Bomber", "Heavy, 300 credits");
        c3.SetGate(TeamStateStore.SpawnGate.Locked);
        var c4 = new ShipLoadout.ShipCard();
        c4.Configure("◇", "Carrier", "Capital, 900 credits");
        c4.SetGate(TeamStateStore.SpawnGate.TooPoor);
        foreach (var card in new[] { c1, c2, c3, c4 })
            cardRow.AddChild(card);
        s.AddChild(cardRow);

        // Docked-screen EQUIPMENT rows (equipment PR): the same LoadoutSlot component the weapon
        // hardpoint rows use, tagged E1/E2/E3 — a shield and afterburner equipped, a cloak launched
        // deliberately empty (hidden-not-greyed applies to the ROW, not this fixture: a hull with no
        // slot at all just omits the row entirely, which the hangar's RefreshEquipmentSection does).
        s.AddChild(UiKit.MakeLabel("Docked screen, equipment rows", UiKit.TextStyle.Data, DesignTokens.TextDim));
        var equipRow = new HBoxContainer();
        equipRow.AddThemeConstantOverride("separation", 18);
        var eq1 = new LoadoutSlot { CustomMinimumSize = new Vector2(344, 0) };
        eq1.Configure("E1, shield", "Sm Shield 1", "STR 51 · REGEN 0.69/s · DELAY 0s", PartPicture.PathOf("sm-shield"));
        var eq2 = new LoadoutSlot { CustomMinimumSize = new Vector2(344, 0) };
        eq2.Configure("E2, afterburner", "Booster 1", "THRUST 1080 · FUEL 1/s", PartPicture.PathOf("booster"));
        var eq3 = new LoadoutSlot { CustomMinimumSize = new Vector2(344, 0), Accent = DesignTokens.TextDim };
        eq3.Configure("E3, cloak", "Empty", "");
        foreach (var eq in new[] { eq1, eq2, eq3 })
            equipRow.AddChild(eq);
        s.AddChild(equipRow);
        var pictureRow = new HBoxContainer();
        pictureRow.AddThemeConstantOverride("separation", 18);
        foreach (
            string part in new[] { "med-shield", "lrg-shield", "lt-booster", "crs-booster", "hvy-booster", "sig-cloak" }
        )
            pictureRow.AddChild(new PartPicture(PartPicture.PathOf(part)!));
        s.AddChild(pictureRow);

        s.AddChild(UiKit.MakeLabel("HUD, marker icons", UiKit.TextStyle.Data, DesignTokens.TextDim));
        var icons = new HFlowContainer();
        icons.AddThemeConstantOverride("h_separation", 14);
        icons.AddThemeConstantOverride("v_separation", 10);
        foreach (var (name, icon) in MarkerIcons.All())
        {
            var box = new VBoxContainer { CustomMinimumSize = new Vector2(96, 0) };
            box.AddChild(
                new TextureRect
                {
                    Texture = icon,
                    SelfModulate = DesignTokens.Faction0,
                    TextureFilter = TextureFilterEnum.LinearWithMipmaps,
                    ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                    StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                    CustomMinimumSize = new Vector2(36, 36),
                }
            );
            var label = UiKit.MakeLabel(name, UiKit.TextStyle.Data, DesignTokens.Text2);
            label.HorizontalAlignment = HorizontalAlignment.Center;
            box.AddChild(label);
            icons.AddChild(box);
        }
        s.AddChild(icons);

        // The gauge ring, from fixed readings: the live one needs a world, a camera and the defs.
        s.AddChild(UiKit.MakeLabel("HUD, gauge ring", UiKit.TextStyle.Data, DesignTokens.TextDim));
        var rings = new GridContainer { Columns = 2 };
        rings.AddThemeConstantOverride("h_separation", 18);
        rings.AddThemeConstantOverride("v_separation", 18);
        s.AddChild(rings);

        // The ring is a full-screen overlay in flight, so each gets a box with room for all its texts.
        void RingDemo(
            string caption,
            SystemRing.RingReadout readout,
            float scale = 1f,
            params (float Bearing, float Alpha)[] hits
        )
        {
            var box = new VBoxContainer();
            box.AddChild(UiKit.MakeLabel(caption, UiKit.TextStyle.Data, DesignTokens.Text2));
            var ring = new SystemRing { CustomMinimumSize = new Vector2(640, 540) };
            box.AddChild(ring);
            rings.AddChild(box);
            ring.SetMock(readout, scale, hits);
        }

        var full = new SystemRing.RingReadout(
            Health: 100f,
            MaxHealth: 100f,
            Shield: 60f,
            MaxShield: 60f,
            Fuel: 60f,
            MaxFuel: 60f,
            HasAfterburner: true,
            FuelLoading: false,
            FuelLoadFrac: 0f,
            FuelPods: 2,
            ShowEnergy: true,
            Energy: 1200f,
            MaxEnergy: 1200f,
            ShowAmmo: true,
            Ammo: 720,
            MaxAmmo: 720,
            AmmoPacks: 2,
            AmmoLoading: false,
            AmmoLoadFrac: 0f,
            HasCloak: false,
            CloakLevel: 0f,
            CloakEngaged: false,
            Thrust: 1f,
            Speed: 118f,
            Signature: 1.35f
        );
        var low = full with
        {
            Health = 45f,
            Shield = 12f,
            Fuel = 13f,
            FuelPods = 0,
            Energy = 110f,
            Ammo = 90,
            AmmoPacks = 0,
            Thrust = 0.4f,
            HeldThrottle = 0.4f,
            Speed = 47f,
        };
        RingDemo("Full", full);
        RingDemo("Low", low);
        RingDemo(
            "Empty",
            low with
            {
                Health = 20f,
                Shield = 0f,
                Fuel = 0f,
                Energy = 0f,
                Ammo = 0,
                Thrust = 0f,
                HeldThrottle = 0f,
                Speed = 0f,
            }
        );
        RingDemo(
            "Loading a pack and a pod, stick held",
            low with
            {
                FuelLoading = true,
                FuelLoadFrac = 0.7f,
                AmmoLoading = true,
                AmmoLoadFrac = 0.4f,
                Stick = new Vector2(0.5f, -0.3f),
            }
        );
        // Hit just now from straight to the left and a moment ago from up on the right.
        RingDemo("Under fire", low with { Shield = 0f, Seen = true }, 1f, (-0.7f, 0.5f), (Mathf.Pi, 1f));
        RingDemo(
            "Cloaked, vector lock",
            full with
            {
                HasCloak = true,
                CloakLevel = 0.6f,
                CloakEngaged = true,
                Energy = 90f,
                VectorLock = true,
                Autopilot = true,
                Signature = 0.4f,
                Thrust = 0f,
            }
        );
        RingDemo(
            "No shield, booster or cloak",
            full with
            {
                MaxShield = 0f,
                HasAfterburner = false,
                ShowEnergy = false,
                AmmoPacks = 0,
            }
        );
        RingDemo("A gunner's (no thrust), medium", full with { Thrust = null }, 0.8f);
        RingDemo("Small", low with { Seen = true, HasCloak = true, CloakLevel = 1f, CloakEngaged = true }, 0.6f);

        // Shown in the top right corner while you man a turret on a teammate's ship.
        s.AddChild(UiKit.MakeLabel("HUD, crew gunner strip", UiKit.TextStyle.Data, DesignTokens.TextDim));
        var gunner = new GunnerStrip();
        s.AddChild(gunner);
        gunner.SetMock("Vex", "Bomber", "T2", "PW Gat Gun 1");

        // A gunner has no crosshair of their own to show here: they get the PILOT's aim reticle,
        // drawn by TargetMarkers on the turret's real firing line (see DESIGN.md).

        // Crew-served turret stations: the captain's ▶ TURRET STATIONS rows (manned+selected / open)
        // beside a gunner's ▶ TURRET MANIFEST rows (someone else / YOU / OPEN).
        s.AddChild(UiKit.MakeLabel("Docked screen, turret stations, manifest", UiKit.TextStyle.Data, DesignTokens.TextDim));
        var turretRow = new HBoxContainer();
        turretRow.AddThemeConstantOverride("separation", 20);
        var stationCol = new VBoxContainer { CustomMinimumSize = new Vector2(360, 0) };
        stationCol.AddThemeConstantOverride("separation", 7);
        var st1 = new TurretStationRow { Selected = true };
        st1.Configure("T1", "PW Gat Gun 1", true, "Cinder");
        var st2 = new TurretStationRow();
        st2.Configure("T2", "PW Gat Gun 1", false, "Unmanned");
        stationCol.AddChild(st1);
        stationCol.AddChild(st2);
        turretRow.AddChild(stationCol);
        var manifestCol = new VBoxContainer { CustomMinimumSize = new Vector2(360, 0) };
        manifestCol.AddThemeConstantOverride("separation", 7);
        var mf1 = new CrewManifestRow();
        mf1.Configure("T1", "PW Gat Gun 1", "Cinder", mine: false, occupied: true);
        var mf2 = new CrewManifestRow();
        mf2.Configure("T2", "PW Gat Gun 1", "You", mine: true, occupied: true);
        var mf3 = new CrewManifestRow();
        mf3.Configure("T3", "PW Autocan 1", "Open", mine: false, occupied: false);
        foreach (var mf in new CrewManifestRow[] { mf1, mf2, mf3 })
            manifestCol.AddChild(mf);
        turretRow.AddChild(manifestCol);
        s.AddChild(turretRow);

        // Docked-screen CommandSidebar: live map + selectable YOUR BASES rows (active / selected /
        // destroyed) over the CREWED SHIPS join list. Mock data lives only here — the component
        // itself bakes none.
        s.AddChild(UiKit.MakeLabel("Docked screen, command sidebar", UiKit.TextStyle.Data, DesignTokens.TextDim));
        var sidebar = new CommandSidebar
        {
            CustomMinimumSize = new Vector2(340, 1120),
            SizeFlagsHorizontal = SizeFlags.ShrinkBegin,
        };
        s.AddChild(sidebar);
        sidebar.SetData(
            new[]
            {
                new CommandSidebar.BaseEntry(1, "Garrison 01", "Brimstone", 0, true),
                new CommandSidebar.BaseEntry(2, "Outpost 02", "Cinder Belt", 1, true),
                new CommandSidebar.BaseEntry(3, "Garrison 03", "Pallas-7", 1, false),
            },
            SampleMap()
        );

        // CREWED SHIPS · TAKE A TURRET — one card we're crewing (T2 is ours, T1 held by CINDER) and
        // one open capital. With a seat held, every other station reads OPEN rather than offering
        // JOIN — that's the rule: one seat at a time.
        sidebar.SetCrewData(
            new[]
            {
                new CommandSidebar.CrewShipEntry(
                    11,
                    "Vex",
                    "Bomber",
                    "⬟",
                    0,
                    new[]
                    {
                        new CommandSidebar.CrewSeatEntry(0, "T1", "PW Gat Gun 1", 7, "Cinder"),
                        new CommandSidebar.CrewSeatEntry(1, "T2", "PW Gat Gun 1", 42, "Halberd"),
                    }
                ),
                new CommandSidebar.CrewShipEntry(
                    12,
                    "Rampart",
                    "Devastator",
                    "◆",
                    0,
                    new[]
                    {
                        new CommandSidebar.CrewSeatEntry(0, "T1", "PW Autocan 1", -1, ""),
                        new CommandSidebar.CrewSeatEntry(1, "T2", "PW Autocan 1", -1, ""),
                        new CommandSidebar.CrewSeatEntry(2, "T3", "PW Autocan 1", -1, ""),
                    }
                ),
            },
            (11, (byte)1)
        );
    }

    // Docked-screen RESEARCH tab building blocks: node cards (each status), a cluster header, the
    // action-footer states, and a CommandSidebar base row carrying a live research banner. Mock data
    // lives only here — the components bake none.
    private static void Research(VBoxContainer parent)
    {
        var s = Section(parent, "Research");

        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 20);

        // Cluster: header + node tree (one card per status).
        var cluster = new VBoxContainer { CustomMinimumSize = new Vector2(460, 0) };
        cluster.AddThemeConstantOverride("separation", 3);
        var header = new ClusterHeader();
        header.Configure("▾", "Weapons", "1/4");
        cluster.AddChild(header);
        var nodes = new VBoxContainer();
        nodes.AddThemeConstantOverride("separation", 3);
        var done = new NodeCard();
        done.ConfigureMock(ResearchTab.Status.Done, "Heavy Ordnance", "₡ 400", true, 1f);
        var prog = new NodeCard();
        prog.ConfigureMock(ResearchTab.Status.InProgress, "Cannon Tier II", "₡ 300", false, 0.55f);
        var avail = new NodeCard();
        avail.ConfigureMock(ResearchTab.Status.Available, "Tactical Doctrine", "₡ 500", false, 0f, selected: true);
        var deck = new NodeCard();
        deck.ConfigureMock(ResearchTab.Status.OnDeck, "Expansion Charter", "₡ 500", false, 0f);
        var locked = new NodeCard();
        locked.ConfigureMock(ResearchTab.Status.Locked, "Supremacy Core", "₡ 900", false, 0f);
        foreach (var n in new[] { done, prog, avail, deck, locked })
        {
            n.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            nodes.AddChild(n);
        }
        cluster.AddChild(nodes);
        row.AddChild(cluster);

        // Action-footer states (representative).
        var footers = new VBoxContainer { CustomMinimumSize = new Vector2(360, 0) };
        footers.AddThemeConstantOverride("separation", 8);
        footers.AddChild(UiKit.MakeLabel("Action footer states", UiKit.TextStyle.Data, DesignTokens.TextDim));
        var f1 = UiKit.MakeButton("Start research", null, ButtonVariant.Primary);
        f1.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        footers.AddChild(f1);
        var f2 = UiKit.MakeButton("Only the commander can do this", null, ButtonVariant.Danger);
        f2.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        f2.Disabled = true;
        footers.AddChild(f2);
        var f3 = UiKit.MakeButton("Locked", null, ButtonVariant.Secondary);
        f3.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        f3.Disabled = true;
        footers.AddChild(f3);
        footers.AddChild(UiKit.MakeLabel("Needs Cannon Tier II", UiKit.TextStyle.Data, DesignTokens.TextDim));
        row.AddChild(footers);

        s.AddChild(row);

        // CommandSidebar base rows with live research banners (mock).
        s.AddChild(UiKit.MakeLabel("Command sidebar, live research rows", UiKit.TextStyle.Data, DesignTokens.TextDim));
        var sidebar = new CommandSidebar
        {
            CustomMinimumSize = new Vector2(340, 560),
            SizeFlagsHorizontal = SizeFlags.ShrinkBegin,
        };
        s.AddChild(sidebar);
        sidebar.SetData(
            new[]
            {
                new CommandSidebar.BaseEntry(1, "Garrison 01", "Brimstone", 0, true, 0, "Heavy ordnance", 0.55f, false, 1),
                new CommandSidebar.BaseEntry(2, "Outpost 02", "Cinder Belt", 1, true, 1, "Cannon Tier II", 0f, true),
                new CommandSidebar.BaseEntry(3, "Garrison 03", "Pallas-7", 1, true),
            },
            SampleMap()
        );
    }

    // Build tab (Phase D placeholder): the responsive station-card grid (available / locked /
    // selected), the shared TechDetailPanel schematic, and the always-disabled CONSTRUCTORS OFFLINE
    // footer, plus a tech-locked arsenal row. Mock data lives only here — the components bake none.
    private static void Build(VBoxContainer parent)
    {
        var s = Section(parent, "Build");

        // Station cards, one per status.
        s.AddChild(UiKit.MakeLabel("Docked screen, construction catalog cards", UiKit.TextStyle.Data, DesignTokens.TextDim));
        var cards = new HFlowContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        cards.AddThemeConstantOverride("h_separation", 14);
        cards.AddThemeConstantOverride("v_separation", 14);
        var avail = new StationCard();
        avail.ConfigureMock(
            "⬡",
            "Shipyard",
            "Shipyard",
            "Builds and services ships away from the home garrison.",
            "₡ 600",
            "01:30",
            available: true
        );
        var sel = new StationCard();
        sel.ConfigureMock(
            "❖",
            "Technology lab",
            "Research",
            "Hosts advanced research and unlocks the tactical doctrine tree.",
            "₡ 500",
            "01:15",
            available: true,
            selected: true
        );
        var locked = new StationCard();
        locked.ConfigureMock(
            "✦",
            "Supremacy center",
            "Starbase",
            "The team's supremacy fortress — raising it unlocks the supremacy victory path.",
            "₡ 1500",
            "02:30",
            available: false
        );
        foreach (var c in new[] { avail, sel, locked })
            cards.AddChild(c);
        s.AddChild(cards);

        // Shared detail panel with the always-disabled construction footer.
        s.AddChild(UiKit.MakeLabel("Shared detail panel, constructors offline", UiKit.TextStyle.Data, DesignTokens.TextDim));
        var detail = new TechDetailPanel
        {
            CustomMinimumSize = new Vector2(400, 460),
            SizeFlagsHorizontal = SizeFlags.ShrinkBegin,
        };
        s.AddChild(detail);
        detail.SetSchematic("❖", "Structure");
        detail.SetTitle("Technology lab");
        detail.SetStatus("Available", StatusPill.Kind.Accent);
        detail.SetDescription("Hosts advanced research and unlocks the tactical doctrine tree.");
        detail.SetMeta("₡ 500", "01:15", "Garrison 01");
        detail.SetPrereqs(new[] { ("Tactical doctrine", true) });
        detail.SetUnlocks(new[] { "Tactical ops", "Supremacy center" });
        detail.SetFooter(
            true,
            "No constructors",
            ButtonVariant.Secondary,
            null,
            "Construction logic arrives with the base-building update."
        );

        // A tech-locked arsenal row (hangar): the real ⚿ LOCKED affordance replacing "Tech tree (soon)".
        s.AddChild(UiKit.MakeLabel("Hangar arsenal, tech-locked weapon row", UiKit.TextStyle.Data, DesignTokens.TextDim));
        var lockedRow = new LoadoutSlot
        {
            Accent = DesignTokens.TextDim,
            CustomMinimumSize = new Vector2(380, 0),
            SizeFlagsHorizontal = SizeFlags.ShrinkBegin,
        };
        lockedRow.Configure("Locked", "Heavy Cannon", "Requires class-2 cannon doctrine");
        lockedRow.Modulate = new Color(1, 1, 1, 0.6f);
        s.AddChild(lockedRow);
    }

    private static void Modals(VBoxContainer parent)
    {
        var s = Section(parent, "Dialogs");
        s.AddChild(
            UiKit.MakeLabel(
                "SettingsDialog (audio / controls / pilot), EscapeMenu (pause), and SignInDialog (account "
                    + "sign-in) — open live over the gallery; Esc dismisses. SignInDialog has no AuthSession "
                    + "service under the showcase, so it renders its static placeholder state only.",
                UiKit.TextStyle.Body,
                DesignTokens.Text2
            )
        );
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 14);
        row.AddChild(UiKit.MakeButton("Open settings dialog", () => SettingsDialog.Open(parent), ButtonVariant.Ghost));
        row.AddChild(
            UiKit.MakeButton(
                "Open escape menu",
                () => EscapeMenu.Open(parent, EscapeMenu.Context.Browser),
                ButtonVariant.Ghost
            )
        );
        row.AddChild(UiKit.MakeButton("Open sign-in dialog", () => SignInDialog.Open(parent), ButtonVariant.Ghost));
        row.AddChild(UiKit.MakeButton("Open account dialog", () => AccountDialog.Open(parent), ButtonVariant.Ghost));
        s.AddChild(row);
    }

    // The background of the full-screen menus, and Find a match on it with made-up games.
    private static void Backgrounds(VBoxContainer parent)
    {
        var s = Section(parent, "Menus");
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 14);
        var frame = new Control { CustomMinimumSize = new Vector2(360, 200), ClipContents = true };
        frame.AddChild(new MenuBackdrop());
        row.AddChild(frame);
        row.AddChild(UiKit.MakeButton("Open Find a match", () => OpenBrowser(parent)));
        row.AddChild(UiKit.MakeButton("Open match lobby", () => OpenLobby(parent, live: false)));
        row.AddChild(UiKit.MakeButton("Open match lobby, live", () => OpenLobby(parent, live: true)));
        row.AddChild(UiKit.MakeButton("Open maps", () => OpenMaps(parent)));
        row.AddChild(UiKit.MakeButton("Open direct connect", () => DirectConnectDialog.Open(parent, (_, _) => { })));
        s.AddChild(row);
    }

    private static void OpenMaps(Node context) =>
        MapDialog.Open(
            context,
            [
                .. new[] { "Brimstone Gambit", "Kestrel Cross", "Serpent's Reach", "The Orrery", "Vesper Crown" }.Select(
                    name => new MapInfo(name, "Conquest", "Large", "5 sectors", 2, SampleMap())
                ),
            ],
            "Kestrel Cross",
            _ => { }
        );

    private static void OpenLobby(Node context, bool live)
    {
        var screen = new Control { MouseFilter = MouseFilterEnum.Stop };
        ModalHost.Ensure(context).AddChild(screen);
        screen.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        UiTheme.Apply(screen);
        screen.AddChild(new MenuBackdrop());
        var lobby = new MatchLobby(new NoActions(screen));
        screen.AddChild(lobby);
        lobby.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        lobby.Show(
            new LobbyInfo
            {
                Server = "Cold Harbor",
                Phase = live ? MatchPhase.Active : MatchPhase.Lobby,
                Seconds = live ? 24 * 60 + 18 : null,
                StartsIn = live ? null : 4,
                Scores = [1240, -25],
                Pilots =
                [
                    Pilot(1, "Pike", 0, 21, 3688, ready: true, commander: true),
                    Pilot(2, "Quill", 1, 29, 3702, ready: true, commander: true),
                    Pilot(3, "Lumen", 0, 48, 2530, ready: true),
                    Pilot(4, "Marlow", 1, 37, 2455, ready: true),
                    Pilot(5, "Lark", 0, 34, 1412, me: true),
                    Pilot(6, "Brant", 1, 44, 1377, ready: true),
                    Pilot(7, "Ember", 0, 62, 1102, away: true),
                    Pilot(8, "A callsign of 24 letters", 1, 171, -90),
                    Pilot(9, "Tamsin", 0, 55, null),
                    Pilot(10, "Rill", -1, 80, 12),
                    Pilot(11, "Odo", -1, 0, null),
                ],
                Map = "Kestrel Cross",
                NextMap = live ? "The Orrery" : "",
                Chart = SampleMap(),
                Host = true,
                MayRename = true,
                HasScores = live,
                Rules =
                [
                    ("Win by", "Conquest, 75%"),
                    ("Faction", "Iron Coalition"),
                    ("Credits", "10,000"),
                    ("Commanders", "Pilots"),
                    ("Fog of war", "On"),
                    ("Drones", "Off"),
                    ("Garrisons", "1 each"),
                    ("Sectors", "5"),
                ],
            }
        );
        lobby.Pick(live ? 4 : 3);
        ChatLine[] chat =
        [
            new(0, 0, "", "Quill joined Ash Syndicate"),
            new(0, 1, "Quill", "ready when you are"),
            new(1, 0, "Pike", "Alpha takes bombers, Bravo watches the miners"),
            new(2, 0, "Pike", "Lumen, attack the outpost in Aerie Spur"),
        ];
        lobby.SetLog(string.Join('\n', chat.Select(line => ChatFormat.ToBbcode(line, "18:42"))));

        LobbyPilot Pilot(
            int id,
            string name,
            int team,
            int ping,
            int? points,
            bool ready = false,
            bool commander = false,
            bool me = false,
            bool away = false
        ) =>
            new(
                id,
                name,
                team,
                me,
                commander,
                ready,
                live && ready,
                away,
                ping,
                points,
                live && team >= 0 ? new PilotScore(id * 3 % 11, id % 4, id % 3, id * 137 % 900 - 90) : null,
                Muted: id == 6
            );
    }

    // The gallery's lobby does nothing; Leave and Menu close it.
    private sealed class NoActions(Node screen) : ILobbyActions
    {
        public void PickTeam(int team) { }

        public void Launch() { }

        public void Rename(int team, string name) { }

        public void StepMap(int by) { }

        public void ShowMaps() { }

        public void SetMuted(LobbyPilot pilot, bool muted) { }

        public void MakeCommander(LobbyPilot pilot) { }

        public void Remove(LobbyPilot pilot) { }

        public void Say(string text, bool teamOnly) { }

        public void ShowScores() { }

        public void ShowMenu() => screen.QueueFree();

        public void ShowSettings() { }

        public void Leave() => screen.QueueFree();
    }

    private static void OpenBrowser(Node context)
    {
        var screen = new Control { MouseFilter = MouseFilterEnum.Stop };
        ModalHost.Ensure(context).AddChild(screen);
        screen.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        UiTheme.Apply(screen);
        screen.AddChild(new MenuBackdrop());
        var margin = new MarginContainer();
        margin.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        foreach (string side in new[] { "left", "right", "top", "bottom" })
            margin.AddThemeConstantOverride($"margin_{side}", side == "top" ? 88 : 30);
        screen.AddChild(margin);

        var began = DateTimeOffset.UtcNow;
        string[] names = ["Pike", "Lumen", "Ember", "Tamsin", "Quill", "Brant", "Marlow", "Ives", "Lark", "Wren", "Sable"];
        var browser = new MatchBrowser();
        browser.SetGames([
            Game("Night Shift", "Brimstone Gambit", 11, 16, 17, minutes: 24),
            Game("Dry Dock", "Vesper Crown", 0, 16, 22),
            Game("Cold Harbor", "Kestrel Cross", 8, 16, 34),
            Game("Rookie Yard", "Brimstone Gambit", 8, 12, 41, minutes: 7),
            Game("Long Watch", "Vesper Crown", 16, 16, 63, minutes: 118),
            Game("Squad Practice", "Serpent's Reach", 3, 10, 88, locked: true),
            Game("The very long name of somebody's own server", "Far Lantern", 4, 16, 146),
            Game("Behind a Router", "", 2, 32, null, verified: false),
        ]);
        browser.ConnectPressed += screen.QueueFree;
        margin.AddChild(browser);
        for (int i = 0; i < 2; i++)
            browser.HandleKey(Key.Down);

        BrowserGame Game(
            string name,
            string map,
            int pilots,
            int max,
            int? ping,
            int minutes = -1,
            bool locked = false,
            bool verified = true
        ) =>
            new(
                name,
                name,
                pilots,
                max,
                minutes >= 0 ? "in-progress" : "lobby",
                map.Length == 0
                    ? null
                    : new ListingGame(
                        map,
                        StartedAt: minutes >= 0 ? began.AddMinutes(-minutes) : null,
                        Rules: new ListingRules("Conquest", 10_000, true, minutes > 20)
                    ),
                map.Length == 0 ? null : SampleMap(),
                ping,
                locked,
                verified,
                verified ? "Carina" : null,
                [
                    .. Enumerable
                        .Range(0, pilots)
                        .Select(i => new BrowserPilot(
                            i < names.Length ? names[i] : $"Pilot {i}",
                            i == 4 ? -1 : i % 2,
                            i % 3 != 0,
                            minutes >= 0 && i % 3 != 0
                        )),
                ]
            );
    }

    // The Scoreboard's building blocks, in every state the real board can put them in. Fixtures only
    // (no game state) — the live board composes these same RosterCells primitives from the
    // MsgMatchStats ledger, so this is the visual contract for both it and the lobby roster.
    private static void ScoreboardStates(VBoxContainer parent)
    {
        var s = Section(parent, "Scoreboard");
        var cols = new HBoxContainer();
        cols.AddThemeConstantOverride("separation", 26);
        s.AddChild(cols);

        // --- left: roster rows + the sortable header's four states ---
        var left = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        left.AddThemeConstantOverride("separation", 8);
        cols.AddChild(left);

        left.AddChild(UiKit.MakeLabel("Roster row, states", UiKit.TextStyle.Label, DesignTokens.Accent));
        var rows = new VBoxContainer();
        rows.AddThemeConstantOverride("separation", 0);
        left.AddChild(rows);
        Color blue = DesignTokens.Faction0;
        Color red = DesignTokens.Faction1;
        rows.AddChild(FixtureRow("Halyard", "Enh Fighter", 9, 5, 4, 720, false, blue, cmdr: false));
        rows.AddChild(FixtureRow("Vulcan", "Adv Fighter", 14, 2, 2, 980, false, blue, cmdr: true));
        rows.AddChild(FixtureRow("Orrery", "Scout", 4, 3, 2, 355, true, blue, cmdr: false));
        rows.AddChild(FixtureRow("Cinder", "Bomber", 5, 7, 4, 605, true, red, cmdr: true));
        rows.AddChild(
            FixtureRow(
                "Sable",
                "Bomber",
                6,
                4,
                3,
                640,
                false,
                blue,
                cmdr: false,
                badge: RosterCells.TintBadge("Docked", DesignTokens.Text2, new Color(DesignTokens.Text2, 0.16f))
            )
        );
        rows.AddChild(
            FixtureRow(
                "Quill",
                "Lt Interceptor",
                7,
                6,
                5,
                505,
                false,
                blue,
                cmdr: false,
                badge: RosterCells.Badge("Pod", DesignTokens.Warn)
            )
        );
        rows.AddChild(
            FixtureRow(
                "Slag",
                "Devastator",
                1,
                2,
                1,
                230,
                false,
                red,
                cmdr: false,
                badge: RosterCells.TintBadge("Contact", DesignTokens.Danger, new Color(DesignTokens.Danger, 0.16f))
            )
        );
        rows.AddChild(
            FixtureRow(
                "Tinder",
                "· · ·",
                0,
                1,
                1,
                410,
                false,
                blue,
                cmdr: false,
                badge: RosterCells.TintBadge("Left", DesignTokens.TextDim, new Color(DesignTokens.TextDim, 0.16f))
            )
        );
        rows.AddChild(FixtureRow("Rasp", "· · ·", 8, 6, 4, 690, false, red, cmdr: false));
        left.AddChild(
            Caption(
                "Default · commander (★ gold) · you (blue) · you + commander (red) · docked · ejected to pod · "
                    + "enemy contact · left the match · hull hidden by fog"
            )
        );

        left.AddChild(new Control { CustomMinimumSize = new Vector2(0, 8) });
        left.AddChild(UiKit.MakeLabel("Column header, sort states", UiKit.TextStyle.Label, DesignTokens.Accent));
        var headers = new VBoxContainer();
        headers.AddThemeConstantOverride("separation", 6);
        left.AddChild(headers);
        headers.AddChild(FixtureHeader(-1, false)); // idle
        headers.AddChild(FixtureHeader(-1, false, hover: true)); // pointer over CALLSIGN
        headers.AddChild(FixtureHeader(4, true)); // PTS, descending
        headers.AddChild(FixtureHeader(1, false)); // K, ascending
        left.AddChild(Caption("Idle · hover · sorted descending · sorted ascending. Only the active column shows a caret."));

        // --- right: the three team-filter cards ---
        var right = new VBoxContainer { CustomMinimumSize = new Vector2(356, 0) };
        right.AddThemeConstantOverride("separation", 8);
        cols.AddChild(right);
        right.AddChild(UiKit.MakeLabel("Team filter card", UiKit.TextStyle.Label, DesignTokens.Accent));
        right.AddChild(FixtureFilterCard("Iron Coil", blue, "3610", "6 pilots", "40 kills", selected: true, hollow: false));
        right.AddChild(
            FixtureFilterCard("Ash Syndicate", red, "2985", "6 pilots", "21 kills", selected: false, hollow: false)
        );
        right.AddChild(
            FixtureFilterCard(
                "All pilots",
                DesignTokens.Text2,
                "12",
                "Both teams",
                "61 kills",
                selected: false,
                hollow: true
            )
        );
        right.AddChild(
            Caption("Selected · unselected · the neutral both-teams filter (hollow diamond, never a faction colour).")
        );
        right.AddChild(new Control { CustomMinimumSize = new Vector2(0, 8) });
        right.AddChild(UiKit.MakeLabel("Empty team", UiKit.TextStyle.Label, DesignTokens.Accent));
        var empty = new SectionPanel();
        empty.AddChild(UiKit.MakeLabel("No pilots flew for this side.", UiKit.TextStyle.Body, DesignTokens.TextDim));
        right.AddChild(empty);
    }

    // A wrapping caption under a fixture group. Autowrap is what lets the fixture columns shrink —
    // a non-wrapping sentence would set the whole column's minimum width and push the page wide.
    private static Label Caption(string text)
    {
        var l = UiKit.MakeLabel(text, UiKit.TextStyle.Data, DesignTokens.TextDim);
        l.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        l.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        l.CustomMinimumSize = new Vector2(1, 0);
        return l;
    }

    // One roster row fixture, built from the same RosterCells primitives the real board uses.
    private static Control FixtureRow(
        string name,
        string ship,
        int k,
        int d,
        int ej,
        int pts,
        bool isMe,
        Color team,
        bool cmdr,
        Control? badge = null
    )
    {
        var panel = RosterCells.RowPanel(isMe, team, vPad: 11, hPad: 16);
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 8);
        panel.AddChild(row);
        row.AddChild(
            RosterCells
                .Mono(isMe ? "◆" : "▸", isMe ? team : DesignTokens.TextDim)
                .With(l => l.CustomMinimumSize = new Vector2(18, 0))
        );

        var nameCell = new HBoxContainer();
        nameCell.AddThemeConstantOverride("separation", 7);
        RosterCells.Cell(nameCell, 1.5f);
        nameCell.AddChild(UiKit.MakeLabel(name, UiKit.TextStyle.Body, isMe ? team : DesignTokens.TextHi));
        if (cmdr)
            nameCell.AddChild(
                UiKit
                    .MakeLabel("★", UiKit.TextStyle.Body, DesignTokens.Warn)
                    .With(l => l.SizeFlagsVertical = SizeFlags.ShrinkCenter)
            );
        if (isMe)
            nameCell.AddChild(RosterCells.Badge("You", team));
        row.AddChild(nameCell);

        var shipCell = new HBoxContainer();
        shipCell.AddThemeConstantOverride("separation", 6);
        RosterCells.Cell(shipCell, 1.25f);
        shipCell.AddChild(RosterCells.Mono(ship, ship == "· · ·" ? DesignTokens.TextDim : DesignTokens.Text2));
        if (badge != null)
            shipCell.AddChild(badge);
        row.AddChild(shipCell);

        Color pt = isMe ? team : DesignTokens.TextHi;
        row.AddChild(RosterCells.Cell(RosterCells.Mono($"{k}", DesignTokens.TextHi, HorizontalAlignment.Center), 0.45f));
        row.AddChild(RosterCells.Cell(RosterCells.Mono($"{d}", DesignTokens.TextHi, HorizontalAlignment.Center), 0.45f));
        row.AddChild(RosterCells.Cell(RosterCells.Mono($"{ej}", DesignTokens.TextHi, HorizontalAlignment.Center), 0.45f));
        row.AddChild(RosterCells.Cell(RosterCells.Mono($"{pts}", pt, HorizontalAlignment.Right), 0.7f));
        return panel;
    }

    // One column-header fixture. `active` = the sorted column index (-1 = none); `hover` brightens a
    // non-active label the way the pointer does.
    private static Control FixtureHeader(int active, bool descending, bool hover = false)
    {
        (string Label, float Ratio, HorizontalAlignment Align)[] cols =
        [
            ("Callsign", 1.5f, HorizontalAlignment.Left),
            ("K", 0.45f, HorizontalAlignment.Center),
            ("D", 0.45f, HorizontalAlignment.Center),
            ("EJ", 0.45f, HorizontalAlignment.Center),
            ("Pts", 0.7f, HorizontalAlignment.Right),
        ];
        var panel = RosterCells.HeaderPanel(16);
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 8);
        panel.AddChild(row);
        row.AddChild(RosterCells.Lbl("", 18));
        for (int i = 0; i < cols.Length; i++)
        {
            var (text, ratio, align) = cols[i];
            bool on = i == active;
            var cell = new HBoxContainer();
            cell.AddThemeConstantOverride("separation", 5);
            cell.Alignment = align switch
            {
                HorizontalAlignment.Center => BoxContainer.AlignmentMode.Center,
                HorizontalAlignment.Right => BoxContainer.AlignmentMode.End,
                _ => BoxContainer.AlignmentMode.Begin,
            };
            RosterCells.Cell(cell, ratio);
            cell.AddChild(
                RosterCells
                    .Lbl(text)
                    .With(l =>
                        l.AddThemeColorOverride(
                            "font_color",
                            on ? DesignTokens.Accent
                                : hover && i == 0 ? DesignTokens.TextHi
                                : DesignTokens.TextDim
                        )
                    )
            );
            if (on)
                cell.AddChild(
                    RosterCells
                        .Mono(descending ? "▼" : "▲", DesignTokens.Accent)
                        .With(l => l.AddThemeFontSizeOverride("font_size", 9))
                        .With(l => l.SizeFlagsVertical = SizeFlags.ShrinkCenter)
                );
            row.AddChild(cell);
        }
        return panel;
    }

    private static Control FixtureFilterCard(
        string name,
        Color accent,
        string big,
        string sub,
        string sub2,
        bool selected,
        bool hollow
    )
    {
        var panel = new PanelContainer { CustomMinimumSize = new Vector2(0, 62) };
        panel.AddThemeStyleboxOverride("panel", RosterCells.TabStyle(accent, selected));
        var pad = new MarginContainer();
        RosterCells.Margins(pad, 13, 10);
        panel.AddChild(pad);
        var col = new VBoxContainer();
        col.AddThemeConstantOverride("separation", 7);
        pad.AddChild(col);

        var top = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        top.AddThemeConstantOverride("separation", 9);
        top.AddChild(RosterCells.Diamond(accent, hollow));
        top.AddChild(
            UiKit
                .MakeLabel(name, UiKit.TextStyle.Label, DesignTokens.TextHi)
                .With(l => l.AddThemeFontSizeOverride("font_size", 14))
        );
        top.AddChild(RosterCells.Spacer());
        top.AddChild(
            UiKit.MakeLabel(big, UiKit.TextStyle.Data, accent).With(l => l.AddThemeFontSizeOverride("font_size", 18))
        );
        col.AddChild(top);

        var bottom = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        bottom.AddChild(RosterCells.Mono(sub, DesignTokens.Text2));
        bottom.AddChild(RosterCells.Spacer());
        bottom.AddChild(RosterCells.Mono(sub2, DesignTokens.Text2));
        col.AddChild(bottom);
        return panel;
    }
}
