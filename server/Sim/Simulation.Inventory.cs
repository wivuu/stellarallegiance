using System;
using System.Collections.Generic;
using System.Linq;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;

namespace SimServer.Sim;

// The inventory in flight, after Allegiance: a pilot swaps what is mounted for what is in the hold, drops cargo, and
// reloads the rack and the dispenser bays. What goes where is the shared rule in shared/Inventory.cs.
//
// A part mounted or reloaded takes `mount-seconds` to arm (Arm / the ready ticks): until then a gun or rack doesn't
// fire, a bay doesn't drop, a shield doesn't charge, and the ship flies as if it had no afterburner or cloak. Its weight
// and signature count at once. Moving a part between mount and hold never changes the ship's weight (ItemMass).
public sealed partial class Simulation
{
    private readonly Queue<(int ClientId, LoadoutActionMessage Ask)> _loadoutActions = new();

    // MsgLoadoutAction from the socket threads.
    public void EnqueueLoadoutAction(int clientId, in LoadoutActionMessage ask)
    {
        lock (_qLock)
            _loadoutActions.Enqueue((clientId, ask));
    }

    // Called from DrainQueues (already under _qLock, on the sim thread).
    private void DrainLoadoutActions(uint tick)
    {
        while (_loadoutActions.Count > 0)
        {
            var (cid, ask) = _loadoutActions.Dequeue();
            if (!_byClient.TryGetValue(cid, out var s) || !s.Alive || s.IsPod || s.IsPig)
                continue;
            if (!ShipDefs.TryGetValue(s.Class, out var hull))
                continue;
            string? refused = ask.Action switch
            {
                LoadoutActionMessage.ActionSwap => SwapPart(s, hull, ask, tick),
                LoadoutActionMessage.ActionDrop => DropHoldItem(s, ask, tick),
                LoadoutActionMessage.ActionReload => ReloadAll(s, hull, tick),
                LoadoutActionMessage.ActionLoadPack => LoadPack(s, ask.Index, tick),
                _ => null,
            };
            if (refused is not null)
                Events.PilotNotices.Add((cid, refused));
        }
    }

    // ---- Spares -----------------------------------------------------------------------------------

    // What a pilot packs in the hangar: one item a slot, for this ship or for a teammate's, at the tier the team is at;
    // racks and packs come full. What the pilot can't have is left out. False = not a request our hangar makes (it is
    // logged, and the ship launches as the hull comes).
    private bool TryResolveSpares(
        byte team,
        byte cls,
        (byte kind, uint itemId, byte count)[]? spares,
        ItemCounts docked,
        out List<(byte Kind, uint ItemId, byte Count)>? hold
    )
    {
        hold = null;
        if (spares is not { Length: > 0 })
            return true;
        World.TeamStates.TryGetValue(team, out var ts);
        if (!ShipDefs.TryGetValue(cls, out var hull) || spares.Length > hull.CargoCapacity)
        {
            Log.SpawnTooManySpares(_log, spares.Length, cls);
            return false;
        }
        var packed = new List<(byte Kind, uint ItemId, byte Count)>();
        foreach (var (kind, asked, count) in spares)
        {
            if (count != 1 || !SomeShipUses(kind, asked))
            {
                Log.SpawnSpareInvalid(_log, kind, asked, cls);
                return false;
            }
            uint itemId = AtTier(ts, kind, asked);
            int full = kind switch
            {
                ItemKind.Cargo => ChargesInPack(itemId),
                ItemKind.Missiles => hull.MagazineOf(WeaponDefs[itemId]),
                _ => 1,
            };
            int got = MayLaunchWith(ts, docked, kind, asked, full);
            if (got > 0)
                packed.Add((kind, itemId, (byte)got));
        }
        hold = packed;
        return true;
    }

