// AutopilotTest — guards the SERVER-side player autopilot (WP1): the synthesized-input navigation a
// player engages via MsgSetAutopilot. It boots the real Simulation from the live content bundle
// (server/content/core, copied next to the test binary — same seam as AlephTest/RescueTest) and
// drives it tick-by-tick with Step(), PIGs/shields/fog OFF so nothing but the ships under test moves.
//
// Autopilot is synthesized at InputFor for a player-owned ship whose ApEngaged is set. It reuses the
// shared AutoSteer geometry (float-identical to the PIG brain) with the PIG tuning (PigStandoff=90,
// PigTurnGain). Kinds: 0 ship (follow at standoff, never auto-fires), 1 base (friendly→dock door,
// enemy→standoff+arrive), 2 rock (standoff+arrive), 3 waypoint (arrive). A manual stick input
// disengages (cruise control); death/dock/target-gone disengage.
//
// Approaches use AutoSteer.ApproachPoint (Issue 2): physics-based braking derived from the flight
// model — full thrust until the model's stopping distance (retro + linear drag) reaches the arrival
// shell, then throttle 0 so the ship settles AT the shell instead of ramming through it.
//
// The friendly base is now a proper docking maneuver (WP1, server-only Transit -> Align -> Creep state
// machine in Simulation.DockApproach): decelerate to a standoff point outside the door, turn+roll onto
// the door, then creep down the corridor until the collision-pass dock trigger fires — routing AROUND
// the base sphere when the door is occluded. Scenarios 5/5b/5c guard that behaviour, and they first
// assert BaseDockFaces.Length >= 1 as a loud proof the real ic_garrison.glb loaded (CI without
// client/assets must fail here, not silently take the modelless full-thrust fallback). The stock
// garrison authors TWO quad-face doors on OPPOSING faces, so the occluded-start scenarios have to be
// broadside to both, and the door geometry they assert against is the one the maneuver itself pinned.
//
// Scenarios:
//   1. Waypoint: fly to an in-sector waypoint → distance falls, ship brakes, settles in the standoff
//      band, does NOT fly through (bounded overshoot), ApEngaged flips false.
//   2. Manual override: engaged, then a Yaw=1 input → next tick disengages and the ship flies the stick.
//   3. Enemy-ship follow: closes to standoff and keeps station (stays engaged), never fires, never rams
//      a static target (per-tick gap floor).
//   4. Enemy base: arrives at standoff and disengages, never intersecting the base radius on any tick.
//   4b. Rock: brakes to standoff without ever intersecting the rock radius (no ram), then disengages.
//   5. Friendly base: straight-on start — decelerates to a standoff pause outside the door, turns to
//      face + rolls onto the door up-axis, then creeps in slow (impact speed low, not a ~160 u/s ram)
//      and docks (ship removed / owner returned to spawn).
//   5b. Friendly base occluded start: start broadside, with EVERY door behind the hull → detours
//      AROUND the base sphere (never entering the authored COL_ hull) before the terminal approach,
//      then aligns and creeps in slow rather than sliding through the door in Transit.
//   5c. Friendly base override + re-engage: engage on an occluded start, a manual yaw disengages
//      mid-dock, then a fresh engage resets the dock phase/door and the ship still docks.
//   5d. Slow turners: a Bomber (garrison, shipyard) and a Devastator (shipyard) dock from every side, and
//      with an asteroid on the way in. The scenarios above fly a Scout, which turns too fast to show an
//      approach that thrusts before the nose is round.
//   6. Aleph transit: waypoint in an adjacent sector → the ship warps (SectorId changes) then arrives.
//   7. Avoidance: a rock planted on the line to the waypoint → the ship never intersects it and still arrives.
//      7a. The edge of the biggest rock allowed is solid.
//   8. Determinism: the same waypoint scenario twice → bit-identical final position.
//   9. Target-loss: engaged on an enemy ship, then kill it → disengages.
//   10. Multi-hop: a waypoint two sectors away → through both gates.
//   11. Fog: only links the team knows are used; no known route → disengages and says so.

using System.Linq;
using SimServer.Content;
using SimServer.Sim;
using StellarAllegiance.Shared;
using static StellarAllegiance.Shared.Vec3;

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

// An unregistered sector id: a clean, boundless, asteroid- and base-free patch of space (see AlephTest)
// so autopilot ships fly a rock-free line and never wander into a base's docking cone.
const uint EmptySector = 999;
const float Standoff = 90f; // PigStandoff (world.yaml ai.standoff) — the autopilot standoff radius

Simulation BootSim(ulong seed)
{
    var content = ContentLoader.Load(stockPath, worldPath);
    content.Start.BaseTechs.Add("supremacy-1"); // unlock the Enh Fighter hull (gated since Phase 4) — spawned in these scenarios
    var world = new World(seed, content.World, content.Bases[0].MaxHealth, content.Start, content.Ships);
    var sim = new Simulation(world, content);
    sim.PigsEnabled = false;
    sim.MinersEnabled = false; // isolate from the auto-seeded team miner (mirrors PigsEnabled)
    sim.ShieldsEnabled = false;
    sim.FogEnabled = false; // no radar-visibility gate on autopilot ship targeting (FogTest covers fog)
    sim.StartMatch();
    return sim;
}

// Drop a ship at a fixed pose (identity rotation → local +Z forward), zero velocity.
void PlaceAt(Simulation.ShipSim s, uint sector, Vec3 pos)
{
    s.SectorId = sector;
    s.State.Pos = pos;
    s.State.Vel = new Vec3(0f, 0f, 0f);
    s.State.Rot = Quat.Identity;
    s.State.AngVel = new Vec3(0f, 0f, 0f);
}

// Spawn one player ship for `client` on `team` and return it (spawned at its team base after one step).
Simulation.ShipSim Spawn(Simulation sim, int client, byte team, byte cls)
{
    sim.EnqueueJoin(client, team: team, cls: cls);
    sim.Step();
    return sim.Ships.First(s => s.OwnerClientId == client);
}

float Dist(Vec3 a, Vec3 b) => (a - b).Length();

// ---- 1. Waypoint: approach, brake, settle in the standoff band, disengage --------------------------
{
    var sim = BootSim(seed: 1);
    var ship = Spawn(sim, 1, team: 0, cls: FlightModel.ClassScout);
    var wp = new Vec3(0f, 0f, 500f);
    PlaceAt(ship, EmptySector, new Vec3(0f, 0f, 0f));
    sim.EnqueueSetAutopilot(1, mode: 1, kind: 3, id: 0, sector: EmptySector, pos: wp);
    sim.Step(); // drain engage

    float startDist = Dist(ship.State.Pos, wp);
    float prevDist = startDist;
    float maxSpeed = 0f;
    float minDist = startDist;
    float maxOvershoot = 0f; // furthest the ship ever travels PAST the waypoint along the approach axis
    Vec3 approachDir = new Vec3(0f, 0f, 1f); // start=origin, wp=+Z: the unit approach direction
    bool everWentBackward = false;
    for (int i = 0; i < 600 && ship.ApEngaged; i++)
    {
        sim.Step();
        float d = Dist(ship.State.Pos, wp);
        maxSpeed = MathF.Max(maxSpeed, ship.State.Vel.Length());
        minDist = MathF.Min(minDist, d);
        // Signed progress past the waypoint: (pos - wp)·approachDir > 0 means the ship flew through it.
        Vec3 past = ship.State.Pos - wp;
        float beyond = past.X * approachDir.X + past.Y * approachDir.Y + past.Z * approachDir.Z;
        if (beyond > maxOvershoot)
            maxOvershoot = beyond;
        if (d > prevDist + 5f) // allowed a little jitter, but no gross backtracking
            everWentBackward = true;
        prevDist = d;
    }

    Check(!ship.ApEngaged, "waypoint: autopilot disengaged on arrival", "waypoint: never disengaged (never arrived)");
    Check(
        minDist <= Standoff * 1.2f,
        $"waypoint: ship reached the standoff band (min {minDist:0.0} <= {Standoff * 1.2f:0.0})",
        $"waypoint: ship never entered the standoff band (min dist {minDist:0.0})"
    );
    Check(
        ship.State.Vel.Length() < 2f,
        $"waypoint: ship braked to a stop (final speed {ship.State.Vel.Length():0.00})",
        $"waypoint: ship did not brake (final speed {ship.State.Vel.Length():0.0})"
    );
    // Physics braking (Issue 2): the ship must NOT fly through the waypoint and ram out the far side —
    // it should decelerate and settle at/just short of it. Allow only a small overshoot (well under the
    // arrival band); a pre-fix AttackPoint approach blew ~hundreds of units past before turning back.
    Check(
        maxOvershoot < 20f,
        $"waypoint: ship braked without flying through (max overshoot {maxOvershoot:0.0} < 20)",
        $"waypoint: ship overshot the waypoint (flew {maxOvershoot:0.0} past it before braking)"
    );
    Check(
        maxSpeed > 5f && !everWentBackward,
        $"waypoint: distance fell monotonically-ish (max speed {maxSpeed:0.0})",
        "waypoint: distance did not fall monotonically-ish"
    );
}

