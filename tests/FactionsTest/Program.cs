// Stage-1 PIVOT smoke test (Phase 0). Console PASS/FAIL in the repo's test idiom (mirrors
// ContentTest / FlightModelTest): exits non-zero on any failure so CI / a manual run can gate on it.
//
// Proves the in-repo Allegiance.Factions library is referenced and loadable inside this repo, and
// that per-faction gating flows through:
//   1. the sample bundle loads via CoreSerializer.Load and passes CoreValidator;
//   2. iron-coalition resolves a non-empty buildable set;
//   3. that set differs from bios (proving the faction's BaseTechs/BaseCapabilities actually gate).
//
// This touches only the dormant library substrate — the running game is unchanged (still v1 loader).

using Allegiance.Factions.Model;
using Allegiance.Factions.Resolution;
using Allegiance.Factions.Serialization;
using Allegiance.Factions.Validation;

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

// sample-data/ is copied next to the test binary (csproj Content), not the cwd `dotnet run` uses.
string manifest = Path.Combine(AppContext.BaseDirectory, "sample-data", "core.manifest.yaml");
var core = CoreSerializer.Load(manifest);

// 1. The shipped sample bundle is valid content.
var vr = CoreValidator.Validate(core);
Check(
    vr.IsValid,
    "sample-data core.manifest.yaml passes CoreValidator",
    $"sample-data invalid: {string.Join("; ", vr.Errors)}"
);

// 2 + 3. Per-faction gating: resolve each faction's reachable tech state, then its buildables.
var iron = core.Factions.Single(f => f.Id == "iron-coalition");
var bios = core.Factions.Single(f => f.Id == "bios");
var ironBuildables = BuildableResolver.GetBuildables(core, TechResolver.ResolveReachable(core, iron));
var biosBuildables = BuildableResolver.GetBuildables(core, TechResolver.ResolveReachable(core, bios));

Check(
    ironBuildables.Count > 0,
    $"iron-coalition resolves buildables ({ironBuildables.Count})",
    "iron-coalition resolved zero buildables"
);
var ironIds = ironBuildables.Select(b => b.Id).ToHashSet();
var biosIds = biosBuildables.Select(b => b.Id).ToHashSet();
Check(
    !ironIds.SetEquals(biosIds),
    "iron-coalition buildables differ from bios (per-faction gating flows)",
    "iron-coalition and bios resolved identical buildables (gating not flowing)"
);

// ---- Phase 1: the authored stock bundle loads, validates, and carries the runtime extend-fields.
// The bundle is the canonical-format reproduction of the legacy server/Content/stock.yaml; it must
// load + validate green and round-trip the runtime-only data (class/weapon/base ids, drift/ab flight
// knobs, tick ballistics, hardpoints, world config) the Phase-2 projection will read.
string stockManifest = Path.Combine(AppContext.BaseDirectory, "stock-bundle", "core.manifest.yaml");
var stock = CoreSerializer.Load(stockManifest);
var stockVr = CoreValidator.Validate(stock);
Check(stockVr.IsValid, "stock bundle passes CoreValidator", $"stock bundle invalid: {string.Join("; ", stockVr.Errors)}");

