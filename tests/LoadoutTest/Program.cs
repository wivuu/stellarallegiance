// Per-ship weapon-loadout sim tests (tests/LoadoutTest). Console PASS/FAIL in the repo's test
// idiom (mirrors MissileTest): exits non-zero on any failure.
//
// Boots the real Simulation from the live content bundle and drives EnqueueJoin's mount-override
// tail — the same seam ClientHub feeds from a MsgSpawn — asserting the server validates, stores,
// fires, and echoes per-ship loadouts correctly.
//
// Content facts this suite leans on (server/Content/core — Iron Coalition roster):
//   Scout (cls 0, payload 15):   weapon hp0 = gat-gun-1 (id 0, mass 1, interval 4); hp1 = EMPTY belly
//                                 mount, MISSILE-typed (authored `mount: missile`, no default weapon —
//                                 armed by an override with a RACK; a gun rejects). default hold:
//                                 3 mine + 1 decoy + 1 probe.
//   Fighter (cls 1, payload 20): hp0/hp1 = gat-gun-1 nose pair + hp3 = gat-gun-1 front-center barrel
//                                 (id 0, mass 1, interval 4; IGC fwepemt, authored off-*) — three
//                                 GUN-typed mounts (racks reject — scenario 4b). hp2 = EMPTY belly
//                                 mount, MISSILE-typed (no default rack). Effective mount order is
//                                 [hp0, hp1, hp3, hp2] = [gat, gat, gat, empty].
//   Bomber (cls 2, payload 20):  hp0/hp3 gat (gun-typed; hp1/hp2 are no slots); hp4 = SRM anti-base
//                                 rack (id 5, mass 4) — the one MISSILE-typed mount.
//   Seeker rack 1:   weapon-id 3 (Missile, mass 4, magazine 6) — mountable with no tech; obsoleted by
//                     seeker-2 -> migrates to weapon-id 18 (seeker-rack-2) once owned.
//   Quickfire rack 1: weapon-id 4 (Missile, mass 2, magazine 6) — mountable with no tech (Iron
//                     ordnance import: was the dart-rack placeholder, mass dropped 3->2).
//   Dumbfire rack 1: weapon-id 24 (Missile, mass 4, magazine 6, quick-lock/low-turn) — new line,
//                     mountable with no tech.
//   Mini-Gun 1:  weapon-id 9 (Bolt, mass 1, interval 3) — mountable with no tech
//   Gat Gun 2:   weapon-id 1 (Bolt, mass 1, interval 4) — tech-gated behind gat-2
//   Counter dispenser: weapon-id 6 (Chaff) — NOT hardpoint-mountable (D8)
//
// Scenarios:
//   1. Leave-empty (the motivating bug): scout with hp0 emptied never fires a bolt.
//   2. Rack mount, no tech: scout's empty hp1 gets a quickfire rack; ammo/launch use the quickfire def.
//      (Allegiance allows it too: the Scout's rack mask and the Quickfire's share the MRM bit.)
//   3. Tech gate: Gat Gun 2 (weapon-id 1) without gat-2 -> left out, the rest of the request flies; with the
//      tech seeded -> accepted (MountWeaponIds echo + emptied mount seeds nothing).
//   4. Whole-request reject: bad hpIndex / dispenser weapon id / payload overflow — each reverts
//      BOTH mounts and cargo to authored (cargo proven via the dispenser ammo seed); the same swap
//      with a smaller hold fits, proving the overflow reject was capacity, not content.
//   4b. Mount-type gate: a rack rejects on a gun-typed mount, a gun rejects on the bomber's
//      missile-typed SRM mount.
//   4c. Mount families (`accepts` / `mount-family`): what every stock mount and turret station takes, the
//      same rule at spawn, and a hull that lists nothing taking anything of the right type.
//   5. Per-mount cadence: mixed gat-gun-1(4) + mini-gun-1(3) fire on their own intervals (on a fighter with
//      its families cleared), and a
//      client-side shadow replaying shared FireCadence against ONLY the observed LastFireTick
//      sequence reconstructs the server's MountLastFire exactly (the derivation invariant remote
//      bolt rendering relies on).
//   6. Emptied mount: no missile ammo, no lock, no launch; MsgShipLoadout table carries the
//      override ships (and only them).
//   7. Determinism: scenario-5's script twice from fresh sims -> identical fire sequences.
//   8. Tier migration at spawn (Iron ordnance import): owning seeker-2 migrates a mounted seeker
//      rack (weapon-id 3) to its successor (weapon-id 18) at spawn.
//   8b. The same migration on the CARGO HOLD: owning chaff-2 seeds counter-dispenser-2 (27) instead
//      of the authored tier 1 (6); a team owning nothing keeps tier 1.
//   9. Dumbfire rack mount + launch: weapon-id 24 seeds its magazine and launches a MissileSim
//      carrying weapon-id 24.
//  10. Fuel cargo (cargo-id 5, mass 1 — no dispenser WeaponDef): accepted on the fuel-modeled
//      interceptor (cls 3), whole-request rejected on the fuel-less scout, and its mass counts
//      against the shared payload budget like any other cargo.

using System.Linq;
using SimServer.Content;
using SimServer.Net;
using SimServer.Sim;
using StellarAllegiance.Shared;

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

const uint EmptySector = 999; // unregistered sector: boundless, rock-free (MissileTest's trick)
const uint NoWeapon = HardpointDef.NoWeapon;

// Boot a fresh Simulation the way SimServer's Program.cs does, PIGs/miners/shields/fog off so
// nothing but the ships under test moves. `techs` seeds faction base techs (StartMatch resolves
// team unlocks from them — MissileTest's idiom).
Simulation BootSim(ulong seed, params string[] techs)
{
    var content = ContentLoader.Load(stockPath, worldPath);
    // The Enh Fighter (class 1) is gated behind supremacy-1 since Phase 4; several scenarios spawn it,
    // so seed that HULL-unlock tech unconditionally. It is orthogonal to the WEAPON tech gates (gat-2)
    // the tech-gate scenario deliberately withholds.
    content.Start.BaseTechs.Add("supremacy-1");
    foreach (var t in techs)
        content.Start.BaseTechs.Add(t);
    var world = new World(seed, content.World, content.Bases[0].MaxHealth, content.Start, content.Ships);
    var sim = new Simulation(world, content);
    sim.PigsEnabled = false;
    sim.MinersEnabled = false;
    sim.ShieldsEnabled = false;
    sim.FogEnabled = false;
    sim.StartMatch();
    return sim;
}

// Every hull as if it listed no `accepts`: only the mount types are left.
void OpenMounts(Simulation sim)
{
    foreach (var h in sim.Content.Ships.SelectMany(s => s.Hardpoints))
        h.AcceptMask = 0;
}

// Join a client with a mount-override tail (the EnqueueJoin seam ClientHub feeds), step once so
// ProcessRespawns spawns it, park the ship in the empty sector at rest, and return it.
Simulation.ShipSim Spawn(
    Simulation sim,
    int cid,
    byte team,
    byte cls,
    (byte hpIndex, uint weaponId)[]? mounts = null,
    (uint cargoId, byte count)[]? cargo = null
)
{
    sim.EnqueueJoin(cid, team, cls, cargo ?? System.Array.Empty<(uint, byte)>(), 0, mounts);
    sim.Step();
    var s = sim.Ships.First(x => x.OwnerClientId == cid);
    s.SectorId = EmptySector;
    s.State.Pos = new Vec3(0f, 0f, 100f * cid);
    s.State.Vel = new Vec3(0f, 0f, 0f);
    s.State.Rot = Quat.Identity;
    s.State.AngVel = new Vec3(0f, 0f, 0f);
    return s;
}

