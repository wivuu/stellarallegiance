// Regenerating-shield sim tests (Stage 3, "Shields & damage systems"). Console PASS/FAIL in the
// repo's test idiom (mirrors MissileTest/MineTest): exits non-zero on any failure so CI / a manual
// run can gate on it.
//
// Boots the real Simulation from the live content bundle (server/content/core, copied next to
// the test binary — same seam as MissileTest) with shields ENABLED (the default), and drives it
// tick-by-tick. Covers: spawn capacity from the EQUIPPED shield part (equipment PR — a hull's shield
// is its default shield part); the shield absorbs damage while it holds (hull untouched); overflow
// spills into the hull when a hit pops the shield; continuous regen (stock parts recharge under fire); a shield that
// is down; a part with a recharge delay; and the weapon's multiplier against
// shields (the AutoCan's 0.75). The damage table itself is tests/DamageTest.
//
// Stock shield parts author no recharge-delay (Allegiance has none). §4 gives the fighter's part one.
//
// Damage is driven through the real sim paths (a seeker missile for a clean single hit, the bomber
// cannon for the shield-multiplier), so these exercise the same ApplyDamage seam production uses.

using System.Linq;
using SimServer.Content;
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

bool Near(float a, float b) => MathF.Abs(a - b) < 1e-3f;

string stockPath = Path.Combine(AppContext.BaseDirectory, "content", "core", "core.manifest.yaml");
string worldPath = Path.Combine(AppContext.BaseDirectory, "content", "core", "world.yaml");
const uint EmptySector = 999; // unregistered → boundless, asteroid-free (see MissileTest)

// The class's DEFAULT shield part — what a default-equipped ship of that class flies — or null when
// the hull's shield slot starts empty (the pod has no slots at all).
EquipmentDef? DefaultShield(ContentSet content, byte cls)
{
    ushort id = content.Ships.First(s => s.ClassId == cls).DefaultEquipmentFor(EquipmentDef.SlotShield);
    return id == EquipmentDef.NoEquipment ? null : content.Equipment[id];
}

// shieldDelay: a recharge-delay in seconds for the fighter's default shield part. Stock has none.
Simulation BootSim(ulong seed, bool attributes = false, float shieldDelay = 0f)
{
    var content = ContentLoader.Load(stockPath, worldPath);
    DefaultShield(content, FlightModel.ClassFighter)!.RechargeDelaySec += shieldDelay;
    // Seed the hull-gating techs this suite's duels need so StartMatch unlocks those classes:
    // `bomber` (class 2) and `supremacy-1` (the Enh Fighter, class 1, gated behind a Supremacy base
    // since Phase 4). Without supremacy-1 a fighter join would silently no-op and the duel setup
    // would find no ship.
    content.Start.BaseTechs.Add("bomber");
    content.Start.BaseTechs.Add("supremacy-1");
    foreach (var h in content.Ships.SelectMany(s => s.Hardpoints))
        h.AcceptMask = 0; // §5 flies an AutoCan on a Scout, which no stock mount allows
    var world = new World(seed, content.World, content.Bases[0].MaxHealth, content.Start, content.Ships);
    var sim = new Simulation(world, content);
    sim.PigsEnabled = false;
    sim.MinersEnabled = false; // isolate from the auto-seeded team miner (mirrors PigsEnabled)
    sim.AttributesEnabled = attributes; // Phase 6: neutral ×1.0 by default (this suite asserts pre-multiplier
    // damage); the dedicated Iron-GAS block below passes true.
    // ShieldsEnabled left at its default (true) — this suite is exactly what exercises it.
    sim.StartMatch();
    return sim;
}

// Park a ship clear of bases/asteroids in the empty sector, stationary, at a chosen pose.
void Park(Simulation.ShipSim s, Vec3 pos)
{
    s.SectorId = EmptySector;
    s.State.Pos = pos;
    s.State.Vel = new Vec3(0f, 0f, 0f);
    s.State.Rot = Quat.Identity;
    s.State.AngVel = new Vec3(0f, 0f, 0f);
}

