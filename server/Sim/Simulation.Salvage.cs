using System;
using System.Collections.Generic;
using SimServer.Content;
using StellarAllegiance.Shared;

namespace SimServer.Sim;

// Wreck salvage (Allegiance's treasure loop). A destroyed combat hull scatters what it still
// carried — every mounted gun, the remaining missile magazine, each stowed missile stack, each
// cargo kind — as physical items that drift on the wreck's velocity, bounce off asteroids, bases
// and build shells while they move, and are collected by any player-flown hull that can EQUIP them
// (a free mount + payload room, the same rack, a dispenser/tank) or, failing that, has a free slot
// in its cargo hold (ShipClassDef.CargoCapacity) to carry them inert. Only a hull that can neither
// use nor hold an item makes it ricochet.
//
// The whole loop is SERVER-AUTHORITATIVE: the client never simulates an item (it renders the rows
// the hub streams). Items never dock, never damage anything, never touch a ship's state, and never
// collide with each other — they are pure passengers of the world's static geometry.
//
// Determinism: `_rng` draws are part of the replay contract (SIM_RNG_SEED / the ctor's rngSeed).
// DropSalvage rolls in ONE fixed order and only for candidates that actually exist — a skipped
// candidate must never consume a draw, or two runs of the same script diverge. StepSalvage walks
// `_salvage` in list order with a removal-safe index loop for the same reason.
public sealed partial class Simulation
{
    // Item flavours (the wire `kind` byte in protocol 39). Kind decides what ItemId names and what
    // Count means, so every consumer switches on exactly these three.
    public const byte SalvageKindPart = 0; // a mounted gun: ItemId = its WeaponDef id, Count 0
    public const byte SalvageKindCargo = 1; // a dispenser/fuel pack: ItemId = CargoItemDef id, Count = charges
    public const byte SalvageKindMissiles = 2; // loose rounds: ItemId = the RACK's WeaponDef id, Count = rounds

    // Gone reasons (mirrored on the wire in phase 3). 2 is the only one that carries a picker.
    public const byte SalvageGoneExpired = 0;
    public const byte SalvageGoneCleanup = 1;
    public const byte SalvageGonePickedUp = 2;

    // One dropped item. A plain (pos, vel) mover — no flight model, no rotation, no mass: it
    // integrates, drags toward rest, and resolves against static geometry through the SHARED
    // Collide body kernels (the same float ops a ship bounces with).
    public sealed class SalvageSim
    {
        public ulong Id; // from _nextShipId — unique across ships/missiles/chaff/probes/salvage
        public uint SectorId;
        public Vec3 Pos;
        public Vec3 Vel;
        public byte Kind; // SalvageKind* above
        public uint ItemId; // WeaponDef id (Part/Missiles) or CargoItemDef id (Cargo)
        public byte Count; // charges (Cargo) / rounds (Missiles); 0 for a Part
        public byte Team; // the WRECK's team — HUD tint only, never a pickup gate (both teams loot)
        public uint ExpireAtTick;
        public bool AtRest; // parked: stops integrating, still collectable (a ship can drive into it)
        public uint SpawnTick; // drop tick — the sector cap expires the OLDEST item first
    }

    // Live items (appended by DropSalvage, stepped in StepSalvage). Exposed for the hub's per-sector
    // MsgSalvage stream (phase 3) and the console suite.
    private readonly List<SalvageSim> _salvage = new();
    public IReadOnlyList<SalvageSim> Salvage => _salvage;

    // (ship, item) pairs already told "can't carry this". A rejected item ricochets and may touch
    // the same hull again next tick; without this the pilot's chat would fill with one line per
    // tick of contact. Entries are pruned when the item goes and cleared at match teardown.
    private readonly HashSet<(ulong ship, ulong item)> _salvageRejectNotified = new();

    // ---- Ctor-resolved tuning + indexes (assigned in the Simulation ctor) ----

    // world.yaml `salvage:` block. Held by REFERENCE, not copied field-by-field: a console suite
    // mutates content.World.Salvage before constructing the sim, and the boot-time projection is
    // the only writer afterwards.
    private readonly WorldSalvageTuning _salvageCfg;
    private readonly uint _salvageLifetimeTicks;
    private readonly float _salvageDragPerTick; // DragPerSecond ^ Dt — applied once per tick

    // The first probe, mine and chaff line in catalog order — what a ship without a loadout row is taken to carry.
    // Each kind comes in several lines, so a ship remembers its own (ShipSim.ProbeCargoId / MineCargoId /
    // ChaffCargoId): its weapon id can't say, because tiers 2/3 author no cargo-id.
    private uint _firstProbeCargoId;
    private uint _firstMineCargoId;
    private uint _firstChaffCargoId;

    // The single fuel cargo id (the one _fuelPerCharge key), or 0 when the content set has none.
    private readonly uint _fuelCargoId;

    // Cargo display names for the pilot notices (the other cargo facts already have ctor maps).
    private readonly Dictionary<uint, string> _cargoNameById = new();