// Ripcord and stat-upgrade authoring rules, each tried on the stock bundle and undone again.
{
    void Refuses(string rule, string expect, Action apply, Action undo)
    {
        apply();
        var errors = CoreValidator.Validate(stock).Errors;
        undo();
        Check(
            errors.Count == 1 && errors[0].Contains(expect),
            $"CoreValidator refuses {rule}",
            $"{rule}: expected one error with '{expect}', got [{string.Join("; ", errors)}]"
        );
    }
    var outpost = stock.Stations.First(s => s.Id == "outpost");
    var receiver = stock.Stations.First(s => s.Id == "teleport-receiver");
    var ewsProbe = stock.Probes.First(p => p.Id == "ews-probe-1");
    var scoutHold = stock.Hulls.First(h => h.DefaultCargo.Any(l => l.Item == "ews-probe-1"));
    Refuses(
        "a station ripcord-multiplier without the ability",
        "without the 'ripcord' ability",
        () => outpost.RipcordMultiplier = 2,
        () => outpost.RipcordMultiplier = 0
    );
    Refuses(
        "a probe ripcord-multiplier without the ability",
        "without the 'ripcord' ability",
        () => ewsProbe.RipcordMultiplier = 2,
        () => ewsProbe.RipcordMultiplier = 0
    );
    Refuses(
        "a negative ripcord-multiplier",
        "ripcord-multiplier must be > 0",
        () => receiver.RipcordMultiplier = -1,
        () => receiver.RipcordMultiplier = 0
    );
    var lifepod = stock.Hulls.First(h => h.Id == "pod");
    Refuses(
        "a ripcord-multiplier on a no-ripcord hull",
        "carries 'no-ripcord'",
        () => lifepod.RipcordMultiplier = 2,
        () => lifepod.RipcordMultiplier = 0
    );
    Refuses(
        "a negative hull ripcord-multiplier",
        "ripcord-multiplier must be > 0",
        () => lifepod.RipcordMultiplier = -1,
        () => lifepod.RipcordMultiplier = 0
    );
    Refuses(
        "a ripcord-cost on a no-ripcord hull",
        "authors ripcord-cost",
        () => lifepod.RipcordCost = 10,
        () => lifepod.RipcordCost = 0
    );
    Refuses(
        "ripcord-energy without the ability",
        "without the 'ripcord' ability",
        () => ewsProbe.RipcordEnergy = 100,
        () => ewsProbe.RipcordEnergy = 0
    );
    Refuses(
        "a ripcord-recharge with nothing to refill",
        "without ripcord-energy",
        () => ewsProbe.RipcordRecharge = 1,
        () => ewsProbe.RipcordRecharge = 0
    );
    var hull2 = stock.Developments.First(d => d.Id == "dev-ship-hull-2");
    Refuses(
        "a tech-only development that grants nothing",
        "is tech-only but grants nothing",
        () => hull2.TechOnly = true,
        () => hull2.TechOnly = false
    );
    Refuses(
        "a development attribute of 0",
        "must be > 0",
        () => hull2.Attributes[GameAttribute.Signature] = 0,
        () => hull2.Attributes.Remove(GameAttribute.Signature)
    );
    var factionAttributes = stock.Factions.Single().BaseAttributes;
    double signature = factionAttributes[GameAttribute.Signature];
    Refuses(
        "a faction attribute of 0",
        "must be > 0",
        () => factionAttributes[GameAttribute.Signature] = 0,
        () => factionAttributes[GameAttribute.Signature] = signature
    );
    double payload = scoutHold.PayloadCapacity;
    int lines = scoutHold.DefaultCargo.Count;
    var frigate = stock.Hulls.First(h => h.Id == "frigate");
    double frigatePayload = frigate.PayloadCapacity;
    int frigateLines = frigate.DefaultCargo.Count;
    Refuses(
        "two kinds of probe in one default hold",
        "two kinds of probe",
        () =>
        {
            scoutHold.PayloadCapacity = 1000; // so the payload rule can't be what refuses it
            scoutHold.DefaultCargo.Add(new() { Item = "ripcord-probe-1", Count = 1 });
        },
        () =>
        {
            scoutHold.PayloadCapacity = payload;
            scoutHold.DefaultCargo.RemoveAt(lines);
        }
    );
    Refuses(
        "Hvy Counters on a hull that doesn't accept them",
        "needs mount-family 'hvy-counter'",
        () => frigate.Accepts.Remove("hvy-counter"),
        () => frigate.Accepts.Add("hvy-counter")
    );
    Refuses(
        "two kinds of chaff in one default hold",
        "two kinds of chaff",
        () =>
        {
            frigate.PayloadCapacity = 1000;
            frigate.DefaultCargo.Add(new() { Item = "counter-1", Count = 1 });
        },
        () =>
        {
            frigate.PayloadCapacity = frigatePayload;
            frigate.DefaultCargo.RemoveAt(frigateLines);
        }
    );
}

var scout = stock.Hulls.Single(h => h.Id == "scout");
Check(
    scout.ClassId == 0
        && scout.Mass == 48
        && scout.Speed == 133.3
        && scout.Thrust == 30
        && scout.MaxTurnRates.Yaw == 50
        && scout.ArmorHitPoints == 69
        && scout.DriftYawDeg == 5
        && scout.StrafeThrustMultiplier == 0.5
        && scout.ReverseThrustMultiplier == 0.5,
    "stock scout carries derived + extend flight fields (Iron Coalition)",
    $"stock scout fields wrong (class {scout.ClassId}, mass {scout.Mass}, speed {scout.Speed}, drift {scout.DriftYawDeg})"
);

