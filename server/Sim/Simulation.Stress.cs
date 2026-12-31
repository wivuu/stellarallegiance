using StellarAllegiance.Shared;

namespace SimServer.Sim;

// Fills the first garrison's sector with a reproducible crowd for performance runs (StressPlan). The ships are
// server-owned and fly a fixed script, so a run repeats exactly. They never run dry and only die when the plan says
// so, which holds the load steady for as long as a measurement takes. Every second one has no shield, so shots show
// both the ripple of a shield and the sparks of bare hull.
public sealed partial class Simulation
{
    /// <summary>Set once before the first Step; null in normal play.</summary>
    public StressPlan? Stress { get; init; }

    private readonly List<ShipSim?> _stressShips = [];
    private readonly List<int> _stressBases = [];
    private uint _stressSeedTick;
    private int _stressNextKill;
    private int _stressNextBase;

    private static readonly byte[] StressHulls =
    [
        FlightModel.ClassFighter,
        FlightModel.ClassScout,
        FlightModel.ClassLtInterceptor,
        FlightModel.ClassBomber,
    ];

    private void StressStep(uint tick)
    {
        if (Stress is not { } plan)
            return;
        if (JustStarted)
            _stressSeedTick = 0;
        if (_stressSeedTick == 0)
        {
            _stressSeedTick = tick + SecondsToTicks(plan.At);
            _stressShips.Clear();
            _stressBases.Clear();
            _stressNextKill = _stressNextBase = 0;
        }
        foreach (var s in _order)
            if (s.OwnerClientId >= 0 || s.IsStress)
                KeepReady(s);
        if (tick < _stressSeedTick)
            return;
        uint since = tick - _stressSeedTick;
        if (since == 0)
        {
            SeedStressBases(plan.Bases);
            for (int i = 0; i < plan.Ships; i++)
                _stressShips.Add(SpawnStressShip(i, plan, tick));
            _log.LogInformation("[stress] seeded {Ships} ships and {Bases} stations", plan.Ships, _stressBases.Count);
            return;
        }
        if (plan.Kill.Count > 0)
        {
            uint every = SecondsToTicks(plan.Kill.Every);
            if (since % every == 0)
                KillStressShips(plan.Kill.Count);
            else if (since % every == every / 2)
                for (int i = 0; i < _stressShips.Count; i++)
                    _stressShips[i] ??= SpawnStressShip(i, plan, tick);
        }
        if (plan.BaseKill.Count > 0 && since % SecondsToTicks(plan.BaseKill.Every) == 0)
            KillStressBases(plan.BaseKill.Count);

        // The pilots who watch are kept alive as well: the camera needs them in the sector.
        void KeepReady(ShipSim s)
        {
            s.Health = HullFor(s);
            s.Shield = s.IsStress && (s.ShipId & 1) == 0 ? 0f : ShieldCapacityFor(s);
            if (!s.IsStress)
                return;
            FillPools(s);
            if (!plan.Ordnance)
                return;
            // Only what the hull carries: 0 also means that it has no such launcher.
            s.MissileAmmo = Refilled(s.MissileAmmo);
            s.MineAmmo = Refilled(s.MineAmmo);
            s.ChaffAmmo = Refilled(s.ChaffAmmo);
            s.ProbeAmmo = Refilled(s.ProbeAmmo);
        }

        static byte Refilled(byte ammo) => ammo is > 0 and < 6 ? (byte)6 : ammo;
    }

    private uint StressSector => World.Bases.Count > 0 ? World.Bases[0].SectorId : World.DefaultSector;

    // Ship i's place in a block around the middle of the sector.
    private static Vec3 StressPlace(int i, StressPlan plan)
    {
        int side = (int)MathF.Ceiling(MathF.Cbrt(plan.Ships));
        float half = (side - 1) * 0.5f;
        return new Vec3(i % side - half, i / (side * side) - half, i / side % side - half) * plan.Spacing;
    }

    // Two crowds whatever the map has, so that runs stay comparable.
    private const int StressSides = 2;