    // Build the salvage-only content indexes. Runs in the ctor AFTER the dispenser/cargo loops that
    // populate _dispenserByCargo / _fuelPerCharge. Iterates content.Weapons (an ordered list) rather
    // than the dictionary so the chosen id per kind never depends on hash order.
    private uint InitSalvageIndexes(ContentSet content)
    {
        foreach (var w in content.Weapons)
        {
            if (w.CargoId == 0)
                continue;
            if (w.Kind == WeaponKind.Chaff && _firstChaffCargoId == 0)
                _firstChaffCargoId = w.CargoId;
            else if (w.Kind == WeaponKind.Mine && _firstMineCargoId == 0)
                _firstMineCargoId = w.CargoId;
            else if (w.Kind == WeaponKind.Probe && _firstProbeCargoId == 0)
                _firstProbeCargoId = w.CargoId;
        }
        foreach (var c in content.CargoItems)
            _cargoNameById[c.CargoId] = c.Name;
        foreach (var (cargoId, _) in _fuelPerCharge)
            return cargoId; // exactly one fuel line today; the first is THE fuel cargo
        return 0;
    }

    // ---- Drop -------------------------------------------------------------

    // Scatter a dead combat hull's remaining loadout. Called from ResolveDeath after ScoreDeath and
    // BEFORE the kind dispatch, so the escape pod (built from the same wreck) inherits nothing.
    //
    // ROLL ORDER IS THE REPLAY CONTRACT: barrels in ClassMuzzles order, then the missile magazine,
    // then each hold slot, then chaff/mine/probe, then fuel, then ammo packs (appended LAST by the
    // equipment PR so every pre-existing draw keeps its position). Each candidate is fully qualified
    // (exists, non-empty, right kind) BEFORE its roll, so a hull with no rack consumes no draw.
    private void DropSalvage(ShipSim dead, uint tick)
    {
        bool Roll() => _rng.NextDouble() < _salvageCfg.DropChance;

        // Guns: every EFFECTIVE Bolt-kind barrel. A rack is never dropped as a part (its rounds are),
        // and an emptied/unknown mount is not a candidate at all.
        var muzzles = dead.Class < ClassMuzzles.Length ? ClassMuzzles[dead.Class] : Array.Empty<Muzzle>();
        for (int b = 0; b < muzzles.Length; b++)
        {
            uint wid = WeaponIdAt(dead, b);
            if (wid == HardpointDef.NoWeapon || !WeaponDefs.TryGetValue(wid, out var w) || !w.Kind.IsGun())
                continue;
            if (Roll())
                SpawnSalvage(dead, tick, SalvageKindPart, wid, 0);
        }

        // The magazine: ONE item for the whole remaining pool. MissileAmmo is a single pool tied to
        // the FIRST effective rack, so a hull with two racks still drops exactly one stack.
        if (MissileMountFor(dead) is { } rack && dead.MissileAmmo > 0 && Roll())
            SpawnSalvage(dead, tick, SalvageKindMissiles, rack.w.WeaponId, dead.MissileAmmo);

        // The hold (salvage collected inert earlier this sortie) re-drops exactly as it came aboard:
        // a stowed gun is a Part item again (Count 0 on the wire), a stack keeps its count.
        if (dead.Hold is { } hold)
            for (int i = 0; i < hold.Count; i++)
            {
                var (kind, itemId, count) = hold[i];
                if ((kind == SalvageKindPart || count > 0) && Roll())
                    SpawnSalvage(dead, tick, kind, itemId, kind == SalvageKindPart ? (byte)0 : count);
            }

        DropCargo(dead.ChaffAmmo, dead.ChaffCargoId);
        DropCargo(dead.MineAmmo, dead.MineCargoId);
        DropCargo(dead.ProbeAmmo, dead.ProbeCargoId);
        if (dead.FuelPodAmmo > 0 && _fuelCargoId != 0 && Roll())
            SpawnSalvage(dead, tick, SalvageKindCargo, _fuelCargoId, dead.FuelPodAmmo);
        // The ammo-pack charges still in the hold (a pack already loading was spent; the magazine
        // itself never drops — Allegiance scatters cargo, not a ship's loaded rounds).
        if (dead.Pools.AmmoPacks > 0 && _ammoPackItem is { } ammoPack && Roll())
            SpawnSalvage(dead, tick, SalvageKindCargo, ammoPack.CargoId, dead.Pools.AmmoPacks);

        void DropCargo(byte ammo, uint cargoId)
        {
            if (ammo == 0 || cargoId == 0)
                return;
            if (Roll())
                SpawnSalvage(dead, tick, SalvageKindCargo, cargoId, ammo);
        }
    }

