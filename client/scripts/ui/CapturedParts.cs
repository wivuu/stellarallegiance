using System;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;

namespace StellarAllegiance.Ui;

// The parts we docked with that our side can't make. As in Allegiance they can fly again, mounted or in the hold, as often
// as there were any; what the next launch leaves behind is gone. The server counts for itself (Simulation.RememberDocked);
// this is what the hangar offers. Docking puts them back where they were, in the picks for that ship.
public sealed class CapturedParts(LoadoutState picks, DefRegistry defs, Func<byte, uint, bool> canMake)
{
    private ItemCounts _parts = new();

    public bool Has(byte kind, uint itemId) => _parts.Of(kind, itemId) > 0 && !canMake(kind, itemId);

    // For when there are none any more: we launched and lost the ship, changed sides, or came back on a new connection.
    public void Forget()
    {
        picks.RemoveAll(Has);
        _parts = new ItemCounts();
    }

    // `row` has the rounds and charges left, `bays` the supplies loaded.
    public void Dock(PredictionController ship, Ship row, (uint Probe, uint Mine, uint Chaff) bays)
    {
        Forget();
        byte cls = (byte)row.Class;
        if (!defs.TryGetShipDef(cls, out ShipClassDef def))
            return;
        picks.SeedDefaults(cls, def);

        int barrel = 0;
        int rounds = row.MissileAmmo; // all in the first rack
        foreach (HardpointDef hp in def.Hardpoints)
        {
            if (hp.Kind != HardpointKind.Weapon)
                continue;
            int at = barrel++;
            if (ship.LoadoutIds is not { } ids || at >= ids.Length || defs.GetWeapon(ids[at]) is not { } w)
                continue;
            bool rack = w.Kind == WeaponKind.Missile;
            if (Keep(rack ? ItemKind.Missiles : ItemKind.Gun, w.WeaponId, rack ? rounds : 1))
                picks.Assign(cls, hp.Index, w.WeaponId);
            if (rack)
                rounds = 0;
        }

        for (byte slot = 0; slot < (ship.EquipmentIds?.Length ?? 0); slot++)
            if (
                ship.EquipmentIds![slot] is var part
                && part != EquipmentDef.NoEquipment
                && Keep(ItemKind.Equipment, part, 1)
            )
                picks.AssignEquipment(cls, slot, part);

        Load(bays.Probe, row.ProbeAmmo);
        Load(bays.Mine, row.MineAmmo);
        Load(bays.Chaff, row.ChaffAmmo);

        foreach (var (kind, itemId, count) in ship.Hold)
            if (Keep(kind, itemId, count))
                Pack(cls, def, kind, itemId);

        bool Keep(byte kind, uint itemId, int count)
        {
            if (count == 0 || canMake(kind, itemId))
                return false;
            _parts.Add(kind, itemId, count);
            return true;
        }

        void Load(uint cargoId, byte charges)
        {
            if (!Keep(ItemKind.Cargo, cargoId, charges))
                return;
            foreach ((uint other, _) in picks.CargoFor(cls))
                if (defs.DispenserForCargo(other)?.Kind == defs.DispenserForCargo(cargoId)?.Kind)
                    picks.SetCargoCount(cls, other, 0); // they share a bay
            picks.SetCargoCount(cls, cargoId, Copies(def, ItemKind.Cargo, cargoId));
        }
    }

    // Into an empty slot, or in place of something the side can make more of.
    private void Pack(byte cls, ShipClassDef def, byte kind, uint itemId)
    {
        for (int i = 0; i < def.CargoCapacity; i++)
            if (picks.SpareIn(cls, i) is null)
            {
                picks.SetSpare(cls, i, (kind, itemId));
                return;
            }
        for (int i = def.CargoCapacity - 1; i >= 0; i--)
            if (picks.SpareIn(cls, i) is { } spare && !Has(spare.Kind, spare.ItemId))
            {
                picks.SetSpare(cls, i, (kind, itemId));
                return;
            }
    }

    // How many slots they fill on this hull: a rack or a pack that isn't full takes one too.
    private int Copies(ShipClassDef def, byte kind, uint itemId)
    {
        int full = kind switch
        {
            ItemKind.Missiles when defs.GetWeapon(itemId) is { } rack => def.MagazineOf(rack),
            ItemKind.Cargo => defs.GetCargoItem(itemId)?.ChargesPerPack ?? 1,
            _ => 1,
        };
        full = Math.Max(1, full);
        return (_parts.Of(kind, itemId) + full - 1) / full;
    }

    // Before one is put in a slot of `loadout`: with no other left, take it out of the slot it is in now.
    public void MakeRoom(LoadoutState loadout, ShipClassDef def, byte kind, uint itemId)
    {
        if (Has(kind, itemId) && loadout.CountOf(def.ClassId, kind, itemId) >= Copies(def, kind, itemId))
            loadout.RemoveOne(def.ClassId, kind, itemId);
    }

    // The most packs of a captured supply that can be loaded beside those in the hold.
    public int MostPacks(byte cls, ShipClassDef def, uint cargoId) =>
        Copies(def, ItemKind.Cargo, cargoId)
        - (picks.CountOf(cls, ItemKind.Cargo, cargoId) - picks.GetCargoCount(cls, cargoId));
}
