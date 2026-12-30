using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;

namespace StellarAllegiance.Ui;

// =====================================================================
//  CommandSidebar.cs — the hangar's left column, on every page but Loadout
//
//  The map, with the picked base's sector pulsing, and the side's bases: where to launch from, and where to research. Below
//  them the teammates' docked ships with turret stations to take.
//
//  The data comes from what the server streams (WorldRenderer.Bases, CrewStore), filtered to the local team; the gallery
//  feeds it made-up rows through SetData and SetCrewData.
// =====================================================================
public partial class CommandSidebar : Control
{
    public const float Width = 340f;

    // A friendly base as shown in the list. Title/SectorName are display strings resolved by the caller
    // (Refresh, or the showcase for mocks). The optional Research* fields let the showcase preview the
    // live research / "Up next" row variants without a server (live data flows via UpdateResearchLines).
    public readonly record struct BaseEntry(
        ulong Id,
        string Title,
        string SectorName,
        uint Sector,
        bool Alive,
        byte TypeId = 0,
        string? ResearchName = null,
        float ResearchProgress = 0f,
        bool ResearchOnDeck = false,
        int ResearchMore = 0
    );

    // ---- Crewed ships (v41 crews) ------------------------------------------
    // One crew-served turret station on a teammate's docked hull, as the join list shows it.
    // Seat is the station's hardpoint index — exactly what SendCrewSeat takes — and SeatId its
    // display name ("T1"). GunnerId < 0 means open; GunnerName is the resolved callsign.
    public readonly record struct CrewSeatEntry(byte Seat, string SeatId, string GunName, int GunnerId, string GunnerName)
    {
        public bool IsOpen => GunnerId < 0;
    }

    // One crewable ship in the TAKE A TURRET list: whose it is, what it is, and every station.
    // ShipId 0 = the captain is still docked, which is also the "joinable" flag (boarding is
    // docked-only) — a flying ship's card reads IN FLIGHT and offers no JOIN.
    public readonly record struct CrewShipEntry(
        int CaptainId,
        string CaptainName,
        string ClassName,
        ulong ShipId,
        IReadOnlyList<CrewSeatEntry> Seats
    );

    // Raised on a click that WANTS a seat change; the sidebar never mutates seat state itself (the
    // store is server-driven, so an optimistic paint would fight the next frame).
    public event Action<int, byte>? SeatJoinRequested;
    public event Action? SeatLeaveRequested;

    public event Action<ulong>? BaseSelected;
    public ulong SelectedBaseId { get; private set; }

    // Display strings for the selected base, mirrored so the docked-screen top bar / launch footer can
    // read the same label the sidebar shows. Empty when nothing is selected.
    public string SelectedTitle { get; private set; } = "";
    public string SelectedSectorName { get; private set; } = "";
    public uint SelectedSector { get; private set; }

    // BaseDef.BaseTypeId of the selected base — lets the Research tab match a station-upgrade dev to
    // its from-type (so "Upgrade Supremacy" only offers on a Supremacy). 0 when nothing is selected.
    public byte SelectedBaseType { get; private set; }

    private WorldRenderer? _world;
    private GameNetClient? _net;
    private DefRegistry? _defs;

    private StarChart _map = null!;
    private VBoxContainer _rowsBox = null!;
    private VBoxContainer _crewSection = null!;
    private VBoxContainer _crewBox = null!;

    // UI-only double-click guard: seat changes are round-trips, so a second click inside half a
    // second can't fire another one (Time.GetTicksMsec is fine here — nothing simulation-facing).
    private ulong _seatClickReadyMs;
    private readonly List<(ulong Id, uint Sector, string Title, string SectorName, byte TypeId, BaseRow Row)> _rows = new();

    public void Init(WorldRenderer world, GameNetClient net, DefRegistry? defs = null)
    {
        _world = world;
        _net = net;
        _defs = defs;
    }