    // Place ONE item at the wreck, flung along a random unit vector at the authored eject speed ±
    // jitter (added to the wreck's own velocity, so a fast kill throws its loot downrange). The
    // direction/jitter draws happen HERE — after the roll passed — so a declined candidate leaves
    // the RNG stream untouched.
    private void SpawnSalvage(ShipSim dead, uint tick, byte kind, uint itemId, byte count)
    {
        EnforceSalvageSectorCap(dead.SectorId);
        Vec3 dir = RandomUnitVec();
        float speed = _salvageCfg.EjectSpeed + (float)(_rng.NextDouble() * 2.0 - 1.0) * _salvageCfg.EjectSpeedJitter;
        _salvage.Add(
            new SalvageSim
            {
                Id = _nextShipId++,
                SectorId = dead.SectorId,
                Pos = dead.State.Pos,
                Vel = dead.State.Vel + dir * speed,
                Kind = kind,
                ItemId = itemId,
                Count = count,
                Team = dead.Team,
                ExpireAtTick = tick + _salvageLifetimeTicks,
                SpawnTick = tick,
                AtRest = false,
            }
        );
        Events.SalvageChangedSectors.Add(dead.SectorId);
        Log.SalvageDropped(_log, dead.ShipId, dead.SectorId, kind, itemId, count);
    }

    // Keep a sector at or under MaxItemsPerSector by expiring its OLDEST item (lowest SpawnTick,
    // ties broken by lowest Id — a stable rule both peers could reproduce) before a new one lands.
    // A massacre in one sector must not flood the per-sector frame, whose count is a u8.
    private void EnforceSalvageSectorCap(uint sector)
    {
        int cap = _salvageCfg.MaxItemsPerSector;
        if (cap <= 0)
            return;
        int count = 0;
        int oldest = -1;
        for (int i = 0; i < _salvage.Count; i++)
        {
            var it = _salvage[i];
            if (it.SectorId != sector)
                continue;
            count++;
            if (oldest < 0)
            {
                oldest = i;
                continue;
            }
            var o = _salvage[oldest];
            if (it.SpawnTick < o.SpawnTick || (it.SpawnTick == o.SpawnTick && it.Id < o.Id))
                oldest = i;
        }
        if (count < cap || oldest < 0)
            return;
        Log.SalvageSectorCap(_log, sector, _salvage[oldest].Id, cap);
        RemoveSalvageAt(oldest, SalvageGoneExpired, 0);
    }

    // ---- Step -------------------------------------------------------------

    // One tick of item physics: expire, integrate + drag toward rest, bounce off static geometry
    // while moving, then resolve ship contact (pickup or ricochet) EVERY tick — a parked item must
    // still be collectable by a ship that drives into it. Called right after StepProbes, before
    // Pass C; items dropped later this tick (ResolveDeath) first move next tick, the same contract
    // a missile launched in Pass A lives by.
    private void StepSalvage(uint tick)
    {
        if (_salvage.Count == 0)
            return;
        float dt = FlightModel.Dt;
        float restSq = _salvageCfg.RestSpeed * _salvageCfg.RestSpeed;

        for (int i = 0; i < _salvage.Count; i++)
        {
            var it = _salvage[i];

            if (tick >= it.ExpireAtTick)
            {
                RemoveSalvageAt(i, SalvageGoneExpired, 0);
                i--;
                continue;
            }

            if (!it.AtRest)
            {
                it.Pos += it.Vel * dt;
                it.Vel *= _salvageDragPerTick;
                if (it.Vel.LengthSquared() < restSq)
                {
                    it.Vel = default;
                    it.AtRest = true;
                }
                Events.SalvageChangedSectors.Add(it.SectorId);
                BounceSalvageOffStatics(it, tick);
            }

            if (ResolveSalvageShipContact(it, out ulong byShipId))
            {
                RemoveSalvageAt(i, SalvageGonePickedUp, byShipId);
                i--;
            }
        }
    }