    // Is there a pilot's ship this item is for? Not for what only drones lay or fire, and not for ids that don't exist.
    private bool SomeShipUses(byte kind, uint itemId) =>
        ShipDefs.Values.Any(hull =>
            IsPlayerSpawnableClass(hull.ClassId)
            && Inventory.UsableOn(
                hull,
                kind,
                itemId,
                WeaponDefOrNull,
                EquipmentDefOf,
                id => _dispenserByCargo.GetValueOrDefault(id),
                id => _cargoDefs.GetValueOrDefault(id)
            )
        );

    private int ChargesInPack(uint cargoId) => Math.Max((byte)1, _chargesPerPack.GetValueOrDefault(cargoId));

    // The hold of a ship nobody packed: full racks of the missile it carries (ShipClassDef.SpareRacks).
    private List<(byte Kind, uint ItemId, byte Count)>? DefaultSpares(ShipSim s)
    {
        if (!ShipDefs.TryGetValue(s.Class, out var hull) || hull.SpareRacks == 0)
            return null;
        if (MissileMountFor(s) is not (_, WeaponDef rack))
            return null;
        return [.. Enumerable.Repeat((ItemKind.Missiles, rack.WeaponId, hull.MagazineOf(rack)), hull.SpareRacks)];
    }

    // ---- Captured parts ---------------------------------------------------------------------------

    // What each pilot last docked with, until their next launch. As in Allegiance (PurchaseShipLoadout), a part the side
    // can't make flies again if it was aboard then; what isn't launched with is gone.
    private readonly Dictionary<int, (byte Team, ItemCounts Parts)> _docked = new();

    private void RememberDocked(ShipSim s)
    {
        var parts = new ItemCounts();
        for (int b = 0; b < MountCount(s); b++)
            Add(MountedItem(s, MountKind.Barrel, b));
        for (int slot = 0; slot < EquipmentDef.SlotCount; slot++)
            Add(MountedItem(s, MountKind.Equipment, slot));
        for (int bay = 0; bay < MountKind.BayCount; bay++)
            Add(MountedItem(s, MountKind.Bay, bay));
        foreach (var item in s.Hold ?? [])
            Add(item);
        _docked[s.OwnerClientId] = (s.Team, parts);

        void Add((byte Kind, uint ItemId, byte Count)? item)
        {
            if (item is { } i)
                parts.Add(i.Kind, i.ItemId, i.Count);
        }
    }

    // To count down from. They stay the pilot's until a launch is paid for.
    private ItemCounts DockedParts(int clientId, byte team) =>
        _docked.TryGetValue(clientId, out var last) && last.Team == team ? last.Parts.Copy() : new ItemCounts();

    // The pilot is on no side any more.
    private void LeaveSide(int clientId)
    {
        Wallets.Join(clientId, Wire.NoTeam);
        _docked.Remove(clientId);
    }

    // How many of `want` the pilot can have at launch: all of them if the side makes the part, or the better model that
    // flies in its place, else as many as are left of those they docked with. 0 = the part stays out (logged).
    private int MayLaunchWith(World.TeamState? ts, ItemCounts docked, byte kind, uint itemId, int want)
    {
        if (SideMakes(ts, kind, itemId))
            return want;
        int got = docked.Take(kind, itemId, want);
        if (got == 0)
            Log.SpawnPartLeftOut(_log, kind, itemId);
        return got;
    }

    private bool SideMakes(World.TeamState? ts, byte kind, uint itemId)
    {
        ushort[]? needs = kind switch
        {
            ItemKind.Cargo => _dispenserByCargo.GetValueOrDefault(itemId)?.RequiredTechIdx,
            ItemKind.Equipment => EquipmentDefOf((ushort)AtTier(ts, kind, itemId))?.RequiredTechIdx,
            _ => WeaponDefOrNull(AtTier(ts, kind, itemId))?.RequiredTechIdx,
        };
        return needs is null || needs.All(t => OwnsTechIdx(ts, t));
    }