    public override void _Ready()
    {
        UiFonts.EnsureLoaded();
        // Pin the width; preserve any author-set height (the docked screen stretches us vertically in
        // an HBox, but the showcase gives an explicit height since a VBox won't).
        CustomMinimumSize = new Vector2(Width, CustomMinimumSize.Y);
        SizeFlagsVertical = SizeFlags.Fill;
        MouseFilter = MouseFilterEnum.Stop;

        var pad = new MarginContainer();
        pad.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        pad.AddThemeConstantOverride("margin_left", 18);
        pad.AddThemeConstantOverride("margin_right", 14);
        pad.AddThemeConstantOverride("margin_top", 8);
        pad.AddThemeConstantOverride("margin_bottom", 8);
        AddChild(pad);

        var col = new VBoxContainer();
        col.AddThemeConstantOverride("separation", 14);
        pad.AddChild(col);

        _map = new StarChart { Framed = false, CustomMinimumSize = new Vector2(0, 190) };
        col.AddChild(_map);

        // Bases and ships scroll together, so that a long list of bases can't push the ships off the screen.
        var scroll = new ScrollContainer
        {
            SizeFlagsVertical = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        };
        col.AddChild(scroll);
        var lists = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        lists.AddThemeConstantOverride("separation", 18);
        scroll.AddChild(lists);
        (_, _rowsBox) = Section("Your bases");
        (_crewSection, _crewBox) = Section("Crewed ships");
        _crewBox.AddThemeConstantOverride("separation", 10);
        _crewSection.Visible = false;

        (VBoxContainer Box, VBoxContainer Rows) Section(string title)
        {
            var box = new VBoxContainer();
            box.AddThemeConstantOverride("separation", 6);
            var head = new MarginContainer();
            head.AddThemeConstantOverride("margin_left", ListRow.Side);
            head.AddChild(UiKit.MakeLabel(title, UiKit.TextStyle.Label));
            box.AddChild(head);
            var rows = new VBoxContainer();
            rows.AddThemeConstantOverride("separation", 0);
            box.AddChild(rows);
            lists.AddChild(box);
            return (box, rows);
        }

        // Politely wait for world data (mirrors the ship list's "awaiting" guard).
        _rowsBox.AddChild(UiKit.MakeLabel("Waiting for base data…", UiKit.TextStyle.Data, DesignTokens.TextDim));

        Refresh();
    }

    // Re-pull live base data from the WorldRenderer (no-op in the showcase, which drives SetData directly).
    public void Refresh()
    {
        if (_world == null || _rowsBox == null)
            return;
        byte team = _world.LocalTeam ?? _net?.MyTeam ?? 0;

        // Sector id -> name, for the row's location line.
        var sectorNames = new Dictionary<uint, string>();
        foreach (Sector s in _world.MapSectors)
            sectorNames[s.SectorId] = string.IsNullOrEmpty(s.Name) ? $"Sector {s.SectorId}" : s.Name;

        // Bases go by their type and sector; a second one of a type in the same sector gets a number.
        var entries = new List<BaseEntry>();
        var seen = new Dictionary<(string, uint), int>();
        foreach (var (id, sector, bteam, alive, typeId) in _world.Bases.Known())
        {
            if (bteam != team)
                continue; // never surface enemy bases beyond what the map already reveals
            string sname = sectorNames.TryGetValue(sector, out string? nm) ? nm : $"Sector {sector}";
            string typeName = _defs?.GetBaseDef(typeId)?.Name ?? "Base";
            int k = seen.TryGetValue((typeName, sector), out int c) ? c + 1 : 1;
            seen[(typeName, sector)] = k;
            string label = k > 1 ? $"{typeName} {k}" : typeName;
            entries.Add(new BaseEntry(id, label, sname, sector, alive, typeId));
        }

        SetData(entries, LiveMap(_world, _net));
        UpdateResearchLines();
    }

    private double _researchTimer;

    public override void _Process(double delta)
    {
        // Live research lines refresh on their own cadence (base-set Refresh is gated on a change sig
        // upstream, so it won't fire when only research state changes).
        if (_world == null)
            return;
        _researchTimer -= delta;
        if (_researchTimer > 0)
            return;
        _researchTimer = 0.5;
        UpdateResearchLines();
    }

    // Repaint each row's research line from live per-base research state (no row rebuild).
    private void UpdateResearchLines()
    {
        if (_world == null || _defs == null)
            return;
        foreach (var (id, _, _, _, _, row) in _rows)
        {
            var res = _world.TeamState.ResearchAt(id);
            if (res is TeamStateStore.BaseResearch r && r.Active.Length > 0)
            {
                var a = r.Active[0];
                string name = _defs.GetDevelopment(a.DevIndex)?.Name ?? $"Development {a.DevIndex}";
                string mmss = Investments.Remaining(_world, a.StartTick, a.DurationTicks);
                string more = r.Active.Length > 1 ? $"  +{r.Active.Length - 1} more" : "";
                row.SetResearch(
                    $"{name}, {mmss}{more}",
                    DesignTokens.Warn,
                    _world.TeamState.ResearchProgress(a.StartTick, a.DurationTicks),
                    showBar: true
                );
            }
            else if (res is TeamStateStore.BaseResearch r2 && r2.OnDeck is ushort od)
            {
                string name = _defs.GetDevelopment(od)?.Name ?? $"Development {od}";
                row.SetResearch($"Up next: {name}", DesignTokens.TextHi, 0f, showBar: false);
            }
            else
                row.SetResearch(null, default, 0f, false);
        }
    }