// ---- 2. Manual override: a real stick input disengages and the ship flies the pilot ----------------
{
    var sim = BootSim(seed: 2);
    var ship = Spawn(sim, 1, team: 0, cls: FlightModel.ClassScout);
    PlaceAt(ship, EmptySector, new Vec3(0f, 0f, 0f));
    sim.EnqueueSetAutopilot(1, mode: 1, kind: 3, id: 0, sector: EmptySector, pos: new Vec3(0f, 0f, 500f));
    sim.Step();
    Check(ship.ApEngaged, "override: autopilot engaged before the stick input", "override: autopilot failed to engage");

    // A real pilot input (unstamped → applied as HeldInput on drain) with a hard yaw = a manual override.
    sim.EnqueueSetAutopilot(1, mode: 1, kind: 3, id: 0, sector: EmptySector, pos: new Vec3(0f, 0f, 500f)); // still engaged
    sim.EnqueueInput(1, tick: 0, input: new ShipInputState { Yaw = 1f });
    sim.Step();

    Check(
        !ship.ApEngaged,
        "override: a hard-yaw stick input disengaged autopilot",
        "override: autopilot did not disengage on manual input"
    );
    Check(
        MathF.Abs(ship.State.AngVel.Y) > 0.01f && ship.HeldInput.Yaw == 1f,
        "override: the ship flew the pilot's input after disengage (yaw applied)",
        "override: the pilot's input did not take effect after disengage"
    );
}

// ---- 2b. A held throttle doesn't cancel the autopilot it was engaged under -------------------------
{
    var sim = BootSim(seed: 2);
    var ship = Spawn(sim, 1, team: 0, cls: FlightModel.ClassScout);
    PlaceAt(ship, EmptySector, new Vec3(0f, 0f, 0f));
    sim.EnqueueInput(1, tick: 0, input: new ShipInputState { Thrust = 0.8f });
    sim.Step();
    sim.EnqueueSetAutopilot(1, mode: 1, kind: 3, id: 0, sector: EmptySector, pos: new Vec3(0f, 0f, 500f));
    for (int i = 0; i < 5; i++) // the throttle's last inputs are still on their way
        sim.Step();
    bool kept = ship.ApEngaged;
    sim.EnqueueInput(1, tick: 0, input: default);
    sim.Step();
    sim.EnqueueInput(1, tick: 0, input: new ShipInputState { Thrust = 0.8f });
    sim.Step();
    Check(
        kept && !ship.ApEngaged,
        "held throttle: engaging under it holds; throttle after a neutral stick takes over",
        $"held throttle: engaged after engage={kept}, after a fresh throttle={ship.ApEngaged}"
    );
}

// ---- 3. Enemy-ship follow: close to standoff, keep station, never fire ------------------------------
{
    var sim = BootSim(seed: 3);
    var ship = Spawn(sim, 1, team: 0, cls: FlightModel.ClassScout);
    var enemy = Spawn(sim, 2, team: 1, cls: FlightModel.ClassFighter);
    // Hold the target well ahead so the follow ship settles at standoff without ramming it (a ram is
    // legitimate physics, but it would muddy the "never auto-fires" signal below).
    var enemyPos = new Vec3(0f, 0f, 900f);
    PlaceAt(ship, EmptySector, new Vec3(0f, 0f, 0f));
    PlaceAt(enemy, EmptySector, enemyPos);
    sim.EnqueueSetAutopilot(1, mode: 1, kind: 0, id: enemy.ShipId, sector: 0, pos: default);
    sim.Step();

    // A ship target has NO arrival-disengage (autopilot follows indefinitely) — so across the whole
    // window the ship must stay engaged AND at some point close to the standoff band. (Pinning the
    // target's velocity to zero makes exact station-keeping a ram-bounce limit cycle, so we assert the
    // two robust properties — engaged throughout + closed to the band — not a frozen final gap.)
    bool stayedEngaged = true;
    float minGap = float.PositiveInfinity;
    for (int i = 0; i < 600; i++)
    {
        PlaceAt(enemy, EmptySector, enemyPos); // hold the target still (isolate the follow geometry)
        sim.Step();
        if (!ship.ApEngaged)
            stayedEngaged = false;
        minGap = MathF.Min(minGap, Dist(ship.State.Pos, enemyPos));
    }

    Check(
        stayedEngaged && ship.ApEngaged,
        "follow: autopilot follows the enemy indefinitely (stays engaged)",
        "follow: autopilot disengaged while following an enemy ship"
    );
    Check(
        minGap <= Standoff * 1.5f,
        $"follow: ship closed to the standoff band (min gap {minGap:0.0})",
        $"follow: ship never closed to standoff (min gap {minGap:0.0})"
    );
    // Issue 2: a static target must not be RAMMED — physics braking arrests the closing speed at the
    // standoff shell, so the ship never collides. (Pre-fix, AttackPoint's coast/reverse schedule
    // overshot and rammed a static target down to a near-zero gap.) Floor well above the ShipRadius.
    Check(
        minGap > 40f,
        $"follow: never collided with the static target (min gap {minGap:0.0} > 40)",
        $"follow: rammed the static target (min gap {minGap:0.0} <= 40)"
    );
    // The autopilot never pulls a trigger — the follow ship's fire cadence stamps stay pristine
    // (no player held Firing/Firing2, so TryFire/TryFireMissile were never called on it).
    Check(
        ship.LastFireTick == 0 && ship.LastMissileTick == 0,
        "follow: autopilot never fired on the target (no gun or missile ever discharged)",
        $"follow: the autopilot ship fired unprompted (gun tick {ship.LastFireTick}, missile tick {ship.LastMissileTick})"
    );
}

