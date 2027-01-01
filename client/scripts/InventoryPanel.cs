using System.Collections.Generic;
using System.Linq;
using Godot;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;
using StellarAllegiance.Ui;

// The inventory in flight: what is mounted and what is in the hold, in the corner of the weapons list and in its place
// while it is open. Worked with keys alone, so the mouse keeps flying. A number swaps that line for the picked item of
// the hold, or the next that fits, or puts it in the hold; on ammo and fuel it loads a pack. Ctrl and a number switches
// a gun off or on.
//
// The keys it uses are lent by whatever they do otherwise (InputBindings.Lend) until it closes. What the other actions
// here do (reload, next item, drop, single guns) can also have keys of their own, which work with the list closed.
//
// The server decides (Simulation.Inventory.cs): the list shows a swap once the ship's loadout row does.
public sealed partial class InventoryPanel : Control
{
    public static bool Open { get; private set; }

    // The lines' keys, in order. The most any hull has is 12.
    private static readonly Key[] RowKeys =
    [
        Key.Key1,
        Key.Key2,
        Key.Key3,
        Key.Key4,
        Key.Key5,
        Key.Key6,
        Key.Key7,
        Key.Key8,
        Key.Key9,
        Key.Key0,
        Key.Minus,
        Key.Equal,
    ];

    // Backspace too: it is the only delete key on a small keyboard.
    private static readonly HashSet<Key> Keys = [.. RowKeys, Key.Comma, Key.R, Key.Delete, Key.Backspace];

    private static readonly string[] Hints =
    [
        "Number: swap or load",
        "Ctrl and number: gun on or off",
        "Comma: next   Del: drop   R: reload",
    ];

    private WorldRenderer _world = null!;
    private GameNetClient _net = null!;
    private DefRegistry _defs = null!;

    // What a number key acts on. Gun = it can be switched off.
    private readonly record struct Slot(byte Mount, int Index, bool Gun = false);

    private readonly List<(Slot Slot, HudRow Row)> _slots = [];
    private int _picked; // in the hold
    private ulong _shipId;
    private uint _lastReady; // the latest ready tick seen, for the sound of a part being mounted

    public void Init(WorldRenderer world, GameNetClient net, DefRegistry defs)
    {
        _world = world;
        _net = net;
        _defs = defs;
        SetAnchorsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;
        UiFonts.EnsureLoaded();
    }

    public override void _ExitTree() => Show(false);

    // The ship whose inventory this is: our own in flight, not a pod, not one we only ride on.
    private PredictionController? Pilot => _world.Ships.LocalShip is { IsPod: false } ship ? ship : null;

    private static new void Show(bool open)
    {
        if (Open == open)
            return;
        Open = open;
        if (open)
            InputBindings.Lend(Keys);
        else
            InputBindings.TakeBack();
    }

    public override void _Process(double delta)
    {
        var pilot = Pilot;
        if (Open && (pilot is null || !InputGate.FlightInputFree))
            Show(false);
        if (pilot is not null)
        {
            if (pilot.ShipId != _shipId)
                (_shipId, _picked, _lastReady) = (pilot.ShipId, 0, 0);
            _picked = Mathf.Clamp(_picked, 0, Mathf.Max(0, pilot.Hold.Count - 1));
            uint ready = pilot.ReadyTicks?.Max() ?? 0;
            if (ready > _lastReady && ready > pilot.ClientTick)
                SfxManager.Instance?.PlayCockpit(SfxManager.SfxId.ReloadStart);
            _lastReady = ready;
        }
        Visible = Open;
        if (!Open)
            return;
        BuildSlots(pilot!);
        QueueRedraw();
    }

    // ---- Keys -------------------------------------------------------------------------------------

    public override void _Input(InputEvent @event)
    {
        if (!InputGate.FlightInputFree || InputGate.Typing(this) || Pilot is not { } pilot)
            return;
        if (!Act(@event, pilot))
            return;
        GetViewport().SetInputAsHandled();
    }