// Join a ship of the given class. No stock hull mounts a seeker by default (and the fighter's
// gun-typed mounts no longer take racks — mount-type gate), so a SCOUT spawn gets a loadout
// override arming its untyped empty hp 1 with the seeker rack (plus the old default 2
// sensor-decoy hold) — needed so FireOneSeekerAndResolve has a seeker to fire when the attacker
// is a scout. Bombers already carry their torpedo rack by default; every other class joins with
// the plain overload.
void JoinShip(Simulation sim, int clientId, byte team, byte cls)
{
    if (cls == FlightModel.ClassScout)
        sim.EnqueueJoin(
            clientId,
            team: team,
            cls: cls,
            cargo: new (uint, byte)[] { (3u, 2) }, // 2 sensor-decoy (old default hold)
            mounts: new (byte, uint)[] { (1, 3u) }
        ); // scout hp index 1 = seeker rack
    else
        sim.EnqueueJoin(clientId, team: team, cls: cls);
}

// Spawn one attacker (team 0) + one target (team 1) of the given classes, nose-to-nose `dist` apart
// down the attacker's +Z nose in the empty sector.
(Simulation sim, Simulation.ShipSim attacker, Simulation.ShipSim target) SetupDuel(
    ulong seed,
    byte attackerCls,
    byte targetCls,
    float dist
)
{
    var sim = BootSim(seed);
    JoinShip(sim, 1, team: 0, cls: attackerCls);
    JoinShip(sim, 2, team: 1, cls: targetCls);
    sim.Step(); // tick 1: spawns both
    var attacker = sim.Ships.First(s => s.OwnerClientId == 1);
    var target = sim.Ships.First(s => s.OwnerClientId == 2);
    Park(attacker, new Vec3(0f, 0f, 0f));
    Park(target, new Vec3(0f, 0f, dist));
    return (sim, attacker, target);
}

// The capacity a default-equipped ship of `cls` flies on `team`: its default shield part's strength ×
// the team's MaxShieldShip attribute (neutral with attributes off — and Iron authors none), 0 for a
// hull whose shield slot starts empty.
float ShieldCap(Simulation sim, byte cls, byte team = 0) =>
    (DefaultShield(sim.Content, cls)?.MaxStrength ?? 0f)
    * sim.World.TeamAttr(team, (int)Allegiance.Factions.Model.GameAttribute.MaxShieldShip);

// The same part's regen per TICK (× ShieldRegenerationShip), for expectations that span a regen tick.
float ShieldRegenPerTick(Simulation sim, byte cls, byte team = 0) =>
    (DefaultShield(sim.Content, cls)?.RegenRate ?? 0f)
    * sim.World.TeamAttr(team, (int)Allegiance.Factions.Model.GameAttribute.ShieldRegenerationShip)
    / Simulation.TickHz;

// The regen a shield has had since its last hit: one tick's worth for every end-of-tick sweep after the
// part's recharge delay ran out (with a 0 delay, that includes the sweep on the tick of the hit).
float AfterHitRegen(Simulation sim, Simulation.ShipSim target, byte cls)
{
    int delay = (int)MathF.Round((DefaultShield(sim.Content, cls)?.RechargeDelaySec ?? 0f) * Simulation.TickHz);
    int sweeps = (int)(sim.Tick - target.ShieldDamageTick) + 1 - delay;
    return Math.Max(0, sweeps) * ShieldRegenPerTick(sim, cls, target.Team);
}

// ---- 1. Spawn capacity from the class def ------------------------------------------------------
{
    var (sim, attacker, target) = SetupDuel(seed: 1, FlightModel.ClassFighter, FlightModel.ClassScout, dist: 300f);
    float fighterCap = ShieldCap(sim, FlightModel.ClassFighter);
    Check(
        fighterCap > 0f && Near(attacker.Shield, fighterCap),
        $"fighter spawns with full authored shield ({fighterCap})",
        $"fighter spawn shield wrong ({attacker.Shield}, expected {fighterCap})"
    );
    float scoutCap = ShieldCap(sim, FlightModel.ClassScout);
    Check(
        scoutCap > 0f && Near(target.Shield, scoutCap),
        $"scout spawns with full authored shield ({scoutCap})",
        $"scout spawn shield wrong ({target.Shield}, expected {scoutCap})"
    );
    // The pod hull has no equipment slots — a genuinely shieldless class, read straight from the
    // loaded def rather than hardcoded (a pod never joins the fight directly; it's only ever reached
    // via a death eject, so this checks the content fact, not a live spawn).
    Check(
        DefaultShield(sim.Content, GameContent.PodClassId) is null && Near(ShieldCap(sim, GameContent.PodClassId), 0f),
        "pod's default shield slot is empty (capacity 0)",
        $"pod shield capacity wrong ({ShieldCap(sim, GameContent.PodClassId)}, expected 0)"
    );
}