// ---- 4. Enemy base: arrive at standoff and disengage -----------------------------------------------
{
    var sim = BootSim(seed: 4);
    var ship = Spawn(sim, 1, team: 0, cls: FlightModel.ClassScout);
    var enemyBase = sim.World.Bases.First(b => b.Team == 1);
    // Place the ship in the enemy base's sector, a short clear-ish hop out from the base.
    PlaceAt(ship, enemyBase.SectorId, enemyBase.Pos + new Vec3(0f, 0f, 420f));
    sim.EnqueueSetAutopilot(1, mode: 1, kind: 1, id: enemyBase.Id, sector: 0, pos: default);
    sim.Step();

    float baseMinGap = float.PositiveInfinity;
    for (int i = 0; i < 1500 && ship.ApEngaged; i++)
    {
        sim.Step();
        baseMinGap = MathF.Min(baseMinGap, Dist(ship.State.Pos, enemyBase.Pos));
    }
    float gap = Dist(ship.State.Pos, enemyBase.Pos);

    Check(
        !ship.ApEngaged,
        "enemy base: autopilot disengaged on arrival at standoff",
        "enemy base: never arrived/disengaged"
    );
    Check(
        ship.Alive && gap > World.BaseRadius,
        $"enemy base: ship stood off the base (gap {gap:0.0} > radius {World.BaseRadius})",
        $"enemy base: ship did not hold standoff (gap {gap:0.0}, alive {ship.Alive})"
    );
    // Issue 2: the braking approach never intersects the base collision radius on ANY tick — it brakes
    // to the standoff shell instead of ramming through it.
    Check(
        baseMinGap > World.BaseRadius,
        $"enemy base: never rammed the base (min gap {baseMinGap:0.0} > radius {World.BaseRadius})",
        $"enemy base: rammed the base (min gap {baseMinGap:0.0} <= radius {World.BaseRadius})"
    );
}

// ---- 4b. Rock approach: brake to standoff without ever intersecting the rock, then disengage --------
{
    var sim = BootSim(seed: 44);
    var ship = Spawn(sim, 1, team: 0, cls: FlightModel.ClassScout);
    PlaceAt(ship, EmptySector, new Vec3(0f, 0f, 0f));
    // A big rock straight ahead; engage on it (kind 2) and brake to standoff — never ram it.
    var rock = sim.World.AddRockForTest(EmptySector, new Vec3(0f, 0f, 700f), radius: 60f);
    sim.EnqueueSetAutopilot(1, mode: 1, kind: 2, id: rock.Id, sector: EmptySector, pos: default);
    sim.Step();

    float rockMinGap = float.PositiveInfinity;
    for (int i = 0; i < 1200 && ship.ApEngaged; i++)
    {
        sim.Step();
        rockMinGap = MathF.Min(rockMinGap, Dist(ship.State.Pos, rock.Pos));
    }
    float rockGap = Dist(ship.State.Pos, rock.Pos);

    Check(
        rockMinGap > rock.Radius,
        $"rock: braking approach never intersected the rock (min gap {rockMinGap:0.0} > radius {rock.Radius})",
        $"rock: the ship rammed the rock (min gap {rockMinGap:0.0} <= radius {rock.Radius})"
    );
    Check(
        !ship.ApEngaged && rockGap <= rock.Radius + Standoff * 1.3f && ship.State.Vel.Length() < 3f,
        $"rock: arrived at standoff and stopped (gap {rockGap:0.0}, speed {ship.State.Vel.Length():0.00})",
        $"rock: did not settle at standoff (engaged {ship.ApEngaged}, gap {rockGap:0.0}, speed {ship.State.Vel.Length():0.0})"
    );
}

// ---- 5. Friendly base: straight-on start — decelerate, turn+roll, creep in, dock -------------------
{
    var sim = BootSim(seed: 5);
    var ship = Spawn(sim, 1, team: 0, cls: FlightModel.ClassScout);
    var homeBase = sim.World.Bases.First(b => b.Team == 0);
    ulong shipId = ship.ShipId;

    // Loud guard: the real ic_garrison.glb must have parsed at least one docking door. Without one (CI
    // missing client/assets) the friendly branch silently takes the modelless full-thrust fallback and
    // the maneuver assertions below become meaningless — so fail HERE, loudly, first. Deliberately
    // NOT an exact count: doors are now quad-face (parsed in fives of HP_DockingEntrance markers) and
    // the stock garrison authors TWO of them — the count is content, the "assets loaded" proof is not.
    Check(
        sim.World.BaseDockFaces.Length >= 1,
        $"friendly base: ic_garrison.glb loaded with parsed docking doors (BaseDockFaces.Length {sim.World.BaseDockFaces.Length})",
        $"friendly base: no docking door parsed (BaseDockFaces.Length {sim.World.BaseDockFaces.Length} — assets not loaded?)"
    );

    // Door world geometry, derived from the booted sim (identity-oriented base: doorW = base.Pos + Center).
    var f = sim.World.BaseDockFaces[0];
    Vec3 basePos = homeBase.Pos;
    Vec3 doorW = basePos + f.Center;
    Vec3 pstand = doorW - f.Normal * 25f; // standoff point, 25 = ai dock-standoff default

    // Straight-on start: 300 u out from the door along the (outward) approach axis.
    PlaceAt(ship, homeBase.SectorId, doorW - f.Normal * 300f);
    sim.EnqueueSetAutopilot(1, mode: 1, kind: 1, id: homeBase.Id, sector: 0, pos: default);
    sim.Step();

    // With more than one door the maneuver picks its own (nearest standoff point, detour-penalized) and
    // pins it for the engagement. This scenario's assertions are all door-0 geometry, so prove it chose
    // the door we lined up on rather than silently measuring the wrong one.
    Check(
        ship.ApDockDoor == 0,
        "friendly base: the maneuver picked the door the ship was lined up on (door 0)",
        $"friendly base: the maneuver picked door {ship.ApDockDoor}, not the door 0 the start was lined up on"
    );

    bool docked = false;
    bool sawStandoffPause = false; // some tick paused near the standoff point (decelerated to arrive, not ram)
    float maxFacing = 0f; // best nose (local +Z) alignment with the door's inward normal
    float maxUpAlign = 0f; // best roll alignment onto a door in-plane axis (sampled only while facing)
    float lastSpeed = 0f; // speed on the final tick before the ship is removed (impact speed)
    byte lastPhase = 0; // ApDockPhase on the final tick — the dock must fire FROM Creep (2)
    float minPocketGap = float.PositiveInfinity; // pre-Creep along-normal gap to the door plane while inside the door column
    for (int i = 0; i < 1500 && !docked; i++)
    {
        sim.Step();
        if (!sim.Ships.Any(s => s.ShipId == shipId))
        {
            docked = true;
            break;
        }
        Vec3 pos = ship.State.Pos;
        float speed = ship.State.Vel.Length();
        lastSpeed = speed;
        lastPhase = ship.ApDockPhase;
        Vec3 fwd = ship.State.Rot.Rotate(new Vec3(0f, 0f, 1f));
        float facing = Dot(fwd, f.Normal);
        maxFacing = MathF.Max(maxFacing, facing);
        // The Transit approach (AutoSteer.ApproachPoint) brakes to rest ~ApBrakeMargin (16 u) short of
        // the standoff point, so the near-stopped pause physically occurs at ≈16 u — use 18 (just above
        // that margin), not the plan's provisional 15 which sits below the sim's actual brake distance.
        if (Dist(pos, pstand) < 18f && speed < 3f)
            sawStandoffPause = true;
        if (facing > 0.98f)
        {
            Vec3 up = ship.State.Rot.Rotate(new Vec3(0f, 1f, 0f));
            float upAlign = MathF.Max(MathF.Abs(Dot(up, f.U)), MathF.Abs(Dot(up, f.V)));
            maxUpAlign = MathF.Max(maxUpAlign, upAlign);
        }
        // Overshoot guard: before Creep, the ship must never barrel down the door COLUMN past the
        // standoff pocket (gap measured OUTSIDE the plane; pstand sits at 25, the dock trigger at 9).
        Vec3 rel = pos - doorW;
        float along = Dot(rel, f.Normal);
        Vec3 lat = rel - f.Normal * along;
        if (
            ship.ApDockPhase < 2
            && MathF.Abs(Dot(lat, f.U)) <= f.Eu + World.ShipRadius
            && MathF.Abs(Dot(lat, f.V)) <= f.Ev + World.ShipRadius
        )
            minPocketGap = MathF.Min(minPocketGap, -along);
    }

    Check(
        docked,
        "friendly base: autopilot flew the ship home and it docked (removed from the world)",
        "friendly base: the ship never docked"
    );
    Check(
        !sim.Ships.Any(s => s.OwnerClientId == 1),
        "friendly base: the docked player was returned to the spawn menu",
        "friendly base: the player still owns a flying ship after docking"
    );
    // Decelerate-to-arrive: the ship pauses near-stopped at the standoff point instead of barreling in.
    Check(
        sawStandoffPause,
        "friendly base: paused near-stopped at the door standoff point (decelerated to arrive)",
        "friendly base: never paused at the standoff point (no deceleration phase)"
    );
    // Turn-to-face: the nose comes onto the door's inward normal during Align/Creep.
    Check(
        maxFacing > 0.99f,
        $"friendly base: turned to face the door (max facing dot {maxFacing:0.000} > 0.99)",
        $"friendly base: never turned to face the door (max facing dot {maxFacing:0.000})"
    );
    // Roll alignment: ship "up" rolls onto the door's up-axis (guards FaceAndRoll's roll sign).
    Check(
        maxUpAlign > 0.95f,
        $"friendly base: rolled onto the door up-axis (max up-align {maxUpAlign:0.000} > 0.95)",
        $"friendly base: never rolled onto the door up-axis (max up-align {maxUpAlign:0.000})"
    );
    // Creep-in: docks at a gentle speed, not the old ~160 u/s hull slam.
    Check(
        lastSpeed < 40f,
        $"friendly base: crept in and docked slowly (impact speed {lastSpeed:0.0} < 40)",
        $"friendly base: slammed the dock hot (impact speed {lastSpeed:0.0})"
    );
    // The dock must fire FROM the Creep phase — docking by sliding through the trigger during
    // Transit means the maneuver overshot the standoff point instead of stopping to align.
    Check(
        lastPhase == 2,
        "friendly base: docked from the Creep phase (full maneuver, not a transit slide)",
        $"friendly base: docked from phase {lastPhase}, not Creep — overshot the standoff maneuver"
    );
    Check(
        minPocketGap > 10f,
        $"friendly base: never overshot the standoff into the door pocket before Creep (min plane gap {minPocketGap:0.0} > 10)",
        $"friendly base: overshot toward the door before aligning (min plane gap {minPocketGap:0.0} <= 10)"
    );
}