// ---- 1. Leave-empty: the motivating bug ---------------------------------------------------------
{
    var sim = BootSim(seed: 1);
    var ship = Spawn(sim, 1, team: 0, cls: FlightModel.ClassScout, mounts: [(0, NoWeapon)]);

    Check(
        ship.MountWeaponIds is [NoWeapon, 3u],
        "scout with hp0 emptied stores effective mounts [empty, seeker-rack-1]",
        $"unexpected MountWeaponIds [{string.Join(",", ship.MountWeaponIds ?? [])}]"
    );

    for (int i = 0; i < 30; i++)
    {
        ship.HeldInput = new ShipInputState { Firing = true };
        sim.Step();
    }
    Check(
        ship.LastFireTick == 0,
        "emptied cannon never fires (LastFireTick stays 0 through 30 held-fire ticks)",
        $"emptied cannon fired anyway (LastFireTick {ship.LastFireTick})"
    );

    // Control: an unmodified scout fires immediately.
    var control = Spawn(sim, 2, team: 0, cls: FlightModel.ClassScout);
    control.HeldInput = new ShipInputState { Firing = true };
    sim.Step();
    Check(
        control.MountWeaponIds is null && control.LastFireTick != 0,
        "authored-loadout scout (null overrides) fires on the first held-fire tick",
        $"control scout wrong (mounts {(control.MountWeaponIds is null ? "null" : "set")}, LastFireTick {control.LastFireTick})"
    );
}

// ---- 2. Rack mount (no tech): scout's hp1 -> quickfire rack -------------------------------
{
    var sim = BootSim(seed: 2);
    var quickfire = sim.Content.Weapons.First(w => w.WeaponId == 4);
    var ship = Spawn(sim, 1, team: 0, cls: FlightModel.ClassScout, mounts: [(1, 4u)]);

    Check(
        ship.MountWeaponIds is [0u, 4u],
        "scout hp1 armed with the quickfire rack (effective mounts [gat-gun-1, quickfire-rack-1])",
        $"mount not stored (MountWeaponIds [{string.Join(",", ship.MountWeaponIds ?? [])}])"
    );
    Check(
        ship.MissileAmmo == 2 && quickfire.RoundSize == 4f,
        "a Scout's rack (10) has room for two Quickfires (4 each)",
        $"magazine wrong: {ship.MissileAmmo}, expected 2"
    );

    // Fire one round: the launched MissileSim must carry the quickfire rack's weapon id.
    ship.HeldInput = new ShipInputState { Firing2 = true };
    sim.Step();
    Check(
        sim.Missiles.Count == 1 && sim.Missiles[0].WeaponId == 4,
        "launched missile carries the quickfire rack's weapon id",
        $"launch wrong (missiles {sim.Missiles.Count}, weapon {(sim.Missiles.Count > 0 ? sim.Missiles[0].WeaponId : 0)})"
    );
}

// ---- 8. Tier migration at spawn: owning seeker-2 migrates a mounted seeker rack (3) to its
// successor (18) — the effective mount reflects the researched tier the instant the ship spawns,
// exactly like the Gat Gun 1->2 migration in scenario 3, exercised here on a launcher pair. ----------
{
    var sim = BootSim(seed: 8, "seeker-2");
    var ship = Spawn(sim, 1, team: 0, cls: FlightModel.ClassScout, mounts: [(1, 3u)]);
    Check(
        ship.MountWeaponIds is [0u, 18u],
        "team-owned seeker-2 migrates the mounted seeker-rack-1 (3) to seeker-rack-2 (18) at spawn",
        $"seeker tier migration wrong (mounts [{string.Join(",", ship.MountWeaponIds ?? [])}])"
    );
    var seekerRack2 = sim.Content.Weapons.First(w => w.WeaponId == 18);
    Check(
        ship.MissileAmmo == 2 && seekerRack2.RoundSize == 5f,
        "missile magazine seeds from the MIGRATED rack (two Seeker 2)",
        $"migrated magazine wrong: {ship.MissileAmmo}, expected 2"
    );
}

// ---- 8b. Tier migration of the CARGO HOLD: owning chaff-2 makes a spawned hold deploy the counter
// dispenser's successor (6 -> 27). Cargo ids are tier-neutral by design — the hangar shows ONE row
// per line, always owned by the tier-1 def — so nothing on the wire says which tier a hold will
// actually throw; only this migration does. It is also what both client surfaces must agree with
// (WeaponsPanel names the live tier in flight, the hangar's cargo row appends it), so a silent
// regression here would have every screen promising tier 1 while the ship carries tier 3. ----------
{
    var sim = BootSim(seed: 82, "chaff-2");
    var ship = Spawn(sim, 1, team: 0, cls: FlightModel.ClassScout);
    Check(
        ship.ChaffWeaponId == 27,
        "team-owned chaff-2 seeds the hold with counter-dispenser-2 (27), not the authored tier 1 (6)",
        $"dispenser tier migration wrong (chaff weapon {ship.ChaffWeaponId})"
    );
    // Untier-ed hold on a team that researched nothing: the same cargo line stays on tier 1, so the
    // migration above is research doing it and not a content-ordering accident.
    var plain = Spawn(BootSim(seed: 83), 1, team: 0, cls: FlightModel.ClassScout);
    Check(
        plain.ChaffWeaponId == 6,
        "a team owning no chaff tech keeps the authored counter-dispenser-1 (6)",
        $"unresearched dispenser wrong (chaff weapon {plain.ChaffWeaponId})"
    );
}

// ---- 8c. The one probe bay: ripcord probes need their tech, and never share a hold with EWS probes. A
// refused hold reverts to the scout's authored one (2 mines, 1 counter pack, 1 EWS pack, 1 ammo pack). -------------
{
    const uint ews = 4,
        rip = 7;
    Simulation.ShipSim Load(string[] techs, params (uint cargoId, byte count)[] cargo) =>
        Spawn(BootSim(84, techs), 1, team: 0, cls: FlightModel.ClassScout, cargo: cargo);

    var ok = Load(["ripcord-1"], (rip, 2));
    Check(
        ok is { ProbeAmmo: 2, ProbeWeaponId: 34, ProbeCargoId: rip, MineAmmo: 0 },
        "with ripcord-1 a scout loads ripcord probes",
        $"ripcord probe hold wrong (ammo {ok.ProbeAmmo}, weapon {ok.ProbeWeaponId}, cargo {ok.ProbeCargoId})"
    );
    var locked = Load([], (rip, 2));
    Check(
        locked is { ProbeWeaponId: 8, ProbeCargoId: ews, MineAmmo: 2 },
        "without ripcord-1 the hold reverts to the authored one",
        $"tech-locked cargo accepted (weapon {locked.ProbeWeaponId}, mines {locked.MineAmmo})"
    );
    var both = Load(["ripcord-1"], (ews, 1), (rip, 1));
    Check(
        both is { ProbeWeaponId: 8, ProbeCargoId: ews, MineAmmo: 2 },
        "a hold with both kinds of probe reverts to the authored one",
        $"two probe lines accepted (weapon {both.ProbeWeaponId}, mines {both.MineAmmo})"
    );
    var zero = Load(["ripcord-1"], (rip, 1), (ews, 0));
    Check(
        zero is { ProbeWeaponId: 34, ProbeAmmo: 1 },
        "a zero-count EWS line does not claim the bay",
        $"zero-count line blocked the bay (weapon {zero.ProbeWeaponId}, ammo {zero.ProbeAmmo})"
    );
}