    // The current map with the teams' bases as they stand now, in place of the ones it starts with.
    private static ChartMap? LiveMap(WorldRenderer world, GameNetClient? net)
    {
        if (net?.CurrentMap?.Layout is not { } map)
            return null;
        int? Holder(uint sector) =>
            ChartMap.HomeOf(world.Bases.Teams.Where(b => b.Sector == sector).Select(b => (int)b.Team));
        return map with { Sectors = map.Sectors.ConvertAll(s => s with { HomeTeam = Holder(s.Id) }) };
    }

    // Rebuild the base rows + map from an explicit dataset. Refresh() feeds live data; the showcase
    // feeds mocks. Auto-selects the first base when the current selection is gone.
    public void SetData(IReadOnlyList<BaseEntry> bases, ChartMap? map)
    {
        _map.SetMap(map);

        foreach (Node child in _rowsBox.GetChildren())
            child.QueueFree();
        _rows.Clear();

        if (bases.Count == 0)
        {
            _rowsBox.AddChild(UiKit.MakeLabel("No friendly bases", UiKit.TextStyle.Data, DesignTokens.TextDim));
            SelectedBaseId = 0;
            SelectedTitle = "";
            SelectedSectorName = "";
            SelectedBaseType = 0;
            _map.HighlightSector = null;
            return;
        }

        foreach (BaseEntry e in bases)
        {
            var row = new BaseRow();
            row.Configure(e.Title, e.SectorName, e.Alive);
            // Mock research line (showcase only — live data flows through UpdateResearchLines).
            if (!string.IsNullOrEmpty(e.ResearchName))
            {
                if (e.ResearchOnDeck)
                    row.SetResearch($"Up next: {e.ResearchName}", DesignTokens.TextHi, 0f, showBar: false);
                else
                {
                    string more = e.ResearchMore > 0 ? $"  +{e.ResearchMore} more" : "";
                    row.SetResearch($"{e.ResearchName}{more}", DesignTokens.Warn, e.ResearchProgress, showBar: true);
                }
            }
            else
                row.SetResearch(null, default, 0f, false);
            ulong id = e.Id;
            row.Picked += () => Select(id);
            _rowsBox.AddChild(row);
            _rows.Add((e.Id, e.Sector, e.Title, e.SectorName, e.TypeId, row));
        }

        // Keep the current selection if it still exists; else default to the base the pilot last
        // docked at (relaunch from where you docked); else the first base in list order. The sidebar
        // is rebuilt fresh each time the hangar opens (SelectedBaseId starts 0), so this default
        // applies once per dock — a deliberate click here overrides it, and the next dock moves it.
        bool stillPresent = false;
        foreach (var (id, _, _, _, _, _) in _rows)
            if (id == SelectedBaseId)
                stillPresent = true;

        ulong pick;
        if (stillPresent)
            pick = SelectedBaseId;
        else
        {
            pick = _rows[0].Id;
            ulong lastDocked = _world?.LastDockedBaseId ?? 0;
            if (lastDocked != 0)
                foreach (var (id, _, _, _, _, _) in _rows)
                    if (id == lastDocked)
                        pick = lastDocked;
        }
        Select(pick);
        ApplyRowHints(); // rows were rebuilt — re-dress them with the current launch hints
    }

    // Per-base launch hints (2026-07-21 launch-station-classes): base id -> the reason the
    // currently selected hull can't launch there ("Shipyard only" / "No launch bay"); a missing id
    // means no hint. Hinted rows dim + surface the reason on their status line but STAY clickable —
    // the Build/Research tabs still need those bases selectable. ShipLoadout recomputes the map on
    // hull selection + roster refresh; null clears everything.
    public void SetRowHints(IReadOnlyDictionary<ulong, string>? hints)
    {
        _rowHints = hints;
        ApplyRowHints();
    }

    private IReadOnlyDictionary<ulong, string>? _rowHints;

    private void ApplyRowHints()
    {
        foreach (var (id, _, _, _, _, row) in _rows)
            row.SetLaunchHint(_rowHints != null && _rowHints.TryGetValue(id, out string? h) ? h : null);
    }

    private void Select(ulong id)
    {
        SelectedBaseId = id;
        uint? sector = null;
        foreach (var (rid, rsector, title, sname, rtype, row) in _rows)
        {
            row.Selected = rid == id;
            if (rid == id)
            {
                sector = SelectedSector = rsector;
                SelectedTitle = $"{title}, {sname}";
                SelectedSectorName = sname;
                SelectedBaseType = rtype;
            }
        }
        _map.HighlightSector = sector;
        BaseSelected?.Invoke(id);
    }

