using System;
using System.Collections.Generic;
using System.Linq;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;

namespace StellarAllegiance.Ui;

// =====================================================================
//  LoadoutState.cs — CLIENT-LOCAL HANGAR LOADOUT MODEL
//
//  Holds the hangar screen's weapon assignments, equipment picks and cargo counts — the request
//  side of the loadout seam. RequestSpawn ships them on MsgSpawn (cargo counts + the weapon-slot
//  override tail from WeaponOverridesFor + the equipment tail from EquipmentPicksFor); the server
//  validates, spawns the ship with the accepted loadout, and echoes the effective per-barrel
//  weapon ids and equipment back on MsgShipLoadout. ExpectedEffectiveIds / ExpectedEquipment seed
//  own-ship prediction optimistically until that echo lands (they match unless the server rejected
//  the request). Must never mutate DefRegistry (its mount caches feed prediction).
// =====================================================================
public sealed class LoadoutState
{
    // Process-wide shared loadout so the hangar's chosen hold persists across open/close and is the
    // single source RequestSpawn reads (the counts ride MsgSpawn to the server). Per-class state, so
    // one instance covers every hull.
    public static readonly LoadoutState Shared = new();

    // The base the pilot has picked to launch from in the docked screen's CommandSidebar. 0 = server
    // default; RequestSpawn ships this on MsgSpawn as the launch base.
    public ulong SelectedBaseId;

    // Classes whose default hold has been seeded from ShipClassDef.DefaultCargo (once each, so a
    // later edit isn't stomped by a re-seed).
    private readonly HashSet<byte> _seeded = new();

    // classId -> (weapon-hardpoint Index -> assigned WeaponId). A null value means the
    // slot was deliberately emptied; an absent key means "authored default" (hp.WeaponId).
    private readonly Dictionary<byte, Dictionary<byte, uint?>> _weaponOverrides = new();

    // classId -> (CargoItemDef.CargoId -> count). Counts are local until MsgSetLoadout lands;
    // the items themselves are streamed defs (DefRegistry.AllCargoItems).
    private readonly Dictionary<byte, Dictionary<uint, int>> _cargo = new();

    // classId -> (TURRET hardpoint Index -> assigned WeaponId). A crew-served station always mounts
    // SOMETHING (there is no empty turret — the authored gun is the floor), so unlike _weaponOverrides
    // the value is non-nullable and an absent key means "authored default". These ride MsgHangarIntent
    // (not MsgSpawn) because a captain advertises the stations to their crew BEFORE launching.
    private readonly Dictionary<byte, Dictionary<byte, uint>> _turretOverrides = new();

    // Turret guns are CREW-SERVED, not hold cargo: they are exempt from the hull's payload-capacity
    // budget (the Devastator ships 14/14 full before a single station is counted). One switch so the
    // decision is reversible in one line — PayloadUsed is the only reader.
    public const bool TurretGunsCountTowardPayload = false;

    // classId -> (EquipmentDef.Slot* -> picked EquipmentId). An absent slot = the hull's
    // DefaultEquipment; a null value = deliberately launched EMPTY (no shield / no booster / no
    // cloak). Equipment costs no payload, so PayloadUsed never reads this.
    private readonly Dictionary<byte, Dictionary<byte, ushort?>> _equipment = new();

    // classId -> what is packed in each slot of the hold to mount in flight, null = nothing. It costs no payload, only
    // weight. Like the equipment, the picked tier.
    private readonly Dictionary<byte, (byte Kind, uint ItemId)?[]> _spares = new();

    // Loadouts are PER-MATCH and never touch disk: a customization lives only in this process-wide
    // instance and is wiped at each match boundary via ResetAll (WorldRenderer.NetSetMatch on the
    // return-to-lobby transition), so the next match opens the hangar on every hull's authored
    // default. A fresh app launch starts empty for the same reason — nothing is restored.