    private bool Act(InputEvent @event, PredictionController pilot)
    {
        if (@event.IsActionPressed(InputNames.ScreenInventory))
        {
            SfxManager.Instance?.PlayUi(Open ? SfxManager.SfxId.MenuClose : SfxManager.SfxId.MenuOpen);
            Show(!Open);
            return true;
        }
        if (@event.IsActionPressed(InputNames.Reload))
            return Send(LoadoutActionMessage.ActionReload);
        if (@event.IsActionPressed(InputNames.HoldNext))
            return PickNext(pilot);
        if (@event.IsActionPressed(InputNames.HoldDrop))
            return DropPicked(pilot);
        if (@event.IsActionPressed(InputNames.GunsAll))
        {
            pilot.AllGunsOn();
            return Click();
        }
        for (int i = 0; i < InputNames.Guns.Length; i++)
            if (@event.IsActionPressed(InputNames.Guns[i]))
                return ToggleGun(pilot, GunBarrels(pilot).Skip(i).Cast<int?>().FirstOrDefault());

        if (!Open || @event is not InputEventKey { Pressed: true, Echo: false } key)
            return false;
        Key code = key.PhysicalKeycode != Key.None ? key.PhysicalKeycode : key.Keycode;
        switch (code)
        {
            case Key.Escape when !SidePanel.Shown:
                SfxManager.Instance?.PlayUi(SfxManager.SfxId.MenuClose);
                Show(false);
                return true;
            case Key.Comma:
                return PickNext(pilot);
            case Key.Delete or Key.Backspace:
                return DropPicked(pilot);
            case Key.R:
                return Send(LoadoutActionMessage.ActionReload);
        }
        int row = System.Array.IndexOf(RowKeys, code);
        if (row < 0)
            return false;
        if (row >= _slots.Count)
            return Deny();
        Slot slot = _slots[row].Slot;
        if (key.CtrlPressed)
            return slot.Gun ? ToggleGun(pilot, slot.Index) : Deny();
        if (slot.Mount == MountKind.Pack)
        {
            if (slot.Index == MountKind.PackFuel && (pilot.FuelPods > 0 || Holds(pilot, _defs.FuelCargoItem()?.CargoId)))
                pilot.PredictFuelLoad();
            return Send(LoadoutActionMessage.ActionLoadPack, slot);
        }
        return Send(LoadoutActionMessage.ActionSwap, slot, pilot);
    }

    private static bool Holds(PredictionController pilot, uint? cargoId) =>
        pilot.Hold.Any(h => h.Kind == ItemKind.Cargo && h.ItemId == cargoId);

    private bool Send(byte action, Slot slot = default, PredictionController? picksFrom = null)
    {
        bool picked = picksFrom is { Hold.Count: > 0 };
        _net.SendLoadoutAction(
            new LoadoutActionMessage
            {
                Action = action,
                Mount = slot.Mount,
                Index = (byte)slot.Index,
                HoldIndex = picked ? (byte)_picked : Inventory.NoHoldItem,
                ItemId = picked ? picksFrom!.Hold[_picked].ItemId : 0,
            }
        );
        return Click();
    }

    private bool PickNext(PredictionController pilot)
    {
        if (pilot.Hold.Count == 0)
            return Deny();
        _picked = (_picked + 1) % pilot.Hold.Count;
        return Click();
    }

    private bool DropPicked(PredictionController pilot) =>
        pilot.Hold.Count == 0 ? Deny() : Send(LoadoutActionMessage.ActionDrop, default, pilot);

    private static bool ToggleGun(PredictionController pilot, int? barrel)
    {
        if (barrel is not { } b)
            return Deny();
        pilot.ToggleGun(b);
        return Click();
    }

    private static bool Click()
    {
        SfxManager.Instance?.PlayUi(SfxManager.SfxId.UiClick);
        return true;
    }

    private static bool Deny()
    {
        SfxManager.Instance?.PlayUi(SfxManager.SfxId.ActionDenied);
        return true;
    }

    // ---- The list ---------------------------------------------------------------------------------

    private IEnumerable<int> GunBarrels(PredictionController pilot) =>
        _defs
            .SlotsForShip((byte)pilot.Class, pilot.LoadoutIds)
            .Select((slot, barrel) => (slot.hp, slot.weapon, barrel))
            .Where(s => s.hp.Mount == WeaponMountKind.Gun || s.weapon?.Kind.IsGun() == true)
            .Select(s => s.barrel);