// ---- 5b. Friendly base occluded start: detour AROUND the base, then dock ---------------------------
// The stock garrison authors TWO quad-face docking doors on OPPOSING faces (inward normals ≈ ±Z), so
// "the far side of door 0" is simply the front of door 1 — a clear straight-in run with no detour at
// all. An occluded start has to be BROADSIDE: off both door axes, so EVERY door's standoff point sits
// behind the padded hull sphere and the maneuver has to ride the clearance ring around. Each case
// self-guards that premise (below) before asserting the detour, so a re-doored/re-baked base that
// reopens line-of-sight fails loudly here instead of silently degrading into a straight-in approach.
// The OBLIQUE start rides the ring the longest and clears line-of-sight to the standoff point at the
// last moment — the geometry where a late throttle cut overshoots the standoff point into the door
// pocket (the MaxArrestableSpeed governor on the arc is what keeps the handoff speed stoppable).
//
// Server dock geometry this scenario mirrors (Simulation.ApDock*): the standoff point sits
// DockStandoff outside the door plane, and Transit's line-of-sight test blocks on the base sphere
// padded by DockHullMargin, excusing the last DockLosSlack of the segment (the terminal door pocket).
const float DockStandoff = 25f; // ai.dock-standoff (ApDockStandoff)
const float DockHullMargin = 10f; // ApDockHullMargin
const float DockLosSlack = 35f; // ApDockLosSlack
foreach (
    var (label, seed, offset) in new (string, ulong, Func<DockFace, Vec3>)[]
    {
        // Offsets are built from door 0's IN-PLANE axes (U/V, both ⊥ its normal) so they stay broadside to
        // a pair of opposed doors however the mesh happens to be oriented.
        ("broadside", 55, face => face.V * 300f),
        ("oblique", 56, face => face.V * 240f - face.U * 180f),
    }
)
{
    var sim = BootSim(seed: seed);
    var ship = Spawn(sim, 1, team: 0, cls: FlightModel.ClassScout);
    var homeBase = sim.World.Bases.First(b => b.Team == 0);
    ulong shipId = ship.ShipId;
    byte baseType = homeBase.BaseTypeId;
    DockFace[] faces = sim.World.BaseDockFacesOf(baseType);
    ConvexHull[] subHulls = sim.World.BaseSubHullsOf(baseType); // authored COL_ parts, base-local (identity-oriented)
    Vec3 basePos = homeBase.Pos;

    Vec3 start = basePos + offset(faces[0]);
    PlaceAt(ship, homeBase.SectorId, start);

    // Premise guard: from this start EVERY door's standoff point is behind the padded base sphere, so
    // the maneuver has no clear line to any of them and must route around — exactly the same test
    // Transit/SelectDockDoor run. Without this the scenario can silently become a straight-in approach.
    bool everyDoorOccluded = faces.All(face =>
        AutoSteer.SegmentEntersSphere(
            start,
            basePos + face.Center - face.Normal * DockStandoff,
            basePos,
            World.BaseRadius + DockHullMargin,
            DockLosSlack
        )
    );
    Check(
        everyDoorOccluded,
        $"friendly base occluded ({label}): every docking door starts behind the hull (the run must detour)",
        $"friendly base occluded ({label}): a door has clear line-of-sight from the start — this is no longer a detour scenario"
    );

    sim.EnqueueSetAutopilot(1, mode: 1, kind: 1, id: homeBase.Id, sector: 0, pos: default);
    sim.Step();

    // The maneuver chooses its own door (nearest standoff point, detour-penalized when occluded) and
    // pins it for the whole engagement — read that choice back instead of assuming door 0, or the
    // terminal-approach cutoff below lands on the wrong door and the detour check measures the creep.
    int door = ship.ApDockDoor;
    Check(
        door >= 0 && door < faces.Length,
        $"friendly base occluded ({label}): the maneuver pinned a docking door (door {door} of {faces.Length})",
        $"friendly base occluded ({label}): no docking door pinned (ApDockDoor {door}, {faces.Length} doors)"
    );
    DockFace f = faces[door < 0 || door >= faces.Length ? 0 : door];
    Vec3 doorW = basePos + f.Center;
    Vec3 pstand = doorW - f.Normal * DockStandoff;

    bool docked = false;
    bool enteredTerminal = false; // first tick the ship comes within 60 of the CHOSEN door's standoff point
    float minCenterGap = float.PositiveInfinity; // closest the ship gets to the base CENTRE before terminal
    float maxHullPen = 0f; // deepest the ship's collision sphere ever sits inside an authored sub-hull
    float lastSpeed = 0f;
    byte lastPhase = 0; // ApDockPhase on the final tick — the dock must fire FROM Creep (2)
    float minPocketGap = float.PositiveInfinity; // pre-Creep along-normal gap to the plane inside the door column
    for (int i = 0; i < 2500 && !docked; i++)
    {
        sim.Step();
        if (!sim.Ships.Any(s => s.ShipId == shipId))
        {
            docked = true;
            break;
        }
        Vec3 pos = ship.State.Pos;
        lastSpeed = ship.State.Vel.Length();
        lastPhase = ship.ApDockPhase;
        if (!enteredTerminal && Dist(pos, pstand) < 60f)
            enteredTerminal = true;
        // Only sample the detour leg: once in the terminal approach the ship legitimately closes on the hull.
        if (!enteredTerminal)
            minCenterGap = MathF.Min(minCenterGap, Dist(pos, basePos));
        // Real-geometry clearance, sampled on EVERY tick (detour and terminal alike): the base bakes
        // SOLID (no dock-corridor carve) and the dock trigger removes the ship the instant it reaches
        // the door window, so the ship's collision sphere should never end a tick inside an authored
        // COL_ part. This is the check the coarse centre-gap sphere can't make.
        Vec3 local = pos - basePos;
        foreach (var hull in subHulls)
            if (hull.ResolveSphere(local, World.ShipRadius, out _, out float pen))
                maxHullPen = MathF.Max(maxHullPen, pen);
        // Overshoot guard (same as scenario 5): pre-Creep, never deep into the door column pocket.
        Vec3 rel = pos - doorW;
        float along = Dot(rel, f.Normal);
        Vec3 lat = rel - f.Normal * along;
        if (
            ship.ApDockPhase < 2
            && MathF.Abs(Dot(lat, f.U)) <= f.Eu + World.ShipRadius
            && MathF.Abs(Dot(lat, f.V)) <= f.Ev + World.ShipRadius
        )
            minPocketGap = MathF.Min(minPocketGap, -along);
    }

    Check(
        docked,
        $"friendly base occluded ({label}): detoured around the base and docked (removed from the world)",
        $"friendly base occluded ({label}): the ship never docked"
    );
    Check(
        !sim.Ships.Any(s => s.OwnerClientId == 1),
        $"friendly base occluded ({label}): the docked player was returned to the spawn menu",
        $"friendly base occluded ({label}): the player still owns a flying ship after docking"
    );
    // Detour proof: on the whole approach leg (before the chosen door's terminal corridor) it stayed
    // outside the base sphere — it routed AROUND the hull rather than plowing/bouncing straight through.
    Check(
        minCenterGap > World.BaseRadius,
        $"friendly base occluded ({label}): kept clear of the base sphere on the detour (min centre gap {minCenterGap:0.0} > radius {World.BaseRadius})",
        $"friendly base occluded ({label}): cut through the base sphere (min centre gap {minCenterGap:0.0} <= radius {World.BaseRadius})"
    );
    // Hull proof: the sphere test above is a coarse envelope; this one is the real baked geometry.
    Check(
        maxHullPen <= 0f,
        $"friendly base occluded ({label}): never entered the base's authored collision hull on any tick",
        $"friendly base occluded ({label}): the ship clipped the base hull (max penetration {maxHullPen:0.00} into a COL_ part)"
    );
    Check(
        lastSpeed < 40f,
        $"friendly base occluded ({label}): crept in and docked slowly (impact speed {lastSpeed:0.0} < 40)",
        $"friendly base occluded ({label}): slammed the dock hot (impact speed {lastSpeed:0.0})"
    );
    Check(
        lastPhase == 2,
        $"friendly base occluded ({label}): docked from the Creep phase (full maneuver, not a transit slide)",
        $"friendly base occluded ({label}): docked from phase {lastPhase}, not Creep — overshot the standoff maneuver"
    );
    Check(
        minPocketGap > 10f,
        $"friendly base occluded ({label}): never overshot the standoff into the door pocket before Creep (min plane gap {minPocketGap:0.0} > 10)",
        $"friendly base occluded ({label}): overshot toward the door before aligning (min plane gap {minPocketGap:0.0} <= 10)"
    );
}