    // The weapon currently shown in a slot: the player's override if one exists, else the
    // hull's authored weapon. An authored default of HardpointDef.NoWeapon (the GLB-merge
    // sentinel for a mesh weapon mount YAML never bound) reads as null here too — it's an
    // empty, assignable slot from the moment the def arrives, same as a slot the player
    // deliberately emptied. Every consumer (slot list, marker fill, arsenal "leave empty"
    // affordance, payload accounting) reads through this one seam, so treating NoWeapon as
    // empty here is enough to make the whole screen show it as an empty mount.
    public uint? AssignedWeapon(byte classId, HardpointDef hp)
    {
        if (_weaponOverrides.TryGetValue(classId, out var slots) && slots.TryGetValue(hp.Index, out uint? w))
            return w;
        return hp.WeaponId == HardpointDef.NoWeapon || DefaultLocked(classId, hp.WeaponId) ? null : hp.WeaponId;
    }

    // Is a hull's default weapon one the team hasn't researched? The server launches that mount empty
    // (WeaponTier.DefaultLocked). WorldRenderer supplies it: it knows the team and its techs.
    public Func<byte, uint, bool> DefaultLocked = (_, _) => false;

    // What we docked with that the side can't make. Null where nobody docks (the factory's loadouts).
    public CapturedParts? Captured;

    public void Assign(byte classId, byte hpIndex, uint? weaponId)
    {
        if (!_weaponOverrides.TryGetValue(classId, out var slots))
            _weaponOverrides[classId] = slots = new Dictionary<byte, uint?>();
        slots[hpIndex] = weaponId;
    }

    // The MsgSpawn mount tail for a class: ONLY the slots whose current assignment differs from
    // the authored default, as (hardpoint Index, weaponId) pairs — an emptied slot rides as
    // HardpointDef.NoWeapon. A slot toggled back to its authored weapon is omitted (nothing to
    // override), so a pristine hangar sends an empty tail and spawns the pure authored loadout.
    public (byte hpIndex, uint weaponId)[] WeaponOverridesFor(byte classId, IReadOnlyList<HardpointDef> hardpoints)
    {
        if (!_weaponOverrides.TryGetValue(classId, out var slots) || slots.Count == 0)
            return Array.Empty<(byte, uint)>();
        List<(byte, uint)>? list = null;
        foreach (HardpointDef hp in hardpoints)
        {
            if (hp.Kind != HardpointKind.Weapon || !slots.TryGetValue(hp.Index, out uint? w))
                continue;
            uint? authored = hp.WeaponId == HardpointDef.NoWeapon ? null : hp.WeaponId;
            if (w == authored && !(w is uint id && DefaultLocked(classId, id))) // one we captured has to be asked for
                continue; // back on the authored default — no override to send
            (list ??= new()).Add((hp.Index, w ?? HardpointDef.NoWeapon));
        }
        return list?.ToArray() ?? Array.Empty<(byte, uint)>();
    }

    // The per-barrel effective weapon ids this hangar state EXPECTS the server to accept —
    // every Weapon-kind hardpoint in declaration order (the barrel order ClassMuzzles / the
    // MsgShipLoadout echo use), HardpointDef.NoWeapon for empty slots. Seeds own-ship
    // prediction at spawn; the authoritative echo replaces it if the server rejected anything.
    public uint[] ExpectedEffectiveIds(byte classId, IReadOnlyList<HardpointDef> hardpoints)
    {
        var list = new List<uint>();
        foreach (HardpointDef hp in hardpoints)
            if (hp.Kind == HardpointKind.Weapon)
                list.Add(AssignedWeapon(classId, hp) ?? HardpointDef.NoWeapon);
        return list.ToArray();
    }

    // ---- Turret stations (crew-served) -------------------------------------
    // A station's gun is the captain's pick for a GUNNER to fire, so it never goes empty and never
    // rides MsgSpawn's mount tail — the full per-station list rides MsgHangarIntent instead
    // (TurretPicksFor), and the server re-resolves every entry against the team's tech.

    // The gun currently shown on a station: the captain's override if one exists, else the hull's
    // authored station gun. NoWeapon can only appear on an UNAUTHORED mesh turret node, which is
    // NonMountable and therefore never a station at all (filtered out everywhere).
    public uint AssignedTurretWeapon(byte classId, HardpointDef hp)
    {
        if (_turretOverrides.TryGetValue(classId, out var seats) && seats.TryGetValue(hp.Index, out uint w))
            return w;
        return hp.WeaponId;
    }

