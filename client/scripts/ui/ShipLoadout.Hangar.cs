using System;
using System.Collections.Generic;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;

namespace StellarAllegiance.Ui;

// =====================================================================
//  ShipLoadout.Hangar.cs — HANGAR TAB BODY (partial of ShipLoadout)
//
//  The HANGAR tab's center + right columns, the horizontal ship-class card strip, the cargo hold,
//  and the --hangar-demo self-drive harness. Split out of ShipLoadout.cs (which owns the tab shell,
//  top/launch bars, and spawn gate) to keep each file manageable. All fields are declared in the
//  main partial; behavior is preserved exactly from the pre-tab version, minus the old vertical
//  ship-list column (now the card strip above the preview bay).
// =====================================================================
public partial class ShipLoadout
{
    // Hangar sizes that sit off the DesignTokens type scale, named for their row.
    private const int ArsenalFitSize = 10; // "fits N" note beside the arsenal title
    private const int CargoNameSize = 12; // an arsenal row's item name

    // -- right column: EQUIPMENT section (shield / afterburner / cloak slots) -----------------------
    private Control _equipSection = null!;
    private VBoxContainer _equipList = null!;
    private readonly List<(byte Slot, LoadoutSlot Row)> _equipRows = new();

    // Slot byte, hardpoint-style tag, and header word — one row order for BuildEquipmentSection,
    // RefreshEquipmentArsenal (ShipLoadout.cs) and the UiShowcase fixture.
    private static readonly (byte Slot, string Tag, string Kind)[] EquipmentSlots =
    {
        (EquipmentDef.SlotShield, "E1", "SHIELD"),
        (EquipmentDef.SlotAfterburner, "E2", "AFTERBURNER"),
        (EquipmentDef.SlotCloak, "E3", "CLOAK"),
    };

    // Hangar tab content: [ center column (card strip + 3D preview + stats) | right column ].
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