    // Rebuild the Crewed ships list. `ships` is every OTHER captain on our team advertising a crewable
    // hull (the caller filters us out); `mySeat` is the station we hold, if any, so the card that owns
    // it can mark itself. Store-driven only — a click raises an event and the next server frame paints
    // the result, so the list never shows a seat we merely asked for.
    public void SetCrewData(IReadOnlyList<CrewShipEntry> ships, (int CaptainId, byte Seat)? mySeat)
    {
        if (_crewBox == null)
            return;
        foreach (Node c in _crewBox.GetChildren())
            c.QueueFree();

        bool hasCrew = ships != null && ships.Count > 0;
        _crewSection.Visible = hasCrew;
        if (!hasCrew)
        {
            // Unreachable while the section is hidden on an empty roster, but a sidebar that is shown
            // with an empty list must still say so rather than render a bare header.
            _crewBox.AddChild(UiKit.MakeLabel("No crewed ships", UiKit.TextStyle.Data, DesignTokens.TextDim));
            return;
        }

        foreach (CrewShipEntry e in ships!)
        {
            CrewShipEntry entry = e;
            var card = new CrewCard();
            card.Configure(entry, mySeat);
            card.JoinRequested += seat =>
            {
                if (SeatClickAllowed())
                    SeatJoinRequested?.Invoke(entry.CaptainId, seat);
            };
            card.LeaveRequested += () =>
            {
                if (SeatClickAllowed())
                    SeatLeaveRequested?.Invoke();
            };
            _crewBox.AddChild(card);
        }
    }

    private bool SeatClickAllowed()
    {
        ulong now = Time.GetTicksMsec();
        if (now < _seatClickReadyMs)
            return false;
        _seatClickReadyMs = now + 500;
        return true;
    }

    // ---- demo hook (used by the --crew-demo harness) ------------------------
    // Screen centre of the first "Join" button in the crewed ships list, so the gunner harness can
    // claim a seat through the real button. Null while the list
    // is empty or every seat is taken / the ship is already flying.
    public Vector2? DemoFirstJoinCenter()
    {
        static FlatButton? Find(Node node)
        {
            foreach (Node child in node.GetChildren())
            {
                if (child is FlatButton cb && cb.Text.Contains("Join", StringComparison.Ordinal))
                    return cb;
                if (Find(child) is FlatButton found)
                    return found;
            }
            return null;
        }
        return _crewBox != null && Find(_crewBox) is FlatButton b ? b.GetGlobalRect().GetCenter() : null;
    }

    // A teammate's ship with its turret stations. Written anew on every change of the crews.
    private sealed partial class CrewCard : VBoxContainer
    {
        public event Action<byte>? JoinRequested;
        public event Action? LeaveRequested;

        public void Configure(in CrewShipEntry e, (int CaptainId, byte Seat)? mySeat)
        {
            AddThemeConstantOverride("separation", 2);
            bool docked = e.ShipId == 0;
            int manned = e.Seats.Count(s => !s.IsOpen);

            var head = new MarginContainer();
            head.AddThemeConstantOverride("margin_left", ListRow.Side);
            head.AddThemeConstantOverride("margin_right", ListRow.Side);
            var line = new HBoxContainer();
            head.AddChild(line);
            // Ships have no names of their own here, so whose it is comes first.
            line.AddChild(
                PartRow
                    .Clipped(UiKit.MakeLabel($"{e.CaptainName}'s {e.ClassName}", UiKit.TextStyle.Name))
                    .With(l => l.SizeFlagsHorizontal = SizeFlags.ExpandFill)
            );
            // Boarding is for docked ships only.
            line.AddChild(
                UiKit.MakeLabel(docked ? $"{manned} of {e.Seats.Count} manned" : "In flight", UiKit.TextStyle.Label)
            );
            AddChild(head);
            foreach (CrewSeatEntry s in e.Seats)
                AddChild(
                    SeatRow(s, mySeat is { } m && (m.CaptainId, m.Seat) == (e.CaptainId, s.Seat), docked && mySeat == null)
                );
        }