    public void AssignTurret(byte classId, byte hpIndex, uint weaponId)
    {
        if (!_turretOverrides.TryGetValue(classId, out var seats))
            _turretOverrides[classId] = seats = new Dictionary<byte, uint>();
        seats[hpIndex] = weaponId;
    }

    // The MsgHangarIntent station tail: the FULL pick list — one entry per real turret station in
    // hardpoint Index order, each carrying its effective gun — never a delta. The server matches
    // entries by hardpoint Index and falls back to the authored gun per station, so a complete list
    // keeps both sides in step even when the captain changed nothing.
    public (byte hpIndex, uint weaponId)[] TurretPicksFor(byte classId, IReadOnlyList<HardpointDef> hardpoints)
    {
        var list = new List<(byte, uint)>();
        foreach (HardpointDef hp in hardpoints)
            if (hp.Kind == HardpointKind.Turret && hp.Mount != WeaponMountKind.NonMountable)
                list.Add((hp.Index, AssignedTurretWeapon(classId, hp)));
        list.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        return list.ToArray();
    }

    // Whether a weapon may be assigned to a turret station. Stations are GUN stations by content rule
    // (CoreValidator refuses a rack on a turret), so the filter is narrower than Compatible: a real
    // station (NonMountable = an unauthored mesh node, not a station) and a gun of a family it takes.
    public static bool TurretAccepts(HardpointDef hp, WeaponDef w) => hp.Kind == HardpointKind.Turret && hp.Takes(w);

    // ---- Equipment (shield / afterburner / cloak slots; equipment PR) --------
    // One part per slot, picked from the hull's AllowedEquipment. Picks ride MsgSpawn as an
    // override tail (EquipmentPicksFor); the server validates, tier-migrates, and echoes the
    // effective parts on MsgShipLoadout. Ids here are the PICKED tier — never migrated: the display
    // runs DefRegistry.MigrateEquipmentTier, the spawn runs the server's (ExpectedEquipment mirrors it).

    // The part currently picked for a slot: the pilot's pick if one exists (null = emptied), else the
    // hull's default (null when the slot starts empty or the hull has no such slot).
    public ushort? AssignedEquipment(byte classId, byte slot, ShipClassDef def)
    {
        if (_equipment.TryGetValue(classId, out var slots) && slots.TryGetValue(slot, out ushort? id))
            return id;
        ushort d = def.DefaultEquipmentFor(slot);
        return d == EquipmentDef.NoEquipment ? null : d;
    }

    // Pick a part for a slot (null = launch with the slot empty).
    public void AssignEquipment(byte classId, byte slot, ushort? equipmentId)
    {
        if (!_equipment.TryGetValue(classId, out var slots))
            _equipment[classId] = slots = new Dictionary<byte, ushort?>();
        slots[slot] = equipmentId;
    }

    // Drop a slot's pick — back to the hull's default part.
    public void ClearEquipment(byte classId, byte slot)
    {
        if (_equipment.TryGetValue(classId, out var slots))
            slots.Remove(slot);
    }

    // The MsgSpawn equipment tail for a class: ONLY the slots whose pick differs from the hull's
    // default, as (slot, EquipmentId) pairs — an emptied slot rides as EquipmentDef.NoEquipment. A
    // pristine hangar sends an empty tail and launches the (tier-migrated) defaults.
    public (byte slot, ushort equipmentId)[] EquipmentPicksFor(byte classId, ShipClassDef def)
    {
        if (!_equipment.TryGetValue(classId, out var slots) || slots.Count == 0)
            return Array.Empty<(byte, ushort)>();
        List<(byte, ushort)>? list = null;
        for (byte slot = 0; slot < EquipmentDef.SlotCount; slot++)
        {
            if (!slots.TryGetValue(slot, out ushort? pick))
                continue;
            ushort id = pick ?? EquipmentDef.NoEquipment;
            if (id == def.DefaultEquipmentFor(slot))
                continue; // back on the default — nothing to override
            (list ??= new()).Add((slot, id));
        }
        return list?.ToArray() ?? Array.Empty<(byte, ushort)>();
    }