        var hb = new HBoxContainer();
        hb.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        hb.AddThemeConstantOverride("separation", 0);
        hb.AddChild(BuildCenterColumn());
        hb.AddChild(BuildRightColumn());
        return hb;
    }

    // ---- center: card strip + ship detail + 3D render --------------------------

    private Control BuildCenterColumn()
    {
        var col = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        col.AddThemeConstantOverride("separation", 12);

        var pad = new MarginContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        pad.AddThemeConstantOverride("margin_left", 24);
        pad.AddThemeConstantOverride("margin_right", 32);
        pad.AddThemeConstantOverride("margin_top", 18);
        pad.AddThemeConstantOverride("margin_bottom", 12);
        pad.AddChild(col);

        // Ship-class card strip — horizontal, above the preview bay (replaces the old ship-list column).
        // Both it and its label belong to the captain's view: the CREWING variant of this tab hides
        // them (a gunner picks no hull) — see ApplyTabVisibility.
        _shipClassLabel = UiKit.MakeLabel("SHIP CLASS", UiKit.TextStyle.Label, DesignTokens.TextDim);
        col.AddChild(_shipClassLabel);
        _cardStripScroll = BuildShipCardStrip();
        col.AddChild(_cardStripScroll);

        var header = new HBoxContainer();
        var titleCol = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        titleCol.AddThemeConstantOverride("separation", 0);
        _roleLabel = UiKit.MakeLabel("", UiKit.TextStyle.Label, DesignTokens.TeamAccent);
        _nameLabel = UiKit.MakeLabel("", UiKit.TextStyle.Display);
        titleCol.AddChild(_roleLabel);
        titleCol.AddChild(_nameLabel);
        header.AddChild(titleCol);
        _hullLabel = UiKit.MakeLabel("", UiKit.TextStyle.Data, DesignTokens.Text2);
        _hullLabel.VerticalAlignment = VerticalAlignment.Top;
        _hullLabel.AddThemeConstantOverride("outline_size", 6);
        _hullLabel.AddThemeColorOverride("font_outline_color", new Color(DesignTokens.Void, 0.75f));
        header.AddChild(_hullLabel);
        col.AddChild(header);

        // CREWING notice bar — only visible while riding a teammate's station (hidden in the hangar).
        _crewNotice = BuildCrewNotice();
        col.AddChild(_crewNotice);

        // The gap where the ship shows through from behind. It takes the preview's input and draws the markers.
        _markers = new HardpointMarkerOverlay
        {
            SizeFlagsVertical = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0, 240),
        };
        _markers.Init(_preview, IsSlotFilled, TurretMarkerFor);
        _preview.Gap = _markers;
        col.AddChild(_markers);
        _previewShade.Clear = _markers;
        _preview.HardpointClicked += OnMountClicked;

        // Stats + description. Captain-only (a gunner is looking at someone else's hull).
        var lower = new HBoxContainer();
        lower.AddThemeConstantOverride("separation", 28);
        _statsRow = lower;
        col.AddChild(lower);
        var stats = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsStretchRatio = 1.3f };
        stats.AddThemeConstantOverride("separation", 10);
        lower.AddChild(stats);
        foreach (string stat in StatNames)
        {
            var head = new HBoxContainer();
            var name = UiKit.MakeLabel(stat, UiKit.TextStyle.Data, DesignTokens.TextDim);
            name.AddThemeFontSizeOverride("font_size", DesignTokens.CaptionSize);
            name.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            var value = UiKit.MakeLabel("", UiKit.TextStyle.Data);
            value.AddThemeFontSizeOverride("font_size", DesignTokens.CaptionSize);
            head.AddChild(name);
            head.AddChild(value);
            var bar = new SegmentedBar { Segments = 24, CustomMinimumSize = new Vector2(0, 8) };
            bar.Fill = stat switch
            {
                "ARMOR" => DesignTokens.Ok,
                "PAYLOAD" => DesignTokens.Warn,
                "SIGNATURE" => DesignTokens.Secondary,
                _ => DesignTokens.TeamAccent,
            };
            stats.AddChild(head);
            stats.AddChild(bar);
            _statBars.Add((value, bar));
        }
        _descLabel = UiKit.MakeLabel("", UiKit.TextStyle.Body, DesignTokens.Data);
        _descLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _descLabel.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        lower.AddChild(_descLabel);

        return pad;
    }

    // Horizontal scrolling strip of compact ship-class cards. Populated by RebuildShipCards once
    // the streamed defs land; until then it politely waits (no baked hull list).
    private Control BuildShipCardStrip()
    {
        var scroll = new ScrollContainer
        {
            CustomMinimumSize = new Vector2(0, 92),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            VerticalScrollMode = ScrollContainer.ScrollMode.Disabled,
        };
        _cardStrip = new HBoxContainer { SizeFlagsVertical = SizeFlags.ExpandFill };
        _cardStrip.AddThemeConstantOverride("separation", 10);
        scroll.AddChild(_cardStrip);
        _cardStrip.AddChild(UiKit.MakeLabel("AWAITING HULL TELEMETRY…", UiKit.TextStyle.Data, DesignTokens.TextDim));
        return scroll;
    }

    private void RebuildShipCards(List<ShipClassDef> ships)
    {
        foreach (var child in _cardStrip.GetChildren())
            child.QueueFree();
        _shipCards.Clear();

        foreach (ShipClassDef def in ships)
        {
            byte classId = def.ClassId;
            (string icon, string role, _) = FlavorOf(classId);
            var card = new ShipCard();
            card.Configure(icon, def.Name.ToUpperInvariant(), $"{role} · {def.Cost} CR");
            card.Pressed += () => SelectShip(classId);
            _cardStrip.AddChild(card);
            _shipCards.Add((classId, card));
        }
        _cardGateSig = long.MinValue; // force a state refresh next frame
    }

    // The strip lists only what can fly from here: hulls the team has unlocked (a better model takes the place
    // of the one it replaces) and the SELECTED base can launch. One the team can't afford yet stays, greyed,
    // because credits come and go.
    private bool Listed(byte classId) =>
        _defs.Offered(Team, classId, _world.TeamState)
        && (_sidebar.SelectedBaseId == 0 || _defs.HullMayLaunchFrom(classId, _sidebar.SelectedBaseType));

    // Shows and greys the cards by the same gate as the LAUNCH button. Only reruns when its inputs
    // (credits/unlocks/selected base) change.
    private void RefreshShipCardStates(byte team)
    {
        byte selBaseType = _sidebar.SelectedBaseType;
        bool haveBase = _sidebar.SelectedBaseId != 0;
        long sig = team + 1L + (long)_world.TeamState.Credits(team) * 131L + (haveBase ? (selBaseType + 2L) * 65537L : 0L);
        foreach (var (classId, _) in _shipCards)
            if (_world.TeamState.CheckSpawnGate(team, classId) == TeamStateStore.SpawnGate.Locked)
                sig ^= (long)(classId + 1) * 1000003L; // fold in lock state so an unlock re-styles
        if (sig == _cardGateSig)
            return;
        _cardGateSig = sig;

        foreach (var (classId, card) in _shipCards)
        {
            card.Visible = Listed(classId);
            card.SetGate(_world.TeamState.CheckSpawnGate(team, classId));
        }

        // The selected hull can go hidden under us: another base was picked, a better model was researched, or a
        // persisted last-ship pick landed before the first team state proved it locked. Its best model, else the
        // hull the screen would open on.
        if (_classId is byte sel && !Listed(sel))
        {
            byte next = _defs.BestHullOf(team, sel, _world.TeamState);
            if (!Listed(next))
                next = DefaultShipClassId(_defs.BuildableShips());
            if (Listed(next))
                SelectShip(next);
        }
    }

    // ---- right: hardpoints + arsenal + cargo ------------------------------------

    private Control BuildRightColumn()
    {
        var scroll = new ScrollContainer
        {
            CustomMinimumSize = new Vector2(380, 0),
            SizeFlagsVertical = SizeFlags.ExpandFill,
            // Fixed-width column: content must fit; long labels clip instead of pushing
            // a horizontal scrollbar (the cargo steppers were sliding off-screen).
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        };
        var col = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        col.AddThemeConstantOverride("separation", 12);
        var pad = new MarginContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        pad.AddThemeConstantOverride("margin_left", 14);
        pad.AddThemeConstantOverride("margin_right", 14);
        pad.AddThemeConstantOverride("margin_top", 18);
        pad.AddThemeConstantOverride("margin_bottom", 18);
        pad.AddChild(col);
        scroll.AddChild(pad);

        var head = new HBoxContainer();
        var title = UiKit.MakeLabel("▶ HARDPOINTS", UiKit.TextStyle.Label, DesignTokens.TextDim);
        title.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _slotCount = UiKit.MakeLabel("", UiKit.TextStyle.Data, DesignTokens.Text2);
        head.AddChild(title);
        head.AddChild(_slotCount);
        col.AddChild(head);

        // Payload capacity readout — placeholder numbers (LoadoutState) with real behavior.
        var payHead = new HBoxContainer();
        var payLabel = UiKit.MakeLabel("PAYLOAD CAPACITY", UiKit.TextStyle.Data, DesignTokens.TextDim);
        payLabel.AddThemeFontSizeOverride("font_size", DesignTokens.CaptionSize);
        payLabel.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _payloadText = UiKit.MakeLabel("", UiKit.TextStyle.Data);
        payHead.AddChild(payLabel);
        payHead.AddChild(_payloadText);
        col.AddChild(payHead);
        _payloadBar = new SegmentedBar
        {
            Segments = PayloadSegments,
            Fill = DesignTokens.TeamAccent,
            CustomMinimumSize = new Vector2(0, 8),
        };
        col.AddChild(_payloadBar);
        _overCapacity = UiKit.MakeLabel(
            "⚠ OVER CAPACITY — strip a slot to launch",
            UiKit.TextStyle.Data,
            DesignTokens.DangerText
        );
        _overCapacity.AddThemeFontSizeOverride("font_size", DesignTokens.CaptionSize);
        _overCapacity.Visible = false;
        col.AddChild(_overCapacity);

        _slotList = new VBoxContainer();
        _slotList.AddThemeConstantOverride("separation", 7);
        col.AddChild(_slotList);

        // ▶ TURRET STATIONS — the crew-served stations of THIS hull (hidden on hulls with none).
        col.AddChild(BuildTurretSection());

        // ▶ EQUIPMENT — the shield / afterburner / cloak slots this hull actually has (equipment PR;
        // hidden-not-greyed on a slot the hull allows nothing for).
        col.AddChild(BuildEquipmentSection());

        col.AddChild(new DiamondDivider());

        // Arsenal frame — tinted container listing what fits the selected slot.
        _arsenalFrame = new PanelContainer { Visible = false };
        var frameSb = new StyleBoxFlat
        {
            BgColor = new Color(DesignTokens.TeamAccentBase, 0.08f),
            BorderColor = DesignTokens.TeamAccentBase,
            AntiAliasing = false,
        };
        frameSb.SetCornerRadiusAll(0);
        frameSb.SetBorderWidthAll(1);
        frameSb.SetContentMarginAll(12);
        _arsenalFrame.AddThemeStyleboxOverride("panel", frameSb);
        var frameCol = new VBoxContainer();
        frameCol.AddThemeConstantOverride("separation", 8);
        _arsenalFrame.AddChild(frameCol);
        var frameHead = new HBoxContainer();
        _arsenalTitle = UiKit.MakeLabel("", UiKit.TextStyle.Data, DesignTokens.Data);
        _arsenalTitle.AddThemeFontSizeOverride("font_size", DesignTokens.CaptionSize);
        _arsenalTitle.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _arsenalFit = UiKit.MakeLabel("", UiKit.TextStyle.Data, DesignTokens.Text2);
        _arsenalFit.AddThemeFontSizeOverride("font_size", ArsenalFitSize);
        frameHead.AddChild(_arsenalTitle);
        frameHead.AddChild(_arsenalFit);
        frameCol.AddChild(frameHead);
        _arsenalRows = new VBoxContainer();
        _arsenalRows.AddThemeConstantOverride("separation", 7);
        frameCol.AddChild(_arsenalRows);
        col.AddChild(_arsenalFrame);

        col.AddChild(BuildCargoSection());

        // The right column has TWO stacked variants — the captain's hardpoint/arsenal column above,
        // and the gunner's TURRET MANIFEST — with exactly one visible (ApplyTabVisibility). A hidden
        // BoxContainer child takes no space, so the visible one owns the full width.
        _rightHangarScroll = scroll;
        _rightCrewScroll = BuildCrewColumn();
        var host = new HBoxContainer { SizeFlagsVertical = SizeFlags.ExpandFill };
        host.AddThemeConstantOverride("separation", 0);
        host.AddChild(scroll);
        host.AddChild(_rightCrewScroll);
        return host;
    }

    private Control BuildCargoSection()
    {
        var panel = new HairlinePanel { Title = "CARGO HOLD" };
        _cargoList = new VBoxContainer();
        _cargoList.AddThemeConstantOverride("separation", 6);
        panel.AddChild(_cargoList);
        // Rows are streamed content (CargoItemDef) — populated by RefreshCargoSection once
        // the defs land (_Process), never from baked stubs.
        return panel;
    }

    // The cargo lines the team may load. One whose dispenser is not researched is HIDDEN, like the arsenal's
    // weapons: the server would refuse the hold and launch the default one.
    private List<CargoItemDef> VisibleCargo()
    {
        byte team = Team;
        return _defs
            .AllCargoItems()
            .FindAll(item =>
                _defs.DispenserForCargo(item.CargoId) is not WeaponDef w
                || Array.TrueForAll(w.RequiredTechIdx, t => _world.TeamState.OwnsTech(team, t))
            );
    }

    // Do two cargo lines share the one probe bay, the one mine bay or the one chaff dispenser?
    private bool SharesBay(uint a, uint b) =>
        _defs.DispenserForCargo(a) is { } bay && _defs.DispenserForCargo(b)?.Kind == bay.Kind;

    private void RefreshCargoSection(List<CargoItemDef> items)
    {
        _builtCargoCount = items.Count;
        foreach (var child in _cargoList.GetChildren())
            child.QueueFree();
        _cargoCounts.Clear();
        _firstCargoPlus = null;

        foreach (CargoItemDef item in items)
        {
            // Fuel cargo only applies to a hull with a modeled tank AND an afterburner slot to spend
            // it — HIDDEN (not greyed) on the rest, per the repo's inapplicable/unresearched-content
            // convention. SelectShip re-runs this refresh so the row set follows the hull pick.
            if (
                item.FuelPerCharge > 0f
                && (
                    _classId is not byte fuelCls
                    || !_defs.TryGetShipDef(fuelCls, out ShipClassDef fuelDef)
                    || fuelDef.MaxFuel <= 0f
                    || !_defs.HasEquipmentSlot(fuelCls, EquipmentDef.SlotAfterburner)
                )
            )
                continue;
            // Ammo packs (equipment PR) only apply to a hull with a magazine at all — same
            // hidden-not-greyed rule as fuel above (a MaxAmmo 0 hull mounts no ammo-costing gun).
            if (
                item.AmmoPerCharge > 0
                && (
                    _classId is not byte ammoCls
                    || !_defs.TryGetShipDef(ammoCls, out ShipClassDef ammoDef)
                    || ammoDef.MaxAmmo <= 0
                )
            )
                continue;
            uint itemId = item.CargoId;
            // A dispenser some hulls don't take (the Pulse Probe): hidden on those.
            if (
                _defs.DispenserForCargo(itemId) is { } dispenser
                && !(
                    _classId is byte cls
                    && _defs.TryGetShipDef(cls, out ShipClassDef cargoHull)
                    && cargoHull.TakesDispenser(dispenser)
                )
            )
                continue;
            var row = new HBoxContainer();
            row.AddThemeConstantOverride("separation", 10);
            var glyph = UiKit.MakeLabel(item.Glyph, UiKit.TextStyle.Data, DesignTokens.Secondary);
            glyph.CustomMinimumSize = new Vector2(20, 0);
            row.AddChild(glyph);
            var nameCol = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            nameCol.AddThemeConstantOverride("separation", 0);
            // Cargo lines are TIER-NEUTRAL — the def owning the CargoId is always tier 1 — while
            // research upgrades what actually deploys, so the row has to say which tier you'll
            // really carry or the hangar promises a weaker charge than the ship flies with (the
            // server picks the same tier in SeedDispenserAmmo, and WeaponsPanel shows it in flight).
            // The tier suffix keeps the row naming the CONSUMABLE rather than borrowing the
            // dispenser weapon's name; tier 1 reads exactly as it always has. Pure cargo (the fuel
            // pod deploys nothing) has no chain and is always just its own name.
            int tier = _defs.DispenserTier(itemId, Team, _world);
            string liveName = tier > 1 ? $"{item.Name} {tier}" : item.Name;
            var name = UiKit.MakeLabel(liveName.ToUpperInvariant(), UiKit.TextStyle.Data, DesignTokens.TextHi);
            name.AddThemeFontSizeOverride("font_size", CargoNameSize);
            // Dispensers load in PACKS of ChargesPerPack charges (one per press); show the multiplier
            // so the count reads as packs. Legacy single-charge items (ChargesPerPack 1) stay "EA".
            string cargoSub =
                item.ChargesPerPack > 1
                    ? $"{item.Mass:0} PAYLOAD/PACK · {item.ChargesPerPack}× CHARGES · {item.Description}"
                    : $"{item.Mass:0} PAYLOAD EA · {item.Description}";
            var sub = UiKit.MakeLabel(cargoSub, UiKit.TextStyle.Data, DesignTokens.TextDim);
            sub.AddThemeFontSizeOverride("font_size", DesignTokens.MicroSize);
            sub.ClipText = true;
            sub.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            nameCol.AddChild(name);
            nameCol.AddChild(sub);
            row.AddChild(nameCol);

            // Count stepper (− NN +). Rebuilt cheap: the count label is ours, the
            // buttons write straight into LoadoutState.
            var minus = UiKit.MakeButton("−", null, ButtonVariant.Secondary);
            var plus = UiKit.MakeButton("+", null, ButtonVariant.Secondary);
            minus.CustomMinimumSize = plus.CustomMinimumSize = new Vector2(30, 28);
            var count = UiKit.MakeLabel("00", UiKit.TextStyle.Data);
            count.CustomMinimumSize = new Vector2(32, 0);
            count.HorizontalAlignment = HorizontalAlignment.Center;
            count.VerticalAlignment = VerticalAlignment.Center;
            if (_classId is byte classId)
                count.Text = _state.GetCargoCount(classId, itemId).ToString("00");
            minus.Pressed += () => StepCargo(itemId, -1, count);
            plus.Pressed += () => StepCargo(itemId, +1, count);
            _firstCargoPlus ??= plus;
            row.AddChild(minus);
            row.AddChild(count);
            row.AddChild(plus);
            _cargoList.AddChild(row);
            _cargoCounts.Add((itemId, count));
        }
    }

    // ---- right: EQUIPMENT (shield / afterburner / cloak slots; equipment PR) --------------------

    // The "▶ EQUIPMENT" block: like BuildTurretSection, an always-present wrapper RefreshEquipmentSection
    // toggles Visible on/off (no equipment slot at all on a hull like the Miner shows nothing).
    private Control BuildEquipmentSection()
    {
        var box = new VBoxContainer { Visible = false };
        box.AddThemeConstantOverride("separation", 10);
        _equipSection = box;

        var head = new HBoxContainer();
        var title = UiKit.MakeLabel("▶ EQUIPMENT", UiKit.TextStyle.Label, DesignTokens.TextDim);
        title.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        head.AddChild(title);
        box.AddChild(head);

        _equipList = new VBoxContainer();
        _equipList.AddThemeConstantOverride("separation", 7);
        box.AddChild(_equipList);
        return box;
    }

    // Rebuild the equipment rows for the selected hull. Called from RefreshLoadoutViews (hull swap,
    // equip/unequip, reset). One row per slot the hull actually allows something for — a slot the hull
    // has none of (e.g. no shield at all) gets no row, hidden rather than greyed; a slot with nothing
    // currently picked shows "— EMPTY —" (a launch-empty choice is not "nothing to show").
    private void RefreshEquipmentSection()
    {
        foreach (Node child in _equipList.GetChildren())
            child.QueueFree();
        _equipRows.Clear();
        _equipSection.Visible = false;

        if (_classId is not byte classId || !_defs.TryGetShipDef(classId, out ShipClassDef def))
            return;

        byte team = Team;
        bool any = false;
        foreach (var (slot, tag, kind) in EquipmentSlots)
        {
            if (!_defs.HasEquipmentSlot(classId, slot))
                continue;
            any = true;
            ushort? picked = _state.AssignedEquipment(classId, slot, def);
            EquipmentDef? live = picked is ushort id
                ? _defs.GetEquipment(_defs.MigrateEquipmentTier(id, team, _world.TeamState))
                : null;
            var row = new LoadoutSlot();
            row.Configure(
                $"{tag} · {kind}",
                live?.Name.ToUpperInvariant() ?? "— EMPTY —",
                live != null ? EquipmentStatLine(live) : "",
                PartPicture.PathOf(live?.ModelName)
            );
            row.Selected = _selectedEquip == slot;
            row.Pressed += () => SelectEquip(slot);
            _equipList.AddChild(row);
            _equipRows.Add((slot, row));
        }
        _equipSection.Visible = any;
    }

    private void StepCargo(uint itemId, int delta, Label count)
    {
        if (_classId is not byte classId || !_defs.TryGetShipDef(classId, out ShipClassDef def))
            return;
        int cur = _state.GetCargoCount(classId, itemId);
        // Every probe type shares one bay, every mine type another and every chaff type a third, so loading one takes the others out.
        List<(uint itemId, Label count, int had)> swapped = [];
        if (delta > 0)
            foreach ((uint other, Label label) in _cargoCounts)
                if (other != itemId && SharesBay(itemId, other) && _state.GetCargoCount(classId, other) is > 0 and int had)
                {
                    swapped.Add((other, label, had));
                    _state.SetCargoCount(classId, other, 0);
                }
        int want = Math.Clamp(cur + delta, 0, 12);
        // The per-kind charge total (packs × ChargesPerPack) rides a wire byte — never let the pack
        // count push past 255 charges (the hard 12-pack cap already covers sane pack sizes).
        if (_defs.GetCargoItem(itemId) is CargoItemDef packItem && packItem.ChargesPerPack > 1)
            want = Math.Min(want, 255 / packItem.ChargesPerPack);
        // A bump is additionally clamped to the hull's REMAINING payload budget — you can't stock
        // past what the hull can carry (the server would just fall back to the hull default anyway).
        if (want > cur && _defs.GetCargoItem(itemId) is CargoItemDef item && item.Mass > 0f)
        {
            float used = _state.PayloadUsed(classId, def.Hardpoints, _defs.GetWeapon, _defs.GetCargoItem);
            int canAdd = Mathf.FloorToInt((def.PayloadCapacity - used) / item.Mass);
            if (canAdd < want - cur)
                want = cur + Math.Max(0, canAdd);
        }
        _state.SetCargoCount(classId, itemId, want);
        foreach ((uint other, Label label, int had) in swapped)
        {
            if (want == 0)
                _state.SetCargoCount(classId, other, had); // the new one doesn't fit: keep what was there
            label.Text = _state.GetCargoCount(classId, other).ToString("00");
        }
        count.Text = want.ToString("00");
        RefreshPayload();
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
            // New geometry: click the 2nd ship card in the strip (proves selection off the strip),
            // then a sidebar base row, before exercising the preview/arsenal/cargo as before.
            case 1:
                ClickShipCard(1);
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
            case 6:
                ClickFirstMarker();
                break;
            // The arsenal for a PRIMARY weapon hardpoint lists only researched weapons — the
            // unresearched heavy-cannon is hidden outright, not shown as a locked row.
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
                ClickAt(_firstCargoPlus!.GetGlobalRect().GetCenter());
                break;
            case 11:
                ClickAt(_firstCargoPlus!.GetGlobalRect().GetCenter());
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
            // RESEARCH tab: switch to it, pick the first AVAILABLE node, authorize it (we are solo =
            // commander), watch it complete, then confirm the bomber unlocks back in the hangar.
            case 15:
                ClickTab("RESEARCH");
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
                ClickTab("HANGAR");
                break;
            case 23:
                Snap("12-bomber-unlocked");
                break;
            // BUILD tab: snap the construction-catalog grid, then select a card so the shared detail
            // panel fills with the always-disabled CONSTRUCTORS OFFLINE footer.
            case 24:
                ClickTab("BUILD");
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
            // Back on the HANGAR tab, reopen a primary weapon slot and scroll the arsenal to its
            // foot — proves the unresearched heavy-cannon stays hidden (no ⚿ LOCKED row).
            case 28:
                ClickTab("HANGAR");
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
            // Equipment (equipment PR): switch to a hull with a cloak slot (Scout, found by content
            // rather than a card index so a hull reorder can't silently pick the wrong one), select
            // its CLOAK row, equip the one allowed part, then the SHIELD row — proving the arsenal's
            // LEAVE SLOT EMPTY + EQUIP rows and the preview's oscillating shimmer all work.
            case 32:
                ClickShipCardWithCloak();
                break;
            case 33:
                ClickEquipRow(EquipmentDef.SlotCloak);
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
                ClickShipCardAtLimit(fits: true);
                _demoWait = 0.45;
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
                ClickShipCardAtLimit(fits: false);
                _demoWait = 1.2;
                break;
            case 43:
                Snap("22-plain-view");
                ClickShipCard(0);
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

    // The equipment demo needs a hull that actually carries a cloak slot — found by content (the
    // Scout, in stock data) rather than a fixed card index, so the sequence survives a hull reorder.
    private void ClickShipCardWithCloak()
    {
        foreach ((byte classId, ShipCard card) in _shipCards)
            if (card.Visible && _defs.HasEquipmentSlot(classId, EquipmentDef.SlotCloak))
            {
                ClickCard(card);
                return;
            }
        GD.PrintErr("HANGAR_DEMO: no ship card with a cloak slot");
    }

    // The longest hull that fits in the hangar, or the shortest that doesn't.
    private void ClickShipCardAtLimit(bool fits)
    {
        ShipCard? found = null;
        float length = 0f;
        foreach ((byte classId, ShipCard card) in _shipCards)
            if (
                card.Visible
                && _defs.TryGetShipDef(classId, out ShipClassDef def)
                && def.ModelLength <= HangarRing.MaxShipLength == fits
                && (found == null || def.ModelLength > length == fits)
            )
                (found, length) = (card, def.ModelLength);
        if (found != null)
            ClickCard(found);
        else
            GD.Print($"HANGAR_DEMO: no hull listed at this base {(fits ? "fits" : "is too long for")} the hangar");
    }

    private void ClickCard(ShipCard card)
    {
        ((ScrollContainer)_cardStripScroll).EnsureControlVisible(card);
        GetTree().CreateTimer(0.1).Timeout += () => ClickAt(card.GetGlobalRect().GetCenter()); // once it has scrolled
    }

    private void ClickEquipRow(byte slot)
    {
        foreach ((byte s, LoadoutSlot row) in _equipRows)
            if (s == slot)
            {
                ClickAt(row.GetGlobalRect().GetCenter());
                return;
            }
        GD.PrintErr($"HANGAR_DEMO: no equipment row for slot {slot}");
    }

    private void ClickBuildCard()
    {
        if (_buildTab?.DemoFirstCardCenter() is Vector2 c)
            ClickAt(c);
        else
            GD.PrintErr("HANGAR_DEMO: no build card available");
    }

    // Scroll the right column to the bottom of the weapon list.
    private void ScrollArsenalToEnd()
    {
        Node? n = _arsenalRows;
        while (n != null && n is not ScrollContainer)
            n = n.GetParent();
        if (n is ScrollContainer sc)
            sc.ScrollVertical = (int)sc.GetVScrollBar().MaxValue;
    }

    // Click a top-bar tab button by its caption (HANGAR / BUILD / RESEARCH).
    private void ClickTab(string name)
    {
        var btn = FindButtonByText(this, name);
        if (btn != null)
            ClickAt(btn.GetGlobalRect().GetCenter());
        else
            GD.PrintErr($"HANGAR_DEMO: tab '{name}' not found");
    }

    private static ChamferButton? FindButtonByText(Node node, string text)
    {
        foreach (Node child in node.GetChildren())
        {
            if (child is ChamferButton cb && cb.Text == text)
                return cb;
            if (FindButtonByText(child, text) is ChamferButton found)
                return found;
        }
        return null;
    }

    private void ClickResearchNode()
    {
        if (_researchTab?.DemoFirstAvailableNodeCenter() is Vector2 c)
            ClickAt(c);
        else
            GD.PrintErr("HANGAR_DEMO: no available research node");
    }

    private void ClickAuthorize()
    {
        if (_researchTab?.DemoAuthorizeCenter() is Vector2 c)
            ClickAt(c);
        else
            GD.PrintErr("HANGAR_DEMO: authorize button not available");
    }

    private bool _demoLaunched;

    // The demo's LAUNCH landed: this hangar was auto-closed by the Hud, so the final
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

    // Click the Nth VISIBLE ship card in the strip (guarded — the harness may run with fewer
    // hulls, and tech-locked cards are hidden so they don't count).
    private void ClickShipCard(int idx)
    {
        foreach (var (_, card) in _shipCards)
            if (card.Visible && idx-- == 0)
            {
                ClickCard(card);
                return;
            }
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

    // Equip the first weapon row below "LEAVE SLOT EMPTY" so the demo swaps away from the
    // authored default. Rows further down can sit past the fold, where their layout rect
    // overlaps the launch bar and the synthetic click would land on LAUNCH instead.
    private void ClickArsenalRow()
    {
        int n = _arsenalRows.GetChildCount();
        if (n < 2)
        {
            GD.PrintErr("HANGAR_DEMO: arsenal not open");
            return;
        }
        var row = _arsenalRows.GetChild<Control>(1);
        ClickAt(row.GetGlobalRect().GetCenter());
    }

    // Compact ship-class card for the horizontal strip: class glyph, name, and a role · cost line.
    // Selected = cyan border + tint; unaffordable = greyed with a warn cost line. Tech-locked hulls
    // never render (RefreshShipCardStates hides their cards); the Locked style survives only for the
    // UiShowcase gallery. Cyan here is chrome (the selection cursor), never team identity.
    public sealed partial class ShipCard : PanelContainer
    {
        private const int SubSize = 10; // the role · cost line under the name — off the type scale

        private Label _glyph = null!;
        private Label _name = null!;
        private Label _sub = null!;
        private string _normalSub = "";
        private bool _selected;

        public event Action? Pressed;

        public bool Selected
        {
            get => _selected;
            set
            {
                _selected = value;
                Restyle();
            }
        }

        public override void _Ready() => EnsureBuilt();

        private void EnsureBuilt()
        {
            if (_glyph != null)
                return;
            CustomMinimumSize = new Vector2(156, 0);
            var col = new VBoxContainer();
            col.AddThemeConstantOverride("separation", 3);
            _glyph = UiKit.MakeLabel("◇", UiKit.TextStyle.Data, DesignTokens.TeamAccent);
            _glyph.AddThemeFontSizeOverride("font_size", DesignTokens.TitleSize);
            _name = UiKit.MakeLabel("", UiKit.TextStyle.Data, DesignTokens.TextHi);
            _name.AddThemeFontOverride("font", UiFonts.SairaSemi);
            _name.AddThemeFontSizeOverride("font_size", DesignTokens.LabelSize);
            _sub = UiKit.MakeLabel("", UiKit.TextStyle.Data, DesignTokens.Text2);
            _sub.AddThemeFontSizeOverride("font_size", SubSize);
            _sub.ClipText = true;
            _sub.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
            col.AddChild(_glyph);
            col.AddChild(_name);
            col.AddChild(_sub);
            AddChild(col);
            Restyle();
        }

        public void Configure(string glyph, string name, string sub)
        {
            EnsureBuilt();
            _glyph.Text = glyph;
            _name.Text = name;
            _normalSub = sub;
            _sub.Text = sub;
            Restyle();
        }

        // Reflect the launch gate: unaffordable greys the card and warns the cost line. The Locked style is
        // showcase-only in practice — the hangar hides locked cards instead of greying them.
        public void SetGate(TeamStateStore.SpawnGate gate)
        {
            EnsureBuilt();
            switch (gate)
            {
                case TeamStateStore.SpawnGate.Locked:
                    _sub.Text = "⚿ TECH LOCKED";
                    _sub.AddThemeColorOverride("font_color", DesignTokens.TextDim);
                    Modulate = UiKit.Tint(0.6f);
                    break;
                case TeamStateStore.SpawnGate.TooPoor:
                    _sub.Text = _normalSub;
                    _sub.AddThemeColorOverride("font_color", DesignTokens.Warn);
                    Modulate = UiKit.Tint(0.7f);
                    break;
                default:
                    _sub.Text = _normalSub;
                    _sub.AddThemeColorOverride("font_color", DesignTokens.Text2);
                    Modulate = UiKit.TintFull;
                    break;
            }
        }

        private void Restyle()
        {
            var accent = DesignTokens.TeamAccentBase;
            var sb = new StyleBoxFlat
            {
                BgColor = new Color(accent, _selected ? 0.18f : 0.06f),
                BorderColor = new Color(accent, _selected ? 1f : 0.35f),
                AntiAliasing = false,
            };
            sb.SetCornerRadiusAll(0);
            sb.SetBorderWidthAll(1);
            sb.BorderWidthTop = 3;
            sb.SetContentMarginAll(11);
            AddThemeStyleboxOverride("panel", sb);
        }

        public override void _GuiInput(InputEvent @event)
        {
            if (@event is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true })
            {
                SfxManager.Instance?.PlayUi(SfxManager.SfxId.UiClick);
                Pressed?.Invoke();
                AcceptEvent();
            }
        }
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
            DrawCircle(center, radius * i / 3f, new Color(DesignTokens.TeamAccentBase, 0.022f));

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
            DrawRect(
                new Rect2(0, y + i * band / 4f, Size.X, band / 4f),
                new Color(DesignTokens.TeamAccentBase, a),
                filled: true
            );
        }
    }
}

