// Content-pipeline tests (Stage 1). Console PASS/FAIL in the repo's test idiom (mirrors
// FlightModelTest / CryptoTest): exits non-zero on any failure so CI / a manual run can gate on it.
//
// Content is authored ENTIRELY in YAML now (no compile-in content). These tests cover the loader +
// validator seam against the shipped stock bundle:
//   1. the stock bundle loads and passes the shared ContentValidator;
//   2. the loader parses fields correctly (spot-checks) and is deterministic (stable wire bytes);
//   3. the validator catches a dangling weapon hardpoint and a missing base def.

using System.Linq;
using SimServer.Content;
using SimServer.Net;
using StellarAllegiance.Shared;
using Factions = Allegiance.Factions.Model;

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

// The stock bundle manifest is copied next to the test binary (csproj Content), not the cwd
// `dotnet run` uses. ContentLoader.Load runs the full pipeline (CoreSerializer.Load → CoreValidator
// → FactionsContentProjection), returning the projected runtime ContentSet.
string stockPath = Path.Combine(AppContext.BaseDirectory, "content", "core", "core.manifest.yaml");
string worldPath = Path.Combine(AppContext.BaseDirectory, "content", "core", "world.yaml");
var stock = ContentLoader.Load(stockPath, worldPath);

// 1. The shipped bundle is valid content (every catalog the server's boot gate passes, Program.cs).
var errors = ContentValidator.Validate(
    stock.Ships,
    stock.Weapons,
    stock.Bases,
    stock.CargoItems,
    stock.Techs,
    stock.Developments,
    stock.StationCatalog,
    stock.Equipment,
    stock.Drones
);
Check(errors.Count == 0, "stock bundle passes ContentValidator", $"stock bundle invalid: {string.Join("; ", errors)}");

// 1b. Every sound the content names has its file, and no gun is left with the plain gunshot.
{
    string audio = Path.Combine(AppContext.BaseDirectory, "audio");
    string[] named =
    [
        .. stock.Weapons.SelectMany(w => new[] { w.FireSound, w.SpinUpSound }),
        .. stock.Equipment.SelectMany(e => new[] { e.InteriorSound, e.ExteriorSound }),
    ];
    string[] missing = [.. named.Where(n => n != "" && !File.Exists(Path.Combine(audio, n + ".ogg"))).Distinct()];
    Check(missing.Length == 0, "every sound in the content has its file", $"missing: {string.Join(", ", missing)}");
    string[] plain =
    [
        .. stock.Weapons.Where(w => (w.Kind.IsGun() || w.IsArmedProbe()) && w.FireSound == "").Select(w => w.Name),
    ];
    Check(plain.Length == 0, "every gun names its sound", $"without: {string.Join(", ", plain)}");
}

// 2a. The loader maps fields correctly (guards a mis-mapped/swapped key).
var scout = stock.Ships.First(s => s.ClassId == FlightModel.ClassScout);
Check(
    scout.MaxSpeed == 133.3f && scout.Mass == 48f && scout.MaxHull == 69f,
    "loader parsed scout flight stats (Iron Coalition)",
    $"scout stats wrong (speed {scout.MaxSpeed}, mass {scout.Mass}, hull {scout.MaxHull})"
);

// Stage-2 economy: the buildable's authored price projects onto ShipClassDef.Cost (wire field).
var bomber = stock.Ships.First(s => s.ClassId == FlightModel.ClassBomber);
Check(
    scout.Cost == 0 && bomber.Cost == 400,
    "loader projected hull build cost (Buildable.Price -> ShipClassDef.Cost)",
    $"hull cost wrong (scout {scout.Cost}, bomber {bomber.Cost})"
);

// GLB-authoritative merge: the scout's YAML binds the cannon (HP_Weapon_0) + the belly's Seeker rack
// (HP_Weapon_1) + cockpit; every unclaimed mesh node appends
// (by kind byte, then index) — Booster_0/1, Thruster_0, Light_0..2. YAML-declared entries keep their
// order at the head, so hardpoint[1] is the belly rack and hardpoint[2] is the cockpit.
// Total = gun + rack + cockpit + 2 boosters + thruster + 3 lights = 9.
Check(
    scout.Hardpoints.Count == 9
        && scout.Hardpoints[0].Kind == HardpointKind.Weapon
        && scout.Hardpoints[0].WeaponId == GameContent.ScoutWeaponId
        && scout.Hardpoints[1].Kind == HardpointKind.Weapon
        && scout.Hardpoints[1].WeaponId == 3
        && scout.Hardpoints[2].Kind == HardpointKind.Cockpit
        && scout.Hardpoints.Count(h => h.Kind == HardpointKind.Booster) == 2
        && scout.Hardpoints.Count(h => h.Kind == HardpointKind.Thruster) == 1
        && scout.Hardpoints.Count(h => h.Kind == HardpointKind.Light) == 3
        && scout.Hardpoints.Count(h => h.Kind == HardpointKind.Weapon) == 2,
    "merged scout hardpoints (bound Gat 1 + Seeker rack + cockpit; appended boosters/thruster/lights)",
    $"scout merged hardpoints wrong (count {scout.Hardpoints.Count}, kinds {string.Join(",", scout.Hardpoints.Select(h => h.Kind))})"
);

// The GLB is authoritative for geometry: the bound scout cannon inherits its mesh node's position
// (world-scaled by ModelLength/LongestAxis) rather than the old hand-authored (0,0,3).
var scoutModel = SimServer.Assets.SimAssets.TryLoad("ships/ic_scout.glb");
Check(
    scoutModel is not null,
    "scout GLB resolves for the geometry-merge assertions",
    "scout GLB not found — assets dir unresolved"
);
if (scoutModel is not null)
{
    var w0 = scoutModel.Hardpoints.First(h => h.Name == "HP_Weapon_0");
    float sws = scout.ModelLength / scoutModel.LongestAxis;
    var hp0 = scout.Hardpoints[0];
    Check(
        Math.Abs(hp0.OffX - w0.Pos.X * sws) < 1e-4f
            && Math.Abs(hp0.OffY - w0.Pos.Y * sws) < 1e-4f
            && Math.Abs(hp0.OffZ - w0.Pos.Z * sws) < 1e-4f,
        "merged scout cannon inherits its GLB HP_Weapon_0 position (world-scaled)",
        $"scout cannon geometry wrong (def {hp0.OffX},{hp0.OffY},{hp0.OffZ} vs mesh*ws {w0.Pos.X * sws},{w0.Pos.Y * sws},{w0.Pos.Z * sws})"
    );
}
var scoutW = stock.Weapons.First(w => w.WeaponId == GameContent.ScoutWeaponId);
Check(
    scoutW.Damage == 2.194f && scoutW.FireIntervalTicks == 6 && scoutW.ProjectileSpeed == 600f && scoutW.SpreadRad == 0.005f,
    "loader parsed the PW Gat Gun 1 (weapon-id 0)",
    $"gat gun 1 wrong (dmg {scoutW.Damage}, fire {scoutW.FireIntervalTicks}, spread {scoutW.SpreadRad})"
);

// Payload: hull capacity + weapon mass are authored (hulls/weapons.yaml), cargo items project
// from expendables carrying a cargo-id (expendables.yaml).
Check(
    scout.PayloadCapacity == 15f && bomber.PayloadCapacity == 20f && scoutW.Mass == 1f,
    "loader projected payload capacity + weapon mass",
    $"payload wrong (scout cap {scout.PayloadCapacity}, bomber cap {bomber.PayloadCapacity}, gat gun mass {scoutW.Mass})"
);

// Mining hull (class-id 4): the projection carries Hull.OreCapacity onto ShipClassDef.OreCapacity;
// a non-mining hull projects 0. The miner's GLB (ic_miner.glb) carries an HP_Weapon_0 node with no
// YAML weapon binding, so it merges as ONE appended EMPTY mount (WeaponId == NoWeapon) alongside
// the mesh's engine/light/cockpit nodes — the hull stays deliberately unarmed. The miner authors NO
// YAML hardpoints at all.
var miner = stock.Ships.First(s => s.ClassId == 4);
var minerWeaponHps = miner.Hardpoints.Where(h => h.Kind == HardpointKind.Weapon).ToList();
Check(
    miner.OreCapacity == 90f
        && scout.OreCapacity == 0f
        && minerWeaponHps.Count == 1
        && minerWeaponHps[0].WeaponId == HardpointDef.NoWeapon,
    "loader projected miner ore-capacity (unarmed class-id 4: one empty weapon mount; non-miners project 0)",
    $"miner projection wrong (ore {miner.OreCapacity}, scout ore {scout.OreCapacity}, weapon-hps {minerWeaponHps.Count}, first weapon-id {(minerWeaponHps.Count > 0 ? minerWeaponHps[0].WeaponId.ToString() : "n/a")})"
);

// Mount types resolve at projection: a bound gun -> Gun mount, the bound SRM rack -> Missile mount,
// an AUTHORED empty mount takes its `mount:` type (Assault Ship belly = Missile), and an UNAUTHORED
// mesh-appended mount -> NonMountable (the miner's unbound HP_Weapon_0: not a loadout slot, hidden).
// The hangar filter + ResolveLoadout gate read exactly these streamed values.
var emptyHp = stock
    .Ships.First(s => s.ClassId == 31)
    .Hardpoints.First(h => h is { Kind: HardpointKind.Weapon, Index: 3, WeaponId: HardpointDef.NoWeapon });
var bomberRackHp = bomber.Hardpoints.First(h => h.Kind == HardpointKind.Weapon && h.WeaponId == 5);
Check(
    scout.Hardpoints[0].Mount == WeaponMountKind.Gun
        && emptyHp.Mount == WeaponMountKind.Missile
        && bomberRackHp.Mount == WeaponMountKind.Missile
        && minerWeaponHps[0].Mount == WeaponMountKind.NonMountable,
    "mount types resolved at projection (bound gun -> Gun, authored empty belly -> Missile, SRM rack -> Missile, unauthored mesh mount -> NonMountable)",
    $"mount types wrong (scout hp0 {scout.Hardpoints[0].Mount}, scout belly {emptyHp.Mount}, bomber rack {bomberRackHp.Mount}, miner mount {minerWeaponHps[0].Mount})"
);

// Radar range and signature, raw ac_20 numbers.
Check(
    scout.ScannerRange == 2800f && scout.RadarSignature == 0.75f,
    "loader projected scout vision fields",
    $"scout vision wrong (range {scout.ScannerRange}, sig {scout.RadarSignature})"
);

// Fighter authors RadarSignature explicitly at the baseline (1.0) — distinct from the "omitted ->
// resolves to 1.0" default path, which is exercised separately below via a synthetic hull.
var fighterVis = stock.Ships.First(s => s.ClassId == FlightModel.ClassFighter);
Check(
    fighterVis.ScannerRange == 700f && fighterVis.RadarSignature == 1.0f,
    "loader projected fighter vision fields (explicit baseline signature)",
    $"fighter vision wrong (range {fighterVis.ScannerRange}, sig {fighterVis.RadarSignature})"
);

// Enh Fighter binds the two cannons and center gun before the belly's Dumbfire rack.
Check(
    fighterVis.Hardpoints.Count(h => h.Kind == HardpointKind.Weapon) == 4
        && fighterVis.Hardpoints.Count(h => h.Kind == HardpointKind.Weapon && h.WeaponId != HardpointDef.NoWeapon) == 4
        && fighterVis.Hardpoints.Count(h => h.Kind == HardpointKind.Cockpit) == 1
        && fighterVis.Hardpoints.Count(h => h.Kind == HardpointKind.MainEngine) == 2
        && fighterVis.Hardpoints.Count(h => h.Kind == HardpointKind.Thruster) == 1
        && fighterVis.Hardpoints.Count(h => h.Kind == HardpointKind.Booster) == 2
        && fighterVis.Hardpoints.Count(h => h.Kind == HardpointKind.Light) == 5
        && fighterVis.Hardpoints[0].Kind == HardpointKind.Weapon
        && fighterVis.Hardpoints[0].WeaponId == GameContent.ScoutWeaponId,
    "merged Enh Fighter hardpoints (3 armed Gat guns + empty belly missile mount, 2 boosters, appended thruster + 5 lights)",
    $"fighter merged hardpoints wrong (count {fighterVis.Hardpoints.Count}, weapons {fighterVis.Hardpoints.Count(h => h.Kind == HardpointKind.Weapon)})"
);
var fighterModel = SimServer.Assets.SimAssets.TryLoad("ships/ic_fighter.glb");
Check(
    fighterModel is not null,
    "fighter GLB resolves for the geometry-merge assertion",
    "fighter GLB not found — assets dir unresolved"
);
if (fighterModel is not null)
{
    var fw0 = fighterModel.Hardpoints.First(h => h.Name == "HP_Weapon_0");
    float fws = fighterVis.ModelLength / fighterModel.LongestAxis;
    var fhp0 = fighterVis.Hardpoints[0];
    Check(
        Math.Abs(fhp0.OffX - fw0.Pos.X * fws) < 1e-4f
            && Math.Abs(fhp0.OffY - fw0.Pos.Y * fws) < 1e-4f
            && Math.Abs(fhp0.OffZ - fw0.Pos.Z * fws) < 1e-4f,
        "merged fighter def hardpoint[0] == HP_Weapon_0 pos x (5.5/LongestAxis) within 1e-4",
        $"fighter hardpoint[0] geometry wrong (def {fhp0.OffX},{fhp0.OffY},{fhp0.OffZ} vs mesh*ws {fw0.Pos.X * fws},{fw0.Pos.Y * fws},{fw0.Pos.Z * fws})"
    );
}

// The Adv Fighter flies the Enh Fighter's mesh under a paint layer, so the two must agree on every mount.
var advVis = stock.Ships.First(s => s.Name == "Adv Fighter");
Check(
    advVis.ModelName == fighterVis.ModelName && advVis.Paint == "ic_adv-fighter" && fighterVis.Paint == "",
    "Adv Fighter = the Enh Fighter mesh + its own paint",
    $"Adv Fighter model/paint wrong (model '{advVis.ModelName}', paint '{advVis.Paint}', Enh paint '{fighterVis.Paint}')"
);
Check(
    advVis
        .Hardpoints.Select(h => (h.Kind, h.Index, h.WeaponId, h.OffX, h.OffY, h.OffZ))
        .SequenceEqual(fighterVis.Hardpoints.Select(h => (h.Kind, h.Index, h.WeaponId, h.OffX, h.OffY, h.OffZ))),
    "Adv Fighter hardpoints match the Enh Fighter's",
    "Adv Fighter hardpoints differ from the Enh Fighter's on the same mesh"
);

// A hull/base that OMITS radar-signature (0 authored) must resolve to 1.0 at projection — never
// streamed as 0 (which would make it undetectable at any range). Built as a synthetic minimal
// bundle since every real stock hull/base authors an explicit signature.
var sigLessCore = new Factions.Core
{
    Hulls =
    {
        new Factions.Hull
        {
            Id = "sigless",
            Name = "SigLess",
            ClassId = 50,
        },
    },
    Stations =
    {
        new Factions.Station
        {
            Id = "sigless-base",
            Name = "SigLessBase",
            BaseTypeId = 50,
        },
    },
    Factions =
    {
        new Factions.Faction
        {
            Id = "f",
            Name = "F",
            LifepodHullId = "sigless",
            InitialStationId = "sigless-base",
        },
    },
};
var sigLessSet = FactionsContentProjection.Project(sigLessCore, new WorldConfig());
var sigLessShip = sigLessSet.Ships.First(s => s.ClassId == 50);
var sigLessBase = sigLessSet.Bases.First(b => b.BaseTypeId == 50);
Check(
    sigLessShip.RadarSignature == 1f && sigLessBase.RadarSignature == 1f,
    "loader resolved an omitted RadarSignature (0) to 1.0 for both a hull and a base",
    $"signature-less resolution wrong (ship {sigLessShip.RadarSignature}, base {sigLessBase.RadarSignature})"
);

// Guided missiles: guns (3) + missile launchers (3 racks) project into one weapon set. A launcher
// with a weapon-id becomes a WeaponKind.Missile WeaponDef sourced from its referenced missile.
Check(
    stock.Weapons.Count == 97,
    "loader projected guns + missile launchers + dispensers (32 guns [3 Gat + 3 Mini-Gun + 3 AutoCan + 3 Nanite + Rail Gun + 3 Disruptor + Galvonic + 3 Mini-AC + 2 Sniper + 3 Utl Cannon + 3 SkyCap + LongTom + SkyRip + 2 EMP Cannon] + 65 launchers [3 hunter + 2 killer + 2 EMP mine + 2 tower + caltrop + EMP + 6 quick-load + 2 pulse probe + 3 seeker + 3 quickfire + 3 anti-base + 3 dumbfire + 2 XRM anti-base + seismic + 2 resonator + 3 counter + 3 prox-mine + 2 mine pack + 3 ews-probe + 2 ripcord probe + rescue probe + 2 swarm + 3 hunter killer + 2 cruise + 2 torpedo + MRM seismic + 2 nuke + 3 hvy counter])",
    $"weapon count wrong ({stock.Weapons.Count}, expected 97)"
);
var seekerW = stock.Weapons.First(w => w.WeaponId == 3);
Check(
    seekerW.Kind == WeaponKind.Missile
        && seekerW.Damage == 20.571f
        && seekerW.ProjectileSpeed == 25f
        && seekerW.ProjectileLifeTicks == 180
        && seekerW.ProjectileRadius == 1f
        && seekerW.Mass == 4f
        && seekerW.FireIntervalTicks == 45
        && seekerW.MagazineSize == 6
        && seekerW.LockTime == 1f
        && seekerW.LockAngleRad == 0.1745f
        && seekerW.MaxLock == 1f
        && seekerW.LockRange == 1230f // as far as it flies: 25 x 6 + 60 x 6² / 2
        && seekerW.MissileAccel == 60f
        && seekerW.MissileReadyTime == 0.25f
        && seekerW.SpreadRad == 0.05f
        && seekerW.BlastPower == 0f
        && seekerW.BlastRadius == 0f
        && seekerW.ChaffResistance == 1f
        && seekerW.ModelName == "mrm-seeker"
        && seekerW.TrailColor == 0xffc890ffu
        && !seekerW.CanDamageBase
        && System.MathF.Abs(seekerW.MissileTurnRateRad - (55f * System.MathF.PI / 180f)) < 0.0001f,
    "loader projected MRM Seeker 1 launcher (missile-kind WeaponDef, incl. chaff-resistance) with ac_20's numbers",
    $"seeker weapon wrong (kind {seekerW.Kind}, dmg {seekerW.Damage}, spd {seekerW.ProjectileSpeed}, life {seekerW.ProjectileLifeTicks}, mag {seekerW.MagazineSize}, chaffRes {seekerW.ChaffResistance}, model {seekerW.ModelName}, color {seekerW.TrailColor:x})"
);

