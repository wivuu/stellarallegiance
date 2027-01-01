using System;

namespace StellarAllegiance.Shared;

// What a ship carries and where it can go: the rules the server's in-flight inventory (Simulation.Inventory.cs), the
// hangar's spares and the client's panel share.

// The sorts of loose item (HoldItemRecord.Kind, SalvageRecord.Kind). The kind decides what ItemId names and what Count
// means.
public static class ItemKind
{
    public const byte Gun = 0; // ItemId = its WeaponDef id
    public const byte Cargo = 1; // a dispenser, fuel or ammo line: ItemId = its CargoItemDef id, Count = charges
    public const byte Missiles = 2; // a rack and its rounds: ItemId = the RACK's WeaponDef id, Count = rounds
    public const byte Equipment = 3; // a shield, afterburner or cloak: ItemId = its EquipmentDef id

    // A single part, as opposed to a stack that is counted and merged.
    public static bool IsPart(byte kind) => kind is Gun or Equipment;
}

// Where on a ship a part is mounted (LoadoutActionMessage.Mount), each with an index of its own.
public static class MountKind
{
    public const byte Barrel = 0; // a weapon hardpoint, guns and racks alike, in declaration order
    public const byte Equipment = 1; // EquipmentDef.Slot*
    public const byte Bay = 2; // Bay* below
    public const byte Pack = 3; // Pack* below: not a mount, but loaded from the same panel

    public const byte BayChaff = 0;
    public const byte BayMine = 1;
    public const byte BayProbe = 2;
    public const int BayCount = 3;

    public const byte PackAmmo = 0;
    public const byte PackFuel = 1;

    public static byte BayOf(WeaponKind dispenser) =>
        dispenser switch
        {
            WeaponKind.Chaff => BayChaff,
            WeaponKind.Mine => BayMine,
            _ => BayProbe,
        };
}

// A part mounted in flight takes time to arm. A ship's ready ticks are one array: its barrels, then the equipment slots,
// then the bays. Null or short = ready.
public static class MountReady
{
    public static int Length(int barrels) => barrels + EquipmentDef.SlotCount + MountKind.BayCount;

    public static int Index(int barrels, byte mount, int index) =>
        mount switch
        {
            MountKind.Barrel => index,
            MountKind.Equipment => barrels + index,
            _ => barrels + EquipmentDef.SlotCount + index,
        };

    public static uint TickOf(uint[]? ready, int at) => ready is not null && at < ready.Length ? ready[at] : 0;

    public static bool IsReady(uint[]? ready, int at, uint tick) => tick >= TickOf(ready, at);

    // The equipment a ship flies with at `tick`: an afterburner or a cloak that is still arming does nothing, so its
    // slot reads as empty. (A shield that is arming only doesn't charge.)
    public static ushort[]? ArmedEquipment(ushort[]? ids, uint[]? ready, int barrels, uint tick)
    {
        if (ids is null || ready is null)
            return ids;
        var armed = ids;
        for (int slot = EquipmentDef.SlotAfterburner; slot < ids.Length; slot++)
        {
            if (IsReady(ready, Index(barrels, MountKind.Equipment, slot), tick))
                continue;
            if (ReferenceEquals(armed, ids))
                armed = (ushort[])ids.Clone();
            armed[slot] = EquipmentDef.NoEquipment;
        }
        return armed;
    }
}

public static class Inventory
{
    public const byte NoHoldItem = 0xFF;

    // Whether an item can go where a part is mounted: the hangar's own rules for the hull. Tech is not among them: what
    // is aboard may be used.
    public static bool Fits(
        ShipClassDef hull,
        byte mount,
        int index,
        byte kind,
        uint itemId,
        Func<uint, WeaponDef?> weapon,
        Func<ushort, EquipmentDef?> equipment,
        Func<uint, WeaponDef?> dispenserOfCargo
    )
    {
        switch (mount)
        {
            case MountKind.Barrel:
                return kind is ItemKind.Gun or ItemKind.Missiles
                    && BarrelOf(hull, index) is { } hp
                    && weapon(itemId) is { } w
                    && w.Kind == WeaponKind.Missile == (kind == ItemKind.Missiles)
                    && hp.Takes(w);
            case MountKind.Equipment:
                return kind == ItemKind.Equipment
                    && itemId < EquipmentDef.NoEquipment
                    && equipment((ushort)itemId) is { } part
                    && part.Slot == index
                    && hull.AllowsEquipment((ushort)itemId);
            case MountKind.Bay:
                return kind == ItemKind.Cargo
                    && dispenserOfCargo(itemId) is { } d
                    && MountKind.BayOf(d.Kind) == index
                    && hull.TakesDispenser(d);
            default:
                return false;
        }
    }

    // Whether a hull can use an item at all: it goes on some mount, or is a pack for the hull's magazine or tank. One it
    // can't use is carried for others.
    public static bool UsableOn(
        ShipClassDef hull,
        byte kind,
        uint itemId,
        Func<uint, WeaponDef?> weapon,
        Func<ushort, EquipmentDef?> equipment,
        Func<uint, WeaponDef?> dispenserOfCargo,
        Func<uint, CargoItemDef?> cargo
    )
    {
        if (kind == ItemKind.Cargo && cargo(itemId) is { } pack)
            if ((pack.AmmoPerCharge > 0 && hull.MaxAmmo > 0) || (pack.FuelPerCharge > 0f && hull.MaxFuel > 0f))
                return true;
        for (int b = 0; BarrelOf(hull, b) is not null; b++)
            if (FitsOn(MountKind.Barrel, b))
                return true;
        for (int slot = 0; slot < EquipmentDef.SlotCount; slot++)
            if (FitsOn(MountKind.Equipment, slot))
                return true;
        for (int bay = 0; bay < MountKind.BayCount; bay++)
            if (FitsOn(MountKind.Bay, bay))
                return true;
        return false;

        bool FitsOn(byte mount, int index) => Fits(hull, mount, index, kind, itemId, weapon, equipment, dispenserOfCargo);
    }

    // The weapon hardpoint a barrel number names: the n-th in declaration order.
    public static HardpointDef? BarrelOf(ShipClassDef hull, int barrel)
    {
        foreach (var h in hull.Hardpoints)
            if (h.Kind == HardpointKind.Weapon && barrel-- == 0)
                return h;
        return null;
    }

    // The hold item a swap takes: the selected one if it fits, else the next after it that does; -1 = none.
    public static int NextFit(int count, int selected, Func<int, bool> fits)
    {
        int from = selected < count ? selected : 0;
        for (int i = 0; i < count; i++)
            if (fits((from + i) % count))
                return (from + i) % count;
        return -1;
    }
}

// So many of each loose item: parts one by one, racks by their rounds, packs by their charges. What a pilot last docked
// with, for the server's launch check and for the hangar.
public sealed class ItemCounts
{
    private Dictionary<(byte Kind, uint ItemId), int> _left = [];

    public ItemCounts Copy() => new() { _left = new(_left) };

    public void Add(byte kind, uint itemId, int count)
    {
        if (count > 0)
            _left[(kind, itemId)] = Of(kind, itemId) + count;
    }

    public int Of(byte kind, uint itemId) => _left.GetValueOrDefault((kind, itemId));

    // Take up to `most`; returns how many there were to take.
    public int Take(byte kind, uint itemId, int most)
    {
        int taken = Math.Min(most, Of(kind, itemId));
        if (taken > 0)
            _left[(kind, itemId)] -= taken;
        return taken;
    }
}