// A helper that locks + fires one seeker from `attacker` at `target` and steps until it resolves,
// returning nothing (the caller asserts on the target's post-impact shield/health).
void FireOneSeekerAndResolve(Simulation sim, Simulation.ShipSim attacker, Simulation.ShipSim target, WeaponDef seeker)
{
    for (uint i = 0; i < 300 && !attacker.Locked; i++)
    {
        attacker.HeldInput = new ShipInputState { LockTargetId = target.ShipId };
        sim.Step();
    }
    attacker.HeldInput = new ShipInputState { LockTargetId = target.ShipId, Firing2 = true };
    sim.Step();
    ulong missileId = sim.Missiles[0].MissileId;
    attacker.HeldInput = new ShipInputState { LockTargetId = target.ShipId, Firing2 = false };
    for (uint i = 0; i < seeker.ProjectileLifeTicks + 5; i++)
    {
        sim.Step();
        if (sim.Events.MissileGone.Any(g => g.id == missileId))
            return;
    }
}

// ---- 2. Shield absorbs; hull untouched while it holds ------------------------------------------
// A seeker into a BOMBER (Med Shield 1) that exceeds the hit — the shield
// takes the whole hit (shieldMult 1) and the hull stays full. The pool reads
// cap − hit plus whatever regen the recharge delay has let through since.
{
    var (sim, attacker, target) = SetupDuel(seed: 2, FlightModel.ClassScout, FlightModel.ClassBomber, dist: 300f);
    var seeker = sim.Content.Weapons.First(w => w.WeaponId == 3);
    float hit = seeker.Damage;
    float cap = ShieldCap(sim, FlightModel.ClassBomber);
    float hullBefore = target.Health;
    FireOneSeekerAndResolve(sim, attacker, target, seeker);
    float expect = cap - hit + AfterHitRegen(sim, target, FlightModel.ClassBomber);
    Check(
        hit < cap && target.ShieldDamageTick != 0 && Near(target.Shield, expect),
        $"shield absorbed the hit ({cap} -> {target.Shield}, took {hit}, + any regen since)",
        $"shield wrong after absorbed hit ({target.Shield}, expected {expect})"
    );
    Check(
        Near(target.Health, hullBefore),
        $"hull untouched while shield held ({hullBefore})",
        $"hull changed while shield held ({hullBefore} -> {target.Health})"
    );
}

// ---- 3. Overflow spills to hull when the shield pops -------------------------------------------
// A stronger seeker into a FIGHTER (Sm Shield 1), one whose hit exceeds the shield:
// shield -> 0 and the remainder lands on the hull the same tick. The last tenth of a shield stops nothing.
{
    var (sim, attacker, target) = SetupDuel(seed: 3, FlightModel.ClassScout, FlightModel.ClassFighter, dist: 300f);
    var seeker = sim.Content.Weapons.First(w => w.WeaponId == 3);
    float cap = ShieldCap(sim, FlightModel.ClassFighter);
    float hit = seeker.Damage = cap * 1.5f;
    float spill = hit - 0.9f * cap;
    float hullBefore = target.Health;
    FireOneSeekerAndResolve(sim, attacker, target, seeker);
    float left = AfterHitRegen(sim, target, FlightModel.ClassFighter);
    Check(
        hit > cap && Near(target.Shield, left),
        $"shield popped to 0 by a hit ({hit}) exceeding capacity ({cap})",
        $"shield wrong after pop ({target.Shield}, expected 0)"
    );
    Check(
        Near(target.Health, hullBefore - spill),
        $"overflow spilled to hull ({hullBefore} -> {target.Health}, spill {spill})",
        $"hull spill wrong ({hullBefore} -> {target.Health}, expected {hullBefore - spill})"
    );
}

