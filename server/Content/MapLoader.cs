using StellarAllegiance.Shared;

namespace SimServer.Content;

// A named playable MAP: the sector layout (per-sector radii) plus optional map-level size/density
// overrides. Maps are STANDALONE YAML files, deliberately separate from the faction/tech-tree
// content bundle — the tech tree tunes gameplay/balance, a map defines the arena. Stock maps ship
// next to the binary (content/maps/*.yaml); operators extend the set by dropping additional map
// files into a folder pointed at by SIM_MAPS_DIR / --maps-dir (e.g. a Docker volume). Every map MUST
// declare a name; the default map is "Brimstone Gambit".
public sealed class MapDef
{
    /// <summary>Required human-facing map name (also the selection key, case-insensitive).</summary>
    public string? Name { get; set; }

    /// <summary>Optional game-mode label shown in the lobby's map picker (e.g. "Conquest"); purely descriptive, defaults to "Conquest" when omitted.</summary>
    public string? Mode { get; set; }

    /// <summary>Optional map-level override of the world's sector-scale multiplier; omitted inherits the loaded world.yaml value.</summary>
    public double? SectorScale { get; set; }

    /// <summary>Optional map-level override of the world's asteroid density; omitted inherits the loaded world.yaml value.</summary>
    public double? AsteroidDensity { get; set; }

    /// <summary>Default sector radius (× sector-scale) for any sector that omits its own radius; omitted inherits the world's sector-radius.</summary>
    public double? SectorRadius { get; set; }

    /// <summary>Map-wide default for the per-He3-rock ore-capacity band floor; any sector may override it, and omitting it inherits the world's ore-capacity-min.</summary>
    public double? OreCapacityMin { get; set; }

    /// <summary>Map-wide default for the per-He3-rock ore-capacity band ceiling; any sector may override it, and omitting it inherits the world's ore-capacity-max.</summary>
    public double? OreCapacityMax { get; set; }

    /// <summary>Gate (aleph) topology as bidirectional sector-id pairs, e.g. <c>[[0, 1], [1, 2]]</c>; omitted links sectors in a ring by id.</summary>
    public List<List<uint>>? Links { get; set; }

    /// <summary>The map's sectors, each declaring its geometry (radius, garrison, asteroids, map-pos) and environment; anything omitted falls back to one shared default.</summary>
    public List<MapSectorDef> Sectors { get; set; } = [];
}

public sealed class MapSectorDef
{
    /// <summary>This sector's numeric id, referenced by garrison and links.</summary>
    public byte Id { get; set; }

    /// <summary>Absolute radius in world units; omitted falls back to the map or world sector-radius × scale.</summary>
    public double? Radius { get; set; }

    /// <summary>Optional display name shown in the sector overview and lobby preview.</summary>
    public string? Name { get; set; }

    /// <summary>Optional team garrison (home base) in this sector; the set of garrisons across the map decides how many teams it supports.</summary>
    public GarrisonDef? Garrison { get; set; }

    /// <summary>Asteroid distribution shape: "field" (disc), "belt" (ring), or "none"; omitted defaults to "field".</summary>
    public string? Asteroids { get; set; }

    /// <summary>Optional per-sector multiplier on the world asteroid density.</summary>
    public double? AsteroidDensity { get; set; }

    /// <summary>Optional per-sector pin of the guaranteed He3 rock count (replaces the retired he3-min/he3-max/he3-fraction-mult trio; world seeding default otherwise).</summary>
    public int? He3Count { get; set; }

    /// <summary>Optional per-sector override of the count of RARE special rocks (Carbonaceous/Silicon/Uranium); 0 → none, and an authored value bypasses the home-special-chance roll. World seeding default otherwise.</summary>
    public int? SpecialCount { get; set; }

    /// <summary>Optional per-sector override of the special-class weights — which class each special rock becomes (e.g. carbonaceous 1 / silicon 0 / uranium 0 guarantees Carbonaceous here). Omitted inherits the world seeding default. Composes with special-count (count = how many, weights = which class).</summary>
    public SpecialWeightsDef? SpecialWeights { get; set; }

