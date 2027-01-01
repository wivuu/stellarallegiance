using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;

namespace StellarAllegiance.Ui;

// ── THE LOADOUT ──────────────────────────────────────────────────────────────
// What the picked ship carries, on the hangar page: guns, missiles, turret stations and spares on the left, equipment and cargo on
// the right, the ship's statistics under it, and along the bottom the picked slot with all that fits there. A part the side
// can't have yet is left out, not greyed. Everything is an edit to LoadoutState, which goes to the server with the launch.
public partial class ShipLoadout
{
    private const int StripHeight = 164;
    private const int MostPacks = 12; // of one kind of cargo
    private static readonly Vector2 BigPicture = new(170, 118);

    private enum SlotKind
    {
        Weapon,
        Turret,
        Equipment,
        Cargo,
        Spare,
    }

    // A hardpoint's index, an equipment slot, a cargo id, or a slot of the hold.
    private readonly record struct Slot(SlotKind Kind, uint Id);

    // What a hull carries, as far as the statistics go: the parts by equipment slot, the weight of everything on board, and
    // what its racks and dispensers add to its signature.
    private readonly record struct Fit(EquipmentDef?[] Parts, float Load, float Launchers);

    // A line of the statistics. A value is read off a hull and what it carries; the side's research multiplies it, but
    // divides the signature.
    private readonly record struct Stat(
        string Name,
        Color Color,
        string Format,
        byte Research,
        Func<ShipClassDef, Fit, float> Of
    );

    private static readonly Stat[] Stats =
    [
        new("Max speed", DesignTokens.GaugeFuel, "{0:0} u/s", TeamStateStore.AttrMaxSpeed, (h, _) => h.MaxSpeed),
        new("Acceleration", DesignTokens.GaugeFuel, "{0:0} u/s²", TeamStateStore.AttrThrust, (h, fit) =>
            h.Mass > 0f ? h.Accel * h.Mass / (h.Mass + fit.Load) : h.Accel
        ),
        new("Turn rate", DesignTokens.GaugeFuel, "{0:0} °/s", TeamStateStore.AttrTurnRate, (h, _) => h.RateYawDeg),
        new("Armor", DesignTokens.GaugeArmor, "{0:0}", TeamStateStore.AttrMaxArmorShip, (h, _) => h.MaxHull),
        new("Shield", DesignTokens.GaugeShield, "{0:0}", TeamStateStore.AttrMaxShieldShip, (_, fit) =>
            fit.Parts[EquipmentDef.SlotShield]?.MaxStrength ?? 0f
        ),
        new("Energy", DesignTokens.GaugeEnergy, "{0:0}", TeamStateStore.AttrMaxEnergy, (h, _) => h.MaxEnergy),
        new("Scan range", DesignTokens.GaugeAmmo, "{0:0} u", TeamStateStore.AttrScanRange, (h, _) => h.ScannerRange),
        new("Signature", DesignTokens.GaugeAmmo, "{0:0%}", TeamStateStore.AttrSignature, (h, fit) =>
            // At rest: a booster's counts while it burns and a gun's while it fires.
            h.RadarSignature
            + h.SignatureBias
            + (fit.Parts[EquipmentDef.SlotShield]?.Signature ?? 0f)
            + (fit.Parts[EquipmentDef.SlotCloak]?.Signature ?? 0f)
            + fit.Launchers
        ),
    ];

    private static readonly (byte Slot, string Tag, string Kind)[] EquipmentSlots =
    [
        (EquipmentDef.SlotShield, "E1", "Shield"),
        (EquipmentDef.SlotAfterburner, "E2", "Booster"),
        (EquipmentDef.SlotCloak, "E3", "Cloak"),
    ];

    private Slot? _picked;
    private readonly Dictionary<Slot, ListRow> _slotRows = [];

    private Control _weaponsColumn = null!;
    private Control _equipColumn = null!;
    private readonly VBoxContainer _gunList = Rows();
    private readonly VBoxContainer _missileList = Rows();
    private readonly VBoxContainer _turretList = Rows();
    private readonly VBoxContainer _equipList = Rows();
    private readonly VBoxContainer _cargoList = Rows();
    private readonly VBoxContainer _spareList = Rows();
    private Control _spareSection = null!;
    private Control _gunSection = null!;
    private Control _missileSection = null!;
    private Control _turretSection = null!;
    private Control _equipSection = null!;
    private readonly Label _turretCount = UiKit.MakeLabel("", UiKit.TextStyle.Label);
    private readonly StatLine _payloadLine = new("Payload", DesignTokens.GaugeAmmo);
    private readonly Label _overCapacity = UiKit.MakeLabel(
        "Too much on board, take something out",
        UiKit.TextStyle.Label,
        DesignTokens.Danger
    );

    private Control _statsBox = null!;
    private readonly StatLine[] _statLines = Array.ConvertAll(Stats, s => new StatLine(s.Name, s.Color));
    private readonly Label _factoryNote = UiKit.MakeLabel(
        "The white tick marks the ship as it comes from the factory.",
        UiKit.TextStyle.Caption
    );

    private Control _partStrip = null!;
    private readonly CenterContainer _partPicture = new() { CustomMinimumSize = BigPicture };
    private readonly Label _partWhere = UiKit.MakeLabel("", UiKit.TextStyle.Caption);
    private readonly Label _partName = UiKit.MakeLabel("", UiKit.TextStyle.Title);
    private readonly Label _partText = UiKit.MakeLabel("", UiKit.TextStyle.Label, DesignTokens.TextHi);
    private readonly GridContainer _partFigures = new() { Columns = 3 };
    private readonly GridContainer _options = new() { Columns = 2 };
    private Control _optionsBox = null!;

    // Cached for the launch button, which asks every frame.
    private bool _payloadOverCap;
    private int _builtCargoCount = -1;
    private bool _othersShown; // the parts for other ships, in the list of what fits a spare slot

