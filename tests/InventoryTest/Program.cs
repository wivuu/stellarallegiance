// The inventory in flight (Simulation.Inventory.cs): swapping what is mounted for what is in the hold, arming, reloading,
// loading packs, dropping cargo and switching guns off. Console PASS/FAIL in the repo's test idiom; exits non-zero on any
// failure. Drives the real Simulation on the stock content.
//
// The ship is an Enh Fighter (class 1): barrels 0-2 are Gat Guns, barrel 3 the Dumbfire rack; it also takes the Seeker
// and Quickfire racks. Hold 3 slots, payload 20.

using SimServer.Content;
using SimServer.Sim;
using StellarAllegiance.Shared;
using StellarAllegiance.Shared.Net;
using TestKit;

int failures = 0;
void Check(bool cond, string pass, string fail)
{
    if (cond)
        Console.WriteLine($"PASS: {pass}");
    else
    {
        Console.WriteLine($"FAIL: {fail}");
        failures++;
    }
}

string stockPath = Path.Combine(AppContext.BaseDirectory, "content", "core", "core.manifest.yaml");
string worldPath = Path.Combine(AppContext.BaseDirectory, "content", "core", "world.yaml");

const uint EmptySector = 999; // unregistered sector: boundless, rock-free
const byte Fighter = FlightModel.ClassFighter;
const byte StealthFighter = 20;
const byte LtInterceptor = 3;
const byte Devastator = 7;
const byte Rack = 3; // the fighter's rack barrel
const uint Gat1 = 0;
const uint Mini1 = 9; // a gun no fighter mount takes
const uint Dumbfire = 24;
const uint Seeker = 3;
const uint AntiBase = 5;
const uint ChaffCargo = 3;
const uint FuelCargo = 5;
const uint AmmoCargo = 6;

Simulation BootSim(float mountSeconds = 5f)
{
    var content = ContentLoader.Load(stockPath, worldPath).WithPlainRacks();
    content.Start.BaseTechs.Add("supremacy-1");
    content.Start.BaseTechs.Add("tactical-1");
    content.World.Mechanics.MountSeconds = mountSeconds;
    var world = new World(1, content.World, content.Bases[0].MaxHealth, content.Start, content.Ships);
    var sim = new Simulation(world, content, rngSeed: 1)
    {
        PigsEnabled = false,
        MinersEnabled = false,
        AttributesEnabled = false,
        FogEnabled = false,
    };
    sim.StartMatch();
    return sim;
}

Simulation.ShipSim Spawn(Simulation sim, int cid = 1, byte cls = Fighter, byte team = 0)
{
    sim.EnqueueJoin(cid, team, cls, [], 0, null);
    sim.Step();
    var s = sim.Ships.First(x => x.OwnerClientId == cid && !x.IsPod);
    s.SectorId = EmptySector;
    s.State.Pos = new Vec3(0f, 0f, 3000f * cid);
    s.State.Vel = default;
    s.State.Rot = Quat.Identity;
    return s;
}

// One action, and the notices the pilot got for it.
List<string> Act(Simulation sim, byte action, byte mount = 0, int index = 0, int hold = Inventory.NoHoldItem, uint item = 0)
{
    sim.EnqueueLoadoutAction(
        1,
        new LoadoutActionMessage
        {
            Action = action,
            Mount = mount,
            Index = (byte)index,
            HoldIndex = (byte)hold,
            ItemId = item,
        }
    );
    sim.Step();
    return sim.Events.PilotNotices.Where(n => n.Item1 == 1).Select(n => n.Item2).ToList();
}
List<string> Swap(Simulation sim, byte mount, int index, int hold = Inventory.NoHoldItem, uint item = 0) =>
    Act(sim, LoadoutActionMessage.ActionSwap, mount, index, hold, item);

void Steps(Simulation sim, int n)
{
    for (int i = 0; i < n; i++)
        sim.Step();
}

ushort Equip(Simulation sim, string name) => sim.Content.Equipment.First(e => e.Name == name).EquipmentId;
string Show(Simulation.ShipSim s) =>
    $"mounts [{string.Join(",", s.MountWeaponIds ?? [])}] missiles {s.MissileAmmo} chaff {s.ChaffAmmo} hold [{string.Join(" ", (s.Hold ?? []).Select(h => $"{h.Kind}:{h.ItemId}x{h.Count}"))}]";

