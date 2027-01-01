using System.Collections.Generic;
using StellarAllegiance.Shared;

namespace SimServer.Sim;

// Mines & fields (TRACK B). One deploy scatters a seed-derived cloud of up to CloudCount mine
// MESHES behind the ship; the field arms after MineArmTicks and expires after ProjectileLifeTicks.
// The field is ONE damage VOLUME, not N hit-detected mines — the scattered meshes are cosmetic
// (client-side only). Once armed, every ENEMY non-pod ship inside the cloud-radius sphere takes
// BlastPower damage-per-second SCALED BY ITS OWN SPEED (mines are static, so a fast plow-through
// hurts and a near-stationary ship takes ~0), every tick, until the field expires. What it gives wears it
// out (WeaponDef.MineEndurance), as does any explosion near it: it hits less and less hard, its meshes thin
// out along with it (AliveMask), and a spent field is gone before its time.
// A rate-limited MsgMineGone(reason=2) ping drives the client's small hit explosion+pop.
// Wired into Step() via Pass A (input.DropMine -> TryDeployMine) and StepMines (after StepMissiles).
public sealed partial class Simulation
{
    // Speed the field deals its full authored DPS at (u/s) and the multiplier cap are authored in
    // world.yaml (`combat:` → WorldCombatTuning.MineSpeedRef / MineMaxSpeedMult), read via _combat.
    // Min ticks between hit-FX pings for one victim (~0.4 s) so a plow-through pops a few
    // explosions rather than one every tick.
    private const uint MineFxIntervalTicks = TickHz * 2 / 5;

    // A deployed minefield: a pseudo-random cloud of up to CloudCount mines whose LOCAL offsets are
    // regenerated from Seed via the shared MinefieldLayout (server sim + client agree). AliveMask
    // tracks which mines are still live (CloudCount capped at 64). Streamed per anchor-sector.
    public sealed class MineFieldSim
    {
        public ulong FieldId;
        public uint WeaponId; // mine-kind WeaponDef (blast / arm / trigger / cloud)

        // Kill credit for the field's per-tick damage: the pilot who laid it (-1 = a PIG's field, or
        // one whose layer is long gone as far as the ledger is concerned). A field outlives its
        // layer's ship routinely, so this rides the field rather than being looked up at trigger time.
        public int OwnerClientId = -1;
        public ulong OwnerShipId; // the ship that laid it, for its victims' DamageTrack
        public byte Team; // owner team (a mine only triggers on an ENEMY non-pod)
        public uint SectorId;
        public Vec3 Center;
        public uint Seed; // MinefieldLayout offset seed
        public uint ArmAtTick; // deploy tick + MineArmTicks
        public uint ExpireAtTick; // deploy tick + ProjectileLifeTicks
        public ulong AliveMask; // bit i set = mine i still there: the share of them left is the field's strength
        public float Strength; // damage it can still give (seeded from WeaponDef.MineEndurance; unused when that is 0)

        // World-space position of each mine (Center + MinefieldLayout local offset), computed once at
        // deploy so the proximity scan never re-derives them. Length == the initial popcount of
        // AliveMask (n = MineCloudCount); the client regenerates the same array from
        // Seed + Center via MinefieldLayout.Positions, so these are authoritative-but-not-wired.
        public Vec3[] MinePos = System.Array.Empty<Vec3>();
    }

    // Live minefields (deployed by TryDeployMine, stepped in StepMines). Exposed to the hub for the
    // per-anchor-sector MsgMinefields stream via Simulation.Minefields.
    private readonly List<MineFieldSim> _minefields = new();

    // Deploy a minefield behind this ship (ammo + cadence gated, mirroring TryFireMissile's held-input
    // debounce). One deploy consumes ONE mine-cargo unit and lays ONE field of MineCloudCount COSMETIC
    // meshes (the meshes are decoration, not per-mine ammo — the whole field is one damage volume). The
    // Seed is derived deterministically from the field id (no RNG) so server + client + a replay all
    // regenerate the identical cloud.
    private void TryDeployMine(ShipSim ship, uint tick)
    {
        // Ammo + cadence/reload gate, shared with the other dispensers and the rack
        // (Simulation.ConsumeDispenserCharge). Returns the field's def only once the charge is spent.
        if (!IsArmed(ship, MountKind.Bay, MountKind.BayMine, tick))
            return;
        if (ConsumeDispenserCharge(ref ship.MineAmmo, ship.MineWeaponId, ref ship.LastMineTick, tick) is not WeaponDef w)
            return;

        // Just aft of the ship (local -Z): CloudRadius + a small hull clearance back, so the cluster
        // sits right behind the tail rather than far downrange.
        Vec3 aft = ship.State.Rot.Rotate(new Vec3(0f, 0f, 1f)) * -1f;
        Vec3 center = ship.State.Pos + aft * (w.MineCloudRadius + _mech.MineEjectClearance);
        PlaceMinefield(w, ship.Team, ship.SectorId, center, tick, ship.OwnerClientId, ship.ShipId);
    }