// ---- 5c. Friendly base override + re-engage: manual disengage mid-dock, then dock on re-engage ------
{
    var sim = BootSim(seed: 555);
    var ship = Spawn(sim, 1, team: 0, cls: FlightModel.ClassScout);
    var homeBase = sim.World.Bases.First(b => b.Team == 0);
    ulong shipId = ship.ShipId;

    var f = sim.World.BaseDockFaces[0];
    Vec3 basePos = homeBase.Pos;

    // Same BROADSIDE start as 5b (off every door's axis — see there for why ±Normal no longer occludes
    // a two-door base), so the re-engage has real transit/detour work to redo.
    PlaceAt(ship, homeBase.SectorId, basePos + f.V * 300f);
    sim.EnqueueSetAutopilot(1, mode: 1, kind: 1, id: homeBase.Id, sector: 0, pos: default);
    sim.Step();
    Check(
        ship.ApEngaged,
        "override+re-engage: autopilot engaged on the far-side dock run",
        "override+re-engage: autopilot failed to engage"
    );

    // Let the maneuver get underway (transit/detour), then a hard-yaw stick input overrides it.
    for (int i = 0; i < 100 && ship.ApEngaged; i++)
        sim.Step();
    sim.EnqueueInput(1, tick: 0, input: new ShipInputState { Yaw = 1f });
    sim.Step();
    Check(
        !ship.ApEngaged,
        "override+re-engage: a hard-yaw stick input disengaged autopilot mid-dock",
        "override+re-engage: autopilot did not disengage on manual input"
    );

    // Re-engage: a real pilot releases the stick before re-arming — the held override input persists
    // otherwise and would instantly re-disengage. Neutralize it, then re-engage (the drain applies the
    // input before the autopilot arm in the same step, and resets ApDockPhase/ApDockDoor for a clean run).
    sim.EnqueueInput(1, tick: 0, input: new ShipInputState { });
    sim.EnqueueSetAutopilot(1, mode: 1, kind: 1, id: homeBase.Id, sector: 0, pos: default);
    sim.Step();
    Check(
        ship.ApEngaged,
        "override+re-engage: autopilot re-engaged after the manual override",
        "override+re-engage: autopilot failed to re-engage"
    );

    bool docked = false;
    for (int i = 0; i < 3000 && !docked; i++)
    {
        sim.Step();
        if (!sim.Ships.Any(s => s.ShipId == shipId))
            docked = true;
    }

    Check(
        docked,
        "override+re-engage: the re-engaged autopilot flew home and docked (phase/door reset held)",
        "override+re-engage: the ship never docked after re-engaging"
    );
    Check(
        !sim.Ships.Any(s => s.OwnerClientId == 1),
        "override+re-engage: the docked player was returned to the spawn menu",
        "override+re-engage: the player still owns a flying ship after docking"
    );
}