// RAW (pre-merge) YAML shape: the GLB-authoritative merge runs server-side (SimServer's
// ContentLoader), NOT in CoreSerializer.Load, so here the scout carries only its three AUTHORED
// entries — the bound cannon (weapon-id 0, geometry inherited from the mesh at merge time), the
// empty missile-typed belly mount (no weapon-id, `mount: missile`), and the fully-authored cockpit.
// Boosters/thruster/lights are appended later by the merge.
Check(
    scout.Hardpoints.Count == 3
        && scout.Hardpoints[0].Kind == RuntimeHardpointKind.Weapon
        && scout.Hardpoints[0].WeaponId == 0
        && scout.Hardpoints[1].Kind == RuntimeHardpointKind.Weapon
        && scout.Hardpoints[1].WeaponId is null
        && scout.Hardpoints[1].Mount == RuntimeMountKind.Missile
        && scout.Hardpoints[2].Kind == RuntimeHardpointKind.Cockpit,
    "stock scout carries authored hardpoints (bound cannon + empty missile belly + cockpit)",
    $"stock scout hardpoints wrong (count {scout.Hardpoints.Count})"
);
var pod = stock.Hulls.Single(h => h.Id == "pod");
Check(pod.ClassId == 255, "stock pod is class-id 255 (lifepod)", $"stock pod class-id wrong ({pod.ClassId})");
Check(
    stock.Factions.Single().LifepodHullId == "pod",
    "stock faction lifepod resolves to pod hull",
    "stock lifepod-hull-id wrong"
);

// Phase 6: the live faction IS Iron Coalition, carrying the 8-multiplier GAS block (kebab-case
// GameAttribute keys) imported from the core + the ×0.875 economy modifier.
var ironFaction = stock.Factions.Single();
var ga = ironFaction.BaseAttributes;
Check(
    ironFaction.Id == "iron-coalition"
        && ironFaction.Name == "Iron Coalition"
        && ironFaction.BonusMoney == 875
        && ironFaction.IncomeMoney == 88,
    "live faction is Iron Coalition with ×0.875 economy (bonus 875, income 88)",
    $"faction identity/economy wrong (id {ironFaction.Id}, name {ironFaction.Name}, bonus {ironFaction.BonusMoney}, income {ironFaction.IncomeMoney})"
);
Check(
    ga.Count == 8
        && ga.Get(GameAttribute.MaxArmorStation) == 1.15
        && ga.Get(GameAttribute.MaxShieldStation) == 1.15
        && ga.Get(GameAttribute.Signature) == 0.85
        && ga.Get(GameAttribute.MaxEnergy) == 1.2
        && ga.Get(GameAttribute.MiningRate) == 0.85
        && ga.Get(GameAttribute.MiningCapacity) == 0.75
        && ga.Get(GameAttribute.GunDamage) == 1.1
        && ga.Get(GameAttribute.MissileDamage) == 1.1,
    "Iron Coalition carries the 8 base-attributes (station-armor/shield 1.15, sig 0.85, energy 1.2, mining 0.85/0.75, gun/missile 1.1)",
    $"Iron base-attributes wrong (count {ga.Count})"
);

// The AI miner (class-id 4): carries an ore hold and is deliberately UNARMED (no weapon hardpoint),
// which CoreValidator accepts (proven above by the whole bundle validating green).
var miner = stock.Hulls.Single(h => h.Id == "miner");
Check(
    miner.ClassId == 4 && miner.OreCapacity == 2000 && !miner.Hardpoints.Any(hp => hp.Kind == RuntimeHardpointKind.Weapon),
    "stock miner is class-id 4, carries ore-capacity, and is unarmed",
    $"stock miner wrong (class {miner.ClassId}, ore {miner.OreCapacity}, weapon-hps {miner.Hardpoints.Count(hp => hp.Kind == RuntimeHardpointKind.Weapon)})"
);

var gatGun1 = stock.Weapons.Single(w => w.Id == "gat-gun-1");
Check(
    gatGun1.WeaponId == 0
        && gatGun1.FireIntervalTicks == 6
        && gatGun1.ProjectileLifeTicks == 30
        && gatGun1.Dispersion == 0.005,
    "stock PW Gat Gun 1 carries weapon-id + tick ballistics + dispersion",
    $"stock gat gun 1 wrong (id {gatGun1.WeaponId}, fire {gatGun1.FireIntervalTicks}, disp {gatGun1.Dispersion})"
);
var gatBolt1 = stock.Projectiles.Single(p => p.Id == "gat-bolt-1");
Check(
    gatBolt1.Power == 10 && gatBolt1.Speed == 200 && gatBolt1.Width == 1,
    "stock Gat Bolt 1 carries power/speed/width",
    $"stock gat bolt 1 wrong (power {gatBolt1.Power})"
);

// ER Nanite (Phase 5): the healing gun carries is-healing: true + 10-tick cadence + mass 2; a normal
// gun (Gat) leaves is-healing at its false default. Guards the YAML kebab-case bind for the flag.
var nanite1 = stock.Weapons.Single(w => w.Id == "nanite-1");
Check(
    nanite1.WeaponId == 15
        && nanite1.IsHealing
        && !nanite1.CanDamageBase
        && nanite1.FireIntervalTicks == 15
        && nanite1.Mass == 2
        && !gatGun1.IsHealing,
    "stock ER Nanite 1 carries is-healing + weapon-id 15 + 10-tick cadence + mass 2 (Gat stays non-healing)",
    $"stock nanite 1 wrong (id {nanite1.WeaponId}, heal {nanite1.IsHealing}, base {nanite1.CanDamageBase}, fire {nanite1.FireIntervalTicks}, mass {nanite1.Mass})"
);

