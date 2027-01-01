using System.Collections.Generic;
using Godot;
using StellarAllegiance.Shared;
using StellarAllegiance.Ui;

// The weapons list in the bottom right corner: one plain line for everything the ship can fire or drop, with its key, how
// much of it there is, and what it is doing.
//   • Guns: whether they can fire.
//   • The missile launcher: rounds left and the lock (as the server sees it).
//   • The magazine and its spare packs, when a gun aboard uses ammo.
//   • Chaff, mines and probes.
//   • What is in the hold. InventoryPanel, which takes this list's place, is where it is used.
// A line gets a thin bar while its weapon cycles or loads. A crew GUNNER sees only the gun of their seat: the rest is
// the captain's.
//
// It only reads the HUD subject, the net client's own-ship state and the defs. Created and wired up by the Hud.
public partial class WeaponsPanel : Control
{
    // A gun that fires faster than this is always "cycling": saying so on every shot would only flicker.
    private const uint SlowGunTicks = (uint)FlightModel.TickRate / 2;

    private WorldRenderer _world = null!;
    private GameNetClient _net = null!;
    private DefRegistry _defs = null!;

    // Whoever the HUD is about this frame (pilot or crew gunner), sampled in _Process so the
    // visibility gate and the draw can never disagree about whose armament they list.
    private HudSubject? _subject;

    // The lines of this frame, top to bottom.
    private readonly List<HudRow> _rows = new();

    // Distinct weapon mounts for the subject, rebuilt each frame (a cheap cached lookup on the
    // registry). Deduped by WeaponId in hardpoint order so a twin-barrel gun is one row, not two.
    private readonly List<WeaponDef> _weapons = new();

    public void Init(WorldRenderer world, GameNetClient net, DefRegistry defs)
    {
        _world = world;
        _net = net;
        _defs = defs;
        SetAnchorsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore; // never eat clicks meant for the game
        UiFonts.EnsureLoaded(); // custom-draw node reads fonts directly, not via a Theme
    }

    public override void _Process(double delta)
    {
        _subject = HudSubject.Resolve(_world, _defs);
        // Only armed hulls in flight get the readout — a pod (no weapon hardpoint) shows nothing.
        BuildWeapons(_subject);
        Visible = _subject is { IsPod: false } && _weapons.Count > 0 && !SectorOverview.Active && !InventoryPanel.Open;
        if (Visible)
            QueueRedraw();
    }

    // Distinct weapons the subject ACTUALLY fires: for a pilot every mount of their effective
    // loadout (not the class default — an emptied/swapped slot shows what really launched), in
    // hardpoint order and deduped by WeaponId; for a gunner the one gun their station holds.
    private void BuildWeapons(HudSubject? subject)
    {
        _weapons.Clear();
        if (subject is not { IsPod: false } s)
            return;
        if (s.IsGunner)
        {
            if (s.Gun is { } seatGun)
                _weapons.Add(seatGun);
            return;
        }
        foreach (var (_, weapon) in _defs.SlotsForShip(s.ClassId, s.LoadoutIds))
        {
            if (weapon is null)
                continue; // empty slot — nothing to read out
            bool seen = false;
            foreach (var w in _weapons)
                if (w.WeaponId == weapon.WeaponId)
                {
                    seen = true;
                    break;
                }
            if (!seen)
                _weapons.Add(weapon);
        }
    }