// ---- 1. Guns ----
{
    var sim = BootSim();
    var s = Spawn(sim);
    sim.Step();
    float mass = s.State.Mass;
    var said = Swap(sim, MountKind.Barrel, 1);
    Check(
        said.Count == 0
            && s.MountWeaponIds is [Gat1, HardpointDef.NoWeapon, Gat1, Dumbfire]
            && s.Hold is [(ItemKind.Gun, Gat1, 1)],
        "a gun with nothing to swap for goes into the hold",
        $"unmount wrong: {Show(s)} ({string.Join("|", said)})"
    );
    Check(s.State.Mass == mass, "unmounting a part keeps the ship's weight", $"weight {mass} -> {s.State.Mass}");

    s.HeldInput = new ShipInputState { Firing = true };
    Steps(sim, 12);
    Check(
        s.MountLastFire is [> 0, 0, > 0, 0],
        "the emptied mount doesn't fire and the other guns do",
        $"stamps [{string.Join(",", s.MountLastFire ?? [])}]"
    );

    Swap(sim, MountKind.Barrel, 1, 0, Gat1);
    uint mounted = sim.Tick;
    Check(
        s.MountWeaponIds is [Gat1, Gat1, Gat1, Dumbfire] && s.Hold is [],
        "and back out of the hold",
        $"remount wrong: {Show(s)}"
    );
    Steps(sim, 149);
    bool early = s.MountLastFire![1] != 0;
    sim.Step();
    Check(
        !early && s.MountLastFire[1] == mounted + 150,
        "a mounted gun fires for the first time exactly 5 s later",
        $"first shot at +{s.MountLastFire[1] - mounted}"
    );

    s.HeldInput = new ShipInputState { Firing = true, GunsOff = [0, 2, 7] };
    sim.Step();
    bool told = sim.Events.LoadoutsChanged;
    uint t0 = sim.Tick;
    Steps(sim, 20);
    Check(
        told && s.GunsOff is [0, 2] && s.MountLastFire[0] < t0 && s.MountLastFire[2] < t0 && s.MountLastFire[1] > t0,
        "guns switched off hold their fire, the rest keep firing, and the row tells everyone which",
        $"off [{string.Join(",", s.GunsOff ?? [])}] stamps [{string.Join(",", s.MountLastFire)}] at {t0}"
    );
    s.HeldInput = new ShipInputState { Firing = true };
    Steps(sim, 20);
    Check(
        s.GunsOff is null && s.MountLastFire.Take(3).All(t => t > t0 + 20),
        "and all of them fire again once switched on",
        $"off [{string.Join(",", s.GunsOff ?? [])}] stamps [{string.Join(",", s.MountLastFire)}]"
    );
}

// ---- 2. Refusals ----
{
    var sim = BootSim();
    var s = Spawn(sim);
    s.Hold = [(ItemKind.Gun, Mini1, 1), (ItemKind.Missiles, AntiBase, 3), (ItemKind.Gun, Mini1, 1)];
    var full = Swap(sim, MountKind.Barrel, 0);
    Check(
        full is ["The hold is full."] && s.MountWeaponIds is null && s.Hold.Count == 3,
        "with nothing that fits and a full hold the gun stays where it is",
        $"full hold: {string.Join("|", full)} {Show(s)}"
    );
    s.Hold = [(ItemKind.Gun, Mini1, 1)];
    Swap(sim, MountKind.Barrel, 0);
    bool stowed = s.Hold is [(ItemKind.Gun, Mini1, 1), (ItemKind.Gun, Gat1, 1)];
    Swap(sim, MountKind.Barrel, 0);
    Check(
        stowed && s.MountWeaponIds![0] == Gat1 && s.Hold is [(ItemKind.Gun, Mini1, 1)],
        "a gun that doesn't fit the mount is passed over for the next that does",
        Show(s)
    );

    s.Hold = [(ItemKind.Gun, Mini1, 1)];
    s.MountWeaponIds = [HardpointDef.NoWeapon, Gat1, Gat1, Dumbfire];
    var none = Swap(sim, MountKind.Barrel, 0);
    Check(
        none is ["Nothing in the hold fits there."],
        "an empty mount with nothing to fill it says so",
        string.Join("|", none)
    );

    var stale = Swap(sim, MountKind.Barrel, 1, 0, Gat1);
    Check(
        stale.Count == 0 && s.MountWeaponIds[1] == Gat1 && s.Hold is [(ItemKind.Gun, Mini1, 1)],
        "a request about another item than the one in that slot is ignored",
        $"stale: {Show(s)}"
    );
    var nonsense = Swap(sim, MountKind.Barrel, 200);
    nonsense.AddRange(Swap(sim, MountKind.Equipment, 9));
    nonsense.AddRange(Swap(sim, MountKind.Bay, 9));
    nonsense.AddRange(Swap(sim, 77, 0));
    nonsense.AddRange(Act(sim, 99));
    nonsense.AddRange(Act(sim, LoadoutActionMessage.ActionDrop, hold: 40));
    Check(
        nonsense.Count == 0 && s.Hold.Count == 1,
        "mounts and actions that don't exist are ignored",
        string.Join("|", nonsense)
    );

    // Payload: fill the fighter to its limit, then ask for a heavier part than the one it replaces.
    s.MountWeaponIds = [HardpointDef.NoWeapon, Gat1, Gat1, Dumbfire];
    s.Hold = [(ItemKind.Gun, Gat1, 1)];
    (s.ChaffAmmo, s.ChaffCargoId) = (0, 0);
    s.FuelPodAmmo = 0;
    s.Pools.AmmoPacks = 14; // 2 guns + the rack's 4 + 14 = 20
    var heavy = Swap(sim, MountKind.Barrel, 0);
    Check(
        heavy is ["That would be over the payload limit."] && s.Hold.Count == 1,
        "a part that would take the ship over its payload stays in the hold",
        $"payload: {string.Join("|", heavy)} {Show(s)}"
    );
}