    // The effective equipment this hangar state EXPECTS the server to hand the ship — the client
    // mirror of Simulation.TryResolveEquipment's accept path: each slot's pick (else the default),
    // then THE shared tier succession (EquipmentTier.Migrate) against the team's techs. Null when it
    // equals the hull's DefaultEquipment exactly — the server then streams no row, and prediction
    // resolves the defaults the same way. Seeds own-ship prediction until the MsgShipLoadout echo (or
    // the table's omission) lands; a rejected pick is corrected there.
    public ushort[]? ExpectedEquipment(
        byte classId,
        ShipClassDef def,
        Func<ushort, bool> ownsTech,
        Func<ushort, EquipmentDef?> getEquipment
    )
    {
        var ids = new ushort[EquipmentDef.SlotCount];
        bool differs = false;
        for (byte slot = 0; slot < ids.Length; slot++)
        {
            ushort id = AssignedEquipment(classId, slot, def) ?? EquipmentDef.NoEquipment;
            if (id != EquipmentDef.NoEquipment)
                id = EquipmentTier.Migrate(id, getEquipment, ownsTech);
            ids[slot] = id;
            differs |= id != def.DefaultEquipmentFor(slot);
        }
        return differs ? ids : null;
    }

    // ---- Spares ------------------------------------------------------------

    // A spare rack the team hasn't researched stays on the ground, like the one on the mount.
    public (byte Kind, uint ItemId)? SpareIn(byte classId, int slot) =>
        _spares.TryGetValue(classId, out var slots)
        && slot < slots.Length
        && slots[slot] is { } item
        && !(
            item.Kind == ItemKind.Missiles
            && DefaultLocked(classId, item.ItemId)
            && Captured?.Has(item.Kind, item.ItemId) != true
        )
            ? item
            : null;

    public void SetSpare(byte classId, int slot, (byte Kind, uint ItemId)? item)
    {
        var slots = _spares.GetValueOrDefault(classId) ?? [];
        if (slot >= slots.Length)
            Array.Resize(ref slots, slot + 1);
        slots[slot] = item;
        _spares[classId] = slots;
    }

    // The MsgSpawn spares. The server fills a rack or a pack.
    public HoldItemRecord[] SparesFor(byte classId, ShipClassDef def)
    {
        var list = new List<HoldItemRecord>();
        for (int i = 0; i < def.CargoCapacity; i++)
            if (SpareIn(classId, i) is { } item)
                list.Add(
                    new HoldItemRecord
                    {
                        Kind = item.Kind,
                        ItemId = item.ItemId,
                        Count = 1,
                    }
                );
        return list.ToArray();
    }

    // How many slots and packs of a hull an item is picked for.
    public int CountOf(byte classId, byte kind, uint itemId) =>
        (_spares.GetValueOrDefault(classId)?.Count(s => s == (kind, itemId)) ?? 0)
        + kind switch
        {
            ItemKind.Cargo => GetCargoCount(classId, itemId),
            ItemKind.Equipment => _equipment.GetValueOrDefault(classId)?.Values.Count(id => id == itemId) ?? 0,
            _ => _weaponOverrides.GetValueOrDefault(classId)?.Values.Count(id => id == itemId) ?? 0,
        };

    // One of them less: a mount goes back to what the hull comes with.
    public void RemoveOne(byte classId, byte kind, uint itemId)
    {
        int spare = Array.IndexOf(_spares.GetValueOrDefault(classId) ?? [], (kind, itemId));
        if (spare >= 0)
            SetSpare(classId, spare, null);
        else if (kind == ItemKind.Cargo)
            SetCargoCount(classId, itemId, GetCargoCount(classId, itemId) - 1);
        else if (kind == ItemKind.Equipment)
            RemoveFirst(_equipment.GetValueOrDefault(classId), (ushort)itemId);
        else
            RemoveFirst(_weaponOverrides.GetValueOrDefault(classId), itemId);

        static void RemoveFirst<T>(Dictionary<byte, T?>? slots, T id)
            where T : struct
        {
            foreach ((byte slot, T? picked) in slots ?? [])
                if (picked.Equals(id))
                {
                    slots!.Remove(slot);
                    return;
                }
        }
    }

