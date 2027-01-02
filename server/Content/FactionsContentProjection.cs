using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Allegiance.Factions.Resolution;
using StellarAllegiance.Shared;
using Factions = Allegiance.Factions.Model;

namespace SimServer.Content;

// Stage-1 PIVOT: projects a loaded Allegiance.Factions Core (the canonical content model) into the
// existing runtime ContentSet (ShipClassDef/WeaponDef/BaseDef/WorldConfig) the sim runs on and the
// wire streams VERBATIM (Protocol.BuildDefs). The projection is the ONLY adapter between the two
// models — the library never references shared/, and shared/client/wasm never reference the library.
//
// Every flight stat either DERIVES losslessly from a Core field (mass/speed/thrust/turn-rates/armor/
// strafe+reverse multipliers, energy/ammo pools) or reads an explicit runtime extend-field on the
// model (class/weapon/base ids, drift knobs, tick ballistics, hardpoints, world cfg — see
// RuntimeData.cs). It adds NO new derived math: the projected ShipClassDef feeds the unchanged
// ShipStats.FromDef, so server authority and client prediction stay bit-identical.
//
// A "runtime" hull/weapon/station is one carrying its stable wire id (ClassId/WeaponId/BaseTypeId).
// Catalog entries without one (e.g. tech-tree-only parts) are not part of the runtime def set.
// EQUIPMENT (shields/afterburners/cloaks) is the exception: it authors no wire id, EVERY part
// projects, and its EquipmentId is its position in Core.AllEquipment(). Which parts a hull may carry
// and starts with come from EquipmentResolver — the same rules CoreValidator checked.
// Iteration follows Core list order (manifest + file order), which CoreSerializer.Load fixes
// deterministically — so two loads project byte-identical defs (tests/ContentTest guards this).
public static class FactionsContentProjection
{
    // The world config is loaded separately (WorldLoader, content/core/world.yaml — not part of
    // the bundle manifest) and carried through onto the ContentSet unchanged.
    public static ContentSet Project(Factions.Core core, WorldConfig world)
    {
        var projectileById = core.Projectiles.ToDictionary(p => p.Id);
        var missileById = core.Missiles.ToDictionary(m => m.Id);
        var mineById = core.Mines.ToDictionary(m => m.Id);
        var chaffById = core.Chaffs.ToDictionary(c => c.Id);
        var probeById = core.Probes.ToDictionary(p => p.Id);
        // expendable id -> stable cargo id, for a hull's default-cargo (authored by expendable id).
        var cargoIdByExpendable = core.AllExpendables()
            .Where(e => e.CargoId is not null)
            .ToDictionary(e => e.Id, e => e.CargoId!.Value);
        // part id -> part, for the equipment rules (allowed closure + default). CoreValidator already
        // proved ids are unique across every part collection.
        var partById = core.AllParts().ToDictionary(p => p.Id, StringComparer.Ordinal);

        // Stage-4 tech paths: the authored Core.Techs LIST ORDER fixes the u16 wire index of every
        // tech (deterministic — CoreSerializer.Load fixes manifest+file order). Built first so the
        // weapon/development/station projections below can resolve their tech-ref lists onto indices.
        var techIdx = new Dictionary<string, ushort>();
        for (int i = 0; i < core.Techs.Count; i++)
            techIdx[core.Techs[i].Id] = (ushort)i;
        var techs = core
            .Techs.Select(t => new TechDef
            {
                Id = t.Id,
                Name = t.Name,
                Description = t.Description ?? "",
            })
            .ToList();
        var developments = core.Developments.Select(d => ProjectDevelopment(d, techIdx)).ToList();
        // Station upgrades (v39): resolve a station's `successor-station-id` to the successor tier's
        // base-type-id. Built from the runtime-base subset (a successor must itself be a runtime base).
        var baseTypeByStationId = core
            .Stations.Where(s => s.BaseTypeId is not null)
            .ToDictionary(s => s.Id, s => (short)s.BaseTypeId!.Value, StringComparer.Ordinal);
        short SuccessorBaseType(string? succId) =>
            !string.IsNullOrEmpty(succId) && baseTypeByStationId.TryGetValue(succId, out var t) ? t : (short)-1;
        // Station CATALOG = every authored station, runtime AND catalog-only (Build-tab placeholders).
        var stationCatalog = core
            .Stations.Select(s => ProjectStationCatalog(s, techIdx, SuccessorBaseType(s.SuccessorStationId)))
            .ToList();

        var combat = new CombatIds(core);
        string rockDefense = world.Combat.RockDefenseType;
        if (core.DefenseTypes.Count > 0 && rockDefense.Length > 0 && !core.DefenseTypes.Exists(t => t.Id == rockDefense))
            throw new InvalidDataException(
                $"world.yaml combat.rock-defense-type '{rockDefense}' is no defense-type of damage.yaml."
            );

        // Weapon-ids that are MISSILE RACKS (a launcher whose expendable is a missile), for the
        // hardpoint mount-type resolution: an un-authored `mount:` derives from the bound weapon
        // (rack -> missile mount, anything else bound -> gun mount, empty -> any).
        var missileExpendableIds = new HashSet<string>(core.Missiles.Select(m => m.Id), StringComparer.Ordinal);
        var rackWeaponIds = new HashSet<uint>(
            core.Launchers.Where(l =>
                    l.WeaponId is not null
                    && !string.IsNullOrEmpty(l.ExpendableId)
                    && missileExpendableIds.Contains(l.ExpendableId)
                )
                .Select(l => l.WeaponId!.Value)
        );

        // Equipment catalog (equipment PR): every shield, afterburner and cloak, in AllEquipment()
        // order (shields → afterburners → cloaks, each in list order). The list index IS the
        // EquipmentId every allowed/default/successor reference carries.
        var equipmentParts = core.AllEquipment().ToList();
        var equipIdByPartId = new Dictionary<string, ushort>(StringComparer.Ordinal);
        for (int i = 0; i < equipmentParts.Count; i++)
            equipIdByPartId[equipmentParts[i].Id] = (ushort)i;
        var equipment = equipmentParts
            .Select((p, i) => ProjectEquipment(p, (ushort)i, techIdx, equipIdByPartId, combat))
            .ToList();

        var classIdByHull = core
            .Hulls.Where(h => h.ClassId is not null)
            .ToDictionary(h => h.Id, h => h.ClassId!.Value, StringComparer.Ordinal);
        var ships = core
            .Hulls.Where(h => h.ClassId is not null)
            .Select(h =>
                ProjectShip(
                    h,
                    cargoIdByExpendable,
                    techIdx,
                    rackWeaponIds,
                    world.Turret.DefaultSlewDeg,
                    partById,
                    equipIdByPartId,
                    combat,
                    classIdByHull
                )
            )
            .ToList();

        // Weapon-tier succession: a weapon's/launcher's SuccessorPartId names the next-tier part by
        // PART id; resolve it to the wire WeaponId so ProjectWeapon/ProjectLauncher can stamp
        // WeaponDef.SucceededByWeaponId (a saved tier-1 gun or rack migrates to tier-2 once its
        // obsoleting tech is owned).
        var weaponIdByPartId = core
            .Weapons.Where(w => w.WeaponId is not null)
            .ToDictionary(w => w.Id, w => w.WeaponId!.Value);
        foreach (var l in core.Launchers)
            if (l.WeaponId is not null)
                weaponIdByPartId[l.Id] = l.WeaponId.Value;

        // Runtime weapons = guns (Weapon, with a weapon id) followed by missile launchers (Launcher,
        // with a weapon id), each in Core list order — deterministic (the shared ContentValidator
        // catches a duplicate weapon id shared between the two).
        var weapons = core
            .Weapons.Where(w => w.WeaponId is not null)
            .Select(w => ProjectWeapon(w, projectileById, techIdx, weaponIdByPartId, combat))
            .Concat(
                core.Launchers.Where(l => l.WeaponId is not null)
                    .Select(l =>
                        ProjectLauncher(
                            l,
                            missileById,
                            mineById,
                            chaffById,
                            probeById,
                            projectileById,
                            techIdx,
                            weaponIdByPartId,
                            world.Ripcord,
                            combat
                        )
                    )
            )
            .ToList();

        var bases = core
            .Stations.Where(s => s.BaseTypeId is not null)
            .Select(s =>
                ProjectBase(
                    s,
                    SuccessorBaseType(s.SuccessorStationId),
                    rackWeaponIds,
                    world.Turret.DefaultSlewDeg,
                    world.Ripcord,
                    combat
                )
            )
            .ToList();

        // AllExpendables() iterates Missiles→Mines→Chaffs→Probes→Fuels→AmmoPacks in list order —
        // deterministic.
        var cargoItems = core.AllExpendables().Where(e => e.CargoId is not null).Select(ProjectCargoItem).ToList();

        var start = ProjectFactionStart(core);

        return new ContentSet(
            ships,
            weapons,
            bases,
            cargoItems,
            world,
            start,
            core,
            techs,
            developments,
            stationCatalog,
            techIdx,
            equipment,
            core.Drones.Select(d => ProjectDrone(d, core, techIdx)).ToList(),
            core.DefenseTypes.Select(t => ProjectDefenseType(t, core)).ToList()
        );
    }