    // Asteroids, bases and constructor build shells — every solid the world owns in this item's
    // sector. Deliberately NOT a ResolveStatics call: that kernel carves out own-base dock faces,
    // and an item must never dock (a station is solid to loot, doors included). Ships are handled
    // separately because they can consume the item.
    private void BounceSalvageOffStatics(SalvageSim it, uint tick)
    {
        float r = _salvageCfg.ItemRadius;
        float restitution = _salvageCfg.Restitution;

        // Asteroids: the same 27-cell grid walk + bounding reject + hull-or-sphere split
        // ResolveAsteroidCollisions does for a ship, with the item's radius in place of ShipRadius.
        var grid = World.RockGrid(it.SectorId);
        int cx = World.CellOf(it.Pos.X),
            cy = World.CellOf(it.Pos.Y),
            cz = World.CellOf(it.Pos.Z);
        for (int gx = cx - 1; gx <= cx + 1; gx++)
        for (int gy = cy - 1; gy <= cy + 1; gy++)
        for (int gz = cz - 1; gz <= cz + 1; gz++)
        {
            if (!grid.TryGetValue((gx, gy, gz), out var cell))
                continue;
            foreach (var a in cell)
            {
                Vec3 d = it.Pos - a.Pos;
                float bound = a.Radius + r;
                if (d.LengthSquared() >= bound * bound)
                    continue;
                if (World.RockBodies.TryGetValue(a.Id, out var body))
                {
                    Quat rot = Collide.RockRotationAt(body.Rot, body.SpinAxis, body.SpinSpeed, tick * FlightModel.Dt);
                    if (Collide.SphereVsHull(it.Pos, r, body.Hull, a.Pos, rot, body.Scale, out Vec3 n, out float pen))
                        Collide.BounceBody(ref it.Pos, ref it.Vel, n, pen, restitution, out _);
                }
                else
                    Collide.ResolveStaticSphereBody(
                        ref it.Pos,
                        ref it.Vel,
                        r,
                        a.Pos,
                        World.RockCurrentRadius(a.Id) * World.AsteroidCollisionScale,
                        restitution,
                        out _
                    );
            }
        }

        // Bases: EVERY base in the sector regardless of team. An item has no dock predicate — your
        // own station is as solid to loot as the enemy's.
        foreach (var b in World.Bases)
        {
            if (b.SectorId != it.SectorId)
                continue;
            if (World.BaseHullOf(b.BaseTypeId) is not null)
            {
                if (Collide.SphereVsBody(it.Pos, r, BaseBody(b), out Vec3 n, out float pen))
                    Collide.BounceBody(ref it.Pos, ref it.Vel, n, pen, restitution, out _);
            }
            else
                Collide.ResolveStaticSphereBody(
                    ref it.Pos,
                    ref it.Vel,
                    r,
                    b.Pos,
                    World.BaseRadiusOf(b.BaseTypeId),
                    restitution,
                    out _
                );
        }

        // Constructor build shells: the solid, growing sphere a base rises inside (the same barrier
        // ResolveBuildSphereCollisions puts in front of ships). No builder carve-out here — an item
        // is never the thing raising the base.
        for (int i = 0; i < _constructors.Count; i++)
        {
            var c = _constructors[i];
            float shell = ConstructorBuildSphereRadius(c);
            if (shell <= 0f)
                continue;
            if (World.RockById(c.TargetRockId) is World.Rock rock && rock.SectorId == it.SectorId)
                Collide.ResolveStaticSphereBody(ref it.Pos, ref it.Vel, r, rock.Pos, shell, restitution, out _);
        }
    }

    // Ship contact for one item. Returns true when a ship COLLECTED it (the caller removes it and
    // emits gone reason 2); a ship that can't carry it gets a ricochet and one chat line instead.
    // Ships are read-only here — an item never pushes, damages or stamps a hull.
    private bool ResolveSalvageShipContact(SalvageSim it, out ulong byShipId)
    {
        byShipId = 0;
        if (!_shipGrid.TryGetValue(it.SectorId, out var grid))
            return false;

        float pickR = _salvageCfg.PickupRadius;
        // The grid is rebuilt before Pass A moved the ships, so cells are one tick stale — harmless
        // at 160 u cells against a 3 u contact sphere. The contact test itself reads live state.
        int x0 = World.CellOf(it.Pos.X - pickR),
            x1 = World.CellOf(it.Pos.X + pickR);
        int y0 = World.CellOf(it.Pos.Y - pickR),
            y1 = World.CellOf(it.Pos.Y + pickR);
        int z0 = World.CellOf(it.Pos.Z - pickR),
            z1 = World.CellOf(it.Pos.Z + pickR);
        for (int cx = x0; cx <= x1; cx++)
        for (int cy = y0; cy <= y1; cy++)
        for (int cz = z0; cz <= z1; cz++)
        {
            if (!grid.TryGetValue((cx, cy, cz), out var shipsInCell))
                continue;
            foreach (var s in shipsInCell)
            {
                if (!s.Alive)
                    continue;

                // Ship hulls are stored ALREADY world-scaled (Collide.ShipShipContact passes 1f), so
                // the item's contact sphere resolves against the real silhouette at unit scale.
                var hb = World.ShipHull(s.Class, s.IsPod);
                Vec3 n;
                float pen;
                if (hb is { } body)
                {
                    if (!Collide.SphereVsHull(it.Pos, pickR, body.Hull, s.State.Pos, s.State.Rot, 1f, out n, out pen))
                        continue;
                }
                else
                {
                    // Hull-less fallback: the legacy sphere overlap, shaped like ShipShipContact's.
                    Vec3 d = it.Pos - s.State.Pos;
                    float dist2 = d.LengthSquared();
                    float minD = pickR + World.ShipRadius;
                    if (dist2 >= minD * minD)
                        continue;
                    float dist = MathF.Sqrt(dist2);
                    n = dist > 1e-4f ? d * (1f / dist) : new Vec3(0f, 1f, 0f);
                    pen = minD - dist;
                }

                if (TryAcceptSalvage(s, it))
                {
                    byShipId = s.ShipId;
                    return true;
                }

                // Ricochet off a hull that can't take it. The bounce is resolved in the SHIP's frame
                // (relative velocity in, ship velocity added back out) so a fast hull flicks the item
                // away instead of the item's own speed deciding everything.
                Vec3 rel = it.Vel - s.State.Vel;
                Collide.BounceBody(ref it.Pos, ref rel, n, pen, _salvageCfg.Restitution, out _);
                it.Vel = s.State.Vel + rel;
                it.AtRest = false;
                Events.SalvageChangedSectors.Add(it.SectorId);
            }
        }
        return false;
    }