    /// <summary>Optional chance for each special rock class to spawn here, 0 (never) to 1 (every match). Each class rolls on its own and brings one rock, so the sector can hold none, some or all three. Replaces special-count and special-weights: a sector may not author both.</summary>
    public SpecialSpawnChanceDef? SpecialSpawnChance { get; set; }

    /// <summary>Optional per-sector multiplier on the per-He3-rock ore capacity here.</summary>
    public double? OreRichnessMult { get; set; }

    /// <summary>Optional per-sector override of the per-He3-rock ore-capacity band floor (wins over the map/world ore-capacity-min).</summary>
    public double? OreCapacityMin { get; set; }

    /// <summary>Optional per-sector override of the per-He3-rock ore-capacity band ceiling (wins over the map/world ore-capacity-max).</summary>
    public double? OreCapacityMax { get; set; }

    /// <summary>2D map-diagram position [x, y], normalized roughly -1..1, where this sector's node draws on the minimap/lobby preview; omitted auto-lays out in a ring.</summary>
    public double[]? MapPos { get; set; }

    /// <summary>Optional per-sector environment (sun, nebula, planets, dust, aleph); omitted keeps the sector's legacy default look.</summary>
    public SectorEnvDef? Environment { get; set; }
}

// A sector's `special-spawn-chance:` block.
public sealed class SpecialSpawnChanceDef
{
    /// <summary>Chance (0 to 1) of a Carbonaceous rock in this sector each match; omitted = 0.</summary>
    public double? Carbonaceous { get; set; }

    /// <summary>Chance (0 to 1) of a Silicon rock in this sector each match; omitted = 0.</summary>
    public double? Silicon { get; set; }

    /// <summary>Chance (0 to 1) of a Uranium rock in this sector each match; omitted = 0.</summary>
    public double? Uranium { get; set; }
}

// A team's garrison (home base) declaration.
public sealed class GarrisonDef
{
    /// <summary>The team id (0-based) that owns this garrison / home base.</summary>
    public int? Team { get; set; }
}

// YAML shape of a sector's `environment:` block. Kebab-case keys (YamlDotNet via ServerYaml, same
// as the rest of the map/content bundle). Doubles/arrays here are downcast to float/Vec3 in ApplyTo.
public sealed class SectorEnvDef
{
    /// <summary>Directional sunlight settings for this sector.</summary>
    public SunDef? Sun { get; set; }

    /// <summary>Background nebula backdrop settings for this sector.</summary>
    public NebulaDef? Nebula { get; set; }

    /// <summary>Planets in this sector's background, up to 4. Scenery only: nobody can reach one, and radar ignores them.</summary>
    public List<PlanetDef>? Planets { get; set; }

    /// <summary>Dust-cloud "feel" settings for this sector.</summary>
    public DustDef? Dust { get; set; }

    /// <summary>Colour of the warp gates (alephs) standing in this sector: "blue" or "brown"; omitted defaults to "blue". Visual only.</summary>
    public string? Aleph { get; set; }
}

public sealed class SunDef
{
    /// <summary>Sun direction azimuth, degrees.</summary>
    public double? Azimuth { get; set; }

    /// <summary>Sun direction elevation above the horizon, degrees.</summary>
    public double? Elevation { get; set; }

    /// <summary>Sun light color as [r, g, b].</summary>
    public double[]? Color { get; set; }

    /// <summary>Sun directional-light intensity/energy.</summary>
    public double? Energy { get; set; }

    /// <summary>Ambient/fill light energy for the sector; omitted uses the client default.</summary>
    public double? Ambient { get; set; }

    /// <summary>How much the sector's planets add to the ambient light, in their own color, 0 to 4: 1 is natural; omitted defaults to 0 (nothing). A large, bright, fully lit planet adds the most.</summary>
    public double? PlanetLight { get; set; }

    /// <summary>Multiplier on the client's bloom (glow) strength in this sector; omitted defaults to 1.</summary>
    public double? Bloom { get; set; }

    /// <summary>Strength of the sun's highlights on hulls and rocks, 0 to 1; omitted uses the client default (0.3). High values make metal glare.</summary>
    public double? Specular { get; set; }