    private static DefenseTypeDef ProjectDefenseType(Factions.DefenseType t, Factions.Core core) =>
        new()
        {
            Name = t.Name,
            Targets = t.Targets,
            Group = t.Group ?? "",
            Shield =
                core.Shields.Exists(s => s.DefenseType == t.Id) || core.Stations.Exists(s => s.DefenseTypeShield == t.Id),
            Station = core.Stations.Exists(s => s.DefenseTypeArmor == t.Id || s.DefenseTypeShield == t.Id),
        };

    private static DroneDef ProjectDrone(
        Factions.Drone d,
        Factions.Core core,
        IReadOnlyDictionary<string, ushort> techIdx
    ) =>
        new()
        {
            Id = d.Id,
            Name = d.Name,
            Description = d.Description ?? "",
            Product = d.Pilot switch
            {
                Factions.PilotKind.Layer => BuildProduct.Layer,
                Factions.PilotKind.Carrier => BuildProduct.Carrier,
                _ => throw new InvalidDataException(
                    $"drone '{d.Id}': the server runs no '{d.Pilot}' pilot from drones.yaml"
                ),
            },
            ClassId = core.Hulls.First(h => h.Id == d.HullId).ClassId
                ?? throw new InvalidDataException($"drone '{d.Id}' flies hull '{d.HullId}', which has no class-id"),
            Price = d.Price,
            BuildTimeSeconds = d.BuildTimeSeconds,
            WeaponId = core.Launchers.FirstOrDefault(l =>
                l.WeaponId is not null && l.ExpendableId == d.DeployedExpendableId
            )?.WeaponId
                ?? HardpointDef.NoWeapon,
            RequiredTechIdx = TechIdxArray(d.RequiredTechs, techIdx),
            ObsoletedByTechIdx = TechIdxArray(d.ObsoletedByTechs, techIdx),
            RequiredCaps = CapArray(d.RequiredCapabilities),
        };

    // The authored names the combat rules go by, turned into what the runtime defs carry: defense types into
    // indices, damage types into whole rows of the damage table, mount families into bits. An unset name is
    // plain (no scaling, no family). CoreValidator already proved every name resolves.
    private sealed class CombatIds(Factions.Core core)
    {
        private readonly List<string> _families = core.MountFamilies();
        private readonly Dictionary<string, float[]> _rows = core.DamageTypes.ToDictionary(
            d => d.Id,
            d => core.DefenseTypes.Select(t => (float)d.Versus.GetValueOrDefault(t.Id, 1.0)).ToArray(),
            StringComparer.Ordinal
        );

        // The gun half of a WeaponDef: what a shot of this projectile does and how it flies.
        public void Arm(WeaponDef def, Factions.Projectile proj)
        {
            def.Damage = (float)proj.Power;
            def.ProjectileSpeed = (float)proj.Speed;
            def.ProjectileRadius = (float)proj.Width;
            def.IgnoreShipVelocity = proj.IgnoreShipVelocity;
            def.BlastPower = (float)proj.BlastPower;
            def.BlastRadius = (float)proj.BlastRadius;
            def.Look = ProjectBoltLook(proj.Bolt ?? new Factions.BoltLook());
            def.DamageVs = DamageVs(proj.DamageType);
        }

        public byte Defense(string? id) =>
            string.IsNullOrEmpty(id) ? WeaponRules.PlainDefense : (byte)core.DefenseTypes.FindIndex(t => t.Id == id);

        public float[] DamageVs(string? damageType) =>
            string.IsNullOrEmpty(damageType) ? Array.Empty<float>() : _rows[damageType];

        public uint Family(string? name) => string.IsNullOrEmpty(name) ? 0u : 1u << _families.IndexOf(name);