    private static readonly string[] SpareKinds = ["Guns", "Missiles", "Shields", "Boosters", "Cloaks", "Supplies"];

    // ---- the columns ---------------------------------------------------------

    private static VBoxContainer Rows()
    {
        var box = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        box.AddThemeConstantOverride("separation", 0);
        return box;
    }

    // One of the two columns beside the ship; it scrolls when a ship has more slots than fit.
    private static ScrollContainer SideColumn(params Control[] parts)
    {
        var scroll = new ScrollContainer
        {
            CustomMinimumSize = new Vector2(SideWidth, 0),
            SizeFlagsVertical = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        };
        var pad = new MarginContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        pad.AddThemeConstantOverride("margin_left", 18);
        pad.AddThemeConstantOverride("margin_right", 18);
        pad.AddThemeConstantOverride("margin_top", 8);
        pad.AddThemeConstantOverride("margin_bottom", 8);
        var col = Rows();
        col.AddThemeConstantOverride("separation", 16);
        foreach (Control part in parts)
            col.AddChild(part);
        pad.AddChild(col);
        scroll.AddChild(pad);
        return scroll;
    }

    // A list under its name, with a word at the right end.
    private static VBoxContainer Section(string title, Control list, Label? right = null)
    {
        var box = Rows();
        box.AddThemeConstantOverride("separation", 6);
        var head = new MarginContainer();
        head.AddThemeConstantOverride("margin_left", ListRow.Side);
        head.AddThemeConstantOverride("margin_right", ListRow.Side);
        var line = new HBoxContainer();
        line.AddChild(UiKit.MakeLabel(title, UiKit.TextStyle.Label).With(l => l.SizeFlagsHorizontal = SizeFlags.ExpandFill));
        if (right != null)
            line.AddChild(right);
        head.AddChild(line);
        box.AddChild(head);
        box.AddChild(list);
        return box;
    }

    private Control BuildWeaponsColumn()
    {
        _gunSection = Section("Guns", _gunList, UiKit.MakeLabel("Payload", UiKit.TextStyle.Label));
        _missileSection = Section("Missiles", _missileList, UiKit.MakeLabel("Payload", UiKit.TextStyle.Label));
        _turretSection = Section("Turret stations", _turretList, _turretCount);
        _spareSection = Section("Spares, to mount in flight", _spareList);
        return _weaponsColumn = SideColumn(_gunSection, _missileSection, _turretSection, _spareSection);
    }

    private Control BuildEquipColumn()
    {
        _equipSection = Section("Equipment", _equipList);
        var payload = new MarginContainer();
        payload.AddThemeConstantOverride("margin_left", ListRow.Side);
        payload.AddThemeConstantOverride("margin_right", ListRow.Side);
        var lines = Rows();
        lines.AddChild(_payloadLine);
        lines.AddChild(_overCapacity);
        payload.AddChild(lines);
        return _equipColumn = SideColumn(_equipSection, Section("Cargo hold", _cargoList), payload);
    }

    private Control BuildStatistics()
    {
        var box = Rows();
        box.AddThemeConstantOverride("separation", 4);
        var grid = new GridContainer { Columns = 2, SizeFlagsHorizontal = SizeFlags.ExpandFill };
        grid.AddThemeConstantOverride("h_separation", 44);
        grid.AddThemeConstantOverride("v_separation", 0);
        foreach (StatLine line in _statLines)
            grid.AddChild(line);
        box.AddChild(grid);
        box.AddChild(_factoryNote);
        return _statsBox = box;
    }

    // Always as tall, so that the ship above it doesn't jump.
    private Control BuildPartStrip()
    {
        var pad = new MarginContainer { CustomMinimumSize = new Vector2(0, StripHeight) };
        pad.AddThemeConstantOverride("margin_left", ScreenEdge);
        pad.AddThemeConstantOverride("margin_right", ScreenEdge);
        pad.AddThemeConstantOverride("margin_top", 12);
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 26);
        pad.AddChild(row);

        _partPicture.SizeFlagsVertical = SizeFlags.ShrinkBegin;
        row.AddChild(_partPicture);

        var about = Rows();
        about.SizeFlagsHorizontal = SizeFlags.Fill;
        about.CustomMinimumSize = new Vector2(330, 0);
        about.AddThemeConstantOverride("separation", 2);
        _partText.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _partText.CustomMinimumSize = new Vector2(330, 0);
        about.AddChild(_partWhere);
        about.AddChild(_partName);
        about.AddChild(_partText);
        row.AddChild(about);

        _partFigures.CustomMinimumSize = new Vector2(330, 0);
        _partFigures.SizeFlagsVertical = SizeFlags.ShrinkBegin;
        _partFigures.AddThemeConstantOverride("h_separation", 18);
        _partFigures.AddThemeConstantOverride("v_separation", 8);
        row.AddChild(_partFigures);