    /// <summary>Visible sun-disc width in world units; omitted defaults to 900.</summary>
    public double? Size { get; set; }

    /// <summary>God-ray (volumetric light shaft) intensity from the sun.</summary>
    public double? GodRays { get; set; }
}

public sealed class NebulaDef
{
    /// <summary>First nebula gradient color as [r, g, b].</summary>
    public double[]? ColorA { get; set; }

    /// <summary>Second nebula gradient color as [r, g, b].</summary>
    public double[]? ColorB { get; set; }

    /// <summary>Kind of sky: "emission" (glowing cloud with dust lanes), "reflection" (thin strands around bright stars) or "dark-cloud" (black dust in front of dense starlight); omitted defaults to "emission".</summary>
    public string? Style { get; set; }

    /// <summary>Strength: how bright the gas is. Typical values are 0.04 to 0.10; 0 leaves only stars and dark dust.</summary>
    public double? Intensity { get; set; }

    /// <summary>Optional random seed for the nebula's procedural pattern; omitted derives it from the sector id.</summary>
    public uint? Seed { get; set; }

    /// <summary>Direction of the main cloud, degrees, same convention as the sun's azimuth; omit both angles to let the seed place it away from the sun.</summary>
    public double? Azimuth { get; set; }

    /// <summary>Elevation of the main cloud above the sector plane, degrees (-90 to 90).</summary>
    public double? Elevation { get; set; }

    /// <summary>Cloud size multiplier, 0.5 to 1.5; omitted defaults to 1. Has no effect on "dark-cloud", which spans the sky.</summary>
    public double? Size { get; set; }

    /// <summary>Star brightness multiplier, 0 to 3; omitted defaults to 1.</summary>
    public double? Stars { get; set; }
}

// One planet in the sky. Only `type` is required; the seed decides the rest (Planets.Settle).
public sealed class PlanetDef
{
    /// <summary>Kind of planet: "gas-giant", "rocky", "terran", "ice" or "lava".</summary>
    public string? Type { get; set; }

    /// <summary>Which look of its type: gas-giant "calm" or "stormy", rocky "cratered" or "basin", terran "temperate" or "violet", ice "pale" or "dark", lava "molten" or "embers"; omitted lets the seed decide.</summary>
    public string? Style { get; set; }

    /// <summary>Optional random seed for the surface and for everything left out here; omitted derives it from the sector id.</summary>
    public uint? Seed { get; set; }

    /// <summary>Direction azimuth, degrees, same convention as the sun's; omitted puts it well away from the sun.</summary>
    public double? Azimuth { get; set; }

    /// <summary>Elevation above the sector plane, degrees (-90 to 90).</summary>
    public double? Elevation { get; set; }

    /// <summary>How far away it is, in the same units as radius. Only the ratio shows: radius over distance may be at most 0.7. With rings, more than 0.45 puts the viewer among them.</summary>
    public double? Distance { get; set; }

    /// <summary>Its size, in the same units as distance; omitted uses about 2.6 for a gas giant and 1.1 for the others.</summary>
    public double? Radius { get; set; }

    /// <summary>Main color as [r, g, b]: most of the surface (land on "terran", the crust on "lava").</summary>
    public double[]? ColorA { get; set; }

    /// <summary>Second color as [r, g, b]: the other bands, the plains, the sea on "terran", the cracks on "ice", the glow on "lava".</summary>
    public double[]? ColorB { get; set; }

    /// <summary>Thickness of the air, 0 to 1: the haze over the surface and the glow along its edge.</summary>
    public double? Atmosphere { get; set; }

    /// <summary>Rings around it; omitted means none. Write "rings: {}" to let the seed decide their look.</summary>
    public PlanetRingsDef? Rings { get; set; }
}

public sealed class PlanetRingsDef
{
    /// <summary>How far the rings are tipped toward the viewer, degrees (-90 to 90): 0 = edge-on, 90 = face-on.</summary>
    public double? Tilt { get; set; }

    /// <summary>Ring color as [r, g, b].</summary>
    public double[]? Color { get; set; }
}