        public uint Mask(List<string> accepts) => accepts.Aggregate(0u, (mask, name) => mask | Family(name));
    }

    // ---- Tech-path catalog projection (Stage 4) --------------------------------------------

    // A TechSet/CapabilitySet is a HashSet (unordered) — SORT the projected index/byte arrays so
    // two loads of the same bundle project byte-identical defs (ContentTest determinism guard).
    private static ushort[] TechIdxArray(
        Allegiance.Factions.Model.TechSet set,
        IReadOnlyDictionary<string, ushort> techIdx
    ) => set.Select(id => techIdx[id]).OrderBy(x => x).ToArray();

    private static byte[] CapArray(Factions.CapabilitySet set) => set.Select(c => (byte)c).OrderBy(b => b).ToArray();

    // v41 team-wide stat multipliers: an AttributeModifiers map (GameAttribute -> double) projected to a
    // wire-stable AttrMod[] SORTED by the attribute byte (ContentTest determinism guard — the map has no
    // stable iteration order). The multiplier is carried as f32.
    private static StellarAllegiance.Shared.AttrMod[] AttrArray(Factions.AttributeModifiers mods) =>
        mods.Select(kv => new StellarAllegiance.Shared.AttrMod((byte)kv.Key, (float)kv.Value))
            .OrderBy(m => m.Attr)
            .ToArray();

    private static DevelopmentDef ProjectDevelopment(Factions.Development d, IReadOnlyDictionary<string, ushort> techIdx) =>
        new()
        {
            Id = d.Id,
            Name = d.Name,
            Description = d.Description ?? "",
            Group = d.Group ?? "",
            Price = d.Price,
            BuildTimeSeconds = d.BuildTimeSeconds,
            TechOnly = d.TechOnly,
            RequiredTechIdx = TechIdxArray(d.RequiredTechs, techIdx),
            GrantedTechIdx = TechIdxArray(d.GrantedTechs, techIdx),
            ObsoletedByTechIdx = TechIdxArray(d.ObsoletedByTechs, techIdx),
            RequiredCaps = CapArray(d.RequiredCapabilities),
            GrantedCaps = CapArray(d.GrantedCapabilities),
            // Station upgrade (v39): which matching bases physically upgrade (0 all / 1 single).
            UpgradeScope = (byte)d.UpgradeScope,
            // v41 team-wide stat multipliers (sorted by attr byte). Empty for the slice's tech-only devs.
            Attributes = AttrArray(d.Attributes),
        };

    private static StationCatalogDef ProjectStationCatalog(
        Factions.Station s,
        IReadOnlyDictionary<string, ushort> techIdx,
        short successorBaseTypeId
    ) =>
        new()
        {
            Id = s.Id,
            Name = s.Name,
            Description = s.Description ?? "",
            Price = s.Price,
            BuildTimeSeconds = s.BuildTimeSeconds,
            StationClass = (byte)s.Class,
            BaseTypeId = s.BaseTypeId is byte b ? (short)b : (short)-1,
            // Authored 0/omitted resolves to the default single slot (same rule as BaseDef below).
            ResearchSlots = (byte)Math.Clamp(s.ResearchSlots <= 0 ? 1 : s.ResearchSlots, 1, 255),
            BuildRockClass = ParseRockClass(s.BuildOnRockClass),
            // Authored 0/omitted resolves to the stock 5 s align dwell (omit-when-default authoring).
            AlignTimeSeconds = s.AlignTimeSeconds <= 0 ? 5 : s.AlignTimeSeconds,
            RequiredTechIdx = TechIdxArray(s.RequiredTechs, techIdx),
            GrantedTechIdx = TechIdxArray(s.GrantedTechs, techIdx),
            ObsoletedByTechIdx = TechIdxArray(s.ObsoletedByTechs, techIdx),
            RequiredCaps = CapArray(s.RequiredCapabilities),
            GrantedCaps = CapArray(s.GrantedCapabilities),
            SuccessorBaseTypeId = successorBaseTypeId, // v39: the base-type this station upgrades into (-1 = none)
        };

    // Stage-2: the single stock faction's per-match starting state (credits/income + tech/capability
    // seed). Money is authored as a double but carried as whole-credit int (the wire type in P4); the
    // tech/capability sets are cloned so the per-team OWNED copies stay isolated from this snapshot.
    private static FactionStart ProjectFactionStart(Factions.Core core)
    {
        var f = core.Factions.Single();
        return new FactionStart(
            startingCredits: (int)f.BonusMoney,
            incomePerPaycheck: (int)f.IncomeMoney,
            pay: f.Pay,
            baseTechs: f.BaseTechs.Clone(),
            baseCapabilities: f.BaseCapabilities.Clone(),
            lifepodHullId: f.LifepodHullId,
            initialStationId: f.InitialStationId,
            factionName: f.Name,
            baseAttributes: AttrArray(f.BaseAttributes)
        );
    }

    // One equipment part → its runtime EquipmentDef. Only the block for the part's slot is filled;
    // the slot byte is the part's position in EquipmentResolver.Slots (0 shield, 1 afterburner, 2
    // cloak). Succession resolves like SucceededByWeaponId: an absent/unresolvable successor stays
    // NoEquipment (a top tier never migrates).
    private static EquipmentDef ProjectEquipment(
        Factions.Part p,
        ushort equipmentId,
        IReadOnlyDictionary<string, ushort> techIdx,
        IReadOnlyDictionary<string, ushort> equipIdByPartId,
        CombatIds combat
    )
    {
        var def = new EquipmentDef
        {
            EquipmentId = equipmentId,
            Name = p.Name,
            Description = p.Description ?? "",
            ModelName = p.ModelName ?? "",
            Mass = (float)p.Mass,
            RequiredTechIdx = TechIdxArray(p.RequiredTechs, techIdx),
            ObsoletedByTechIdx = TechIdxArray(p.ObsoletedByTechs, techIdx),
            SucceededById =
                p.SuccessorPartId is { } sid && equipIdByPartId.TryGetValue(sid, out ushort sEq)
                    ? sEq
                    : EquipmentDef.NoEquipment,
            // Radar signature the part adds to the ship's (server-only).
            Signature = (float)p.Signature,
        };
        switch (p)
        {
            case Factions.Shield shield:
                def.Slot = EquipmentDef.SlotShield;
                def.MaxStrength = (float)shield.MaxStrength;
                def.RegenRate = (float)shield.RegenRate;
                def.RechargeDelaySec = (float)shield.RechargeDelay;
                def.DefenseType = combat.Defense(shield.DefenseType);
                break;
            case Factions.Afterburner booster:
                def.Slot = EquipmentDef.SlotAfterburner;
                def.AbThrust = (float)booster.MaxThrust; // a force: IGC maxThrust × 1.2, the hull mass scale
                def.AbOnRate = (float)booster.OnRate;
                def.AbOffRate = (float)booster.OffRate;
                def.FuelDrain = (float)booster.FuelConsumption; // fuel/s while engaged
                def.InteriorSound = booster.InteriorSound ?? "";
                def.ExteriorSound = booster.ExteriorSound ?? "";
                break;
            case Factions.Cloak cloak:
                def.Slot = EquipmentDef.SlotCloak;
                def.EnergyDrain = (float)cloak.EnergyConsumption;
                def.MaxCloaking = (float)cloak.MaxCloaking;
                def.OnRate = (float)cloak.OnRate;
                def.OffRate = (float)cloak.OffRate;
                break;
            default:
                throw new InvalidDataException($"part '{p.Id}' is not equipment (shield/afterburner/cloak)");
        }
        return def;
    }