// ---- 4. Recharge delay + rate -----------------------------------------------------------------
// An isolated fighter (no enemies): dent its shield and stamp "just hit", then step. It must NOT
// regen inside the delay window (its shield part's recharge-delay), then regen at the
// part's rate (points/sec) and clamp to capacity.
{
    var sim = BootSim(seed: 4, shieldDelay: 3f);
    sim.EnqueueJoin(1, team: 0, cls: FlightModel.ClassFighter);
    sim.Step();
    var s = sim.Ships.First(x => x.OwnerClientId == 1);
    Park(s, new Vec3(0f, 0f, 0f));

    var part = DefaultShield(sim.Content, FlightModel.ClassFighter)!;
    float cap = part.MaxStrength;
    uint delayTicks = (uint)MathF.Round(part.RechargeDelaySec * Simulation.TickHz);
    float perTick = part.RegenRate / Simulation.TickHz;
    Check(
        ReferenceEquals(s.ShieldPart, part) && delayTicks > 4,
        $"the fighter flies its default shield part ({part.Name}) carrying a {part.RechargeDelaySec} s recharge delay ({delayTicks} ticks)",
        $"fighter shield part / delay wrong (part {s.ShieldPart?.Name}, delay {delayTicks} ticks)"
    );

    s.Shield = 20f;
    s.ShieldDamageTick = sim.Tick; // "just took a shield hit this tick"

    // Step through most of the delay window (leave a margin): still no regen.
    for (uint i = 0; i < delayTicks - 2; i++)
        sim.Step();
    Check(
        Near(s.Shield, 20f),
        "shield does not recharge during the quiet delay",
        $"shield recharged early ({s.Shield}, expected 20)"
    );

    // Cross past the delay boundary so recharge is active, then measure the rate over a clean window
    // that starts and ends below capacity — every tick in it adds exactly perTick.
    for (uint i = 0; i < 4; i++)
        sim.Step();
    Check(
        s.Shield > 20f && s.Shield < cap,
        $"shield recharges after the delay ({s.Shield} > 20, < {cap})",
        $"shield failed to recharge after the delay ({s.Shield})"
    );
    float before = s.Shield;
    const uint window = 5;
    for (uint i = 0; i < window; i++)
        sim.Step();
    Check(
        Near(s.Shield - before, window * perTick),
        $"shield recharges at the authored rate ({perTick}/tick over {window} ticks)",
        $"shield recharge rate wrong (+{s.Shield - before} over {window} ticks, expected {window * perTick})"
    );

    // Step long enough to fully refill: clamps at capacity, never overshoots.
    for (uint i = 0; i < (uint)(cap / perTick) + 10; i++)
        sim.Step();
    Check(
        Near(s.Shield, cap),
        $"shield clamps at capacity ({cap})",
        $"shield did not clamp at capacity ({s.Shield}, expected {cap})"
    );
}

// ---- 4b. Continuous regen: a stock shield regenerates on the tick after a hit ------------
// Allegiance shields have no quiet window. The same dent + "just hit" stamp on a stock fighter: the very next tick already adds one tick of regen, and every tick after
// adds exactly one more — there is no delay to wait out.
{
    var sim = BootSim(seed: 44);
    sim.EnqueueJoin(1, team: 0, cls: FlightModel.ClassFighter);
    sim.Step();
    var s = sim.Ships.First(x => x.OwnerClientId == 1);
    Park(s, new Vec3(0f, 0f, 0f));
    var part = DefaultShield(sim.Content, FlightModel.ClassFighter)!;
    float perTick = part.RegenRate / Simulation.TickHz;

    s.Shield = 20f;
    s.ShieldDamageTick = sim.Tick; // "just took a shield hit this tick"
    sim.Step();
    Check(
        part.RechargeDelaySec == 0f && Near(s.Shield, 20f + perTick),
        $"a 0-delay shield regenerates on the tick after a hit (+{perTick}/tick)",
        $"0-delay shield did not regen the tick after a hit ({s.Shield}, expected {20f + perTick}, delay {part.RechargeDelaySec})"
    );
    for (int i = 0; i < 5; i++)
        sim.Step();
    Check(
        Near(s.Shield, 20f + 6f * perTick),
        "…and keeps regenerating every tick at the part's rate (continuous, no quiet window)",
        $"0-delay shield regen not continuous ({s.Shield}, expected {20f + 6f * perTick})"
    );
}