// ---- 3. Missile racks ----
{
    var sim = BootSim();
    var s = Spawn(sim);
    byte full = s.MissileAmmo;
    s.Hold = [(ItemKind.Missiles, Seeker, 9)];
    Swap(sim, MountKind.Barrel, Rack);
    Check(
        s.MountWeaponIds![Rack] == Seeker
            && s.MissileAmmo == 6
            && s.Hold is [(ItemKind.Missiles, Dumbfire, var back), (ItemKind.Missiles, Seeker, 3)]
            && back == full,
        "a rack takes one magazine from its stack, and the old one goes into the hold with its rounds",
        $"rack swap: {Show(s)}"
    );
    s.HeldInput = new ShipInputState { Firing2 = true };
    Steps(sim, 149);
    bool early = s.MissileAmmo != 6;
    sim.Step();
    Check(!early && s.MissileAmmo == 5, "and fires 5 s later", $"early {early}, {s.MissileAmmo} left");
    s.HeldInput = default;

    var said = Act(sim, LoadoutActionMessage.ActionReload);
    Check(
        said.Count == 0
            && s.MissileAmmo == 6
            && s.Hold is [(ItemKind.Missiles, Dumbfire, _), (ItemKind.Missiles, Seeker, 2)],
        "reload tops the rack up from rounds of its own kind",
        $"top up: {Show(s)} ({string.Join("|", said)})"
    );
    s.HeldInput = new ShipInputState { Firing2 = true };
    Steps(sim, 140);
    Check(s.MissileAmmo == 6, "and takes the 5 s again", $"{s.MissileAmmo} left");

    // Fire it dry: the last two rounds follow by themselves, then the other rack.
    s.MissileAmmo = 1;
    for (int i = 0; i < 400 && s.MissileAmmo != 2; i++)
        sim.Step();
    Check(
        s.MissileAmmo == 2 && s.Hold is [(ItemKind.Missiles, Dumbfire, _)],
        "a rack fired dry reloads by itself",
        $"auto: {Show(s)}"
    );
    for (int i = 0; i < 800 && s.MountWeaponIds[Rack] == Seeker; i++)
        sim.Step();
    Check(
        s.MountWeaponIds[Rack] == Dumbfire && s.MissileAmmo == full && s.Hold is [],
        "and with none of its kind left, another rack takes its place",
        $"auto other: {Show(s)}"
    );
    s.HeldInput = default;
    Steps(sim, 1);
    var nothing = Act(sim, LoadoutActionMessage.ActionReload);
    Check(
        nothing is ["Nothing in the hold to reload with."],
        "with nothing to reload from, the pilot hears it",
        string.Join("|", nothing)
    );

    s.MissileAmmo = 0;
    Swap(sim, MountKind.Barrel, Rack);
    Check(
        s.MountWeaponIds[Rack] == HardpointDef.NoWeapon && s.Hold is [],
        "an empty rack is thrown away, not stowed",
        $"empty rack: {Show(s)}"
    );
    s.Hold = [(ItemKind.Missiles, Seeker, 4)];
    Act(sim, LoadoutActionMessage.ActionReload);
    Check(s.MountWeaponIds[Rack] == Seeker && s.MissileAmmo == 4, "reload fills an empty rack mount", Show(s));
}