    private static ShipClassDef ProjectShip(
        Factions.Hull h,
        IReadOnlyDictionary<string, uint> cargoIdByExpendable,
        IReadOnlyDictionary<string, ushort> techIdx,
        IReadOnlySet<uint> rackWeaponIds,
        double defaultSlewDeg,
        IReadOnlyDictionary<string, Factions.Part> partById,
        IReadOnlyDictionary<string, ushort> equipIdByPartId,
        CombatIds combat,
        IReadOnlyDictionary<string, byte> classIdByHull
    )
    {
        // Equipment slots (equipment PR). Allowed = every slot's closure (listed parts + their
        // successor chains) as sorted ids; default = EquipmentResolver.StaticDefault per slot (the
        // first preferred part the slot allows whose tech/capability gates the hull already
        // carries — never a research-locked freebie). A hull with no equipment slot at all streams
        // an empty DefaultEquipment.
        ushort[] allowedEquipment = EquipmentResolver
            .Slots.SelectMany(slot => EquipmentResolver.AllowedClosure(h, slot, partById))
            .Select(p => equipIdByPartId[p.Id])
            .Distinct()
            .OrderBy(id => id)
            .ToArray();
        ushort[] defaultEquipment =
            allowedEquipment.Length == 0
                ? System.Array.Empty<ushort>()
                : EquipmentResolver
                    .Slots.Select(slot =>
                        EquipmentResolver.StaticDefault(h, slot, partById) is { } part
                            ? equipIdByPartId[part.Id]
                            : EquipmentDef.NoEquipment
                    )
                    .ToArray();

        return new()
        {
            ClassId = h.ClassId!.Value,
            Name = h.Name,
            // Hangar presentation flavor (blurb reuses the Buildable.Description base field).
            Glyph = h.Glyph ?? "",
            Role = h.Role ?? "",
            Description = h.Description ?? "",
            ModelName = h.ModelName ?? "",
            ModelLength = (float)h.ModelLength,
            Paint = h.Paint ?? "",
            TurretModel = h.TurretModel ?? "",
            ModelPose = h.ModelPose ?? "",
            MagazineCapacity = (float)h.MagazineCapacity,
            SpareRacks = (byte)h.SpareRacks,
            AcceptMask = combat.Mask(h.Accepts),
            SuccessorClassId =
                h.SuccessorHullId is { } next && classIdByHull.TryGetValue(next, out byte nc) ? nc : (short)-1,
            RipcordMult = RipcordMult(!h.Abilities.Contains(Factions.HullAbility.NoRipcord), h.RipcordMultiplier, 1f),
            RipcordCost = (float)h.RipcordCost,
            DefenseType = combat.Defense(h.DefenseType),
            Roles = (byte)(
                (h.Abilities.Contains(Factions.HullAbility.IsFighter) ? HullRoles.Fighter : 0)
                | (h.Abilities.Contains(Factions.HullAbility.ThreatToStation) ? HullRoles.ThreatToStation : 0)
                | (h.Abilities.Contains(Factions.HullAbility.IsCarrier) ? HullRoles.Carrier : 0)
                | (h.Abilities.Contains(Factions.HullAbility.CanLandOnCarrier) ? HullRoles.LandsOnCarrier : 0)
                | (h.Abilities.Contains(Factions.HullAbility.IsRipcordTarget) ? HullRoles.RipcordTarget : 0)
                | (h.Abilities.Contains(Factions.HullAbility.IsLightRipcordTarget) ? HullRoles.LightRipcordTarget : 0)
                | (h.Abilities.Contains(Factions.HullAbility.CanLightRipcord) ? HullRoles.LightRipcord : 0)
                | (h.Abilities.Contains(Factions.HullAbility.CanCapture) ? HullRoles.Capture : 0)
            ),
            // Derived (lossless) from Core hull fields.
            Mass = (float)h.Mass,
            MaxSpeed = (float)h.Speed,
            Accel = (float)h.Thrust,
            RateYawDeg = (float)h.MaxTurnRates.Yaw,
            RatePitchDeg = (float)h.MaxTurnRates.Pitch,
            RateRollDeg = (float)h.MaxTurnRates.Roll,
            SideMult = (float)h.StrafeThrustMultiplier,
            BackMult = (float)h.ReverseThrustMultiplier,
            MaxHull = (float)h.ArmorHitPoints,
            ScannerRange = (float)h.ScannerRange,
            // RadarSignature resolves an authored 0/omitted to 1.0 so the wire never carries a
            // signature of 0 (which would make the hull undetectable at any range).
            RadarSignature = Sig(h.RadarSignature),
            // The HULL's own additive signature bias only (stock: 0). Equipment is chosen per ship,
            // so each equipped part's EquipmentDef.Signature is added by the server per ship.
            SignatureBias = (float)h.Signature,
            Ecm = h.Ecm > 0 ? (float)h.Ecm : 1f,
            // Stage-2 economy: build cost from the buildable's authored price (whole credits).
            Cost = h.Price,
            PayloadCapacity = (float)h.PayloadCapacity,
            CargoCapacity = h.CargoCapacity,
            // Mining ore hold (0 = not a miner). Behavior-inert until the miner sim/wire WPs land.
            OreCapacity = (float)h.OreCapacity,
            // Miner production delay (seconds from order to launch; 0 = instant). Consumed by TryBuyMiner.
            OrderTimeSeconds = h.OrderTimeSeconds,
            // v37 base building: a constructor drone chassis (HullAbility.IsBuilder). Server-only marker
            // (not streamed — the client identifies a constructor by ShipFlagConstructor on the wire).
            IsConstructor = h.Abilities.Contains(Factions.HullAbility.IsBuilder),
            // Explicit runtime extend-fields (no clean Core source).
            DriftYawDeg = (float)h.DriftYawDeg,
            DriftPitchDeg = (float)h.DriftPitchDeg,
            // The hull's tank + in-flight regen (both hull stats; the equipped booster part's
            // AbThrust / on-off rates / FuelDrain come in per ship via ShipStats.FromDef(hull, part)).
            MaxFuel = (float)h.MaxFuel,
            AbFuelRecharge = (float)h.AbFuelRecharge,
            Hardpoints = h
                .Hardpoints.Select(hp =>
                    ProjectHardpoint(hp, rackWeaponIds, defaultSlewDeg, combat.Mask(hp.Accepts ?? h.Accepts))
                )
                .ToList(),
            FactionId = 0, // reserved (per-team content); Stage-1 is a single stock bundle
            // Default consumable hold: authored by expendable id, projected to (cargo-id, count) in
            // authored list order (deterministic). CoreValidator already proved each id resolves.
            DefaultCargo = h
                .DefaultCargo.Where(c => cargoIdByExpendable.ContainsKey(c.Item))
                .Select(c => new CargoLoadDef { CargoId = cargoIdByExpendable[c.Item], Count = (byte)c.Count })
                .ToList(),
            // Tech-tree UI surfacing (v43): the hull's own required-techs, streamed so the hangar's
            // locked hull card + the Research UNLOCKS list can NAME the gate. Server gating stays in
            // BuildableResolver; this is display-only.
            RequiredTechIdx = TechIdxArray(h.RequiredTechs, techIdx),
            // Station-class launch/dock restriction (2026-07-21): authored launch-station-classes
            // list -> one bit per StationClassId; 0 = unrestricted.
            LaunchClassMask = LaunchMask(h.LaunchStationClasses),
            // Energy + ammo pools (equipment PR): IGC values, untranslated. The team MaxEnergy
            // attribute scales the energy pool at runtime; ammo rides the wire as a u16.
            MaxEnergy = (float)h.MaxEnergy,
            EnergyRecharge = (float)h.EnergyRechargeRate,
            MaxAmmo = (ushort)Math.Clamp(h.MaxAmmo, 0, ushort.MaxValue),
            AllowedEquipment = allowedEquipment,
            DefaultEquipment = defaultEquipment,
        };
    }