// Tier succession (Iron ordnance import, D1/D6): weapon 3 (seeker-rack-1) is obsoleted by the
// seeker-2 tech and migrates a saved loadout/spawn to weapon-id 18 (seeker-rack-2) once owned.
ushort seeker2Idx = stock.TechIndexById["seeker-2"];
Check(
    seekerW.ObsoletedByTechIdx.Length == 1
        && seekerW.ObsoletedByTechIdx[0] == seeker2Idx
        && seekerW.SucceededByWeaponId == 18,
    "seeker-rack-1 (weapon 3) is obsoleted by seeker-2 and succeeded by weapon-id 18 (seeker-rack-2)",
    $"seeker-rack-1 tier wiring wrong (obsoletedBy [{string.Join(",", seekerW.ObsoletedByTechIdx)}] vs seeker-2 idx {seeker2Idx}, succeededBy {seekerW.SucceededByWeaponId})"
);

// Chaff dispenser (weapon-id 6): Chaff-kind, decoy stats + linked cargo id, puff lifespan in ticks.
var chaffW = stock.Weapons.First(w => w.WeaponId == 6);
Check(
    chaffW.Kind == WeaponKind.Chaff
        && chaffW.ChaffStrength == 1.5f
        && chaffW.ProjectileLifeTicks == 60
        && chaffW.CargoId == 3
        && chaffW.ModelName == "counter",
    "loader projected the decoy-dispenser (chaff-kind WeaponDef)",
    $"chaff weapon wrong (kind {chaffW.Kind}, strength {chaffW.ChaffStrength}, life {chaffW.ProjectileLifeTicks}, cargo {chaffW.CargoId})"
);

// Mine dispenser (weapon-id 7): Mine-kind, cloud/arm/trigger stats + linked cargo id.
var mineW = stock.Weapons.First(w => w.WeaponId == 7);
Check(
    mineW.Kind == WeaponKind.Mine
        && mineW.MineCloudCount == 64
        && mineW.MineArmTicks == 30
        && mineW.MineCloudRadius == 100f
        && mineW.BlastPower == 111.429f
        && mineW.ProjectileLifeTicks == 450
        && mineW.MineEndurance == 685.714f
        && mineW.CargoId == 2
        && mineW.ModelName == "prox-mine",
    "loader projected the mine-dispenser (mine-kind WeaponDef)",
    $"mine weapon wrong (kind {mineW.Kind}, cloudCount {mineW.MineCloudCount}, arm {mineW.MineArmTicks}, trigger {mineW.MineTriggerRadius}, cloudR {mineW.MineCloudRadius}, cargo {mineW.CargoId})"
);

// Probe dispenser (weapon-id 8): Probe-kind, scanner-range/lifespan + linked cargo id.
var probeW = stock.Weapons.First(w => w.WeaponId == 8);
Check(
    probeW.Kind == WeaponKind.Probe
        && probeW.ProbeSightRadius == 500f
        && probeW.ProbeLifespanSec == 3600f
        && probeW.ProbeLifeTicks() == 108000
        && !probeW.IsArmedProbe()
        && probeW.CargoId == 4
        && probeW.ModelName == "ews-probe",
    "loader projected the probe-dispenser (probe-kind WeaponDef)",
    $"probe weapon wrong (kind {probeW.Kind}, sight {probeW.ProbeSightRadius}, lifespan {probeW.ProbeLifespanSec}, life-ticks {probeW.ProbeLifeTicks()}, cargo {probeW.CargoId}, model {probeW.ModelName})"
);

// Fighter default consumable hold, authored order: Allegiance's own default (ac_20.igc) of one counter
// (cargo-id 3), two fuel pods (5) and two ammo packs (6).
var fighterCargo = stock.Ships.First(s => s.ClassId == FlightModel.ClassFighter).DefaultCargo;
Check(
    fighterCargo.Select(l => (l.CargoId, (int)l.Count)).SequenceEqual([(3u, 1), (5u, 2), (6u, 2)]),
    "loader projected fighter default-cargo ([(3,1),(5,2),(6,2)])",
    $"fighter default-cargo wrong ([{string.Join(",", fighterCargo.Select(l => $"({l.CargoId},{l.Count})"))}])"
);

// Anti-base torpedo (weapon-id 5): the missile line flagged CanDamageBase — a base is a lockable
// target only for a weapon carrying this flag (D3), and only this warhead applies damage to one.
var torpedoW = stock.Weapons.First(w => w.WeaponId == 5);
Check(
    torpedoW.Kind == WeaponKind.Missile && torpedoW.CanDamageBase,
    "loader projected the anti-base-torpedo weapon (missile-kind, can-damage-base)",
    $"torpedo weapon wrong (kind {torpedoW.Kind}, can-damage-base {torpedoW.CanDamageBase})"
);

// The SRM and XRM Anti-Base lines (weapon-ids 5/22/23 and 42/43), the Cruise Missiles (90/91), the Tactical Nukes
// (95/96) and the two Seismics (44 and 94, which barely scratch one) are the only racks that hurt a base's hull;
// the SRM EMP (54) hurts its shield.
Check(
    stock
        .Weapons.Where(w => w.Kind == WeaponKind.Missile && w.CanDamageBase)
        .Select(w => w.WeaponId)
        .OrderBy(id => id)
        .SequenceEqual(new uint[] { 5, 22, 23, 42, 43, 44, 54, 90, 91, 94, 95, 96 }),
    "Missile-kind CanDamageBase weapon-ids == {5, 22, 23, 42, 43, 44, 54, 90, 91, 94, 95, 96} (SRM + XRM Anti-Base, Cruise, Nuke, Seismics, SRM EMP)",
    $"can-damage-base weapon-id set wrong: [{string.Join(", ", stock.Weapons.Where(w => w.Kind == WeaponKind.Missile && w.CanDamageBase).Select(w => w.WeaponId).OrderBy(id => id))}]"
);

// SRM Dumbfire 1 (weapon-id 24): a guided missile that needs no lock and never leads, with a low turn-rate (IGC 0.80
// rad/s). Its range is how far it flies.
var dumbfireW = stock.Weapons.First(w => w.WeaponId == 24);
Check(
    dumbfireW.Kind == WeaponKind.Missile
        && dumbfireW.LockTime == 0f
        && dumbfireW.MaxLock == 0f
        && dumbfireW.LockRange == 930f
        && System.MathF.Abs(dumbfireW.MissileTurnRateRad - 0.8f) < 0.0001f
        && !dumbfireW.CanDamageBase,
    "dumbfire-rack-1 (weapon 24) needs no lock, reaches 930 u and turns 0.8 rad/s (no base damage)",
    $"dumbfire weapon wrong (max lock {dumbfireW.MaxLock}, lockRange {dumbfireW.LockRange}, turnRateRad {dumbfireW.MissileTurnRateRad}, canDamageBase {dumbfireW.CanDamageBase})"
);

// Tier-2/3 chaff/mine/probe dispensers author NO cargo-id (D1/D2 sentinel — they're resolved
// server-side from owned techs at spawn, not indexed in _dispenserByCargo): counter-dispenser-2
// (27), prox-mine-dispenser-2 (29), ews-probe-dispenser-2 (31) all project CargoId == 0.
Check(
    stock.Weapons.First(w => w.WeaponId == 27).CargoId == 0
        && stock.Weapons.First(w => w.WeaponId == 29).CargoId == 0
        && stock.Weapons.First(w => w.WeaponId == 31).CargoId == 0,
    "tier-2 dispensers (27/29/31) author no cargo-id (CargoId == 0 sentinel)",
    $"tier-2 dispenser cargo-id wrong (27:{stock.Weapons.First(w => w.WeaponId == 27).CargoId}, 29:{stock.Weapons.First(w => w.WeaponId == 29).CargoId}, 31:{stock.Weapons.First(w => w.WeaponId == 31).CargoId})"
);

// A gun's model-name is its SALVAGE part mesh (the GLB a dropped gun is drawn as) — the stock Gat
// line authors gat-gun. Guns had no model-name before salvage, so this is the one weapon-mesh field a
// Bolt kind legitimately carries; the stray-field guard below no longer covers it.
Check(
    scoutW.ModelName == "gat-gun",
    "bolt gun projects its salvage part model (the Gat line shares gat-gun)",
    $"scout gun model-name wrong (got '{scoutW.ModelName}', expected 'gat-gun')"
);

// A bolt gun leaves every missile field zero/empty (guards the projection's Bolt path).
Check(
    scoutW.Kind == WeaponKind.Bolt
        && scoutW.MagazineSize == 0
        && scoutW.LockTime == 0f
        && scoutW.LockRange == 0f
        && scoutW.MaxLock == 0f
        && scoutW.TrailColor == 0u
        && scoutW.BlastPower == 0f
        && scoutW.BlastRadius == 0f
        // ...and the chaff/mine/probe dispenser fields stay zero/empty on a bolt gun too.
        && scoutW.ChaffResistance == 0f
        && scoutW.ChaffStrength == 0f
        && scoutW.MineCloudRadius == 0f
        && scoutW.MineCloudCount == 0
        && scoutW.MineArmTicks == 0u
        && scoutW.MineTriggerRadius == 0f
        && scoutW.CargoId == 0u
        && scoutW.ProbeSightRadius == 0f
        && scoutW.ProbeLifespanSec == 0f,
    "loader left bolt weapon's missile + dispenser fields zero/empty",
    $"scout bolt has stray missile/dispenser fields (kind {scoutW.Kind}, mag {scoutW.MagazineSize}, chaffStr {scoutW.ChaffStrength}, cloudCount {scoutW.MineCloudCount}, probeSight {scoutW.ProbeSightRadius})"
);

// Cargo items: the seeker lost its cargo-id (missiles aren't hold consumables — payload can't fit
// mass-4 seekers), so the hold lists the real consumables — proximity-mine (2) + sensor-decoy
// (3) + recon-probe (4) + ripcord-probe (7) + mine pack (8) + rescue probe (9) + pulse probe (10) + EMP mine (15) + fuel-pod (5, the fuels: section) + ammo pack (6, the ammo-packs: section,
// appended after fuels so the cargo catalog order is stable).
Check(
    stock.CargoItems.Count == 11
        && stock.CargoItems.Select(c => c.CargoId).SequenceEqual(new uint[] { 2, 8, 15, 3, 25, 4, 7, 9, 10, 5, 6 })
        && stock.CargoItems.First(c => c.CargoId == 2).Mass == 1f
        && stock.CargoItems.First(c => c.CargoId == 3).Mass == 1f
        && stock.CargoItems.First(c => c.CargoId == 3).Glyph.Length > 0
        && stock.CargoItems.First(c => c.CargoId == 4).Mass == 2f
        && stock.CargoItems.First(c => c.CargoId == 4).ChargesPerPack == 2
        && stock.CargoItems.First(c => c.CargoId == 4).Glyph.Length > 0,
    "loader projected cargo items from expendables in catalog order (mine + mine pack + EMP mine + decoy + capital decoy + probe + ripcord probe + rescue probe + pulse probe + fuel pod + ammo pack)",
    $"cargo items wrong (count {stock.CargoItems.Count}, ids {string.Join(",", stock.CargoItems.Select(c => c.CargoId))})"
);

// What costs money each launch, and nothing else does (ac_20.igc).
{
    string priced = string.Join(
        ", ",
        stock.Weapons.Where(w => w.RoundPrice != 0).OrderBy(w => w.WeaponId).Select(w => $"{w.Name} {w.RoundPrice}")
    );
    Check(
        priced
            == "Ripcord Probe Dispenser 500, Ripcord Probe Dispenser 2 500, Rescue Probe Dispenser 250, LRM 2-Side Resonator 1000, LRM 1-Side Resonator 1000",
        "both Ripcord Probes, the Rescue Probe and both resonators have Allegiance's price",
        $"priced: {priced}"
    );
}

// Fuel pod (cargo-id 5): pure cargo — FuelPerCharge > 0 marks it a fuel item (999 authored =
// "≥ every tank ⇒ full refill"); every dispenser-backed cargo item projects FuelPerCharge 0.
Check(
    stock.CargoItems.First(c => c.CargoId == 5).FuelPerCharge == 999f
        && stock.CargoItems.First(c => c.CargoId == 5).Mass == 1f
        && stock.CargoItems.First(c => c.CargoId == 5).ChargesPerPack == 1
        && stock.CargoItems.First(c => c.CargoId == 5).Glyph.Length > 0
        && stock.CargoItems.Where(c => c.CargoId != 5).All(c => c.FuelPerCharge == 0f),
    "loader projected the fuel pod (FuelPerCharge 999, mass 1) and left the dispensers at 0",
    $"fuel pod wrong (yield {stock.CargoItems.First(c => c.CargoId == 5).FuelPerCharge}, mass {stock.CargoItems.First(c => c.CargoId == 5).Mass})"
);

// Ammo pack (cargo-id 6): the fuel pod's twin — AmmoPerCharge 1000 (IGC amount) marks it an ammo
// item, loads over 2 s (60 ticks) out of the hold; every other cargo item projects AmmoPerCharge 0.
var ammoPack = stock.CargoItems.First(c => c.CargoId == 6);
Check(
    ammoPack.AmmoPerCharge == 1000
        && ammoPack.FuelPerCharge == 0f
        && ammoPack.Mass == 1f
        && ammoPack.ChargesPerPack == 1
        && ammoPack.ReloadTicks == 60
        && ammoPack.Glyph == "◓"
        && ammoPack.ModelName == "ammo-pack"
        && stock.CargoItems.Where(c => c.CargoId != 6).All(c => c.AmmoPerCharge == 0),
    "loader projected the ammo pack (cargo-id 6: AmmoPerCharge 1000, mass 1, 60-tick load, ammo-pack) and left the rest at 0",
    $"ammo pack wrong (ammo {ammoPack.AmmoPerCharge}, fuel {ammoPack.FuelPerCharge}, mass {ammoPack.Mass}, load {ammoPack.ReloadTicks}, glyph '{ammoPack.Glyph}', model {ammoPack.ModelName})"
);

// A second ammo-pack line is refused: both peers load every ammo charge at the FIRST line's numbers.
var secondAmmo = new CargoItemDef
{
    CargoId = 99,
    Name = "Ammo Pack II",
    AmmoPerCharge = 500,
    Mass = 1f,
    ChargesPerPack = 1,
};
var secondAmmoErrors = ContentValidator.Validate(
    stock.Ships,
    stock.Weapons,
    stock.Bases,
    stock.CargoItems.Append(secondAmmo).ToList(),
    stock.Techs,
    stock.Developments,
    stock.StationCatalog,
    stock.Equipment
);
Check(
    secondAmmoErrors.Count == 1 && secondAmmoErrors[0].Contains("second ammo-pack line"),
    "ContentValidator refuses a second ammo-pack line (one pack kind loads the magazine)",
    $"second ammo line not refused exactly once: [{string.Join("; ", secondAmmoErrors)}]"
);
string[] AmmoPackMismatches() =>
    stock
        .Ships.Where(s =>
            s.DefaultCargo.Any(l => l.CargoId == 6)
            != s.Hardpoints.Any(h =>
                h.Kind is HardpointKind.Weapon or HardpointKind.Turret
                && stock.Weapons.Any(w => w.WeaponId == h.WeaponId && w.AmmoPerShot > 0)
            )
        )
        .Select(s => s.Name)
        .ToArray();

// The missile a hull launches with: Seekers on the scouts, Dumbfires on the fighters (IGC preferredPartsTypes).
uint DefaultRack(byte cls) =>
    stock
        .Ships.First(s => s.ClassId == cls)
        .Hardpoints.First(h => h.Kind == HardpointKind.Weapon && h.Mount == WeaponMountKind.Missile)
        .WeaponId;
Check(
    DefaultRack(0) == 3 && DefaultRack(8) == 3 && DefaultRack(14) == 55 && DefaultRack(1) == 24 && DefaultRack(6) == 24,
    "scouts launch with a Seeker rack and fighters with a Dumbfire rack",
    $"default racks wrong (scouts {DefaultRack(0)}/{DefaultRack(8)}/{DefaultRack(14)}, fighters {DefaultRack(1)}/{DefaultRack(6)})"
);
Check(
    AmmoPackMismatches().Length == 0,
    "every stock hull whose default guns draw ammo carries ammo packs by default, and no other does (IGC)",
    $"ammo packs don't match the guns on: [{string.Join(",", AmmoPackMismatches())}]"
);

// Booster fuel: the tank is a HULL stat (IGC maxFuel, dock-only everywhere), the drain belongs to the
// equipped afterburner PART — the default here, Booster 1. Every booster-slot hull authors a tank; the
// scout's feeds only the Retro Booster, which it has to research and fit.
float DefaultBoosterDrain(ShipClassDef h) =>
    h.DefaultEquipmentFor(EquipmentDef.SlotAfterburner) is var ab && ab != EquipmentDef.NoEquipment
        ? stock.Equipment[ab].FuelDrain
        : 0f;
var fighter = stock.Ships.First(s => s.ClassId == FlightModel.ClassFighter);
Check(
    fighter.MaxFuel == 13f && fighter.AbFuelRecharge == 0f && DefaultBoosterDrain(fighter) == 0.9999f,
    "loader projected fighter tank (IGC 13, dock-only) + default Booster 1 drain (0.9999/s)",
    $"fighter fuel wrong (max {fighter.MaxFuel}, drain {DefaultBoosterDrain(fighter)}, recharge {fighter.AbFuelRecharge})"
);
Check(
    scout.MaxFuel == 4f
        && scout.AbFuelRecharge == 0f
        && scout.DefaultEquipmentFor(EquipmentDef.SlotAfterburner) == EquipmentDef.NoEquipment
        && scout
            .AllowedEquipment.Where(id => stock.Equipment[id].Slot == EquipmentDef.SlotAfterburner)
            .Select(id => stock.Equipment[id].Name)
            .SequenceEqual(["Retro Booster"]),
    "loader projected scout with a small tank, no default booster and only the Retro Booster allowed",
    $"scout fuel wrong (max {scout.MaxFuel}, recharge {scout.AbFuelRecharge}, default booster {scout.DefaultEquipmentFor(EquipmentDef.SlotAfterburner)})"
);