// Payload authoring: hull capacity, weapon mass, and cargo-id expendables (the hangar's hold).
var fighter = stock.Hulls.Single(h => h.Id == "enh-fighter");
Check(
    scout.PayloadCapacity == 12 && fighter.PayloadCapacity == 20 && gatGun1.Mass == 1,
    "stock hulls/weapons carry payload-capacity + mass",
    $"stock payload wrong (scout cap {scout.PayloadCapacity}, fighter cap {fighter.PayloadCapacity}, gun mass {gatGun1.Mass})"
);

// Booster fuel: the tank (max-fuel, IGC 17) and the dock-only recharge bind onto the fighter hull;
// the drain moved to the afterburner PART, so the old hull keys stay unauthored (null tombstones).
Check(
    fighter.MaxFuel == 13
        && fighter.AbFuelRecharge == 0
        && stock.Hulls.All(h =>
            h.AbAccel is null
            && h.AbOnRate is null
            && h.AbOffRate is null
            && h.AbFuelDrain is null
            && h.ShieldCapacity is null
            && h.ShieldRecharge is null
            && h.ShieldDelay is null
        ),
    "stock fighter carries its tank (max-fuel 13, ab-fuel-recharge 0) and no hull authors a moved shield/boost key",
    $"stock fighter fuel wrong (max {fighter.MaxFuel}, recharge {fighter.AbFuelRecharge}) or a tombstone key is authored"
);

// Equipment (equipment PR): the raw catalogs bind from equipment.yaml — 9 shields, 9 afterburners,
// 3 cloaks — with the kebab-case stat keys, recharge-delay left at its continuous-regen default.
var smShield1 = stock.Shields.FirstOrDefault(p => p.Id == "sm-shield-1");
var booster1 = stock.Afterburners.FirstOrDefault(p => p.Id == "booster-1");
var sigCloak1 = stock.Cloaks.FirstOrDefault(p => p.Id == "sig-cloak-1");
Check(
    stock.Shields.Count == 9
        && stock.Afterburners.Count == 9
        && stock.Cloaks.Count == 5
        && smShield1 is { MaxStrength: 51.4286, RegenRate: 0.6857, RechargeDelay: 0, Mass: 2, ModelName: "sm-shield" }
        && smShield1.SuccessorPartId == "sm-shield-2"
        && smShield1.ObsoletedByTechs.Contains("sm-shield-2")
        && booster1 is { MaxThrust: 1080, FuelConsumption: 0.9999, OnRate: 0.5, OffRate: 2, ModelName: "booster" }
        && sigCloak1 is { EnergyConsumption: 115, MaxCloaking: 0.4, OnRate: 0.15, OffRate: 0.25, Mass: 3 }
        && stock.AllEquipment().All(p => p.Signature == 0),
    "stock equipment catalog: 9 shields, 9 afterburners, 5 cloaks with kebab-case stats (Sm Shield 1, Booster 1, Sig Cloak 1 spot-checked; no signatures)",
    $"stock equipment wrong (shields {stock.Shields.Count}, afterburners {stock.Afterburners.Count}, cloaks {stock.Cloaks.Count})"
);

// Ammo pack: pure cargo under ammo-packs: (cargo-id 6, IGC amount 1000), appended after the fuel pod
// in the expendables catalog.
var ammoPack = stock.AmmoPacks.SingleOrDefault();
Check(
    ammoPack is { Id: "ammo-pack-1", CargoId: 6, AmmoPerCharge: 1000, Mass: 1, LoadTime: 2.0, ModelName: "ammo-pack" }
        && stock.AllExpendables().Last() == ammoPack,
    "stock ammo pack binds from ammo-packs: (cargo-id 6, ammo-per-charge 1000, mass 1, load 2 s) and ends the expendables catalog",
    $"stock ammo pack wrong ({ammoPack?.Id}, cargo {ammoPack?.CargoId}, ammo {ammoPack?.AmmoPerCharge})"
);