    // Take these out of every hull's picks.
    public void RemoveAll(Func<byte, uint, bool> gone)
    {
        foreach (var guns in _weaponOverrides.Values)
        foreach ((byte hp, uint? id) in guns)
            if (id is uint weapon && (gone(ItemKind.Gun, weapon) || gone(ItemKind.Missiles, weapon)))
                guns.Remove(hp);
        foreach (var parts in _equipment.Values)
        foreach ((byte slot, ushort? id) in parts)
            if (id is ushort part && gone(ItemKind.Equipment, part))
                parts.Remove(slot);
        foreach (var packs in _cargo.Values)
        foreach (uint id in packs.Keys)
            if (gone(ItemKind.Cargo, id))
                packs.Remove(id);
        foreach (var spares in _spares.Values)
            for (int i = 0; i < spares.Length; i++)
                if (spares[i] is { } item && gone(item.Kind, item.ItemId))
                    spares[i] = null;
    }

    // One hull's loadout on its own, to try a part on.
    public LoadoutState CopyOf(byte classId)
    {
        var copy = new LoadoutState { DefaultLocked = DefaultLocked, Captured = Captured };
        if (_weaponOverrides.TryGetValue(classId, out var weapons))
            copy._weaponOverrides[classId] = new(weapons);
        if (_turretOverrides.TryGetValue(classId, out var turrets))
            copy._turretOverrides[classId] = new(turrets);
        if (_equipment.TryGetValue(classId, out var parts))
            copy._equipment[classId] = new(parts);
        if (_spares.TryGetValue(classId, out var spares))
            copy._spares[classId] = [.. spares];
        if (_cargo.TryGetValue(classId, out var hold))
            copy._cargo[classId] = new(hold);
        if (_seeded.Contains(classId))
            copy._seeded.Add(classId);
        return copy;
    }

    // RESET one hull: back to the authored loadout, equipment and hold (the hangar's per-hull reset).
    public void ResetClass(byte classId, ShipClassDef def)
    {
        _weaponOverrides.Remove(classId);
        _turretOverrides.Remove(classId);
        _equipment.Remove(classId);
        _spares.Remove(classId);
        _cargo.Remove(classId);
        _seeded.Remove(classId);
        SeedDefaults(classId, def);
    }

    // RESET everything back to authored defaults — every hull's weapon overrides, equipment picks,
    // holds, the seeded marks, and the launch-base pick. Called at a match boundary
    // (WorldRenderer.NetSetMatch, on the return-to-lobby transition) so a loadout customized last
    // match doesn't carry into the next one. Clearing _seeded lets SeedDefaults re-seed each hull's
    // authored hold when the hangar next shows it; a mid-match reconnect stays in the Active phase, so
    // it never reaches this reset.
    public void ResetAll()
    {
        _weaponOverrides.Clear();
        _turretOverrides.Clear();
        _equipment.Clear();
        _spares.Clear();
        _cargo.Clear();
        _seeded.Clear();
        Captured?.Forget();
        SelectedBaseId = 0;
    }

    // ---- Cargo (consumables) ----------------------------------------------
    // The catalog itself is streamed content: authored expendables with a cargo-id
    // (expendables.yaml -> CargoItemDef via MsgDefs). Only the per-class COUNTS live here.

    public int GetCargoCount(byte classId, uint itemId) =>
        _cargo.TryGetValue(classId, out var hold) && hold.TryGetValue(itemId, out int n) ? n : 0;

    public void SetCargoCount(byte classId, uint itemId, int count)
    {
        if (!_cargo.TryGetValue(classId, out var hold))
            _cargo[classId] = hold = new Dictionary<uint, int>();
        hold[itemId] = Math.Max(0, count);
    }