// ---- 4c. Under fire: a big shield outlasts a light gun, and one that is down stays down --------------
// Gat Gun 1 takes less off a Lrg Shield 1 than it recharges, so a lone Scout never gets through. Once the
// shield is down (a tenth or less) the same shots reach the hull in full.
{
    (Simulation.ShipSim target, float cap, float lost) UnderFire(float charge)
    {
        var sim = BootSim(seed: 45);
        sim.EnqueueJoin(1, team: 0, cls: FlightModel.ClassScout);
        sim.EnqueueJoin(2, team: 1, cls: FlightModel.ClassBomber);
        sim.Step();
        var gunner = sim.Ships.First(s => s.OwnerClientId == 1);
        var target = sim.Ships.First(s => s.OwnerClientId == 2);
        target.ShieldPart = sim.Content.Equipment.First(e => e.Name == "Lrg Shield 1");
        Park(gunner, default);
        Park(target, new Vec3(0f, 0f, 100f));
        float cap = target.ShieldPart.MaxStrength,
            hull = target.Health;
        target.Shield = cap * charge;
        for (int i = 0; i < 10 * Simulation.TickHz; i++)
        {
            gunner.HeldInput = new ShipInputState { Firing = true };
            sim.Step();
        }
        return (target, cap, hull - target.Health);
    }
    var (held, full, none) = UnderFire(0.5f);
    Check(
        held.ShieldDamageTick != 0 && held.Shield > full * 0.5f && none == 0f,
        $"a Lrg Shield 1 gains on a Scout's gun ({full * 0.5f} -> {held.Shield} in 10 s)",
        $"Lrg Shield under a Scout's gun: {full * 0.5f} -> {held.Shield}, hull lost {none}, last hit {held.ShieldDamageTick}"
    );
    var (broken, _, leaked) = UnderFire(0.02f);
    Check(
        leaked > 0f,
        $"the same shield when it is down lets the shots through (hull -{leaked}, shield {broken.Shield})",
        $"a shield that is down stopped everything (shield {broken.Shield})"
    );
}

// ---- 5. The weapon's multiplier against shields -------------------------------------------------
// PW AutoCan 1 (weapon-id 12 — the bomber's heavy gun) does 0.75 of its damage to a ship shield (damage.yaml).
// Firing it from a single-barrel scout (hp0 overridden to the AutoCan) so exactly one bolt lands: it must
// remove only that from the target's shield, hull untouched.
{
    const uint AutoCan1 = 12;
    var sim = BootSim(seed: 5);
    // Scout attacker with its single gun swapped to AutoCan 1; fighter target (passive).
    sim.EnqueueJoin(
        1,
        team: 0,
        cls: FlightModel.ClassScout,
        cargo: System.Array.Empty<(uint, byte)>(),
        0,
        new (byte, uint)[] { (0, AutoCan1) }
    );
    sim.EnqueueJoin(2, team: 1, cls: FlightModel.ClassFighter);
    sim.Step();
    var attacker = sim.Ships.First(s => s.OwnerClientId == 1);
    var target = sim.Ships.First(s => s.OwnerClientId == 2);
    Park(attacker, new Vec3(0f, 0f, 0f));
    Park(target, new Vec3(0f, 0f, 40f));
    var cannon = sim.Content.Weapons.First(w => w.WeaponId == AutoCan1);
    float vsShield = cannon.VsShield(target.ShieldPart);
    Check(
        Near(vsShield, 0.75f),
        $"AutoCan 1 does 0.75 of its damage to a ship shield ({vsShield})",
        $"AutoCan against a ship shield wrong ({vsShield})"
    );

    float cap = ShieldCap(sim, FlightModel.ClassFighter);
    float hullBefore = target.Health;
    float shieldBefore = target.Shield;
    bool hitSeen = false;
    for (uint i = 0; i < 40 && !hitSeen; i++)
    {
        attacker.HeldInput = new ShipInputState { Firing = true };
        sim.Step();
        if (!Near(target.Shield, shieldBefore))
            hitSeen = true;
    }
    Check(
        hitSeen
            && Near(target.Shield, cap - cannon.Damage * vsShield + AfterHitRegen(sim, target, FlightModel.ClassFighter)),
        $"AutoCan bolt took only that from the shield ({cap} -> {target.Shield}, dmg {cannon.Damage}*{vsShield})",
        $"AutoCan bolt shield damage wrong (shield {target.Shield}, expected {cap - cannon.Damage * vsShield}, hitSeen={hitSeen})"
    );
    Check(
        Near(target.Health, hullBefore),
        "hull untouched by the AutoCan bolt while the shield held",
        $"hull changed unexpectedly ({hullBefore} -> {target.Health})"
    );
}

