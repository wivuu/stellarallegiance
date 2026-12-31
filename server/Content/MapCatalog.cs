using SimServer.Sim;
using StellarAllegiance.Shared;

namespace SimServer.Content;

// One garrison (base) marker on a map thumbnail: only which team owns it — the sector-local
// position is intentionally omitted (randomized per match, kept secret; the preview highlights the
// whole sector by team). 0xFF is reserved for a future neutral garrison (none yet).
public sealed record MapCatalogBase(byte Team);

// One sector on a map's star chart: its id, radius, display name, garrison markers, and optional 2D
// map-diagram position (MapX/MapY valid when HasMapPos; else the client auto-lays it out). The rest is what
// the chart draws inside the circle: the rocks (how they lie and how many), the dust (0..1), the colors of
// the sun, the sky and the dust as 0xRRGGBB, and the largest planet in its sky (PlanetType + 1, 0 = none).
public sealed record MapCatalogSector(
    uint Id,
    float Radius,
    string Name,
    IReadOnlyList<MapCatalogBase> Bases,
    float MapX,
    float MapY,
    bool HasMapPos,
    AsteroidKind Asteroids,
    int Rocks,
    float Dust,
    uint SunColor,
    uint SkyColor,
    uint DustColor,
    byte Planet,
    uint PlanetColor
);

// One aleph gate link on a map thumbnail: a bidirectional sector-id pair, drawn as a connecting
// line between the two sector nodes in the lobby preview.
public sealed record MapCatalogLink(uint A, uint B);

// A playable map as advertised to clients for the in-game lobby's sector pane + map picker: the
// human name, derived metadata (mode/size/home-sector label/garrison count), and a light
// sector/base layout for the thumbnail. Built ONCE at boot from each MapDef (see MapCatalog.Build)
// and streamed via Protocol.BuildMapList.
public sealed record MapCatalogEntry(
    string Name,
    string Mode,
    string SizeLabel,
    string SectorLabel,
    int GarrisonCount,
    IReadOnlyList<MapCatalogSector> Sectors,
    IReadOnlyList<MapCatalogLink> Links
)
{
    // How many sides play on this map (World numbers them without a gap).
    public int TeamCount { get; } = Sectors.SelectMany(s => s.Bases).Select(b => b.Team + 1).DefaultIfEmpty(0).Max();
}

// Projects the server's available maps into the client-facing catalog. Most map metadata isn't
// authored in the map YAML (only name + sector radii), so mode is read from an optional MapDef.Mode
// (default Conquest) and size/garrison count/node layout are DERIVED by actually constructing the
// map's World once — the honest source for real garrison positions (they're seed-generated at
// World construction, not authored). Cheap at current scale (one map); O(maps) World builds.
public static class MapCatalog
{
    public static IReadOnlyList<MapCatalogEntry> Build(
        IReadOnlyDictionary<string, MapDef> maps,
        WorldConfig pristine,
        ulong seed,
        float baseMaxHealth,
        FactionStart start,
        IReadOnlyList<ShipClassDef> ships
    )
    {
        var list = new List<MapCatalogEntry>(maps.Count);
        // Stable order so the client's picker grid is deterministic run-to-run.
        foreach (var map in maps.Values.OrderBy(m => m.Name, StringComparer.Ordinal))
        {
            // Apply each map onto a FRESH clone of the pristine world config — ApplyTo replaces
            // Sectors wholesale and only conditionally overrides scale/density, so mutating a shared
            // config in place would leak one map's overrides into the next. Clone keeps them isolated.
            var cfg = Clone(pristine);
            MapLoader.ApplyTo(map, cfg);
            var world = new World(seed, cfg, baseMaxHealth, start, ships);

            var kinds = cfg.Sectors.ToDictionary(s => s.Id, s => s.Asteroids);
            var rocks = world.Asteroids.CountBy(r => r.SectorId).ToDictionary();
            var sectors = world
                .Sectors.Select(s => new MapCatalogSector(
                    s.Id,
                    MathF.Round(s.Radius),
                    string.IsNullOrWhiteSpace(s.Name) ? $"Sector {s.Id}" : s.Name,
                    world.Bases.Where(b => b.SectorId == s.Id).Select(b => new MapCatalogBase(b.Team)).ToList(),
                    s.MapX,
                    s.MapY,
                    s.HasMapPos,
                    kinds.GetValueOrDefault(s.Id, AsteroidKind.Field),
                    rocks.GetValueOrDefault(s.Id),
                    s.Env?.Dust?.Amount ?? 0f,
                    Rgb(s.Env?.Sun?.Color ?? DefaultSun),
                    Rgb(SkyColor(s.Env?.Nebula)),
                    Rgb(s.Env?.Dust?.Color ?? DefaultDust),
                    Planets.Largest(s.Env?.Planets) is { } planet ? (byte)(planet.Type + 1) : (byte)0,
                    Rgb(ChartColor(Planets.Largest(s.Env?.Planets)))
                ))
                .ToList();

            float maxRadius = world.Sectors.Count == 0 ? 0f : world.Sectors.Max(s => s.Radius);
            string mode = string.IsNullOrWhiteSpace(map.Mode) ? "Conquest" : map.Mode!.Trim();
            string sectorLabel = sectors.Count > 0 ? sectors[0].Name : "";

            // Derive links from the resolved aleph gates (same source the public-lobby feed uses),
            // deduped to one edge per sector pair — this covers authored links and the default ring.
            var links = new List<MapCatalogLink>();
            var seenLinks = new HashSet<(uint, uint)>();
            foreach (var g in world.Alephs)
            {
                var edge = g.SectorId < g.DestSectorId ? (g.SectorId, g.DestSectorId) : (g.DestSectorId, g.SectorId);
                if (seenLinks.Add(edge))
                    links.Add(new MapCatalogLink(edge.Item1, edge.Item2));
            }

            list.Add(
                new MapCatalogEntry(
                    map.Name!.Trim(),
                    mode,
                    SizeLabel(maxRadius),
                    sectorLabel,
                    world.Bases.Count,
                    sectors,
                    links
                )
            );
        }
        return list;
    }