// Hull slots: allowed-parts (enum-keyed map) + preferred-parts bind per the IGC pmEquipment /
// preferredPartsTypes, and the IGC energy/ammo pools bind raw.
var scoutAllowed = scout.AllowedParts;
var advFighter = stock.Hulls.Single(h => h.Id == "adv-fighter");
var ltInterceptor = stock.Hulls.Single(h => h.Id == "lt-interceptor");
Check(
    scoutAllowed.Count == 3
        && scoutAllowed[EquipmentSlot.Afterburner].SequenceEqual(new[] { "retro-booster" })
        && scoutAllowed[EquipmentSlot.Shield].SequenceEqual(new[] { "sm-shield-1" })
        && scoutAllowed[EquipmentSlot.Cloak].SequenceEqual(new[] { "sig-cloak-1", "hvy-cloak-1" })
        && scout.PreferredParts.SequenceEqual(new[] { "sm-shield-1" })
        && scout is { MaxEnergy: 1200, EnergyRechargeRate: 60, MaxAmmo: 960, MaxFuel: 4 }
        && !ltInterceptor.AllowedParts.ContainsKey(EquipmentSlot.Shield)
        && ltInterceptor.AllowedParts[EquipmentSlot.Afterburner].SequenceEqual(new[] { "booster-1", "lt-booster-1" })
        && ltInterceptor is { MaxEnergy: 600, EnergyRechargeRate: 50, MaxAmmo: 540, MaxFuel: 13 }
        && advFighter
            .AllowedParts[EquipmentSlot.Afterburner]
            .SequenceEqual(new[] { "booster-1", "lt-booster-1", "crs-booster", "hvy-booster" })
        && advFighter.PreferredParts.SequenceEqual(new[] { "hvy-booster", "booster-1", "sm-shield-1" }),
    "stock hulls carry allowed-parts / preferred-parts + IGC energy/ammo pools (Scout shield+cloak+Retro Booster, Lt Interceptor no shield, Adv Fighter prefers the Hvy Booster)",
    $"stock hull slots wrong (scout [{string.Join(",", scoutAllowed.Keys)}], lt-int [{string.Join(",", ltInterceptor.AllowedParts.Keys)}], adv prefers [{string.Join(",", advFighter.PreferredParts)}])"
);

// Guns: per-shot resource costs bind (ammo on the Gat/Mini-Gun/AutoCan lines, energy on the Nanites).
Check(
    stock
        .Weapons.Where(w =>
            w.Id.StartsWith("gat-gun-")
            || w.Id.StartsWith("mini-gun-")
            || w.Id.StartsWith("autocan-")
            || w.Id.StartsWith("mini-ac-")
        )
        .All(w => w.AmmoPerShot == (w.Id.StartsWith("mini-ac-") ? 4 : 2) && w.EnergyPerShot == 0)
        && stock
            .Weapons.Where(w => w.Id.StartsWith("nanite-"))
            .All(w => w.EnergyPerShot == (w.Id == "nanite-2" ? 62.2 : 60) && w.AmmoPerShot == 0)
        && stock.Weapons.Where(w => w.Id.StartsWith("emp-cannon-")).All(w => w.AmmoPerShot == 2 && w.EnergyPerShot == 0)
        && stock.Weapons.Where(w => w.Id.StartsWith("skycap-")).All(w => w.AmmoPerShot == 8 && w.EnergyPerShot == 0)
        && stock.Weapons.Single(w => w.Id == "longtom") is { AmmoPerShot: 32, EnergyPerShot: 0 }
        && stock.Weapons.Single(w => w.Id == "skyrip") is { AmmoPerShot: 0, EnergyPerShot: 16 }
        && stock.Weapons.Count(w => w.AmmoPerShot > 0) == 18,
    "stock guns carry per-shot costs (9 ammo guns and 2 EMP Cannons at 2 rounds, 3 Mini-ACs at 4, 3 ER Nanites at 60 / 62.2 / 60 energy, 3 SkyCaps at 8, the LongTom at 32, the SkyRip at 16 energy)",
    $"stock gun costs wrong ([{string.Join(",", stock.Weapons.Select(w => $"{w.Id}:{w.AmmoPerShot}/{w.EnergyPerShot}"))}])"
);
var seeker = stock.Missiles.Single(m => m.Id == "mrm-seeker-1");
Check(
    // The seeker lost its cargo-id/glyph (missiles aren't hangar-stocked consumables — a fighter's
    // payload can't fit mass-4 seekers) and gained a chaff-resistance stat.
    seeker.CargoId == null
        && seeker.Mass == 4
        && string.IsNullOrEmpty(seeker.Glyph)
        && seeker.ChaffResistance == 1.0
        && !string.IsNullOrEmpty(seeker.Description),
    "stock mrm-seeker-1 carries mass + chaff-resistance and NO cargo-id/glyph",
    $"stock seeker wrong (cargo-id {seeker.CargoId}, mass {seeker.Mass}, chaff-res {seeker.ChaffResistance}, glyph '{seeker.Glyph}')"
);