// Lt Interceptor (cls 3): the dock-only booster hull — IGC tank 13, no in-flight regen, and its
// authored default hold carries the 3-pod fuel reserve (cargo-id 5) alongside the decoys.
var interceptor = stock.Ships.First(s => s.ClassId == 3);
Check(
    interceptor.MaxFuel == 13f && DefaultBoosterDrain(interceptor) == 0.9999f && interceptor.AbFuelRecharge == 0f,
    "loader projected interceptor booster fuel (IGC tank 13 / Booster 1 drain 0.9999 / dock-only)",
    $"interceptor fuel wrong (max {interceptor.MaxFuel}, drain {DefaultBoosterDrain(interceptor)}, recharge {interceptor.AbFuelRecharge})"
);
Check(
    interceptor.DefaultCargo.Any(l => l.CargoId == 5 && l.Count == 3),
    "interceptor default-cargo carries 3 fuel pods",
    $"interceptor default-cargo wrong ([{string.Join(",", interceptor.DefaultCargo.Select(l => $"({l.CargoId},{l.Count})"))}])"
);

// The mesh's chin mount (HP_Weapon_0) is reserved for a heavier hull on the same GLB. No YAML entry binds
// it here, so on the Lt Interceptor it must stay out of the loadout, behind the two armed mounts.
var interceptorGuns = interceptor.Hardpoints.Where(h => h.Kind == HardpointKind.Weapon).ToArray();
Check(
    interceptorGuns.Length == 3
        && interceptorGuns.Take(2).All(h => h.WeaponId == 9)
        && interceptorGuns[2] is { Index: 0, WeaponId: HardpointDef.NoWeapon, Mount: WeaponMountKind.NonMountable },
    "interceptor flies two Mini-Guns; the mesh's chin mount is not a loadout slot",
    $"interceptor weapon mounts wrong ([{string.Join(",", interceptorGuns.Select(h => $"({h.Index},{h.WeaponId},{h.Mount})"))}])"
);

// launch-station-classes (2026-07-21): the Devastator's authored [shipyard] list projects to
// LaunchClassMask 1 << StationClassId.Shipyard(2), and so do the other capital ships'; the rest stay 0 (unrestricted).
var devastatorDef = stock.Ships.First(s => s.ClassId == 7);
Check(
    devastatorDef.LaunchClassMask == 1 << 2,
    "loader projected Devastator launch-station-classes [shipyard] to LaunchClassMask 1 << 2",
    $"Devastator LaunchClassMask wrong (got {devastatorDef.LaunchClassMask})"
);
Check(
    stock.Ships.All(s => s.LaunchClassMask == (s.ClassId is 7 or 30 or 31 or 32 or 37 ? 1 << 2 : 0)),
    "the Devastator, Frigate, Assault Ship, Cruiser and Attack Carrier launch from Shipyards only; every other hull is unrestricted",
    $"wrong LaunchClassMask: [{string.Join(",", stock.Ships.Where(s => s.LaunchClassMask != 0).Select(s => $"{s.Name} {s.LaunchClassMask}"))}]"
);

// ---- Capital ships (#142), ac_20.igc on our scales: hull x0.342857, mass x1.2, speed x0.8333, prices as they are ----
{
    string Row(byte id)
    {
        var s = stock.Ships.First(x => x.ClassId == id);
        int Stations(HardpointKind kind) =>
            s.Hardpoints.Count(h => h.Kind == kind && h.Mount != WeaponMountKind.NonMountable);
        return FormattableString.Invariant(
            $"{s.Name}: {s.Cost} cr, hull {s.MaxHull}, mass {s.Mass}, speed {s.MaxSpeed}, turn {s.RateYawDeg}, energy {s.MaxEnergy}, ammo {s.MaxAmmo}, length {s.ModelLength}, mounts {Stations(HardpointKind.Weapon)}, turrets {Stations(HardpointKind.Turret)}, roles {s.Roles}"
        );
    }
    var expected = new (byte Id, string Row)[]
    {
        (
            30,
            "Frigate: 1000 cr, hull 857, mass 3000, speed 75, turn 8, energy 3000, ammo 1800, length 66.7, mounts 2, turrets 2, roles 2"
        ),
        (
            31,
            "Assault Ship: 3000 cr, hull 686, mass 3000, speed 100, turn 12, energy 4000, ammo 1600, length 50, mounts 2, turrets 2, roles 16"
        ),
        (
            32,
            "Cruiser: 2000 cr, hull 1200, mass 6000, speed 58.3, turn 7.4, energy 3000, ammo 2688, length 100, mounts 2, turrets 3, roles 2"
        ),
    };
    foreach (var (id, row) in expected)
        Check(Row(id) == row, row, $"got  {Row(id)}\n      want {row}");

    // Every manned gun points out of the hull it sits on.
    var inward = stock
        .Ships.Where(s => s.ClassId is 30 or 31 or 32)
        .SelectMany(s =>
            s.Hardpoints.Where(h =>
                    h.Kind == HardpointKind.Turret
                    && h.Mount != WeaponMountKind.NonMountable
                    && h.OffX * h.DirX + h.OffY * h.DirY <= 0f
                )
                .Select(h => $"{s.Name} T{h.Index}")
        )
        .ToList();
    Check(
        inward.Count == 0,
        "every capital turret faces outward",
        $"turrets facing into the hull: {string.Join(", ", inward)}"
    );
}

// The Attack Carrier's rack has no node in the mesh: hulls.yaml places it. The drone carriers share the mesh and get none.
{
    var attack = stock.Ships.Single(s => s.Name == "Attack Carrier");
    var seeker = stock.Weapons.Single(w => w.WeaponId == 3);
    var racks = attack.Hardpoints.Where(h => h.Mount == WeaponMountKind.Missile).ToList();
    Check(
        racks is [{ Kind: HardpointKind.Weapon, Index: 1, WeaponId: 3, OffZ: > 45f, DirZ: 1f }]
            && attack.MagazineOf(seeker) == 12
            && attack.SpareRacks == 3,
        "the Attack Carrier has one rack under the bow: 12 MRM Seeker 1 in it and 3 spare racks",
        $"Attack Carrier rack wrong ({string.Join(",", racks.Select(h => $"{h.Index}:{h.WeaponId} at {h.OffX},{h.OffY},{h.OffZ}"))}; {attack.MagazineOf(seeker)} rounds, {attack.SpareRacks} spares)"
    );
    Check(
        stock
            .Ships.Where(s => s.Name is "Carrier" or "Enh Carrier")
            .All(s => s.Hardpoints.All(h => h.Mount != WeaponMountKind.Missile) && s.SpareRacks == 0),
        "the drone carriers have no rack",
        "a drone carrier has a rack"
    );
}

// Bomber: 3 armed weapon mounts, all positioned by the mesh — Gat 1 (HP_Weapon_0/3, cheek pair) and the
// anti-base torpedo rack (HP_Weapon_4, weapon-id 5). The chin pair (HP_Weapon_1/2) is unbound, so no
// loadout slot. Its 2 turret nodes (HP_Turret_0/1) are BOUND as crew-served stations.
Check(
    bomber
        .Hardpoints.Where(h => h.Kind == HardpointKind.Weapon && h.WeaponId != HardpointDef.NoWeapon)
        .Select(h => (h.Index, h.WeaponId))
        .SequenceEqual([((byte)0, 0u), ((byte)3, 0u), ((byte)4, 5u)])
        && bomber.Hardpoints.Count(h => h.Kind == HardpointKind.Weapon && h.Mount == WeaponMountKind.NonMountable) == 2
        && bomber.Hardpoints[0].OffX < 0f
        && bomber.Hardpoints[1].OffX > 0f
        && bomber.Hardpoints.Count(h => h.Kind == HardpointKind.Turret) == 2,
    "merged bomber hardpoints (3 armed mounts: 2 Gat + torpedo rack; 2 chin mounts out of use; 2 turret stations)",
    $"bomber merged hardpoints wrong (weapons {bomber.Hardpoints.Count(h => h.Kind == HardpointKind.Weapon)}, ids [{string.Join(",", bomber.Hardpoints.Where(h => h.Kind == HardpointKind.Weapon).Select(h => h.WeaponId))}])"
);

// ---- Crew-served TURRET STATIONS (proto 41) -----------------------------------------------
// An authored `kind: turret` entry binds its HP_Turret_N mesh node and projects an ARMED station:
// the named gun on a Gun mount (the hangar filter + the server's turret-gun gate read that Mount).
// The gun does NOT count against payload-capacity — a crew station is not hold cargo.
var bomberTurrets = bomber.Hardpoints.Where(h => h.Kind == HardpointKind.Turret).ToList();
Check(
    bomberTurrets.Count == 2 && bomberTurrets.All(h => h.WeaponId == 12 && h.Mount == WeaponMountKind.Gun),
    "bomber authors 2 crew turret stations (PW AutoCan 1, Gun mount)",
    $"bomber turret stations wrong ({string.Join(",", bomberTurrets.Select(h => $"{h.Index}:{h.WeaponId}/{h.Mount}"))})"
);

// The mesh has a fourth turret node, near the bow, that no entry binds: it stays a marker.
var devastatorTurrets = devastatorDef
    .Hardpoints.Where(h => h.Kind == HardpointKind.Turret && h.Mount != WeaponMountKind.NonMountable)
    .ToList();
Check(
    devastatorTurrets.Count == 3 && devastatorTurrets.All(h => h.WeaponId == 80 && h.Mount == WeaponMountKind.Gun),
    "Devastator authors 3 crew turret stations (SkyCap 1, Gun mount)",
    $"Devastator turret stations wrong ({string.Join(",", devastatorTurrets.Select(h => $"{h.Index}:{h.WeaponId}/{h.Mount}"))})"
);

// ---- Turret ZENITH (proto 42, aim + fire) ----------------------------------------------------
// A station's Dir is its outward mount normal — the mesh HP_Turret nodes point +Z INTO the hull, so
// the geometry merge negates them. Pinned by sign on every stock station so a re-export that flips
// the convention fails here rather than as a turret firing through its own hull.
static string DirOf(HardpointDef h) => $"{h.Index}:({h.DirX:0.00},{h.DirY:0.00},{h.DirZ:0.00})";
Vec3Like Z(HardpointDef h) => new(h.DirX, h.DirY, h.DirZ);
Check(
    bomberTurrets.Count == 2
        && Z(bomberTurrets[0]).Y > 0.9f // T1 dorsal: straight up
        && Z(bomberTurrets[1]).Z < -0.9f // T2 tail: straight back
        && bomberTurrets.All(h => Math.Abs(Z(h).Len() - 1f) < 1e-3f),
    "bomber turret zeniths: T1 dorsal (+Y), T2 tail (−Z)",
    $"bomber turret zeniths wrong ({string.Join(" ", bomberTurrets.Select(DirOf))})"
);

// Slew tuning (the client-side limit on a gunner's SUSTAINED turn rate): the bomber leaves it
// unauthored and so takes world.yaml `turret.default-slew-deg` (stock = the TurretAim default), the
// Devastator authors a heavier mount; a non-turret hardpoint always streams 0.
Check(
    bomberTurrets.All(h => Math.Abs(h.TurretSlewRad - (float)(TurretAim.DefaultSlewDeg * Math.PI / 180.0)) < 1e-4f)
        && devastatorTurrets.All(h => Math.Abs(h.TurretSlewRad - (float)(110.0 * Math.PI / 180.0)) < 1e-4f)
        && bomber.Hardpoints.Where(h => h.Kind != HardpointKind.Turret).All(h => h.TurretSlewRad == 0f),
    $"turret slew: bomber stations take the world default ({TurretAim.DefaultSlewDeg:0}°/s), Devastator authors 110°/s, other kinds stream 0",
    $"turret slew wrong (bomber {string.Join(",", bomberTurrets.Select(h => $"{h.TurretSlewRad:0.00}"))}; devastator {string.Join(",", devastatorTurrets.Select(h => $"{h.TurretSlewRad:0.00}"))})"
);

// The drawn gun: the hull names the GLB, each station authors its size, other kinds stream 0.
Check(
    bomber.TurretModel == "small-turret"
        && devastatorDef.TurretModel == "large-turret"
        && bomberTurrets.All(h => h.TurretSize == 1f)
        && devastatorTurrets.All(h => Math.Abs(h.TurretSize - 0.47f) < 1e-4f)
        && bomber.Hardpoints.Where(h => h.Kind != HardpointKind.Turret).All(h => h.TurretSize == 0f),
    "turret model + size: Bomber small-turret at 1, Devastator large-turret at 0.47, other kinds stream 0",
    $"turret size wrong (bomber {string.Join(",", bomberTurrets.Select(h => $"{h.TurretSize:0.00}"))}; devastator {string.Join(",", devastatorTurrets.Select(h => $"{h.TurretSize:0.00}"))})"
);

// The world default is CONFIGURABLE per server: a world authoring `turret.default-slew-deg: 90`
// moves every station that authors no `slew-deg` (the bomber) and leaves an authored one (the
// Devastator's 110) alone; a negative default refuses to boot.
{
    string stockWorld = File.ReadAllText(worldPath);
    string sweptPath = Path.Combine(Path.GetDirectoryName(worldPath)!, "world.turret-sweep.yaml");
    File.WriteAllText(sweptPath, stockWorld.Replace("default-slew-deg: 180", "default-slew-deg: 90"));
    var swept = ContentLoader.Load(stockPath, sweptPath);
    var sweptBomber = swept
        .Ships.First(s => s.ClassId == FlightModel.ClassBomber)
        .Hardpoints.Where(h => h.Kind == HardpointKind.Turret)
        .ToList();
    var sweptDev = swept
        .Ships.First(s => s.ClassId == devastatorDef.ClassId)
        .Hardpoints.Where(h => h.Kind == HardpointKind.Turret && h.Mount != WeaponMountKind.NonMountable)
        .ToList();
    Check(
        stockWorld.Contains("default-slew-deg: 180")
            && sweptBomber.Count == 2
            && sweptBomber.All(h => Math.Abs(h.TurretSlewRad - (float)(90.0 * Math.PI / 180.0)) < 1e-4f)
            && sweptDev.All(h => Math.Abs(h.TurretSlewRad - (float)(110.0 * Math.PI / 180.0)) < 1e-4f),
        "world turret.default-slew-deg feeds stations with no slew-deg; an authored slew-deg still wins",
        $"world default slew not applied (bomber {string.Join(",", sweptBomber.Select(h => $"{h.TurretSlewRad:0.00}"))}; devastator {string.Join(",", sweptDev.Select(h => $"{h.TurretSlewRad:0.00}"))})"
    );
    File.WriteAllText(sweptPath, stockWorld.Replace("default-slew-deg: 180", "default-slew-deg: -5"));
    bool refused = false;
    try
    {
        ContentLoader.Load(stockPath, sweptPath);
    }
    catch (Exception)
    {
        refused = true;
    }
    Check(refused, "a negative turret.default-slew-deg refuses to load", "a negative turret.default-slew-deg loaded");
    File.Delete(sweptPath);
}

// Ordnance that no stock weapon uses yet (issue #136), authored into a copy of the bundle: a gun whose shot explodes
// and ignores the ship's speed, a rack that fires a salvo, and an armed probe.
{
    string core = Path.GetDirectoryName(stockPath)!,
        copy = Path.Combine(AppContext.BaseDirectory, "content", "ordnance");
    foreach (string from in Directory.GetFiles(core, "*.yaml", SearchOption.AllDirectories))
    {
        string to = Path.Combine(copy, Path.GetRelativePath(core, from));
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Copy(from, to, overwrite: true);
    }
    void Author(string file, string entry, string lines)
    {
        string path = Path.Combine(copy, file);
        string yaml = File.ReadAllText(path);
        if (!yaml.Contains($"- id: {entry}\n"))
            throw new InvalidOperationException($"{file} has no {entry}");
        File.WriteAllText(path, yaml.Replace($"- id: {entry}\n", $"- id: {entry}\n{lines}"));
    }
    Author(
        "projectiles.yaml",
        "gat-bolt-1",
        "    blast-power: 11.25\n    blast-radius: 10\n    ignore-ship-velocity: true\n"
    );
    Author("launchers.yaml", "seeker-rack-1", "    launch-count: 5\n");
    Author(
        "expendables.yaml",
        "ews-probe-1",
        "    projectile-id: gat-bolt-1\n    burst-time: 0.2\n    dispersion: 0.01\n    accuracy: 0.9\n    ammo: -1\n    arm-delay: 5\n"
            + "    abilities: [shoot-ships, shoot-missiles, shoot-stations]\n"
    );
    // The probe takes its shot's flight time from the projectile, which guns author in ticks of their own.
    string shots = Path.Combine(copy, "projectiles.yaml");
    File.WriteAllText(shots, File.ReadAllText(shots).Replace("- id: gat-bolt-1\n", "- id: gat-bolt-1\n    lifespan: 2\n"));

    var weapons = ContentLoader.Load(Path.Combine(copy, "core.manifest.yaml"), worldPath).Weapons;
    var gun = weapons.First(w => w.WeaponId == 0);
    var rack = weapons.First(w => w.WeaponId == 3);
    var tower = weapons.First(w => w.WeaponId == 8);
    Check(
        gun is { BlastPower: 11.25f, BlastRadius: 10f, IgnoreShipVelocity: true } && gun.Explodes(),
        "a projectile's blast and ignore-ship-velocity reach the gun that fires it",
        $"gun: blast {gun.BlastPower} r {gun.BlastRadius}, ignores speed {gun.IgnoreShipVelocity}"
    );
    Check(
        rack is { LaunchCount: 5, SpreadRad: 0.05f },
        "a rack's launch-count and its missile's dispersion reach the rack",
        $"rack: {rack.LaunchCount} at once, spread {rack.SpreadRad}"
    );
    Check(
        tower.IsArmedProbe()
            && tower
                is { Damage: 2.194f, ProjectileSpeed: 600f, ProjectileLifeTicks: 60, BlastRadius: 10f, SpreadRad: 0.01f }
            && tower is { ProbeFireTicks: 6, ProbeArmTicks: 150, ProbeAccuracy: 0.9f, ProbeAmmo: -1, CanDamageBase: true }
            && tower.ProbeTargets == (ProbeTargets.Ships | ProbeTargets.Missiles | ProbeTargets.Bases)
            && tower.DamageVs.SequenceEqual(gun.DamageVs)
            && tower.ProbeLifeTicks() == 108000,
        "a probe with a projectile is armed: its gun, timing and targets come through",
        $"probe: damage {tower.Damage}, speed {tower.ProjectileSpeed}, life {tower.ProjectileLifeTicks}, every {tower.ProbeFireTicks}, "
            + $"arms in {tower.ProbeArmTicks}, accuracy {tower.ProbeAccuracy}, ammo {tower.ProbeAmmo}, targets {tower.ProbeTargets}"
    );
    var plain = stock.Weapons;
    string Names(Func<WeaponDef, bool> which) => string.Join(", ", plain.Where(which).Select(w => w.Name));
    Check(
        Names(w => w.IsArmedProbe()) == "Tower AC, Tower SC"
            && plain
                .Where(w => w.LaunchCount > 1)
                .Select(w => (w.WeaponId, w.LaunchCount))
                .ToHashSet()
                .SetEquals([(85u, (byte)5), (86u, (byte)5), (92u, (byte)2), (93u, (byte)2)])
            && plain
                .Where(w => w.IgnoreShipVelocity)
                .Select(w => w.WeaponId)
                .ToHashSet()
                .SetEquals([66u, 67u, 68u, 69u, 70u, 84u])
            && plain
                .Where(w => w.Kind.IsGun() && w.Explodes())
                .Select(w => w.WeaponId)
                .Order()
                .SequenceEqual([52u, 53u, 80u, 81u, 82u, 83u, 84u]),
        "the EMP Cannons and the capital guns explode, only the stealth guns and the SkyRip ignore their ship's speed, only Killer Swarms and Torpedoes fire salvos, and only the towers are armed probes",
        $"ignore their ship's speed: {Names(w => w.IgnoreShipVelocity)}; armed: {Names(w => w.IsArmedProbe())}; salvos: {Names(w => w.LaunchCount > 1)}; explode: {Names(w => w.Kind.IsGun() && w.Explodes())}"
    );
    Directory.Delete(copy, recursive: true);
}
Check(
    devastatorTurrets.Count == 3
        && Z(devastatorTurrets[0]).Y < -0.9f // T1 belly
        && Z(devastatorTurrets[1]) is { X: > 0.4f, Y: > 0.8f } // T2 port shoulder: up and out
        && Z(devastatorTurrets[2]) is { X: < -0.4f, Y: > 0.8f } // T3 starboard shoulder
        && devastatorTurrets.All(h => Math.Abs(Z(h).Len() - 1f) < 1e-3f),
    "Devastator turret zeniths: belly −Y, port shoulder +X/+Y, starboard shoulder −X/+Y",
    $"Devastator turret zeniths wrong ({string.Join(" ", devastatorTurrets.Select(DirOf))})"
);