    // The model a launch hands out for this one. Supplies have one id for all tiers.
    private uint AtTier(World.TeamState? ts, byte kind, uint itemId) =>
        kind switch
        {
            ItemKind.Cargo => itemId,
            ItemKind.Equipment => MigrateEquipmentTier(ts, (ushort)itemId),
            _ => MigrateWeaponTier(ts, itemId),
        };

    // ---- Arming -----------------------------------------------------------------------------------

    private uint MountTicks => (uint)MathF.Round(_mech.MountSeconds * TickHz);

    private bool IsArmed(ShipSim s, byte mount, int index, uint tick) =>
        s.ReadyTicks is null || MountReady.IsReady(s.ReadyTicks, MountReady.Index(MountCount(s), mount, index), tick);

    // The equipped part, or null while it is still arming.
    private EquipmentDef? Armed(ShipSim s, EquipmentDef? part) =>
        part is not null && IsArmed(s, MountKind.Equipment, part.Slot, Tick) ? part : null;

    private void Arm(ShipSim s, byte mount, int index, uint tick)
    {
        int barrels = MountCount(s);
        s.ReadyTicks ??= new uint[MountReady.Length(barrels)];
        s.ReadyTicks[MountReady.Index(barrels, mount, index)] = tick + MountTicks;
        if (mount == MountKind.Equipment && index == EquipmentDef.SlotAfterburner)
            s.BoosterArmTick = tick + MountTicks;
        Events.LoadoutsChanged = true;
    }

    // The flight profile changes the tick a new afterburner is armed. Called before the ship's tick reads it.
    private void StepArming(ShipSim s, uint tick)
    {
        if (s.BoosterArmTick == 0 || tick < s.BoosterArmTick)
            return;
        s.BoosterArmTick = 0;
        s.Stats = StatsFor(HullDefFor(s), Armed(s, s.AfterburnerPart), s.Team);
    }

    // ---- Swap -------------------------------------------------------------------------------------

    private bool FitsMount(ShipClassDef hull, byte mount, int index, byte kind, uint itemId) =>
        Inventory.Fits(hull, mount, index, kind, itemId, WeaponDefOrNull, EquipmentDefOf, id =>
            _dispenserByCargo.GetValueOrDefault(id)
        );

    // What is mounted there now; null = nothing. An empty rack is an item of 0 rounds, an empty bay is nothing.
    private (byte Kind, uint ItemId, byte Count)? MountedItem(ShipSim s, byte mount, int index)
    {
        switch (mount)
        {
            case MountKind.Barrel:
                if (WeaponDefOrNull(WeaponIdAt(s, index)) is not { } w)
                    return null;
                return w.Kind == WeaponKind.Missile
                    ? (ItemKind.Missiles, w.WeaponId, index == RackBarrel(s) ? s.MissileAmmo : (byte)0)
                    : (ItemKind.Gun, w.WeaponId, (byte)1);
            case MountKind.Equipment:
                ushort id = EffectiveEquipmentIds(s)[index];
                return id == EquipmentDef.NoEquipment ? null : (ItemKind.Equipment, id, (byte)1);
            default:
                var (ammo, cargoId) = Bay(s, index);
                return ammo > 0 ? (ItemKind.Cargo, cargoId, ammo) : null;
        }
    }

    private static (byte Ammo, uint CargoId) Bay(ShipSim s, int bay) =>
        bay switch
        {
            MountKind.BayChaff => (s.ChaffAmmo, s.ChaffCargoId),
            MountKind.BayMine => (s.MineAmmo, s.MineCargoId),
            _ => (s.ProbeAmmo, s.ProbeCargoId),
        };

    // The barrel of the one rack the ship's missiles come from, or -1 (MissileMountFor's).
    private int RackBarrel(ShipSim s)
    {
        for (int b = 0; b < MountCount(s); b++)
            if (WeaponDefOrNull(WeaponIdAt(s, b)) is { Kind: WeaponKind.Missile })
                return b;
        return -1;
    }