// Dust "feel" block: how dusty + what color (+ optional seed). Coverage/count/thickness/vision are
// all derived server-side RELATIVE to sector size (World.SeedDustClouds), so this reads the same in
// any-sized sector.
public sealed class DustDef
{
    /// <summary>0..1 how dusty the cloud looks (visual coverage/count/thickness).</summary>
    public double? Amount { get; set; }

    /// <summary>0..1 how heavily the dust cuts radar/vision sightlines; omitted defaults to 1.</summary>
    public double? Opacity { get; set; }

    /// <summary>How thick the dust is drawn, 0.1 to 3; omitted defaults to 1. Visual only: radar ignores it.</summary>
    public double? Density { get; set; }

    /// <summary>How brightly the dust is lit, 0 to 3; omitted defaults to 1. Visual only.</summary>
    public double? Brightness { get; set; }

    /// <summary>Dust particle color as [r, g, b].</summary>
    public double[]? Color { get; set; }

    /// <summary>Optional random seed for the dust cloud's procedural pattern.</summary>
    public uint? Seed { get; set; }
}

// Loads and resolves the set of available maps, and overlays a chosen map onto the runtime world
// config. Fail-fast like ContentLoader: a malformed or nameless map file throws at boot.
public static class MapLoader
{
    // The map loaded when no selection is given (SIM_MAP / --map absent).
    public const string DefaultMapName = "Brimstone Gambit";

    // Load every available map: stock maps from stockDir, then any extra maps from extraDir. Extra
    // maps EXTEND the set and OVERRIDE a stock map that shares their name. Keyed by name
    // (case-insensitive). Throws on a map file that fails to parse or omits its required name.
    public static Dictionary<string, MapDef> LoadAvailable(string stockDir, string? extraDir)
    {
        var maps = new Dictionary<string, MapDef>(StringComparer.OrdinalIgnoreCase);
        LoadDir(stockDir, maps);
        if (!string.IsNullOrWhiteSpace(extraDir))
            LoadDir(extraDir!, maps);
        return maps;
    }

    private static void LoadDir(string dir, Dictionary<string, MapDef> into)
    {
        if (!Directory.Exists(dir))
            return;
        // Deterministic order so a name collision within one directory resolves consistently.
        foreach (var path in Directory.EnumerateFiles(dir, "*.yaml").OrderBy(p => p, StringComparer.Ordinal))
        {
            MapDef map;
            try
            {
                map = ServerYaml.Deserialize<MapDef>(File.ReadAllText(path));
            }
            catch (Exception ex)
            {
                throw new InvalidDataException($"map file '{path}' failed to parse: {ex.Message}");
            }
            if (string.IsNullOrWhiteSpace(map.Name))
                throw new InvalidDataException($"map file '{path}' is missing a required 'name'.");
            into[map.Name.Trim()] = map;
        }
    }

    // Resolve the selected map by name (case-insensitive). Throws a helpful error listing the
    // available maps when the selection is absent.
    public static MapDef Resolve(IReadOnlyDictionary<string, MapDef> maps, string selectedName)
    {
        if (maps.TryGetValue(selectedName, out var m))
            return m;
        string avail = maps.Count == 0 ? "(none found)" : string.Join(", ", maps.Values.Select(v => $"'{v.Name}'"));
        throw new InvalidDataException($"map '{selectedName}' not found. Available maps: {avail}.");
    }

