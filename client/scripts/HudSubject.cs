using Godot;
using StellarAllegiance.Shared;

// WHO the flight HUD is about this frame — the one seam that lets a crew GUNNER reuse the PILOT's
// HUD instead of growing a parallel set of gunner-only overlays (user steer 2026-09-13: "the
// experience of a turret gunner should be largely the same as if they are a pilot, only they are
// unable to control ship movement"). A pilot flies their own predicted hull; a gunner flies nobody's
// — they ride a captain's and man one of its turrets — but every centre-screen readout answers the
// same questions in both seats: where is my firing line, how fast am I going, how much hull is left,
// is the gun ready. Resolving that ONCE here is what keeps the answers identical.
//
// For a gunner the numbers come off the RIDDEN hull (its interpolated pose, its snapshot row, its
// class def) and the SEAT's gun, and the firing line is the turret's aim — which is the gunner's look
// itself (TurretController.Aim), so the reticle lands on the centre of their view.
//
// `Pilot` is non-null ONLY in the pilot's seat. The own-hull-only extras (fuel pods, the cargo hold,
// missile ammo/lock, the autopilot) hang off it, so an overlay that needs one gates on it rather than
// inventing a gunner-shaped answer.
public readonly record struct HudSubject
{
    // Aim-reticle anchor for a shooter with no bolt gun (a pod, an emptied hull, a station whose gun
    // hasn't streamed): there is no reach to mark, so the line just gets a visible length.
    public const float DefaultAimRange = 500f;

    public PredictionController? Pilot { get; init; }

    // The hull the HUD is about — our own predicted node, or the captain's ridden one.
    public Node3D Node { get; init; }
    public Transform3D Pose { get; init; }

    // Hull centre: what ranges are measured from. The muzzle is where the shot leaves, and where the aim
    // reticle's line starts.
    public Vector3 Origin { get; init; }
    public Vector3 Muzzle { get; init; }

    // The firing line: the pilot's nose, or the gunner's turret aim.
    public Vector3 Fwd { get; init; }
    public Vector3 Velocity { get; init; }

    public float Health { get; init; }
    public float MaxHealth { get; init; }
    public float Shield { get; init; }
    public float MaxShield { get; init; }

    // Pod-aware class id — the id every def lookup (loadout slots, bolt range, hull stats) wants.
    public byte ClassId { get; init; }
    public bool IsPod { get; init; }
    public uint[]? LoadoutIds { get; init; }

    // The bolt gun this seat fires (null when there is none), and how far its shots reach.
    public WeaponDef? Gun { get; init; }
    public float AimRange { get; init; }

    // Left-gauge sources. MaxFuel is 0 on a hull with no modeled tank; AbPower is null when nothing
    // exposes the afterburner ramp for this subject (a ridden hull whose row hasn't landed yet).
    public float Fuel { get; init; }
    public float MaxFuel { get; init; }
    public float? AbPower { get; init; }

    // Whether this hull carries an EQUIPPED afterburner part at all (equipment PR) — the FUEL gauge
    // gate: a tank with no booster (shouldn't happen in stock content) or a booster with no tank both
    // show nothing rather than a half-true readout.
    public bool HasAfterburner { get; init; }

    // ---- Resource pools (equipment PR): energy, magazine, ammo packs, cloak. Pilot reads the
    // predicted mirror; gunner reads the captain's last snapshotted row (ShipRenderer.TryLastRow),
    // maxima from the captain's equipment × team attribute — the same "own-hull-only prediction"
    // split as Fuel/AbPower above. The pack load rides the row (ShipPools.AmmoLoadLeft), so a gunner
    // sees the captain's LOAD sweep too, stepped at the row rate instead of predicted. ----
    public float Energy { get; init; }
    public float MaxEnergy { get; init; }

    // Show the ENRG gauge at all only when something on this hull actually spends it — a cloak, or a
    // mounted energy-costing gun (pilot barrels + this ship's turret stations for a pilot; the seat's
    // one gun for a gunner). A shieldless/boostless/gunless subject (a fresh pod) shows nothing.
    public bool ShowEnergy { get; init; }

    public int Ammo { get; init; }
    public int MaxAmmo { get; init; }
    public int AmmoPacks { get; init; }

    // Show the AMMO gauge only when a mounted gun actually costs ammo.
    public bool ShowAmmo { get; init; }

    public bool AmmoLoading { get; init; }
    public float AmmoLoadFrac { get; init; }

    public float CloakLevel { get; init; }
    public bool CloakEngaged { get; init; }
    public bool HasCloak { get; init; }

    // Why a shot of `w` would be refused right now (None = affordable) — the per-gun WeaponsPanel
    // readout (NO ENRG / NO AMMO / LOADING). Pilot: the predictor's live per-gun check (re-resolved
    // every frame, not just while the trigger is held). Gunner: the same shared gate over the ridden
    // hull's last snapshotted pools and pack load (one row behind the server, never predicted).
    public GateBlock GateBlockFor(WeaponDef w) =>
        Pilot is { } p
            ? p.GateBlockFor(w)
            : ResourceMirror.BlockFor(
                new ShipPools
                {
                    Energy = Energy,
                    Ammo = (ushort)Ammo,
                    AmmoPacks = (byte)AmmoPacks,
                },
                AmmoLoading,
                w
            );

    // The server tick a shot fired now would leave on.
    public uint ShotTick { get; init; }

    public bool IsGunner => Pilot is null;

    // The world point the aim reticle sits on. ONE expression, so the reticle, the system ring and the
    // Tab-target ranking can never drift onto three slightly different centres.
    // It runs from the MUZZLE, not the hull centre: a capital's turret sits tens of metres off centre.
    public Vector3 AimPoint => Muzzle + Fwd * AimRange;

    // The hull we are flying or riding, or null when this client is neither (pre-launch, spectating,
    // an unseated rider) — in which case the whole flight HUD stands down.
    public static HudSubject? Resolve(WorldRenderer world, DefRegistry defs)
    {
        if (world.Ships.LocalShip is { } local)
            return ForPilot(local, defs, world.TeamState);
        if (!TurretController.Active || TurretController.Seat is not { } seat)
            return null;
        if (world.Ships.RidingNode is not { } ridden)
            return null;
        return ForGunner(world, defs, ridden, seat);
    }

    private static HudSubject ForPilot(PredictionController local, DefRegistry defs, TeamStateStore teams)
    {
        byte cls = local.IsPod ? DefRegistry.PodClassId : (byte)local.Class;
        uint[]? loadout = local.IsPod ? null : local.LoadoutIds;
        Transform3D t = local.GlobalTransform;

        // The gun the shot actually leaves from — the same streamed row the server's TryFire uses, so
        // the muzzle, the reach and the lead solve can never drift from the shots that get fired.
        WeaponDef? gun = null;
        Vector3 muzzle = t.Origin;
        foreach (var (hp, weapon) in defs.SlotsForShip(cls, loadout))
            if (weapon is not null && weapon.Kind.IsGun())
            {
                gun = defs.TeamGun(local.Team, weapon, teams);
                muzzle = t.Origin + t.Basis * new Vector3(hp.OffX, hp.OffY, hp.OffZ);
                break;
            }

        // Whether anything aboard actually spends energy/ammo — every bolt-kind mount, pilot barrels
        // AND this hull's own turret stations (a captain's ammo gun on a station still shares the
        // pilot's magazine), plus the cloak for energy. Determines ShowEnergy/ShowAmmo below.
        bool anyEnergyGun = local.HasCloak,
            anyAmmoGun = false;
        foreach (var (_, w) in defs.SlotsForShip(cls, loadout))
        {
            if (w is null)
                continue;
            anyEnergyGun |= w.EnergyPerShot > 0f;
            anyAmmoGun |= w.AmmoPerShot > 0;
        }
        if (local.TurretGuns is { } turretGuns)
            foreach (uint tid in turretGuns)
                if (defs.GetWeapon(tid) is { } tw)
                {
                    anyEnergyGun |= tw.EnergyPerShot > 0f;
                    anyAmmoGun |= tw.AmmoPerShot > 0;
                }

        return new HudSubject
        {
            Pilot = local,
            Node = local,
            Pose = t,
            Origin = t.Origin,
            Muzzle = muzzle,
            Fwd = t.Basis.Z.Normalized(),
            Velocity = local.Velocity,
            Health = local.Health,
            MaxHealth = local.MaxHealth,
            Shield = local.Shield,
            MaxShield = local.MaxShield,
            ClassId = cls,
            IsPod = local.IsPod,
            LoadoutIds = loadout,
            Gun = gun,
            ShotTick = local.PredictedTick,
            AimRange = gun is null ? DefaultAimRange : gun.Reach(),
            Fuel = local.Fuel,
            MaxFuel = local.MaxFuel,
            AbPower = local.AbPower,
            HasAfterburner = local.HasAfterburner,
            Energy = local.Energy,
            MaxEnergy = local.MaxEnergy,
            ShowEnergy = anyEnergyGun,
            Ammo = local.Ammo,
            MaxAmmo = local.MaxAmmo,
            AmmoPacks = local.AmmoPacks,
            ShowAmmo = anyAmmoGun,
            AmmoLoading = local.AmmoLoading,
            AmmoLoadFrac = local.AmmoLoadFrac,
            CloakLevel = local.CloakLevel,
            CloakEngaged = local.CloakEngaged,
            HasCloak = local.HasCloak,
        };
    }

    private static HudSubject ForGunner(
        WorldRenderer world,
        DefRegistry defs,
        Node3D ridden,
        (HardpointDef Hp, WeaponDef? Gun, ulong ShipId) seat
    )
    {
        Transform3D t = ridden.GlobalTransform;
        var (cls, _) = ShipRenderer.ShipClassOf(ridden); // a crewable captain's hull, never a pod
        var hull = ridden as RemoteShip;

        // Fuel and the afterburner ramp aren't mirrored onto RemoteShip (nothing else needed them), so
        // they come off the captain's newest snapshot row; the tank's size is a class stat like every
        // other, and is 0 until the def streams (client-no-baked-tuning-fallback).
        bool hasRow = world.Ships.TryLastRow(seat.ShipId, out var row);
        float maxFuel = defs.TryGetShipDef(cls, out var def) ? def.MaxFuel : 0f;
        ushort loadLeft = hasRow ? row.Pools.AmmoLoadLeft : (ushort)0;
        uint reloadTicks = defs.AmmoCargoItem()?.ReloadTicks ?? 0;

        return new HudSubject
        {
            Pilot = null,
            Node = ridden,
            Pose = t,
            Origin = t.Origin,
            Muzzle = t.Origin + t.Basis * new Vector3(seat.Hp.OffX, seat.Hp.OffY, seat.Hp.OffZ),
            Fwd = (t.Basis * TurretController.Aim).Normalized(),
            Velocity = ShipRenderer.ShipVelocityOf(ridden),
            Health = hull?.Health ?? 0f,
            MaxHealth = hull?.MaxHealth ?? 0f,
            Shield = hull?.Shield ?? 0f,
            MaxShield = hull?.MaxShield ?? 0f,
            ClassId = cls,
            IsPod = false,
            LoadoutIds = null, // the captain's loadout isn't ours to read out; the SEAT's gun is
            Gun = seat.Gun,
            ShotTick = TurretController.PredTick,
            AimRange = TurretController.AimRange,
            Fuel = hasRow ? row.Fuel : 0f,
            MaxFuel = maxFuel,
            AbPower = hasRow ? row.AbPower : null,
            HasAfterburner = hull?.Equipment.Afterburner is not null,
            Energy = hasRow ? row.Energy : 0f,
            MaxEnergy = hull?.MaxEnergy ?? 0f,
            ShowEnergy = (hull?.HasCloak ?? false) || seat.Gun?.EnergyPerShot > 0f,
            Ammo = hasRow ? row.Ammo : 0,
            MaxAmmo = hull?.MaxAmmo ?? 0,
            AmmoPacks = hasRow ? row.AmmoPacks : 0,
            ShowAmmo = seat.Gun?.AmmoPerShot > 0,
            // The captain's pack load, off the row: exact as of its tick, stepped at the row rate.
            AmmoLoading = loadLeft > 0,
            AmmoLoadFrac = loadLeft == 0 || reloadTicks == 0 ? 0f : Mathf.Clamp(1f - (float)loadLeft / reloadTicks, 0f, 1f),
            CloakLevel = hasRow ? row.CloakLevel : 0f,
            // No latch bit rides the wire for a ridden hull; the level itself is the only tell (it
            // only moves while engaged or ramping down), so "above zero" is the closest live read.
            CloakEngaged = hasRow && row.CloakLevel > 0f,
            HasCloak = hull?.HasCloak ?? false,
        };
    }
}