    // Drop one item out of the world: record the gone frame, flag its sector, and forget any
    // "can't carry" notices keyed on it (the pairs would otherwise leak for the match's life).
    private void RemoveSalvageAt(int index, byte reason, ulong byShipId)
    {
        var it = _salvage[index];
        _salvage.RemoveAt(index);
        Events.SalvageGone.Add((it.Id, reason, it.SectorId, it.Pos, byShipId));
        Events.SalvageChangedSectors.Add(it.SectorId);
        if (_salvageRejectNotified.Count > 0)
            _salvageRejectNotified.RemoveWhere(k => k.item == it.Id);
    }

    // Match teardown (ReturnToLobby): emit reason 1 for every live item so clients drop them even if
    // no further frame arrives, then clear. Salvage is sortie-scale litter — it never survives a match.
    private void ClearSalvage()
    {
        for (int i = 0; i < _salvage.Count; i++)
        {
            var it = _salvage[i];
            Events.SalvageGone.Add((it.Id, SalvageGoneCleanup, it.SectorId, it.Pos, 0));
            Events.SalvageChangedSectors.Add(it.SectorId);
        }
        _salvage.Clear();
        _salvageRejectNotified.Clear();
    }

    // ---- Pickup -----------------------------------------------------------

    // Can this ship take this item, and if so, take it. THE pickup authority. Two tiers, in order:
    //   1. EQUIP — the item goes where the spawn path would have seeded it (a free compatible mount,
    //      the magazine, the dispenser/tank hold), payload budget enforced exactly as ResolveLoadout.
    //   2. HOLD — anything the equip tier refused is carried INERT in a cargo slot when the hull has
    //      one free (ShipClassDef.CargoCapacity). Hold contents cost no payload and do nothing.
    // Only when BOTH fail does the item ricochet, and the pilot is told once why. Returns true only
    // when the item was consumed.
    private bool TryAcceptSalvage(ShipSim s, SalvageSim it)
    {
        // Only a player-flown hull loots. Pods and PIG/drone hulls (miners, constructors, AI combat
        // ships) bounce it off silently — there is no pilot to tell, and no hangar behind them.
        if (s.OwnerClientId < 0 || s.IsPod || s.IsPig)
            return false;
        if (!ShipDefs.TryGetValue(s.Class, out var def))
            return false;

        string? reason;
        bool took = it.Kind switch
        {
            SalvageKindPart => EquipSalvagePart(s, def, it, out reason),
            SalvageKindMissiles => EquipSalvageMissiles(s, it, out reason),
            SalvageKindCargo => EquipSalvageCargo(s, def, it, out reason),
            _ => Refuse(out reason),
        };
        if (!took && reason is not null)
            took = StowSalvage(s, def, it, reason);
        if (took)
            Log.SalvagePickedUp(_log, s.ShipId, it.Id, it.Kind, it.ItemId, it.Count);
        return took;

        static bool Refuse(out string? reason)
        {
            reason = null; // an unknown kind/def: the wreck can't have carried it — silent no-op
            return false;
        }
    }

    // Kind 0 — a loose gun fits the FIRST empty, type-compatible weapon barrel. No tech gate (you
    // salvaged it, you fly it) and no swapping: a full hull sends it to the hold tier instead.
    private bool EquipSalvagePart(ShipSim s, ShipClassDef def, SalvageSim it, out string? reason)
    {
        reason = null;
        if (!WeaponDefs.TryGetValue(it.ItemId, out var w))
            return false; // unknown def: silent no-op (reason null ⇒ no hold, no notice)

        // Barrel index = the count of Weapon hardpoints ahead of it, exactly how BuildMuzzles
        // numbers ClassMuzzles (and therefore how WeaponIdAt/MountWeaponIds index).
        int barrel = -1;
        int b = 0;
        foreach (var h in def.Hardpoints)
        {
            if (h.Kind != HardpointKind.Weapon)
                continue;
            if (WeaponIdAt(s, b) == HardpointDef.NoWeapon && h.Takes(w))
            {
                barrel = b;
                break;
            }
            b++;
        }
        if (barrel < 0)
        {
            reason = "no free mount";
            return false;
        }
        if (PayloadUsed(s) + w.Mass > def.PayloadCapacity)
        {
            reason = "payload full";
            return false;
        }

        // Materialize the effective mount array before writing into it: a ship flying the authored
        // loadout carries no override row, and a salvaged gun is exactly what makes one necessary.
        s.MountWeaponIds ??= EffectiveMountIds(s);
        s.MountWeaponIds[barrel] = w.WeaponId;
        RefreshMinAmmoPerShot(s); // a new gun may be the magazine's cheapest — the pack trigger follows it
        Events.LoadoutsChanged = true;
        Events.PilotNotices.Add((s.OwnerClientId, $"Salvaged: {w.Name}"));
        return true;
    }