        // One station: its gun, and who holds it, or a button to take or leave it. `free` = we could take a seat here.
        private ListRow SeatRow(in CrewSeatEntry s, bool mine, bool free)
        {
            byte seat = s.Seat;
            var row = new ListRow
            {
                Pickable = false,
                Selected = mine,
                CustomMinimumSize = new Vector2(0, 40),
            };
            var line = new HBoxContainer();
            line.AddThemeConstantOverride("separation", 10);
            row.AddChild(line);
            line.AddChild(
                UiKit.MakeLabel(s.SeatId, UiKit.TextStyle.Label).With(l => l.CustomMinimumSize = new Vector2(20, 0))
            );
            line.AddChild(
                PartRow.Clipped(UiKit.MakeLabel(s.GunName)).With(l => l.SizeFlagsHorizontal = SizeFlags.ExpandFill)
            );
            if (mine)
                line.AddChild(Action("Leave", () => LeaveRequested?.Invoke(), ButtonVariant.Danger));
            else if (s.IsOpen && free)
                line.AddChild(Action("Join", () => JoinRequested?.Invoke(seat), ButtonVariant.Secondary));
            else
                line.AddChild(
                    UiKit.MakeLabel(
                        s.IsOpen ? "Open" : s.GunnerName,
                        UiKit.TextStyle.Label,
                        s.IsOpen ? DesignTokens.Text2 : DesignTokens.TextHi
                    )
                );
            return row;

            static FlatButton Action(string text, Action act, ButtonVariant variant)
            {
                var b = UiKit.MakeButton(text, act, variant);
                b.CustomMinimumSize = new Vector2(0, 34);
                b.FocusMode = FocusModeEnum.None;
                b.SizeFlagsVertical = SizeFlags.ShrinkCenter;
                return b;
            }
        }
    }

    // A friendly base: its name and sector, what is researched there, and why the picked ship can't launch from it.
    private sealed partial class BaseRow : ListRow
    {
        private readonly Label _title = PartRow.Clipped(UiKit.MakeLabel("", UiKit.TextStyle.Name));
        private readonly Label _sector = UiKit.MakeLabel("", UiKit.TextStyle.Caption);
        private readonly Label _status = UiKit.MakeLabel("", UiKit.TextStyle.Label);
        private readonly Label _research = PartRow.Clipped(UiKit.MakeLabel("", UiKit.TextStyle.Caption));
        private readonly ProgressUnderlay _bar = new() { ShowTrack = true, CustomMinimumSize = new Vector2(0, 3) };
        private bool _alive;
        private string _hint = "";

        public BaseRow()
        {
            TakesFocus = false;
            CustomMinimumSize = new Vector2(0, 52);
            var row = new HBoxContainer();
            row.AddThemeConstantOverride("separation", 10);
            AddChild(row);
            var words = new VBoxContainer
            {
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                SizeFlagsVertical = SizeFlags.ShrinkCenter,
            };
            words.AddThemeConstantOverride("separation", 0);
            foreach (var part in new Control[] { _title, _sector, _research, _bar })
                words.AddChild(part);
            row.AddChild(words);
            row.AddChild(_status);
            SetResearch(null, default, 0f, false);
        }

        public void Configure(string title, string sectorName, bool alive)
        {
            _title.Text = title;
            _sector.Text = sectorName;
            _alive = alive;
            ShowStatus();
        }

        // The research at this base, or the one up next; null for none.
        public void SetResearch(string? text, Color color, float progress, bool showBar)
        {
            _research.Visible = !string.IsNullOrEmpty(text);
            _bar.Visible = _research.Visible && showBar;
            _research.Text = text ?? "";
            _research.AddThemeColorOverride("font_color", color);
            _bar.Progress = progress;
            _bar.QueueRedraw();
        }

        // "Shipyard only" or "No launch bay". The base can be picked all the same: to launch another ship, or to research.
        public void SetLaunchHint(string? hint)
        {
            _hint = hint ?? "";
            ShowStatus();
        }

        private void ShowStatus()
        {
            _status.Text = _alive ? _hint : "Destroyed";
            _status.AddThemeColorOverride("font_color", _alive ? DesignTokens.Warn : DesignTokens.Danger);
        }
    }
}

// A row filling up behind its text, or a thin bar of its own.
internal partial class ProgressUnderlay : Control
{
    public float Progress;
    public bool ShowTrack;

    public override void _Draw()
    {
        float p = Mathf.Clamp(Progress, 0f, 1f);
        if (ShowTrack)
        {
            DrawRect(new Rect2(0, 0, Size.X, Size.Y), new Color(DesignTokens.BorderLo, 0.6f), filled: true);
            DrawRect(new Rect2(0, 0, Size.X * p, Size.Y), DesignTokens.Warn, filled: true);
            return;
        }
        if (p <= 0f)
            return;
        DrawRect(new Rect2(0, 0, Size.X * p, Size.Y), new Color(DesignTokens.Warn, 0.16f), filled: true);
    }
}