    private static ushort LaunchMask(List<Factions.StationClass> classes)
    {
        ushort m = 0;
        foreach (var c in classes)
            m |= (ushort)(1 << ((int)c & 15)); // enum is 0..7 today; &15 guards the shift width
        return m;
    }

    private static WeaponDef ProjectWeapon(
        Factions.Weapon w,
        IReadOnlyDictionary<string, Factions.Projectile> projectileById,
        IReadOnlyDictionary<string, ushort> techIdx,
        IReadOnlyDictionary<string, uint> weaponIdByPartId,
        CombatIds combat
    )
    {
        // damage/speed/radius derive from the referenced projectile; spread from the weapon's
        // dispersion; the tick-domain ballistics are explicit extend-fields. A runtime weapon must
        // name a projectile (CoreValidator already proves the ref resolves when present).
        if (string.IsNullOrEmpty(w.ProjectileId) || !projectileById.TryGetValue(w.ProjectileId, out var proj))
            throw new InvalidDataException($"weapon '{w.Id}' (weapon-id {w.WeaponId}) has no resolvable projectile-id");

        var def = new WeaponDef
        {
            WeaponId = w.WeaponId!.Value,
            Name = w.Name,
            SpreadRad = (float)w.Dispersion,
            Mass = (float)w.Mass,
            Signature = (float)w.Signature,
            FireIntervalTicks = w.FireIntervalTicks,
            ProjectileLifeTicks = w.ProjectileLifeTicks,
            Kind = (WeaponKind)(byte)w.Kind,
            CanDamageBase = w.CanDamageBase,
            IsHealing = w.IsHealing,
            ShieldMult = (float)(w.ShieldDamageMultiplier ?? 1.0),
            // The Allegiance part model a DROPPED gun is drawn as (assets/parts/<name>.glb). Guns
            // have no in-flight mesh of their own — this is purely the salvage item's look.
            ModelName = w.ModelName ?? "",
            // Stage-4 tech paths: the hangar arsenal's lock state (indices into the tech catalog).
            RequiredTechIdx = TechIdxArray(w.RequiredTechs, techIdx),
            // Weapon-tier succession (v43): the techs that retire this tier (hangar hides it once
            // owned) + the next-tier weapon a loadout migrates to. An unresolvable/absent successor
            // stays NoWeapon (uint.MaxValue) so a top-tier gun never migrates.
            ObsoletedByTechIdx = TechIdxArray(w.ObsoletedByTechs, techIdx),
            SucceededByWeaponId =
                w.SuccessorPartId is { } sid && weaponIdByPartId.TryGetValue(sid, out uint swid) ? swid : uint.MaxValue,
            // Per-shot resource costs (equipment PR): drawn from the ship's energy pool / magazine.
            // Launchers keep 0 — racks and dispensers feed from their magazine and the hold.
            EnergyPerShot = (float)w.EnergyPerShot,
            AmmoPerShot = (ushort)Math.Clamp(w.AmmoPerShot, 0, ushort.MaxValue),
            BeamRange = (float)w.BeamRange,
            BeamFullRange = (float)w.BeamFullRange,
            FamilyBit = combat.Family(w.MountFamily),
            FireSound = w.FireSound ?? "",
            SpinUpSound = w.SpinUpSound ?? "",
        };
        combat.Arm(def, proj);
        return def;
    }

    private static BoltLookDef ProjectBoltLook(Factions.BoltLook look) =>
        new()
        {
            Shape = (BoltShape)(byte)look.Shape,
            Radius = (float)look.Radius,
            Length = (float)look.Length,
            Color = ParseColor(look.Color),
            CoreColor = ParseColor(look.CoreColor),
            Glow = (float)look.Glow,
            Halo = (float)look.Halo,
            Opacity = (float)look.Opacity,
            Spin = (float)look.Spin,
            Count = (byte)look.Count,
            Thickness = (float)look.Thickness,
            AfterImage = (float)look.AfterImage,
        };