// Screen-space hardpoint markers over the 3D preview: a dot + mono tag per weapon mount
// (filled = weapon assigned, hollow = empty, pulsing ring = selected, bright = hovered),
// a DIAMOND + seat tag per crew-served turret station, and inert dim dots for the
// non-assignable hardpoints. Lives OUTSIDE the SubViewport (own-world) and reprojects
// through the preview camera every frame.
//
// Two modes share one overlay because the docked screen has one preview: HANGAR is the
// captain's own hull (weapon circles + station diamonds showing who mans what), CREWING is
// a teammate's hull seen from a gunner's seat (stations only — click yours to leave, click
// an open one to switch).
public partial class HardpointMarkerOverlay : Control
{
    public enum Mode
    {
        Hangar,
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

    // One station's marker text: its state plus the by-line under the seat id ("YOU" / a callsign /
    // "OPEN"). The owner resolves callsigns — the overlay never touches the roster.
    public readonly record struct TurretMarker(TurretState State, string By);

    private const int TagSize = 10;
    private const int BySize = 9;
    private const float Overhang = 90f; // px above and below the gap where mounts are still marked

    public Mode DisplayMode = Mode.Hangar;

    private LoadoutPreview _preview = null!;
    private Func<byte, bool> _isFilled = _ => false;
    private Func<byte, TurretMarker> _turretState = _ => new TurretMarker(TurretState.Open, "OPEN");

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
        bool hasStations = false;
        if (_preview != null)
            foreach (LoadoutPreview.Mount m in _preview.Mounts)
                if (m.Hp.Kind == HardpointKind.Turret)
                    hasStations = true;