// Guided-missile guidance/lock block + smoke-trail runtime extension fields (projected onto the
// missile-kind WeaponDef).
Check(
    seeker.InitialSpeed == 90
        && seeker.Acceleration == 40
        && seeker.MaxSpeed == 220
        && seeker.TurnRate == 80
        && seeker.LockTime == 0.75
        && seeker.LockAngle == 0.5
        && seeker.MaxLock == 1200
        && seeker.Power == 45
        && seeker.Width == 1
        && seeker.Lifespan == 8
        && seeker.BlastPower == 30
        && seeker.BlastRadius == 25
        && seeker.DirectHitMultiplier == 1.5,
    "stock seeker carries guidance/lock stats",
    $"stock seeker guidance wrong (speed {seeker.InitialSpeed}/{seeker.MaxSpeed}, accel {seeker.Acceleration}, turn {seeker.TurnRate}, lock {seeker.LockTime}/{seeker.LockAngle}/{seeker.MaxLock}, power {seeker.Power})"
);
Check(
    seeker.ModelName == "mrm-seeker"
        && seeker.TrailLifetime == 0.7
        && seeker.TrailScale == 0.45
        && seeker.TrailColor == "ffc890ff",
    "stock seeker carries smoke-trail fields (model-name/trail-*)",
    $"stock seeker trail wrong (model {seeker.ModelName}, life {seeker.TrailLifetime}, scale {seeker.TrailScale}, color {seeker.TrailColor})"
);
var missileRack = stock.Launchers.Single(l => l.Id == "seeker-rack-1");
Check(
    missileRack.WeaponId == 3
        && missileRack.Amount == 6
        && missileRack.FireIntervalTicks == 45
        && missileRack.ExpendableId == "mrm-seeker-1"
        && missileRack.Mass == 4,
    "stock seeker-rack-1 carries weapon-id + amount + fire-interval-ticks",
    $"stock seeker-rack-1 wrong (weapon-id {missileRack.WeaponId}, amount {missileRack.Amount}, fire {missileRack.FireIntervalTicks}, expendable {missileRack.ExpendableId})"
);

// Tier succession (Iron ordnance import, D1/D6): seeker-rack-1 is obsoleted by the seeker-2 tech and
// migrates a saved loadout to seeker-rack-2 (weapon-id 18) once owned.
Check(
    missileRack.ObsoletedByTechs.Contains("seeker-2") && missileRack.SuccessorPartId == "seeker-rack-2",
    "seeker-rack-1 is obsoleted-by seeker-2 with successor-part-id seeker-rack-2",
    $"seeker-rack-1 tier wiring wrong (obsoletedBy [{string.Join(",", missileRack.ObsoletedByTechs)}], successor {missileRack.SuccessorPartId})"
);

// Anti-base torpedo (weapon-id 5 rack): siege ordnance, no cargo-id (never hangar-stocked, only
// launcher-fired), can-damage-base true — the flag that lets it (and only it) hurt a station.
// Power is IGC-faithful (200 -> 300, Iron ordnance import D5) — a garrison falls in ~7 tier-1 hits.
var torpedo = stock.Missiles.Single(m => m.Id == "srm-anti-base-1");
Check(
    torpedo.CanDamageBase && torpedo.Power == 300 && torpedo.CargoId == null,
    "stock srm-anti-base-1 carries can-damage-base + power 300, and no cargo-id",
    $"srm-anti-base-1 wrong (can-damage-base {torpedo.CanDamageBase}, power {torpedo.Power}, cargo-id {torpedo.CargoId})"
);

// The rack's magazine is SIZED so one bomber-load takes a garrison's hull (launchers.yaml "MAGAZINE
// SIZING RULE"): 2000 armor / 300 per direct hit = 7 hits, so it holds 8 — a spare for a wasted shot.
var torpedoRack = stock.Launchers.Single(l => l.Id == "anti-base-rack-1");
Check(
    torpedoRack.WeaponId == 5
        && torpedoRack.Amount == 8
        && torpedoRack.FireIntervalTicks == 90
        && torpedoRack.ExpendableId == "srm-anti-base-1",
    "stock anti-base-rack-1 carries weapon-id + amount + fire-interval-ticks + resolves to the torpedo",
    $"stock anti-base-rack-1 wrong (weapon-id {torpedoRack.WeaponId}, amount {torpedoRack.Amount}, fire {torpedoRack.FireIntervalTicks}, expendable {torpedoRack.ExpendableId})"
);