// ---- Phase 6: Iron Coalition GAS scales bolt + missile damage by +10% (attributes ENABLED) ------
// The same AutoCan-into-fighter-shield setup as section 5, but with the Iron faction multipliers live:
// the shield delta must be GunDamage(×1.10) × the weapon's shield-mult. Proves GunDamage is applied at
// the bolt-fire seam (shooter team 0), stacking correctly with the per-weapon shield multiplier.
{
    const uint AutoCan1 = 12;
    var sim = BootSim(seed: 42, attributes: true); // Iron GAS ON
    sim.EnqueueJoin(
        1,
        team: 0,
        cls: FlightModel.ClassScout,
        cargo: System.Array.Empty<(uint, byte)>(),
        0,
        new (byte, uint)[] { (0, AutoCan1) }
    );
    sim.EnqueueJoin(2, team: 1, cls: FlightModel.ClassFighter);
    sim.Step();
    var attacker = sim.Ships.First(s => s.OwnerClientId == 1);
    var target = sim.Ships.First(s => s.OwnerClientId == 2);
    Park(attacker, new Vec3(0f, 0f, 0f));
    Park(target, new Vec3(0f, 0f, 40f));
    var cannon = sim.Content.Weapons.First(w => w.WeaponId == AutoCan1);
    float cap = ShieldCap(sim, FlightModel.ClassFighter, target.Team);
    float shieldBefore = target.Shield;
    bool hitSeen = false;
    for (uint i = 0; i < 40 && !hitSeen; i++)
    {
        attacker.HeldInput = new ShipInputState { Firing = true };
        sim.Step();
        if (!Near(target.Shield, shieldBefore))
            hitSeen = true;
    }
    float vsShield = cannon.VsShield(target.ShieldPart);
    float ironShieldHit = cannon.Damage * 1.1f * vsShield; // GunDamage ×1.10, then the shield multiplier
    Check(
        hitSeen && Near(target.Shield, cap - ironShieldHit + AfterHitRegen(sim, target, FlightModel.ClassFighter)),
        $"Iron GunDamage ×1.10: AutoCan bolt removed {ironShieldHit:F3} shield ({cannon.Damage}×1.1×{vsShield})",
        $"bolt GunDamage multiplier wrong (shield {target.Shield}, expected {cap - ironShieldHit}, hitSeen={hitSeen})"
    );
}

// A seeker into a bomber shield with Iron live: the shield delta must be MissileDamage(×1.10) × the
// warhead. Proves MissileDamage is applied at the detonation seam (team 0).
{
    var sim = BootSim(seed: 43, attributes: true); // Iron GAS ON
    JoinShip(sim, 1, team: 0, cls: FlightModel.ClassScout); // seeker-armed via the JoinShip override
    JoinShip(sim, 2, team: 1, cls: FlightModel.ClassBomber);
    sim.Step();
    var attacker = sim.Ships.First(s => s.OwnerClientId == 1);
    var target = sim.Ships.First(s => s.OwnerClientId == 2);
    Park(attacker, new Vec3(0f, 0f, 0f));
    Park(target, new Vec3(0f, 0f, 300f));
    var seeker = sim.Content.Weapons.First(w => w.WeaponId == 3);
    float ironHit = seeker.Damage * 1.1f;
    float cap = ShieldCap(sim, FlightModel.ClassBomber, target.Team);
    float hullBefore = target.Health;
    FireOneSeekerAndResolve(sim, attacker, target, seeker);
    // + any regen since the hit (see §2).
    float expect = cap - ironHit + AfterHitRegen(sim, target, FlightModel.ClassBomber);
    Check(
        ironHit < cap && target.ShieldDamageTick != 0 && Near(target.Shield, expect) && Near(target.Health, hullBefore),
        $"Iron MissileDamage ×1.10: seeker removed {ironHit:F3} shield ({seeker.Damage}×1.1), hull intact",
        $"missile MissileDamage multiplier wrong (shield {target.Shield}, expected {expect})"
    );
}