    private bool MountExists(ShipSim s, byte mount, int index) =>
        mount switch
        {
            MountKind.Barrel => index < MountCount(s),
            MountKind.Equipment => index < EquipmentDef.SlotCount,
            MountKind.Bay => index < MountKind.BayCount,
            _ => false,
        };

    // The hold item that goes there: the selected one or the next that fits, but never what is mounted already.
    private int PickFor(ShipSim s, ShipClassDef hull, byte mount, int index, int selected)
    {
        if (s.Hold is not { Count: > 0 } hold)
            return -1;
        var mounted = MountedItem(s, mount, index);
        return Inventory.NextFit(hold.Count, selected, i =>
            (mounted is not { } m || m.Kind != hold[i].Kind || m.ItemId != hold[i].ItemId)
            && FitsMount(hull, mount, index, hold[i].Kind, hold[i].ItemId)
        );
    }

    private string? SwapPart(ShipSim s, ShipClassDef hull, in LoadoutActionMessage ask, uint tick)
    {
        if (!MountExists(s, ask.Mount, ask.Index))
            return null;
        if (ask.HoldIndex != Inventory.NoHoldItem && !HoldsItem(s, ask.HoldIndex, ask.ItemId))
            return null; // the pilot was looking at an older hold
        int pick = PickFor(s, hull, ask.Mount, ask.Index, ask.HoldIndex);
        return Exchange(s, hull, ask.Mount, ask.Index, pick, tick);
    }

    private static bool HoldsItem(ShipSim s, int index, uint itemId) =>
        s.Hold is { } hold && index < hold.Count && hold[index].ItemId == itemId;

    // Put hold item `pick` (-1 = nothing) where a part is mounted, and that part into the hold. All or nothing; returns
    // why not.
    private string? Exchange(ShipSim s, ShipClassDef hull, byte mount, int index, int pick, uint tick)
    {
        var old = MountedItem(s, mount, index);
        if (pick < 0 && old is null)
            return "Nothing in the hold fits there.";

        var hold = s.Hold is null ? [] : new List<(byte Kind, uint ItemId, byte Count)>(s.Hold);
        (byte Kind, uint ItemId, byte Count)? taken = null;
        if (pick >= 0)
        {
            var item = hold[pick];
            if (item.Kind == ItemKind.Missiles && RackBarrel(s) is >= 0 and int rack && rack != index)
                return "Only one missile rack at a time.";
            float room = hull.PayloadCapacity - PayloadUsed(s) + (old is { } o ? PayloadOf(o.Kind, o.ItemId, o.Count) : 0f);
            byte n = item.Kind switch
            {
                ItemKind.Missiles => Math.Min(item.Count, MagazineOf(s, WeaponDefs[item.ItemId])),
                ItemKind.Cargo => ChargesThatFit(item.ItemId, 0, item.Count, room),
                _ => item.Count,
            };
            float load = PayloadOf(item.Kind, item.ItemId, n);
            if (n == 0 || (load > room && load > 0f))
                return "That would be over the payload limit.";
            taken = (item.Kind, item.ItemId, n);
            if (n == item.Count)
                hold.RemoveAt(pick);
            else
                hold[pick] = (item.Kind, item.ItemId, (byte)(item.Count - n));
        }
        // An empty rack is not worth a slot: it is thrown away.
        if (old is { Count: > 0 } mounted && !Stow(hold, hull.CargoCapacity, mounted, pick))
            return hull.CargoCapacity == 0 ? "This ship has no hold." : "The hold is full.";

        s.Hold = hold;
        Mount(s, mount, index, taken, tick);
        return null;
    }

