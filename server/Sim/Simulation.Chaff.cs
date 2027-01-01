using System;
using System.Collections.Generic;
using StellarAllegiance.Shared;

namespace SimServer.Sim;

// Chaff (decoy) countermeasures. Dropping one gives it a single chance at every missile that is after the ship at that
// moment, at any distance (FedSrv.CPP); the ones it wins track the puff instead. Wired into Step() via Pass A
// (input.DropChaff), StepChaff (before StepMissiles), and DecoyOf (StepMissiles).
public sealed partial class Simulation
{
    // An in-flight chaff puff — a decoy the seeker substitution can home onto. A separate entity from
    // ShipSim (own list, no flight integration): it drifts + expires in StepChaff. Ids come from the
    // shared _nextShipId counter (unique across ships / missiles / chaff).
    public sealed class ChaffSim
    {
        public ulong ChaffId;
        public ulong OwnerShipId; // the ship that ejected it (its own missiles ignore it)
        public byte Team; // owner team (a missile only decoys onto an ENEMY puff)
        public uint WeaponId; // chaff-kind WeaponDef (lifespan / strength)
        public uint SectorId;
        public Vec3 Pos;
        public Vec3 Vel;
        public uint ExpireAtTick; // eject tick + ProjectileLifeTicks
    }

    // Velocity a puff keeps per SECOND (0.95^20; ChaffFx coasts its decoy on the same curve), and per tick.
    private const float ChaffDragPerSecond = 0.3584859f;
    private static readonly float ChaffDragPerTick = MathF.Pow(ChaffDragPerSecond, FlightModel.Dt);

    // Live chaff puffs (appended by TryDropChaff, stepped in StepChaff). One-shot broadcast on spawn
    // (Events.ChaffSpawned); the client animates + expires them locally (D2 — no gone message).
    private readonly List<ChaffSim> _chaff = new();
    public IReadOnlyList<ChaffSim> Chaff => _chaff;

    // Eject a chaff puff from this ship's dispenser (ammo + cadence gated by the shared cargo-charge
    // gate; eject-aft velocity from the world.yaml `mechanics:` knobs; lifespan from the chaff
    // WeaponDef; appended to _chaff + Events.ChaffSpawned).
    private void TryDropChaff(ShipSim ship, uint tick)
    {
        // Ammo + cadence/reload gate, shared with the other dispensers and the rack
        // (Simulation.ConsumeDispenserCharge). Returns the puff's def only once the charge is spent.
        if (!IsArmed(ship, MountKind.Bay, MountKind.BayChaff, tick))
            return;
        if (ConsumeDispenserCharge(ref ship.ChaffAmmo, ship.ChaffWeaponId, ref ship.LastChaffTick, tick) is not WeaponDef w)
            return;

        // Eject aft: a puff behind the ship, inheriting part of the ship's velocity plus a kick
        // backward so it lags behind and lingers where the seeker is coming from. Behind means clear of the hull:
        // a capital ship is far longer than the authored offset.
        Vec3 aft = ship.State.Rot.Rotate(new Vec3(0f, 0f, -1f));
        var puff = new ChaffSim
        {
            ChaffId = _nextShipId++,
            OwnerShipId = ship.ShipId,
            Team = ship.Team,
            WeaponId = w.WeaponId,
            SectorId = ship.SectorId,
            Pos =
                ship.State.Pos
                + aft * MathF.Max(_mech.ChaffEjectOffset, World.ShipHull(ship.Class, ship.IsPod)?.BoundingRadius ?? 0f),
            Vel = ship.State.Vel * _mech.ChaffEjectVelInherit + aft * _mech.ChaffEjectKick,
            ExpireAtTick = tick + w.ProjectileLifeTicks,
        };
        _chaff.Add(puff);
        Events.ChaffSpawned.Add(puff); // one-shot MsgChaff broadcast (D2)

        // One that is already after another puff has lost the ship for good.
        foreach (var mis in _missiles)
            if (
                mis.TargetShipId == ship.ShipId
                && mis.SectorId == ship.SectorId
                && MinefieldLayout.Hash01(mis.MissileId, puff.ChaffId)
                    < DecoyChance(w.ChaffStrength, WeaponDefs[mis.WeaponId].ChaffResistance)
            )
            {
                mis.TargetShipId = 0;
                mis.DecoyChaffId = puff.ChaffId;
            }
    }

    // Advance every live chaff puff (drift + drag + expiry). Deterministic f32 only (no RNG/DateTime)
    // so the two-sim replay stays bit-identical. Removals collected then applied post-loop.
    private void StepChaff(uint tick)
    {
        if (_chaff.Count == 0)
            return;
        float dt = FlightModel.Dt;
        List<ChaffSim>? remove = null;
        foreach (var c in _chaff)
        {
            c.Pos += c.Vel * dt;
            c.Vel *= ChaffDragPerTick; // drag: the puff coasts to a near-stop and hangs in space
            if (tick >= c.ExpireAtTick)
                (remove ??= new()).Add(c);
        }
        if (remove is not null)
            foreach (var c in remove)
                _chaff.Remove(c);
    }

    // How likely a puff this strong is to win a missile this resistant: that a number drawn from 0..strength is above
    // one drawn from 0..resistance.
    public static float DecoyChance(float strength, float resistance) =>
        resistance <= 0f ? 1f
        : strength > resistance ? 1f - 0.5f * resistance / strength
        : 0.5f * strength / resistance;

    // The puff this missile is after, or null. Once that has burned out it flies on straight.
    private ChaffSim? DecoyOf(MissileSim mis)
    {
        if (mis.DecoyChaffId == 0)
            return null;
        foreach (var c in _chaff)
            if (c.ChaffId == mis.DecoyChaffId)
                return c.SectorId == mis.SectorId ? c : null;
        mis.DecoyChaffId = 0;
        return null;
    }
}