    // Kind 2 — loose rounds. They are FIREABLE only out of the same rack that dropped them (tier
    // included), because MissileAmmo is one pool tied to the ship's first effective rack. Any other
    // rack — or no rack at all — hands them to the hold tier as an inert stack.
    private bool EquipSalvageMissiles(ShipSim s, SalvageSim it, out string? reason)
    {
        reason = null;
        if (!WeaponDefs.ContainsKey(it.ItemId))
            return false;
        if (MissileMountFor(s) is not { } rack)
        {
            reason = "no missile rack";
            return false;
        }
        if (rack.w.WeaponId != it.ItemId)
        {
            reason = "wrong rack";
            return false;
        }

        // Same rack: the rounds join the magazine. No payload cost — a magazine's mass is already
        // covered by the rack's own Mass, exactly as at spawn.
        s.MissileAmmo = (byte)Math.Min(255, s.MissileAmmo + it.Count);
        Events.PilotNotices.Add((s.OwnerClientId, $"Salvaged: {SalvageName(it)} ×{it.Count}"));
        return true;
    }

    // Kind 1 — a dispenser, fuel or ammo pack. The effect mirrors SeedDispenserAmmo so a salvaged pack
    // behaves identically to one loaded in the hangar: charges accumulate, the kind's dispenser
    // weapon id is set only if the hull had none, and the tier is the team's researched successor.
    private bool EquipSalvageCargo(ShipSim s, ShipClassDef def, SalvageSim it, out string? reason)
    {
        reason = null;
        uint cargoId = it.ItemId;
        float packCost = PackMass(cargoId, it.Count); // whole packs — the hold stocks packs, not charges

        if (_fuelPerCharge.TryGetValue(cargoId, out float perCharge))
        {
            // A fuel pod on a hull with no tank is dead cargo — the same rule ResolveLoadout enforces.
            if (s.Stats.MaxFuel <= 0f)
            {
                reason = "no fuel tank";
                return false;
            }
            if (PayloadUsed(s) + packCost > def.PayloadCapacity)
            {
                reason = "payload full";
                return false;
            }
            s.FuelPodAmmo = (byte)Math.Min(255, s.FuelPodAmmo + it.Count);
            if (s.FuelPodFuelPerCharge <= 0f)
            {
                // First pods aboard: adopt this line's yield + load time (cached on the ship so
                // Pass A stays a dictionary-free hot loop, exactly like the spawn seed).
                s.FuelPodFuelPerCharge = perCharge;
                s.FuelPodReloadTicks = _cargoReloadTicks.TryGetValue(cargoId, out uint rt) ? rt : 0u;
            }
            Events.PilotNotices.Add((s.OwnerClientId, $"Salvaged: {SalvageName(it)} ×{it.Count}"));
            return true;
        }

        if (_ammoCargoIds.Contains(cargoId))
        {
            // Ammo packs need a magazine to load into — the same rule ResolveLoadout enforces. The
            // charges join the pool's reserve and the resource rule loads them when the magazine runs
            // below a shot (THE ammo line's per-charge refill + load time, like the hangar's packs).
            if (def.MaxAmmo == 0)
            {
                reason = "no ammo bay";
                return false;
            }
            if (PayloadUsed(s) + packCost > def.PayloadCapacity)
            {
                reason = "payload full";
                return false;
            }
            s.Pools.AmmoPacks = (byte)Math.Min(255, s.Pools.AmmoPacks + it.Count);
            Events.PilotNotices.Add((s.OwnerClientId, $"Salvaged: {SalvageName(it)} ×{it.Count}"));
            return true;
        }

        if (!_dispenserByCargo.TryGetValue(cargoId, out var w))
        {
            // Not dispenser, fuel or ammo cargo: nothing on this hull consumes it, but it is still a
            // real authored item — the hold can carry it.
            reason = _cargoNameById.ContainsKey(cargoId) ? "nothing uses it" : null;
            return false;
        }
        if (!def.TakesDispenser(w))
        {
            reason = "doesn't fit this ship";
            return false;
        }
        // One probe bay, one mine bay and one chaff dispenser: another line's packs wait in the hold until the ones aboard are spent.
        if (w.Kind == WeaponKind.Probe && s.ProbeAmmo > 0 && s.ProbeCargoId != cargoId)
        {
            reason = "probe bay in use";
            return false;
        }
        if (w.Kind == WeaponKind.Mine && s.MineAmmo > 0 && s.MineCargoId != cargoId)
        {
            reason = "mine bay in use";
            return false;
        }
        if (w.Kind == WeaponKind.Chaff && s.ChaffAmmo > 0 && s.ChaffCargoId != cargoId)
        {
            reason = "chaff bay in use";
            return false;
        }
        if (PayloadUsed(s) + packCost > def.PayloadCapacity)
        {
            reason = "payload full";
            return false;
        }

        World.TeamStates.TryGetValue(s.Team, out var teamState);
        uint upgraded = MigrateWeaponTier(teamState, w.WeaponId);
        if (upgraded != w.WeaponId && WeaponDefs.TryGetValue(upgraded, out var uw))
            w = uw;

        if (w.Kind == WeaponKind.Chaff)
        {
            s.ChaffAmmo = (byte)Math.Min(255, s.ChaffAmmo + it.Count);
            if (s.ChaffCargoId != cargoId)
            {
                s.ChaffWeaponId = w.WeaponId;
                s.ChaffCargoId = cargoId;
                Events.LoadoutsChanged = true;
            }
        }
        else if (w.Kind == WeaponKind.Mine)
        {
            s.MineAmmo = (byte)Math.Min(255, s.MineAmmo + it.Count);
            if (s.MineCargoId != cargoId)
            {
                s.MineWeaponId = w.WeaponId;
                s.MineCargoId = cargoId;
                Events.LoadoutsChanged = true;
            }
        }
        else if (w.Kind == WeaponKind.Probe)
        {
            s.ProbeAmmo = (byte)Math.Min(255, s.ProbeAmmo + it.Count);
            if (s.ProbeCargoId != cargoId) // an empty bay takes whichever line comes aboard
            {
                s.ProbeWeaponId = w.WeaponId;
                s.ProbeCargoId = cargoId;
                Events.LoadoutsChanged = true; // the loadout row names the line for the owner's HUD
            }
        }
        else
        {
            reason = "nothing uses it";
            return false;
        }

        Events.PilotNotices.Add((s.OwnerClientId, $"Salvaged: {SalvageName(it)} ×{it.Count}"));
        return true;
    }