    // A launcher carrying a weapon id projects to a missile-kind WeaponDef: the ballistics come from
    // its referenced Missile expendable, the magazine/cadence/mass from the launcher. Seconds→ticks
    // rounds identically every load (same double math) so projection stays deterministic. CoreValidator
    // already proved the expendable resolves to a Missile with sane stats.
    // A launcher carrying a weapon id projects to a runtime WeaponDef whose KIND is dispatched off
    // the referenced expendable: a Missile → guided-missile launcher, a Mine → proximity-mine
    // dispenser, a Chaff → sensor-decoy dispenser, a Probe → deployable vision-sphere dispenser.
    // CoreValidator already proved the expendable resolves, so an unresolved id here is a
    // projection invariant.
    private static WeaponDef ProjectLauncher(
        Factions.Launcher l,
        IReadOnlyDictionary<string, Factions.Missile> missileById,
        IReadOnlyDictionary<string, Factions.Mine> mineById,
        IReadOnlyDictionary<string, Factions.Chaff> chaffById,
        IReadOnlyDictionary<string, Factions.Probe> probeById,
        IReadOnlyDictionary<string, Factions.Projectile> projectileById,
        IReadOnlyDictionary<string, ushort> techIdx,
        IReadOnlyDictionary<string, uint> weaponIdByPartId,
        WorldRipcordTuning ripcord,
        CombatIds combat
    )
    {
        // Stage-4 tech paths: launcher lock state, same rule as guns (indices into the tech catalog).
        ushort[] reqTechs = TechIdxArray(l.RequiredTechs, techIdx);
        // Launcher-tier succession, same rule as guns: obsoleting techs hide the tier, the successor
        // is what a mounted rack (or a spawn's dispenser resolution) migrates to.
        ushort[] obsTechs = TechIdxArray(l.ObsoletedByTechs, techIdx);
        uint succWid =
            l.SuccessorPartId is { } sid && weaponIdByPartId.TryGetValue(sid, out uint swid) ? swid : uint.MaxValue;

        // Launcher-common prefix, shared by every expendable kind below: the launcher's own id/name/
        // tech-gate/succession, plus the mass/cadence/magazine it mounts with (deploy/eject/fire
        // cadence is authored the same way regardless of expendable kind).
        WeaponDef Common() =>
            new()
            {
                WeaponId = l.WeaponId!.Value,
                Name = l.Name,
                RequiredTechIdx = reqTechs,
                ObsoletedByTechIdx = obsTechs,
                SucceededByWeaponId = succWid,
                Mass = (float)l.Mass,
                Signature = (float)l.Signature,
                FireIntervalTicks = l.FireIntervalTicks,
                MagazineSize = (byte)l.Amount,
                FamilyBit = combat.Family(l.MountFamily),
            };

        if (!string.IsNullOrEmpty(l.ExpendableId) && missileById.TryGetValue(l.ExpendableId, out var m))
        {
            var def = Common();
            def.Kind = WeaponKind.Missile;
            def.ReloadTicks = LoadTicks(m.LoadTime); // rack: time to load the next round from the hold
            def.RoundMass = (float)m.Mass;
            def.RoundSize = (float)m.Size;
            def.RoundPrice = m.Price;
            // Ballistics reused from the referenced missile.
            def.Damage = (float)m.Power;
            def.ProjectileSpeed = (float)m.InitialSpeed;
            def.ProjectileLifeTicks = (uint)Math.Round(m.Lifespan * FlightModel.TickRate);
            def.ProjectileRadius = (float)m.Width; // proximity-fuse swept-sphere margin
            def.LaunchCount = (byte)Math.Max(1, l.LaunchCount);
            def.SpreadRad = (float)m.Dispersion; // how far off the nose they leave
            def.HitPoints = (float)m.HitPoints;
            def.HitRadius = (float)m.HitRadius;
            def.DefenseType = combat.Defense(m.DefenseType);
            def.CanDamageBase = m.CanDamageBase;
            // Missile-kind extension fields.
            def.LockTime = (float)m.LockTime;
            def.LockAngleRad = (float)m.LockAngle;
            def.MaxLock = (float)m.MaxLock;
            // One number in Allegiance: what it can fly is what it can lock.
            def.LockRange = (float)(m.InitialSpeed * m.Lifespan + 0.5 * m.Acceleration * m.Lifespan * m.Lifespan);
            def.MissileReadyTime = (float)m.ReadyTime;
            def.MissileAccel = (float)m.Acceleration;
            def.MissileTurnRateRad = (float)(m.TurnRate * Math.PI / 180.0);
            def.BlastPower = (float)m.BlastPower;
            def.BlastRadius = (float)m.BlastRadius;
            def.ChaffResistance = (float)m.ChaffResistance; // authored-but-previously-dropped; now projected
            def.ShieldMult = (float)(l.ShieldDamageMultiplier ?? 1.0);
            def.ModelName = m.ModelName ?? "";
            def.ModelSize = (float)m.ModelSize;
            def.GateFuseTicks = (uint)Math.Round(m.FuseDelay * FlightModel.TickRate); // CoreValidator: gate bombs only
            def.GateFarOnly = m.Abilities.Contains(Factions.ExpendableAbility.WarpBombSingle);
            def.TrailLifetime = (float)m.TrailLifetime;
            def.TrailScale = (float)m.TrailScale;
            def.TrailColor = ParseColor(m.TrailColor);
            def.DamageVs = combat.DamageVs(m.DamageType);
            return def;
        }

        if (!string.IsNullOrEmpty(l.ExpendableId) && mineById.TryGetValue(l.ExpendableId, out var mn))
        {
            var def = Common();
            def.Kind = WeaponKind.Mine;
            def.ReloadTicks = LoadTicks(mn.LoadTime);
            // Field/arming stats reused from the referenced mine. The field is one damage VOLUME
            // (cloud-radius sphere); there is no per-mine trigger/blast radius any more.
            def.ProjectileLifeTicks = (uint)Math.Round(mn.Lifespan * FlightModel.TickRate); // field lifespan
            def.BlastPower = (float)mn.Power; // damage-per-second at reference speed (speed-scaled)
            def.MineEndurance = (float)mn.Endurance;
            def.MineCloudRadius = (float)mn.CloudRadius; // scatter radius AND lethal sphere radius
            def.MineCloudCount = (byte)mn.CloudCount; // cosmetic mesh count
            def.MineArmTicks = (uint)Math.Round(mn.ArmDelay * FlightModel.TickRate);
            // Radar signature of the deployed field; authored 0/omitted -> 1.0 (probe rule).
            def.MineSignature = Sig(mn.Signature);
            def.CargoId = mn.CargoId ?? 0;
            def.ShieldMult = (float)(l.ShieldDamageMultiplier ?? 1.0);
            def.ModelName = mn.ModelName ?? "";
            def.DamageVs = combat.DamageVs(mn.DamageType);
            return def;
        }

        if (!string.IsNullOrEmpty(l.ExpendableId) && chaffById.TryGetValue(l.ExpendableId, out var ch))
        {
            var def = Common();
            def.Kind = WeaponKind.Chaff;
            def.ReloadTicks = LoadTicks(ch.LoadTime);
            def.ProjectileLifeTicks = (uint)Math.Round(ch.Lifespan * FlightModel.TickRate); // puff lifespan
            def.ChaffStrength = (float)ch.ChaffStrength;
            def.CargoId = ch.CargoId ?? 0;
            def.ModelName = ch.ModelName ?? "";
            return def;
        }

        if (!string.IsNullOrEmpty(l.ExpendableId) && probeById.TryGetValue(l.ExpendableId, out var pr))
        {
            var def = Common();
            def.Kind = WeaponKind.Probe;
            def.ReloadTicks = LoadTicks(pr.LoadTime);
            def.RoundPrice = pr.Price;
            def.ProbeSightRadius = (float)pr.ScannerRange;
            def.ProbeLifespanSec = (float)pr.Lifespan;
            def.CargoId = pr.CargoId ?? 0;
            def.ShieldMult = (float)(l.ShieldDamageMultiplier ?? 1.0);
            def.ModelName = pr.ModelName ?? "";
            // Probe combat/visual block. Signature resolves an authored 0/omitted to 1.0
            // (hull rule); HitPoints 0 = authored-invulnerable.
            def.HitPoints = (float)pr.HitPoints;
            def.ProbeSignature = Sig(pr.Signature);
            def.HitRadius = (float)pr.HitRadius;
            def.ModelSize = (float)pr.ModelSize;
            if (!string.IsNullOrEmpty(pr.ProjectileId) && projectileById.TryGetValue(pr.ProjectileId, out var shot))
            {
                combat.Arm(def, shot);
                def.ProjectileLifeTicks = (uint)Math.Round(shot.Lifespan * FlightModel.TickRate);
                def.SpreadRad = (float)pr.Dispersion;
                def.ProbeFireTicks = (uint)Math.Max(1, Math.Round(pr.BurstTime * FlightModel.TickRate));
                def.ProbeArmTicks = (uint)Math.Round(pr.ArmDelay * FlightModel.TickRate);
                def.ProbeAccuracy = (float)pr.Accuracy;
                def.ProbeAmmo = pr.Ammo;
                def.FireSound = pr.FireSound ?? "";
                def.ProbeTargets =
                    Flag(Factions.ExpendableAbility.ShootShips, ProbeTargets.Ships)
                    | Flag(Factions.ExpendableAbility.ShootMissiles, ProbeTargets.Missiles)
                    | Flag(Factions.ExpendableAbility.ShootStations, ProbeTargets.Bases)
                    | Flag(Factions.ExpendableAbility.ShootOnlyTarget, ProbeTargets.OnlyItsTarget);
                def.CanDamageBase = (def.ProbeTargets & ProbeTargets.Bases) != 0;
            }
            def.ProbeRipcordMult = RipcordMult(
                pr.Abilities.Contains(Factions.ExpendableAbility.Ripcord),
                pr.RipcordMultiplier,
                ripcord.ProbeMultiplier
            );
            def.ProbeRipcordEnergy = (float)pr.RipcordEnergy;
            def.ProbeRipcordRecharge = (float)pr.RipcordRecharge;
            if (def.ProbeRipcordMult > 0f)
                def.ProbeArmTicks = (uint)Math.Round(pr.RipcordTime * FlightModel.TickRate);
            def.RescuesPods = pr.Abilities.Contains(Factions.ExpendableAbility.Rescue);
            def.DefenseType = combat.Defense(pr.DefenseType);
            return def;

            ProbeTargets Flag(Factions.ExpendableAbility ability, ProbeTargets target) =>
                pr.Abilities.Contains(ability) ? target : ProbeTargets.None;
        }

        throw new InvalidDataException(
            $"launcher '{l.Id}' (weapon-id {l.WeaponId}) has no resolvable missile/mine/chaff/probe expendable-id"
        );
    }