// ---- 9. Dumbfire rack (new line, weapon-id 24): mount seeds its magazine and a launch carries its
// weapon id — a quick-lock, low-turn GUIDED missile (D1/D5), no different from any other rack from
// the mount/launch plumbing's point of view. ----------------------------------------------------------
{
    var sim = BootSim(seed: 9);
    var dumbfireRack = sim.Content.Weapons.First(w => w.WeaponId == 24);
    var ship = Spawn(sim, 1, team: 0, cls: FlightModel.ClassScout, mounts: [(1, 24u)]);

    Check(
        ship.MountWeaponIds is [0u, 24u],
        "scout hp1 armed with the dumbfire rack (effective mounts [gat-gun-1, dumbfire-rack-1])",
        $"mount not stored (MountWeaponIds [{string.Join(",", ship.MountWeaponIds ?? [])}])"
    );
    Check(
        ship.MissileAmmo == 2 && dumbfireRack.RoundSize == 5f,
        "a Scout's rack has room for two Dumbfires",
        $"magazine wrong: {ship.MissileAmmo}, expected 2"
    );

    ship.HeldInput = new ShipInputState { Firing2 = true };
    sim.Step();
    Check(
        sim.Missiles.Count == 1 && sim.Missiles[0].WeaponId == 24,
        "launched missile carries the dumbfire rack's weapon id",
        $"launch wrong (missiles {sim.Missiles.Count}, weapon {(sim.Missiles.Count > 0 ? sim.Missiles[0].WeaponId : 0)})"
    );
}

// ---- 3. Tech gate on weapon overrides -----------------------------------------------------------
{
    // Without gat-2 the mount keeps its authored gun, and the emptied one stays empty.
    var sim = BootSim(seed: 3);
    var ship = Spawn(sim, 1, team: 0, cls: FlightModel.ClassFighter, mounts: [(1, 1u), (2, NoWeapon)]);
    Check(
        ship.MountWeaponIds is [0u, 0u, 0u, NoWeapon],
        "a tech-locked Gat Gun 2 is left out and the rest of the request flies",
        $"tech gate leaked (mounts {(ship.MountWeaponIds is null ? "null" : $"[{string.Join(",", ship.MountWeaponIds!)}]")})"
    );

    // With the tech seeded at the faction base: the Gat Gun 2 override is accepted AND every authored
    // Gat Gun 1 barrel auto-migrates to Gat Gun 2 — owning gat-2 obsoletes tier 1, so every gat barrel
    // (authored default OR override) reflects the upgrade at spawn (Task 2 loadout migration). The two
    // default nose/front barrels (hp0, hp3) and the hp1 override all read gat-2; the belly stays empty.
    var sim2 = BootSim(seed: 3, "gat-2");
    var ship2 = Spawn(sim2, 1, team: 0, cls: FlightModel.ClassFighter, mounts: [(1, 1u), (2, NoWeapon)]);
    Check(
        ship2.MountWeaponIds is [1u, 1u, 1u, NoWeapon],
        "team-owned gat-2 accepts the swap AND upgrades every authored Gat Gun 1 (effective [gat-gun-2, gat-gun-2, gat-gun-2, empty])",
        $"accepted mounts wrong ([{string.Join(",", ship2.MountWeaponIds ?? [])}])"
    );
    Check(
        ship2.MissileAmmo == 0,
        "a fighter with an empty belly missile mount seeds zero missiles",
        $"fighter unexpectedly has {ship2.MissileAmmo} missiles"
    );
}

// ---- 3b. ER Nanite (Phase 5): the healing gun swaps onto the Scout's 0x3 mount -------------------
// The Scout is the one hull that takes the nanite family, so a Nanite (id 15, Bolt, mass 2, no tech)
// mounts on its hp0 exactly like a gun swap — it stores + fires. Tier 3 (id 17) needs nanite-3.
{
    const uint Nanite1 = 15;
    var sim = BootSim(seed: 31);
    var ship = Spawn(sim, 1, team: 0, cls: FlightModel.ClassScout, mounts: [(0, Nanite1)]);
    Check(
        ship.MountWeaponIds is [Nanite1, 3u],
        "scout hp0 swapped to ER Nanite 1 (effective [nanite-1, seeker-rack-1])",
        $"nanite swap wrong ([{string.Join(",", ship.MountWeaponIds ?? [])}])"
    );
    for (int i = 0; i < 15; i++)
    {
        ship.HeldInput = new ShipInputState { Firing = true };
        sim.Step();
    }
    Check(
        ship.LastFireTick != 0,
        "the nanite-armed scout fires its mount",
        $"nanite-armed scout never fired (LastFireTick {ship.LastFireTick})"
    );

    // Tier 3 (id 17) is tech-gated behind nanite-3 — without it the whole swap reverts to authored.
    var locked = Spawn(sim, 2, team: 0, cls: FlightModel.ClassScout, mounts: [(0, 17u)]);
    Check(
        locked.MountWeaponIds is null,
        "tech-locked ER Nanite 3 rejects to authored mounts",
        "nanite-3 swap leaked without the tech"
    );
}

// ---- 4. Whole-request reject: bad slot / dispenser weapon / payload overflow --------------------
{
    var sim = BootSim(seed: 4);

    // Control for the authored dispenser seed (default hold: 2 mine packs, 1 counter, 1 probe, 1 ammo pack).
    var control = Spawn(sim, 9, team: 1, cls: FlightModel.ClassScout);

    // (a) unknown hardpoint index.
    var a = Spawn(sim, 1, team: 0, cls: FlightModel.ClassScout, mounts: [(7, NoWeapon)]);
    Check(a.MountWeaponIds is null, "unknown hpIndex rejects to authored mounts", "bad hpIndex accepted");

    // (b) a dispenser (Chaff-kind decoy launcher, weapon-id 6) is not hardpoint-mountable.
    var b = Spawn(sim, 2, team: 0, cls: FlightModel.ClassScout, mounts: [(0, 6u)]);
    Check(
        b.MountWeaponIds is null,
        "dispenser weapon id rejects to authored mounts (D8)",
        "dispenser weapon accepted on a hardpoint"
    );

    // (c) payload overflow: seeker rack (4) on hp1 + gat (1) = 5 weapon mass, plus an 11-mine request
    // (11) = 16 > scout capacity 15 — the reject must ALSO revert the requested cargo to the authored
    // hold. The SAME swap is proven legal in (d) with a hold that fits.
    var c = Spawn(sim, 3, team: 0, cls: FlightModel.ClassScout, mounts: [(1, 3u)], cargo: [(2u, 11)]);
    Check(c.MountWeaponIds is null, "over-payload swap rejects to authored mounts", "over-payload swap accepted");
    Check(
        c.MineAmmo == control.MineAmmo
            && c.ChaffAmmo == control.ChaffAmmo
            && c.ProbeAmmo == control.ProbeAmmo
            && c.MineAmmo > 0,
        "rejected request reverts the cargo half too (authored default hold seeded)",
        $"cargo not reverted (mine {c.MineAmmo}/{control.MineAmmo}, chaff {c.ChaffAmmo}/{control.ChaffAmmo}, probe {c.ProbeAmmo}/{control.ProbeAmmo})"
    );

    // (d) the same swap with a hold that fits (gat 1 + seeker 4 + 10 mines = 15 ≤ scout cap 15) is
    // ACCEPTED — proving (c) failed on capacity, not on the weapon/cargo.
    var d = Spawn(sim, 4, team: 0, cls: FlightModel.ClassScout, mounts: [(1, 3u)], cargo: [(2u, 10)]);
    Check(
        d.MountWeaponIds is [0u, 3u] && d.MineAmmo == 10 && d.ChaffAmmo == 0,
        "same swap with a 10-mine hold fits the scout exactly (15/15) — accepted",
        $"legal swap rejected (mounts [{string.Join(",", d.MountWeaponIds ?? [])}], mine {d.MineAmmo}, chaff {d.ChaffAmmo})"
    );
}