    // Overlay a map's geometry onto the runtime world config consumed by World generation: the
    // per-sector layout (radius/garrison/asteroids/map-pos/env) always comes from the map; sector-
    // scale / asteroid-density / sector-radius / links override the content defaults when specified.
    public static void ApplyTo(MapDef map, WorldConfig world)
    {
        world.Sectors = map
            .Sectors.Select(s =>
            {
                var garrison = ProjectGarrison(s.Garrison, s.Id);
                // A team's HOME (garrison) sector defaults to the leaner world he3-per-home-sector count
                // so home fields stay lean and teams must push out to mine — UNLESS the map authors its
                // own he3-count for that sector, which always wins. Ordinary (non-garrison) sectors
                // leave He3Count null and fall through to the world he3-per-sector default in
                // AssignOre. This is the single seam that enforces the home-sector economy across every map.
                int? he3 = s.He3Count;
                if (garrison is not null && he3 is null)
                    he3 = world.Seeding.He3PerHomeSector;
                return new WorldSectorConfig
                {
                    Id = s.Id,
                    Radius = s.Radius.HasValue ? (float?)(float)s.Radius.Value : null,
                    Name = string.IsNullOrWhiteSpace(s.Name) ? null : s.Name!.Trim(),
                    Garrison = garrison,
                    Asteroids = ParseAsteroidKind(s.Asteroids, s.Id),
                    AsteroidDensityMult = F(s.AsteroidDensity),
                    He3Count = he3,
                    SpecialCount = s.SpecialCount,
                    // Which special CLASS this sector's specials become (null → world default).
                    // Validated (non-negative, at least one positive) via the shared world-loader parse.
                    SpecialWeights = WorldLoader.ParseSpecialWeights(
                        s.SpecialWeights,
                        $"map '{map.Name}' sector {s.Id}: special-weights"
                    ),
                    SpecialSpawnChance = ProjectSpawnChance(s, map.Name),
                    OreRichnessMult = F(s.OreRichnessMult),
                    // Ore-capacity band resolves sector → map → world: a sector's own bound wins,
                    // else the map-wide default, else (null here) the world ore-capacity-min/max in
                    // AssignOre. Folding the map default in per-sector keeps the shared Mining tuning
                    // instance untouched (see MapCatalog.Clone).
                    OreCapacityMin = F(s.OreCapacityMin ?? map.OreCapacityMin),
                    OreCapacityMax = F(s.OreCapacityMax ?? map.OreCapacityMax),
                    MapPosX = s.MapPos is { Length: >= 2 } ? (float?)(float)s.MapPos[0] : null,
                    MapPosY = s.MapPos is { Length: >= 2 } ? (float?)(float)s.MapPos[1] : null,
                    Env = ProjectEnv(s.Environment, s.Id),
                };
            })
            .ToList();
        if (map.SectorScale.HasValue)
            world.SectorScale = (float)map.SectorScale.Value;
        if (map.AsteroidDensity.HasValue)
            world.AsteroidDensity = (float)map.AsteroidDensity.Value;
        if (map.SectorRadius.HasValue)
            world.SectorRadius = (float)map.SectorRadius.Value;

        // Gate topology: each `[a, b]` pair → a SectorLink. Validate shape + that both endpoints are
        // real sectors (fail-fast, like the rest of the map loader).
        world.Links = new List<SectorLink>();
        if (map.Links is not null)
        {
            var ids = map.Sectors.Select(s => (uint)s.Id).ToHashSet();
            foreach (var pair in map.Links)
            {
                if (pair is not { Count: 2 })
                    throw new InvalidDataException(
                        $"map '{map.Name}': every `links` entry must be a pair [a, b]; got {pair?.Count ?? 0} ids."
                    );
                if (!ids.Contains(pair[0]) || !ids.Contains(pair[1]))
                    throw new InvalidDataException(
                        $"map '{map.Name}': link [{pair[0]}, {pair[1]}] references a sector id not in `sectors`."
                    );
                world.Links.Add(new SectorLink(pair[0], pair[1]));
            }
        }
    }

    private static SectorGarrison? ProjectGarrison(GarrisonDef? g, byte sectorId)
    {
        if (g is null)
            return null;
        if (g.Team is not { } t || t < 0 || t > byte.MaxValue)
            throw new InvalidDataException($"sector {sectorId}: `garrison` requires a valid `team` id.");
        return new SectorGarrison { Team = (byte)t };
    }