// SRM Quickfire 1 (weapon-id 4 rack, the dart-rack analog): fast, weak, barely tracks; mass drops
// 3->2 and the rack keeps its harasser numbers (Iron ordnance import D5).
var quickfire = stock.Missiles.Single(m => m.Id == "mrm-quickfire-1");
Check(
    quickfire.Mass == 3
        && quickfire.InitialSpeed == 180
        && quickfire.TurnRate == 120
        && quickfire.LockTime == 0.15
        && quickfire.Power == 22.5
        && quickfire.ModelName == "mrm-quickfire",
    "stock mrm-quickfire-1 carries its fast/weak/barely-tracking harasser stats",
    $"mrm-quickfire-1 wrong (mass {quickfire.Mass}, speed {quickfire.InitialSpeed}, turn {quickfire.TurnRate}, lock {quickfire.LockTime}, power {quickfire.Power}, model {quickfire.ModelName})"
);
var quickfireRack = stock.Launchers.Single(l => l.Id == "quickfire-rack-1");
Check(
    quickfireRack.WeaponId == 4
        && quickfireRack.Amount == 6
        && quickfireRack.FireIntervalTicks == 15
        && quickfireRack.ExpendableId == "mrm-quickfire-1"
        && quickfireRack.Mass == 2,
    "stock quickfire-rack-1 carries weapon-id + amount + fire-interval-ticks + mass 2 (dropped from 3)",
    $"stock quickfire-rack-1 wrong (weapon-id {quickfireRack.WeaponId}, amount {quickfireRack.Amount}, fire {quickfireRack.FireIntervalTicks}, mass {quickfireRack.Mass}, expendable {quickfireRack.ExpendableId})"
);

// Chaff / mine consumables + their dispensers (launcher-projected, NOT hull-mounted).
var mine = stock.Mines.Single(m => m.Id == "prox-mine-1");
Check(
    mine.CargoId == 2
        && mine.Mass == 1
        && mine.Power == 49
        && mine.CloudRadius == 80
        && mine.CloudCount == 64
        && mine.ArmDelay == 1
        && mine.Lifespan == 15
        && mine.Endurance == 300
        && mine.ModelName == "prox-mine",
    "stock prox-mine-1 carries field/blast/arming stats",
    $"prox-mine-1 wrong (cargo {mine.CargoId}, lifespan {mine.Lifespan}, endurance {mine.Endurance}, radius {mine.Radius}, cloud {mine.CloudCount}x{mine.CloudRadius}, arm {mine.ArmDelay}, model {mine.ModelName})"
);
var decoy = stock.Chaffs.Single(c => c.Id == "counter-1");
Check(
    decoy.CargoId == 3
        && decoy.Mass == 1
        && decoy.ChaffStrength == 1.0
        && decoy.DecoyRadius == 60
        && decoy.Lifespan == 3
        && decoy.ModelName == "counter",
    "stock counter-1 carries chaff-strength + decoy-radius",
    $"counter-1 wrong (cargo {decoy.CargoId}, strength {decoy.ChaffStrength}, decoy {decoy.DecoyRadius})"
);
var decoyDispenser = stock.Launchers.Single(l => l.Id == "counter-dispenser-1");
var mineDispenser = stock.Launchers.Single(l => l.Id == "prox-mine-dispenser-1");
Check(
    decoyDispenser.WeaponId == 6
        && decoyDispenser.ExpendableId == "counter-1"
        && decoyDispenser.FireIntervalTicks == 60
        && mineDispenser.WeaponId == 7
        && mineDispenser.ExpendableId == "prox-mine-1"
        && mineDispenser.FireIntervalTicks == 150,
    "stock chaff/mine dispensers carry weapon-id + expendable-id + cadence",
    $"dispensers wrong (chaff wid {decoyDispenser.WeaponId} exp {decoyDispenser.ExpendableId}, mine wid {mineDispenser.WeaponId} exp {mineDispenser.ExpendableId})"
);

// Fighter/bomber default-cargo (raw YAML): fighter 2x counter-1 (was sensor-decoy) + 1 fuel pod —
// the hull models an afterburner tank with a slow regen, so it carries one reserve dash.
Check(
    fighter.DefaultCargo.Count == 2
        && fighter.DefaultCargo[0].Item == "counter-1"
        && fighter.DefaultCargo[0].Count == 2
        && fighter.DefaultCargo[1].Item == "fuel-pod-1"
        && fighter.DefaultCargo[1].Count == 1,
    "stock fighter default-cargo = 2x counter-1 + 1x fuel-pod-1",
    $"fighter default-cargo wrong ({string.Join(",", fighter.DefaultCargo.Select(c => $"{c.Item}x{c.Count}"))})"
);

// The bomber authors 5 weapon mounts (2 Gat + 2 AutoCan + torpedo rack). The anti-base torpedo rack
// (weapon-id 5, the only can-damage-base weapon) rides the last authored weapon index (4).
var bomberHull = stock.Hulls.Single(h => h.Id == "bomber");
Check(
    bomberHull.Hardpoints.Count > 4
        && bomberHull.Hardpoints[4].Kind == RuntimeHardpointKind.Weapon
        && bomberHull.Hardpoints[4].WeaponId == 5,
    "stock bomber weapon index 4 mounts the torpedo rack (weapon-id 5)",
    $"stock bomber hardpoint wrong ({(bomberHull.Hardpoints.Count > 4 ? bomberHull.Hardpoints[4].WeaponId.ToString() : "missing")})"
);