    public override void _Draw()
    {
        if (_subject is not { } local || _weapons.Count == 0)
            return;
        _rows.Clear();

        // The gun on the main trigger first.
        int primary = Mathf.Max(0, _weapons.FindIndex(w => w.Kind.IsGun()));
        int slot = 1;
        AddWeapon(_weapons[primary], slot++, local);
        for (int i = 0; i < _weapons.Count; i++)
            if (i != primary)
                AddWeapon(_weapons[i], slot++, local);
        if (local.ShowAmmo)
            AddMagazine(local);

        if (local.Pilot is { } pilot)
        {
            // Each kind comes in several lines sharing one bay, so the loadout row names the one aboard. The class's
            // default hold or live ammo stands in until that row lands.
            (uint probe, uint mine, uint chaff) = _world.Ships.BaysOf(pilot.ShipId);
            AddDispenser(
                InputBindings.KeyOf("drop_chaff"),
                WeaponKind.Chaff,
                chaff,
                _net.LocalChaffAmmo,
                _net.LocalChaffLoadTick
            );
            AddDispenser(
                InputBindings.KeyOf("drop_mine"),
                WeaponKind.Mine,
                mine,
                _net.LocalMineAmmo,
                _net.LocalMineLoadTick
            );
            AddDispenser(
                InputBindings.KeyOf("drop_probe"),
                WeaponKind.Probe,
                probe,
                _net.LocalProbeAmmo,
                _net.LocalProbeLoadTick
            );
            AddHold(pilot);
        }

        Vector2 corner = GetViewportRect().Size - new Vector2(HudLayout.Side, HudLayout.Bottom);
        for (int i = 0; i < _rows.Count; i++)
            _rows[i].Draw(this, corner - new Vector2(0f, (_rows.Count - 1 - i) * HudLayout.WeaponsRow));

        void AddDispenser(string key, WeaponKind kind, uint cargo, int ammo, uint spentTick)
        {
            if ((_defs.DispenserForCargo(cargo) ?? DispenserFor(local.ClassId, kind, ammo)) is not { } carried)
                return;
            // A spent charge takes the live tier's load time to come out of the hold, and the server won't drop the
            // next one before that.
            WeaponDef live = MigratedDispenser(carried);
            float load = LoadFrac(live, spentTick);
            int perPack = Mathf.Max(1, _defs.GetCargoItem(carried.CargoId)?.ChargesPerPack ?? 1);
            int packs = (ammo + perPack - 1) / perPack; // those that still hold a charge
            string count = perPack > 1 && packs > 1 ? $"{ammo} in {packs} packs" : $"{ammo}";
            byte bay = MountKind.BayOf(kind);
            _rows.Add(
                ammo == 0 ? new(key, live.Name, "", "Empty", DesignTokens.Text2)
                : pilot.ArmingTicks(MountKind.Bay, bay) > 0 ? Mounting(key, live.Name, count, pilot, MountKind.Bay, bay)
                : load < 1f ? new(key, live.Name, count, WaitLabel(live), DesignTokens.Warn, load)
                : new(key, live.Name, count, "Ready", DesignTokens.Text2)
            );
        }
    }

    private void AddWeapon(WeaponDef w, int slot, in HudSubject local)
    {
        string key = slot.ToString();
        if (w.Kind == WeaponKind.Missile)
        {
            (bool locked, int progress) = DecodeLockState(_net.LocalLockState);
            int ammo = _net.LocalMissileAmmo;
            byte full = _defs.TryGetShipDef(local.ClassId, out ShipClassDef hull) ? hull.MagazineOf(w) : w.MagazineSize;
            string count = $"{ammo} of {Mathf.Max(full, ammo)}";
            // While the next round comes out of the rack the tube is empty, so even a finished lock can't launch.
            float load = LoadFrac(w, _net.LocalMissileLoadTick);
            _rows.Add(
                ammo == 0 ? new(key, w.Name, count, "Empty", DesignTokens.Text2)
                : StillArming(local, w) is { } at ? Mounting(key, w.Name, count, local.Pilot!, MountKind.Barrel, at)
                : load < 1f ? new(key, w.Name, count, WaitLabel(w), DesignTokens.Warn, load)
                : locked && progress == 0 ? new(key, w.Name, count, "In range", DesignTokens.Warn)
                : locked ? new(key, w.Name, count, "Locked", HudDraw.Pulse(DesignTokens.Warn))
                : progress > 0 ? new(key, w.Name, count, $"Locking {progress}%", DesignTokens.Warn, progress / 100f)
                : new(key, w.Name, count, "Ready", DesignTokens.Text2)
            );
            return;
        }

        if (StillArming(local, w) is { } barrel)
        {
            _rows.Add(Mounting(key, w.Name, "", local.Pilot!, MountKind.Barrel, barrel));
            return;
        }
        (int on, int all) = SwitchedOn(local, w);
        if (on == 0)
        {
            _rows.Add(new(key, w.Name, "", "Off", DesignTokens.Warn));
            return;
        }
        string some = on < all ? $"{on} of {all}" : "";

        // The resource gate outranks the cadence: a dry or loading gun says so even in mid-cycle. What it draws on is in
        // the ring, and the ammo has a line of its own.
        float ready = BoltReadyFrac(local, w);
        bool cycling = ready < 1f && w.FireIntervalTicks >= SlowGunTicks;
        _rows.Add(
            local.GateBlockFor(w) switch
            {
                GateBlock.NoEnergy => new(key, w.Name, some, "No energy", DesignTokens.Danger),
                GateBlock.NoAmmo => new(key, w.Name, some, "No ammo", DesignTokens.Danger),
                GateBlock.Loading => new(key, w.Name, some, "Loading", DesignTokens.Warn),
                _ => cycling
                    ? new(key, w.Name, some, "Cycling", DesignTokens.Text2, ready)
                    : new(key, w.Name, some, "Ready", DesignTokens.Text2),
            }
        );
    }