// An UNAUTHORED turret (a bare HP_Turret mesh node the geometry merge appends, or a hand-built def)
// is a MARKER, not a station: NoWeapon on a NonMountable mount. It used to project weapon-id 0 =
// PW Gat Gun 1 on an Any mount, which read as a free armed station on every base in the game.
// Synthetic, since every stock turret entry now binds a gun.
var bareTurretCore = new Factions.Core
{
    Hulls =
    {
        new Factions.Hull
        {
            Id = "bare-turret",
            Name = "BareTurret",
            ClassId = 51,
            Hardpoints =
            {
                new Factions.Hardpoint
                {
                    Kind = Factions.RuntimeHardpointKind.Turret,
                    Index = 0,
                    DirZ = 1,
                },
            },
        },
    },
    Stations =
    {
        new Factions.Station
        {
            Id = "bare-turret-base",
            Name = "BareTurretBase",
            BaseTypeId = 51,
        },
    },
    Factions =
    {
        new Factions.Faction
        {
            Id = "f",
            Name = "F",
            LifepodHullId = "bare-turret",
            InitialStationId = "bare-turret-base",
        },
    },
};
var bareTurret = FactionsContentProjection
    .Project(bareTurretCore, new WorldConfig())
    .Ships.First(s => s.ClassId == 51)
    .Hardpoints.Single(h => h.Kind == HardpointKind.Turret);
Check(
    bareTurret.WeaponId == HardpointDef.NoWeapon && bareTurret.Mount == WeaponMountKind.NonMountable,
    "an unauthored turret node projects a marker (NoWeapon + NonMountable), not an armed station",
    $"unauthored turret wrong (weapon {bareTurret.WeaponId}, mount {bareTurret.Mount})"
);
var garrison = stock.Bases.First();
Check(
    garrison.MaxHealth == 2000f && garrison.Radius == 90f,
    "loader parsed base",
    $"base wrong (hp {garrison.MaxHealth}, r {garrison.Radius})"
);

// Garrison hardpoints are entirely GLB-sourced (no YAML entries): ic_garrison.glb (pristine ss27
// art) supplies 4 turrets, 44 lights, 10 docking entrances (2 doors of 5), 2 docking exits = 60,
// appended by kind byte, then index.
Check(
    garrison.Hardpoints.Count == 60
        && garrison.Hardpoints.Count(h => h.Kind == HardpointKind.Turret) == 4
        // stations.yaml binds none of them, so all 4 stay markers — not armed crew stations
        && garrison
            .Hardpoints.Where(h => h.Kind == HardpointKind.Turret)
            .All(h => h.WeaponId == HardpointDef.NoWeapon && h.Mount == WeaponMountKind.NonMountable)
        && garrison.Hardpoints.Count(h => h.Kind == HardpointKind.Light) == 44
        && garrison.Hardpoints.Count(h => h.Kind == HardpointKind.DockingEntrance) == 10
        && garrison.Hardpoints.Count(h => h.Kind == HardpointKind.DockingExit) == 2,
    "merged garrison hardpoints (60: 4 turrets + 44 lights + 10 docking entrances + 2 docking exits, all from ic_garrison.glb)",
    $"garrison merged hardpoints wrong (count {garrison.Hardpoints.Count}, kinds {string.Join(",", garrison.Hardpoints.Select(h => h.Kind))})"
);
Check(
    garrison.ScannerRange == 3600f && garrison.RadarSignature == 2.5f,
    "loader projected garrison vision fields",
    $"garrison vision wrong (range {garrison.ScannerRange}, sig {garrison.RadarSignature})"
);
Check(
    stock.World.SectorScale == 2.25f && stock.World.AsteroidDensity == 1.0f && stock.World.FogOfWar,
    "loader parsed world knobs (incl. fog-of-war)",
    $"world wrong (scale {stock.World.SectorScale}, density {stock.World.AsteroidDensity}, fog {stock.World.FogOfWar})"
);

// Server-side tuning blocks project through (authored world.yaml values == the stock initializers,
// so a silently-dropped key would still pass here — the raw-YAML parse is asserted on the DTO
// below; this guards the PROJECTION seam, one knob per block).
Check(
    stock.World.Ai.MaxPigsPerTeam == 5
        && stock.World.Ai.JukePeriodSeconds == 0.65f
        && stock.World.Combat.CollisionDamageMinSpeed == 4f
        && stock.World.Mechanics.RescueRadiusMult == 4f
        && stock.World.Seeding.BeltAreaDensity == 1.4e-5f
        && stock.World.AlephRadarSignature == 1.4f,
    "loader projected the world tuning blocks (ai/combat/mechanics/seeding)",
    $"tuning wrong (pigs {stock.World.Ai.MaxPigsPerTeam}, juke {stock.World.Ai.JukePeriodSeconds}, "
        + $"min-speed {stock.World.Combat.CollisionDamageMinSpeed}, rescue {stock.World.Mechanics.RescueRadiusMult}, "
        + $"belt {stock.World.Seeding.BeltAreaDensity}, aleph-sig {stock.World.AlephRadarSignature})"
);

// The raw world.yaml parse: the tuning blocks parse from their kebab-case keys onto the NULLABLE
// WorldDef fields (the deserializer ignores unmatched properties, so a key mismatch would SILENTLY
// fall back to stock at projection — the authored values equal stock, making that invisible above).
// Asserting the parsed nullables are non-null catches it; one tricky key per block.
var worldDef = ServerYaml.Deserialize<WorldDef>(File.ReadAllText(worldPath));
Check(
    worldDef is { Id: 0, SectorScale: 2.25, AsteroidDensity: 1.0 }
        && worldDef.Ai is { BrainHz: 5, MaxPigsPerTeam: 5, AimWobbleMaxRad: 0.05 }
        && worldDef.Combat is { CollisionDamageScale: 0.003857, MineRadiusRef: 27.75, KillBonusHalfKills: 4 }
        && worldDef.Mechanics is { ReconnectGraceSeconds: 5, PodLifetimeSeconds: 200 }
        && worldDef.Seeding is { FieldAreaDensity: 2.6e-6, BaseYJitter: 80, BeltRockMax: 100 }
        && worldDef.AlephRadarSignature == 1.4
        && worldDef.RockRadarSignature == 2.0,
    "world.yaml tuning blocks (ai/combat/mechanics/seeding) parse from kebab-case keys",
    $"world.yaml parse wrong (brain-hz {worldDef.Ai?.BrainHz}, dmg-scale {worldDef.Combat?.CollisionDamageScale}, "
        + $"field-density {worldDef.Seeding?.FieldAreaDensity}, "
        + $"aleph-sig {worldDef.AlephRadarSignature})"
);

// 2h. Tech-path catalog (Stage-4): techs / developments / station catalog project in authored order
// and stream in MsgDefs. Tech references ride the wire as u16 INDICES into the tech list, so resolve
// them via TechIndexById rather than hardcoding an index.
Check(
    stock.Techs.Count == 125
        && stock.TechIndexById.Count == 125
        && stock.TechIndexById["seeker-2"] == 15
        && stock.TechIndexById["sm-shield-2"] == 29
        && stock.TechIndexById["hvy-booster"] == 40
        && stock.TechIndexById["ripcord-1"] == 41
        && stock.TechIndexById["ship-shield-1"] == 46,
    "loader projected 125 Iron Coalition techs (+14 ordnance at 15-28, +12 equipment at 29-40: sm-shield-2 29 … hvy-booster 40, ripcord-1 41, stat boosts 42-46, Supremacy + Garrison 47-64, research-base 65, then Expansion 20, Tactical 21, then capital ships and heavy weapons, carriers)",
    $"tech count wrong (techs {stock.Techs.Count}, index {stock.TechIndexById.Count})"
);

// dev-gat-2 gates on the (forward-declared) supremacy-1 tech — resolved by index off the tech list.
ushort supremacyIdx = stock.TechIndexById["supremacy-1"];
var devGat2 = stock.Developments.First(d => d.Id == "dev-gat-2");
Check(
    devGat2.RequiredTechIdx.Length == 1
        && devGat2.RequiredTechIdx[0] == supremacyIdx
        && stock.Techs[supremacyIdx].Id == "supremacy-1",
    "dev-gat-2 RequiredTechIdx resolves (by index) to the supremacy-1 tech",
    $"dev-gat-2 required-tech wrong (idx [{string.Join(",", devGat2.RequiredTechIdx)}], supremacy-1 idx {supremacyIdx})"
);
Check(
    stock.StationCatalog.Single(x => x.Id == "supremacy").GrantedTechIdx.Contains(stock.TechIndexById["research-base"]),
    "the Supremacy counts as a research base",
    "the Supremacy doesn't grant research-base"
);
{
    ushort attackCarrier = stock.TechIndexById["attack-carrier"];
    Check(
        stock
            .StationCatalog.Where(x => x.Id is "supremacy" or "expansion")
            .All(x => x.GrantedTechIdx.Contains(attackCarrier))
            && stock.Developments.Single(d => d.Id == "dev-upgrade-medium-class").GrantedTechIdx.Contains(attackCarrier)
            && stock.Developments.Single(d => d.Id == "dev-upgrade-heavy-class").GrantedTechIdx.Contains(attackCarrier),
        "a Supremacy, an Expansion or Upgrade Medium or Heavy Class opens the Attack Carrier",
        "the Attack Carrier's tech is not granted by the Supremacy, the Expansion and both class upgrades"
    );
}
Check(
    stock.Developments.Count == 134 && stock.Developments.All(d => d.Price > 0 && d.BuildTimeSeconds > 0),
    "loader projected 134 developments, all with positive price + build-time (+14 ordnance devs at 12-25, +12 equipment devs at 26-37, ripcord 38, stat boosts 39-48, Supremacy + Garrison 49-65, then Expansion 26, Tactical 25, then capital ships and heavy weapons, carriers)",
    $"development projection wrong (count {stock.Developments.Count}, "
        + $"nonpositive {stock.Developments.Count(d => d.Price <= 0 || d.BuildTimeSeconds <= 0)})"
);

// Stat boosts (#137): per tier, what each multiplies. Tier 1 opens with its base, tier 2 with that base's Adv
// upgrade and tier 1. Only tier 1 grants a tech.
var boosts = new (string id, string attrs, string home)[]
{
    ("missile-damage", "22x1.1", "supremacy"),
    ("ripcord-speed", "20x1.1", "supremacy"),
    ("ship-hull", "8x1.1", "supremacy"),
    ("ship-sensors", "11x1.1", "supremacy"),
    ("ship-shield", "9x1.1 10x1.1", "supremacy"),
    ("ew-range", "15x1.1", "tactical"),
    ("missile-track", "16x1.2", "tactical"),
    ("ship-agility", "2x1.1 3x1.21", "tactical"),
    ("ship-energy", "13x1.1", "tactical"),
    ("ship-speed", "0x1.1", "tactical"),
};
string BoostRow(DevelopmentDef d) =>
    $"{d.Price}/{d.BuildTimeSeconds}s {(d.TechOnly ? "tech-only " : "")}"
    + $"needs {string.Join("+", d.RequiredTechIdx.Select(t => stock.Techs[t].Id))} "
    + $"grants [{string.Join("+", d.GrantedTechIdx.Select(t => stock.Techs[t].Id))}] "
    + string.Join(" ", d.Attributes.Select(m => $"{m.Attr}x{m.Mult}"));
foreach (var (id, attrs, home) in boosts)
{
    string one = BoostRow(stock.Developments.First(d => d.Id == $"dev-{id}-1"));
    string two = BoostRow(stock.Developments.First(d => d.Id == $"dev-{id}-2"));
    Check(
        one == $"2000/120s needs {home}-1 grants [{id}-1] {attrs}"
            && two == $"2500/120s needs {home}-adv+{id}-1 grants [] {attrs}",
        $"stat boost {id}: two tiers of {attrs}",
        $"stat boost {id} wrong: 1 = {one}; 2 = {two}"
    );
}

// Station catalog (Phase 4): 12 entries, ALL runtime bases — garrison type 0, outpost type 1,
// supremacy type 2, shipyard type 3, plus the upgrade tiers garrison-str (4), supremacy-adv (5),
// shipyard-dry (6), the teleport receiver (8), both Expansions (9/10) and the Tactical tiers (11/12). The outpost carries build-on-rock-class Regolith and is NOT a
// headquarters.
var runtimeStations = stock.StationCatalog.Where(s => s.BaseTypeId >= 0).ToList();
var garrisonCat = stock.StationCatalog.First(s => s.Id == "garrison");
var outpostCat = stock.StationCatalog.First(s => s.Id == "outpost");
Check(
    stock.StationCatalog.Count == 12
        && runtimeStations.Count == 12
        && garrisonCat.ResearchSlots == 1
        && outpostCat.BaseTypeId == 1
        && outpostCat.BuildRockClass == (byte)RockClass.Regolith,
    "station catalog has 12 runtime stations (garrison slots 1 + outpost type 1 on Regolith)",
    $"station catalog wrong (count {stock.StationCatalog.Count}, runtime {runtimeStations.Count}, "
        + $"outpost type {outpostCat.BaseTypeId} rockClass {outpostCat.BuildRockClass})"
);

// Phase 4 station upgrades: successor-station-id projects to SuccessorBaseTypeId on both the BaseDef
// and the StationCatalogDef (garrison 0 -> garrison-str 4). The upgrade tiers carry NO build-on-rock-
// class (255) so they never appear as constructor-buildable. The dev-upgrade-garrison development is
// upgrade-scope: single (byte 1) and grants garrison-str.
var garrisonBase = stock.Bases.First(b => b.BaseTypeId == 0);
var garrisonStrCat = stock.StationCatalog.First(s => s.Id == "garrison-str");
var devUpgradeGarrison = stock.Developments.First(d => d.Id == "dev-upgrade-garrison");
ushort garrisonStrTechIdx = stock.TechIndexById["garrison-str"];
Check(
    garrisonBase.SuccessorBaseTypeId == 4
        && garrisonCat.SuccessorBaseTypeId == 4
        && garrisonStrCat.BaseTypeId == 4
        && garrisonStrCat.BuildRockClass == 255
        && devUpgradeGarrison.UpgradeScope == DevelopmentDef.UpgradeScopeSingle
        && devUpgradeGarrison.GrantedTechIdx.Contains(garrisonStrTechIdx),
    "garrison -> garrison-str upgrade chain projects (SuccessorBaseTypeId 4, tier rockClass 255, single scope)",
    $"upgrade chain wrong (baseSucc {garrisonBase.SuccessorBaseTypeId}, catSucc {garrisonCat.SuccessorBaseTypeId}, "
        + $"tier rockClass {garrisonStrCat.BuildRockClass}, scope {devUpgradeGarrison.UpgradeScope})"
);

// Phase 3 made the Supremacy Center (type 2, 2 research slots) and Shipyard (type 3) runtime bases.
var supremacyCat = stock.StationCatalog.First(s => s.Id == "supremacy");
var shipyardCat = stock.StationCatalog.First(s => s.Id == "shipyard");
Check(
    supremacyCat.BaseTypeId == 2
        && supremacyCat.ResearchSlots == 2
        && shipyardCat.BaseTypeId == 3
        && shipyardCat.BuildRockClass == (byte)RockClass.Regolith,
    "supremacy (type 2, 2 slots) and shipyard (type 3) are runtime bases",
    $"supremacy/shipyard wrong (supremacy type {supremacyCat.BaseTypeId} slots {supremacyCat.ResearchSlots}, "
        + $"shipyard type {shipyardCat.BaseTypeId} rockClass {shipyardCat.BuildRockClass})"
);