        DrawLegend(hasStations);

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
                DrawWeaponMount(sp, m.Hp.Index);
        }
    }

    // Legend + rotate hint (static chrome, drawn with the markers to stay one pass).
    private void DrawLegend(bool hasStations)
    {
        var bottom = new Vector2(14, Size.Y - 12);
        if (DisplayMode == Mode.Crewing)
        {
            Write(new Vector2(14, 20), "◆ YOUR STATION", DesignTokens.TeamAccent);
            Write(new Vector2(14, 34), "◆ MANNED", DesignTokens.Text2);
            Write(new Vector2(14, 48), "◇ OPEN", DesignTokens.TextDim);
            Write(bottom, "CLICK YOUR STATION TO LEAVE · CLICK OPEN TO SWITCH", DesignTokens.Text2);
            return;
        }

        Write(new Vector2(14, 20), "● WEAPON MOUNT", DesignTokens.TeamAccent);
        Write(new Vector2(14, 34), "· SYSTEM", DesignTokens.Text2);
        if (hasStations)
            Write(new Vector2(14, 48), "◆ TURRET STATION", DesignTokens.Ok);
        string drag = _preview is { InYard: true } ? "DRAG TO LOOK AROUND" : "DRAG TO TURN";
        Write(bottom, $"{drag} · SCROLL TO ZOOM · CLICK A MOUNT", DesignTokens.TextHi);
    }

    // Which outside camera this is, in the top right corner of its picture.
    private void DrawCameraCaption(string caption)
    {
        float width = UiFonts.Mono.GetStringSize(caption, HorizontalAlignment.Left, -1, TagSize).X;
        var at = new Vector2(Size.X - 14f - width, 20f);
        Write(at, caption, DesignTokens.Text2);
        DrawCircle(at + new Vector2(-10f, -4f), 3f, new Color(DesignTokens.Warn, 0.4f + 0.6f * Pulse()));
    }

    // Text on the picture itself, with a dark edge: what is behind it can be bright.
    private void Write(Vector2 at, string text, Color color)
    {
        DrawStringOutline(
            UiFonts.Mono,
            at,
            text,
            HorizontalAlignment.Left,
            -1,
            TagSize,
            6,
            new Color(DesignTokens.Void, 0.75f)
        );
        DrawString(UiFonts.Mono, at, text, HorizontalAlignment.Left, -1, TagSize, color);
    }

    private void DrawWeaponMount(Vector2 sp, byte index)
    {
        var key = new LoadoutPreview.MountKey(HardpointKind.Weapon, index);
        bool selected = _preview.SelectedKey == key;
        bool hovered = _preview.HoverKey == key;
        bool filled = _isFilled(index);
        Color c = DesignTokens.TeamAccent;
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
        DrawCircle(sp, r, filled ? c : new Color(DesignTokens.Void, 0.75f));
        DrawArc(sp, r, 0, Mathf.Tau, 24, c, 2f, true);
        DrawTag(sp, r, $"P{index + 1}", selected || hovered ? c : DesignTokens.Text2, TagSize, null, default);
    }

    // A crew-served station: a DIAMOND (never a circle — the shape is what separates a station from a
    // gun mount at a glance), with the seat id and who mans it stacked underneath.
    private void DrawStation(Vector2 sp, byte index)
    {
        var key = new LoadoutPreview.MountKey(HardpointKind.Turret, index);
        bool selected = _preview.SelectedKey == key;
        bool hovered = _preview.HoverKey == key;
        TurretMarker mk = _turretState(index);
        bool mine = mk.State == TurretState.Mine;
        Color c = mk.State switch
        {
            TurretState.Mine => DesignTokens.TeamAccent,
            TurretState.Manned => DesignTokens.Text2,
            _ => DesignTokens.TextDim,
        };
        float r =
            mine || selected ? 9f
            : hovered ? 8f
            : 7f;

        // Your own seat always pulses (it's the "you are here" marker); in the hangar the captain's
        // SELECTED station pulses too, matching the weapon mounts' selection halo.
        if (mine || (selected && DisplayMode == Mode.Hangar))
        {
            float pulse = Pulse();
            UiDraw.Diamond(this, sp, r + 5f + pulse * 3f, new Color(c, 0.12f + 0.10f * pulse));
        }

        if (mk.State == TurretState.Open)
            DashedDiamond(sp, r, c);
        else
            UiDraw.Diamond(this, sp, r, c);

        Color tagCol =
            mine ? DesignTokens.TeamAccent
            : selected || hovered ? DesignTokens.Data
            : DesignTokens.Data;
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

    // Void-backed mono tag under a marker; `second` adds a smaller by-line below it.
    private void DrawTag(Vector2 sp, float r, string tag, Color color, int size, string? second, Color secondColor)
    {
        Vector2 sz = UiFonts.Mono.GetStringSize(tag, HorizontalAlignment.Left, -1, size);
        var tagPos = sp + new Vector2(-sz.X * 0.5f, r + 14f);
        DrawRect(new Rect2(tagPos + new Vector2(-3, -10), sz + new Vector2(6, 4)), new Color(DesignTokens.Void, 0.7f), true);
        DrawString(UiFonts.Mono, tagPos, tag, HorizontalAlignment.Left, -1, size, color);
        if (string.IsNullOrEmpty(second))
            return;
        Vector2 sz2 = UiFonts.Mono.GetStringSize(second, HorizontalAlignment.Left, -1, BySize);
        var byPos = sp + new Vector2(-sz2.X * 0.5f, r + 26f);
        DrawRect(new Rect2(byPos + new Vector2(-3, -9), sz2 + new Vector2(6, 3)), new Color(DesignTokens.Void, 0.7f), true);
        DrawString(UiFonts.Mono, byPos, second, HorizontalAlignment.Left, -1, BySize, secondColor);
    }

    private static float Pulse() => 0.5f + 0.5f * Mathf.Sin(Time.GetTicksMsec() / 220f);
}