    // Put a minefield into space, from a ship's dispenser or a layer drone.
    private void PlaceMinefield(
        WeaponDef w,
        byte team,
        uint sector,
        Vec3 center,
        uint tick,
        int ownerClient,
        ulong ownerShip
    )
    {
        // Mesh count is the authored cosmetic density; it is NOT tied to how many mines the ship
        // carries — one deploy costs exactly one mine-cargo unit. ContentValidator refuses a bundle
        // whose MineCloudCount leaves 1..64 at boot, so the aliveMask below always has room for it.
        int n = w.MineCloudCount;

        ulong fieldId = _nextShipId++;
        // Deterministic uint seed from (fieldId, World.Seed) — the wire carries this exact value, so
        // the client regenerates the same offsets. Hash01 gives a stable [0,1) roll; scale to a uint.
        uint seed = (uint)(MinefieldLayout.Hash01(fieldId, World.Seed) * 4294967295.0);
        ulong mask = n >= 64 ? ulong.MaxValue : (1UL << n) - 1UL;

        var pos = new Vec3[n];
        MinefieldLayout.Positions(seed, n, w.MineCloudRadius, pos);
        for (int i = 0; i < n; i++)
            pos[i] = pos[i] + center;

        _minefields.Add(
            new MineFieldSim
            {
                FieldId = fieldId,
                WeaponId = w.WeaponId,
                OwnerClientId = ownerClient,
                OwnerShipId = ownerShip,
                Team = team,
                SectorId = sector,
                Center = center,
                Seed = seed,
                ArmAtTick = tick + w.MineArmTicks,
                ExpireAtTick = tick + w.ProjectileLifeTicks,
                AliveMask = mask,
                Strength = w.MineEndurance,
                MinePos = pos,
            }
        );
        Events.MinefieldsChanged = true;
    }

    // Whether a field id is still live — used by the vision apply to prune a stale enemy-visibility
    // id whose field expired during the compute window (mirrors ProbeExists).
    private bool MinefieldExists(ulong id)
    {
        for (int i = 0; i < _minefields.Count; i++)
            if (_minefields[i].FieldId == id)
                return true;
        return false;
    }

    // Expire fields + damage every enemy inside an armed field's volume. Fixed grid-cube iteration
    // order keeps this bit-identical across a replay (mirrors ApplyBlast's cube walk). Removal-safe
    // index loop: an expired field is dropped and the clients prune it from the next (possibly empty)
    // MsgMinefields frame.
    private void StepMines(uint tick)
    {
        for (int fi = 0; fi < _minefields.Count; fi++)
        {
            var field = _minefields[fi];

            // Inert until ArmAtTick; it can wear out on what it does to the ships inside it.
            if (tick < field.ExpireAtTick && tick >= field.ArmAtTick)
                DamageFieldVolume(field, tick);

            if (tick >= field.ExpireAtTick || field.AliveMask == 0)
            {
                _minefields.RemoveAt(fi);
                fi--;
                Events.MinefieldsChanged = true;
            }
        }
    }

    // A field is spent once it has less than this much damage left to give.
    private const float SpentMinefield = 1f;

    // An explosion this close breaks up a field that is down to this share of its strength.
    private const float FragileMinefield = 0.25f;

    // Take `amount` of damage out of a field with an endurance, and return what it really gives: all of it while
    // the field is fresh, less and less as it weakens, never more than is left. The mines nearest `where` go first.
    private float SpendMinefield(MineFieldSim field, float endurance, float amount, Vec3 where)
    {
        float given = field.Strength * (1f - MathF.Exp(-amount / endurance));
        field.Strength -= given;
        ThinMinefield(field, field.Strength < SpentMinefield ? 0f : field.Strength / endurance, where);
        return given;
    }

    // Leave this share of a field's mines standing (rounded up), dropping those nearest `where` first.
    private void ThinMinefield(MineFieldSim field, float share, Vec3 where)
    {
        int keep = (int)MathF.Ceiling(field.MinePos.Length * share);
        for (int left = System.Numerics.BitOperations.PopCount(field.AliveMask); left > keep; left--)
        {
            field.AliveMask &= ~(1UL << NearestMine(field, where));
            Events.MinefieldsChanged = true;
        }
    }