// ---- 6. ER Nanite heal: friendly hull restored, shield NEVER touched (Phase 5) -----------------
// The healing gun (weapon-id 15, is-healing) fired from a SAME-team scout at a friendly fighter must
// raise the target's HULL only — its (full) shield is untouched and no shield-hit is stamped. This
// exercises the ResolveDueShots heal branch with ShieldsEnabled on (the whole point of "bypasses").
{
    const uint Nanite1 = 15;
    var sim = BootSim(seed: 6);
    // Same-team (team 0) healer scout with its single gun swapped to the nanite, + a friendly fighter.
    sim.EnqueueJoin(
        1,
        team: 0,
        cls: FlightModel.ClassScout,
        cargo: System.Array.Empty<(uint, byte)>(),
        0,
        new (byte, uint)[] { (0, Nanite1) }
    );
    sim.EnqueueJoin(2, team: 0, cls: FlightModel.ClassFighter);
    sim.Step();
    var healer = sim.Ships.First(s => s.OwnerClientId == 1);
    var target = sim.Ships.First(s => s.OwnerClientId == 2);
    Park(healer, new Vec3(0f, 0f, 0f));
    Park(target, new Vec3(0f, 0f, 40f));
    var nanite = sim.Content.Weapons.First(w => w.WeaponId == Nanite1);
    Check(
        nanite.IsHealing && nanite.Damage > 0f,
        $"nanite is a healing gun (heal power {nanite.Damage})",
        $"nanite not healing (heal {nanite.IsHealing}, power {nanite.Damage})"
    );

    float maxHull = sim.Content.Ships.First(s => s.ClassId == FlightModel.ClassFighter).MaxHull;
    float shieldFull = target.Shield; // spawned full
    target.Health = 10f; // heavily damaged friendly
    uint shieldTickBefore = target.ShieldDamageTick;
    bool healed = false;
    for (uint i = 0; i < 60 && !healed; i++)
    {
        Park(healer, new Vec3(0f, 0f, 0f));
        Park(target, new Vec3(0f, 0f, 40f));
        healer.HeldInput = new ShipInputState { Firing = true };
        sim.Step();
        if (target.Health > 10f)
            healed = true;
    }
    Check(
        healed && target.Health <= maxHull,
        $"nanite bolt restored the friendly's hull (10 -> {target.Health}, max {maxHull})",
        $"nanite failed to heal the friendly (healed={healed}, health {target.Health})"
    );
    Check(
        Near(target.Shield, shieldFull) && target.ShieldDamageTick == shieldTickBefore,
        $"heal bypassed the shield entirely (shield {shieldFull} untouched, no shield-hit stamp)",
        $"heal disturbed the shield (shield {target.Shield} vs {shieldFull}, tick {target.ShieldDamageTick} vs {shieldTickBefore})"
    );
}

// ---- 7. Nanite heal clamps at MaxHull (never overshoots) ---------------------------------------
{
    const uint Nanite1 = 15;
    var sim = BootSim(seed: 7);
    sim.EnqueueJoin(
        1,
        team: 0,
        cls: FlightModel.ClassScout,
        cargo: System.Array.Empty<(uint, byte)>(),
        0,
        new (byte, uint)[] { (0, Nanite1) }
    );
    sim.EnqueueJoin(2, team: 0, cls: FlightModel.ClassFighter);
    sim.Step();
    var healer = sim.Ships.First(s => s.OwnerClientId == 1);
    var target = sim.Ships.First(s => s.OwnerClientId == 2);
    Park(healer, new Vec3(0f, 0f, 0f));
    Park(target, new Vec3(0f, 0f, 40f));

    float maxHull = sim.Content.Ships.First(s => s.ClassId == FlightModel.ClassFighter).MaxHull;
    target.Health = maxHull - 5f; // deficit (5) far below one bolt's heal power, so one hit clamps
    bool healed = false;
    for (uint i = 0; i < 60 && !healed; i++)
    {
        Park(healer, new Vec3(0f, 0f, 0f));
        Park(target, new Vec3(0f, 0f, 40f));
        healer.HeldInput = new ShipInputState { Firing = true };
        sim.Step();
        if (target.Health > maxHull - 5f)
            healed = true;
    }
    Check(
        healed && Near(target.Health, maxHull),
        $"heal clamps exactly at MaxHull ({maxHull}), never overshoots",
        $"heal clamp wrong (healed={healed}, health {target.Health}, expected {maxHull})"
    );
}