    // Coarse size bucket from the largest sector radius (authored radii run in the thousands —
    // Brimstone's home sector is 4000 → LARGE). Purely cosmetic flavour for the Sector Intel panel.
    private static string SizeLabel(float maxRadius) =>
        maxRadius switch
        {
            < 1500f => "Small",
            < 3000f => "Medium",
            < 5000f => "Large",
            _ => "Huge",
        };

    // What the client draws where the map says nothing.
    private static readonly Vec3 DefaultSun = new(1f, 0.85f, 0.6f);
    private static readonly Vec3 DefaultSky = new(0.3f, 0.36f, 0.5f);
    private static readonly Vec3 DefaultDust = new(0.2f, 0.17f, 0.14f);

    // The sky's one color on the chart: between the nebula's two.
    private static Vec3 SkyColor(SectorNebula? nebula) =>
        (nebula?.ColorA, nebula?.ColorB) switch
        {
            ({ } a, { } b) => (a + b) * 0.5f,
            ({ } a, null) => a,
            (null, { } b) => b,
            _ => DefaultSky,
        };

    // A lava world is known by its glow; every other planet by the tone that covers most of it.
    private static Vec3 ChartColor(SectorPlanet? planet) =>
        planet is null ? default
        : planet.Type == PlanetType.Lava ? planet.ColorB
        : planet.ColorA;

    private static uint Rgb(Vec3 color)
    {
        static uint Channel(float value) => (uint)MathF.Round(Math.Clamp(value, 0f, 1f) * 255f);
        return Channel(color.X) << 16 | Channel(color.Y) << 8 | Channel(color.Z);
    }

    // Shallow clone of the world config. ApplyTo reassigns Sectors to a new list, so a fresh list
    // copy is enough; every other field is a value type carried straight across. Keep in sync if
    // WorldConfig gains fields that World construction reads. Public so the runtime map-switch path
    // (Program's buildWorld closure) can clone the pristine config before ApplyTo, same as Build does.
    public static WorldConfig Clone(WorldConfig w) =>
        new()
        {
            Id = w.Id,
            SectorScale = w.SectorScale,
            SectorRadius = w.SectorRadius,
            AsteroidDensity = w.AsteroidDensity,
            Sectors = new List<WorldSectorConfig>(w.Sectors),
            Links = new List<SectorLink>(w.Links),
            DebugFreezeBrain = w.DebugFreezeBrain,
            DebugNoFire = w.DebugNoFire,
            FogOfWar = w.FogOfWar,
            FogEyeballMultiplier = w.FogEyeballMultiplier,
            FireSignatureBoost = w.FireSignatureBoost,
            FireSignatureWindow = w.FireSignatureWindow,
            BoostSignatureMult = w.BoostSignatureMult,
            ShieldSignatureMult = w.ShieldSignatureMult,
            DustSignatureMult = w.DustSignatureMult,
            SignatureMinMult = w.SignatureMinMult,
            SignatureMaxMult = w.SignatureMaxMult,
            FogGhostTimeout = w.FogGhostTimeout,
            AlephRadarSignature = w.AlephRadarSignature,
            RockRadarSignature = w.RockRadarSignature,
            // Tuning blocks are read-only after projection, so the clone shares the instances (maps
            // never override them — MapLoader.ApplyTo touches sectors/links/scale/radius only). EVERY
            // tuning block World construction reads must be carried across: a dropped block silently
            // reverts to the WorldConfig field-initializer default (e.g. omitting Build reset an authored
            // build.parallel-limit back to 4, defeating the per-garrison build pipeline on any mapped game).
            Ai = w.Ai,
            Combat = w.Combat,
            Mechanics = w.Mechanics,
            Mining = w.Mining,
            Seeding = w.Seeding,
            Constructor = w.Constructor,
            Build = w.Build,
        };
}