// ---- 4. Equipment ----
{
    var sim = BootSim();
    var s = Spawn(sim);
    var (boosted, bare) = (s.Stats.AbThrust, 0f);
    float cap = sim.ShieldCapacityFor(s);
    Swap(sim, MountKind.Equipment, EquipmentDef.SlotShield);
    Check(
        s.Shield == 0f && s.ShieldPart is null && s.Hold is [(ItemKind.Equipment, _, 1)],
        "an unmounted shield is gone at once",
        $"shield {s.Shield} {Show(s)}"
    );
    Swap(sim, MountKind.Equipment, EquipmentDef.SlotShield);
    Steps(sim, 149);
    float arming = s.Shield;
    Steps(sim, 30);
    Check(
        cap > 0f && arming == 0f && s.Shield > 0f && s.Shield < cap,
        "a mounted one starts empty and charges once it is armed",
        $"at 5 s {arming}, later {s.Shield} of {cap}"
    );

    Swap(sim, MountKind.Equipment, EquipmentDef.SlotAfterburner);
    bare = s.Stats.AbThrust;
    ushort crs = Equip(sim, "Crs Booster");
    s.Hold = [(ItemKind.Equipment, crs, 1)];
    Swap(sim, MountKind.Equipment, EquipmentDef.SlotAfterburner);
    Steps(sim, 149);
    float waiting = s.Stats.AbThrust;
    sim.Step();
    Check(
        boosted > 0f && bare == 0f && waiting == 0f && s.Stats.AbThrust > 0f && s.AfterburnerPart?.EquipmentId == crs,
        "an afterburner pushes only once it is armed",
        $"{boosted} -> {bare} -> {waiting} -> {s.Stats.AbThrust}"
    );

    ushort cloak = Equip(sim, "Sig Cloak 1");
    s.Hold = [(ItemKind.Equipment, cloak, 1)];
    Swap(sim, MountKind.Equipment, EquipmentDef.SlotCloak);
    Check(s.CloakPart is null && s.Hold.Count == 1, "a hull without the slot can't take a cloak", Show(s));

    var stealth = Spawn(sim, 2, StealthFighter);
    stealth.Hold = [(ItemKind.Equipment, Equip(sim, "Hvy Cloak 1"), 1)];
    stealth.HeldInput = new ShipInputState { Cloak = true };
    Steps(sim, 30);
    bool cloaked = stealth.Pools.Cloak > 0;
    sim.EnqueueLoadoutAction(
        2,
        new LoadoutActionMessage
        {
            Mount = MountKind.Equipment,
            Index = EquipmentDef.SlotCloak,
            HoldIndex = Inventory.NoHoldItem,
        }
    );
    Steps(sim, 20);
    bool dropped = stealth.Pools.Cloak == 0;
    Steps(sim, 140);
    Check(
        cloaked && dropped && stealth.Pools.Cloak > 0 && stealth.CloakPart?.Name == "Hvy Cloak 1",
        "swapping cloaks uncovers the ship until the new one is armed",
        $"cloaked {cloaked}, dropped {dropped}, then {stealth.Pools.Cloak} on {stealth.CloakPart?.Name}"
    );
}

// ---- 5. Bays and packs ----
{
    var sim = BootSim();
    var s = Spawn(sim);
    s.Hold = [(ItemKind.Cargo, ChaffCargo, 16)];
    byte had = s.ChaffAmmo;
    Act(sim, LoadoutActionMessage.ActionReload);
    Check(s.ChaffAmmo == had + 16 && s.Hold is [], "reload adds packs of the same line to a bay", $"{had}: {Show(s)}");
    s.HeldInput = new ShipInputState { DropChaff = true };
    Steps(sim, 140);
    bool early = s.ChaffAmmo != had + 16;
    Steps(sim, 20);
    s.HeldInput = default;
    Check(!early && s.ChaffAmmo < had + 16, "and the bay takes 5 s to arm", $"early {early}, {s.ChaffAmmo} left");

    Swap(sim, MountKind.Bay, MountKind.BayChaff);
    Check(s.ChaffAmmo == 0 && s.Hold is [(ItemKind.Cargo, ChaffCargo, _)], "a bay can be emptied into the hold", Show(s));
    Swap(sim, MountKind.Bay, MountKind.BayChaff);
    Check(s.ChaffAmmo > 0 && s.Hold is [], "and filled from it", Show(s));

    // Ammo: the pack is loaded early and whole.
    byte packs = s.Pools.AmmoPacks;
    var full = Act(sim, LoadoutActionMessage.ActionLoadPack, MountKind.Pack, MountKind.PackAmmo);
    s.Pools.Ammo = 300;
    var said = Act(sim, LoadoutActionMessage.ActionLoadPack, MountKind.Pack, MountKind.PackAmmo);
    uint load = s.AmmoLoadEndTick - sim.Tick;
    Steps(sim, (int)load + 1);
    Check(
        full is ["The magazine is full."]
            && said.Count == 0
            && packs > 0
            && s.Pools.AmmoPacks == packs - 1
            && s.Pools.Ammo == 720,
        "an ammo pack can be loaded before the magazine is dry, but not into a full one",
        $"{string.Join("|", full)}{string.Join("|", said)} packs {packs} -> {s.Pools.AmmoPacks}, ammo {s.Pools.Ammo}"
    );
    s.Pools.AmmoPacks = 0;
    s.Pools.Ammo = 10;
    s.Hold = [(ItemKind.Cargo, AmmoCargo, 2)];
    Act(sim, LoadoutActionMessage.ActionLoadPack, MountKind.Pack, MountKind.PackAmmo);
    Check(
        s.Hold is [(ItemKind.Cargo, AmmoCargo, 1)] && s.AmmoLoadEndTick != 0,
        "with none loaded, one comes out of the hold",
        Show(s)
    );

    byte pods = s.FuelPodAmmo;
    s.State.Fuel = 5f;
    Act(sim, LoadoutActionMessage.ActionLoadPack, MountKind.Pack, MountKind.PackFuel);
    uint fuelLoad = s.FuelLoadEndTick == 0 ? 0 : s.FuelLoadEndTick - sim.Tick;
    Steps(sim, (int)fuelLoad + 1);
    Check(
        pods > 0 && s.FuelPodAmmo == pods - 1 && s.State.Fuel == s.Stats.MaxFuel,
        "and so can a fuel pod",
        $"pods {pods} -> {s.FuelPodAmmo}, fuel {s.State.Fuel} of {s.Stats.MaxFuel}"
    );
}