// ---- 4a. The one mine bay, and a hull with little room in its rack -------------------------------
{
    const uint prox = 2,
        pack = 8;
    Simulation.ShipSim Load(string[] techs, params (uint cargoId, byte count)[] cargo) =>
        Spawn(BootSim(86, techs), 1, team: 0, cls: FlightModel.ClassScout, cargo: cargo);

    var one = Load(["mine-pack-1"], (pack, 2));
    var two = Load(["mine-pack-1", "mine-pack-2"], (pack, 1));
    Check(
        one is { MineAmmo: 4, MineWeaponId: 46, MineCargoId: pack } && two is { MineAmmo: 2, MineWeaponId: 47 },
        "Mine Packs load two charges a pack, and research upgrades them",
        $"mine packs wrong (ammo {one.MineAmmo}/{two.MineAmmo}, weapon {one.MineWeaponId}/{two.MineWeaponId}, cargo {one.MineCargoId})"
    );
    var locked = Load([], (pack, 2));
    var both = Load(["mine-pack-1"], (prox, 1), (pack, 1));
    Check(
        locked is { MineAmmo: 2, MineCargoId: prox } && both is { MineAmmo: 2, MineCargoId: prox },
        "unresearched Mine Packs, or both kinds of mine at once, revert the hold to the authored one",
        $"mine hold accepted (locked {locked.MineAmmo}/{locked.MineCargoId}, both {both.MineAmmo}/{both.MineCargoId})"
    );

    // A dispenser with a family fits only a hull whose own list has it.
    ShipClassDef hull = null!;
    byte MinesAboard(uint family, uint accepts)
    {
        var picky = BootSim(88, "mine-pack-1");
        picky.Content.Weapons.First(w => w.CargoId == pack).FamilyBit = family;
        hull = picky.Content.Ships.First(d => d.ClassId == FlightModel.ClassScout);
        hull.AcceptMask = accepts;
        return Spawn(picky, 1, team: 0, cls: FlightModel.ClassScout, cargo: [(pack, 1)]).MineCargoId == pack
            ? (byte)1
            : (byte)0;
    }
    uint free = 1u << 31;
    Check(
        (MinesAboard(0, 0), MinesAboard(free, free), MinesAboard(free, 1), MinesAboard(free, 0)) == (1, 1, 0, 0),
        "a dispenser with a mount family loads only on a hull that lists it; one without fits every hull",
        "the dispenser family rule let the wrong hull load it"
    );

    var sim = BootSim(87, "bomber", "fighter-bomber");
    var bomber = Spawn(sim, 1, team: 0, cls: FlightModel.ClassBomber);
    var strike = Spawn(sim, 2, team: 0, cls: 11);
    Check(
        bomber.MissileAmmo == 4 && strike.MissileAmmo == 1,
        "the same rack holds 4 torpedoes on a Bomber and 1 on a Fighter/Bomber (magazine-capacity)",
        $"rounds wrong (Bomber {bomber.MissileAmmo}, Fighter/Bomber {strike.MissileAmmo})"
    );
}

// ---- 4b. Mount-type gate: a mount only takes its own weapon category ----------------------------
// Mount types resolve at projection from the authored weapon (gun -> gun mount, rack -> missile
// mount) or hulls.yaml `mount:`; the scout's belly hp1 binds a rack, so it is MISSILE-typed (accepts racks,
// proven by scenarios 2/8/9 above). HardpointDef.Takes is the shared rule the hangar asks too.
{
    var sim = BootSim(seed: 41, "bomber"); // bomber hull is tech-gated; seed its unlock

    // (a) missile rack on a GUN mount: the fighter's hp1 is gun-typed (authored gat-gun-1) — the
    // same seeker rack that mounts fine on the scout's missile-typed hp1 whole-request-rejects here.
    var a = Spawn(sim, 1, team: 0, cls: FlightModel.ClassFighter, mounts: [(1, 3u)]);
    Check(
        a.MountWeaponIds is null,
        "missile rack on a gun mount rejects to authored mounts",
        "rack accepted on a gun mount"
    );

    // (b) gun on a MISSILE mount: the bomber's hp4 is missile-typed (authored SRM anti-base rack).
    var b = Spawn(sim, 2, team: 0, cls: FlightModel.ClassBomber, mounts: [(4, 0u)]);
    Check(b.MountWeaponIds is null, "gun on a missile mount rejects to authored mounts", "gun accepted on a missile mount");
}