    private static SpecialSpawnChance? ProjectSpawnChance(MapSectorDef s, string? map)
    {
        if (s.SpecialSpawnChance is not { } c)
            return null;
        string where = $"map '{map}' sector {s.Id}: special-spawn-chance";
        if (s.SpecialCount is not null || s.SpecialWeights is not null)
            throw new InvalidDataException($"{where} replaces special-count and special-weights; author one or the other.");
        return new SpecialSpawnChance
        {
            Carbonaceous = Chance(c.Carbonaceous, "carbonaceous"),
            Silicon = Chance(c.Silicon, "silicon"),
            Uranium = Chance(c.Uranium, "uranium"),
        };

        float Chance(double? v, string key) =>
            v is null ? 0f
            : v is >= 0 and <= 1 ? (float)v.Value
            : throw new InvalidDataException($"{where} `{key}` must be 0 to 1, got {v}.");
    }

    private static AsteroidKind ParseAsteroidKind(string? s, byte sectorId) =>
        (s?.Trim().ToLowerInvariant()) switch
        {
            null or "" or "field" => AsteroidKind.Field,
            "belt" => AsteroidKind.Belt,
            "none" => AsteroidKind.None,
            _ => throw new InvalidDataException($"sector {sectorId}: `asteroids` must be field|belt|none, got '{s}'."),
        };

    // Project the authored YAML env DTOs onto the runtime SectorEnvironment (double→float, [r,g,b]→Vec3).
    // Null in → null out so an omitted `environment:` block leaves WorldSectorConfig.Env null (legacy).
    private static SectorEnvironment? ProjectEnv(SectorEnvDef? e, byte sectorId)
    {
        if (e is null)
            return null;
        return new SectorEnvironment
        {
            Sun = e.Sun is null
                ? null
                : new SectorSun
                {
                    Azimuth = F(e.Sun.Azimuth),
                    Elevation = F(e.Sun.Elevation),
                    Color = ToVec3(e.Sun.Color),
                    Energy = F(e.Sun.Energy),
                    Ambient = F(e.Sun.Ambient),
                    PlanetLight = InRange(e.Sun.PlanetLight, 0, 4, "sun", "planet-light", sectorId) ?? 0f,
                    Bloom = MathF.Max(0f, F(e.Sun.Bloom) ?? 1f),
                    Specular = InRange(e.Sun.Specular, 0, 1, "sun", "specular", sectorId),
                    Size = F(e.Sun.Size),
                    GodRays = F(e.Sun.GodRays) ?? 0f,
                },
            Nebula = e.Nebula is null
                ? null
                : new SectorNebula
                {
                    ColorA = ToVec3(e.Nebula.ColorA),
                    ColorB = ToVec3(e.Nebula.ColorB),
                    Style = ParseNebulaStyle(e.Nebula.Style, sectorId),
                    Intensity = InRange(e.Nebula.Intensity, 0, 1, "nebula", "intensity", sectorId),
                    Seed = e.Nebula.Seed,
                    Azimuth = F(e.Nebula.Azimuth),
                    Elevation = InRange(e.Nebula.Elevation, -90, 90, "nebula", "elevation", sectorId),
                    Size = InRange(e.Nebula.Size, 0.5, 1.5, "nebula", "size", sectorId) ?? 1f,
                    Stars = InRange(e.Nebula.Stars, 0, 3, "nebula", "stars", sectorId) ?? 1f,
                },
            Planets = ProjectPlanets(e, sectorId),
            Dust = e.Dust is null
                ? null
                : new SectorDust
                {
                    Amount = Math.Clamp(F(e.Dust.Amount) ?? 0.6f, 0f, 1f),
                    Opacity = Math.Clamp(F(e.Dust.Opacity) ?? 1f, 0f, 1f),
                    Density = InRange(e.Dust.Density, 0.1, 3, "dust", "density", sectorId) ?? 1f,
                    Brightness = InRange(e.Dust.Brightness, 0, 3, "dust", "brightness", sectorId) ?? 1f,
                    Color = ToVec3(e.Dust.Color),
                    Seed = e.Dust.Seed,
                },
            Aleph = ParseAlephStyle(e.Aleph, sectorId),
        };
    }