// Ripcord: which defs are destinations, and how slow each is. 0 = not a destination, so the outpost and
// the EWS probe must stay at 0; the receiver and the ripcord probe take world.yaml's default for their kind.
{
    var receiver = stock.Bases.First(b => b.BaseTypeId == 8);
    var receiverCat = stock.StationCatalog.First(s => s.BaseTypeId == 8);
    var ripProbe = stock.Weapons.First(w => w.WeaponId == 34);
    var rip = stock.World.Ripcord;
    Check(
        receiver.RipcordMult == rip.StationMultiplier
            && receiver.ModelName == "ic_teleport"
            && !receiver.Headquarters
            && receiverCat.StationClass == (byte)StationClassId.Ripcord
            && receiverCat.BuildRockClass == (byte)RockClass.Regolith
            && receiver.Hardpoints.Count(h => h.Kind == HardpointKind.DockingExit) == 1
            && receiver.Hardpoints.All(h => h.Kind != HardpointKind.DockingEntrance),
        "teleport receiver is a buildable ripcord base with one arrival exit and no door",
        $"receiver wrong (mult {receiver.RipcordMult}, class {receiverCat.StationClass}, rock {receiverCat.BuildRockClass})"
    );
    Check(
        stock.Bases.Where(b => b.RipcordMult > 0f).Select(b => b.BaseTypeId).Order().SequenceEqual(new byte[] { 8 }),
        "the receiver is the only ripcord station (the garrisons are not)",
        $"ripcord stations wrong [{string.Join(",", stock.Bases.Where(b => b.RipcordMult > 0f).Select(b => b.Name))}]"
    );
    Check(
        ripProbe is { Kind: WeaponKind.Probe, CargoId: 7 }
            && ripProbe.ProbeRipcordMult == rip.ProbeMultiplier
            && ripProbe.ProbeArmTicks == 900
            && stock.Weapons.First(w => w.WeaponId == 45) is { ProbeArmTicks: 450 } second
            && second.ProbeRipcordMult == rip.ProbeMultiplier
            && stock.Weapons.Count(w => w.ProbeRipcordMult > 0f) == 2,
        "ships can jump to the two ripcord probes, 30 and 15 seconds after they are dropped",
        $"ripcord probe wrong (kind {ripProbe.Kind}, cargo {ripProbe.CargoId}, mult {ripProbe.ProbeRipcordMult})"
    );
    Check(
        stock
            .Ships.Where(s => s.RipcordMult == 0f)
            .Select(s => s.ClassId)
            .SequenceEqual(new byte[] { 3, GameContent.PodClassId, 12, 13, 30, 31 }),
        "only the interceptors, the escape pod, the Frigate and the Assault Ship can't ripcord",
        $"no-ripcord hulls wrong [{string.Join(",", stock.Ships.Where(s => s.RipcordMult == 0f).Select(s => s.Name))}]"
    );

    Check(
        ripProbe is { ProbeSignature: 10f, ProbeLifespanSec: 60f }
            && stock.Ships.All(s => s.RadarSignature < ripProbe.ProbeSignature)
            && stock.Bases.All(b => b.RadarSignature < ripProbe.ProbeSignature),
        "the ripcord probe is louder on radar than any ship or station, and lives a minute",
        $"ripcord probe signature {ripProbe.ProbeSignature}, lifespan {ripProbe.ProbeLifespanSec}"
    );

    // Energy: what each hull takes out of a ripcord probe grows with its size, and a full probe takes any of them.
    string costs = string.Join(
        " ",
        new byte[] { 0, 1, 6, 2, 7 }.Select(id => stock.Ships.First(s => s.ClassId == id).RipcordCost.ToString("0"))
    );
    Check(
        costs == "25 35 40 60 100" && ripProbe is { ProbeRipcordEnergy: 100f, ProbeRipcordRecharge: 1f },
        "ripcord energy: scout 25, enh fighter 35, adv fighter 40, bomber 60, devastator 100 of a probe's 100",
        $"ripcord energy wrong [{costs}] of {ripProbe.ProbeRipcordEnergy} at {ripProbe.ProbeRipcordRecharge}/s"
    );

    // Seconds to rip, per hull: to a base / to a probe that has warmed up.
    string Delays(byte cls)
    {
        float hull = stock.Ships.First(s => s.ClassId == cls).RipcordMult;
        return $"{rip.DelaySeconds(hull, receiver.RipcordMult, 1f):0.#}/{rip.DelaySeconds(hull, ripProbe.ProbeRipcordMult, 1f):0.#}";
    }
    string delays = string.Join(" ", new byte[] { 0, 1, 6, 2, 7 }.Select(Delays));
    Check(
        delays == "10/10 8.5/8.5 7/7 10/10 20/20",
        "ripcord seconds to base/probe: scout and bomber 10, enh fighter 8.5, adv fighter 7, devastator 20",
        $"ripcord delays wrong [{delays}]"
    );
    Check(
        rip.DelaySeconds(2f, 1.5f, 2f) == 15f,
        "the ripcord countdown multiplies hull and target, and divides by the team's ripcord speed",
        $"ripcord formula wrong ({rip.DelaySeconds(2f, 1.5f, 2f)})"
    );

    // Values that differ from stock, so a key that failed to parse can't hide behind a default.
    var tuned = WorldLoader
        .Project(
            ServerYaml.Deserialize<WorldDef>(
                "ripcord:\n  enabled: false\n  base-delay-seconds: 4\n  station-multiplier: 2\n  probe-multiplier: 3\n"
                    + "  min-distance: 5\n  arrival-standoff: 6\n  arrival-clearance: 7\n  arrival-candidates: 8\n"
                    + "  spin-yaw: 0.5\n  spin-roll: -0.5\n  arrival-signature-mult: 9\n"
            )
        )
        .Ripcord;
    Check(
        tuned
            is {
                Enabled: false,
                BaseDelaySeconds: 4f,
                StationMultiplier: 2f,
                ProbeMultiplier: 3f,
                MinDistance: 5f,
                ArrivalStandoff: 6f,
                ArrivalClearance: 7f,
                ArrivalCandidates: 8,
                ArrivalSignatureMult: 9f,
                SpinYaw: 0.5f,
                SpinRoll: -0.5f,
            },
        "every world.yaml ripcord key reaches the tuning",
        "a world.yaml ripcord key was dropped"
    );
    foreach (
        string bad in new[]
        {
            "base-delay-seconds: 0",
            "probe-multiplier: 0",
            "arrival-candidates: 0",
            "arrival-signature-mult: 0.5",
            "spin-yaw: 2",
        }
    )
    {
        string refusal = "";
        try
        {
            WorldLoader.Project(ServerYaml.Deserialize<WorldDef>($"ripcord:\n  {bad}\n"));
        }
        catch (InvalidDataException e)
        {
            refusal = e.Message;
        }
        Check(
            refusal.StartsWith("ripcord." + bad.Split(':')[0]),
            $"world.yaml ripcord refuses {bad}",
            $"world.yaml ripcord {bad} was not refused by name ('{refusal}')"
        );
    }
}

// A rock too big for the collision lookup would have edges that ships and shots pass through.
foreach (
    var (seeding, fits) in new[]
    {
        ("field-rock-max: 150, special-rock-radius-mult: 1.25", true),
        ("field-rock-max: 200, special-rock-radius-mult: 1", false),
        ("belt-rock-max: 160, special-rock-radius-mult: 1.25", false),
    }
)
{
    string refusal = "";
    try
    {
        WorldLoader.Project(ServerYaml.Deserialize<WorldDef>($"seeding: {{ {seeding} }}"));
    }
    catch (InvalidDataException e)
    {
        refusal = e.Message;
    }
    Check(
        fits ? refusal.Length == 0 : refusal.StartsWith("seeding: the biggest rock"),
        $"world.yaml seeding {(fits ? "takes" : "refuses")} {seeding}",
        $"world.yaml seeding {seeding}: '{refusal}'"
    );
}

// The bomber ShipClassDef still PROJECTS — tech gating is availability (UnlockedClasses), not
// projection: the def must exist so a researched hull can spawn/render once its tech lands.
Check(
    stock.Ships.Any(s => s.ClassId == FlightModel.ClassBomber),
    "the tech-gated bomber still projects to a ShipClassDef (gating is availability, not projection)",
    "bomber ShipClassDef missing — tech gating wrongly dropped it from projection"
);

// PW Gat Gun 2 (weapon-id 1): the tier-2 gun projects with a non-empty RequiredTechIdx (the hangar
// arsenal lock) resolving to the gat-2 tech. Its tier-3 sibling (weapon-id 2) gates on gat-3.
var gatGun2 = stock.Weapons.First(w => w.WeaponId == 1);
ushort gat2Idx = stock.TechIndexById["gat-2"];
Check(
    gatGun2.RequiredTechIdx.Length == 1 && gatGun2.RequiredTechIdx[0] == gat2Idx,
    "PW Gat Gun 2 WeaponDef projects with RequiredTechIdx = [gat-2]",
    $"gat-gun-2 required-tech wrong (idx [{string.Join(",", gatGun2.RequiredTechIdx)}], gat-2 idx {gat2Idx})"
);

// Bolt looks: the projectile's `bolt:` block reaches the WeaponDef (colors as RRGGBBAA), and one left out
// still projects a drawable bolt.
var gatLook = stock.Weapons.First(w => w.WeaponId == 0).Look;
var naniteLook = stock.Weapons.First(w => w.WeaponId == 15).Look;
Check(
    gatLook.Shape == BoltShape.Bolt
        && naniteLook.Shape == BoltShape.Rings
        && naniteLook.Color == 0x2f9dffffu
        && naniteLook.Count == 1
        && naniteLook.Opacity < 1f
        && stock
            .Weapons.Where(w => w.Kind == WeaponKind.Bolt)
            .All(w => w.Look is { Radius: > 0f, Length: > 0f, Glow: > 0f }),
    "guns project their bolt look (Gat = bolt, ER Nanite = one see-through ring)",
    $"bolt looks wrong (gat {gatLook}, nanite {naniteLook})"
);

// The Rail Gun is a beam: a range of its own, a beam look with an after-image, and no bolt has either.
var rail = stock.Weapons.Single(w => w.Kind == WeaponKind.Beam);
Check(
    rail
        is {
            WeaponId: 33,
            BeamRange: 1000f,
            BeamFullRange: 600f,
            SpreadRad: 0f,
            Look: { Shape: BoltShape.Beam, AfterImage: 0.9f }
        }
        && rail.Reach() == 1000f
        && stock
            .Weapons.Where(w => w.Kind.IsGun() && w.CanDamageBase)
            .Select(w => w.WeaponId)
            .SequenceEqual(new uint[] { 33, 84 })
        && stock
            .Weapons.Where(w => w.Kind != WeaponKind.Beam)
            .All(w => w.BeamRange == 0f && w.BeamFullRange == 0f && w.Look.Shape != BoltShape.Beam),
    "Rail Gun projects as a beam (range 1000, full to 600, after-image 0.9 s) and with the SkyRip is the only gun that damages bases; no other weapon has a beam range or look",
    $"Rail Gun wrong (id {rail.WeaponId}, range {rail.BeamRange}, look {rail.Look})"
);

// ER Nanite (Phase 5): the healing gun line projects IsHealing=true (weapon-ids 15/16/17), heals
// (positive projectile power), is NOT a base weapon, and tier 2/3 gate on nanite-2/nanite-3. A normal
// gun (Gat 1) projects IsHealing=false. This is the flag the sim heal branch + client heal spark read.
var nanite1 = stock.Weapons.First(w => w.WeaponId == 15);
var nanite3 = stock.Weapons.First(w => w.WeaponId == 17);
ushort nanite3Idx = stock.TechIndexById["nanite-3"];
Check(
    nanite1.IsHealing
        && !nanite1.CanDamageBase
        && nanite1.Damage > 0f
        && nanite1.RequiredTechIdx.Length == 0
        && nanite1.FireIntervalTicks == 15
        && nanite3.IsHealing
        && nanite3.RequiredTechIdx.Length == 1
        && nanite3.RequiredTechIdx[0] == nanite3Idx
        && !stock.Weapons.First(w => w.WeaponId == 0).IsHealing,
    "ER Nanite guns project IsHealing=true (15/16/17, positive heal power, tier-gated); Gat 1 stays IsHealing=false",
    $"nanite projection wrong (n1 heal {nanite1.IsHealing} dmg {nanite1.Damage} base {nanite1.CanDamageBase} tick {nanite1.FireIntervalTicks}, n3 techIdx [{string.Join(",", nanite3.RequiredTechIdx)}])"
);

// 2i. Equipment (equipment PR): every shield / afterburner / cloak projects into ONE catalog in
// Core.AllEquipment() order — shields 0-8, afterburners 9-15, Sig Cloak 1 = 16 — whose list index IS
// the EquipmentId every allowed/default/successor reference carries.
const ushort NoEq = EquipmentDef.NoEquipment;
const ushort CrsBooster = 14;
var eq = stock.Equipment;
string[] eqNames =
{
    "Sm Shield 1",
    "Sm Shield 2",
    "Sm Shield 3",
    "Med Shield 1",
    "Med Shield 2",
    "Med Shield 3",
    "Lrg Shield 1",
    "Lrg Shield 2",
    "Lrg Shield 3",
    "Booster 1",
    "Booster 2",
    "Booster 3",
    "Lt Booster 1",
    "Lt Booster 2",
    "Crs Booster",
    "Hvy Booster",
    "Retro Booster",
    "Retro Booster 2",
    "Sig Cloak 1",
    "Sig Cloak 2",
    "Sig Cloak 3",
    "Hvy Cloak 1",
    "Hvy Cloak 2",
};
Check(
    eq.Count == 23
        && eq.Select(e => e.Name).SequenceEqual(eqNames)
        && eq.Select((e, i) => e.EquipmentId == i).All(idIsIndex => idIsIndex)
        && eq.Take(9).All(e => e.Slot == EquipmentDef.SlotShield)
        && eq.Skip(9).Take(9).All(e => e.Slot == EquipmentDef.SlotAfterburner)
        && eq.Skip(18).All(e => e.Slot == EquipmentDef.SlotCloak),
    "loader projected 23 equipment parts in catalog order (shields 0-8, afterburners 9-17, cloaks 18-22), id == index",
    $"equipment catalog wrong ({string.Join(", ", eq.Select(e => $"{e.EquipmentId}:{e.Name}/{e.Slot}"))})"
);

// Stats are the IGC floats through the hull/gun translation rules (equipment.yaml header): shields
// strength AND regen × 12/35 (0.342857), boosters max-thrust = IGC × 1.2 and fuel/s = coefficient ×
// maxThrust, the cloak raw. Only the part's own slot block is populated.
static bool Near(float actual, double expected) => Math.Abs(actual - expected) < 1e-3;
var sm1 = eq[0];
var lrg3 = eq[8];
Check(
    Near(sm1.MaxStrength, 150 * 12.0 / 35)
        && Near(sm1.RegenRate, 2 * 12.0 / 35)
        && eq.Take(9).All(e => e.RechargeDelaySec == 0f)
        && sm1.Mass == 2f
        && sm1.ModelName == "sm-shield"
        && Near(lrg3.MaxStrength, 4687 * 12.0 / 35)
        && Near(lrg3.RegenRate, 40 * 12.0 / 35)
        && eq.Take(9).All(e => e.AbThrust == 0f && e.FuelDrain == 0f && e.EnergyDrain == 0f && e.MaxCloaking == 0f),
    "equipment shields = IGC × 0.342857 (Sm Shield 1 51.43 at 0.686/s; Lrg Shield 3 1606.97 at 13.71/s), all recharging under fire, other blocks 0",
    $"shield stats wrong (sm1 {sm1.MaxStrength}/{sm1.RegenRate}/{sm1.RechargeDelaySec}, lrg3 {lrg3.MaxStrength}/{lrg3.RegenRate})"
);
var booster1 = eq[9];
var hvyBooster = eq[15];
Check(
    Near(booster1.AbThrust, 900 * 1.2)
        && Near(booster1.FuelDrain, 0.001111 * 900)
        && booster1.AbOnRate == 0.5f
        && booster1.AbOffRate == 2f
        && booster1.ModelName == "booster"
        && Near(hvyBooster.AbThrust, 1350 * 1.2)
        && Near(hvyBooster.FuelDrain, 0.0007 * 1350)
        && hvyBooster.AbOnRate == 0.5f
        && Near(eq[CrsBooster].AbThrust, 750 * 1.2)
        && eq[CrsBooster].AbOnRate == 0.25f
        && eq.Skip(9).Take(7).All(e => e.MaxStrength == 0f && e.RegenRate == 0f && e.EnergyDrain == 0f),
    "equipment afterburners: max-thrust = IGC × 1.2 (Booster 1 1080, Hvy 1620), fuel/s = IGC coefficient × maxThrust (1, 0.945), IGC spool rates",
    $"booster stats wrong (b1 {booster1.AbThrust}/{booster1.FuelDrain}/{booster1.AbOnRate}/{booster1.AbOffRate}, hvy {hvyBooster.AbThrust}/{hvyBooster.FuelDrain})"
);
var sigCloak = eq.Single(e => e.Name == "Sig Cloak 1");
Check(
    sigCloak.EnergyDrain == 115f
        && sigCloak.MaxCloaking == 0.4f
        && sigCloak.OnRate == 0.15f
        && sigCloak.OffRate == 0.25f
        && sigCloak.Mass == 3f
        && sigCloak.ModelName == "sig-cloak"
        && sigCloak.RequiredTechIdx.Length == 0
        && eq[sigCloak.SucceededById] is { Name: "Sig Cloak 2", EnergyDrain: 110f, MaxCloaking: 0.45f } sig2
        && eq[sig2.SucceededById] is { Name: "Sig Cloak 3", EnergyDrain: 105f, MaxCloaking: 0.5f, SucceededById: NoEq }
        && sigCloak.MaxStrength == 0f
        && sigCloak.AbThrust == 0f,
    "Sig Cloak 1: 115 energy/s, max-cloaking 0.4, ramps 0.15/s up and 0.25/s down, mass 3, no tech gate; tiers 2 and 3 hide more for less energy",
    $"cloak stats wrong (drain {sigCloak.EnergyDrain}, max {sigCloak.MaxCloaking}, on/off {sigCloak.OnRate}/{sigCloak.OffRate})"
);
Check(
    eq.All(e =>
        e.Signature
        == e.Slot switch
        {
            EquipmentDef.SlotShield => e.Name.StartsWith("Sm") ? 0.5f
            : e.Name.StartsWith("Med") ? 0.75f
            : 1f,
            EquipmentDef.SlotCloak => 0f,
            _ => e.Name switch
            {
                "Booster 1" or "Hvy Booster" => 2f,
                "Booster 2" or "Booster 3" or "Crs Booster" => 1.5f,
                "Lt Booster 1" or "Lt Booster 2" => 1f,
                _ => 0.5f, // the Retro Boosters
            },
        }
    ),
    "every shield and booster authors its ac_20 signature, and the cloaks none",
    $"equipment signatures wrong ([{string.Join(",", eq.Select(e => $"{e.Name} {e.Signature}"))}])"
);
WeaponDef SigGun(string name) => stock.Weapons.First(w => w.Name == name);
Check(
    SigGun("PW Gat Gun 1").Signature == 2f
        && SigGun("ER Nanite 1").Signature == 0.05f
        && SigGun("MRM Seeker 1").Signature == 0.5f
        && SigGun("SRM Anti-Base 1").Signature == 1f
        && stock
            .Weapons.Where(w => w.Kind is WeaponKind.Chaff or WeaponKind.Mine or WeaponKind.Probe)
            .All(w => w.Signature == 0f),
    "guns and racks author their ac_20 signature, dispensers none",
    "weapon signatures wrong"
);