    private void BuildSlots(PredictionController pilot)
    {
        _slots.Clear();
        byte cls = (byte)pilot.Class;
        if (!_defs.TryGetShipDef(cls, out var hull))
            return;
        var barrels = _defs.SlotsForShip(cls, pilot.LoadoutIds);
        var guns = GunBarrels(pilot).ToList();
        foreach (int b in guns)
            AddBarrel(b, gun: true);
        for (int b = 0; b < barrels.Count; b++)
            if (!guns.Contains(b) && barrels[b].hp.Mount != WeaponMountKind.NonMountable)
                AddBarrel(b, gun: false);

        var bays = _world.Ships.BaysOf(pilot.ShipId);
        AddBay(MountKind.BayChaff, WeaponKind.Chaff, bays.Chaff, _net.LocalChaffAmmo, "Chaff");
        AddEquipment(EquipmentDef.SlotShield, "Shield");
        AddEquipment(EquipmentDef.SlotCloak, "Cloak");
        AddEquipment(EquipmentDef.SlotAfterburner, "Booster");
        AddBay(MountKind.BayMine, WeaponKind.Mine, bays.Mine, _net.LocalMineAmmo, "Mines");
        AddBay(MountKind.BayProbe, WeaponKind.Probe, bays.Probe, _net.LocalProbeAmmo, "Probes");
        if (pilot.MaxAmmo > 0)
            AddPack(
                MountKind.PackAmmo,
                "Ammo",
                pilot.Ammo,
                pilot.MaxAmmo,
                pilot.AmmoPacks,
                pilot.AmmoLoading,
                pilot.AmmoLoadFrac
            );
        if (pilot.MaxFuel > 0f && _defs.HasEquipmentSlot(cls, EquipmentDef.SlotAfterburner))
            AddPack(
                MountKind.PackFuel,
                "Fuel",
                pilot.Fuel,
                pilot.MaxFuel,
                pilot.FuelPods,
                pilot.FuelLoading,
                pilot.FuelLoadFrac
            );

        void AddBarrel(int b, bool gun)
        {
            var weapon = barrels[b].weapon;
            bool off = gun && weapon is not null && !FireCadence.SwitchedOn(pilot.GunsOff, b);
            string count = gun || weapon is null ? "" : $"{_net.LocalMissileAmmo} of {hull.MagazineOf(weapon)}";
            Add(
                new Slot(MountKind.Barrel, b, gun && weapon is not null),
                weapon?.Name ?? (gun ? "Gun" : "Missiles"),
                count,
                weapon is not null,
                off ? "Off"
                    : gun ? "On"
                    : "Ready",
                off ? DesignTokens.Warn : DesignTokens.Text2
            );
        }

        void AddEquipment(byte slot, string kind)
        {
            if (!_defs.HasEquipmentSlot(cls, slot))
                return;
            var part = pilot.Equipment[slot];
            Add(new Slot(MountKind.Equipment, slot), part?.Name ?? kind, "", part is not null, "On", DesignTokens.Text2);
        }

        void AddBay(byte bay, WeaponKind kind, uint cargoId, int ammo, string what)
        {
            if (!_defs.AllWeapons().Any(w => w.Kind == kind && w.CargoId != 0 && hull.TakesDispenser(w)))
                return;
            string name = ammo > 0 && _defs.GetCargoItem(cargoId)?.Name is { } line ? line : what;
            Add(new Slot(MountKind.Bay, bay), name, ammo > 0 ? $"{ammo}" : "", ammo > 0, "Ready", DesignTokens.Text2);
        }

        void AddPack(byte pack, string name, float left, float max, int packs, bool loading, float frac)
        {
            uint? cargo = (pack == MountKind.PackAmmo ? _defs.AmmoCargoItem() : _defs.FuelCargoItem())?.CargoId;
            string count = packs switch
            {
                0 => "",
                1 => "1 pack",
                _ => $"{packs} packs",
            };
            var row = new HudRow(
                KeyName(_slots.Count),
                name,
                count,
                loading ? "Loading" : HudDraw.Percent(left / max),
                loading ? DesignTokens.Warn : DesignTokens.Text2,
                loading ? frac : null
            )
            {
                KeyColor =
                    left < max && !loading && (packs > 0 || Holds(pilot, cargo))
                        ? DesignTokens.TextHi
                        : DesignTokens.TextDim,
            };
            _slots.Add((new Slot(MountKind.Pack, pack), row));
        }

        // The key is bright where the picked item goes, and dim where a press can do nothing.
        void Add(Slot slot, string name, string count, bool mounted, string state, Color tone)
        {
            uint arming = mounted ? pilot.ArmingTicks(slot.Mount, slot.Index) : 0;
            bool TakesItem(int i) => Fits(hull, slot, pilot.Hold[i].Kind, pilot.Hold[i].ItemId);
            bool takesPicked = pilot.Hold.Count > 0 && TakesItem(_picked);
            bool useful = mounted || Inventory.NextFit(pilot.Hold.Count, _picked, TakesItem) >= 0;
            var row = new HudRow(
                KeyName(_slots.Count),
                name,
                count,
                !mounted ? "Empty"
                    : arming > 0 ? "Mounting"
                    : state,
                arming > 0 ? DesignTokens.Warn : tone,
                arming > 0 ? pilot.ArmingFrac(slot.Mount, slot.Index) : null
            )
            {
                KeyColor =
                    takesPicked ? DesignTokens.Ok
                    : useful ? DesignTokens.TextHi
                    : DesignTokens.TextDim,
            };
            _slots.Add((slot, row));
        }
    }