// ---- 5d. Slow-turning hulls dock from every side ---------------------------------------------------
// Regression: Transit used to thrust while the nose was still far off its aim, so a 20 deg/s hull slid
// sideways out of the door corridor, turned back and repeated — often forever.
{
    const byte GarrisonType = 0;
    const byte ShipyardType = 3;
    const int DockTickLimit = 90 * 30; // 90 s at 30 Hz; the slowest clean run takes about half of it
    var starts = new (string Label, Vec3 Offset)[]
    {
        ("+X", new Vec3(500f, 3f, 0f)),
        ("-X", new Vec3(-500f, 3f, 0f)),
        ("+Z", new Vec3(0f, 0f, 500f)),
        ("-Z", new Vec3(0f, -32f, -500f)),
        ("above", new Vec3(0f, 500f, 0f)),
        ("below", new Vec3(0f, -500f, 0f)),
        ("oblique 1", new Vec3(-300f, 200f, 300f)),
        ("oblique 2", new Vec3(300f, -200f, -300f)),
        ("oblique 3", new Vec3(-250f, -250f, -250f)),
        ("oblique 4", new Vec3(250f, 250f, 250f)),
    };
    (string Label, Vec3 Offset) insideBay = ("inside the bay", new Vec3(-10f, -8f, 0f));

    // Ticks until the autopilot docks `hull` at a lone base of `baseType`, or -1 if it never does.
    int TicksToDock(string hull, byte baseType, Vec3 offset, Vec3? rockAt = null)
    {
        var content = ContentLoader.Load(stockPath, worldPath);
        byte cls = (byte)content.Ships.First(s => s.Name == hull).ClassId;
        // Base defs are passed so every base type gets its own radius (BootSim only needs the garrison's).
        var world = new World(77, content.World, content.Bases[0].MaxHealth, content.Start, content.Ships, content.Bases);
        var sim = new Simulation(world, content)
        {
            PigsEnabled = false,
            MinersEnabled = false,
            ShieldsEnabled = false,
            FogEnabled = false,
        };
        sim.StartMatch();
        sim.World.TeamStates[0].UnlockedClasses.Add(cls);
        sim.World.TeamStates[0].Credits = 100000;
        // Launch from a shipyard elsewhere: the Devastator cannot launch from a garrison.
        ulong launchBase = sim.World.CreateBase(0, ShipyardType, EmptySector + 1, default);
        sim.EnqueueJoin(1, 0, cls, Array.Empty<(uint, byte)>(), launchBase);
        sim.Step();
        var ship = sim.Ships.First(s => s.OwnerClientId == 1);
        ulong shipId = ship.ShipId;

        ulong target = sim.World.CreateBase(0, baseType, EmptySector, default);
        if (rockAt is { } rockPos)
            sim.World.AddRockForTest(EmptySector, rockPos, radius: 35f);
        PlaceAt(ship, EmptySector, offset);
        sim.EnqueueSetAutopilot(1, mode: 1, kind: 1, id: target, sector: 0, pos: default);
        for (int t = 0; t < DockTickLimit; t++)
        {
            sim.Step();
            if (!sim.Ships.Any(s => s.ShipId == shipId))
                return t;
        }
        return -1;
    }

    foreach (
        var (hull, baseType, baseName) in new[]
        {
            ("Bomber", GarrisonType, "garrison"),
            ("Bomber", ShipyardType, "shipyard"),
            ("Devastator", ShipyardType, "shipyard"),
            ("Frigate", ShipyardType, "shipyard"),
            ("Assault Ship", ShipyardType, "shipyard"),
            ("Cruiser", ShipyardType, "shipyard"),
        }
    )
    {
        var cases = baseType == ShipyardType ? starts.Append(insideBay).ToArray() : starts;
        var runs = cases.Select(c => (c.Label, Ticks: TicksToDock(hull, baseType, c.Offset))).ToArray();
        var stuck = runs.Where(r => r.Ticks < 0).Select(r => r.Label).ToArray();
        Check(
            stuck.Length == 0,
            $"slow turner: the {hull} docked at the {baseName} from all {runs.Length} starts (slowest {runs.Max(r => r.Ticks) / 30} s)",
            $"slow turner: the {hull} never docked at the {baseName} from: {string.Join(", ", stuck)}"
        );
    }

    // Launching: every capital ship flies out of the shipyard at full throttle without touching it.
    foreach (string hull in new[] { "Devastator", "Frigate", "Assault Ship", "Cruiser" })
    {
        var content = ContentLoader.Load(stockPath, worldPath);
        var def = content.Ships.First(s => s.Name == hull);
        var world = new World(78, content.World, content.Bases[0].MaxHealth, content.Start, content.Ships, content.Bases);
        var sim = new Simulation(world, content)
        {
            PigsEnabled = false,
            MinersEnabled = false,
            FogEnabled = false,
        };
        sim.StartMatch();
        world.TeamStates[0].UnlockedClasses.Add(def.ClassId);
        world.TeamStates[0].Credits = 100000;
        ulong yard = world.CreateBase(0, ShipyardType, EmptySector, default);
        sim.EnqueueJoin(1, 0, def.ClassId, Array.Empty<(uint, byte)>(), yard);
        sim.Step();
        var ship = sim.Ships.First(s => s.OwnerClientId == 1);
        float hullAtLaunch = ship.Health,
            shield = ship.Shield,
            start = ship.State.Pos.Length(),
            yardHull = world.BaseHealth[^1];
        bool steady = true;
        for (int t = 0; t < 10 * 30; t++)
        {
            float speed = ship.State.Vel.Length();
            ship.HeldInput = new ShipInputState { Thrust = 1f };
            sim.Step();
            steady &= ship.State.Vel.Length() >= speed - 0.5f;
        }
        Check(
            ship.Alive
                && steady
                && ship.Health == hullAtLaunch
                && ship.Shield >= shield
                && world.BaseHealth[^1] == yardHull
                && ship.State.Pos.Length() > start + 200f,
            $"the {hull} launches from the shipyard and flies clear without hitting it",
            $"{hull} launch wrong (alive {ship.Alive}, steady {steady}, hull {hullAtLaunch} -> {ship.Health}, from {start} u to {ship.State.Pos.Length()} u)"
        );
    }

    // A rock on the straight line to the shipyard's capital entrance: avoidance turns the nose away from
    // the door, and the turn-before-thrust rule must not read that as "not facing yet" and stall.
    foreach (string hull in new[] { "Bomber", "Devastator", "Frigate", "Assault Ship", "Cruiser" })
    {
        int ticks = TicksToDock(hull, ShipyardType, new Vec3(500f, 3f, 0f), rockAt: new Vec3(330f, 11f, 0f));
        Check(
            ticks >= 0,
            $"slow turner: the {hull} flew around a rock on its approach and docked ({ticks / 30} s)",
            $"slow turner: the {hull} never docked with a rock on its approach"
        );
    }
}

// ---- 6. Aleph transit: waypoint in an adjacent sector → warp, then arrive --------------------------
{
    var sim = BootSim(seed: 6);
    var ship = Spawn(sim, 1, team: 0, cls: FlightModel.ClassScout);
    // A gate leaving the ship's home sector; fly through it to a waypoint in the destination sector.
    uint startSector = ship.SectorId;
    var gate = sim.World.Alephs.First(a => a.SectorId == startSector);
    uint destSector = gate.DestSectorId;
    // Start a little inside the gate so the ship flies out to the mouth (autopilot single-hops via AlephTo).
    PlaceAt(ship, startSector, gate.Pos * 0.85f);
    sim.EnqueueSetAutopilot(1, mode: 1, kind: 3, id: 0, sector: destSector, pos: new Vec3(0f, 0f, 0f));
    sim.Step();

    bool warped = false;
    for (int i = 0; i < 2000 && ship.ApEngaged; i++)
    {
        sim.Step();
        if (ship.SectorId == destSector)
            warped = true;
    }

    Check(
        warped,
        $"aleph: the ship warped into the destination sector {destSector}",
        "aleph: the ship never warped through the gate"
    );
    Check(
        !ship.ApEngaged && ship.SectorId == destSector,
        "aleph: after transit the ship arrived at the cross-sector waypoint and disengaged",
        $"aleph: did not arrive/disengage in the destination sector (engaged {ship.ApEngaged}, sector {ship.SectorId})"
    );
}

// ---- 7. Avoidance: a rock on the line to the waypoint — never intersect, still arrive ---------------
// A small one, and the biggest common one: that has to be seen from its near side, not from its center.
foreach (bool biggest in new[] { false, true })
{
    var sim = BootSim(seed: 7);
    var ship = Spawn(sim, 1, team: 0, cls: FlightModel.ClassScout);
    float radius = biggest ? sim.Content.World.Seeding.FieldRockMax : 35f;
    var wp = new Vec3(0f, 0f, biggest ? 1000f : 600f);
    PlaceAt(ship, EmptySector, new Vec3(0f, 0f, 0f));
    // Plant a rock straddling the flight line (slightly off-axis so avoidance has a clear bend direction).
    var rock = sim.World.AddRockForTest(EmptySector, new Vec3(8f, 0f, wp.Z / 2f), radius);
    sim.EnqueueSetAutopilot(1, mode: 1, kind: 3, id: 0, sector: EmptySector, pos: wp);
    sim.Step();

    float minRockGap = float.PositiveInfinity;
    for (int i = 0; i < 1200 && ship.ApEngaged; i++)
    {
        sim.Step();
        minRockGap = MathF.Min(minRockGap, Dist(ship.State.Pos, rock.Pos));
    }

    Check(
        minRockGap > rock.Radius,
        $"avoidance: the ship never intersected the rock (min gap {minRockGap:0.0} > radius {rock.Radius})",
        $"avoidance: the ship penetrated the rock (min gap {minRockGap:0.0} <= radius {rock.Radius})"
    );
    Check(
        !ship.ApEngaged && Dist(ship.State.Pos, wp) <= Standoff * 1.3f,
        "avoidance: the ship still reached the waypoint past the rock and disengaged",
        $"avoidance: the ship did not arrive past the rock (engaged {ship.ApEngaged}, dist {Dist(ship.State.Pos, wp):0.0})"
    );
}