    private ShipSim SpawnStressShip(int i, StressPlan plan, uint tick)
    {
        byte team = (byte)(i % StressSides);
        byte cls = StressHulls[i % StressHulls.Length];
        Vec3 at = StressPlace(i, plan);
        // At the ship opposite, which is on the other side: the fire crosses the whole crowd.
        Vec3 aim = StressPlace(plan.Ships - 1 - i, plan) - at;
        var s = new ShipSim
        {
            ShipId = _nextShipId++,
            OwnerClientId = -1,
            Team = team,
            Class = cls,
            IsStress = true,
            Alive = true,
            SectorId = StressSector,
            LastInputTick = tick,
        };
        s.State.Pos = at;
        s.State.Rot = aim.LengthSquared() > 1f ? LookRotationZ(aim * (1f / aim.Length())) : Quat.Identity;
        var (mounts, hold, equipment) = ResolveLoadout(team, cls, null, []);
        ApplyEquipment(s, equipment);
        s.State.Mass = s.Stats.Mass;
        s.Health = HullFor(s);
        s.MountWeaponIds = mounts;
        if (HasLoadoutRow(s))
            Events.LoadoutsChanged = true;
        if (MissileMountFor(s) is (_, WeaponDef rack))
            s.MissileAmmo = MagazineOf(s, rack);
        SeedDispenserAmmo(s, hold);
        RefreshMinAmmoPerShot(s);
        FillPools(s);
        _ships[s.ShipId] = s;
        _order.Add(s);
        return s;
    }

    private ShipInputState StressInput(ShipSim s, uint tick)
    {
        var plan = Stress!;
        var input = new ShipInputState { Firing = plan.Fire };
        if (plan.Move)
        {
            input.Thrust = 0.6f;
            input.Yaw = (s.ShipId & 2) == 0 ? 1f : -1f;
            input.Boost = (tick / SecondsToTicks(2f) + s.ShipId) % 3 == 0;
        }
        if (plan.Ordnance)
        {
            // One ship after the other, so that the launches spread over the seconds.
            uint turn = (uint)((tick + s.ShipId * 7) % SecondsToTicks(4f));
            input.Firing2 = turn < 3;
            input.DropMine = turn is >= 30 and < 33;
            input.DropChaff = turn is >= 60 and < 63;
            input.DropProbe = turn is >= 90 and < 93;
            int foe = _stressShips.Count - 1 - _stressShips.IndexOf(s);
            input.LockTargetId = foe < _stressShips.Count && _stressShips[foe] is { } target ? target.ShipId : 0;
        }
        return input;
    }

    private void KillStressShips(int count)
    {
        for (int n = 0; n < Math.Min(count, _stressShips.Count); n++)
        {
            int i = _stressNextKill++ % _stressShips.Count;
            if (_stressShips[i] is { } s)
                s.Health = 0f; // ResolveDeath, at the end of this step
            _stressShips[i] = null;
        }
    }

    // Every kind of station the content has, on rings around the crowd.
    private void SeedStressBases(int count)
    {
        const int perRing = 8;
        const float clearance = 450f;
        byte[] types = [.. Content.Bases.Select(b => b.BaseTypeId).Order()];
        for (int place = 0, built = 0; built < count && place < count * 4; place++)
        {
            float radius = 700f + place / perRing * 500f;
            float turn = (place % perRing + place / perRing * 0.5f) / perRing * MathF.Tau;
            var pos = new Vec3(MathF.Cos(turn) * radius, 0f, MathF.Sin(turn) * radius);
            if (World.Bases.Any(b => b.SectorId == StressSector && (b.Pos - pos).Length() < clearance))
                continue;
            byte team = (byte)(built % StressSides);
            ulong id = World.CreateBase(team, types[built % types.Length], StressSector, pos);
            foreach (byte viewer in World.TeamStates.Keys)
                RevealBaseToTeam(viewer, id);
            Events.BasesCreated.Add(id);
            _stressBases.Add(World.Bases.Count - 1);
            built++;
        }
        Events.BasesChanged = true;
    }

    // Not through ApplyBaseDamage: that would end the match.
    private void KillStressBases(int count)
    {
        for (int n = 0; n < count && _stressNextBase < _stressBases.Count; n++)
        {
            int i = _stressBases[_stressNextBase++];
            World.BaseHealth[i] = 0f;
            World.BaseShield[i] = 0f;
        }
        Events.BasesChanged = true;
    }
}