// ---- 6. Dropping ----
{
    var sim = BootSim();
    var s = Spawn(sim);
    ushort shield = Equip(sim, "Sm Shield 1");
    s.Hold = [(ItemKind.Equipment, shield, 1), (ItemKind.Missiles, Seeker, 4)];
    sim.Step();
    float mass = s.State.Mass;
    Act(sim, LoadoutActionMessage.ActionDrop, hold: 0, item: shield);
    var item = sim.Salvage.Single();
    Check(
        item is { Kind: ItemKind.Equipment, Count: 0 }
            && item.ItemId == shield
            && s.Hold is [(ItemKind.Missiles, Seeker, 4)]
            && s.State.Mass < mass,
        "a dropped part floats free and the ship is lighter",
        $"kind {item.Kind} item {item.ItemId}, {Show(s)}, weight {mass} -> {s.State.Mass}"
    );
    Check(
        item.Pos.Z < s.State.Pos.Z && item.Vel.Z < -15f && item.ExpireAtTick - item.SpawnTick == 3600,
        "it leaves astern and lasts 120 s",
        $"at {item.Pos.Z - s.State.Pos.Z}, speed {item.Vel.Z}, lifetime {item.ExpireAtTick - item.SpawnTick}"
    );
    void Hold()
    {
        item.Pos = s.State.Pos;
        item.Vel = default;
        sim.Step();
    }
    for (int i = 0; i < 50; i++)
        Hold();
    bool kept = sim.Salvage.Count == 1;
    for (int i = 0; i < 20; i++)
        if (sim.Salvage.Count == 1)
            Hold();
    Check(
        kept && sim.Salvage.Count == 0 && s.Hold.Any(h => h.Kind == ItemKind.Equipment),
        "the ship that dropped it can't scoop it up again for 2 s",
        $"kept {kept}, {Show(s)}"
    );

    // Found by a ship with the slot free, it is mounted and arms.
    s.Hold = [];
    Swap(sim, MountKind.Equipment, EquipmentDef.SlotShield);
    s.Hold = [(ItemKind.Equipment, shield, 1)];
    Act(sim, LoadoutActionMessage.ActionDrop, hold: 0, item: shield);
    item = sim.Salvage.Single();
    for (int i = 0; i < 70 && sim.Salvage.Count == 1; i++)
        Hold();
    Check(
        s.ShieldPart?.EquipmentId == shield && s.Hold is [] && s.Shield == 0f,
        "salvaged equipment goes into its empty slot and has to arm",
        $"{s.ShieldPart?.Name} {s.Shield} {Show(s)}"
    );
}