// ---- 7a. The edge of the biggest rock allowed is solid, wherever it falls in the collision grid -------
{
    var sim = BootSim(seed: 7);
    var ship = Spawn(sim, 1, team: 0, cls: FlightModel.ClassScout);
    // Its center just inside a cell and the ship on that side: the most cells there can be between them.
    var rock = sim.World.AddRockForTest(EmptySector, new Vec3(1f, 0f, 300f), World.MaxRockRadius);
    PlaceAt(ship, EmptySector, rock.Pos - new Vec3(World.MaxRockRadius * World.AsteroidCollisionScale - 4f, 0f, 200f));
    uint before = ship.LastCollisionTick;
    sim.EnqueueInput(1, tick: 0, input: new ShipInputState { Thrust = 1f });
    for (int i = 0; i < 300 && ship.LastCollisionTick == before; i++)
        sim.Step();
    Check(
        ship.LastCollisionTick != before,
        $"a ship clipping the edge of a {World.MaxRockRadius:0} u rock bounces off it",
        $"a ship flew through the edge of a {World.MaxRockRadius:0} u rock"
    );
}

// ---- 7b. Base avoidance: a base on the line to the waypoint — never touch its hull, still arrive ----
// Pre-fix, the autopilot avoidance field only held asteroids: a base astride the flight line was
// invisible to steering, so the ship flew dead at the hull and ground along it (contact resolution
// pins a grinding ship at ~hull surface, INSIDE the padded sphere). AvoidBases must bend the line
// around the whole padded sphere instead — assert a floor safely above the contact-resolution shell.
{
    var sim = BootSim(seed: 77);
    var ship = Spawn(sim, 1, team: 0, cls: FlightModel.ClassScout);
    var wp = new Vec3(0f, 0f, 900f);
    PlaceAt(ship, EmptySector, new Vec3(0f, 0f, 0f));
    // An ENEMY base straddling the flight line (slightly off-axis, like the rock scenario): enemy
    // hulls are solid everywhere — no docking door to swallow the ship and muddy the signal.
    ulong baseId = sim.World.CreateBase(team: 1, baseTypeId: 0, EmptySector, new Vec3(10f, 0f, 450f));
    Vec3 basePos = sim.World.BaseById(baseId)!.Value.Pos;
    float baseR = sim.World.BaseRadiusOf(0);
    sim.EnqueueSetAutopilot(1, mode: 1, kind: 3, id: 0, sector: EmptySector, pos: wp);
    sim.Step();

    float minBaseGap = float.PositiveInfinity;
    for (int i = 0; i < 1200 && ship.ApEngaged; i++)
    {
        sim.Step();
        minBaseGap = MathF.Min(minBaseGap, Dist(ship.State.Pos, basePos));
    }

    Check(
        minBaseGap > baseR + World.ShipRadius,
        $"base avoidance: the ship never touched the base hull (min gap {minBaseGap:0.0} > {baseR + World.ShipRadius:0.0})",
        $"base avoidance: the ship ground into the base hull (min gap {minBaseGap:0.0} <= {baseR + World.ShipRadius:0.0})"
    );
    Check(
        !ship.ApEngaged && Dist(ship.State.Pos, wp) <= Standoff * 1.3f,
        "base avoidance: the ship still reached the waypoint past the base and disengaged",
        $"base avoidance: the ship did not arrive past the base (engaged {ship.ApEngaged}, dist {Dist(ship.State.Pos, wp):0.0})"
    );
}

// ---- 8. Determinism: the same waypoint scenario twice → bit-identical final position ---------------
{
    (int x, int y, int z) Run(ulong seed)
    {
        var sim = BootSim(seed);
        var ship = Spawn(sim, 1, team: 0, cls: FlightModel.ClassScout);
        var wp = new Vec3(120f, -40f, 500f);
        PlaceAt(ship, EmptySector, new Vec3(0f, 0f, 0f));
        sim.EnqueueSetAutopilot(1, mode: 1, kind: 3, id: 0, sector: EmptySector, pos: wp);
        sim.Step();
        for (int i = 0; i < 600 && ship.ApEngaged; i++)
            sim.Step();
        var p = ship.State.Pos;
        return (
            BitConverter.SingleToInt32Bits(p.X),
            BitConverter.SingleToInt32Bits(p.Y),
            BitConverter.SingleToInt32Bits(p.Z)
        );
    }
    var a = Run(11);
    var b = Run(11);
    Check(
        a == b,
        "determinism: two identical autopilot runs end at the bit-identical position",
        $"determinism: final positions diverged ({a} vs {b})"
    );
}

// ---- 9. Target-loss: kill the followed enemy → autopilot disengages ---------------------------------
{
    var sim = BootSim(seed: 9);
    var ship = Spawn(sim, 1, team: 0, cls: FlightModel.ClassScout);
    var enemy = Spawn(sim, 2, team: 1, cls: FlightModel.ClassFighter);
    PlaceAt(ship, EmptySector, new Vec3(0f, 0f, 0f));
    PlaceAt(enemy, EmptySector, new Vec3(0f, 0f, 600f));
    sim.EnqueueSetAutopilot(1, mode: 1, kind: 0, id: enemy.ShipId, sector: 0, pos: default);
    sim.Step();
    Check(ship.ApEngaged, "target-loss: engaged on the enemy ship", "target-loss: failed to engage on the enemy ship");

    // Kill the target: the death pass removes it this step (ejects a pod with a NEW id).
    enemy.Health = 0f;
    PlaceAt(enemy, EmptySector, new Vec3(0f, 0f, 600f));
    ulong enemyId = enemy.ShipId;
    sim.Step();
    Check(
        !sim.Ships.Any(s => s.ShipId == enemyId),
        "target-loss: the followed enemy was destroyed",
        "target-loss: the target survived the kill"
    );
    sim.Step(); // next autopilot resolve sees the target gone

    Check(
        !ship.ApEngaged,
        "target-loss: autopilot disengaged once the target was gone",
        "target-loss: autopilot kept flying at a dead target"
    );
}

