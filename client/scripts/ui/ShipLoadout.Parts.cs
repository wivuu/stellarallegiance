using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;

namespace StellarAllegiance.Ui;

// ── THE LOADOUT ──────────────────────────────────────────────────────────────
// What the picked ship carries, on the hangar page: guns, missiles, turret stations and spares on the left, equipment and cargo on
// the right, the ship's statistics under it, and along the bottom the picked slot with all that fits there. Pointing at a part there
// tries it on: its details and the ship's statistics with it, until the mouse leaves. A part the side can't have yet is left
// out, not greyed. Everything is an edit to LoadoutState, which goes to the server with the launch.
public partial class ShipLoadout
{
    private const int StripHeight = 164;
    private const int MostPacks = 12; // of one kind of cargo
    private const int TextWidth = 330;
    private const int FigureWidth = 122;
    private const int FigureGap = 12;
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
        byte? Research,
        Func<ShipClassDef, Fit, float> Of
    );

    // A figure of a part. `Better` says which way is good news: 1 = more, -1 = less, 0 = the pilot's call. A word instead of
    // the value is compared with nothing.
    private readonly record struct Figure(
        string Name,
        float Value,
        string Format = "0",
        string Unit = "",
        int Better = 0,
        string? Word = null
    )
    {
        public string Text => Word ?? Number(Value, Format) + Unit;

        // How far it is from the same figure of another part; null = nothing to say.
        public (string Text, Color Color)? Against(IEnumerable<Figure> others)
        {
            foreach (Figure other in others)
            {
                if (other.Name != Name || other.Unit != Unit || Word != null || other.Word != null)
                    continue;
                float more = Value - other.Value;
                string text = Number(more, Format.Contains(';') ? Format : $"+{Format};−{Format}");
                if (!text.Any(c => c is >= '1' and <= '9'))
                    return null;
                int good = MathF.Sign(more) * Better;
                return (
                    text,
                    good > 0 ? DesignTokens.Ok
                    : good < 0 ? DesignTokens.Danger
                    : DesignTokens.Text2
                );
            }
            return null;
        }

        private static string Number(float value, string format) =>
            value.ToString(format, System.Globalization.CultureInfo.InvariantCulture);
    }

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
        new("Mass", DesignTokens.GaugeFuel, "{0:0}", null, (h, fit) => h.Mass + fit.Load),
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
    private readonly StatLine _armorClass = new("Armor class", DesignTokens.GaugeArmor);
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

    // What the strip is about: where the picked slot is, what is in it, and the part in the list under the mouse.
    private string _partPlace = "";
    private (byte Kind, uint ItemId)? _partIn;
    private PartRow? _pointed;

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
        grid.AddChild(_armorClass);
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
        about.CustomMinimumSize = new Vector2(TextWidth, 0);
        about.AddThemeConstantOverride("separation", 2);
        _partText.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _partText.CustomMinimumSize = new Vector2(TextWidth, 0);
        _partText.MaxLinesVisible = 4; // as many as fit under the name
        _partText.AddThemeConstantOverride("line_spacing", 0);
        PartRow.Clipped(_partWhere);
        PartRow.Clipped(_partName);
        about.AddChild(_partWhere);
        about.AddChild(_partName);
        about.AddChild(_partText);
        row.AddChild(about);

        // As wide without figures, or the list beside it would move under the mouse.
        _partFigures.CustomMinimumSize = new Vector2(3 * FigureWidth + 2 * FigureGap, 0);
        _partFigures.SizeFlagsVertical = SizeFlags.ShrinkBegin;
        _partFigures.AddThemeConstantOverride("h_separation", FigureGap);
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
            var row = new CargoRow(CargoName(item), each + PriceTail(def, ItemKind.Cargo, id))
            {
                Count = _state.GetCargoCount(classId, id),
            };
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
                    $"Slot {i + 1}" + (spare is { } priced ? PriceTail(def, priced.Kind, priced.ItemId) : ""),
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

    private EquipmentDef? EquipmentIn(byte classId, ShipClassDef def, byte slot, LoadoutState? state = null) =>
        (state ?? _state).AssignedEquipment(classId, slot, def) is ushort id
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
        int cost = LaunchCost(classId);
        string split =
            cost == def.Cost
                ? ""
                : $"Ship {(def.Cost == 0 ? "free" : Investments.Credits(def.Cost))}, load {Investments.Credits(cost - def.Cost)}";
        _costReadout.Set(cost == 0 ? "Free" : Investments.Credits(cost), "Cost", detail: split);
    }

    // ---- statistics ----------------------------------------------------------

    // Each bar compares the ship with the best of all hulls the side can fly now, and with itself as it left the factory.
    // `trial` = the loadout with the part under the mouse.
    private void RefreshStatistics(ShipClassDef def, LoadoutState? trial = null)
    {
        byte team = Team;
        var teams = _world.TeamState;
        Fit own = FitOf(trial ?? _state, def);
        var rivals = _defs.BuildableShips().Where(s => _defs.Offered(team, s.ClassId, teams)).Append(def).ToList();
        for (int i = 0; i < Stats.Length; i++)
        {
            Stat stat = Stats[i];
            float boost = stat.Research is { } attribute ? teams.TeamAttr(team, attribute) : 1f;
            if (stat.Research == TeamStateStore.AttrSignature)
                boost = 1f / boost;
            float now = stat.Of(def, own) * boost;
            float factory = stat.Of(def, FitOf(_factory, def));
            float most = Mathf.Max(Mathf.Max(now, factory), rivals.Max(s => stat.Of(s, FitOf(_factory, s)) * boost));
            string text = string.Format(System.Globalization.CultureInfo.InvariantCulture, stat.Format, now);
            _statLines[i].Set(text, most > 0f ? now / most : 0f, most > 0f ? factory / most : 0f);
        }
        _armorClass.Set(_defs.DefenseName(def.DefenseType), null);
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
                state == _factory
                    ? _defs.GetEquipment(def.DefaultEquipmentFor(slot))
                    : EquipmentIn(classId, def, slot, state);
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
        _optionsBox.Visible = false;
        _pointed = null;
        RefreshCloakPreview();
        if (_picked is not { } slot || _classId is not byte classId || !_defs.TryGetShipDef(classId, out ShipClassDef def))
        {
            Empty(_partFigures);
            Empty(_partPicture);
            _partWhere.Text = _partName.Text = _partText.Text = "";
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
            case SlotKind.Cargo:
                Show(def, "Cargo hold", (ItemKind.Cargo, slot.Id));
                break;
        }
    }

    // The picked slot and what is in it.
    private void Show(ShipClassDef def, string where, (byte Kind, uint ItemId)? part)
    {
        (_partPlace, _partIn) = (where, part);
        ShowPart(def, part);
    }

    // A part in the picked slot, really or to try it, next to the one it would replace. A spare replaces nothing, so it is
    // compared with what does its job now.
    private void ShowPart(ShipClassDef def, (byte Kind, uint ItemId)? part)
    {
        Empty(_partFigures);
        Empty(_partPicture);
        bool spare = _picked is { Kind: SlotKind.Spare };
        bool forOthers = spare && part is { } aboard && !_defs.UsableOn(def, aboard.Kind, aboard.ItemId);
        var other =
            forOthers ? null
            : spare && part is { } packed ? MountedLike(def, packed)
            : _partIn;
        if (other == part)
            other = null;
        _partWhere.Text =
            other is { } replaced ? $"{_partPlace}, {(spare && part != null ? "next to" : "instead of")} {NameOf(replaced)}"
            : forOthers ? $"{_partPlace}, for others"
            : _partPlace;
        _partName.Text = part is { } named ? NameOf(named) : "Empty";
        _partText.Text =
            part is { } described ? (forOthers ? $"{Fits(described)}. " : "") + TextOf(described)
            : spare ? "What you pack here you can mount or load in flight. It adds weight, but no payload."
            : "Nothing is mounted here.";
        if (part is not { } shown)
            return;
        if (PartPicture.OfItem(_defs, shown.Kind, shown.ItemId) is { } picture)
            _partPicture.AddChild(new PartPicture(picture) { CustomMinimumSize = BigPicture });
        List<Figure> others = other is { } o ? FiguresOf(def, o).ToList() : [];
        foreach (Figure figure in FiguresOf(def, shown))
        {
            var cell = new VBoxContainer { CustomMinimumSize = new Vector2(FigureWidth, 0) };
            cell.AddThemeConstantOverride("separation", -2);
            cell.AddChild(UiKit.MakeLabel(figure.Name, UiKit.TextStyle.Caption));
            var line = new HBoxContainer();
            line.AddThemeConstantOverride("separation", 6);
            line.AddChild(UiKit.MakeLabel(figure.Text, UiKit.TextStyle.Data));
            if (figure.Against(others) is { } difference)
            {
                Label more = PartRow.Clipped(UiKit.MakeLabel(difference.Text, UiKit.TextStyle.Caption, difference.Color));
                more.SizeFlagsHorizontal = SizeFlags.ExpandFill;
                line.AddChild(more);
            }
            cell.AddChild(line);
            _partFigures.AddChild(cell);
        }
    }

    // What is mounted now that does the same job as a spare; null = nothing, or it is cargo.
    private (byte Kind, uint ItemId)? MountedLike(ShipClassDef def, (byte Kind, uint ItemId) spare)
    {
        if (spare.Kind == ItemKind.Equipment)
            return _defs.GetEquipment((ushort)spare.ItemId) is { } e ? ItemOf(EquipmentIn(def.ClassId, def, e.Slot)) : null;
        if (spare.Kind == ItemKind.Cargo || _defs.GetWeapon(spare.ItemId) is not { } w)
            return null;
        return def
            .Hardpoints.Where(hp => LoadoutState.Compatible(hp, w))
            .Select(hp => ItemOf(WeaponIn(def.ClassId, hp)))
            .FirstOrDefault(mounted => mounted?.Kind == spare.Kind);
    }

    private static (byte Kind, uint ItemId)? ItemOf(WeaponDef? w) =>
        w is null ? null : (w.Kind == WeaponKind.Missile ? ItemKind.Missiles : ItemKind.Gun, w.WeaponId);

    private static (byte Kind, uint ItemId)? ItemOf(EquipmentDef? e) =>
        e is null ? null : (ItemKind.Equipment, (uint)e.EquipmentId);

    // A part to put in the picked slot, or null to empty it. `assign` writes it into a loadout: the real one on a click, a
    // copy while the mouse is on it. The list itself stays as it is then, or the rows would change under the mouse. `line` =
    // what to say below the name instead of its figures.
    private void Offer(
        ShipClassDef def,
        (byte Kind, uint ItemId)? part,
        string right,
        bool inUse,
        Action<LoadoutState> assign,
        Action? after = null,
        string? line = null
    )
    {
        bool captured = part is { } p && IsCaptured(p.Kind, p.ItemId);
        var row = new PartRow(
            part is { } named ? NameOf(named) : "Nothing",
            line ?? (part is { } offered ? GistOf(def, offered) : "Leave the slot empty"),
            captured ? "Captured" // alone, or a long name is cut
                : inUse ? "In use"
                : right,
            captured ? DesignTokens.Warn : null,
            wide: true
        )
        {
            Selected = inUse,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
        };
        if (!inUse)
            row.Picked += () =>
            {
                assign(_state);
                after?.Invoke();
                SfxManager.Instance?.PlayUi(SfxManager.SfxId.LoadoutChange);
                RefreshLoadoutViews();
            };
        row.Pointed += on =>
        {
            if (on)
            {
                _pointed = row;
                LoadoutState trial = _state.CopyOf(def.ClassId);
                assign(trial);
                ShowPart(def, part);
                RefreshStatistics(def, trial);
            }
            else if (_pointed == row) // not when the next row already has the mouse, or the list is written anew
            {
                _pointed = null;
                ShowPart(def, _partIn);
                RefreshStatistics(def);
            }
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
        Show(def, where, ItemOf(w));

        foreach (WeaponDef fits in _defs.AllWeapons())
        {
            if (
                !(turret ? LoadoutState.TurretAccepts(hp, fits) : LoadoutState.Compatible(hp, fits))
                || !(ArsenalVisible(fits, Team) || (!turret && IsCaptured(fits)))
            )
                continue;
            uint id = fits.WeaponId;
            if (turret) // the gunner in that seat sees the new gun at once
                Offer(
                    def,
                    ItemOf(fits),
                    "",
                    w?.WeaponId == id,
                    s => s.AssignTurret(classId, hp.Index, id),
                    after: () => SendHangarIntent()
                );
            else
                Offer(def, ItemOf(fits), $"Payload {fits.Mass:0}", w?.WeaponId == id, s =>
                {
                    _state.Captured?.MakeRoom(s, def, KindOf(fits), id);
                    s.Assign(classId, hp.Index, id);
                });
        }
        if (!turret)
            Offer(def, null, "", w is null, s => s.Assign(classId, hp.Index, null));
    }

    private void ShowEquipment(byte classId, ShipClassDef def, byte slot)
    {
        (_, string tag, string kind) = EquipmentSlots.First(e => e.Slot == slot);
        EquipmentDef? part = EquipmentIn(classId, def, slot);
        Show(def, $"{tag}, {kind.ToLowerInvariant()}", ItemOf(part));
        foreach (EquipmentDef fits in _defs.AllowedEquipment(classId, slot))
        {
            ushort id = fits.EquipmentId;
            if (!IsCaptured(ItemKind.Equipment, id) && !_defs.EquipmentVisible(fits, Team, _world.TeamState))
                continue;
            Offer(def, ItemOf(fits), "", part?.EquipmentId == id, s =>
            {
                _state.Captured?.MakeRoom(s, def, ItemKind.Equipment, id);
                s.AssignEquipment(classId, slot, id);
            });
        }
        Offer(def, null, "", part is null, s => s.AssignEquipment(classId, slot, null));
    }

    // A slot of the hold, and everything to put there: what this ship can use, and behind a line of its own the rest, to
    // drop for a teammate.
    private void ShowSpare(byte classId, ShipClassDef def, uint slot)
    {
        var spare = SpareIn(classId, slot);
        Show(def, $"Spares, slot {slot + 1}", spare);

        var items = Packable();
        foreach (var (kind, id, _) in items.Where(i => _defs.UsableOn(def, i.Kind, i.Id)))
            OfferSpare(kind, id);
        Offer(def, null, "", spare is null, s => s.SetSpare(classId, (int)slot, null));

        // Of no use to anyone: a part for a ship the side can't fly yet.
        var others = items.FindAll(i =>
            !_defs.UsableOn(def, i.Kind, i.Id) && (IsCaptured(i.Kind, i.Id) || ShipsFor((i.Kind, i.Id)).Any())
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
            var heading = new MarginContainer();
            heading.AddThemeConstantOverride("margin_left", 12); // in line with the names
            heading.AddThemeConstantOverride("margin_top", 8);
            heading.AddChild(UiKit.MakeLabel(SpareKinds[group.Key], UiKit.TextStyle.Label));
            _options.AddChild(heading);
            NewLine();
            foreach (var (kind, id, _) in group)
                OfferSpare(kind, id, Fits((kind, id)));
        }

        // The list has two columns: fill up the line it is on.
        void NewLine()
        {
            if (_options.GetChildren().Count(c => !c.IsQueuedForDeletion()) % _options.Columns != 0)
                _options.AddChild(new Control { MouseFilter = MouseFilterEnum.Ignore });
        }

        void OfferSpare(byte kind, uint id, string? line = null) =>
            Offer(
                def,
                (kind, id),
                $"Weight {SpareMass(def, kind, id):0.#}",
                spare == (kind, id),
                s =>
                {
                    _state.Captured?.MakeRoom(s, def, kind, id);
                    s.SetSpare(classId, (int)slot, (kind, id));
                },
                line: line
            );
    }

    // The ships the side can fly that have a use for a part.
    private IEnumerable<ShipClassDef> ShipsFor((byte Kind, uint ItemId) part) =>
        _defs
            .BuildableShips()
            .Where(s => _defs.Offered(Team, s.ClassId, _world.TeamState) && _defs.UsableOn(s, part.Kind, part.ItemId));

    private string Fits((byte Kind, uint ItemId) part)
    {
        string names = string.Join(", ", ShipsFor(part).Select(s => s.Name));
        return names.Length > 0 ? $"Fits: {names}" : "Fits none of our ships";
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

    private int PriceOf(ShipClassDef def, byte kind, uint itemId) =>
        _defs.ItemPrice(def, kind, itemId, Team, _world.TeamState);

    // The end of an item's line: what a full rack or a pack costs, if anything.
    private string PriceTail(ShipClassDef def, byte kind, uint itemId) =>
        PriceOf(def, kind, itemId) is > 0 and int price ? $", {Investments.Credits(price)} credits" : "";

    // ---- what a part does ----------------------------------------------------

    private static float Seconds(uint ticks) => ticks / FlightModel.TickRate;

    private string NameOf((byte Kind, uint ItemId) part) =>
        part.Kind == ItemKind.Cargo && _defs.GetCargoItem(part.ItemId) is { } item
            ? CargoName(item)
            : _defs.ItemName(part.Kind, part.ItemId);

    private string TextOf((byte Kind, uint ItemId) part) =>
        part.Kind switch
        {
            ItemKind.Cargo => $"{_defs.GetCargoItem(part.ItemId)?.Description} {TargetsOf(DispenserOf(part.ItemId))}".Trim(),
            ItemKind.Equipment => _defs.GetEquipment((ushort)part.ItemId)?.Description ?? "",
            _ => _defs.GetWeapon(part.ItemId) is { } w ? $"{TraitsOf(w)} {TargetsOf(w)}".Trim() : "",
        };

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
        if (w.CanDamageBase && w.DamageVs.Length == 0) // the others say how good they are at it
            traits.Add("Damages bases too.");
        return string.Join(" ", traits);
    }

    // What it is good and bad against, if it does any damage.
    private string TargetsOf(WeaponDef? w) =>
        w != null && (w.Kind.IsGun() || w.Kind is WeaponKind.Missile or WeaponKind.Mine || w.IsArmedProbe())
            ? DamageWords.Describe(w, _defs.DefenseTypes)
            : "";

    // What drops this cargo, at the tier the side has now; null for fuel and ammunition.
    private WeaponDef? DispenserOf(uint cargoId) =>
        _defs.DispenserForCargo(cargoId) is { } first ? _defs.GetWeapon(MigrateTier(first.WeaponId, Team)) : null;

    private float Boost(byte attribute) => _world.TeamState.TeamAttr(Team, attribute);

    // The gist of a part in one line, for the list of what fits: its first two figures, or the first and its price.
    private string GistOf(ShipClassDef def, (byte Kind, uint ItemId) part)
    {
        string price = PriceTail(def, part.Kind, part.ItemId);
        var figures = FiguresOf(def, part).Take(price.Length > 0 ? 1 : 2);
        string line = string.Join(", ", figures.Select(f => $"{f.Name.ToLowerInvariant()} {f.Text}"));
        return line.Length > 0 ? char.ToUpperInvariant(line[0]) + line[1..] + price : "";
    }

    // All figures of a part on this ship, with the side's research. The two that matter most come first. At most nine: the
    // strip has three rows.
    private IEnumerable<Figure> FiguresOf(ShipClassDef def, (byte Kind, uint ItemId) part)
    {
        var figures = part.Kind switch
        {
            ItemKind.Cargo => _defs.GetCargoItem(part.ItemId) is { } item ? FiguresOf(def, item) : [],
            ItemKind.Equipment => _defs.GetEquipment((ushort)part.ItemId) is { } e ? FiguresOf(def, e) : [],
            _ => _defs.GetWeapon(part.ItemId) is { } w ? FiguresOf(def, w) : [],
        };
        if (PriceOf(def, part.Kind, part.ItemId) is > 0 and int price)
            figures = figures.Append(new("Credits", price, "#,0", Better: -1));
        // A spare takes no payload, and neither do equipment and a gunner's gun.
        if (_picked is { Kind: SlotKind.Spare } || part.Kind == ItemKind.Equipment)
            return figures.Append(new("Weight", SpareMass(def, part.Kind, part.ItemId), "0.#", Better: -1));
        if (_picked is { Kind: SlotKind.Turret })
            return figures;
        float payload =
            part.Kind == ItemKind.Cargo
                ? _defs.GetCargoItem(part.ItemId)?.Mass ?? 0f
                : _defs.GetWeapon(part.ItemId)?.Mass ?? 0f;
        return figures.Append(new("Payload", payload, Better: -1));
    }

    private IEnumerable<Figure> FiguresOf(ShipClassDef def, WeaponDef w)
    {
        w = _defs.TeamGun(Team, w, _world.TeamState);
        string does = w.IsHealing ? "Repairs" : "Damage";
        if (w.Kind == WeaponKind.Missile)
        {
            yield return new(does, w.Damage * Boost(TeamStateStore.AttrMissileDamage), "0.#", Better: 1);
            yield return new("Range", w.LockRange, Unit: " u", Better: 1);
            yield return new("Locks in", w.LockTime, "0.##", " s", -1, w.MaxLock > 0f ? null : "No lock");
            if (w.MaxLock > 0f)
                yield return new("Maximum lock", w.MaxLock, "0%", Better: 1);
            yield return new("Top speed", w.ProjectileSpeed + w.MissileAccel * Seconds(w.ProjectileLifeTicks), Unit: " u/s");
            yield return new("In the rack", def.MagazineOf(w), Better: 1);
        }
        else
        {
            // A shot that explodes does its blast on top of the hit itself.
            float shot =
                (w.Kind == WeaponKind.Bolt ? w.Damage + w.BlastPower : w.Damage) * Boost(TeamStateStore.AttrGunDamage);
            float rate = w.FireIntervalTicks > 0 ? FlightModel.TickRate / w.FireIntervalTicks : 0f;
            yield return new(does, shot * rate, "0.#", " per s", 1);
            yield return new("Range", w.Reach(), Unit: " u", Better: 1);
            yield return new(w.IsHealing ? "One repair" : "One shot", shot, "0.#", Better: 1);
            yield return new("Rate", rate, "0.#", " per s");
            if (w.Kind == WeaponKind.Bolt)
                yield return new("Shot speed", w.ProjectileSpeed, Unit: " u/s");
            if (w.AmmoPerShot > 0)
                yield return new("Ammo per shot", w.AmmoPerShot, Better: -1);
            if (w.EnergyPerShot > 0f)
                yield return new("Energy per shot", w.EnergyPerShot, "0.#", Better: -1);
        }
        if (w.Signature != 0f)
            yield return new(w.Kind.IsGun() ? "Signature, firing" : "Signature", w.Signature, "+0%;−0%");
    }

    private IEnumerable<Figure> FiguresOf(ShipClassDef def, EquipmentDef e)
    {
        switch (e.Slot)
        {
            case EquipmentDef.SlotShield:
                yield return new("Strength", e.MaxStrength * Boost(TeamStateStore.AttrMaxShieldShip), Better: 1);
                yield return new(
                    "Recharge",
                    e.RegenRate * Boost(TeamStateStore.AttrShieldRegenerationShip),
                    "0.##",
                    " per s",
                    1
                );
                if (e.RechargeDelaySec > 0f)
                    yield return new("Delay after a hit", e.RechargeDelaySec, "0.#", " s", -1);
                if (_defs.DefenseName(e.DefenseType) is { Length: > 0 } shieldClass)
                    yield return new("Class", 0f, Word: shieldClass);
                break;
            case EquipmentDef.SlotAfterburner:
                FlightBoost research = _world.TeamState.FlightBoostOf(Team);
                if (e.AbThrust < 0f) // a retro booster
                    yield return new("Brakes by", -e.AbThrust * research.Thrust / def.Mass, Unit: " u/s²", Better: 1);
                else
                    yield return new("Top speed", ShipStats.FromDef(def, e, research).BoostedSpeed, Unit: " u/s", Better: 1);
                bool burnsFuel = def.MaxFuel > 0f && e.FuelDrain > 0f;
                yield return new(
                    "Full tank",
                    burnsFuel ? def.MaxFuel / e.FuelDrain : 0f,
                    Unit: " s",
                    Better: 1,
                    Word: burnsFuel ? null : "No limit"
                );
                break;
            case EquipmentDef.SlotCloak:
                yield return new("Hides", e.MaxCloaking, "0%", Better: 1);
                float lasts = ShipResources.CloakSeconds(
                    ShipResources.StatsFor(def, e, Boost(TeamStateStore.AttrMaxEnergy), 0, null)
                );
                yield return new(
                    "Full energy",
                    lasts,
                    Unit: " s",
                    Better: 1,
                    Word: float.IsFinite(lasts) ? null : "No limit"
                );
                break;
        }
        if (e.Signature != 0f)
            yield return new(
                e.Slot == EquipmentDef.SlotAfterburner ? "Signature, burning" : "Signature",
                e.Signature,
                "+0%;−0%"
            );
    }

    private IEnumerable<Figure> FiguresOf(ShipClassDef def, CargoItemDef item)
    {
        WeaponDef? w = DispenserOf(item.CargoId);
        if (w?.Kind == WeaponKind.Mine)
        {
            if (w.MineEndurance > 0f) // all a field has in it
                yield return new("Damage", 0f, Word: $"up to {w.MineEndurance:0}");
            yield return new("Lasts", Seconds(w.ProjectileLifeTicks), Unit: " s");
            yield return new("Field", w.MineCloudRadius, Unit: " u");
            yield return new("Signature", w.MineSignature / Boost(TeamStateStore.AttrSignature), "0%");
        }
        if (w?.Kind == WeaponKind.Chaff)
            yield return new("Strength", w.ChaffStrength, "0.##");
        if (w?.Kind == WeaponKind.Probe)
        {
            if (w.ProbeSightRadius > 0f)
                yield return new("Sees", w.ProbeSightRadius * Boost(TeamStateStore.AttrScanRange), Unit: " u");
            yield return new("Lasts", w.ProbeLifespanSec, Unit: " s");
            yield return new("Hit points", w.HitPoints, "0.#", Word: w.HitPoints > 0f ? null : "Can't be hit");
            yield return new("Signature", w.ProbeSignature / Boost(TeamStateStore.AttrSignature), "0%");
        }
        if (item.FuelPerCharge > 0f)
            yield return new("Fuel", item.FuelPerCharge, Word: item.FuelPerCharge >= def.MaxFuel ? "a full tank" : null);
        if (item.AmmoPerCharge > 0)
            yield return new("Rounds", item.AmmoPerCharge);
        yield return new("In a pack", item.ChargesPerPack);
        if (item.ReloadTicks > 0 || w?.ReloadTicks > 0)
            yield return new("Loads in", Seconds(item.ReloadTicks > 0 ? item.ReloadTicks : w!.ReloadTicks), "0.#", " s");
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