// ---- 7. Spares from the hangar ----
{
    ushort shield = Equip(BootSim(), "Sm Shield 1");

    // A spawn with these spares and no packs, which a refusal would put back.
    (Simulation Sim, Simulation.ShipSim Ship) Launch((byte, uint, byte)[] spares, byte cls = Fighter)
    {
        var sim = BootSim();
        sim.EnqueueJoin(1, 0, cls, [], 0, null, null, spares);
        sim.Step();
        return (sim, sim.Ships.First(x => x.OwnerClientId == 1));
    }

    var (sim, s) = Launch([(ItemKind.Gun, Gat1, 1), (ItemKind.Missiles, Seeker, 1), (ItemKind.Equipment, shield, 1)]);
    byte rounds = sim
        .Content.Ships.First(h => h.ClassId == Fighter)
        .MagazineOf(sim.Content.Weapons.First(w => w.WeaponId == Seeker));
    Check(
        s.Hold is [(ItemKind.Gun, Gat1, 1), (ItemKind.Missiles, Seeker, var n), (ItemKind.Equipment, var part, 1)]
            && n == rounds
            && part == shield,
        "spares are in the hold at launch, and a rack comes full",
        Show(s)
    );
    var (_, bare) = Launch([(ItemKind.Gun, Gat1, 1)]);
    Check(s.State.Mass > bare.State.Mass, "and they weigh", $"{bare.State.Mass} -> {s.State.Mass}");
    Swap(sim, MountKind.Barrel, Rack, 1, Seeker);
    Check(
        s.MountWeaponIds![Rack] == Seeker && s.MissileAmmo == rounds && s.Hold![1].ItemId == Dumbfire,
        "a spare rack swaps in",
        Show(s)
    );

    byte stockChaff = Spawn(BootSim()).ChaffAmmo;
    Check(
        s.ChaffAmmo == 0 && stockChaff > 0,
        "no packs picked beside them means no packs",
        $"{s.ChaffAmmo}, the hull's {stockChaff}"
    );

    // A pack comes whole.
    (sim, s) = Launch([(ItemKind.Cargo, AmmoCargo, 1), (ItemKind.Cargo, ChaffCargo, 1)]);
    byte chaff = Math.Max((byte)1, sim.Content.CargoItems.First(c => c.CargoId == ChaffCargo).ChargesPerPack);
    Check(s.Hold is [(_, AmmoCargo, _), (_, ChaffCargo, var c1)] && c1 == chaff, "so do packs", Show(s));

    foreach (
        var (what, spares) in new (string, (byte, uint, byte)[])[]
        {
            ("more spares than slots", [.. Enumerable.Repeat((ItemKind.Gun, Gat1, (byte)1), 4)]),
            ("a rack passed off as a gun", [(ItemKind.Gun, Seeker, 1)]),
            ("a part that doesn't exist", [(ItemKind.Equipment, 9999, 1)]),
            ("equipment past the end of its ids", [(ItemKind.Equipment, 65536u + shield, 1)]),
            ("a kind that doesn't exist", [(9, 0, 1)]),
            ("two in a slot", [(ItemKind.Gun, Gat1, 2)]),
        }
    )
    {
        var (_, refused) = Launch(spares);
        Check(
            refused.Hold is null or [] && refused.ChaffAmmo == stockChaff && refused.Alive,
            $"{what}: refused, and the hull launches as it comes",
            $"{what}: {Show(refused)}"
        );
    }

    // What the team hasn't researched stays home.
    {
        var content = ContentLoader.Load(stockPath, worldPath).WithPlainRacks();
        var poor = new Simulation(
            new World(1, content.World, content.Bases[0].MaxHealth, content.Start, content.Ships),
            content,
            rngSeed: 1
        )
        {
            PigsEnabled = false,
            MinersEnabled = false,
            FogEnabled = false,
        };
        poor.StartMatch();
        uint locked = content
            .Weapons.First(w =>
                w.RequiredTechIdx.Any(t => !content.Start.BaseTechs.Contains(content.Techs[t].Id))
                && w.Kind == WeaponKind.Missile
                && content.Ships.First(h => h.ClassId == 0).Hardpoints.Any(h => h.Kind == HardpointKind.Weapon && h.Takes(w))
            )
            .WeaponId;
        poor.EnqueueJoin(1, 0, 0, [], 0, null, null, [(ItemKind.Missiles, locked, 1)]);
        poor.Step();
        Check(
            poor.Ships.First(x => x.OwnerClientId == 1).Hold is null or [],
            "a spare the team hasn't researched: refused",
            Show(poor.Ships.First(x => x.OwnerClientId == 1))
        );
    }

    (sim, s) = Launch([(ItemKind.Gun, Gat1, 1)]);
    Act(sim, LoadoutActionMessage.ActionDrop, hold: 0, item: Gat1);
    Check(s.Hold is [] && sim.Salvage.Count == 1, "a spare can be dropped", Show(s));
}