// ---- 4c. Mount families: a hull takes only the kinds of gun and rack it lists --------------------
{
    var sim = BootSim(seed: 42, "bomber");
    var content = sim.Content;

    // Every stock mount and turret station against every tier-1 part, as Allegiance's part masks have it.
    var takes = new Dictionary<string, string>
    {
        ["Scout W0"] = "PW Gat Gun 1, ER Nanite 1, EW Disruptor 1",
        ["Scout W1"] = "MRM Seeker 1, SRM Quickfire 1, SRM Dumbfire 1",
        ["Lt Interceptor W1"] = "PW Mini-Gun 1, PW EMP Cannon 1",
        ["Lt Interceptor W2"] = "PW Mini-Gun 1, PW EMP Cannon 1",
        ["Enh Fighter W0"] = "PW Gat Gun 1, EW Disruptor 1",
        ["Enh Fighter W1"] = "PW Gat Gun 1, EW Disruptor 1",
        ["Enh Fighter W3"] = "PW Gat Gun 1, EW Disruptor 1",
        ["Enh Fighter W2"] = "MRM Seeker 1, SRM Quickfire 1, SRM Dumbfire 1",
        ["Adv Fighter W0"] = "PW Gat Gun 1, EW Disruptor 1, EW Galvonic Blaster",
        ["Adv Fighter W1"] = "PW Gat Gun 1, EW Disruptor 1",
        ["Adv Fighter W3"] = "PW Gat Gun 1, EW Disruptor 1",
        ["Adv Fighter W2"] = "MRM Seeker 1, SRM Quickfire 1, SRM Dumbfire 1",
        ["Bomber W0"] = "PW Gat Gun 1, EW Disruptor 1",
        ["Bomber W3"] = "PW Gat Gun 1, EW Disruptor 1",
        ["Bomber W4"] = "SRM Anti-Base 1, SRM Seismic, SRM EMP, LRM Hunter 1, LRM Killer 1",
        ["Bomber T0"] = "PW AutoCan 1",
        ["Bomber T1"] = "PW AutoCan 1",
        ["Devastator W0"] = "PW AutoCan 1, Rail Gun, SkyCap 1, LongTom, SkyRip",
        ["Devastator T1"] = "PW AutoCan 1, SkyCap 1, LongTom",
        ["Devastator T2"] = "PW AutoCan 1, SkyCap 1, LongTom",
        ["Devastator T3"] = "PW AutoCan 1, SkyCap 1, LongTom",
        ["Adv Scout W0"] = "PW Gat Gun 1, ER Nanite 1, EW Disruptor 1",
        ["Adv Scout W1"] = "MRM Seeker 1, SRM Quickfire 1, SRM Dumbfire 1",
        ["Gunship W2"] = "PW Gat Gun 1, EW Disruptor 1, PW Mini-AC 1",
        ["Gunship W4"] = "MRM Seeker 1, SRM Quickfire 1, LRM Hunter 1, LRM Killer 1",
        ["Gunship T0"] = "PW AutoCan 1, SkyCap 1, LongTom",
        ["Gunship T1"] = "PW AutoCan 1, SkyCap 1, LongTom",
        ["Hvy Bomber W0"] = "PW Gat Gun 1, EW Disruptor 1",
        ["Hvy Bomber W3"] = "PW Gat Gun 1, EW Disruptor 1",
        ["Hvy Bomber W4"] =
            "SRM Anti-Base 1, XRM Anti-Base 1, SRM Seismic, LRM 2-Side Resonator, LRM 1-Side Resonator, SRM EMP, LRM Hunter 1, LRM Killer 1",
        ["Hvy Bomber T0"] = "PW AutoCan 1, SkyCap 1, LongTom",
        ["Hvy Bomber T1"] = "PW AutoCan 1, SkyCap 1, LongTom",
        ["Fighter/Bomber W0"] = "PW Gat Gun 1, EW Disruptor 1",
        ["Fighter/Bomber W1"] = "PW Gat Gun 1, EW Disruptor 1",
        ["Fighter/Bomber W3"] = "PW Gat Gun 1, EW Disruptor 1",
        ["Fighter/Bomber W2"] =
            "MRM Seeker 1, SRM Quickfire 1, SRM Anti-Base 1, SRM Dumbfire 1, XRM Anti-Base 1, SRM Seismic",
        ["Attack Carrier W0"] = "SkyCap 1, LongTom",
        ["Attack Carrier W1"] = "MRM Seeker 1, SRM Quickfire 1, LRM Hunter 1, LRM Killer 1",
        ["Attack Carrier T0"] = "PW AutoCan 1, SkyCap 1, LongTom",
        ["Interceptor W1"] = "PW Mini-Gun 1, PW EMP Cannon 1",
        ["Interceptor W2"] = "PW Mini-Gun 1, PW EMP Cannon 1",
        ["Hvy Interceptor W0"] = "PW Mini-Gun 1, PW EMP Cannon 1",
        ["Hvy Interceptor W1"] = "PW Mini-Gun 1, PW EMP Cannon 1",
        ["Hvy Interceptor W2"] = "PW Mini-Gun 1, PW EMP Cannon 1",
        ["Hvy Scout W0"] = "PW Gat Gun 1, ER Nanite 1, EW Disruptor 1",
        ["Hvy Scout W1"] = "MRM Seeker 1, SRM Quickfire 1, SRM Dumbfire 1, MRM Seeker 1 QL, SRM Dumbfire 1 QL",
        ["Hvy Troop Transport W0"] = "PW EMP Cannon 1",
        ["Hvy Troop Transport W1"] = "PW EMP Cannon 1",
        ["Hvy Troop Transport W2"] = "PW EMP Cannon 1",
        ["Hvy Troop Transport W3"] = "PW EMP Cannon 1",
        ["Hvy Troop Transport W4"] = "LRM 2-Side Resonator, LRM 1-Side Resonator, SRM EMP",
        ["Stealth Fighter W0"] = "EW Sniper 1, EW Utl Cannon 1",
        ["Stealth Fighter W1"] = "EW Sniper 1, EW Utl Cannon 1",
        ["Stealth Fighter W2"] = "MRM Seeker 1, SRM Quickfire 1, LRM Hunter 1, LRM Killer 1",
        ["Adv Stl Fighter W0"] = "EW Sniper 1, EW Utl Cannon 1",
        ["Adv Stl Fighter W1"] = "EW Sniper 1, EW Utl Cannon 1",
        ["Adv Stl Fighter W2"] = "MRM Seeker 1, SRM Quickfire 1, LRM Hunter 1, LRM Killer 1",
        ["Stealth Bomber W0"] = "EW Sniper 1, EW Utl Cannon 1",
        ["Stealth Bomber W1"] = "EW Sniper 1, EW Utl Cannon 1",
        ["Stealth Bomber W2"] = "SRM Anti-Base 1, SRM Seismic, LRM Hunter 1, LRM Killer 1",
        ["Frigate W0"] = "SkyCap 1, LongTom",
        ["Frigate W1"] =
            "LRM 2-Side Resonator, LRM 1-Side Resonator, LRM Killer Swarm 1, XRM Hunter Killer 1, XRM Cruise Missile 1, XRM Torpedo 1, MRM Seismic, SRM Tactical Nuke 1",
        ["Frigate T1"] = "PW AutoCan 1, SkyCap 1, LongTom",
        ["Frigate T2"] = "PW AutoCan 1, SkyCap 1, LongTom",
        ["Assault Ship W2"] = "PW AutoCan 1, SkyCap 1, LongTom",
        ["Assault Ship W3"] = "LRM 2-Side Resonator, LRM 1-Side Resonator",
        ["Assault Ship T0"] = "PW AutoCan 1, SkyCap 1, LongTom",
        ["Assault Ship T1"] = "PW AutoCan 1, SkyCap 1, LongTom",
        ["Cruiser W0"] = "PW AutoCan 1, SkyCap 1, LongTom",
        ["Cruiser W1"] =
            "LRM 2-Side Resonator, LRM 1-Side Resonator, LRM Killer Swarm 1, XRM Hunter Killer 1, XRM Cruise Missile 1, XRM Torpedo 1, MRM Seismic, SRM Tactical Nuke 1",
        ["Cruiser T0"] = "PW AutoCan 1, SkyCap 1, LongTom",
        ["Cruiser T1"] = "PW AutoCan 1, SkyCap 1, LongTom",
        ["Cruiser T2"] = "PW AutoCan 1, SkyCap 1, LongTom",
    };
    var later = content.Weapons.Select(w => w.SucceededByWeaponId).ToHashSet();
    var tier1 = content.Weapons.Where(w => !later.Contains(w.WeaponId)).ToList();
    var actual = content
        .Ships.SelectMany(s =>
            s.Hardpoints.Where(h =>
                    h.Kind is HardpointKind.Weapon or HardpointKind.Turret && h.Mount != WeaponMountKind.NonMountable
                )
                .Select(h =>
                    (
                        Mount: $"{s.Name} {(h.Kind == HardpointKind.Turret ? 'T' : 'W')}{h.Index}",
                        Parts: string.Join(", ", tier1.Where(h.Takes).Select(w => w.Name))
                    )
                )
        )
        .ToDictionary(x => x.Mount, x => x.Parts);
    var wrong = takes
        .Keys.Union(actual.Keys)
        .Where(k => takes.GetValueOrDefault(k) != actual.GetValueOrDefault(k))
        .Select(k => $"{k}: [{actual.GetValueOrDefault(k)}], expected [{takes.GetValueOrDefault(k)}]")
        .ToList();
    Check(
        wrong.Count == 0,
        $"all {takes.Count} stock mounts and stations take the parts they list",
        string.Join("; ", wrong)
    );

    // A line keeps its family through its tiers, so a mount that takes tier 1 takes the rest.
    Check(
        content.Weapons.All(w =>
            content.Weapons.All(n => n.WeaponId != w.SucceededByWeaponId || n.FamilyBit == w.FamilyBit)
        ),
        "every tier of a line has the same mount family",
        "a tier changes its line's mount family"
    );

    // What each hull can load into its hold, as Allegiance's chaff and dispenser masks have it.
    const string anyScout = "Counter, Prox Mine, Mine Pack, EMP Mine, EWS Probe, Ripcord Probe, Rescue Probe",
        capital = "Hvy Counter, Prox Mine, Mine Pack, EWS Probe, Ripcord Probe, Rescue Probe";
    var carries = new Dictionary<string, string>
    {
        ["Scout"] = anyScout,
        ["Adv Scout"] = anyScout,
        ["Hvy Scout"] = anyScout,
        ["Enh Fighter"] = "Counter, Mine Pack",
        ["Adv Fighter"] = "Counter, Mine Pack",
        ["Fighter/Bomber"] = "Counter, Mine Pack",
        ["Lt Interceptor"] = "Counter",
        ["Interceptor"] = "Counter, Pulse Probe",
        ["Hvy Interceptor"] = "Counter, Pulse Probe",
        ["Stealth Fighter"] = "Counter, EMP Mine",
        ["Adv Stl Fighter"] = "Counter, EMP Mine",
        ["Stealth Bomber"] = "Counter",
        ["Bomber"] = "Counter",
        ["Hvy Bomber"] = "Counter",
        ["Gunship"] = "Counter",
        ["Hvy Troop Transport"] = "Counter",
        ["Frigate"] = "Hvy Counter",
        ["Devastator"] = "Hvy Counter",
        ["Cruiser"] = "Hvy Counter",
        ["Assault Ship"] = capital,
        ["Attack Carrier"] = capital,
    };
    string Sorted(IEnumerable<string> names) => string.Join(", ", names.Order(StringComparer.Ordinal));
    var loads = content.Weapons.Where(w => w.CargoId != 0).ToList();
    var misloaded = content
        .Ships.Select(s =>
            (
                s.Name,
                Is: Sorted(loads.Where(s.TakesDispenser).Select(w => w.Name.Replace(" Dispenser", ""))),
                Want: Sorted(carries.GetValueOrDefault(s.Name, "").Split(", ", StringSplitOptions.RemoveEmptyEntries))
            )
        )
        .Where(x => x.Is != x.Want)
        .Select(x => $"{x.Name}: [{x.Is}], expected [{x.Want}]")
        .ToList();
    Check(
        misloaded.Count == 0,
        "every hull carries the counters, mines and probes Allegiance gives it, and drones none",
        string.Join("; ", misloaded)
    );
    var light = Spawn(sim, 6, team: 0, cls: 3, cargo: [(2u, 1), (3u, 1)]);
    Check(
        light is { MineAmmo: 0, ChaffAmmo: 8 } && light.Pools.AmmoPacks == 2,
        "Prox Mines on a Lt Interceptor revert the hold to the authored one",
        $"the Lt Interceptor's hold is wrong (mines {light.MineAmmo}, chaff {light.ChaffAmmo}, ammo packs {light.Pools.AmmoPacks})"
    );

    // The same rule at spawn. Payload allows every one of these, so only the family can refuse them.
    foreach (
        var (cid, cls, hp, weapon, what) in new (int, byte, byte, uint, string)[]
        {
            (1, FlightModel.ClassScout, 1, 5u, "SRM Anti-Base on a Scout"),
            (2, FlightModel.ClassScout, 0, 9u, "Mini-Gun on a Scout"),
            (3, FlightModel.ClassFighter, 1, 15u, "ER Nanite on an Enh Fighter"),
            (4, 3, 1, 0u, "Gat Gun on a Lt Interceptor"),
        }
    )
    {
        var s = Spawn(sim, cid, team: (byte)(cid % 2), cls: cls, mounts: [(hp, weapon)]);
        Check(s.MountWeaponIds is null, $"{what} rejects to authored mounts", $"{what} was accepted");
    }
    var bomber = Spawn(sim, 5, team: 1, cls: FlightModel.ClassBomber, mounts: [(4, 3u)]);
    Check(
        bomber.MountWeaponIds is null,
        "a Seeker rack on the Bomber's Anti-Base mount rejects to authored mounts",
        "the Bomber's Anti-Base mount took a Seeker rack"
    );

    // A hull that lists nothing takes anything of the right type (hulls move over one at a time).
    var open = BootSim(seed: 43);
    OpenMounts(open);
    var scout = Spawn(open, 1, team: 0, cls: FlightModel.ClassScout, mounts: [(0, 9u), (1, 5u)]);
    Check(
        scout.MountWeaponIds is [9u, 5u],
        "with no `accepts` a Scout takes a Mini-Gun and an Anti-Base rack",
        $"an unrestricted Scout refused them ([{string.Join(",", scout.MountWeaponIds ?? [])}])"
    );
}

