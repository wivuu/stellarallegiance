using System;
using System.Linq;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Lobby;
using StellarAllegiance.Shared.Net;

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
        Investing(col);
        CommandMap(col);
        Team(col);
        Modals(col);
        Backgrounds(col);
        Results(col);

        MaybeCaptureAndQuit();
    }

    private ScrollContainer? _scroll;

    // `--ui-shot[=path]` renders one frame and saves a PNG, for screenshot verification.
    // `--ui-scroll=<px>` scrolls the gallery down first so below-the-fold sections land in shot.
    // `--ui-open=settings|controls|escape|escape-settings|password|password-error|signin|account|browser|connect|sky0` opens that modal before the shot
    // (dialog verification). `--ui-shot-delay=<sec>` waits longer with it.
    private void MaybeCaptureAndQuit()
    {
        string? outPath = null;
        int scrollTo = 0;
        string? openModal = null;
        double delay = 0.7; // past a panel sliding in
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
            else if (a.StartsWith("--ui-shot-delay="))
                delay = a.Substring("--ui-shot-delay=".Length).ToFloat();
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
                SettingsDialog.Open(this, SettingsDialog.Page.Controls);
            else if (openModal == "keys")
                KeyCard.Toggle(this);
            else if (openModal == "settings-hud")
                SettingsDialog.Open(this, SettingsDialog.Page.Hud);
            else if (openModal == "settings-chat")
                SettingsDialog.Open(this, SettingsDialog.Page.Chat);
            else if (openModal == "escape")
                EscapeMenu.Open(this, EscapeMenu.Context.Browser);
            else if (openModal == "escape-settings")
            {
                EscapeMenu.Open(this, EscapeMenu.Context.Browser);
                SettingsDialog.Open(this); // must cover the menu
            }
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
            else if (openModal == "pilots")
                OpenPilots(this);
            else if (openModal == "maps")
                OpenMaps(this);
            else if (openModal is "lobby" or "lobby-live")
                OpenLobby(this, live: openModal == "lobby-live");
            else if (openModal?.StartsWith("lobby-") == true && int.TryParse(openModal["lobby-".Length..], out int sides))
                OpenLobby(this, live: sides > 3, Math.Clamp(sides, 2, Wire.MaxTeams));
            else if (openModal == "connect")
                DirectConnectDialog.Open(this, (_, _) => { });
            else if (openModal?.StartsWith("sky") == true)
                OpenSky(this, openModal[3..].ToInt());
            var shotTimer = GetTree().CreateTimer(delay);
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
            var (name, color) in ((string, Color)[])
                [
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
                    .. Enumerable.Range(0, Wire.MaxTeams).Select(t => ($"Faction{t}", DesignTokens.Faction(t))),
                    .. Enumerable.Range(0, Wire.MaxTeams).Select(t => ($"FactionText{t}", DesignTokens.FactionText(t))),
                    ("GaugeArmor", DesignTokens.GaugeArmor),
                    ("GaugeShield", DesignTokens.GaugeShield),
                    ("GaugeFuel", DesignTokens.GaugeFuel),
                    ("GaugeAmmo", DesignTokens.GaugeAmmo),
                    ("GaugeEnergy", DesignTokens.GaugeEnergy),
                ]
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

        var values = new SectionPanel { Title = "Values", CustomMinimumSize = new Vector2(460, 0) };
        var v2 = Column(14);
        v2.AddChild(new RangeRow("Engines", "", (0f, 1f, 0.01f), () => 0.72f, _ => { }, 1f, v => $"{v:P0}"));
        v2.AddChild(StepRow.Toggle("Invert Y-axis", "Mouse pitch", () => false, _ => { }, false));
        v2.AddChild(UiKit.MakeCheckbox("Show locked", true, null));
        v2.AddChild(UiKit.MakeCheckbox("Show finished", false, null));
        values.AddChild(v2);
        row.AddChild(values);

        var fields = new SectionPanel { Title = "Fields and keys", CustomMinimumSize = new Vector2(380, 0) };
        var v3 = Column(12);
        v3.AddChild(new SearchField { Hint = "Search games, maps or pilots" });
        v3.AddChild(new LineEdit { Text = "Lark" });
        v3.AddChild(new KeybindRow(InputBindings.All.First(a => a.Id == "fire_primary"), null));
        var armed = new KeybindRow(InputBindings.All.First(a => a.Id == "afterburner"), null);
        v3.AddChild(armed);
        fields.AddChild(v3);
        row.AddChild(fields);

        s.AddChild(row);
        armed.Listen(true); // waiting for a key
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

        // The hangar: the ships to fly, slots with what is in them, supplies, and the statistics under the ship.
        s.AddChild(UiKit.MakeLabel("Hangar, ships and loadout", UiKit.TextStyle.Data, DesignTokens.TextDim));
        var ships = new ShipCarousel { CustomMinimumSize = new Vector2(620, 0) };
        ships.Add(new ShipTile("Scout", "Light recon", 0, PartPicture.OfShip("ic_miner")) { Number = 1 });
        ships.Add(new ShipTile("Fighter", "Line", 180, PartPicture.OfShip("ic_miner")) { Number = 2, Selected = true });
        ships.Add(new ShipTile("Bomber", "Heavy", 1300, PartPicture.OfShip("ic_miner")) { Number = 3, TooDear = true });
        s.AddChild(ships);
        var loadout = new HBoxContainer();
        loadout.AddThemeConstantOverride("separation", 30);
        s.AddChild(loadout);
        VBoxContainer Rows(params Control[] rows)
        {
            var list = new VBoxContainer { CustomMinimumSize = new Vector2(320, 0) };
            list.AddThemeConstantOverride("separation", 0);
            foreach (Control row in rows)
                list.AddChild(row);
            loadout.AddChild(list);
            return list;
        }
        Rows(
            new SlotRow("G1", "PW Gat Gun 1", "1", null, PartPicture.PathOf("gat-gun")) { Selected = true },
            new SlotRow("M1", "Empty", dim: true),
            new SlotRow("E1", "Sm Shield 2", "Captured", DesignTokens.Warn, PartPicture.PathOf("sm-shield")),
            new CargoRow("Prox Mine", "payload 2 for 3") { Count = 2 },
            new CargoRow("Fuel Pod", "payload 1") { Count = 0 },
            new PartRow("PW Gat Gun 1", "Damage 12.1 per s, range 600 u", "In use", wide: true) { Selected = true },
            new PartRow("EW Disruptor 1", "Damage 4.8 per s, range 625 u", "Payload 1", wide: true)
        );
        var tip = new PartTip { Visible = true, SizeFlagsVertical = Control.SizeFlags.ShrinkBegin };
        tip.Describe(
            "G1, gun, instead of PW Gat Gun 1",
            "EW Disruptor 1",
            "Good against medium, heavy and super-heavy ships and shields. Weak against utility ships. No effect on stations.",
            PartPicture.PathOf("gat-gun"),
            [
                new("Damage", "4.8 per s", "−7.3", DesignTokens.Danger),
                new("Range", "625 u", "+25", DesignTokens.Ok),
                new("One shot", "1.3"),
                new("Rate", "3.8 per s", "−1.3", DesignTokens.Text2),
                new("Payload", "1"),
            ]
        );
        loadout.AddChild(tip);
        var figures = Rows(
            new StatLine("Max speed", DesignTokens.GaugeFuel),
            new StatLine("Armor", DesignTokens.GaugeArmor),
            new StatLine("Shield", DesignTokens.GaugeShield),
            new StatLine("Payload", DesignTokens.GaugeAmmo)
        );
        figures.GetChild<StatLine>(0).Set("120 u/s", 0.6f, 0.5f);
        figures.GetChild<StatLine>(1).Set("300", 0.45f, 0.45f);
        figures.GetChild<StatLine>(2).Set("0", 0f, 0.4f);
        figures.GetChild<StatLine>(3).Set("14 / 12", 1f, bad: true);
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
        gunner.CustomMinimumSize += new Vector2(400, 0); // it writes to its right edge
        gunner.SizeFlagsHorizontal = SizeFlags.ShrinkBegin;

        // A gunner has no crosshair of their own to show here: they get the PILOT's aim reticle,
        // drawn by TargetMarkers on the turret's real firing line (see DESIGN.md).

        // A gunner's list of the crew: somebody else, themselves, and an open seat.
        s.AddChild(UiKit.MakeLabel("Hangar, turret crew", UiKit.TextStyle.Data, DesignTokens.TextDim));
        var crew = new VBoxContainer
        {
            CustomMinimumSize = new Vector2(340, 0),
            SizeFlagsHorizontal = SizeFlags.ShrinkBegin,
        };
        crew.AddThemeConstantOverride("separation", 0);
        crew.AddChild(new PartRow("PW Gat Gun 1", "T1", "Cinder") { Pickable = false });
        crew.AddChild(new PartRow("PW Gat Gun 1", "T2", "You") { Pickable = false, Selected = true });
        crew.AddChild(new PartRow("PW Autocan 1", "T3", "Open", DesignTokens.Text2) { Pickable = false });
        s.AddChild(crew);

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

    // Building and research: the hangar's layout above, the one of the panel over the flight view below, and the bases with
    // what they are busy with.
    private static void Investing(VBoxContainer parent)
    {
        var s = Section(parent, "Building and research");
        foreach (bool narrow in new[] { false, true })
            s.AddChild(
                new InvestmentView(Sample, narrow)
                {
                    CustomMinimumSize = new Vector2(narrow ? 640 : 1100, 470),
                    SizeFlagsHorizontal = SizeFlags.ShrinkBegin,
                }
            );

        static InvestmentTab[] Sample() =>
            [
                new(
                    Investments.Construction,
                    [
                        new("order1", "Outpost constructor", InvestmentState.Running, "In production, 0:32 left")
                        {
                            Group = "On the way",
                            Look = new("Base", PartPicture.OfBase("ic_outpost")),
                            Progress = 0.55f,
                            Cancel = ("Cancel it for a refund", () => { }),
                        },
                        new("miner", "Miner", InvestmentState.Open, "3 of 4 in service")
                        {
                            Group = "Drones",
                            Look = new("Drone", PartPicture.OfShip("ic_miner")),
                            Description = "Looks for helium-3 by itself, mines it and brings it to your bases.",
                            Price = 800,
                            Seconds = 45,
                            Order = ("Buy a miner", () => { }),
                        },
                        new("outpost", "Outpost", InvestmentState.Open, "One on the way")
                        {
                            Group = "Bases",
                            Look = new("Base", PartPicture.OfBase("ic_outpost")),
                            Description = "A foothold in another sector. Ships can launch and refit there.",
                            Price = 2000,
                            Seconds = 120,
                            Needs = [("a base", true)],
                            Unlocks = () => ["Shipyard", "Scout 2"],
                            Note = "It launches from Garrison in Brimstone. Then send it to a regolith asteroid on the map.",
                            Order = ("Build a constructor", () => { }),
                        },
                        new("tactical", "Tactical Center", InvestmentState.Open, "Needs a uranium asteroid")
                        {
                            Group = "Bases",
                            Look = new("Base", PartPicture.OfBase("ic_tactical")),
                            Price = 4000,
                            Seconds = 240,
                            Note = "Nobody on your side has found a uranium asteroid yet.",
                        },
                    ]
                ),
                new(
                    "Garrison",
                    [
                        new("gat2", "Gat Gun 2", InvestmentState.Done, "Finished")
                        {
                            Group = "Guns",
                            Look = new("Gun", PartPicture.PathOf("gat-gun")),
                            Price = 150,
                        },
                        new("gat3", "Gat Gun 3", InvestmentState.Running, "In research, 0:21 left")
                        {
                            Group = "Guns",
                            Look = new("Gun", PartPicture.PathOf("gat-gun")),
                            Depth = 1,
                            Price = 300,
                            Progress = 0.65f,
                        },
                        .. InvestmentLooks.AllAttributes.Select(a => new Investment(a.Name, a.Name, InvestmentState.Open, "")
                        {
                            Group = "Enhancements",
                            Look = a.Look,
                            Price = 300,
                        }),
                        new("mine2", "Prox Mine 2", InvestmentState.Next, "Next in line") { Group = "Mines", Price = 300 },
                        new("mine3", "Prox Mine 3", InvestmentState.Locked, "Needs Prox Mine 2")
                        {
                            Group = "Mines",
                            Depth = 1,
                            Price = 600,
                            Needs = [("Prox Mine 2", false)],
                        },
                    ]
                ),
            ];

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
        row.AddChild(UiKit.MakeButton("Three sides", () => OpenLobby(parent, live: false, 3)));
        row.AddChild(UiKit.MakeButton("Six sides, live", () => OpenLobby(parent, live: true, 6)));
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

    private static readonly string[] SideNames =
    [
        "Iron Coil",
        "Ash Syndicate",
        "Gilded Meridian",
        "Violet Choir",
        "Verdant League",
        "Rose Concord",
    ];

    private static void OpenLobby(Node context, bool live, int sides = 2)
    {
        var screen = new Control { MouseFilter = MouseFilterEnum.Stop };
        ModalHost.Ensure(context).AddChild(screen);
        screen.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        UiTheme.Apply(screen);
        screen.AddChild(new MenuSky { TextAtRight = true });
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
                Teams = SideNames[..sides],
                Scores = new[] { 1240, -25, 860, 0, 415, 90 }[..sides],
                Out = sides > 3 ? [3] : [],
                Pilots =
                [
                    .. Enumerable
                        .Range(0, sides > 2 ? 16 : 0)
                        .Select(i => Pilot(20 + i, $"Pilot {i}", i % sides, 30 + i, 900 - i * 40, ready: i % 3 != 0)),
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

        public System.Collections.Generic.IReadOnlyList<ChatSuggestion> Suggest(string text) => [];

        public string? CompleteName(string text, bool again) => null;

        public void ShowScores() { }

        public void ShowMenu() => screen.QueueFree();

        public void ShowSettings() { }

        public void Leave() => screen.QueueFree();
    }

    // The F3 map's readout of our ship and our target, and its bar: an order that can be given, and one that can't.
    private static void CommandMap(VBoxContainer parent)
    {
        var s = Section(parent, "Command map");
        var readout = new MapReadout { CustomMinimumSize = new Vector2(400, 270) };
        readout.SetPanels(
            new MapReadout.Panel(
                "Your ship",
                "Enh Fighter",
                "",
                DesignTokens.FactionText0,
                [
                    new("Armor", 0.8f, "80%", DesignTokens.GaugeArmor, Blocks: true),
                    new("Shield", 1f, "100%", DesignTokens.GaugeShield),
                    new("Ammo", 0.4f, "320", DesignTokens.GaugeAmmo, Blocks: true),
                ],
                [("Speed", "78 u/s")]
            ),
            new MapReadout.Panel(
                "Your target",
                "Brant",
                "Bomber",
                DesignTokens.FactionText1,
                [new("Armor", 0.35f, "35%", DesignTokens.GaugeArmor, Blocks: true)],
                [("Distance", "1,240 u")]
            )
        );
        s.AddChild(readout);
        var bar = new OrderBar();
        bar.SetShips(flying: true, inSector: 4, inTeam: 6, picked: true, ordered: true);
        bar.SetOrder("4 ships", "Right-click: attack Brant", refused: false);
        s.AddChild(bar);
        var refused = new OrderBar();
        refused.SetShips(flying: false, inSector: 0, inTeam: 1, picked: true, ordered: false);
        refused.SetOrder("Miner 1", "A miner can't attack", refused: true);
        s.AddChild(refused);
    }

    // What a pilot gets from their side and gives it: the tools under the list of pilots, as the commander and as a pilot
    // whose pay always goes to the team, and what the flight HUD asks at its top left and offers at the left edge.
    private static void Team(VBoxContainer parent)
    {
        var s = Section(parent, "Team");
        foreach (
            var info in new[]
            {
                new TeamToolsInfo(
                    new PickedPilot(3, "Vega", Muted: false, OnOurSide: true, Wing: 1),
                    Commander: true,
                    Wing: 0,
                    Balance: 1240,
                    Donates: false,
                    MayKeep: true,
                    MayMutiny: false,
                    MayResign: true
                ),
                new TeamToolsInfo(null, false, Wings.None, 0, true, MayKeep: false, MayMutiny: true, MayResign: true),
            }
        )
        {
            var tools = new TeamTools(new NoTeamActions()) { CustomMinimumSize = new Vector2(1000, 0) };
            tools.Show(info);
            s.AddChild(tools);
        }
        var hud = new Control { CustomMinimumSize = new Vector2(1000, 330), MouseFilter = MouseFilterEnum.Ignore };
        hud.Draw += () =>
        {
            var vote = new BallotMessage
            {
                Id = 1,
                Kind = BallotMessage.KindMutiny,
                Proposer = "Vega",
                Yes = 1,
                Waiting = 3,
            };
            Vector2 at = AnswerPrompt.DrawVote(hud, new Vector2(0f, 20f), vote, 24);
            at = AnswerPrompt.DrawOrder(hud, at, "Pike", "Defend the Cinder Spur base", "Cinder Spur, 2 jumps", false);
            at = AnswerPrompt.DrawOrder(hud, at, "Pike", "Attack Talon", "Cinder Spur, 1,204 u", accepted: true);
            AnswerPrompt.DrawMoneyRequest(hud, at, "Kestrel", "Bomber", 150);
            QuickChat.DrawMenu(hud, new Vector2(380f, 20f), null, "the team", "everybody");
            QuickChat.DrawMenu(hud, new Vector2(640f, 20f), QuickCalls.Menu.Need, "Alpha wing", "everybody");
        };
        s.AddChild(hud);
    }

    private sealed class NoTeamActions : ITeamToolActions
    {
        public void Whisper(PickedPilot pilot) { }

        public void SetMuted(string name, bool muted) { }

        public void SetWing(int? pilot, byte wing) { }

        public void Give(int? pilot, int amount) { }

        public void AskForMoney(int amount) { }

        public void SetDonates(bool on) { }

        public void Propose(bool resign) { }
    }

    private static void OpenPilots(Node context)
    {
        var margin = MenuScreen(context);
        var pilots = new PilotsView { Me = "Lark" };
        margin.AddChild(pilots);
        string[] names =
        [
            "Pike",
            "Lumen",
            "Ember",
            "A callsign of 24 letters",
            "Lark",
            "Quill",
            "Brant",
            "Marlow",
            "Ives",
            "Wren",
        ];
        LadderEntryDto[] all =
        [
            .. names.Select(
                (name, i) =>
                    new LadderEntryDto(
                        i + 1,
                        name,
                        12_610 - i * 1137,
                        148 - i * 13,
                        96 - i * 7,
                        1402 - i * 121,
                        655 - i * 50,
                        210 - i * 9,
                        244 - i * 20
                    )
            ),
        ];
        pilots.PilotWanted += name =>
            pilots.ShowPilot(
                new PilotRecordDto(
                    all.First(p => p.Name == name),
                    312,
                    [
                        new(DateTimeOffset.UtcNow.AddDays(-1), "Brimstone Gambit", "Night Shift", true, 6, 2, 260),
                        new(DateTimeOffset.UtcNow.AddDays(-2), "Serpent's Reach", "Dry Dock", false, 1, 4, 35),
                        new(DateTimeOffset.UtcNow.AddDays(-3), "Vesper Crown", "Night Shift", null, 0, 1, 0),
                    ]
                )
            );
        pilots.LadderWanted += (find, _, page) =>
            pilots.ShowLadder(
                new LadderDto(
                    [.. all.Where(p => p.Name.Contains(find, StringComparison.OrdinalIgnoreCase))],
                    find.Length == 0 ? 312 : 1,
                    page
                )
            );
        pilots.Open();
    }

    // A full screen of the main menu, as the gallery's stand-in for it.
    private static MarginContainer MenuScreen(Node context)
    {
        var screen = new Control { MouseFilter = MouseFilterEnum.Stop };
        ModalHost.Ensure(context).AddChild(screen);
        screen.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        UiTheme.Apply(screen);
        screen.AddChild(new MenuSky());
        var margin = new MarginContainer();
        margin.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        foreach (string side in new[] { "left", "right", "top", "bottom" })
            margin.AddThemeConstantOverride($"margin_{side}", side == "top" ? 88 : 30);
        screen.AddChild(margin);
        return margin;
    }

    // One of the menu's nebulas with nothing in front of it: the Game Launcher's background is such a picture
    // (tools/launcher-art).
    private static void OpenSky(Node context, int nebula) =>
        ModalHost.Ensure(context).AddChild(new MenuSky { First = nebula });

    private static void OpenBrowser(Node context)
    {
        var margin = MenuScreen(context);
        var began = DateTimeOffset.UtcNow;
        string[] names = ["Pike", "Lumen", "Ember", "Tamsin", "Quill", "Brant", "Marlow", "Ives", "Lark", "Wren", "Sable"];
        var browser = new MatchBrowser();
        browser.SetGames([
            Game("Night Shift", "Brimstone Gambit", 11, 16, 17, minutes: 24),
            Game("Dry Dock", "Vesper Crown", 0, 16, 22),
            Game("Cold Harbor", "Kestrel Cross", 8, 16, 34),
            Game("Rookie Yard", "Brimstone Gambit", 8, 12, 41, minutes: 7),
            Game("Free for All", "Six Thrones", 22, 32, 52, minutes: 12, sides: 6),
            Game("Long Watch", "Vesper Crown", 16, 16, 63, minutes: 118),
            Game("Squad Practice", "Serpent's Reach", 3, 10, 88, locked: true),
            Game("The very long name of somebody's own server", "Far Lantern", 4, 16, 146),
            Game("Behind a Router", "", 2, 32, null, verified: false),
        ]);
        browser.ConnectPressed += margin.GetParent().QueueFree;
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
            bool verified = true,
            int sides = 2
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
                        Rules: new ListingRules("Conquest", 10_000, true, minutes > 20),
                        Teams: SideNames[..sides]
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
                            i == 4 ? -1 : i % sides,
                            i % 3 != 0,
                            minutes >= 0 && i % 3 != 0
                        )),
                ]
            );
    }

    // The two sides' figures, as on the result of a match and in the state of the game: with the mark of what wins.
    private static void Results(VBoxContainer parent)
    {
        var s = Section(parent, "Figures of both sides");
        var bases = new TeamBar("Main bases", large: true) { CustomMinimumSize = new Vector2(380, 54) };
        bases.Set(("5  (62%)", 5), ("3  (37%)", 3), 0.75f);
        var kills = new TeamBar("Kills");
        kills.Set(41, 33);
        var none = new TeamBar("Bases taken");
        none.Set(0, 0);
        foreach (var bar in new[] { bases, kills, none })
        {
            bar.SizeFlagsHorizontal = SizeFlags.ShrinkBegin;
            bar.CustomMinimumSize = new Vector2(380, bar.CustomMinimumSize.Y);
            s.AddChild(bar);
        }

        s.AddChild(UiKit.MakeLabel("With more than two sides", UiKit.TextStyle.Label));
        var table = new SidesTable("Bases", "Score", "Kills", "Lost", "Taken")
        {
            SizeFlagsHorizontal = SizeFlags.ShrinkBegin,
        };
        table.Set([
            .. SideNames.Select(
                (name, i) =>
                    new SidesTable.Side((byte)i, name, i == 3, [i == 3 ? 0 : 6 - i, 1240 - i * 233, 41 - i * 6, i, i % 3])
            ),
        ]);
        table.CustomMinimumSize = new Vector2(400, table.CustomMinimumSize.Y);
        s.AddChild(table);
    }
}