    // The hold tier: carry an item the equip tier refused (for `reason`) INERT in a cargo slot.
    // A consumable stack merges into a same-id stack already aboard without spending a slot (capped
    // at 255 — the overflow is simply lost, the item is small litter); a gun is always its own slot.
    // A hull with no hold hears the equip reason; one whose hold is full hears "hold full". Either
    // way the item ricochets.
    private bool StowSalvage(ShipSim s, ShipClassDef def, SalvageSim it, string reason)
    {
        if (def.CargoCapacity <= 0)
        {
            NotifyReject(s, it, reason);
            return false;
        }

        var hold = s.Hold;
        string name = SalvageName(it);
        if (it.Kind != SalvageKindPart && hold is not null)
        {
            for (int i = 0; i < hold.Count; i++)
            {
                if (hold[i].Kind != it.Kind || hold[i].ItemId != it.ItemId)
                    continue;
                hold[i] = (it.Kind, it.ItemId, (byte)Math.Min(255, hold[i].Count + it.Count));
                Events.LoadoutsChanged = true; // the hold rides the loadout echo, so the owner sees it
                Events.PilotNotices.Add((s.OwnerClientId, $"Stowed: {name} ×{it.Count} (inert — {reason})"));
                return true;
            }
        }
        if ((hold?.Count ?? 0) >= def.CargoCapacity)
        {
            NotifyReject(s, it, "hold full");
            return false;
        }

        hold ??= s.Hold = new List<(byte Kind, uint ItemId, byte Count)>();
        byte count = it.Kind == SalvageKindPart ? (byte)1 : it.Count;
        hold.Add((it.Kind, it.ItemId, count));
        Events.LoadoutsChanged = true;
        string qty = it.Kind == SalvageKindPart ? "" : $" ×{it.Count}";
        Events.PilotNotices.Add(
            (s.OwnerClientId, $"Stowed: {name}{qty} (inert — {reason}; hold {hold.Count}/{def.CargoCapacity})")
        );
        return true;
    }

    // The LIVE twin of ResolveLoadout's spawn-time payload sum: mounted gun/rack mass + the whole
    // packs each dispenser hold still represents + fuel packs + ammo packs. Consumed charges free
    // capacity, so a half-spent hold really can take salvage the full one couldn't. The cargo HOLD is
    // deliberately absent: its slots are the budget for what it carries.
    private float PayloadUsed(ShipSim s)
    {
        float used = 0f;

        var muzzles = s.Class < ClassMuzzles.Length ? ClassMuzzles[s.Class] : Array.Empty<Muzzle>();
        for (int b = 0; b < muzzles.Length; b++)
        {
            uint wid = WeaponIdAt(s, b);
            if (wid != HardpointDef.NoWeapon && WeaponDefs.TryGetValue(wid, out var w))
                used += w.Mass;
        }

        used += HoldMass(s.ChaffAmmo, s.ChaffCargoId);
        used += HoldMass(s.MineAmmo, s.MineCargoId);
        used += HoldMass(s.ProbeAmmo, s.ProbeCargoId);
        if (s.FuelPodAmmo > 0 && _fuelCargoId != 0)
            used += PackMass(_fuelCargoId, s.FuelPodAmmo);
        if (s.Pools.AmmoPacks > 0 && _ammoPackItem is { } ammoPack)
            used += PackMass(ammoPack.CargoId, s.Pools.AmmoPacks);

        return used;

        float HoldMass(byte charges, uint cargoId) => charges > 0 && cargoId != 0 ? PackMass(cargoId, charges) : 0f;
    }