// Devastator (Phase 4 capital hull, class-id 7): one fixed mount with the Rail Gun (weapon-id 33),
// tech-gated on the Shipyard plus Upgrade Heavy Class (which grants shipyard-dry + heavy-class)
// and base-gated on launch-station-classes: [shipyard] (2026-07-21 — launches from / docks at
// shipyard-class stations only).
var devastator = stock.Hulls.Single(h => h.Id == "devastator");
var devGuns = devastator.Hardpoints.Where(hp => hp.Kind == RuntimeHardpointKind.Weapon).Select(hp => hp.WeaponId).ToList();
Check(
    devastator.ClassId == 7
        && devastator.ModelName == "ic_devastator"
        && devastator.ArmorHitPoints == 857
        && devGuns.SequenceEqual(new uint?[] { 33 })
        && devastator.Price == 1750
        && devastator.RequiredTechs.ToHashSet().SetEquals(new[] { "shipyard-1", "shipyard-dry", "heavy-class" })
        && devastator.LaunchStationClasses.SequenceEqual(new[] { StationClass.Shipyard }),
    "stock Devastator is class-id 7, one Rail Gun, 1750 credits, gated on shipyard-1 + shipyard-dry + heavy-class + launch-station-classes [shipyard]",
    $"Devastator wrong (class {devastator.ClassId}, model {devastator.ModelName}, guns [{string.Join(",", devGuns)}], hp {devastator.ArmorHitPoints}, price {devastator.Price}, techs [{string.Join(",", devastator.RequiredTechs)}], launch [{string.Join(",", devastator.LaunchStationClasses)}])"
);
Check(
    stock
        .Hulls.Where(h => h.LaunchStationClasses.Count > 0)
        .Select(h => h.Id)
        .ToHashSet()
        .SetEquals(new[] { "devastator", "frigate", "assault-ship", "cruiser", "attack-carrier" }),
    "only the four capital ships and the Attack Carrier author launch-station-classes",
    $"launch-station-classes on [{string.Join(",", stock.Hulls.Where(h => h.LaunchStationClasses.Count > 0).Select(h => h.Id))}]"
);

// launch-station-classes round-trip: the enum list serializes kebab-case and an empty list is
// omitted entirely (OmitEmptyCollections keeps untouched hulls byte-stable).
var rtHull = new Hull { Id = "rt-test", LaunchStationClasses = { StationClass.Shipyard, StationClass.Ordnance } };
string rtYaml = CoreSerializer.Serialize(rtHull);
var rtBack = CoreSerializer.Deserialize<Hull>(rtYaml);
Check(
    rtYaml.Contains("- shipyard")
        && rtYaml.Contains("- ordnance")
        && rtBack.LaunchStationClasses.SequenceEqual(new[] { StationClass.Shipyard, StationClass.Ordnance }),
    "launch-station-classes round-trips (kebab enum keywords preserved in order)",
    $"launch-station-classes round-trip broke (yaml: {rtYaml.Replace("\n", " / ")})"
);
Check(
    !CoreSerializer.Serialize(new Hull { Id = "rt-empty" }).Contains("launch-station-classes"),
    "an empty launch-station-classes list is omitted from YAML",
    "empty launch-station-classes leaked into serialized YAML"
);

var garrison = stock.Stations.Single(s => s.Id == "garrison");
Check(
    // RAW (pre-merge): the garrison authors NO hardpoints — ic_garrison.glb supplies them all (docking
    // entrances/exits + nav lights + turrets) via the server-side merge. It binds the GLB by model-name.
    garrison.BaseTypeId == 0
        && garrison.Radius == 90
        && garrison.MaxArmor == 2000
        && garrison.ModelName == "ic_garrison"
        && garrison.Hardpoints.Count == 0,
    "stock garrison carries base-type-id + radius/armor + model-name (hardpoints come from the GLB)",
    $"stock garrison wrong (id {garrison.BaseTypeId}, r {garrison.Radius}, hp {garrison.MaxArmor}, model {garrison.ModelName}, hardpoints {garrison.Hardpoints.Count})"
);

// (World/sim tuning is no longer part of the factions bundle — it lives in the server's standalone
// content/core/world.yaml, parsed by SimServer's WorldLoader and covered by tests/ContentTest.)

Console.WriteLine(failures == 0 ? "\nALL FACTIONS TESTS PASSED" : $"\n{failures} FACTIONS TEST(S) FAILED");
return failures == 0 ? 0 : 1;