    // Radar/mine/probe signature: an authored 0/omitted resolves to 1.0 so the wire never carries
    // a signature of 0 (which would make the thing undetectable at any range).
    private static float Sig(double v) => v <= 0 ? 1f : (float)v;

    // Authored `load-time` (seconds, core Allegiance expendable data) -> the tick domain the sim
    // gates in. Converted ONCE here, like every other seconds->ticks stat (LockTime, Lifespan,
    // ArmDelay), so the runtime gate stays integer-deterministic for PIG replay.
    private static uint LoadTicks(double seconds) => seconds <= 0 ? 0u : (uint)Math.Round(seconds * FlightModel.TickRate);

    // Authored trail or bolt tint: 8-digit RRGGBBAA verbatim, or 6-digit RRGGBB promoted to opaque (…FF).
    // CoreValidator already proved the string is 6/8-digit hex when present.
    private static uint ParseColor(string? hex)
    {
        if (string.IsNullOrEmpty(hex))
            return 0;
        uint v = Convert.ToUInt32(hex, 16);
        return hex.Length == 6 ? (v << 8) | 0xFFu : v;
    }

    private static CargoItemDef ProjectCargoItem(Factions.Expendable e) =>
        new()
        {
            CargoId = e.CargoId!.Value,
            Name = e.Name,
            Glyph = e.Glyph ?? "",
            Mass = (float)e.Mass,
            ChargesPerPack = (byte)System.Math.Max(1, e.ChargesPerPack ?? 1),
            Description = e.Description ?? "",
            FuelPerCharge = e is Factions.FuelPod f ? (float)f.FuelPerCharge : 0f,
            // Load time out of the hold. Only the launcher-less pure cargo (fuel pod, ammo pack)
            // consumes it from the CARGO def; a dispenser's identical value rides its WeaponDef.
            ReloadTicks = LoadTicks(e.LoadTime),
            // The GLB a DROPPED item of this kind is drawn as. Same split as ReloadTicks: only the
            // pure cargo (fuel pod, ammo pack) is read from here — a dispenser's item takes its mesh
            // from the dispenser WeaponDef, which already carries the deployed-mesh name.
            ModelName = e.ModelName ?? "",
            // Ammo pack (equipment PR): magazine rounds restored per charge; 0 = not an ammo item.
            AmmoPerCharge = e is Factions.AmmoPack a ? (ushort)Math.Clamp(a.AmmoPerCharge, 0, ushort.MaxValue) : (ushort)0,
        };