    // What one item in the hold weighs: as much as it does mounted, so moving a part between the two never changes the
    // ship's weight.
    private float ItemMass(ShipSim s, byte kind, uint itemId, byte count) =>
        kind switch
        {
            SalvageKindCargo => PackMass(itemId, count),
            SalvageKindMissiles when WeaponDefOrNull(itemId) is { } rack => MagazineOf(s, rack) is > 0 and byte full
                ? rack.Mass * count / full
                : rack.RoundMass * count,
            _ => WeaponDefOrNull(itemId)?.Mass ?? 0f,
        };

    // The mass a ship flies with: its hull plus the parts, missiles and packs it still carries, mounted or in the hold, on the
    // hull mass scale (world.yaml load-mass-scale; 0 = the bare hull). Rounded to the wire's half
    // precision, so the server integrates the very number the record sends.
    private float FlightMass(ShipSim s)
    {
        float hull = s.Stats.Mass;
        if (s.IsPod || _mech.LoadMassScale <= 0f)
            return hull;
        float load =
            PayloadUsed(s) + (s.ShieldPart?.Mass ?? 0f) + (s.AfterburnerPart?.Mass ?? 0f) + (s.CloakPart?.Mass ?? 0f);
        if (s.Hold is { } hold)
            foreach (var (kind, itemId, count) in hold)
                load += ItemMass(s, kind, itemId, count);
        // PayloadUsed counts a whole rack; its missiles are the weight, and fired ones are gone.
        if (MissileMountFor(s) is (_, WeaponDef rack) && MagazineOf(s, rack) is > 0 and byte full)
            load -= rack.Mass * (1f - Math.Min(1f, (float)s.MissileAmmo / full));
        return WireQuant.UnpackHalf(WireQuant.PackHalf(hull + load * _mech.LoadMassScale));
    }

    // The rounds a full rack of this kind holds on this ship's hull.
    private byte MagazineOf(ShipSim s, WeaponDef rack) =>
        ShipDefs.TryGetValue(s.Class, out var def) ? def.MagazineOf(rack) : rack.MagazineSize;

    // Forward acceleration at the ship's current mass — what the steering code must brake with.
    private static float AccelNow(ShipSim s) => s.State.Mass > 0f ? s.Stats.Thrust / s.State.Mass : s.Stats.Accel;

    // Payload cost of `charges` of a cargo line: whole packs (the hold stocks packs) × pack mass.
    private float PackMass(uint cargoId, byte charges)
    {
        byte packSize = _chargesPerPack.TryGetValue(cargoId, out var pk) ? pk : (byte)1;
        int packs = (charges + packSize - 1) / packSize;
        return packs * (_cargoMass.TryGetValue(cargoId, out var m) ? m : 0f);
    }

    // Effective mount ids for a ship still flying the authored class loadout — the array a salvaged
    // gun needs before it can be written into.
    private uint[] EffectiveMountIds(ShipSim s)
    {
        var muzzles = s.Class < ClassMuzzles.Length ? ClassMuzzles[s.Class] : Array.Empty<Muzzle>();
        var ids = new uint[muzzles.Length];
        for (int i = 0; i < ids.Length; i++)
            ids[i] = muzzles[i].WeaponId;
        return ids;
    }

    // Tell the pilot ONCE why this item bounced. A rejected item ricochets and may touch the same
    // hull on many consecutive ticks; the (ship, item) latch keeps that to a single chat line.
    private void NotifyReject(ShipSim s, SalvageSim it, string reason)
    {
        if (s.OwnerClientId < 0)
            return;
        if (!_salvageRejectNotified.Add((s.ShipId, it.Id)))
            return;
        Events.PilotNotices.Add((s.OwnerClientId, $"Can't carry {SalvageName(it)}: {reason}"));
        Log.SalvageRejected(_log, s.ShipId, it.Id, reason);
    }

    // Display name for a notice: the weapon def for a gun / rounds, the cargo row for a pack.
    private string SalvageName(SalvageSim it)
    {
        if (it.Kind == SalvageKindCargo)
            return _cargoNameById.TryGetValue(it.ItemId, out var cn) ? cn : $"item {it.ItemId}";
        return WeaponDefs.TryGetValue(it.ItemId, out var w) ? w.Name : $"item {it.ItemId}";
    }
}