    private static HudRow Mounting(
        string key,
        string name,
        string count,
        PredictionController pilot,
        byte mount,
        int index
    ) => new(key, name, count, "Mounting", DesignTokens.Warn, pilot.ArmingFrac(mount, index));

    // The barrel of this weapon that is ready next, when every one of them is still arming.
    private int? StillArming(in HudSubject local, WeaponDef w)
    {
        if (local.Pilot is not { ReadyTicks: not null } pilot)
            return null;
        int? next = null;
        var slots = _defs.SlotsForShip(local.ClassId, local.LoadoutIds);
        for (int b = 0; b < slots.Count; b++)
        {
            if (slots[b].weapon?.WeaponId != w.WeaponId)
                continue;
            uint left = pilot.ArmingTicks(MountKind.Barrel, b);
            if (left == 0)
                return null;
            if (next is not { } n || left < pilot.ArmingTicks(MountKind.Barrel, n))
                next = b;
        }
        return next;
    }

    // How many of a gun's mounts the pilot has left on.
    private (int On, int All) SwitchedOn(in HudSubject local, WeaponDef w)
    {
        if (local.Pilot is not { } pilot)
            return (1, 1); // a gunner's seat has one gun
        var slots = _defs.SlotsForShip(local.ClassId, local.LoadoutIds);
        int on = 0,
            all = 0;
        for (int b = 0; b < slots.Count; b++)
        {
            if (slots[b].weapon?.WeaponId != w.WeaponId)
                continue;
            all++;
            if (FireCadence.SwitchedOn(pilot.GunsOff, b))
                on++;
        }
        return (on, all);
    }

    // The magazine every gun aboard that uses ammo draws on, the turrets' too, and the packs left to refill it.
    private void AddMagazine(in HudSubject local)
    {
        string count = local.AmmoPacks switch
        {
            0 => $"{local.Ammo}",
            1 => $"{local.Ammo} and 1 pack",
            _ => $"{local.Ammo} and {local.AmmoPacks} packs",
        };
        _rows.Add(
            local.AmmoLoading ? new("", "Ammo", count, "Loading", DesignTokens.Warn, local.AmmoLoadFrac)
            : local.Ammo > 0 ? new("", "Ammo", count, "Ready", DesignTokens.Text2)
            : local.AmmoPacks > 0 ? new("", "Ammo", count, "No ammo", DesignTokens.Danger)
            : new("", "Ammo", "", "Empty", DesignTokens.Text2)
        );
    }

    // Spares and what the hull picked up but didn't mount. It drops again when the ship is lost.
    private void AddHold(PredictionController pilot)
    {
        if (pilot.Hold is not { Count: > 0 } hold)
            return;
        int cap = _defs.TryGetShipDef(pilot.IsPod ? DefRegistry.PodClassId : (byte)pilot.Class, out var def)
            ? def.CargoCapacity
            : 0;
        for (int i = 0; i < hold.Count; i++)
        {
            (byte kind, uint itemId, byte count) = hold[i];
            string state = i == 0 && cap > 0 ? $"Hold {Mathf.Min(hold.Count, cap)} of {cap}" : "In the hold";
            string many = ItemKind.IsPart(kind) ? "" : $"{count}";
            _rows.Add(new("", _defs.ItemName(kind, itemId), many, state, DesignTokens.Text2));
        }
    }