// ---- 8. Parts for other ships ----
{
    var sim = BootSim();
    sim.EnqueueJoin(
        1,
        0,
        Fighter,
        [],
        0,
        null,
        null,
        [(ItemKind.Gun, Mini1, 1), (ItemKind.Missiles, AntiBase, 1), (ItemKind.Equipment, Equip(sim, "Sig Cloak 1"), 1)]
    );
    sim.EnqueueJoin(2, 0, LtInterceptor, [], 0, [(1, HardpointDef.NoWeapon)]);
    sim.Step();
    var s = sim.Ships.First(x => x.OwnerClientId == 1);
    var mate = sim.Ships.First(x => x.OwnerClientId == 2);
    Check(
        s.Hold is [(ItemKind.Gun, Mini1, 1), (ItemKind.Missiles, AntiBase, > 0), (ItemKind.Equipment, _, 1)],
        "a Fighter packs a Mini-Gun, an Anti-Base rack and a cloak it can't mount",
        Show(s)
    );
    int empty = Array.IndexOf(mate.MountWeaponIds!, HardpointDef.NoWeapon);
    (s.SectorId, mate.SectorId) = (EmptySector, EmptySector);
    Act(sim, LoadoutActionMessage.ActionDrop, hold: 0, item: Mini1);
    mate.State.Vel = default;
    for (int i = 0; i < 5 && sim.Salvage.Count == 1; i++)
    {
        sim.Salvage[0].Pos = mate.State.Pos;
        sim.Step();
    }
    Check(
        empty >= 0 && mate.MountWeaponIds![empty] == Mini1 && s.Hold!.Count == 2,
        "dropped, it is picked up and mounted by a teammate's Lt Interceptor",
        $"mount {empty}: {Show(mate)}, left {Show(s)}"
    );
}