    // An explosion of either side wears the fields it reaches, counted from their edge. A field that was
    // nearly spent goes altogether.
    private void WearMinefields(Vec3 at, uint sector, float power, float blastRadius)
    {
        for (int i = _minefields.Count - 1; i >= 0; i--)
        {
            var field = _minefields[i];
            var w = WeaponDefs[field.WeaponId];
            if (field.SectorId != sector || w.MineEndurance <= 0f)
                continue;
            float amount = power * WeaponRules.BlastLeft((field.Center - at).Length() - w.MineCloudRadius, blastRadius);
            if (amount <= 0f)
                continue;
            SpendMinefield(field, w.MineEndurance, amount, at);
            if (field.Strength < FragileMinefield * w.MineEndurance)
                field.AliveMask = 0;
            if (field.AliveMask != 0)
                continue;
            _minefields.RemoveAt(i);
            Events.MinefieldsChanged = true;
        }
    }

    // The armed field is ONE lethal sphere (center + MineCloudRadius). Damage every ENEMY ship
    // (including ejection pods) inside it this tick by BlastPower (damage/sec at MineSpeedRef)
    // scaled by the victim's own speed — a stationary ship takes ~0, a fast plow-through takes the
    // capped max — and wear the field by it (SpendMinefield). A rate-limited
    // MsgMineGone(reason=2) ping per victim drives the client's small hit explosion + pop. Fixed
    // grid-cube order = replay-deterministic.
    private void DamageFieldVolume(MineFieldSim field, uint tick)
    {
        var w = WeaponDefs[field.WeaponId];
        var grid = _shipGrid.TryGetValue(field.SectorId, out var sg) ? sg : null;
        float radius = w.MineCloudRadius;
        if (grid is null || radius <= 0f)
            return;

        float radiusSq = radius * radius;
        Vec3 c = field.Center;
        int x0 = World.CellOf(c.X - radius),
            x1 = World.CellOf(c.X + radius);
        int y0 = World.CellOf(c.Y - radius),
            y1 = World.CellOf(c.Y + radius);
        int z0 = World.CellOf(c.Z - radius),
            z1 = World.CellOf(c.Z + radius);
        for (int cx = x0; cx <= x1; cx++)
        for (int cy = y0; cy <= y1; cy++)
        for (int cz = z0; cz <= z1; cz++)
        {
            if (!grid.TryGetValue((cx, cy, cz), out var shipsInCell))
                continue;
            foreach (var s in shipsInCell)
            {
                if (s.Team == field.Team || !s.Alive)
                    continue;
                if ((s.State.Pos - c).LengthSquared() > radiusSq)
                    continue;

                // Speed-scaled damage. Static mines: only a MOVING ship gets hurt, and faster
                // hurts more (up to the cap). A parked ship inside the cloud takes nothing.
                float speed = s.State.Vel.Length();
                float mult = speed / _combat.MineSpeedRef;
                if (mult > _combat.MineMaxSpeedMult)
                    mult = _combat.MineMaxSpeedMult;
                float dmg = w.BlastPower * mult * FlightModel.Dt;
                if (dmg <= 0f || field.AliveMask == 0)
                    continue;

                // Rate-limited hit-FX ping: a small explosion + pop at the nearest
                // mine (a mine "near you" going off).
                if (s.LastMineFxTick == 0 || tick - s.LastMineFxTick >= MineFxIntervalTicks)
                {
                    s.LastMineFxTick = tick;
                    Vec3 fxPos = field.MinePos[NearestMine(field, s.State.Pos)];
                    Events.MineGone.Add((field.FieldId, 0, 2, field.SectorId, fxPos));
                }

                if (w.MineEndurance > 0f)
                    dmg = SpendMinefield(field, w.MineEndurance, dmg, s.State.Pos);
                ApplyDamage(s, dmg, tick, w, field.OwnerClientId, field.OwnerShipId);
            }
        }
    }

    // Index of the mine nearest `p` that is still there (the field must have one).
    private static int NearestMine(MineFieldSim field, Vec3 p)
    {
        int best = 0;
        float bestDsq = float.MaxValue;
        for (int i = 0; i < field.MinePos.Length; i++)
        {
            float dsq = (field.MinePos[i] - p).LengthSquared();
            if (dsq < bestDsq && (field.AliveMask >> i & 1) != 0)
            {
                bestDsq = dsq;
                best = i;
            }
        }
        return best;
    }
}