    // The chaff/mine dispenser WeaponDef the local ship carries, or null if it carries none of that
    // kind. Dispensers aren't hardpoint-mounted (not in WeaponSlots): the class's default hold names
    // one (shown EMPTY once spent), but live ammo alone also earns the row — the spawned hold can
    // differ from the default (e.g. decoys added to a scout in the hangar), and the authoritative
    // per-kind count is all the wire carries.
    private WeaponDef? DispenserFor(byte classId, WeaponKind kind, int liveAmmo)
    {
        if (_defs.TryGetShipDef(classId, out var def) && def.DefaultCargo is not null)
            foreach (var load in def.DefaultCargo)
                if (_defs.DispenserForCargo(load.CargoId) is WeaponDef w && w.Kind == kind)
                    return w;
        if (liveAmmo > 0)
            foreach (var w in _defs.AllWeapons())
                if (w.Kind == kind)
                    return w;
        return null;
    }

    // The researched tier's display name for a dispenser row. Cargo stays one tier-neutral item per
    // line (the def found by CargoId is always tier 1) while research upgrades what actually fires —
    // Simulation.SeedDispenserAmmo applies the same shared rule server-side — so the row names the
    // LIVE tier. The pack/ammo math stays on the tier-1 def (it owns the CargoId). The hangar's cargo
    // hold names its rows the same way (ShipLoadout.Hangar), both via DefRegistry.MigrateWeaponTier.
    // The server gates on that tier's cadence and load time too.
    private WeaponDef MigratedDispenser(WeaponDef disp) =>
        _defs.GetWeapon(_defs.MigrateWeaponTier(disp.WeaponId, _net.MyTeam, _world)) ?? disp;

    // Load-from-hold progress for a cargo-fed launcher/dispenser: 0 just after a charge was spent,
    // 1 once the slot is usable again. `spentTick` is the SERVER tick of the spend, derived by
    // GameNetClient from the ammo-byte edge (0 = nothing spent this sortie), and the window is the
    // very rule the sim gates on — FireCadence.LoadIntervalTicks — so the bar can't promise a shot
    // the server will refuse.
    private float LoadFrac(WeaponDef live, uint spentTick)
    {
        uint window = FireCadence.LoadIntervalTicks(live.FireIntervalTicks, live.ReloadTicks);
        if (spentTick == 0 || window == 0)
            return 1f;
        uint now = _world.ServerTick;
        return now <= spentTick ? 0f : Mathf.Clamp((now - spentTick) / (float)window, 0f, 1f);
    }

    // Is the wait dominated by pulling the next charge out of the hold, or by the launcher's own
    // cadence? Only the former earns the "Reloading" label (an author who leaves load-time at 0 keeps
    // "Cycling").
    private static string WaitLabel(WeaponDef live) => live.ReloadTicks > live.FireIntervalTicks ? "Reloading" : "Cycling";

    // Decode the local ship's authoritative missile lock byte (bit7 = locked, bits0-6 = progress
    // 0..100). Locked at a progress of 0 is a missile that needs no lock, with its target in range. Public so TargetMarkers' lock-progress arc (a third consumer of the same wire byte)
    // shares this exact bit math instead of re-deriving it.
    public static (bool locked, int progressPct) DecodeLockState(byte ls) => ((ls & 0x80) != 0, ls & 0x7F);

    // Fire-cadence readiness for a bolt gun, 0..1 (1 = READY). Mirrors the fire gate the SIM will
    // apply, in the seat's own prediction-tick space: the pilot's per-mount gate (mixed loadouts cool
    // down independently, so read THIS weapon's latest fire tick), or the gunner's single station
    // cadence. Before any def loads (FireIntervalTicks 0) or before the first shot, it reads ready.
    private static float BoltReadyFrac(in HudSubject local, WeaponDef gun)
    {
        if (gun.FireIntervalTicks == 0)
            return 1f;
        (uint now, uint last) = local.Pilot is { } pilot
            ? (pilot.ClientTick, pilot.LastFireTickFor(gun.WeaponId))
            : (TurretController.PredTick, TurretController.LastFireTick);
        uint elapsed = now >= last ? now - last : 0u;
        return Mathf.Clamp((float)elapsed / gun.FireIntervalTicks, 0f, 1f);
    }
}