    // Add an item to a hold: onto the same stack, else into a slot of its own (`at` if that is where one just came
    // free, so a swapped part turns up in the same place). False = no room.
    private static bool Stow(
        List<(byte Kind, uint ItemId, byte Count)> hold,
        int capacity,
        (byte Kind, uint ItemId, byte Count) item,
        int at = -1
    )
    {
        if (!ItemKind.IsPart(item.Kind))
            for (int i = 0; i < hold.Count; i++)
                if (hold[i].Kind == item.Kind && hold[i].ItemId == item.ItemId)
                {
                    hold[i] = (item.Kind, item.ItemId, (byte)Math.Min(255, hold[i].Count + item.Count));
                    return true;
                }
        if (hold.Count >= capacity)
            return false;
        hold.Insert(at >= 0 && at <= hold.Count ? at : hold.Count, item);
        return true;
    }

    // What an item costs of the payload once mounted (PayloadUsed's terms).
    private float PayloadOf(byte kind, uint itemId, byte count) =>
        kind switch
        {
            ItemKind.Cargo => PackMass(itemId, count),
            ItemKind.Equipment => 0f,
            _ => WeaponDefOrNull(itemId)?.Mass ?? 0f,
        };

    // How many of `available` charges can join the `aboard` ones of a line within `room` payload for them all.
    private byte ChargesThatFit(uint cargoId, byte aboard, byte available, float room)
    {
        int n = Math.Min(available, 255 - aboard);
        while (n > 0 && PackMass(cargoId, (byte)(aboard + n)) > room)
            n--;
        return (byte)n;
    }

    // Write a part (null = nothing) onto its mount and start arming it. What was there is the caller's business.
    private void Mount(ShipSim s, byte mount, int index, (byte Kind, uint ItemId, byte Count)? item, uint tick)
    {
        Arm(s, mount, index, tick);
        switch (mount)
        {
            case MountKind.Barrel:
                bool wasRack = index == RackBarrel(s);
                s.MountWeaponIds ??= EffectiveMountIds(s);
                s.MountWeaponIds[index] = item?.ItemId ?? HardpointDef.NoWeapon;
                if (item is { Kind: ItemKind.Missiles } rack)
                    s.MissileAmmo = rack.Count;
                else if (wasRack)
                    s.MissileAmmo = 0;
                if (wasRack || index == RackBarrel(s))
                    ResetLock(s);
                RefreshMinAmmoPerShot(s); // the new gun may be the magazine's cheapest: the pack trigger follows it
                break;
            case MountKind.Equipment:
                var ids = (ushort[])EffectiveEquipmentIds(s).Clone();
                ids[index] = (ushort)(item?.ItemId ?? EquipmentDef.NoEquipment);
                ApplyEquipment(s, ids);
                if (index == EquipmentDef.SlotShield)
                    s.Shield = 0f;
                break;
            case MountKind.Bay:
                LoadBay(s, index, item?.ItemId ?? 0, item?.Count ?? 0);
                break;
        }
    }

    private static void ResetLock(ShipSim s)
    {
        s.Lock = 0f;
        s.LockState = 0;
    }

    // Set what a bay holds (cargo 0 = nothing), fired at the tier the team has researched.
    private void LoadBay(ShipSim s, int bay, uint cargoId, byte charges)
    {
        World.TeamStates.TryGetValue(s.Team, out var ts);
        uint weaponId = _dispenserByCargo.TryGetValue(cargoId, out var w) ? MigrateWeaponTier(ts, w.WeaponId) : 0;
        if (bay == MountKind.BayChaff)
            (s.ChaffAmmo, s.ChaffCargoId, s.ChaffWeaponId) = (charges, cargoId, weaponId);
        else if (bay == MountKind.BayMine)
            (s.MineAmmo, s.MineCargoId, s.MineWeaponId) = (charges, cargoId, weaponId);
        else
            (s.ProbeAmmo, s.ProbeCargoId, s.ProbeWeaponId) = (charges, cargoId, weaponId);
    }

    // ---- Reload -----------------------------------------------------------------------------------

    private string? ReloadAll(ShipSim s, ShipClassDef hull, uint tick)
    {
        bool any = ReloadRack(s, hull, tick);
        for (int bay = 0; bay < MountKind.BayCount; bay++)
            any |= ReloadBay(s, hull, bay, tick);
        return any ? null : "Nothing in the hold to reload with.";
    }