// ---- 9. Captured parts: what a pilot docked with can fly once more, as often as it was there ----
{
    const uint Gat2 = 1;
    const uint Gat3 = 2;
    const uint MinePack = 8; // 2 charges a pack
    uint seeker2 = BootSim().Content.Weapons.First(w => w.Name == "MRM Seeker 2").WeaponId;
    ushort shield2 = Equip(BootSim(), "Sm Shield 2");

    void Dock(Simulation sim, Simulation.ShipSim s, int home = 0)
    {
        var b = sim.World.Bases.Where(x => x.Team == s.Team).ElementAt(home);
        var door = sim.World.BaseDockFacesOf(b.BaseTypeId)[sim.World.BaseLargestDockFaceOf(b.BaseTypeId)];
        (s.SectorId, s.State.Pos, s.State.Vel) = (b.SectorId, b.Pos + door.Center, door.Normal * 5f);
        for (int i = 0; i < 5 && sim.Ships.Contains(s); i++)
            sim.Step();
        if (sim.Ships.Contains(s))
            throw new InvalidOperationException("the ship didn't dock");
    }

    Simulation.ShipSim? Launch(
        Simulation sim,
        (byte, uint)[]? mounts = null,
        (byte, uint, byte)[]? spares = null,
        (byte, ushort)[]? parts = null,
        (uint, byte)[]? cargo = null,
        byte cls = Fighter,
        byte team = 0
    )
    {
        sim.EnqueueJoin(1, team, cls, cargo ?? [], 0, mounts, parts, spares);
        sim.Step();
        return sim.Ships.FirstOrDefault(x => x.OwnerClientId == 1);
    }

    // Home with two: one mounted, one in the hold.
    (Simulation, Simulation.ShipSim) Captured(int home = 0)
    {
        var sim = BootSim();
        sim.World.CreateBase(0, 0, EmptySector + 1, default);
        var s = Spawn(sim);
        s.MountWeaponIds = [Gat3, Gat1, Gat1, Dumbfire];
        s.Hold = [(ItemKind.Gun, Gat3, 1)];
        Dock(sim, s, home);
        return (sim, s);
    }

    (byte, uint)[] three = [(0, Gat3), (1, Gat3), (3, Gat3)];

    var (sim, _) = Captured();
    var s = Launch(sim, three)!;
    Check(
        s.MountWeaponIds is [Gat3, Gat3, Gat1, Dumbfire],
        "two captured guns fly again, and a third is what the hull comes with",
        Show(s)
    );
    s.MountWeaponIds = [Gat3, Gat1, Gat1, Dumbfire];
    Dock(sim, s);
    s = Launch(sim, [(0, Gat3)], [(ItemKind.Gun, Gat3, 1), (ItemKind.Gun, Gat1, 1)])!;
    Check(
        s.MountWeaponIds is [Gat3, Gat1, Gat1, Dumbfire] && s.Hold is [(ItemKind.Gun, Gat1, 1)],
        "the same gun isn't both mounted and in the hold; what the side makes still is",
        Show(s)
    );
    Dock(sim, s);
    Launch(sim);
    Dock(sim, sim.Ships.First(x => x.OwnerClientId == 1));
    s = Launch(sim, three)!;
    Check(s.MountWeaponIds is null or [Gat1, Gat1, Gat1, Dumbfire], "what wasn't launched with is gone", Show(s));

    (sim, _) = Captured(home: 1);
    Check(
        Launch(sim, cls: Devastator) is null
            && Launch(sim, [(0, Gat3)], cls: FlightModel.ClassScout) is { MountWeaponIds: [Gat3, ..] },
        "they wait through a launch that is refused, and go along in another ship, from another base",
        "lost at another base, or with the refused launch"
    );

    // A claim nobody can back.
    s = Launch(BootSim(), [(0, Gat3), (1, HardpointDef.NoWeapon)], [(ItemKind.Gun, Gat3, 1), (ItemKind.Gun, Gat1, 1)])!;
    Check(
        s.MountWeaponIds is [Gat1, HardpointDef.NoWeapon, Gat1, Dumbfire] && s.Hold is [(ItemKind.Gun, Gat1, 1)],
        "a made-up claim is left out, and the rest of the loadout flies",
        Show(s)
    );

    // Rounds and charges are counted too.
    sim = BootSim();
    s = Spawn(sim);
    s.MountWeaponIds = [Gat1, Gat1, Gat1, seeker2];
    s.MissileAmmo = 1;
    s.Hold = [(ItemKind.Missiles, seeker2, 7), (ItemKind.Equipment, shield2, 1)];
    (s.MineCargoId, s.MineAmmo) = (MinePack, 3);
    Dock(sim, s);
    (byte, uint, byte) rack = (ItemKind.Missiles, seeker2, 1);
    s = Launch(sim, [(2, seeker2)], [rack, rack], [(EquipmentDef.SlotShield, shield2)], [(MinePack, 4)])!;
    int magazine = s.MissileAmmo;
    Check(
        magazine > 2
            && magazine < 8
            && s.Hold is [(ItemKind.Missiles, _, var left)]
            && magazine + left == 8
            && s.MineAmmo == 3
            && (
                s.ShieldPart?.EquipmentId == shield2
                || !sim.Content.Ships.First(h => h.ClassId == Fighter).AllowsEquipment(shield2)
            ),
        "a captured rack comes back with the rounds there were, a mine pack with its charges",
        $"{Show(s)} mines {s.MineAmmo}, {s.ShieldPart?.Name}"
    );
    sim = BootSim();
    s = Spawn(sim);
    s.Hold = [(ItemKind.Missiles, seeker2, 1)];
    Dock(sim, s);
    Check(Launch(sim, [(2, seeker2)]) is { MissileAmmo: 1 }, "one round makes no full rack", "the rack was filled");

    // A better model takes its place, as for everything else aboard.
    (sim, _) = Captured();
    s = Launch(sim, [(0, Gat3)])!;
    s.MountWeaponIds = [Gat2, Gat1, Gat1, Dumbfire];
    Dock(sim, s);
    foreach (string tech in new[] { "gat-2", "gat-3" })
        sim.World.TeamStates[0].OwnedTechs.Add(tech);
    Check(
        Launch(sim, [(0, Gat2)]) is { MountWeaponIds: [Gat3, Gat3, Gat3, _] },
        "once the side makes a better model, that flies instead",
        "the captured gun stayed behind the research"
    );

    // What ends it: death, another side, leaving, the end of the match.
    foreach (var (what, end) in new (string, Action<Simulation>)[] { ("a death", sim =>
            {
                var ship = Launch(sim, three)!;
                ship.SectorId = EmptySector;
                ship.Health = 0f;
                sim.Step();
                Dock(sim, sim.Ships.First(x => x.OwnerClientId == 1 && x.IsPod));
            }), ("changing sides and back", sim =>
            {
                sim.EnqueueSide(1, 1);
                sim.Step();
                sim.EnqueueSide(1, 0);
            }), ("leaving", sim => sim.EnqueueLeave(1)), ("the end of the match", sim =>
            {
                sim.ReturnToLobby();
                sim.StartMatch();
            }) })
    {
        var (over, _) = Captured();
        end(over);
        over.Step();
        var after = Launch(over, three)!;
        Check(after.MountWeaponIds is null or [Gat1, ..], $"{what} loses them", $"{what}: {Show(after)}");
    }
}

// ---- 10. A server may turn arming off ----
{
    var sim = BootSim(mountSeconds: 0f);
    var s = Spawn(sim);
    Swap(sim, MountKind.Barrel, 0);
    s.HeldInput = new ShipInputState { Firing = true };
    Swap(sim, MountKind.Barrel, 0);
    Check(s.MountLastFire![0] == sim.Tick, "with mount-seconds 0 a mounted gun fires on the same tick", Show(s));
}

Console.WriteLine(failures == 0 ? "ALL INVENTORY TESTS PASSED" : $"{failures} INVENTORY TEST(S) FAILED");
return failures == 0 ? 0 : 1;