// Tier chains + tech gates resolve to ids / indices (a saved tier migrates to SucceededById once any
// ObsoletedByTechIdx is owned — same rule as the gun lines).
ushort TechIdx(string id) => stock.TechIndexById[id];
Check(
    eq.Select(e => e.SucceededById)
        .SequenceEqual(
            new ushort[]
            {
                1,
                2,
                NoEq,
                4,
                5,
                NoEq,
                7,
                8,
                NoEq,
                10,
                11,
                NoEq,
                13,
                NoEq,
                NoEq,
                NoEq,
                NoEq,
                NoEq,
                19,
                20,
                NoEq,
                22,
                NoEq,
            }
        ),
    "equipment tier chains resolve to ids (Sm/Med/Lrg Shield 1→2→3, Booster 1→2→3, Lt Booster 1→2, Sig Cloak 1→2→3, Hvy Cloak 1→2; the Crs, Hvy and Retro Booster have none)",
    $"equipment successors wrong ([{string.Join(",", eq.Select(e => e.SucceededById))}])"
);
Check(
    eq[0].RequiredTechIdx.Length == 0
        && eq[0].ObsoletedByTechIdx.SequenceEqual(new[] { TechIdx("sm-shield-2") })
        && eq[1].RequiredTechIdx.SequenceEqual(new[] { TechIdx("sm-shield-2") })
        && eq[1].ObsoletedByTechIdx.SequenceEqual(new[] { TechIdx("sm-shield-3") })
        && eq[3].RequiredTechIdx.Length == 0
        && eq[6].RequiredTechIdx.SequenceEqual(new[] { TechIdx("shipyard-1") })
        && eq[9].RequiredTechIdx.Length == 0
        && eq[12].RequiredTechIdx.SequenceEqual(new[] { TechIdx("lt-booster-1") })
        && eq[CrsBooster].RequiredTechIdx.SequenceEqual(new[] { TechIdx("crs-booster") })
        && eq[15].RequiredTechIdx.SequenceEqual(new[] { TechIdx("hvy-booster") }),
    "equipment tech gates resolve by index (Sm/Med Shield 1, Booster 1, Sig Cloak 1 free; Lrg Shield 1 on shipyard-1; Lt/Crs/Hvy Booster researched)",
    $"equipment tech gates wrong (sm1 obs [{string.Join(",", eq[0].ObsoletedByTechIdx)}], lrg1 req [{string.Join(",", eq[6].RequiredTechIdx)}])"
);

// Per hull: the allowed set (listed parts + successor chains, sorted ids), the default per slot (first
// preferred part the slot allows whose tech gates the hull already carries), the IGC energy / ammo
// pools and the tank. SignatureBias is the HULL's own bias only (stock 0) — parts add per ship.
string EqList(ushort[] ids) => string.Join(",", ids.Select(i => i == NoEq ? "-" : i.ToString()));
void HullEquipment(
    byte cls,
    string name,
    ushort[] allowed,
    ushort[] defaults,
    float energy,
    float recharge,
    ushort ammo,
    float fuel
)
{
    var h = stock.Ships.First(s => s.ClassId == cls);
    Check(
        h.Name == name
            && h.AllowedEquipment.SequenceEqual(allowed)
            && h.DefaultEquipment.SequenceEqual(defaults)
            && h.MaxEnergy == energy
            && h.EnergyRecharge == recharge
            && h.MaxAmmo == ammo
            && h.MaxFuel == fuel
            && h.SignatureBias == 0f,
        $"{name}: allowed [{EqList(allowed)}], default [{EqList(defaults)}], energy {energy} (+{recharge}/s), ammo {ammo}, tank {fuel}",
        $"{name} equipment wrong (name {h.Name}, allowed [{EqList(h.AllowedEquipment)}], default [{EqList(h.DefaultEquipment)}], energy {h.MaxEnergy}/{h.EnergyRecharge}, ammo {h.MaxAmmo}, fuel {h.MaxFuel}, sigBias {h.SignatureBias})"
    );
}
HullEquipment(0, "Scout", new ushort[] { 0, 1, 2, 16 }, new ushort[] { 0, NoEq, NoEq }, 1200f, 60f, 960, 4f);
HullEquipment(3, "Lt Interceptor", new ushort[] { 9, 10, 11, 12, 13 }, new ushort[] { NoEq, 9, NoEq }, 600f, 50f, 540, 13f);
HullEquipment(
    1,
    "Enh Fighter",
    new ushort[] { 0, 1, 2, 9, 10, 11, 12, 13, 14 },
    new ushort[] { 0, 9, NoEq },
    1200f,
    60f,
    720,
    13f
);

// The Adv Fighter PREFERS the Hvy Booster (IGC order) but that part is research-locked behind a tech
// the hull doesn't require, so the default rule falls through to Booster 1.
HullEquipment(
    6,
    "Adv Fighter",
    new ushort[] { 0, 1, 2, 9, 10, 11, 12, 13, 14, 15 },
    new ushort[] { 0, 9, NoEq },
    1500f,
    90f,
    1020,
    13f
);
HullEquipment(2, "Bomber", new ushort[] { 3, 4, 5 }, new ushort[] { 3, NoEq, NoEq }, 1500f, 90f, 1440, 0f);
HullEquipment(7, "Devastator", new ushort[] { 6, 7, 8 }, new ushort[] { 6, NoEq, NoEq }, 2500f, 100f, 2888, 0f);
HullEquipment(4, "Miner", new ushort[] { 3, 4, 5 }, new ushort[] { 3, NoEq, NoEq }, 0f, 0f, 0, 0f);
HullEquipment(5, "Constructor", new ushort[] { 3, 4, 5 }, new ushort[] { 3, NoEq, NoEq }, 0f, 0f, 0, 0f);
HullEquipment(255, "Pod", System.Array.Empty<ushort>(), System.Array.Empty<ushort>(), 0f, 0f, 0, 0f);

// The Tactical path (#140).
{
    TechDef Tech(ushort i) => stock.Techs[i];
    string Needs(ushort[] techs) => string.Join("+", techs.Select(t => Tech(t).Id));
    StationCatalogDef Station(string id) => stock.StationCatalog.Single(x => x.Id == id);
    var tac = Station("tactical");
    Check(
        tac is { Price: 10000, BuildRockClass: (byte)RockClass.Silicon }
            && Needs(tac.GrantedTechIdx) == "research-base+tactical-1+attack-carrier"
            && tac.SuccessorBaseTypeId == Station("tactical-adv").BaseTypeId
            && stock.Bases.Single(b => b.BaseTypeId == tac.BaseTypeId)
                is { MaxHealth: 1333f, MaxShield: 667f, Major: true, Capturable: true, ModelName: "ic_tactical" }
            && stock.Bases.Single(b => b.BaseTypeId == tac.SuccessorBaseTypeId)
                is { MaxHealth: 2000f, MaxShield: 1000f, Major: true, Capturable: true },
        "the Tactical builds on silicon, counts as a research base and a major one, and stays so as it upgrades in place",
        $"Tactical wrong (price {tac.Price}, rock {tac.BuildRockClass}, grants {Needs(tac.GrantedTechIdx)}, next {tac.SuccessorBaseTypeId})"
    );

    foreach (
        var (name, gate, energy, speed, rounds, isBomber) in new[]
        {
            ("Stealth Fighter", "tactical-1", 2600f, 129.2f, 2, false),
            ("Adv Stl Fighter", "tactical-adv", 2800f, 141.7f, 3, false),
            ("Stealth Bomber", "stealth-bomber", 3000f, 66.7f, 2, true),
        }
    )
    {
        var h = stock.Ships.Single(x => x.Name == name);
        string[] defaults = h.DefaultEquipment.Select(i => i == NoEq ? "-" : eq[i].Name).ToArray();
        var rack = stock.Weapons.Single(w =>
            w.WeaponId
            == h.Hardpoints.Single(p => p.Kind == HardpointKind.Weapon && p.Mount == WeaponMountKind.Missile).WeaponId
        );
        Check(
            Needs(h.RequiredTechIdx) == gate
                && h.MaxEnergy == energy
                && h.MaxSpeed == speed
                && defaults.SequenceEqual(new[] { "Sm Shield 1", "-", "Sig Cloak 1" })
                && h.MagazineOf(rack) == rounds
                && (h.Roles & HullRoles.ThreatToStation) != 0 == isBomber
                && h.Hardpoints.Count(p => p.Kind == HardpointKind.Weapon && p.Mount == WeaponMountKind.Gun) == 2,
            $"{name}: opens with {gate}, two guns, {rounds} x {rack.Name}, a shield and a cloak",
            $"{name} wrong (needs {Needs(h.RequiredTechIdx)}, energy {h.MaxEnergy}, speed {h.MaxSpeed}, "
                + $"[{string.Join(", ", defaults)}], {h.MagazineOf(rack)} x {rack.Name})"
        );
    }

    var emp = stock.Weapons.Where(w => w.CargoId == 15).ToList();
    string carriers = string.Join(", ", stock.Ships.Where(h => emp.All(h.TakesDispenser)).Select(h => h.Name).Order());
    Check(
        emp.Count == 1 && carriers == "Adv Scout, Adv Stl Fighter, Hvy Scout, Scout, Stealth Fighter",
        "only the scouts and the stealth fighters carry EMP Mines",
        $"EMP Mine: {emp.Count} dispensers, carried by {carriers}"
    );

    var layers = stock.Drones.Where(d => d.Product == BuildProduct.Layer).ToDictionary(d => d.Id);
    string Lays(string id) => stock.Weapons.Single(w => w.WeaponId == layers[id].WeaponId).Name;
    Check(
        layers.Count == 3
            && layers["tower-ac-layer"] is { Price: 1000, RequiredTechIdx.Length: 0 }
            && layers["tower-sc-layer"].Price == 1500
            && Needs(layers["tower-sc-layer"].RequiredTechIdx) == "tower-sc"
            && layers["caltrop-layer-drone"] is { Price: 1500, RequiredTechIdx.Length: 0 }
            && Lays("tower-ac-layer") == "Tower AC"
            && Lays("tower-sc-layer") == "Tower SC"
            && Lays("caltrop-layer-drone") == "Caltrop Mine",
        "three layer drones: Tower AC and Caltrop from the start, Tower SC by research",
        $"layers wrong: {string.Join("; ", layers.Values.Select(d => $"{d.Id} {d.Price} needs {Needs(d.RequiredTechIdx)} lays {d.WeaponId}"))}"
    );
}

// Gun per-shot costs (IGC drain per second at our cadence): the Gat / Mini-Gun / AutoCan lines draw 2
// rounds per shot, the ER Nanite line 60 energy (62.2 for tier 2), the Rail Gun 1000 (four times the Devastator's recharge); racks and dispensers never draw either.
Check(
    new uint[] { 0, 1, 2, 9, 10, 11, 12, 13, 14 }.All(id =>
        stock.Weapons.First(w => w.WeaponId == id) is { AmmoPerShot: 2, EnergyPerShot: 0f }
    )
        && new uint[] { 15, 16, 17 }.All(id =>
            stock.Weapons.First(w => w.WeaponId == id) is { AmmoPerShot: 0 } w && w.EnergyPerShot == (id == 16 ? 62.2f : 60f)
        )
        && stock.Weapons.First(w => w.WeaponId == 33) is { AmmoPerShot: 0, EnergyPerShot: 1000f }
        && stock.Weapons.Where(w => !w.Kind.IsGun()).All(w => w.AmmoPerShot == 0 && w.EnergyPerShot == 0f),
    "gun per-shot costs projected (Gat / Mini-Gun / AutoCan 2 ammo, ER Nanite 60 / 62.2 / 60 energy, Rail Gun 1000; launchers 0)",
    $"per-shot costs wrong ([{string.Join(",", stock.Weapons.Select(w => $"{w.WeaponId}:{w.AmmoPerShot}a/{w.EnergyPerShot}e"))}])"
);

// Equipment research: 12 tech-only EQUIPMENT devs appended at 26-37, each granting its same-named
// tech (Lrg Shields cost 3750, the rest 2500).
var equipDevs = stock.Developments.Skip(26).Take(12).ToList();
string[] equipDevIds =
{
    "dev-sm-shield-2",
    "dev-sm-shield-3",
    "dev-med-shield-2",
    "dev-med-shield-3",
    "dev-lrg-shield-2",
    "dev-lrg-shield-3",
    "dev-booster-2",
    "dev-booster-3",
    "dev-lt-booster-1",
    "dev-lt-booster-2",
    "dev-crs-booster",
    "dev-hvy-booster",
};
Check(
    equipDevs.Select(d => d.Id).SequenceEqual(equipDevIds)
        && equipDevs.All(d =>
            d.Group == "Equipment"
            && d.TechOnly
            && d.BuildTimeSeconds == 120
            && d.Price == (d.Id.StartsWith("dev-lrg-") ? 3750 : 2500)
            && d.GrantedTechIdx.Length == 1
            && stock.Techs[d.GrantedTechIdx[0]].Id == d.Id["dev-".Length..]
        ),
    "equipment research appended at dev 26-37 (group EQUIPMENT, tech-only, 2500/120s — Large Shields 3750/120s — each granting its same-named tech)",
    $"equipment developments wrong ([{string.Join(",", equipDevs.Select(d => $"{d.Id}:{d.Price}/{d.BuildTimeSeconds}"))}])"
);

// 2b. The loader is deterministic: reloading yields byte-identical wire defs (the exact bytes the
//     client receives). Guards loader nondeterminism / iteration-order drift.
var bytesA = Protocol.BuildDefs(ContentLoader.Load(stockPath, worldPath));
var bytesB = Protocol.BuildDefs(ContentLoader.Load(stockPath, worldPath));
Check(
    bytesA.SequenceEqual(bytesB),
    "loader is deterministic (byte-identical MsgDefs on reload)",
    $"defs differ across loads ({bytesA.Length} vs {bytesB.Length} bytes)"
);

// 3a. The validator catches a dangling weapon hardpoint (the fail-fast the server relies on at boot).
var badShip = new ShipClassDef
{
    ClassId = 7,
    Name = "Bad",
    MaxHull = 50f,
    Hardpoints = new()
    {
        new HardpointDef { Kind = HardpointKind.Weapon, WeaponId = 9999 },
    },
};
var okBase = new BaseDef
{
    BaseTypeId = 0,
    Name = "B",
    Radius = 1f,
    MaxHealth = 1f,
    RadarSignature = 1f,
};
var danglingErrors = ContentValidator.Validate(new[] { badShip }, System.Array.Empty<WeaponDef>(), new[] { okBase });
Check(
    danglingErrors.Any(e => e.Contains("9999")),
    "validator flags a dangling weapon hardpoint",
    "validator missed a dangling weapon hardpoint"
);

// 3b. The validator catches a bundle with no base def (the win condition + map need one).
var noBaseErrors = ContentValidator.Validate(stock.Ships, stock.Weapons, System.Array.Empty<BaseDef>());
Check(
    noBaseErrors.Any(e => e.Contains("base")),
    "validator flags a bundle with no base def",
    "validator missed a missing base def"
);

// 3c. The validator catches an overburdened AUTHORED default loadout (would soft-lock the class
//     in the hangar — the original fighter/bomber bug).
var heavyGun = new WeaponDef
{
    WeaponId = 5,
    Name = "Heavy",
    Mass = 10f,
};
var overShip = new ShipClassDef
{
    ClassId = 8,
    Name = "Over",
    MaxHull = 50f,
    PayloadCapacity = 1f,
    Hardpoints = new()
    {
        new HardpointDef { Kind = HardpointKind.Weapon, WeaponId = 5 },
    },
};
var overErrors = ContentValidator.Validate(new[] { overShip }, new[] { heavyGun }, new[] { okBase });
Check(
    overErrors.Any(e => e.Contains("PayloadCapacity")),
    "validator flags an overburdened default loadout",
    "validator missed an overburdened default loadout"
);

// ...and accepts one exactly AT capacity (> is over, == is not).
overShip.PayloadCapacity = 10f;
var atCapErrors = ContentValidator.Validate(new[] { overShip }, new[] { heavyGun }, new[] { okBase });
Check(
    !atCapErrors.Any(e => e.Contains("PayloadCapacity")),
    "validator accepts a loadout exactly at capacity",
    $"validator wrongly flagged an at-capacity loadout: {string.Join("; ", atCapErrors)}"
);

// A minimal equipment catalog for the synthetic rules below: a shield (0), two afterburners (1 thirsty,
// 2 frugal) and a cloak (3), every stat block live, no tiers.
EquipmentDef[] SynthEquipment() =>
    new[]
    {
        new EquipmentDef
        {
            EquipmentId = 0,
            Slot = EquipmentDef.SlotShield,
            Name = "Shield",
            MaxStrength = 50f,
            RegenRate = 1f,
        },
        new EquipmentDef
        {
            EquipmentId = 1,
            Slot = EquipmentDef.SlotAfterburner,
            Name = "Booster",
            AbThrust = 1080f,
            AbOnRate = 0.5f,
            AbOffRate = 2f,
            FuelDrain = 1f,
        },
        new EquipmentDef
        {
            EquipmentId = 2,
            Slot = EquipmentDef.SlotAfterburner,
            Name = "Lt Booster",
            AbThrust = 540f,
            AbOnRate = 0.5f,
            AbOffRate = 2f,
            FuelDrain = 0.2f,
        },
        new EquipmentDef
        {
            EquipmentId = 3,
            Slot = EquipmentDef.SlotCloak,
            Name = "Cloak",
            EnergyDrain = 100f,
            MaxCloaking = 0.5f,
            OnRate = 0.25f,
            OffRate = 0.25f,
        },
    };
var synthEquipment = SynthEquipment();

// 3c1b. Fuel default-cargo on a hull with no fuel model: dead cargo the sim could never consume —
// the boot gate that keeps ResolveLoadout's authored-fallback path safe. The SAME hull WITH a tank
// (and the afterburner slot the tank belongs to) passes: the rule keys on MaxFuel, not the cargo.
var fuelItem = new CargoItemDef
{
    CargoId = 50,
    Name = "Pod",
    Mass = 1f,
    FuelPerCharge = 999f,
};
var fuellessShip = new ShipClassDef
{
    ClassId = 10,
    Name = "Dry",
    MaxHull = 50f,
    PayloadCapacity = 10f,
    Hardpoints = new(),
    DefaultCargo = new()
    {
        new CargoLoadDef { CargoId = 50, Count = 2 },
    },
};
List<string> CargoErrors(ShipClassDef ship, params CargoItemDef[] items) =>
    ContentValidator.Validate(
        new[] { ship },
        System.Array.Empty<WeaponDef>(),
        new[] { okBase },
        items,
        equipment: synthEquipment
    );