// ---- 10. Multi-hop transit: a waypoint two sectors away → transit BOTH gates and arrive -----------
// A 3-sector chain A(10)-B(20)-C(30); the player spawns at team 0's base in A and engages autopilot on
// a waypoint in C. Only A-B and B-C gates exist (no direct A-C), so reaching C proves autopilot routes
// multi-hop through World.NextGateTo — the intermediate sector B is transited, not skipped.
{
    var content = ContentLoader.Load(stockPath, worldPath);
    var cfg = content.World;
    cfg.Sectors = new List<WorldSectorConfig>
    {
        new()
        {
            Id = 10,
            Asteroids = AsteroidKind.None,
            Garrison = new SectorGarrison { Team = 0 },
        },
        new() { Id = 20, Asteroids = AsteroidKind.None },
        new()
        {
            Id = 30,
            Asteroids = AsteroidKind.None,
            Garrison = new SectorGarrison { Team = 1 },
        },
    };
    cfg.Links = new List<SectorLink> { new(10, 20), new(20, 30) };
    var world = new World(seed: 10, cfg, content.Bases[0].MaxHealth, content.Start, content.Ships);
    var sim = new Simulation(world, content);
    sim.PigsEnabled = false;
    sim.MinersEnabled = false; // isolate from the auto-seeded team miner (mirrors PigsEnabled)
    sim.ShieldsEnabled = false;
    sim.FogEnabled = false;
    sim.StartMatch();

    var ship = Spawn(sim, 1, team: 0, cls: FlightModel.ClassScout);
    Check(
        ship.SectorId == 10,
        "multi-hop: player spawned in the origin sector A",
        $"multi-hop: player spawned in sector {ship.SectorId}, not A(10)"
    );

    // Waypoint at the centre of the far sector C; autopilot must hop A->B->C to reach it.
    sim.EnqueueSetAutopilot(1, mode: 1, kind: 3, id: 0, sector: 30, pos: new Vec3(0f, 0f, 0f));
    sim.Step();

    bool transitedB = false;
    bool arrivedC = false;
    for (int i = 0; i < 8000 && ship.ApEngaged; i++)
    {
        sim.Step();
        if (ship.SectorId == 20)
            transitedB = true;
        if (ship.SectorId == 30)
            arrivedC = true;
    }

    Check(
        transitedB,
        "multi-hop: the ship transited the intermediate sector B on the way",
        "multi-hop: the ship never passed through sector B"
    );
    Check(
        arrivedC,
        "multi-hop: the ship reached the destination sector C two hops away",
        "multi-hop: the ship never reached sector C"
    );
    Check(
        !ship.ApEngaged && ship.SectorId == 30,
        "multi-hop: after both transits the ship arrived at the cross-sector waypoint and disengaged",
        $"multi-hop: did not arrive/disengage in C (engaged {ship.ApEngaged}, sector {ship.SectorId})"
    );
}

// ---- 11. Fog: autopilot only uses links the team knows (issue #185) --------------------------------
// A triangle: A(10)-B(20)-C(30) plus a direct A-C link. Until the team finds the direct link, the way from A to C is
// through B, and heading anywhere else would give the hidden gate away.
{
    var content = ContentLoader.Load(stockPath, worldPath);
    var cfg = content.World;
    cfg.Sectors = new List<WorldSectorConfig>
    {
        new()
        {
            Id = 10,
            Asteroids = AsteroidKind.None,
            Garrison = new SectorGarrison { Team = 0 },
        },
        new() { Id = 20, Asteroids = AsteroidKind.None },
        new()
        {
            Id = 30,
            Asteroids = AsteroidKind.None,
            Garrison = new SectorGarrison { Team = 1 },
        },
    };
    cfg.Links = new List<SectorLink> { new(10, 20), new(20, 30), new(10, 30) };
    cfg.AlephRadarSignature = 0.2f; // or the garrison's own radar would find every gate in A
    var sim = new Simulation(new World(seed: 11, cfg, content.Bases[0].MaxHealth, content.Start, content.Ships), content);
    sim.PigsEnabled = false;
    sim.MinersEnabled = false;
    sim.ShieldsEnabled = false;
    sim.FogEnabled = true;
    sim.VisionSynchronous = true;
    sim.StartMatch();

    World.Gate GateOf(uint from, uint to) => sim.World.Alephs.First(g => g.SectorId == from && g.DestSectorId == to);
    var direct = GateOf(10, 30);
    var directBack = GateOf(30, 10);
    var ship = Spawn(sim, 1, team: 0, cls: FlightModel.ClassScout);
    var vision = sim.VisionFor(0)!;

    // Hold the ship 150 units in front of a gate until radar has found it.
    void Find(World.Gate g)
    {
        for (int i = 0; i < 60; i++)
        {
            PlaceAt(ship, g.SectorId, g.Pos * ((g.Pos.Length() - 150f) / g.Pos.Length()));
            sim.Step();
        }
    }

    // Engage in A, well short of its gates; returns the sectors flown through.
    List<uint> FlyToC()
    {
        PlaceAt(ship, 10, GateOf(10, 20).Pos * 0.5f);
        sim.EnqueueSetAutopilot(1, mode: 1, kind: 3, id: 0, sector: 30, pos: new Vec3(0f, 0f, 0f));
        sim.Step();
        var sectors = new List<uint> { ship.SectorId };
        for (int i = 0; i < 8000 && ship.ApEngaged; i++)
        {
            sim.Step();
            if (sectors[^1] != ship.SectorId)
                sectors.Add(ship.SectorId);
        }
        return sectors;
    }

    // Nothing known yet: no route, so it lets go at once and says why.
    PlaceAt(ship, 10, GateOf(10, 20).Pos * 0.5f);
    sim.EnqueueSetAutopilot(1, mode: 1, kind: 3, id: 0, sector: 30, pos: new Vec3(0f, 0f, 0f));
    sim.Step();
    Check(
        vision.KnownGates.Count == 0
            && !ship.ApEngaged
            && ship.State.Vel.Length() < 0.01f
            && sim.Events.PilotNotices.Any(n => n.ClientId == 1 && n.Text.Contains("no known route")),
        "fog: with no known route autopilot disengages and tells the pilot",
        $"fog: no known route — known {vision.KnownGates.Count}, engaged {ship.ApEngaged}, notices {sim.Events.PilotNotices.Count}"
    );

    Find(GateOf(10, 20));
    Find(GateOf(20, 30));
    bool hidden = !vision.KnownGates.Contains(direct.Id) && !vision.KnownGates.Contains(directBack.Id);
    var way = FlyToC();
    Check(
        hidden && way.SequenceEqual(new uint[] { 10, 20, 30 }),
        "fog: with the direct A-C link hidden, autopilot goes through B",
        $"fog: hidden link — was hidden {hidden}, flew {string.Join("-", way)}"
    );

    Find(direct);
    way = FlyToC();
    Check(
        vision.DiscoveredAlephs.Contains(direct.Id) && way.SequenceEqual(new uint[] { 10, 30 }),
        "fog: once the direct link is found, autopilot takes it",
        $"fog: found link — flew {string.Join("-", way)}"
    );

    // A new match forgets it all. Flying through a gate nobody had found makes both its ends known that same tick.
    sim.ReturnToLobby();
    sim.StartMatch();
    Check(
        sim.VisionFor(0)!.KnownGates.Count == 0 && sim.RoutesFor(0).NextGateTo(10, 30) is null,
        "fog: a new match starts with no known links",
        "fog: known links survived into the next match"
    );
    ship = Spawn(sim, 1, team: 0, cls: FlightModel.ClassScout);
    direct = GateOf(10, 30);
    PlaceAt(ship, 10, direct.Pos);
    ship.State.Vel = NormalizeOr(direct.Pos, new Vec3(1f, 0f, 0f)) * 50f;
    for (int i = 0; i < 10 && ship.SectorId == 10; i++)
        sim.Step();
    Check(
        ship.SectorId == 30
            && sim.RoutesFor(0).NextGateTo(30, 10) is World.Gate back
            && back.Id == GateOf(30, 10).Id
            && sim.RoutesFor(1).NextGateTo(30, 10) is null,
        "fog: a ship that flew through an unknown gate can route back, and only its own team can",
        $"fog: way back — sector {ship.SectorId}, gate {sim.RoutesFor(0).NextGateTo(30, 10)}, enemy {sim.RoutesFor(1).NextGateTo(30, 10)}"
    );
}

Console.WriteLine(failures == 0 ? "\nALL AUTOPILOT TESTS PASSED" : $"\n{failures} AUTOPILOT TEST(S) FAILED");
return failures == 0 ? 0 : 1;