    // Seed a class's hold from its authored DefaultCargo the first time it's shown, so the hangar
    // opens on the hull's real default loadout (matching what the server would spawn). Idempotent per
    // class (via _seeded); ResetAll clears the marks so a new match re-seeds today's authored hold.
    public void SeedDefaults(byte classId, ShipClassDef def)
    {
        if (def is null || !_seeded.Add(classId))
            return;
        if (def.DefaultRack is var rack && rack != HardpointDef.NoWeapon)
            for (int i = 0; i < def.SpareRacks; i++)
                SetSpare(classId, i, (ItemKind.Missiles, rack));
        if (def.DefaultCargo is null)
            return;
        foreach (var c in def.DefaultCargo)
            SetCargoCount(classId, c.CargoId, c.Count);
    }

    // The class's current hold as (cargoId, count) pairs (positive counts only) — the array
    // RequestSpawn ships to the server on MsgSpawn.
    public (uint cargoId, byte count)[] CargoFor(byte classId)
    {
        if (!_cargo.TryGetValue(classId, out var hold))
            return Array.Empty<(uint, byte)>();
        var list = new List<(uint, byte)>();
        foreach (var kv in hold)
            if (kv.Value > 0)
                list.Add((kv.Key, (byte)Math.Min(kv.Value, 255)));
        return list.ToArray();
    }

    // ---- Payload accounting -------------------------------------------------
    // Capacity and weights are AUTHORED content (hulls.yaml payload-capacity, weapon/expendable
    // mass) streamed via MsgDefs — never derived client-side. CoreValidator/ContentValidator
    // prove at server boot that every authored default loadout fits its hull's capacity.

    // Total payload the current loadout uses: every assigned weapon plus the hold.
    public float PayloadUsed(
        byte classId,
        IReadOnlyList<HardpointDef> hardpoints,
        Func<uint, WeaponDef?> weaponById,
        Func<uint, CargoItemDef?> cargoById
    )
    {
        float used = 0f;
        foreach (HardpointDef hp in hardpoints)
        {
            // Crew-served turret guns are exempt from the budget unless the switch above says
            // otherwise; every other kind (engines, docking markers) never carried payload at all.
            bool counts = hp.Kind switch
            {
                HardpointKind.Weapon => true,
                HardpointKind.Turret => TurretGunsCountTowardPayload && hp.Mount != WeaponMountKind.NonMountable,
                _ => false,
            };
            if (!counts)
                continue;
            uint? id = hp.Kind == HardpointKind.Turret ? AssignedTurretWeapon(classId, hp) : AssignedWeapon(classId, hp);
            if (id is uint wid && weaponById(wid) is WeaponDef w)
                used += w.Mass;
        }
        if (_cargo.TryGetValue(classId, out var hold))
            foreach ((uint itemId, int count) in hold)
                if (count > 0 && cargoById(itemId) is CargoItemDef item)
                    used += count * item.Mass;
        return used;
    }

    // ---- Price --------------------------------------------------------------

    // What the load costs on top of the hull: the missiles and probes with a price, in the rack, the packs and the spares.
    // `price` gives the credits for a full rack or a pack. The server adds up the same (Simulation.PricedLoad).
    public int LoadCost(byte classId, ShipClassDef def, Func<uint, WeaponDef?> weaponById, Func<byte, uint, int> price)
    {
        int cost = 0;
        foreach (HardpointDef hp in def.Hardpoints)
            if (
                hp.Kind == HardpointKind.Weapon
                && AssignedWeapon(classId, hp) is uint id
                && weaponById(id) is { Kind: WeaponKind.Missile }
            )
            {
                cost += price(ItemKind.Missiles, id);
                break; // a ship loads one rack
            }
        if (_cargo.TryGetValue(classId, out var hold))
            foreach ((uint itemId, int count) in hold)
                cost += count * price(ItemKind.Cargo, itemId);
        for (int i = 0; i < def.CargoCapacity; i++)
            if (SpareIn(classId, i) is { } spare)
                cost += price(spare.Kind, spare.ItemId);
        return cost;
    }

    // Whether a weapon fits a hardpoint: its type and family against the mount's, both streamed. The rule is
    // shared/HardpointDef.Takes, the same one the server's ResolveLoadout runs, so the two can never disagree.
    public static bool Compatible(HardpointDef hp, WeaponDef w) => hp.Kind == HardpointKind.Weapon && hp.Takes(w);
}