    // What ran dry this tick reloads by itself.
    private void ReloadEmptied(ShipSim s, (byte Missiles, byte Chaff, byte Mines, byte Probes) before, uint tick)
    {
        if (s.Hold is not { Count: > 0 } || !ShipDefs.TryGetValue(s.Class, out var hull))
            return;
        if (before.Missiles > 0 && s.MissileAmmo == 0)
            ReloadRack(s, hull, tick);
        if (before.Chaff > 0 && s.ChaffAmmo == 0)
            ReloadBay(s, hull, MountKind.BayChaff, tick);
        if (before.Mines > 0 && s.MineAmmo == 0)
            ReloadBay(s, hull, MountKind.BayMine, tick);
        if (before.Probes > 0 && s.ProbeAmmo == 0)
            ReloadBay(s, hull, MountKind.BayProbe, tick);
    }

    // Top the rack up from rounds of its own kind. An empty one, or an empty mount, takes any other rack that fits.
    private bool ReloadRack(ShipSim s, ShipClassDef hull, uint tick)
    {
        if (s.Hold is not { Count: > 0 } hold)
            return false;
        int barrel = RackBarrel(s);
        if (barrel >= 0)
        {
            var rack = WeaponDefs[WeaponIdAt(s, barrel)];
            int space = MagazineOf(s, rack) - s.MissileAmmo;
            int from = hold.FindIndex(h => h.Kind == ItemKind.Missiles && h.ItemId == rack.WeaponId);
            if (space > 0 && from >= 0)
            {
                s.MissileAmmo += TakeFrom(hold, from, space);
                Arm(s, MountKind.Barrel, barrel, tick);
                ResetLock(s);
                return true;
            }
            return s.MissileAmmo == 0 && MountOther(barrel);
        }
        for (int b = 0; b < MountCount(s); b++)
            if (WeaponIdAt(s, b) == HardpointDef.NoWeapon && MountOther(b))
                return true;
        return false;

        bool MountOther(int b)
        {
            int pick = Inventory.NextFit(hold.Count, 0, i =>
                hold[i].Kind == ItemKind.Missiles && FitsMount(hull, MountKind.Barrel, b, hold[i].Kind, hold[i].ItemId)
            );
            return pick >= 0 && Exchange(s, hull, MountKind.Barrel, b, pick, tick) is null;
        }
    }

    // The same for a bay, which takes as many packs as the payload allows.
    private bool ReloadBay(ShipSim s, ShipClassDef hull, int bay, uint tick)
    {
        if (s.Hold is not { Count: > 0 } hold)
            return false;
        var (ammo, cargoId) = Bay(s, bay);
        int from = cargoId == 0 ? -1 : hold.FindIndex(h => h.Kind == ItemKind.Cargo && h.ItemId == cargoId);
        if (from < 0)
        {
            int pick = ammo > 0 ? -1 : PickFor(s, hull, MountKind.Bay, bay, 0);
            return pick >= 0 && Exchange(s, hull, MountKind.Bay, bay, pick, tick) is null;
        }
        float room = hull.PayloadCapacity - PayloadUsed(s) + PackMass(cargoId, ammo);
        byte n = ChargesThatFit(cargoId, ammo, hold[from].Count, room);
        if (n == 0)
            return false;
        LoadBay(s, bay, cargoId, (byte)(ammo + TakeFrom(hold, from, n)));
        Arm(s, MountKind.Bay, bay, tick);
        return true;
    }

    private byte TakeFrom(List<(byte Kind, uint ItemId, byte Count)> hold, int at, int most)
    {
        var (kind, itemId, count) = hold[at];
        byte n = (byte)Math.Min(count, most);
        if (n == count)
            hold.RemoveAt(at);
        else
            hold[at] = (kind, itemId, (byte)(count - n));
        Events.LoadoutsChanged = true;
        return n;
    }