    private static SectorPlanet[] ProjectPlanets(SectorEnvDef e, byte sectorId)
    {
        if (e.Planets is not { Count: > 0 } defs)
            return [];
        if (defs.Count > Planets.MaxPerSector)
            throw new InvalidDataException(
                $"sector {sectorId}: at most {Planets.MaxPerSector} `planets`, got {defs.Count}."
            );
        return [.. defs.Select(ProjectPlanet)];

        SectorPlanet ProjectPlanet(PlanetDef p, int index)
        {
            var type = ParsePlanetType(p.Type, sectorId);
            var planet = Planets.Settle(
                new PlanetSpec
                {
                    Type = type,
                    Style = ParsePlanetStyle(p.Style, type, sectorId),
                    Seed = p.Seed,
                    Azimuth = F(p.Azimuth),
                    Elevation = InRange(p.Elevation, -90, 90, "planet", "elevation", sectorId),
                    Distance = InRange(p.Distance, 0.01, 100000, "planet", "distance", sectorId),
                    Radius = InRange(p.Radius, 0.001, 100000, "planet", "radius", sectorId),
                    ColorA = ToVec3(p.ColorA),
                    ColorB = ToVec3(p.ColorB),
                    Atmosphere = InRange(p.Atmosphere, 0, 1, "planet", "atmosphere", sectorId),
                    HasRings = p.Rings is not null,
                    RingTilt = InRange(p.Rings?.Tilt, -90, 90, "planet rings", "tilt", sectorId),
                    RingColor = ToVec3(p.Rings?.Color),
                },
                sectorId,
                index,
                F(e.Sun?.Azimuth)
            );
            if (planet.Radius > planet.Distance * Planets.MaxCloseness)
                throw new InvalidDataException(
                    $"sector {sectorId}: planet {index + 1} is too close: radius {planet.Radius} over distance {planet.Distance} "
                        + $"must be at most {Planets.MaxCloseness}."
                );
            return planet;
        }
    }

    private static PlanetType ParsePlanetType(string? s, byte sectorId) =>
        (s?.Trim().ToLowerInvariant()) switch
        {
            "gas-giant" => PlanetType.GasGiant,
            "rocky" => PlanetType.Rocky,
            "terran" => PlanetType.Terran,
            "ice" => PlanetType.Ice,
            "lava" => PlanetType.Lava,
            _ => throw new InvalidDataException(
                $"sector {sectorId}: planet `type` must be gas-giant|rocky|terran|ice|lava, got '{s}'."
            ),
        };

    private static byte? ParsePlanetStyle(string? s, PlanetType type, byte sectorId)
    {
        if (string.IsNullOrWhiteSpace(s))
            return null;
        var styles = Planets.StylesOf(type);
        int index = Array.IndexOf(styles, s.Trim().ToLowerInvariant());
        return index >= 0
            ? (byte)index
            : throw new InvalidDataException(
                $"sector {sectorId}: planet `style` must be {string.Join('|', styles)}, got '{s}'."
            );
    }

    private static AlephStyle ParseAlephStyle(string? s, byte sectorId) =>
        (s?.Trim().ToLowerInvariant()) switch
        {
            null or "" or "blue" => AlephStyle.Blue,
            "brown" => AlephStyle.Brown,
            _ => throw new InvalidDataException($"sector {sectorId}: `aleph` must be blue|brown, got '{s}'."),
        };

    private static NebulaStyle ParseNebulaStyle(string? s, byte sectorId) =>
        (s?.Trim().ToLowerInvariant()) switch
        {
            null or "" or "emission" => NebulaStyle.Emission,
            "reflection" => NebulaStyle.Reflection,
            "dark-cloud" => NebulaStyle.DarkCloud,
            _ => throw new InvalidDataException(
                $"sector {sectorId}: nebula `style` must be emission|reflection|dark-cloud, got '{s}'."
            ),
        };

    private static float? InRange(double? v, double min, double max, string block, string key, byte sectorId) =>
        v is null || (v >= min && v <= max)
            ? F(v)
            : throw new InvalidDataException($"sector {sectorId}: {block} `{key}` must be {min} to {max}, got {v}.");

    private static float? F(double? d) => d.HasValue ? (float?)(float)d.Value : null;

    private static Vec3? ToVec3(double[]? c) =>
        c is { Length: >= 3 } ? new Vec3((float)c[0], (float)c[1], (float)c[2]) : null;
}