    // A hull's or receiver's ripcord multiplier: its own, else the default; 0 = it can't ripcord / isn't
    // a receiver.
    private static float RipcordMult(bool capable, double authored, float fallback) =>
        !capable ? 0f
        : authored > 0 ? (float)authored
        : fallback;

    private static BaseDef ProjectBase(
        Factions.Station s,
        short successorBaseTypeId,
        IReadOnlySet<uint> rackWeaponIds,
        double defaultSlewDeg,
        WorldRipcordTuning ripcord,
        CombatIds combat
    ) =>
        new()
        {
            BaseTypeId = s.BaseTypeId!.Value,
            Name = s.Name,
            Radius = (float)s.Radius,
            MaxHealth = (float)s.MaxArmor,
            ScannerRange = (float)s.ScannerRange,
            RadarSignature = Sig(s.RadarSignature),
            Hardpoints = s.Hardpoints.Select(hp => ProjectHardpoint(hp, rackWeaponIds, defaultSlewDeg)).ToList(),
            // Stage-4 research: authored 0/omitted resolves to the default single slot.
            ResearchSlots = (byte)Math.Clamp(s.ResearchSlots <= 0 ? 1 : s.ResearchSlots, 1, 255),
            // Base building (v37): the GLB, the headquarters flag, and the constructor build-target rock class.
            ModelName = s.ModelName ?? "",
            Headquarters = s.Abilities.Contains(Factions.StationAbility.Start),
            BuildRockClass = ParseRockClass(s.BuildOnRockClass),
            SuccessorBaseTypeId = successorBaseTypeId, // v39: the base-type this base upgrades into (-1 = none)
            Paint = s.Paint ?? "",
            DefenseType = combat.Defense(s.DefenseTypeArmor),
            ShieldDefenseType = combat.Defense(s.DefenseTypeShield),
            MaxShield = (float)s.MaxShield,
            HullRegen = (float)s.ArmorRegen,
            ShieldRegen = (float)s.ShieldRegen,
            Major = s.Abilities.Contains(Factions.StationAbility.Flag),
            Capturable = s.Abilities.Contains(Factions.StationAbility.Capture),
            RipcordMult = RipcordMult(
                s.Abilities.Contains(Factions.StationAbility.Ripcord),
                s.RipcordMultiplier,
                ripcord.StationMultiplier
            ),
        };

    // Parse a kebab-case RockClass name ("regolith") to its byte; 255 (unset) for null/empty/unknown.
    private static byte ParseRockClass(string? name) =>
        string.IsNullOrWhiteSpace(name) || !Enum.TryParse<RockClass>(name, ignoreCase: true, out var rc)
            ? (byte)255
            : (byte)rc;

    private static HardpointDef ProjectHardpoint(
        Factions.Hardpoint h,
        IReadOnlySet<uint> rackWeaponIds,
        double defaultSlewDeg,
        uint acceptMask = 0
    ) =>
        new()
        {
            // The library and shared enums are declared value-for-value, so a byte cast is exact.
            Kind = (HardpointKind)(byte)h.Kind,
            Index = h.Index,
            // Post-merge geometry is always populated; the ?? 0 guards a hand-built Core (tests)
            // whose hardpoints skip the merge and may leave a component null.
            OffX = (float)(h.OffX ?? 0),
            OffY = (float)(h.OffY ?? 0),
            OffZ = (float)(h.OffZ ?? 0),
            DirX = (float)(h.DirX ?? 0),
            DirY = (float)(h.DirY ?? 0),
            DirZ = (float)(h.DirZ ?? 0),
            // Null WeaponId = an authored/appended EMPTY weapon mount, or an UNAUTHORED mesh
            // HP_Turret node (a marker, not a station). Other kinds ignore it.
            WeaponId = h.WeaponId
                ?? (
                    h.Kind is Factions.RuntimeHardpointKind.Weapon or Factions.RuntimeHardpointKind.Turret
                        ? HardpointDef.NoWeapon
                        : 0u
                ),
            // Mount type: authored `mount:` wins; else derive from the bound weapon (rack ->
            // missile mount, gun -> gun mount); an UNAUTHORED empty mount (a mesh HP_Weapon node
            // hulls.yaml never bound or typed) is NonMountable — not a loadout slot, hidden in the
            // hangar. Author `mount:` to expose an empty mount. Streamed, so the hangar filters
            // with the SAME resolved value the server's ResolveLoadout enforces. A TURRET is a
            // crew-served gun station: an authored one is always a Gun mount (CoreValidator
            // refuses a rack there and refuses an authored `mount:`), an appended mesh node with
            // no YAML entry stays NonMountable — a marker, never an armed station. (Every other
            // kind carries Any as an inert placeholder — nothing reads their Mount.)
            Mount =
                h.Mount is Factions.RuntimeMountKind m ? (WeaponMountKind)(byte)m
                : h.Kind == Factions.RuntimeHardpointKind.Turret
                    ? h.WeaponId is null ? WeaponMountKind.NonMountable
                        : WeaponMountKind.Gun
                : h.Kind != Factions.RuntimeHardpointKind.Weapon ? WeaponMountKind.Any
                : h.WeaponId is not uint wid ? WeaponMountKind.NonMountable
                : rackWeaponIds.Contains(wid) ? WeaponMountKind.Missile
                : WeaponMountKind.Gun,
            // Turret slew speed (v42 slice 2): authored degrees -> radians; a station with no
            // `slew-deg` takes the world's `turret.default-slew-deg` (stock = TurretAim.DefaultSlewDeg).
            // Every other kind carries 0 (CoreValidator refuses the key there).
            TurretSlewRad =
                h.Kind == Factions.RuntimeHardpointKind.Turret
                    ? (float)((h.SlewDeg ?? defaultSlewDeg) * Math.PI / 180.0)
                    : 0f,
            TurretSize = h.Kind == Factions.RuntimeHardpointKind.Turret ? (float)(h.TurretSize ?? 1.0) : 0f,
            AcceptMask = h.Kind is Factions.RuntimeHardpointKind.Weapon or Factions.RuntimeHardpointKind.Turret
                ? acceptMask
                : 0,
        };
}