    private bool Fits(ShipClassDef hull, Slot slot, byte kind, uint itemId) =>
        Inventory.Fits(
            hull,
            slot.Mount,
            slot.Index,
            kind,
            itemId,
            _defs.GetWeapon,
            _defs.GetEquipment,
            _defs.DispenserForCargo
        );

    private static string KeyName(int row) =>
        row < RowKeys.Length ? InputBindings.Label(new InputEventKey { PhysicalKeycode = RowKeys[row] }) ?? "" : "";

    public override void _Draw()
    {
        if (Pilot is not { } pilot || !_defs.TryGetShipDef((byte)pilot.Class, out var hull))
            return;
        Vector2 at = GetViewportRect().Size - new Vector2(HudLayout.Side, HudLayout.Bottom);
        float left = at.X - HudLayout.WeaponsWidth;
        int lines = Hints.Length + Mathf.Max(pilot.Hold.Count, 1) + 1 + _slots.Count;
        // What is behind it is the game, so it needs something dark under it.
        var back = new Rect2(left - 16f, at.Y - lines * HudLayout.WeaponsRow - 10f, HudLayout.WeaponsWidth + 32f, 0f);
        back.End = at + new Vector2(16f, 14f);
        DrawRect(back, DesignTokens.PanelFill);

        // From the bottom up.
        for (int i = Hints.Length - 1; i >= 0; i--)
        {
            HudDraw.Text(this, new Vector2(left, at.Y), Hints[i], DesignTokens.Text2, HudDraw.SmallSize);
            at.Y -= HudLayout.WeaponsRow;
        }
        if (pilot.Hold.Count == 0)
        {
            string none = hull.CargoCapacity == 0 ? "This ship has no hold" : "Nothing in the hold";
            HudDraw.Text(this, new Vector2(left, at.Y), none, DesignTokens.Text2);
            at.Y -= HudLayout.WeaponsRow;
        }
        for (int i = pilot.Hold.Count - 1; i >= 0; i--)
        {
            var (kind, itemId, count) = pilot.Hold[i];
            string many = ItemKind.IsPart(kind) ? "" : $"{count}";
            new HudRow("", _defs.ItemName(kind, itemId), many, "", DesignTokens.Text2) { Chosen = i == _picked }.Draw(
                this,
                at
            );
            at.Y -= HudLayout.WeaponsRow;
        }
        HudDraw.Text(this, new Vector2(left, at.Y), "Hold", DesignTokens.Text2, HudDraw.SmallSize);
        HudDraw.Text(
            this,
            at,
            $"{pilot.Hold.Count} of {hull.CargoCapacity}",
            DesignTokens.Text2,
            HudDraw.SmallSize,
            HorizontalAlignment.Right
        );
        DrawLine(new Vector2(left, at.Y + 6f), new Vector2(at.X, at.Y + 6f), DesignTokens.BorderHi);
        at.Y -= HudLayout.WeaponsRow;
        for (int i = _slots.Count - 1; i >= 0; i--)
        {
            _slots[i].Row.Draw(this, at);
            at.Y -= HudLayout.WeaponsRow;
        }
    }
}