    // Load an ammo or fuel pack before the magazine or the tank runs dry: from the loaded packs, else from the hold. It
    // is used up whole, so what doesn't fit is lost.
    private string? LoadPack(ShipSim s, byte pack, uint tick)
    {
        if (pack == MountKind.PackAmmo)
        {
            if (_ammoPackItem is not { } line || s.AmmoLoadEndTick != 0)
                return null;
            var rs = ResourceStatsFor(s);
            if (rs.MaxAmmo == 0 || s.Pools.Ammo >= rs.MaxAmmo)
                return "The magazine is full.";
            if (s.Pools.AmmoPacks > 0)
                s.Pools.AmmoPacks--;
            else if (!TakeOne(line.CargoId))
                return "No ammo packs left.";
            s.AmmoLoadEndTick = tick + rs.AmmoReloadTicks; // the ammo step later this tick lands a load of 0
            return null;
        }
        if (pack != MountKind.PackFuel || _fuelCargoId == 0 || s.FuelLoadEndTick != 0)
            return null;
        if (s.Stats.MaxFuel <= 0f || s.State.Fuel >= s.Stats.MaxFuel)
            return "The tank is full.";
        if (s.FuelPodAmmo > 0)
            s.FuelPodAmmo--;
        else if (!TakeOne(_fuelCargoId))
            return "No fuel pods left.";
        s.FuelPodFuelPerCharge = _fuelPerCharge[_fuelCargoId];
        s.FuelPodReloadTicks = _cargoReloadTicks.GetValueOrDefault(_fuelCargoId);
        s.FuelLoadEndTick = tick + s.FuelPodReloadTicks;
        return null;

        bool TakeOne(uint cargoId)
        {
            int at = s.Hold?.FindIndex(h => h.Kind == ItemKind.Cargo && h.ItemId == cargoId) ?? -1;
            return at >= 0 && TakeFrom(s.Hold!, at, 1) > 0;
        }
    }

    // ---- Drop -------------------------------------------------------------------------------------

    private string? DropHoldItem(ShipSim s, in LoadoutActionMessage ask, uint tick)
    {
        if (!HoldsItem(s, ask.HoldIndex, ask.ItemId))
            return null;
        var (kind, itemId, count) = s.Hold![ask.HoldIndex];
        s.Hold.RemoveAt(ask.HoldIndex);
        Events.LoadoutsChanged = true;

        // Astern, clear of the hull.
        Vec3 aft = s.State.Rot.Rotate(new Vec3(0f, 0f, -1f));
        float clear = (World.ShipHull(s.Class, s.IsPod)?.BoundingRadius ?? World.ShipRadius) + _salvageCfg.PickupRadius;
        var item = AddSalvage(
            s,
            tick,
            s.State.Pos + aft * clear,
            s.State.Vel + aft * _salvageCfg.DropSpeed,
            kind,
            itemId,
            count,
            (uint)MathF.Round(_salvageCfg.DropLifetimeSeconds * TickHz)
        );
        item.DroppedByShip = s.ShipId;
        item.DropperBarredUntil = tick + (uint)MathF.Round(_salvageCfg.DropPickupDelaySeconds * TickHz);
        return null;
    }

    // ---- Guns switched off ------------------------------------------------------------------------

    // The pilot's input says which guns are off. Keep the list its other readers need (the loadout row), clean.
    private void UpdateGunsOff(ShipSim s)
    {
        if (ReferenceEquals(s.GunsOffInput, s.HeldInput.GunsOff))
            return;
        s.GunsOffInput = s.HeldInput.GunsOff;
        var off = s.GunsOffInput?.Where(b => b < MountCount(s)).Distinct().Order().ToArray();
        if (off is { Length: 0 })
            off = null;
        if (off is null ? s.GunsOff is null : s.GunsOff is not null && off.AsSpan().SequenceEqual(s.GunsOff))
            return;
        s.GunsOff = off;
        Events.LoadoutsChanged = true;
    }
}