// ---- 4d. A default gun the team hasn't researched stays off the ship ------------------------------
{
    var stock = BootSim(seed: 42).Content;
    var techs = stock.Techs.Select(t => t.Id).ToList();
    var bare = stock
        .Ships.Where(s =>
            s.Hardpoints.Any(h =>
                h.Kind == HardpointKind.Weapon
                && WeaponTier.DefaultLocked(stock.Weapons.FirstOrDefault(w => w.WeaponId == h.WeaponId), s, _ => false)
            )
        )
        .Select(s => s.Name);
    Check(
        bare.SequenceEqual(["Hvy Troop Transport"]),
        "only the Hvy Troop Transport has default guns to research first",
        $"hulls with locked default guns: {string.Join(", ", bare)}"
    );

    const byte Transport = 15;
    uint[] Guns(params string[] researched)
    {
        var sim = BootSim(42, ["expansion-1", "expansion-adv", "hvy-troop-transport", .. researched]);
        var s = Spawn(sim, 1, team: 0, cls: Transport);
        return s.Class == Transport ? s.MountWeaponIds ?? [] : [];
    }
    void Flies(uint[] want, string what, params string[] researched)
    {
        var got = Guns(researched);
        Check(got.SequenceEqual(want), what, $"{what}: got [{string.Join(",", got)}]");
    }
    Flies([NoWeapon, NoWeapon, NoWeapon, NoWeapon, NoWeapon], "nothing researched: it launches unarmed");
    Flies([52, 52, 52, 52, NoWeapon], "with the EMP Cannon: its guns, no missiles", "emp-cannon-1");
    Flies([53, 53, 53, 53, 54], "with it all: the better guns and the SRM EMP", "emp-cannon-1", "emp-cannon-2", "srm-emp");
}