// ---- 8. Enemy hit by a nanite bolt takes ZERO effect (no damage, no shield change) --------------
{
    const uint Nanite1 = 15;
    var sim = BootSim(seed: 8);
    sim.ShieldsEnabled = false; // isolate hull; no shield regen noise (the enemy takes ZERO effect)
    // team-0 nanite scout vs a team-1 ENEMY fighter — the server never targets an enemy with a heal
    // bolt, so its hull AND shield stay exactly as set.
    sim.EnqueueJoin(
        1,
        team: 0,
        cls: FlightModel.ClassScout,
        cargo: System.Array.Empty<(uint, byte)>(),
        0,
        new (byte, uint)[] { (0, Nanite1) }
    );
    sim.EnqueueJoin(2, team: 1, cls: FlightModel.ClassFighter);
    sim.Step();
    var attacker = sim.Ships.First(s => s.OwnerClientId == 1);
    var enemy = sim.Ships.First(s => s.OwnerClientId == 2);
    Park(attacker, new Vec3(0f, 0f, 0f));
    Park(enemy, new Vec3(0f, 0f, 40f));
    enemy.Health = 60f;
    enemy.Shield = 0f; // popped: any leaked damage would land straight on the hull
    for (uint i = 0; i < 60; i++)
    {
        Park(attacker, new Vec3(0f, 0f, 0f));
        Park(enemy, new Vec3(0f, 0f, 40f));
        attacker.HeldInput = new ShipInputState { Firing = true };
        sim.Step();
    }
    Check(
        Near(enemy.Health, 60f) && Near(enemy.Shield, 0f),
        "enemy struck by nanite bolts takes zero effect (hull 60 + shield 0 unchanged)",
        $"nanite affected an enemy (health {enemy.Health} exp 60, shield {enemy.Shield} exp 0)"
    );
}

// ---- 9. Regression: a NORMAL gun still damages an enemy through the heal branch -----------------
{
    var sim = BootSim(seed: 9);
    // Plain scout (authored gat-gun-1, not healing) vs a team-1 enemy — must still deal hull damage.
    sim.EnqueueJoin(1, team: 0, cls: FlightModel.ClassScout);
    sim.EnqueueJoin(2, team: 1, cls: FlightModel.ClassFighter);
    sim.Step();
    var attacker = sim.Ships.First(s => s.OwnerClientId == 1);
    var enemy = sim.Ships.First(s => s.OwnerClientId == 2);
    Park(attacker, new Vec3(0f, 0f, 0f));
    Park(enemy, new Vec3(0f, 0f, 40f));
    enemy.Shield = 0f; // isolate hull damage
    float before = enemy.Health;
    bool hit = false;
    for (uint i = 0; i < 40 && !hit; i++)
    {
        Park(attacker, new Vec3(0f, 0f, 0f));
        Park(enemy, new Vec3(0f, 0f, 40f));
        attacker.HeldInput = new ShipInputState { Firing = true };
        sim.Step();
        if (enemy.Health < before)
            hit = true;
    }
    Check(
        hit && enemy.Health < before,
        $"a normal gun still damages the enemy ({before} -> {enemy.Health})",
        $"normal gun stopped dealing damage (health {enemy.Health}, was {before})"
    );
}

StationShieldTests.Run(stockPath, worldPath, Check);

Console.WriteLine(failures == 0 ? "\nALL SHIELD TESTS PASSED" : $"\n{failures} SHIELD TEST(S) FAILED");
return failures == 0 ? 0 : 1;