        var scroll = new ScrollContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        };
        _options.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _options.AddThemeConstantOverride("h_separation", 12);
        _options.AddThemeConstantOverride("v_separation", 0);
        scroll.AddChild(_options);
        _optionsBox = Section("What fits here", scroll);
        _optionsBox.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        row.AddChild(_optionsBox);
        return _partStrip = pad;
    }

    // ---- the slots -----------------------------------------------------------

    private static void Empty(Node list)
    {
        foreach (Node row in list.GetChildren())
            row.QueueFree();
    }

    // Write out the picked hull anew: another hull, another part, a reset, research.
    private void RefreshLoadoutViews()
    {
        foreach (var list in new[] { _gunList, _missileList, _turretList, _equipList, _cargoList, _spareList })
            Empty(list);
        _slotRows.Clear();
        if (_hangarContent == null || _classId is not byte classId || !_defs.TryGetShipDef(classId, out ShipClassDef def))
            return;

        // Not a slot: engines and docking points, and a mount of the model that no content uses.
        ILookup<bool, HardpointDef> mounts = def
            .Hardpoints.Where(hp => hp.Kind == HardpointKind.Weapon && hp.Mount != WeaponMountKind.NonMountable)
            .ToLookup(hp => hp.Mount == WeaponMountKind.Missile);
        foreach (HardpointDef hp in mounts[false].Concat(mounts[true]))
        {
            WeaponDef? w = WeaponIn(classId, hp);
            Add(
                hp.Mount == WeaponMountKind.Missile ? _missileList : _gunList,
                new Slot(SlotKind.Weapon, hp.Index),
                new PartRow(
                    w?.Name ?? "Empty",
                    WhereOf(def, hp) + (w != null && IsCaptured(w) ? ", captured" : ""),
                    w is null ? "" : $"{w.Mass:0}",
                    DesignTokens.TextHi,
                    pictured: true,
                    picture: PartPicture.OfWeapon(w),
                    dim: w is null
                )
            );
        }
        _missileSection.Visible = mounts[true].Any();
        _gunSection.Visible = mounts[false].Any() || !_missileSection.Visible;
        if (mounts.Count == 0)
            _gunList.AddChild(new PartRow("None on this ship", "", dim: true) { Pickable = false });

        List<HardpointDef> stations = StationsOf(def.Hardpoints);
        foreach (HardpointDef hp in stations)
        {
            (bool manned, string by) = SeatOccupancy(classId, hp.Index);
            WeaponDef? w = TurretGun(classId, hp);
            Add(
                _turretList,
                new Slot(SlotKind.Turret, hp.Index),
                new PartRow(
                    w?.Name ?? "Empty",
                    $"{CrewStore.SeatId(hp.Index)}, {(manned ? "manned" : "needs a gunner")}",
                    by,
                    DesignTokens.TextHi,
                    pictured: true,
                    picture: PartPicture.OfWeapon(w)
                )
            );
        }
        _turretSection.Visible = stations.Count > 0;
        _turretCount.Text = $"{stations.Count(hp => SeatOccupancy(classId, hp.Index).Occupied)} of {stations.Count} manned";

        foreach ((byte slot, string tag, string kind) in EquipmentSlots)
        {
            if (!_defs.HasEquipmentSlot(classId, slot))
                continue;
            EquipmentDef? part = EquipmentIn(classId, def, slot);
            Add(
                _equipList,
                new Slot(SlotKind.Equipment, slot),
                new PartRow(
                    part?.Name ?? "Empty",
                    $"{tag}, {kind.ToLowerInvariant()}",
                    part != null && IsCaptured(ItemKind.Equipment, part.EquipmentId) ? "Captured" : "",
                    DesignTokens.Warn,
                    pictured: true,
                    picture: PartPicture.PathOf(part?.ModelName),
                    dim: part is null
                )
            );
        }
        _equipSection.Visible = _equipList.GetChildren().Any(row => !row.IsQueuedForDeletion());

        List<CargoItemDef> supplies = VisibleCargo();
        _builtCargoCount = supplies.Count;
        foreach (CargoItemDef item in supplies.Where(i => CarriedBy(def, i)))
        {
            uint id = item.CargoId;
            string each =
                item.ChargesPerPack > 1 ? $"payload {item.Mass:0} for {item.ChargesPerPack}" : $"payload {item.Mass:0}";
            if (IsCaptured(ItemKind.Cargo, id))
                each = $"Captured, {each}";
            var row = new CargoRow(CargoName(item), each) { Count = _state.GetCargoCount(classId, id) };
            row.Less.Pressed += () => StepCargo(id, -1);
            row.More.Pressed += () => StepCargo(id, +1);
            Add(_cargoList, new Slot(SlotKind.Cargo, id), row);
        }

        for (uint i = 0; i < def.CargoCapacity; i++)
        {
            var spare = SpareIn(classId, i);
            Add(
                _spareList,
                new Slot(SlotKind.Spare, i),
                new PartRow(
                    spare is { } item ? _defs.ItemName(item.Kind, item.ItemId) : "Empty",
                    $"Slot {i + 1}",
                    spare is not { } packed ? ""
                        : IsCaptured(packed.Kind, packed.ItemId) ? "Captured"
                        : _defs.UsableOn(def, packed.Kind, packed.ItemId) ? ""
                        : "For others",
                    spare is { } p && IsCaptured(p.Kind, p.ItemId) ? DesignTokens.Warn : null,
                    pictured: true,
                    picture: spare is { } s ? PartPicture.OfItem(_defs, s.Kind, s.ItemId) : null,
                    dim: spare is null
                )
            );
        }
        _spareSection.Visible = def.CargoCapacity > 0;

        if (_picked is not { } picked || !_slotRows.ContainsKey(picked))
            _picked = _slotRows.Count > 0 ? _slotRows.First().Key : null;
        if (_picked is { } now)
            _slotRows[now].Selected = true;
        RefreshPayload();
        RefreshStatistics(def);
        RefreshPart();

        void Add(VBoxContainer list, Slot slot, ListRow row)
        {
            row.Picked += () => PickSlot(slot);
            list.AddChild(row);
            _slotRows[slot] = row;
        }
    }

    private void PickSlot(Slot slot)
    {
        _picked = slot;
        foreach ((Slot s, ListRow row) in _slotRows)
            row.Selected = s == slot;
        _preview.SelectedKey = slot.Kind switch
        {
            SlotKind.Weapon => new LoadoutPreview.MountKey(HardpointKind.Weapon, (byte)slot.Id),
            SlotKind.Turret => new LoadoutPreview.MountKey(HardpointKind.Turret, (byte)slot.Id),
            _ => null,
        };
        RefreshPart();
    }

    private static string WhereOf(ShipClassDef def, HardpointDef hp) =>
        LoadoutPreview.TagOf(def.Hardpoints, hp)
        + ", "
        + hp.Mount switch
        {
            WeaponMountKind.Gun => "gun",
            WeaponMountKind.Missile => "missile rack",
            _ => "gun or missile rack",
        };

    // The tier the side has now: what was picked before the research is what flies after it, one better.
    private WeaponDef? WeaponIn(byte classId, HardpointDef hp) =>
        _state.AssignedWeapon(classId, hp) is uint id ? _defs.GetWeapon(MigrateTier(id, Team)) : null;

    private WeaponDef? TurretGun(byte classId, HardpointDef hp) =>
        _defs.GetWeapon(MigrateTier(_state.AssignedTurretWeapon(classId, hp), Team));

    private EquipmentDef? EquipmentIn(byte classId, ShipClassDef def, byte slot) =>
        _state.AssignedEquipment(classId, slot, def) is ushort id
            ? _defs.GetEquipment(_defs.MigrateEquipmentTier(id, Team, _world.TeamState))
            : null;

    // Whether the mount holds a weapon, for its mark on the ship.
    private bool IsSlotFilled(byte hpIndex) =>
        _classId is byte classId
        && _defs.GetHardpoints(classId) is { } hps
        && hps.Any(hp =>
            hp.Kind == HardpointKind.Weapon && hp.Index == hpIndex && _state.AssignedWeapon(classId, hp) != null
        );

    // ---- cargo ---------------------------------------------------------------

    // The supplies the side can load. One whose dispenser is not researched is left out: the server would refuse the hold and
    // launch the default one.
    private List<CargoItemDef> VisibleCargo()
    {
        byte team = Team;
        return _defs
            .AllCargoItems()
            .FindAll(item =>
                _defs.DispenserForCargo(item.CargoId) is not WeaponDef w
                || IsCaptured(ItemKind.Cargo, item.CargoId)
                || Array.TrueForAll(w.RequiredTechIdx, t => _world.TeamState.OwnsTech(team, t))
            );
    }

    // Fuel needs a booster to burn it, ammunition a magazine, and some hulls don't take every dispenser.
    private bool CarriedBy(ShipClassDef def, CargoItemDef item) =>
        !(
            (
                item.FuelPerCharge > 0f
                && (def.MaxFuel <= 0f || !_defs.HasEquipmentSlot(def.ClassId, EquipmentDef.SlotAfterburner))
            )
            || (item.AmmoPerCharge > 0 && def.MaxAmmo == 0)
            || (_defs.DispenserForCargo(item.CargoId) is { } dispenser && !def.TakesDispenser(dispenser))
        );

    // Do two supplies share the one probe bay, the one mine bay or the one chaff dispenser?
    private bool SharesBay(uint a, uint b) =>
        _defs.DispenserForCargo(a) is { } bay && _defs.DispenserForCargo(b)?.Kind == bay.Kind;

    // The supplies have one definition for all tiers, that of the first, while the ship launches with the researched one: the
    // name says which.
    private string CargoName(CargoItemDef item)
    {
        int tier = _defs.DispenserTier(item.CargoId, Team, _world);
        return tier > 1 ? $"{item.Name} {tier}" : item.Name;
    }

    private void StepCargo(uint itemId, int delta)
    {
        if (_classId is not byte classId || !_defs.TryGetShipDef(classId, out ShipClassDef def))
            return;
        int have = _state.GetCargoCount(classId, itemId);
        // All probes share one bay, all mines another and all chaff a third, so loading one takes the others out.
        List<(uint Id, int Had)> swapped = [];
        if (delta > 0)
            foreach ((Slot other, ListRow _) in _slotRows)
                if (
                    other.Kind == SlotKind.Cargo
                    && other.Id != itemId
                    && SharesBay(itemId, other.Id)
                    && _state.GetCargoCount(classId, other.Id) is > 0 and int had
                )
                {
                    swapped.Add((other.Id, had));
                    _state.SetCargoCount(classId, other.Id, 0);
                }
        int want = Math.Clamp(have + delta, 0, MostPacks);
        if (_defs.GetCargoItem(itemId) is { } item)
        {
            // All charges together travel as one byte.
            if (item.ChargesPerPack > 1)
                want = Math.Min(want, 255 / item.ChargesPerPack);
            if (IsCaptured(ItemKind.Cargo, itemId))
                want = Math.Min(want, _state.Captured!.MostPacks(classId, def, itemId));
            // No more than the ship can still carry.
            if (want > have && item.Mass > 0f)
            {
                float used = _state.PayloadUsed(classId, def.Hardpoints, _defs.GetWeapon, _defs.GetCargoItem);
                want = Math.Min(want, have + Math.Max(0, Mathf.FloorToInt((def.PayloadCapacity - used) / item.Mass)));
            }
        }
        _state.SetCargoCount(classId, itemId, want);
        if (want == 0) // it doesn't fit: keep what was there
            foreach ((uint other, int had) in swapped)
                _state.SetCargoCount(classId, other, had);
        foreach ((Slot slot, ListRow row) in _slotRows)
            if (row is CargoRow cargo)
                cargo.Count = _state.GetCargoCount(classId, slot.Id);
        PickSlot(new Slot(SlotKind.Cargo, itemId));
        RefreshPayload();
        RefreshStatistics(def);
    }

    private void RefreshPayload()
    {
        if (_classId is not byte classId || !_defs.TryGetShipDef(classId, out ShipClassDef def))
            return;
        float used = _state.PayloadUsed(classId, def.Hardpoints, _defs.GetWeapon, _defs.GetCargoItem);
        float cap = def.PayloadCapacity;
        _payloadOverCap = used > cap;
        _payloadLine.Set($"{used:0} / {cap:0}", cap > 0f ? used / cap : 0f, bad: _payloadOverCap);
        _overCapacity.Visible = _payloadOverCap;
        _payloadReadout.Set($"{used:0} / {cap:0}", "Payload", _payloadOverCap ? DesignTokens.Danger : null);
        _costReadout.Set(def.Cost == 0 ? "Free" : Investments.Credits(def.Cost), "Cost");
    }

    // ---- statistics ----------------------------------------------------------

    // Each bar compares the ship with the best of all hulls the side can fly now, and with itself as it left the factory.
    private void RefreshStatistics(ShipClassDef def)
    {
        byte team = Team;
        var teams = _world.TeamState;
        Fit own = FitOf(_state, def);
        var rivals = _defs.BuildableShips().Where(s => _defs.Offered(team, s.ClassId, teams)).Append(def).ToList();
        for (int i = 0; i < Stats.Length; i++)
        {
            Stat stat = Stats[i];
            float boost = teams.TeamAttr(team, stat.Research);
            if (stat.Research == TeamStateStore.AttrSignature)
                boost = 1f / boost;
            float now = stat.Of(def, own) * boost;
            float factory = stat.Of(def, FitOf(_factory, def));
            float most = Mathf.Max(Mathf.Max(now, factory), rivals.Max(s => stat.Of(s, FitOf(_factory, s)) * boost));
            string text = string.Format(System.Globalization.CultureInfo.InvariantCulture, stat.Format, now);
            _statLines[i].Set(text, most > 0f ? now / most : 0f, most > 0f ? factory / most : 0f);
        }
    }

    // Nobody edits it: every hull as it leaves the factory.
    private readonly LoadoutState _factory = new();

    private Fit FitOf(LoadoutState state, ShipClassDef def)
    {
        byte classId = def.ClassId;
        state.SeedDefaults(classId, def);
        var parts = new EquipmentDef?[EquipmentDef.SlotCount];
        for (byte slot = 0; slot < parts.Length; slot++)
            parts[slot] =
                state == _state ? EquipmentIn(classId, def, slot) : _defs.GetEquipment(def.DefaultEquipmentFor(slot));
        float load =
            state.PayloadUsed(classId, def.Hardpoints, _defs.GetWeapon, _defs.GetCargoItem) + parts.Sum(p => p?.Mass ?? 0f);
        for (int i = 0; i < def.CargoCapacity; i++)
            if (state.SpareIn(classId, i) is { } spare)
                load += SpareMass(def, spare.Kind, spare.ItemId);
        float launchers = 0f;
        foreach (HardpointDef hp in def.Hardpoints.Where(hp => hp.Kind == HardpointKind.Weapon))
            if (state.AssignedWeapon(classId, hp) is uint id && _defs.GetWeapon(id) is { Kind: WeaponKind.Missile } rack)
            {
                launchers += rack.Signature;
                load += RackMass(def, rack) - rack.Mass; // the rack costs payload, its missiles weigh
            }
        foreach ((uint cargoId, _) in state.CargoFor(classId))
            launchers += _defs.DispenserForCargo(cargoId)?.Signature ?? 0f;
        return new Fit(parts, load * _defs.LoadMassScale, launchers);
    }

    private static float RackMass(ShipClassDef def, WeaponDef rack) => rack.RoundMass * def.MagazineOf(rack);

    private float SpareMass(ShipClassDef def, byte kind, uint itemId) =>
        kind switch
        {
            ItemKind.Cargo => _defs.GetCargoItem(itemId)?.Mass ?? 0f,
            ItemKind.Equipment => _defs.GetEquipment((ushort)itemId)?.Mass ?? 0f,
            _ => _defs.GetWeapon(itemId) is not { } w ? 0f
            : w.Kind == WeaponKind.Missile ? RackMass(def, w)
            : w.Mass,
        };

    // ---- the picked slot -----------------------------------------------------

    private void RefreshPart()
    {
        Empty(_options);
        Empty(_partFigures);
        Empty(_partPicture);
        RefreshCloakPreview();
        _optionsBox.Visible = false;
        if (_picked is not { } slot || _classId is not byte classId || !_defs.TryGetShipDef(classId, out ShipClassDef def))
        {
            Show("", "", "", null, []);
            return;
        }
        switch (slot.Kind)
        {
            case SlotKind.Weapon or SlotKind.Turret:
                HardpointKind kind = slot.Kind == SlotKind.Weapon ? HardpointKind.Weapon : HardpointKind.Turret;
                if (def.Hardpoints.Find(h => h.Kind == kind && h.Index == slot.Id) is { } mount)
                    ShowMount(classId, def, mount);
                break;
            case SlotKind.Equipment:
                ShowEquipment(classId, def, (byte)slot.Id);
                break;
            case SlotKind.Spare:
                ShowSpare(classId, def, slot.Id);
                break;
            case SlotKind.Cargo when _defs.GetCargoItem(slot.Id) is { } item:
                Show(
                    "Cargo hold",
                    CargoName(item),
                    item.Description,
                    PartPicture.OfCargo(_defs, item.CargoId),
                    FiguresOf(item)
                );
                break;
        }
    }

    private void Show(
        string where,
        string name,
        string text,
        string? picture,
        IEnumerable<(string Name, string Value)> figures
    )
    {
        _partWhere.Text = where;
        _partName.Text = name;
        _partText.Text = text;
        if (picture != null)
            _partPicture.AddChild(new PartPicture(picture) { CustomMinimumSize = BigPicture });
        foreach ((string caption, string value) in figures)
        {
            var cell = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            cell.AddThemeConstantOverride("separation", -2);
            cell.AddChild(UiKit.MakeLabel(caption, UiKit.TextStyle.Caption));
            cell.AddChild(UiKit.MakeLabel(value));
            _partFigures.AddChild(cell);
        }
    }

    // A part to put in the picked slot.
    private void Offer(string name, string line, bool inUse, Action use, bool captured = false)
    {
        string right =
            captured ? (inUse ? "Captured, in use" : "Captured")
            : inUse ? "In use"
            : "";
        var row = new PartRow(name, line, right, captured ? DesignTokens.Warn : null)
        {
            Selected = inUse,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        if (!inUse)
            row.Picked += () =>
            {
                use();
                SfxManager.Instance?.PlayUi(SfxManager.SfxId.LoadoutChange);
                RefreshLoadoutViews();
            };
        _options.AddChild(row);
        _optionsBox.Visible = true;
    }

    // A weapon mount, or a turret station with who mans it.
    private void ShowMount(byte classId, ShipClassDef def, HardpointDef hp)
    {
        bool turret = hp.Kind == HardpointKind.Turret;
        WeaponDef? w = turret ? TurretGun(classId, hp) : WeaponIn(classId, hp);
        string where = WhereOf(def, hp);
        if (turret)
        {
            (bool manned, string by) = SeatOccupancy(classId, hp.Index);
            where = $"{CrewStore.SeatId(hp.Index)}, turret station, {(manned ? $"manned by {by}" : "needs a gunner")}";
        }
        if (w is null)
            Show(where, "Empty", "Nothing is mounted here.", null, []);
        else
            Show(where, w.Name, TraitsOf(w), PartPicture.OfWeapon(w), FiguresOf(def, w));

        foreach (WeaponDef fits in _defs.AllWeapons())
        {
            if (
                !(turret ? LoadoutState.TurretAccepts(hp, fits) : LoadoutState.Compatible(hp, fits))
                || !(ArsenalVisible(fits, Team) || (!turret && IsCaptured(fits)))
            )
                continue;
            uint id = fits.WeaponId;
            bool captured = !turret && IsCaptured(fits);
            string payload = turret ? "" : $", payload {fits.Mass:0}";
            Offer(
                fits.Name,
                WeaponStatLine(def, fits) + payload,
                w?.WeaponId == id,
                () =>
                {
                    if (turret)
                    {
                        // The gunner in that seat sees the new gun at once.
                        _state.AssignTurret(classId, hp.Index, id);
                        SendHangarIntent();
                    }
                    else
                    {
                        _state.Captured?.MakeRoom(classId, def, KindOf(fits), id);
                        _state.Assign(classId, hp.Index, id);
                    }
                },
                captured
            );
        }
        if (!turret)
            Offer("Nothing", "Leave the slot empty", w is null, () => _state.Assign(classId, hp.Index, null));
    }

    private void ShowEquipment(byte classId, ShipClassDef def, byte slot)
    {
        (_, string tag, string kind) = EquipmentSlots.First(e => e.Slot == slot);
        EquipmentDef? part = EquipmentIn(classId, def, slot);
        if (part is null)
            Show($"{tag}, {kind.ToLowerInvariant()}", "Empty", "Nothing is mounted here.", null, []);
        else
            Show(
                $"{tag}, {kind.ToLowerInvariant()}",
                part.Name,
                part.Description,
                PartPicture.PathOf(part.ModelName),
                FiguresOf(part)
            );
        foreach (EquipmentDef fits in _defs.AllowedEquipment(classId, slot))
        {
            ushort id = fits.EquipmentId;
            bool captured = IsCaptured(ItemKind.Equipment, id);
            if (!captured && !_defs.EquipmentVisible(fits, Team, _world.TeamState))
                continue;
            string line = string.Join(", ", FiguresOf(fits).Take(2).Select(f => $"{f.Name.ToLowerInvariant()} {f.Value}"));
            Offer(
                fits.Name,
                line.Length > 0 ? char.ToUpperInvariant(line[0]) + line[1..] : "",
                part?.EquipmentId == id,
                () =>
                {
                    _state.Captured?.MakeRoom(classId, def, ItemKind.Equipment, id);
                    _state.AssignEquipment(classId, slot, id);
                },
                captured
            );
        }
        Offer("Nothing", "Leave the slot empty", part is null, () => _state.AssignEquipment(classId, slot, null));
    }

    // A slot of the hold, and everything to put there: what this ship can use, and behind a line of its own the rest, to
    // drop for a teammate.
    private void ShowSpare(byte classId, ShipClassDef def, uint slot)
    {
        var spare = SpareIn(classId, slot);
        string where = $"Spares, slot {slot + 1}";
        List<ShipClassDef> ships = _defs.BuildableShips().FindAll(s => _defs.Offered(Team, s.ClassId, _world.TeamState));
        if (spare is not { } packed)
            Show(
                where,
                "Empty",
                "What you pack here you can mount or load in flight. It adds weight, but no payload.",
                null,
                []
            );
        else
        {
            string text = packed.Kind switch
            {
                ItemKind.Cargo => _defs.GetCargoItem(packed.ItemId)?.Description ?? "",
                ItemKind.Equipment => _defs.GetEquipment((ushort)packed.ItemId)?.Description ?? "",
                _ => _defs.GetWeapon(packed.ItemId) is { } w ? TraitsOf(w) : "",
            };
            bool forOthers = !_defs.UsableOn(def, packed.Kind, packed.ItemId);
            Show(
                forOthers ? $"{where}, for others" : where,
                _defs.ItemName(packed.Kind, packed.ItemId),
                forOthers ? $"{Fits(packed.Kind, packed.ItemId)}. {text}" : text,
                PartPicture.OfItem(_defs, packed.Kind, packed.ItemId),
                (
                    packed.Kind switch
                    {
                        ItemKind.Cargo => FiguresOf(_defs.GetCargoItem(packed.ItemId)!).Skip(1), // the payload
                        ItemKind.Equipment => FiguresOf(_defs.GetEquipment((ushort)packed.ItemId)!),
                        _ => FiguresOf(def, _defs.GetWeapon(packed.ItemId)!),
                    }
                ).Append(("Weight", $"{SpareMass(def, packed.Kind, packed.ItemId):0.#}"))
            );
        }

        var items = Packable();
        foreach (var (kind, id, _) in items.Where(i => _defs.UsableOn(def, i.Kind, i.Id)))
            OfferSpare(kind, id, LineOf(kind, id));
        Offer("Nothing", "Leave the slot empty", spare is null, () => _state.SetSpare(classId, (int)slot, null));

        // Of no use to anyone: a part for a ship the side can't fly yet.
        var others = items.FindAll(i =>
            !_defs.UsableOn(def, i.Kind, i.Id)
            && (IsCaptured(i.Kind, i.Id) || ships.Exists(s => _defs.UsableOn(s, i.Kind, i.Id)))
        );
        if (others.Count == 0)
            return;
        string many = others.Count == 1 ? "1 part" : $"{others.Count} parts";
        var line = new PartRow("For other ships", $"{many}, to drop for a teammate", _othersShown ? "Hide" : "Show")
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        line.Picked += () =>
        {
            _othersShown = !_othersShown;
            RefreshPart();
        };
        _options.AddChild(line);
        if (!_othersShown)
            return;
        foreach (var group in others.GroupBy(i => i.Group).OrderBy(g => g.Key))
        {
            NewLine();
            _options.AddChild(UiKit.MakeLabel(SpareKinds[group.Key], UiKit.TextStyle.Label));
            NewLine();
            foreach (var (kind, id, _) in group)
                OfferSpare(kind, id, Fits(kind, id));
        }

        // The list has two columns: fill up the line it is on.
        void NewLine()
        {
            if (_options.GetChildren().Count(c => !c.IsQueuedForDeletion()) % _options.Columns != 0)
                _options.AddChild(new Control { MouseFilter = MouseFilterEnum.Ignore });
        }

        void OfferSpare(byte kind, uint id, string line) =>
            Offer(
                _defs.ItemName(kind, id),
                line,
                spare == (kind, id),
                () =>
                {
                    _state.Captured?.MakeRoom(classId, def, kind, id);
                    _state.SetSpare(classId, (int)slot, (kind, id));
                },
                IsCaptured(kind, id)
            );

        string LineOf(byte kind, uint id) =>
            kind switch
            {
                ItemKind.Cargo => _defs.GetCargoItem(id) is { ChargesPerPack: > 1 } pack
                    ? $"A pack of {pack.ChargesPerPack}"
                    : "One pack",
                ItemKind.Equipment => EquipmentSlots.First(e => e.Slot == _defs.GetEquipment((ushort)id)!.Slot).Kind,
                _ => WeaponStatLine(def, _defs.GetWeapon(id)!),
            };

        string Fits(byte kind, uint id)
        {
            string names = string.Join(", ", ships.Where(s => _defs.UsableOn(s, kind, id)).Select(s => s.Name));
            return names.Length > 0 ? $"Fits: {names}" : "Fits none of our ships";
        }
    }

    // All that the side can pack, for this ship or another, each with its kind (SpareKinds).
    private List<(byte Kind, uint Id, int Group)> Packable()
    {
        List<(byte, uint, int)> list = [];
        foreach (WeaponDef w in _defs.AllWeapons())
            if ((w.Kind.IsGun() || w.Kind == WeaponKind.Missile) && (ArsenalVisible(w, Team) || IsCaptured(w)))
                list.Add((KindOf(w), w.WeaponId, w.Kind == WeaponKind.Missile ? 1 : 0));
        foreach ((byte slot, _, _) in EquipmentSlots)
        foreach (EquipmentDef e in _defs.AllEquipment())
            if (
                e.Slot == slot
                && (_defs.EquipmentVisible(e, Team, _world.TeamState) || IsCaptured(ItemKind.Equipment, e.EquipmentId))
            )
                list.Add((ItemKind.Equipment, e.EquipmentId, 2 + slot));
        foreach (CargoItemDef item in VisibleCargo())
            list.Add((ItemKind.Cargo, item.CargoId, 5));
        return list;
    }

    private static byte KindOf(WeaponDef w) => w.Kind == WeaponKind.Missile ? ItemKind.Missiles : ItemKind.Gun;

    private bool IsCaptured(WeaponDef w) => IsCaptured(KindOf(w), w.WeaponId);

    private bool IsCaptured(byte kind, uint itemId) => _state.Captured?.Has(kind, itemId) == true;

    // At the tier the side has now, like everything else on the ship.
    private (byte Kind, uint ItemId)? SpareIn(byte classId, uint slot) =>
        _state.SpareIn(classId, (int)slot) switch
        {
            null => null,
            { Kind: ItemKind.Cargo } cargo => cargo,
            { Kind: ItemKind.Equipment } part => (
                part.Kind,
                _defs.MigrateEquipmentTier((ushort)part.ItemId, Team, _world.TeamState)
            ),
            { } weapon => (weapon.Kind, MigrateTier(weapon.ItemId, Team)),
        };

    // ---- what a part does ----------------------------------------------------

    private static float Seconds(uint ticks) => ticks / FlightModel.TickRate;

    // What sets a weapon apart from the others.
    private static string TraitsOf(WeaponDef w)
    {
        List<string> traits = [];
        if (w.Kind == WeaponKind.Missile)
            traits.Add(w.MaxLock > 0f ? "Aims ahead of its target once it is locked." : "Needs no lock.");
        if (w.Kind == WeaponKind.Beam)
            traits.Add("Hits at once, however fast the target moves.");
        if (w.IsHealing)
            traits.Add("Repairs instead of damaging.");
        if (w.CanDamageBase)
            traits.Add("Damages bases too.");
        if (w.Kind.IsGun() && w.AmmoPerShot > 0)
            traits.Add("Uses ammunition.");
        else if (w.Kind.IsGun() && w.EnergyPerShot > 0f)
            traits.Add("Uses the ship's energy.");
        return string.Join(" ", traits);
    }

    private IEnumerable<(string Name, string Value)> FiguresOf(ShipClassDef def, WeaponDef w)
    {
        w = _defs.TeamGun(Team, w, _world.TeamState);
        // A shot that explodes does its blast on top of the hit itself.
        float damage = w.Kind == WeaponKind.Bolt ? w.Damage + w.BlastPower : w.Damage;
        yield return (w.IsHealing ? "Repairs" : "Damage", $"{damage:0.#}");
        if (w.Kind == WeaponKind.Missile)
        {
            if (w.MaxLock > 0f)
                yield return ("Locks in", $"{w.LockTime:0.##} s");
            yield return ("Range", $"{w.LockRange:0} u");
            yield return ("Top speed", $"{w.ProjectileSpeed + w.MissileAccel * Seconds(w.ProjectileLifeTicks):0} u/s");
            yield return ("In the rack", $"{def.MagazineOf(w)}");
        }
        else
        {
            if (w.FireIntervalTicks > 0)
                yield return ("Rate", $"{FlightModel.TickRate / w.FireIntervalTicks:0.#} per s");
            yield return (
                "Range",
                $"{(w.Kind == WeaponKind.Beam ? w.BeamRange : w.ProjectileSpeed * Seconds(w.ProjectileLifeTicks)):0} u"
            );
            if (w.Kind == WeaponKind.Bolt)
                yield return ("Shot speed", $"{w.ProjectileSpeed:0} u/s");
            if (w.AmmoPerShot > 0)
                yield return ("Ammo per shot", $"{w.AmmoPerShot}");
            if (w.EnergyPerShot > 0f)
                yield return ("Energy per shot", $"{w.EnergyPerShot:0.#}");
        }
        if (w.Signature != 0f)
            yield return (w.Kind.IsGun() ? "Signature, firing" : "Signature", $"{w.Signature:+0%;−0%}");
    }

    private IEnumerable<(string Name, string Value)> FiguresOf(EquipmentDef e)
    {
        switch (e.Slot)
        {
            case EquipmentDef.SlotShield:
                yield return (
                    "Strength",
                    $"{e.MaxStrength * _world.TeamState.TeamAttr(Team, TeamStateStore.AttrMaxShieldShip):0}"
                );
                yield return (
                    "Recharge",
                    $"{e.RegenRate * _world.TeamState.TeamAttr(Team, TeamStateStore.AttrShieldRegenerationShip):0.##} per s"
                );
                if (e.RechargeDelaySec > 0f)
                    yield return ("Delay after a hit", $"{e.RechargeDelaySec:0.#} s");
                break;
            case EquipmentDef.SlotAfterburner:
                yield return ("Thrust", $"{e.AbThrust:0}");
                yield return ("Fuel use", $"{e.FuelDrain:0.##} per s");
                break;
            case EquipmentDef.SlotCloak:
                yield return ("Hides", $"{e.MaxCloaking:0%}");
                yield return ("Energy use", $"{e.EnergyDrain:0} per s");
                break;
        }
        if (e.Signature != 0f)
            yield return (
                e.Slot == EquipmentDef.SlotAfterburner ? "Signature, burning" : "Signature",
                $"{e.Signature:+0%;−0%}"
            );
    }

    private IEnumerable<(string Name, string Value)> FiguresOf(CargoItemDef item)
    {
        yield return ("Payload", $"{item.Mass:0}");
        yield return ("In a pack", $"{item.ChargesPerPack}");
        if (item.FuelPerCharge > 0f)
            yield return ("Fuel", $"{item.FuelPerCharge:0}");
        if (item.AmmoPerCharge > 0)
            yield return ("Rounds", $"{item.AmmoPerCharge}");
        if (item.ReloadTicks > 0)
            yield return ("Loads in", $"{Seconds(item.ReloadTicks):0.#} s");
        if (
            _defs.DispenserForCargo(item.CargoId) is not { } first
            || _defs.GetWeapon(MigrateTier(first.WeaponId, Team)) is not { } w
        )
            yield break;
        if (w.Kind == WeaponKind.Mine)
        {
            yield return ("Damage", $"up to {w.MineEndurance:0}"); // all a field has in it
            yield return ("Field", $"{w.MineCloudRadius:0} u");
        }
        if (w.Kind == WeaponKind.Chaff)
            yield return ("Strength", $"{w.ChaffStrength:0.##}");
        if (w.Kind == WeaponKind.Probe && w.ProbeSightRadius > 0f)
            yield return ("Sees", $"{w.ProbeSightRadius:0} u");
        if (w.Kind == WeaponKind.Probe && w.ProbeLifespanSec > 0f)
            yield return ("Lasts", $"{w.ProbeLifespanSec:0} s");
    }

    // The gist of a weapon in one line, for the list of what fits.
    private string WeaponStatLine(ShipClassDef def, WeaponDef w)
    {
        w = _defs.TeamGun(Team, w, _world.TeamState);
        float rate = w.FireIntervalTicks > 0 ? FlightModel.TickRate / w.FireIntervalTicks : 0f;
        float damage = w.Kind == WeaponKind.Bolt ? w.Damage + w.BlastPower : w.Damage;
        string line = $"{(w.IsHealing ? "Repairs" : "Damage")} {damage:0.#}";
        return w.Kind switch
        {
            WeaponKind.Missile => $"{line}, {def.MagazineOf(w)} in the rack",
            WeaponKind.Beam => $"{line}, {rate:0.#} per s, range {w.BeamRange:0} u",
            _ => $"{line}, {rate:0.#} per s, {w.ProjectileSpeed:0} u/s",
        };
    }

    // The ship on show shimmers while its cloak is picked.
    private void RefreshCloakPreview()
    {
        EquipmentDef? cloak = null;
        if (
            _page == Page.Hangar
            && !_crewMode
            && _picked == new Slot(SlotKind.Equipment, EquipmentDef.SlotCloak)
            && _classId is byte classId
            && _defs.TryGetShipDef(classId, out ShipClassDef def)
        )
            cloak = EquipmentIn(classId, def, EquipmentDef.SlotCloak);
        _preview.SetCloakPreview(cloak?.MaxCloaking, DesignTokens.Faction(Team));
    }

    // Whether the side can have a weapon at all, on any mount: not before its technology, and not after a better model has
    // taken its place.
    private bool ArsenalVisible(WeaponDef w, byte team) =>
        !w.ObsoletedByTechIdx.Any(t => _world.TeamState.OwnsTech(team, t))
        && w.RequiredTechIdx.All(t => _world.TeamState.OwnsTech(team, t));

    // The model that flies in place of an older one. The server does the same at launch.
    private uint MigrateTier(uint weaponId, byte team) => _defs.MigrateWeaponTier(weaponId, team, _world);
}