// ---- 4e. Capital ships: heavy racks, and the Hvy Counter that only they carry ---------------------
{
    const byte frigate = 30,
        cruiser = 32;
    const uint counter = 3,
        hvyCounter = 25;
    Simulation YardSim(params string[] techs)
    {
        var sim = BootSim(88, ["shipyard-1", "shipyard-dry", "medium-class", "heavy-class", .. techs]);
        sim.World.CreateBase(0, 3, sim.World.Bases.First(b => b.Team == 0).SectorId, new Vec3(0f, 3000f, 0f));
        return sim;
    }
    Simulation.ShipSim Load(Simulation sim, byte cls, params (uint cargoId, byte count)[] cargo) =>
        Spawn(sim, 1, team: 0, cls: cls, cargo: cargo);

    var sim = YardSim();
    var stock = Load(sim, frigate);
    Check(
        stock is { ChaffAmmo: 8, ChaffWeaponId: 97, ChaffCargoId: hvyCounter } && sim.HasLoadoutRow(stock),
        "a Frigate launches with 8 Hvy Counters, and its loadout row says which chaff it is",
        $"Frigate chaff wrong (ammo {stock.ChaffAmmo}, weapon {stock.ChaffWeaponId}, cargo {stock.ChaffCargoId}, row {sim.HasLoadoutRow(stock)})"
    );
    var better = Load(YardSim("hvy-counter-2"), frigate);
    var light = Load(YardSim(), frigate, (counter, 1));
    Check(
        better.ChaffWeaponId == 98 && light is { ChaffAmmo: 8, ChaffWeaponId: 97, ChaffCargoId: hvyCounter },
        "research upgrades Hvy Counters, and plain Counters on a Frigate revert the hold to the authored one",
        $"chaff wrong (researched {better.ChaffWeaponId}, plain {light.ChaffAmmo} of {light.ChaffWeaponId})"
    );
    var both = Load(YardSim(), frigate, (counter, 1), (hvyCounter, 1));
    var scout = Load(YardSim(), FlightModel.ClassScout, (hvyCounter, 1));
    Check(
        both is { ChaffAmmo: 8, ChaffCargoId: hvyCounter } && scout is { ChaffAmmo: 8, ChaffCargoId: counter },
        "both kinds of chaff at once, or Hvy Counters on a Scout, revert the hold to the authored one",
        $"chaff hold accepted (both {both.ChaffAmmo}/{both.ChaffCargoId}, scout {scout.ChaffAmmo}/{scout.ChaffCargoId})"
    );

    // Rounds per rack, as in ac_20: one resonator is as big as the Frigate's whole rack.
    var frigateDef = sim.Content.Ships.First(s => s.ClassId == frigate);
    var cruiserDef = sim.Content.Ships.First(s => s.ClassId == cruiser);
    string rounds = string.Join(
        " ",
        new uint[] { 95, 90, 87, 92, 94, 85, 49 }
            .Select(id => sim.Content.Weapons.First(w => w.WeaponId == id))
            .Select(w => $"{frigateDef.MagazineOf(w)}/{cruiserDef.MagazineOf(w)}")
    );
    Check(
        rounds == "2/4 2/4 2/5 2/5 4/8 13/26 1/2" && stock.MissileAmmo == 2,
        "Frigate/Cruiser racks: 2/4 nukes or cruise missiles, 2/5 Hunter Killers or torpedoes, 4/8 seismics, 13/26 swarm missiles, 1/2 resonators",
        $"rounds wrong ({rounds}; a stock Frigate has {stock.MissileAmmo})"
    );
}

// ---- 4f. Spare racks: a ship nobody packed launches with its hold full of them -------------------------------
{
    string Hold(Simulation.ShipSim s) => string.Join(" ", (s.Hold ?? []).Select(h => $"{h.Kind}:{h.ItemId}x{h.Count}"));
    string Rack(byte cls, params string[] techs)
    {
        var s = Spawn(BootSim(90, techs), 1, team: 0, cls: cls);
        return $"{s.MissileAmmo} + {Hold(s)}";
    }
    string scouts = Rack(FlightModel.ClassScout),
        better = Rack(FlightModel.ClassScout, "seeker-2"),
        gunship = Rack(9, "gunship"),
        bomber = Rack(FlightModel.ClassBomber, "bomber");
    Check(
        (scouts, better, gunship, bomber)
            == ("2 + 2:3x2 2:3x2", "2 + 2:18x2 2:18x2", "8 + 2:3x8 2:3x8 2:3x8", "4 + 2:5x4 2:5x4 2:5x4"),
        "spare racks: a Scout 2 + 2 x 2 Seekers, at the tier researched, a Gunship 8 + 3 x 8, a Bomber 4 + 3 x 4 Anti-Base",
        $"racks wrong: {scouts} | {better} | {gunship} | {bomber}"
    );

    // What the pilot packed is what flies, even if that is nothing.
    var packed = Spawn(BootSim(91), 1, team: 0, cls: FlightModel.ClassScout, cargo: [(2, 1)]);
    Check(packed.Hold is not { Count: > 0 }, "a hold the pilot left empty stays empty", $"hold {Hold(packed)}");

    // The hangar lists the default rack before it is researched: the ship launches without it, and isn't refused.
    var sim = BootSim(92);
    sim.Content.Weapons.First(w => w.WeaponId == 3).RequiredTechIdx =
    [
        (ushort)sim.Content.Techs.ToList().FindIndex(t => t.Id == "seeker-3"),
    ];
    sim.EnqueueJoin(1, 0, FlightModel.ClassScout, [(2, 1)], 0, null, null, [(ItemKind.Missiles, 3u, (byte)1)]);
    sim.Step();
    var locked = sim.Ships.First(s => s.OwnerClientId == 1);
    Check(
        locked is { MissileAmmo: 0, ChaffAmmo: 0, MineAmmo: > 0 } && locked.Hold is not { Count: > 0 },
        "a spare rack nobody has researched stays on the ground, and the rest of the loadout flies",
        $"rack {locked.MissileAmmo}, chaff {locked.ChaffAmmo}, mines {locked.MineAmmo}, hold {Hold(locked)}"
    );

    // An emptied rack takes the next one out of the hold, which has to arm first.
    var scout = Spawn(sim = BootSim(93), 1, team: 0, cls: FlightModel.ClassScout);
    int launched = 0;
    for (int i = 0; i < 30 * 30; i++)
    {
        scout.HeldInput = new ShipInputState { Firing2 = true };
        sim.Step();
        launched = Math.Max(launched, 6 - scout.MissileAmmo - (scout.Hold?.Sum(h => h.Count) ?? 0));
    }
    Check(
        launched == 6,
        "a Scout fires all six by itself reloading from the hold",
        $"{launched} launched, hold {Hold(scout)}"
    );
}

// ---- 5. Per-mount cadence + the client derivation invariant -------------------------------------
// Runs the mixed-cadence script and returns the observed per-tick (tick, LastFireTick) trace plus
// the ship's final MountLastFire — reused by scenario 7's determinism check.
(List<(uint tick, uint lastFire)> trace, uint[] mountLast, float[] mounts) RunMixedCadence(ulong seed)
{
    var sim = BootSim(seed);
    OpenMounts(sim); // no stock hull mixes these two guns
    var ship = Spawn(sim, 1, team: 0, cls: FlightModel.ClassFighter, mounts: [(1, 9u), (2, NoWeapon)]);
    var trace = new List<(uint, uint)>();
    for (int i = 0; i < 44; i++)
    {
        ship.HeldInput = new ShipInputState { Firing = true };
        sim.Step();
        trace.Add((sim.Tick, ship.LastFireTick));
    }
    return (trace, (uint[])(ship.MountLastFire ?? []).Clone(), (ship.MountWeaponIds ?? []).Select(x => (float)x).ToArray());
}