var fuelCargoErrors = CargoErrors(fuellessShip, fuelItem);
Check(
    fuelCargoErrors.Any(e => e.Contains("no fuel model")),
    "validator flags fuel default-cargo on a hull with no fuel model",
    $"validator missed fuel cargo on a fuel-less hull: {string.Join("; ", fuelCargoErrors)}"
);
fuellessShip.MaxFuel = 20f;
fuellessShip.AllowedEquipment = new ushort[] { 1 };
var fuelOkErrors = CargoErrors(fuellessShip, fuelItem);
Check(
    !fuelOkErrors.Any(e => e.Contains("no fuel model") || e.Contains("MaxFuel")),
    "validator accepts fuel default-cargo once the hull has an afterburner slot and a tank",
    $"validator wrongly flagged fuel cargo on a fuel-modeled hull: {string.Join("; ", fuelOkErrors)}"
);

// ...and the ammo pack mirrors it: ammo cargo on a hull with no magazine is dead cargo, the same hull
// with a magazine passes, and one item may not refill BOTH pools.
var ammoItem = new CargoItemDef
{
    CargoId = 51,
    Name = "Ammo",
    Mass = 1f,
    AmmoPerCharge = 1000,
};
var magazinelessShip = new ShipClassDef
{
    ClassId = 11,
    Name = "Dry",
    MaxHull = 50f,
    RadarSignature = 1f,
    PayloadCapacity = 10f,
    DefaultCargo = new()
    {
        new CargoLoadDef { CargoId = 51, Count = 1 },
    },
};
Check(
    CargoErrors(magazinelessShip, ammoItem).Any(e => e.Contains("no magazine")),
    "validator flags ammo default-cargo on a hull with no magazine (MaxAmmo 0)",
    "validator missed ammo cargo on a magazine-less hull"
);
magazinelessShip.MaxAmmo = 500;
Check(
    !CargoErrors(magazinelessShip, ammoItem).Any(e => e.Contains("no magazine")),
    "validator accepts ammo default-cargo once the hull has a magazine",
    "validator wrongly flagged ammo cargo on a hull with a magazine"
);
var bothPoolsItem = new CargoItemDef
{
    CargoId = 52,
    Name = "Both",
    Mass = 1f,
    FuelPerCharge = 10f,
    AmmoPerCharge = 10,
};
Check(
    CargoErrors(magazinelessShip, ammoItem, bothPoolsItem).Any(e => e.Contains("refills one pool")),
    "validator flags a cargo item that refills both fuel and ammo",
    "validator missed a cargo item that refills both pools"
);

// 3c2. Mount-type rules: the validator flags a hardpoint whose authored mount type contradicts
// its bound weapon (the hangar/server gate could never legally re-equip that default), and a
// weapon-tier successor of a DIFFERENT kind (migration would smuggle a rack onto a gun mount).
var misTypedShip = new ShipClassDef
{
    ClassId = 9,
    Name = "MisTyped",
    MaxHull = 50f,
    PayloadCapacity = 10f,
    Hardpoints = new()
    {
        new HardpointDef
        {
            Kind = HardpointKind.Weapon,
            WeaponId = 5,
            Mount = WeaponMountKind.Missile,
            DirZ = 1f,
        },
    },
};
var misTypedErrors = ContentValidator.Validate(new[] { misTypedShip }, new[] { heavyGun }, new[] { okBase });
Check(
    misTypedErrors.Any(e => e.Contains("incompatible")),
    "validator flags a gun bound to a Missile-typed mount",
    $"validator missed the mount-type contradiction: {string.Join("; ", misTypedErrors)}"
);
var crossKindGun = new WeaponDef
{
    WeaponId = 40,
    Name = "Gun",
    Kind = WeaponKind.Bolt,
    SucceededByWeaponId = 41,
};
var crossKindRack = new WeaponDef
{
    WeaponId = 41,
    Name = "Rack",
    Kind = WeaponKind.Missile,
    MissileAccel = 1f,
    LockRange = 1f,
    ProjectileSpeed = 1f,
    MagazineSize = 1,
    ProjectileLifeTicks = 1,
    BlastPower = 1f,
    BlastRadius = 1f,
};
var crossKindErrors = ContentValidator.Validate(
    System.Array.Empty<ShipClassDef>(),
    new[] { crossKindGun, crossKindRack },
    new[] { okBase }
);
Check(
    crossKindErrors.Any(e => e.Contains("category")),
    "validator flags a cross-kind weapon-tier successor (Bolt succeeded by Missile)",
    $"validator missed the cross-kind successor: {string.Join("; ", crossKindErrors)}"
);

var otherFamilyErrors = ContentValidator.Validate(
    System.Array.Empty<ShipClassDef>(),
    new[]
    {
        new WeaponDef
        {
            WeaponId = 40,
            Name = "Tier 1",
            SucceededByWeaponId = 41,
            FamilyBit = 1,
        },
        new WeaponDef
        {
            WeaponId = 41,
            Name = "Tier 2",
            FamilyBit = 2,
        },
    },
    new[] { okBase }
);
Check(
    otherFamilyErrors.Any(e => e.Contains("another mount-family")),
    "validator flags a weapon tier whose successor has another mount family",
    $"validator missed the successor's mount family: {string.Join("; ", otherFamilyErrors)}"
);
foreach (var kind in new[] { HardpointKind.Weapon, HardpointKind.Turret })
{
    ShipClassDef FamilyShip(uint accepts) =>
        new()
        {
            ClassId = 76,
            Name = "Family",
            MaxHull = 50f,
            PayloadCapacity = 100f,
            Hardpoints = new()
            {
                new HardpointDef
                {
                    Kind = kind,
                    WeaponId = 5,
                    Mount = WeaponMountKind.Gun,
                    AcceptMask = accepts,
                    DirZ = 1f,
                },
            },
        };
    var gun = new WeaponDef
    {
        WeaponId = 5,
        Name = "Gun",
        FamilyBit = 1,
    };
    List<string> Errors(uint accepts) =>
        ContentValidator
            .Validate(new[] { FamilyShip(accepts) }, new[] { gun }, new[] { okBase })
            .Where(e => e.Contains("mount-family"))
            .ToList();
    Check(
        Errors(2).Count == 1 && Errors(3).Count == 0 && Errors(0).Count == 0,
        $"validator refuses a default gun its {kind} mount doesn't accept, and only that",
        $"{kind} mount-family check wrong ({Errors(2).Count}, {Errors(3).Count}, {Errors(0).Count})"
    );
}

// 3d. Booster fuel authoring rules: the tank belongs to the afterburner SLOT (an allowed afterburner
// in the equipment catalog). A slot needs a tank, a tank without a slot is dead data, and the in-flight
// recharge must lag the drain of EVERY allowed booster — the most frugal one decides. Mirrors factions/
// CoreValidator's identical rules over the raw YAML hull.
ShipClassDef FuelShip(byte classId, float maxFuel, float fuelRecharge, params ushort[] allowed) =>
    new ShipClassDef
    {
        ClassId = classId,
        Name = $"Fuel{classId}",
        MaxHull = 50f,
        RadarSignature = 1f, // unrelated to the fuel rules under test; keep vision validation quiet
        MaxFuel = maxFuel,
        AbFuelRecharge = fuelRecharge,
        AllowedEquipment = allowed,
    };
List<string> FuelErrors(ShipClassDef ship) =>
    ContentValidator.Validate(new[] { ship }, System.Array.Empty<WeaponDef>(), new[] { okBase }, equipment: synthEquipment);

Check(
    FuelErrors(FuelShip(20, maxFuel: 0f, fuelRecharge: 0f, 1)).Any(e => e.Contains("afterburner slot but no MaxFuel")),
    "validator flags an afterburner slot with no MaxFuel",
    "validator missed an afterburner slot with no MaxFuel"
);
Check(
    FuelErrors(FuelShip(21, maxFuel: 10f, fuelRecharge: 0f)).Any(e => e.Contains("no afterburner slot")),
    "validator flags MaxFuel with no afterburner slot (dead data)",
    "validator missed MaxFuel with no afterburner slot"
);
Check(
    FuelErrors(FuelShip(22, maxFuel: 10f, fuelRecharge: 1f, 1)).Any(e => e.Contains("never net-depletes")),
    "validator flags AbFuelRecharge >= the allowed booster's FuelDrain (never net-depletes)",
    "validator missed AbFuelRecharge >= FuelDrain"
);

// Recharge 0.5 lags the thirsty booster (1.0) but not the frugal one (0.2): still refused.
var frugalErrors = FuelErrors(FuelShip(23, maxFuel: 10f, fuelRecharge: 0.5f, 1, 2));
Check(
    frugalErrors.Any(e => e.Contains("never net-depletes") && e.Contains("Lt Booster")),
    "validator keys the recharge rule on the MOST FRUGAL allowed booster",
    $"validator missed a recharge above the frugal booster's drain: {string.Join("; ", frugalErrors)}"
);
Check(
    FuelErrors(FuelShip(24, maxFuel: 10f, fuelRecharge: -0.5f, 1)).Any(e => e.Contains("negative AbFuelRecharge")),
    "validator flags negative AbFuelRecharge",
    "validator missed negative AbFuelRecharge"
);

// The winnability rule (3e below) requires SOME ship's default loadout to mount a can-damage-base
// weapon, but this fixture's ship carries no weapons at all — mount a minimal siege weapon so this
// otherwise-unrelated fuel-authoring check isn't tripped by the new rule.
var goodFuelShip = FuelShip(26, maxFuel: 10f, fuelRecharge: 0f, 1, 2);

// DirZ=1 keeps this hand-built hardpoint valid under the new non-zero-direction check.
goodFuelShip.Hardpoints.Add(
    new HardpointDef
    {
        Kind = HardpointKind.Weapon,
        WeaponId = 50,
        DirZ = 1f,
    }
);
var siegeWeapon = new WeaponDef
{
    WeaponId = 50,
    Name = "Siege",
    CanDamageBase = true,
};
var goodFuelErrors = ContentValidator.Validate(
    new[] { goodFuelShip },
    new[] { siegeWeapon },
    new[] { okBase },
    equipment: synthEquipment
);
Check(
    goodFuelErrors.Count == 0,
    "validator accepts a correctly-authored fueled hull",
    $"validator wrongly flagged a correctly-authored fueled hull: {string.Join("; ", goodFuelErrors)}"
);

// 3e. Winnability: a bundle where NO ship's default loadout mounts a can-damage-base weapon can
// never end (no team could ever destroy the enemy base) — the validator must refuse to boot it.
var noSiegeWeapon = new WeaponDef
{
    WeaponId = 51,
    Name = "Popgun",
    Mass = 1f,
};
var noSiegeShip = new ShipClassDef
{
    ClassId = 9,
    Name = "Unarmed",
    MaxHull = 50f,
    PayloadCapacity = 10f,
    Hardpoints = new()
    {
        new HardpointDef { Kind = HardpointKind.Weapon, WeaponId = 51 },
    },
};
var noSiegeErrors = ContentValidator.Validate(new[] { noSiegeShip }, new[] { noSiegeWeapon }, new[] { okBase });
Check(
    noSiegeErrors.Any(e => e.Contains("can-damage-base")),
    "validator flags a bundle with no can-damage-base default loadout (unwinnable)",
    "validator missed an unwinnable bundle (no ship mounts a can-damage-base weapon)"
);

var harmlessSiegeErrors = ContentValidator.Validate(
    System.Array.Empty<ShipClassDef>(),
    new[]
    {
        new WeaponDef
        {
            WeaponId = 52,
            Name = "Harmless",
            CanDamageBase = true,
            DamageVs = new[] { 1f, 0f },
        },
    },
    new[]
    {
        new BaseDef
        {
            Name = "B",
            Radius = 1f,
            MaxHealth = 1f,
            RadarSignature = 1f,
            DefenseType = 1,
            ShieldDefenseType = 1,
        },
    }
);
Check(
    harmlessSiegeErrors.Any(e => e.Contains("does nothing to any station")),
    "validator flags a can-damage-base weapon whose damage type does nothing to any station",
    $"validator missed a harmless siege weapon: {string.Join("; ", harmlessSiegeErrors)}"
);

// ...and accepts a bundle where the SAME ship mounts a can-damage-base weapon.
var siegeShip = new ShipClassDef
{
    ClassId = 10,
    Name = "Armed",
    MaxHull = 50f,
    PayloadCapacity = 10f,
    Hardpoints = new()
    {
        new HardpointDef { Kind = HardpointKind.Weapon, WeaponId = 50 },
    },
};
var winnableErrors = ContentValidator.Validate(new[] { siegeShip }, new[] { siegeWeapon }, new[] { okBase });
Check(
    !winnableErrors.Any(e => e.Contains("can-damage-base")),
    "validator accepts a bundle where a default loadout mounts a can-damage-base weapon",
    $"validator wrongly flagged a winnable bundle: {string.Join("; ", winnableErrors)}"
);

// 3f. Fog-of-war vision authoring rules (ContentValidator.ValidateVision / ValidateBaseVision):
// a Probe-kind weapon with non-positive ProbeSightRadius must refuse to boot...
var badProbeWeapon = new WeaponDef
{
    WeaponId = 60,
    Name = "BadProbe",
    Kind = WeaponKind.Probe,
    ProbeSightRadius = 0f,
    ProbeLifespanSec = 600f,
};
var badProbeErrors = ContentValidator.Validate(
    System.Array.Empty<ShipClassDef>(),
    new[] { badProbeWeapon },
    new[] { okBase }
);
Check(
    badProbeErrors.Any(e => e.Contains("ProbeSightRadius")),
    "validator flags a probe dispenser with non-positive ProbeSightRadius",
    "validator missed a probe dispenser with non-positive ProbeSightRadius"
);

// ...and a hull/base with a non-positive (resolved) RadarSignature must refuse to boot too — this
// simulates a def set built by hand (bypassing projection's 0->1.0 resolution), which is exactly
// what a malformed projection or a hand-authored test fixture would produce.
var negSigShip = new ShipClassDef
{
    ClassId = 61,
    Name = "NegSig",
    MaxHull = 50f,
    RadarSignature = -1f,
};
var negSigErrors = ContentValidator.Validate(new[] { negSigShip }, System.Array.Empty<WeaponDef>(), new[] { okBase });
Check(
    negSigErrors.Any(e => e.Contains("RadarSignature")),
    "validator flags a ship with a non-positive RadarSignature",
    "validator missed a ship with a non-positive RadarSignature"
);
var negSigBase = new BaseDef
{
    BaseTypeId = 62,
    Name = "NegSigBase",
    Radius = 1f,
    MaxHealth = 1f,
    RadarSignature = 0f,
};
var negSigBaseErrors = ContentValidator.Validate(
    System.Array.Empty<ShipClassDef>(),
    System.Array.Empty<WeaponDef>(),
    new[] { negSigBase }
);
Check(
    negSigBaseErrors.Any(e => e.Contains("RadarSignature")),
    "validator flags a base with a non-positive RadarSignature",
    "validator missed a base with a non-positive RadarSignature"
);

// 3g. GLB-merge hardpoint rules (ValidateWeaponHardpoints): an empty weapon mount (NoWeapon) is
// accepted; a bound-but-unknown weapon-id, a duplicate (kind,index), and a zero-length direction
// are all flagged.
var oneWeapon = new WeaponDef
{
    WeaponId = 70,
    Name = "Gun",
    CanDamageBase = true,
};
var emptyMountShip = new ShipClassDef
{
    ClassId = 70,
    Name = "EmptyMount",
    MaxHull = 50f,
    PayloadCapacity = 10f,
    Hardpoints = new()
    {
        new HardpointDef
        {
            Kind = HardpointKind.Weapon,
            Index = 0,
            WeaponId = 70,
            DirZ = 1f,
        },
        new HardpointDef
        {
            Kind = HardpointKind.Weapon,
            Index = 1,
            WeaponId = HardpointDef.NoWeapon,
            DirZ = 1f,
        },
    },
};
var emptyMountErrors = ContentValidator.Validate(new[] { emptyMountShip }, new[] { oneWeapon }, new[] { okBase });
Check(
    !emptyMountErrors.Any(e => e.Contains("NoWeapon") || e.Contains(HardpointDef.NoWeapon.ToString())),
    "validator accepts an empty weapon mount (NoWeapon sentinel)",
    $"validator wrongly flagged an empty (NoWeapon) mount: {string.Join("; ", emptyMountErrors)}"
);

// Crew-served TURRET stations ride the same WeaponId/Mount fields under a stricter rule: a bound
// station is a gun (Bolt) on a Gun mount, an unbound one must stay the NoWeapon/NonMountable marker.
var turretRack = new WeaponDef
{
    WeaponId = 73,
    Name = "Rack",
    Kind = WeaponKind.Missile,
};
ShipClassDef TurretShip(byte classId, uint weaponId, WeaponMountKind mount) =>
    new()
    {
        ClassId = classId,
        Name = $"Turret{classId}",
        MaxHull = 50f,
        Hardpoints = new()
        {
            new HardpointDef
            {
                Kind = HardpointKind.Turret,
                Index = 0,
                WeaponId = weaponId,
                Mount = mount,
                DirZ = 1f,
            },
            new HardpointDef
            {
                Kind = HardpointKind.Turret,
                Index = 1,
                WeaponId = HardpointDef.NoWeapon,
                Mount = WeaponMountKind.NonMountable,
                DirZ = 1f,
            },
        },
    };
var okTurretErrors = ContentValidator.Validate(
    new[] { TurretShip(73, 70, WeaponMountKind.Gun) },
    new[] { oneWeapon, turretRack },
    new[] { okBase }
);
Check(
    !okTurretErrors.Any(e => e.Contains("turret")),
    "validator accepts a gun-bound turret station alongside an unbound turret marker",
    $"validator wrongly flagged a legal turret station: {string.Join("; ", okTurretErrors)}"
);
var mountableMarkerErrors = ContentValidator.Validate(
    new[] { TurretShip(74, HardpointDef.NoWeapon, WeaponMountKind.Gun) },
    new[] { oneWeapon, turretRack },
    new[] { okBase }
);
Check(
    mountableMarkerErrors.Any(e => e.Contains("marker, not a station")),
    "validator flags an unbound turret that is not NonMountable",
    "validator missed an unbound turret on a mountable mount"
);
var rackTurretErrors = ContentValidator.Validate(
    new[] { TurretShip(75, 73, WeaponMountKind.Gun) },
    new[] { oneWeapon, turretRack },
    new[] { okBase }
);
Check(
    rackTurretErrors.Any(e => e.Contains("crew-served turret station mounts a gun")),
    "validator flags a turret station binding a missile rack",
    "validator missed a missile rack on a turret station"
);
var dupHpShip = new ShipClassDef
{
    ClassId = 71,
    Name = "DupHp",
    MaxHull = 50f,
    Hardpoints = new()
    {
        new HardpointDef
        {
            Kind = HardpointKind.Booster,
            Index = 0,
            DirZ = 1f,
        },
        new HardpointDef
        {
            Kind = HardpointKind.Booster,
            Index = 0,
            DirZ = 1f,
        },
    },
};
var dupHpErrors = ContentValidator.Validate(new[] { dupHpShip }, new[] { oneWeapon }, new[] { okBase });
Check(
    dupHpErrors.Any(e => e.Contains("duplicate hardpoint")),
    "validator flags a duplicate (kind,index) hardpoint",
    "validator missed a duplicate hardpoint"
);
var zeroDirShip = new ShipClassDef
{
    ClassId = 72,
    Name = "ZeroDir",
    MaxHull = 50f,
    Hardpoints = new()
    {
        new HardpointDef { Kind = HardpointKind.Light, Index = 0 },
    },
};
var zeroDirErrors = ContentValidator.Validate(new[] { zeroDirShip }, new[] { oneWeapon }, new[] { okBase });
Check(
    zeroDirErrors.Any(e => e.Contains("zero-length direction")),
    "validator flags a zero-length hardpoint direction",
    "validator missed a zero-length hardpoint direction"
);