{
    var sim = BootSim(seed: 5);
    var gatGun = sim.Content.Weapons.First(w => w.WeaponId == 0); // interval 4
    var miniGun = sim.Content.Weapons.First(w => w.WeaponId == 9); // interval 3

    var (trace, mountLast, _) = RunMixedCadence(seed: 5);

    // Reconstruct each barrel's fire ticks from the shared cadence rule, exactly as the server ran
    // it (both barrels eligible on the first held tick, then their own intervals).
    uint[] intervals = [gatGun.FireIntervalTicks, miniGun.FireIntervalTicks, 0u];
    var serverStamps = new uint[3];
    var shadow = new uint[3]; // the CLIENT mirror: driven ONLY by observed LastFireTick changes
    uint prevLastFire = 0;
    bool derivationHolds = true;
    foreach (var (tick, lastFire) in trace)
    {
        // Server-side expectation, replayed per tick (fire held every tick).
        for (int b = 0; b < 2; b++)
            if (FireCadence.MountFires(tick, serverStamps[b], intervals[b]))
                serverStamps[b] = tick;
        // Client derivation: only fire EVENTS are visible (LastFireTick changed).
        if (lastFire != prevLastFire)
        {
            prevLastFire = lastFire;
            for (int b = 0; b < 2; b++)
                if (FireCadence.MountFires(lastFire, shadow[b], intervals[b]))
                    shadow[b] = lastFire;
        }
        derivationHolds &= shadow[0] == serverStamps[0] && shadow[1] == serverStamps[1];
    }

    Check(
        mountLast.Length >= 2 && mountLast[0] == serverStamps[0] && mountLast[1] == serverStamps[1],
        $"per-mount cadence: gat(interval {intervals[0]}) and mini-gun(interval {intervals[1]}) fire independently (stamps {mountLast[0]}/{mountLast[1]})",
        $"per-mount stamps wrong: sim [{string.Join(",", mountLast)}], expected [{serverStamps[0]},{serverStamps[1]}]"
    );
    Check(
        derivationHolds && shadow[0] == mountLast[0] && shadow[1] == mountLast[1],
        "FireCadence shadow replay over the observed LastFireTick sequence reconstructs WHICH mounts fired (the remote-render derivation invariant)",
        $"derivation diverged (shadow [{shadow[0]},{shadow[1]}], sim [{string.Join(",", mountLast)}])"
    );
    // Mount order is [hp0 gat, hp1 mini-gun, hp3 gat (front-center), hp2 empty belly]. The front-center
    // gat (slot 2) shares the nose gat's interval, so it stamps identically; the emptied belly (slot 3)
    // never stamps — barrel indices are preserved for the spread seed.
    Check(
        mountLast.Length >= 4 && mountLast[2] == serverStamps[0] && mountLast[3] == 0,
        "front-center gat (slot 2) fires with the nose gat; emptied belly mount (slot 3) never stamps",
        $"barrel stamps wrong (front-center {(mountLast.Length >= 3 ? mountLast[2] : 0)}, empty slot {(mountLast.Length >= 4 ? mountLast[3] : 0)})"
    );
}

// ---- 6. Emptied mount: no ammo, no lock, no launch; loadout table contents ----------------------
{
    var sim = BootSim(seed: 6);
    var ship = Spawn(sim, 1, team: 0, cls: FlightModel.ClassFighter, mounts: [(2, NoWeapon)]);
    var target = Spawn(sim, 2, team: 1, cls: FlightModel.ClassScout);
    target.Hold = null; // its spare racks would put it in the table
    target.State.Pos = ship.State.Pos + new Vec3(0f, 0f, 300f); // dead ahead, well inside LockRange

    for (int i = 0; i < 40; i++)
    {
        ship.HeldInput = new ShipInputState { LockTargetId = target.ShipId, Firing2 = true };
        sim.Step();
    }
    Check(
        ship.MissileAmmo == 0 && !ship.Locked && ship.Lock == 0f && sim.Missiles.Count == 0,
        "all-gun fighter: zero missile ammo, lock never engages, nothing launches",
        $"missile state leaked (ammo {ship.MissileAmmo}, locked {ship.Locked}, lock {ship.Lock}, missiles {sim.Missiles.Count})"
    );

    // MsgShipLoadout table: exactly the override ship rides it (authored ships are omitted).
    byte[] frame = Protocol.BuildShipLoadouts(sim);
    Check(
        frame[0] == Protocol.MsgShipLoadout && frame[1] == 1 && BitConverter.ToUInt64(frame, 2) == ship.ShipId,
        "loadout table carries exactly the override ship (authored ships omitted)",
        $"loadout table wrong (type {frame[0]}, count {frame[1]})"
    );
    int o = 10; // [type][count][u64 shipId] -> nSlots at 10
    Check(
        frame[o] == 4
            && BitConverter.ToUInt32(frame, o + 1) == 0u
            && BitConverter.ToUInt32(frame, o + 5) == 0u
            && BitConverter.ToUInt32(frame, o + 9) == 0u
            && BitConverter.ToUInt32(frame, o + 13) == NoWeapon,
        "loadout record streams the effective per-barrel ids [gat, gat, gat, empty]",
        "loadout record ids wrong"
    );
}

// ---- 7. Determinism: the mixed-cadence script twice ---------------------------------------------
{
    var (t1, m1, ids1) = RunMixedCadence(seed: 7);
    var (t2, m2, ids2) = RunMixedCadence(seed: 7);
    Check(
        t1.SequenceEqual(t2) && m1.SequenceEqual(m2) && ids1.SequenceEqual(ids2),
        "same script from two fresh sims -> bit-identical fire sequences and mount state",
        "determinism broke: two identical runs diverged"
    );
}

// ---- 10. Fuel cargo: hull gate + payload accounting ---------------------------------------------
// Fuel pods (cargo-id 5) have no dispenser WeaponDef — ResolveLoadout accepts them through the
// _fuelPerCharge path, but ONLY on a hull that models fuel (MaxFuel > 0). The interceptor
// (cls 3, payload 12, 2×mini-gun mass 2 mounted) is the fuel hull; the bomber is the reject case.
{
    const byte ClassInterceptor = 3;
    const uint FuelPod = 5;
    var sim = BootSim(seed: 10, "bomber");

    // (a) accepted on the interceptor: the requested hold replaces the authored one (1 counter +
    // 3 pods + 2 ammo packs), so the reserve is exactly the request and the decoys are gone.
    var a = Spawn(sim, 1, team: 0, cls: ClassInterceptor, cargo: [(FuelPod, 4)]);
    Check(
        a.FuelPodAmmo == 4 && a.ChaffAmmo == 0,
        "fuel cargo accepted on the fuel-modeled interceptor (requested hold, not authored)",
        $"fuel cargo wrong (pods {a.FuelPodAmmo}, chaff {a.ChaffAmmo})"
    );

    // (b) whole-request reject on the fuel-less bomber: authored hold seeded instead, zero pods.
    var control = Spawn(sim, 9, team: 1, cls: FlightModel.ClassBomber);
    var b = Spawn(sim, 2, team: 0, cls: FlightModel.ClassBomber, cargo: [(FuelPod, 1)]);
    Check(
        b.FuelPodAmmo == 0
            && b.Pools.AmmoPacks == control.Pools.AmmoPacks
            && b.ChaffAmmo == control.ChaffAmmo
            && b.Pools.AmmoPacks > 0,
        "fuel cargo on the fuel-less bomber rejects the whole request (authored hold back, no pods)",
        $"bomber fuel reject wrong (pods {b.FuelPodAmmo}, ammo packs {b.Pools.AmmoPacks}/{control.Pools.AmmoPacks}, chaff {b.ChaffAmmo}/{control.ChaffAmmo})"
    );

    // (c) payload boundary: guns 2 + 11 pods = 13 > 12 rejects (authored hold back: 1 counter +
    // 3 pods + 2 ammo packs); guns 2 + 10 pods = 12 fits exactly and is accepted.
    var c = Spawn(sim, 3, team: 1, cls: ClassInterceptor, cargo: [(FuelPod, 11)]);
    Check(
        c.FuelPodAmmo == 3 && c.ChaffAmmo > 0,
        "over-payload pod hold rejects to the authored interceptor hold (1 counter + 3 pods)",
        $"pod overflow reject wrong (pods {c.FuelPodAmmo}, chaff {c.ChaffAmmo})"
    );
    var d = Spawn(sim, 4, team: 0, cls: ClassInterceptor, cargo: [(FuelPod, 10)]);
    Check(
        d.FuelPodAmmo == 10 && d.ChaffAmmo == 0,
        "a 10-pod hold fits the interceptor exactly (12/12) — accepted",
        $"pod at-capacity accept wrong (pods {d.FuelPodAmmo}, chaff {d.ChaffAmmo})"
    );
}

Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILURE(S)");
return failures == 0 ? 0 : 1;