// 3h. Equipment rules (ContentValidator.ValidateEquipment / ValidateShipEquipment / ValidatePools /
// the worst-case signature): the catalog's ids are list positions with live per-slot stats, tech
// indices and same-slot, terminating succession; a ship's allowed set is sorted, resolving and
// successor-closed, its defaults are one allowed part per slot that the hull's own tech gates cover, a
// cloak slot needs energy, and every default gun can afford one shot from a full pool.
List<string> EquipErrors(ShipClassDef[] ships, EquipmentDef[] catalog, params WeaponDef[] guns) =>
    ContentValidator.Validate(
        ships,
        guns,
        new[] { okBase },
        techs: new[]
        {
            new TechDef { Id = "t0" },
            new TechDef { Id = "t1" },
        },
        equipment: catalog
    );
bool Flags(List<string> errs, string text) => errs.Any(e => e.Contains(text));
ShipClassDef EquipShip(byte classId) =>
    new()
    {
        ClassId = classId,
        Name = $"Equip{classId}",
        MaxHull = 50f,
        RadarSignature = 1f,
        MaxEnergy = 200f,
        EnergyRecharge = 10f,
        MaxAmmo = 100,
        MaxFuel = 10f,
        AllowedEquipment = new ushort[] { 0, 1, 2, 3 },
        DefaultEquipment = new ushort[] { 0, 1, EquipmentDef.NoEquipment },
    };

// (It mounts the zero-cost siege gun from 3d so the unrelated winnability rule stays quiet.)
var legalEquipped = EquipShip(80);
legalEquipped.Hardpoints.Add(
    new HardpointDef
    {
        Kind = HardpointKind.Weapon,
        WeaponId = 50,
        Mount = WeaponMountKind.Gun,
        DirZ = 1f,
    }
);
var legalEquippedErrors = EquipErrors(new[] { legalEquipped }, SynthEquipment(), siegeWeapon);
Check(
    legalEquippedErrors.Count == 0,
    "validator accepts a fully-equipped ship (allowed shield/boosters/cloak, defaults per slot, pools + tank)",
    $"validator wrongly flagged a legal equipped ship: {string.Join("; ", legalEquippedErrors)}"
);

// Catalog rules.
var badId = SynthEquipment();
badId[1].EquipmentId = 7;
Check(
    Flags(EquipErrors(System.Array.Empty<ShipClassDef>(), badId), "list position"),
    "validator flags an EquipmentId that is not its list position",
    "validator missed a mis-numbered EquipmentId"
);
var badSlot = SynthEquipment();
badSlot[3].Slot = 3;
Check(
    Flags(EquipErrors(System.Array.Empty<ShipClassDef>(), badSlot), "must be below 3"),
    "validator flags an out-of-range equipment Slot",
    "validator missed an out-of-range equipment Slot"
);
var deadShield = SynthEquipment();
deadShield[0].RegenRate = 0f;
Check(
    Flags(EquipErrors(System.Array.Empty<ShipClassDef>(), deadShield), "never regenerate"),
    "validator flags a shield with no regen",
    "validator missed a shield with no regen"
);
var deadBooster = SynthEquipment();
deadBooster[1].AbOnRate = 0f;
Check(
    Flags(EquipErrors(System.Array.Empty<ShipClassDef>(), deadBooster), "AbOnRate/AbOffRate"),
    "validator flags an afterburner that never spools",
    "validator missed an afterburner with on-rate 0"
);
var fullCloak = SynthEquipment();
fullCloak[3].MaxCloaking = 1f;
Check(
    Flags(EquipErrors(System.Array.Empty<ShipClassDef>(), fullCloak), "outside (0, 1)"),
    "validator flags a full (1.0) cloak",
    "validator missed a full cloak"
);
var crossSlot = SynthEquipment();
crossSlot[0].SucceededById = 1; // a shield succeeded by an afterburner
Check(
    Flags(EquipErrors(System.Array.Empty<ShipClassDef>(), crossSlot), "would change the slot"),
    "validator flags a cross-slot equipment successor",
    "validator missed a cross-slot successor"
);
var loop = SynthEquipment();
loop[1].SucceededById = 2;
loop[2].SucceededById = 1;
Check(
    Flags(EquipErrors(System.Array.Empty<ShipClassDef>(), loop), "chain loops"),
    "validator flags an equipment succession loop",
    "validator missed an equipment succession loop"
);
var badTech = SynthEquipment();
badTech[0].RequiredTechIdx = new ushort[] { 9 };
Check(
    Flags(EquipErrors(System.Array.Empty<ShipClassDef>(), badTech), "outside the 2-entry tech catalog"),
    "validator flags an equipment tech index outside the catalog",
    "validator missed an out-of-range equipment tech index"
);

// Ship rules.
var unsorted = EquipShip(81);
unsorted.AllowedEquipment = new ushort[] { 1, 0, 2, 3 };
Check(
    Flags(EquipErrors(new[] { unsorted }, SynthEquipment()), "not sorted"),
    "validator flags an unsorted AllowedEquipment",
    "validator missed an unsorted AllowedEquipment"
);
var unknownPart = EquipShip(82);
unknownPart.AllowedEquipment = new ushort[] { 0, 1, 2, 3, 40 };
Check(
    Flags(EquipErrors(new[] { unknownPart }, SynthEquipment()), "allows unknown equipment 40"),
    "validator flags an allowed id with no EquipmentDef",
    "validator missed an unknown allowed id"
);
var tiered = SynthEquipment();
tiered[1].SucceededById = 2; // Booster → Lt Booster (same slot)
var notClosed = EquipShip(83);
notClosed.AllowedEquipment = new ushort[] { 0, 1 };
Check(
    Flags(EquipErrors(new[] { notClosed }, tiered), "but not its successor"),
    "validator flags an allowed part whose successor is not allowed",
    "validator missed a non-successor-closed allowed set"
);
var powerlessCloak = EquipShip(84);
powerlessCloak.MaxEnergy = 0f;
Check(
    Flags(EquipErrors(new[] { powerlessCloak }, SynthEquipment()), "cloak slot but no MaxEnergy"),
    "validator flags a cloak slot on a hull with no energy pool",
    "validator missed a cloak slot without energy"
);
var shortDefaults = EquipShip(85);
shortDefaults.DefaultEquipment = new ushort[] { 0, 1 };
Check(
    Flags(EquipErrors(new[] { shortDefaults }, SynthEquipment()), "must be 0 or 3"),
    "validator flags a DefaultEquipment that is not one entry per slot",
    "validator missed a malformed DefaultEquipment"
);
var wrongSlotDefault = EquipShip(86);
wrongSlotDefault.DefaultEquipment = new ushort[] { 1, EquipmentDef.NoEquipment, EquipmentDef.NoEquipment };
Check(
    Flags(EquipErrors(new[] { wrongSlotDefault }, SynthEquipment()), "a slot-1 part"),
    "validator flags a default in the wrong slot",
    "validator missed a default in the wrong slot"
);
var unallowedDefault = EquipShip(87);
unallowedDefault.AllowedEquipment = new ushort[] { 1, 2, 3 };
Check(
    Flags(EquipErrors(new[] { unallowedDefault }, SynthEquipment()), "does not allow"),
    "validator flags a default the hull does not allow",
    "validator missed an unallowed default"
);
var lockedCatalog = SynthEquipment();
lockedCatalog[0].RequiredTechIdx = new ushort[] { 1 };
var freebie = EquipShip(88);
Check(
    Flags(EquipErrors(new[] { freebie }, lockedCatalog), "does not require"),
    "validator flags a research-locked default the hull's own gates don't cover",
    "validator missed a research-locked default"
);
freebie.RequiredTechIdx = new ushort[] { 1 };
Check(
    !Flags(EquipErrors(new[] { freebie }, lockedCatalog), "does not require"),
    "validator accepts that default once the hull itself requires the tech",
    "validator wrongly flagged a tech-covered default"
);

// Pools: a default gun that can't afford one shot never fires; racks carry no per-shot cost.
var thirstyGun = new WeaponDef
{
    WeaponId = 90,
    Name = "Thirsty",
    CanDamageBase = true,
    EnergyPerShot = 250f,
    AmmoPerShot = 150,
};
var brokeShip = EquipShip(89);
brokeShip.Hardpoints.Add(
    new HardpointDef
    {
        Kind = HardpointKind.Weapon,
        WeaponId = 90,
        Mount = WeaponMountKind.Gun,
        DirZ = 1f,
    }
);
var brokeErrors = EquipErrors(new[] { brokeShip }, SynthEquipment(), thirstyGun);
Check(
    brokeErrors.Count(e => e.Contains("could never fire")) == 2,
    "validator flags a default gun whose energy AND ammo cost exceed the hull's pools",
    $"validator missed a gun the pools can't fire: {string.Join("; ", brokeErrors)}"
);
var costlyRack = new WeaponDef
{
    WeaponId = 91,
    Name = "Rack",
    Kind = WeaponKind.Missile,
    MissileAccel = 1f,
    LockRange = 1f,
    ProjectileSpeed = 1f,
    MagazineSize = 1,
    ProjectileLifeTicks = 1,
    BlastPower = 1f,
    BlastRadius = 1f,
    AmmoPerShot = 1,
};
Check(
    Flags(EquipErrors(System.Array.Empty<ShipClassDef>(), SynthEquipment(), costlyRack), "only guns draw energy or ammo"),
    "validator flags a per-shot cost on a weapon that isn't a gun",
    "validator missed a per-shot cost on a missile rack"
);

// Worst-case signature: equipped parts add their Signature per ship, so the stealthiest allowed part
// per slot must still leave the ship detectable.
var stealthCatalog = SynthEquipment();
stealthCatalog[3].Signature = -0.6f;
stealthCatalog[0].Signature = -0.5f;
Check(
    Flags(EquipErrors(new[] { EquipShip(92) }, stealthCatalog), "would be undetectable"),
    "validator flags an allowed loadout whose part signatures take the ship to <= 0",
    "validator missed an undetectable worst-case loadout"
);
stealthCatalog[0].Signature = -0.3f;
Check(
    !Flags(EquipErrors(new[] { EquipShip(93) }, stealthCatalog), "would be undetectable"),
    "validator accepts negative part signatures that leave the worst loadout detectable",
    "validator wrongly flagged a detectable worst-case loadout"
);

// ---- Static (source-generated) YAML reader == YamlDotNet's reflection reader, for EVERY stock file ----
// The server reads YAML through the static contexts (FactionsYamlContext / ServerYamlContext) because
// the NativeAOT build has no reflection deserializer. The generator is simpler than the reflection
// path (it knows List/Dictionary by name, walks base types itself, strips nullability...), so pin that
// it reads each shipped file to the SAME object graph: deserialize both ways, write both back out with
// the (reflection) serializer, compare the text. A model shape the generator mishandles - or a
// converter-backed collection that drifts - fails here, on the JIT, not in a published server.
{
    var reflectionReader = new YamlDotNet.Serialization.DeserializerBuilder()
        .WithNamingConvention(YamlDotNet.Serialization.NamingConventions.HyphenatedNamingConvention.Instance)
        .WithEnumNamingConvention(YamlDotNet.Serialization.NamingConventions.HyphenatedNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();
    string contentRoot = Path.Combine(AppContext.BaseDirectory, "content");

    void SameGraph<T>(string file, Func<string, T> staticRead)
        where T : new()
    {
        string yaml = File.ReadAllText(file);
        string viaStatic = Allegiance.Factions.Serialization.CoreSerializer.Serialize(staticRead(yaml));
        string viaReflection = Allegiance.Factions.Serialization.CoreSerializer.Serialize(
            reflectionReader.Deserialize<T>(yaml) ?? new T()
        );
        string rel = Path.GetRelativePath(contentRoot, file);
        Check(
            viaStatic == viaReflection && viaStatic.Trim().Length > 2,
            $"static YAML reader matches the reflection reader: {rel} ({viaStatic.Length} chars)",
            $"static YAML reader DIVERGES from the reflection reader on {rel}"
        );
    }

    var manifest = Allegiance.Factions.Serialization.CoreSerializer.Deserialize<Allegiance.Factions.Serialization.Manifest>(
        File.ReadAllText(stockPath)
    );
    string coreDir = Path.GetDirectoryName(stockPath)!;
    SameGraph(
        stockPath,
        Allegiance.Factions.Serialization.CoreSerializer.Deserialize<Allegiance.Factions.Serialization.Manifest>
    );
    foreach (var fragment in manifest.Catalog)
        SameGraph(
            Path.Combine(coreDir, fragment),
            Allegiance.Factions.Serialization.CoreSerializer.Deserialize<Factions.Core>
        );
    foreach (var faction in manifest.Factions)
        SameGraph(
            Path.Combine(coreDir, faction),
            Allegiance.Factions.Serialization.CoreSerializer.Deserialize<Factions.Faction>
        );
    SameGraph(worldPath, ServerYaml.Deserialize<WorldDef>);
    var mapFiles = Directory
        .GetFiles(Path.Combine(contentRoot, "maps"), "*.yaml")
        .OrderBy(f => f, StringComparer.Ordinal)
        .ToArray();
    Check(
        mapFiles.Length > 0,
        $"stock maps found for the reader comparison ({mapFiles.Length})",
        "no stock maps next to the test binary"
    );
    foreach (var map in mapFiles)
        SameGraph(map, ServerYaml.Deserialize<MapDef>);
}

// ---- hull cache stamps: an unchanged GLB is not opened, a changed one is always caught --------------
{
    string assets = SimServer.Assets.SimAssets.AssetsDir!;
    string tmp = Path.Combine(Path.GetTempPath(), "simmodel-stamp-" + Guid.NewGuid().ToString("n"));
    string cache = Path.Combine(tmp, "cache");
    string glb = Path.Combine(tmp, "model.glb");
    string scoutGlb = Path.Combine(assets, "ships", "ic_scout.glb");
    string otherGlb = Directory
        .GetFiles(Path.Combine(assets, "ships"), "*.glb")
        .First(f => new FileInfo(f).Length != new FileInfo(scoutGlb).Length);
    string stampPath = Path.Combine(cache, "model.simmodel.stamp");
    static byte[] Bytes(SimModel m) => SimModelCodec.Encode(new byte[SimModelCodec.KeyLength], m);
    bool Same(SimModel a, SimModel b) => Bytes(a).AsSpan().SequenceEqual(Bytes(b));
    Directory.CreateDirectory(tmp);
    try
    {
        File.Copy(scoutGlb, glb);
        var built = SimServer.Assets.SimModelCache.Load(glb, cache);
        Check(File.Exists(stampPath), "hull cache: a fresh build leaves a stamp", "hull cache: no stamp after a build");

        // Garbage of the same size and time: parsing or hashing it would fail, so a hit proves it wasn't read.
        var time = File.GetLastWriteTimeUtc(glb);
        File.WriteAllBytes(glb, new byte[new FileInfo(scoutGlb).Length]);
        File.SetLastWriteTimeUtc(glb, time);
        Check(
            Same(built, SimServer.Assets.SimModelCache.Load(glb, cache)),
            "hull cache: an unchanged stamp loads without opening the GLB",
            "hull cache: the stamped load differs from the build"
        );

        // A seed cache (what ships in the build) answers the same way, and writes nothing to the empty cache.
        string seeded = Path.Combine(tmp, "empty");
        File.Copy(stampPath, stampPath + ".keep");
        Check(
            Same(built, SimServer.Assets.SimModelCache.Load(glb, seeded, seedDir: cache)) && !Directory.Exists(seeded),
            "hull cache: a seed's stamp is honoured with nothing written",
            "hull cache: the seed's stamp was not used"
        );
        File.Delete(stampPath + ".keep");

        // Same bytes with a new time: the hash confirms it and the stamp moves on.
        File.Copy(scoutGlb, glb, overwrite: true);
        File.SetLastWriteTimeUtc(glb, time.AddMinutes(1));
        string before = File.ReadAllText(stampPath);
        var touched = SimServer.Assets.SimModelCache.Load(glb, cache);
        Check(
            Same(built, touched) && File.ReadAllText(stampPath) != before,
            "hull cache: a touched GLB is re-hashed, reused and re-stamped",
            "hull cache: a touched GLB was not handled"
        );

        // A real edit changes the size: the model must be rebuilt from the new bytes.
        File.Copy(otherGlb, glb, overwrite: true);
        var edited = SimServer.Assets.SimModelCache.Load(glb, cache);
        Check(
            Same(edited, SimServer.Assets.SimModelCache.Load(otherGlb, Path.Combine(tmp, "other"))) && !Same(edited, built),
            "hull cache: an edited GLB rebuilds",
            "hull cache: an edited GLB kept the old model"
        );

        // The pre-rotation is part of the key, so a stamp from another rotation must not answer.
        var rotated = SimServer.Assets.SimModelCache.Load(glb, cache, CollisionConfig.BaseModelRotation);
        Check(
            !Same(rotated, edited),
            "hull cache: another rotation is not served by the stamp",
            "hull cache: a rotated load got the old model"
        );

        // A damaged stamp is only a miss.
        File.WriteAllText(stampPath, "not a stamp");
        Check(
            Same(rotated, SimServer.Assets.SimModelCache.Load(glb, cache, CollisionConfig.BaseModelRotation)),
            "hull cache: a damaged stamp falls back to the hash",
            "hull cache: a damaged stamp broke the load"
        );
    }
    finally
    {
        Directory.Delete(tmp, recursive: true);
    }
}

Console.WriteLine(failures == 0 ? "\nALL CONTENT TESTS PASSED" : $"\n{failures} CONTENT TEST(S) FAILED");
return failures == 0 ? 0 : 1;

// Tiny vector helper for the zenith checks (top-level-statement files declare types at the end).
readonly record struct Vec3Like(float X, float Y, float Z)
{
    public float Len() => MathF.Sqrt(X * X + Y * Y + Z * Z);
}
