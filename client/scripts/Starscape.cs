using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using StellarAllegiance.Net;
using StellarAllegiance.Shared;

// Procedural deep-space backdrop: a star field and a nebula at infinity, so only the camera's ROTATION
// moves it. The gas comes from NebulaBaker (a cubemap marched once per sector on the GPU); the sky shader
// adds the stars, dimmed and reddened behind dust, and fades both while the sun is in view. A map picks each sector's style,
// colours, strength and seed; what it leaves out is drawn from the sector id, so every player sees the
// same sky. WorldRenderer calls SetSector whenever the viewed sector (or its streamed row) changes.
//
// Planets stand in front of the gas and the stars: PlanetBaker paints each one once, and the sky shader lays the
// pictures over the rest. They alone also shift as the camera moves through the sector. Being part of the sky, they are behind everything in the sector, dust included.
public partial class Starscape : Node3D
{
    // Home/battlefield sector — applied at startup so the pre-spawn overview already
    // shows a backdrop (mirrors WorldRenderer.HomeSector).
    private const uint HomeSector = 0;

    // Seconds for gas to appear over the stars, and to sharpen once the full cubemap is done. Slow and eased
    // at both ends, so neither is noticed as an event. A sky that is already baked shows at once.
    private const float AppearSeconds = 2f;
    private const float SharpenSeconds = 3f;

    // The same for planets that were not painted in time.
    private const float PlanetSeconds = 0.8f;

    private const float DefaultAmbient = 0.25f; // energy of the ambient light where a map says nothing

    // One cycle of a planet's storms. The shader reads where they are from a project-wide value and not a uniform of
    // the sky's, because changing one of those rebuilds the sky's reflection map.
    private const float ChurnSeconds = 90f;
    private static readonly StringName ChurnParam = "planet_churn";
    private static readonly StringName EyeParam = "sky_eye";
    private static readonly StringName[] PlanetTexture = ["planet_0", "planet_1", "planet_2", "planet_3"];

    private ShaderMaterial _mat = null!;
    private Godot.Environment _env = null!;
    private Vector3 _bootSunDir;
    private Color _bootSunColor;
    private float _bootSunEnergy;

    private NebulaBaker? _baker;
    private NebulaBaker.Sky? _sky; // what the material is showing or waiting for
    private float _gasFade;
    private float _fullMix;
    private int _fullSize;
    private PlanetBaker? _planetBaker;
    private PlanetLook[] _planetLooks = []; // the farthest first
    private PlanetBaker.Picture[] _planets = [];
    private float _planetFade = 1f;
    private bool _churning;

    // Both compiled before the first match, so that no warp waits for one.
    private readonly Shader _plainSky = new() { Code = NebulaShaders.Sky };
    private readonly Shader _ringSky = new() { Code = NebulaShaders.SkyAmongRings };
    private float _sectorRadius;
    private float _planetUnit = 1f; // world units in one of the planets' Distance
    private float _sunRadius = Sun.RadiusOf(Sun.DefaultSize);
    private double _churn;
    private readonly List<Backdrop> _backdrops = [];
    private double _bakeSeconds; // since the current run of baking began; 0 while idle

    // The look last pushed to the shader; null until the first paint. SetSector dedupes on THIS — the
    // resolved output — rather than on the sector id: the same id can resolve to a different look (its
    // streamed row landing after the first paint, a world rebuild onto another map).
    private (NebulaLook Look, float Intensity, float Stars)? _painted;

    // Direction of the main cloud, and whether the sky is finished (for the FxShowcase test bench).
    public Vector3 MainCloudDir { get; private set; } = Vector3.Forward;

    // Where the camera is, for SkyPlanet.SeenFrom.
    public Vector3 PlanetEye { get; private set; }

    // Goes up whenever the sector on screen gets other planets or another sun.
    public int PlanetsVersion { get; private set; }

    // Whether a planet's shadow falls on some part of the sector.
    public bool PlanetShadesSector { get; private set; }

    // How much of the sun a point of the sector sees past the planets, 0 to 1.
    public float SunShareAt(Vector3 at)
    {
        float share = 1f;
        var eye = at.LimitLength(SkyPlanet.Roam(_sectorRadius)) / _planetUnit;
        foreach (var look in _planetLooks)
        {
            var seen = look.Planet.SeenFrom(eye);
            float size = Mathf.Asin(Mathf.Min(seen.Closeness, 1f));
            // The planet's edge is as good as straight across the small disc of the sun: the area to one side of it.
            float past = Mathf.Clamp((seen.Dir.AngleTo(look.SunDir) - size) / _sunRadius, -1f, 1f);
            float clear = 0.5f + (Mathf.Asin(past) + past * Mathf.Sqrt(1f - past * past)) / Mathf.Pi;
            float most = Mathf.Min(size * size / (_sunRadius * _sunRadius), 1f); // a small moon hides only part of it
            share *= 1f - (1f - clear) * most;
        }
        return share;
    }

    private bool ReachesSector(PlanetLook look)
    {
        var at = look.Planet.Dir * look.Planet.Distance * _planetUnit;
        float along = at.Dot(look.SunDir);
        float aside = (at - look.SunDir * along).Length(); // from the middle of the sector to the middle of the shadow
        return along > 0f && aside < look.Planet.Radius * _planetUnit + along * _sunRadius + SkyPlanet.Roam(_sectorRadius);
    }

    // To the planet that looks largest.
    public Vector3 PlanetDir => _planetLooks.Length > 0 ? LargestOf(_planetLooks).Dir : Vector3.Forward;

    private static SkyPlanet LargestOf(PlanetLook[] looks) => looks.MaxBy(l => l.Planet.Closeness).Planet;

    public bool Settled => (_sky is null || (_sky.FullReady && _fullMix >= 1f)) && _planetFade >= 1f;

    public override void _Ready()
    {
        _mat = new ShaderMaterial { Shader = _plainSky };
        var light = GetNode<DirectionalLight3D>("../DirectionalLight3D");
        (_bootSunDir, _bootSunColor, _bootSunEnergy) = (
            light.GlobalTransform.Basis.Z.Normalized(),
            light.LightColor,
            light.LightEnergy
        );

        // Feed the sky shader the boot sun's direction + glow tint; SectorEnvironment
        // calls RefreshSun again whenever it reorients/recolours the light per sector.
        RefreshSun();

        var sky = new Sky { SkyMaterial = _mat };

        // Swap the flat background colour for the procedural sky. Ambient stays a flat
        // colour source, but SetSector retints it per sector to match the nebula palette.
        var we = GetNode<WorldEnvironment>("../WorldEnvironment");
        _env = we.Environment;
        _env.BackgroundMode = Godot.Environment.BGMode.Sky;
        _env.Sky = sky;
        _env.AmbientLightSource = Godot.Environment.AmbientSource.Color;
        // Critical: with a Sky background this defaults to 1.0, meaning the (bright)
        // procedural sky supplies all ambient and AmbientLightColor/Energy are ignored.
        // Zero it so our per-sector colour + energy below actually drive the ambient.
        _env.AmbientLightSkyContribution = 0f;
        // Baseline fill ENERGY, written once: SectorEnvironment (a later sibling, so its _Ready reads this)
        // takes it as the no-override default and owns the per-sector value from then on (`sun.ambient`).
        // SetSector must never write it — a same-sector repaint would stomp the authored ambient, and
        // SectorEnvironment's own same-sector no-op would never put it back. Well above the scene's old
        // 0.2 so the world no longer reads as dim.
        _env.AmbientLightEnergy = DefaultAmbient;

        // Paint first, then create the baker: the menus only need stars, so no gas is baked for a sector
        // nobody may visit. Creating it here still compiles the bake shader before the first match.
        SetSector(HomeSector);
        _painted = null;
        _fullSize = FullSizeFor(UserPrefs.NebulaDetail);
        _baker = new NebulaBaker(_fullSize);
        _planetBaker = new PlanetBaker(PlanetDetailFor(_fullSize));
        UserPrefs.Changed += ApplyDetail;
    }

    // The VIDEO tab's nebula detail: the size of the sharp cubemap.
    public static int FullSizeFor(UserPrefs.NebulaDetailLevel detail) =>
        detail switch
        {
            UserPrefs.NebulaDetailLevel.Low => 256,
            UserPrefs.NebulaDetailLevel.High => 768,
            _ => 512,
        };

    // Planet texels per radian of sky at the same setting. At 1440 lines a pixel in the middle of the picture is
    // about a thousandth of a radian.
    private static float PlanetDetailFor(int fullSize) =>
        fullSize switch
        {
            <= 256 => 600f,
            <= 512 => 1000f,
            _ => 1500f,
        };

    // Any pref may have changed; SetFullSize ignores a size that did not. The material lets go of the sharp
    // sky first, and drops back to the small one until the new size is baked.
    private void ApplyDetail() => SetFullSize(FullSizeFor(UserPrefs.NebulaDetail));

    public void SetFullSize(int size)
    {
        if (_baker is null || size == _fullSize)
            return;
        _fullSize = size;
        _mat.SetShaderParameter("full_mix", _fullMix = 0f);
        _mat.SetShaderParameter("gas_full", default(Variant));
        _baker.SetFullSize(size);
        TakeOffPlanets();
        foreach (var backdrop in _backdrops)
            backdrop.TakeOffPlanets();
        _planetBaker?.SetDetail(PlanetDetailFor(size));
        ShowPlanets(_planetLooks);
    }

    public override void _ExitTree()
    {
        UserPrefs.Changed -= ApplyDetail;
        ShowSky(null);
        TakeOffPlanets();
        foreach (var backdrop in _backdrops)
            backdrop.TakeOffPlanets();
        _baker?.Dispose();
        _baker = null;
        _planetBaker?.Dispose();
        _planetBaker = null;
    }

    public override void _Process(double delta)
    {
        if (_baker is null)
            return;
        if (!_baker.Idle)
            _bakeSeconds += delta;
        else if (_bakeSeconds > 0)
        {
            Log.Print($"[nebula] {_baker.SharpSkies} sector skies ready, {_bakeSeconds:0.0} s of baking");
            _bakeSeconds = 0;
        }
        _baker.Tick(delta);
        TickPlanets(delta);
        if (_sky is null)
            return;
        // Written only while a fade runs: every change makes Godot rebuild the sky's reflection map.
        if (_sky.LowReady && _gasFade < 1f)
            SetFade("gas_fade", ref _gasFade, (float)delta / AppearSeconds);
        if (_sky.FullReady && _fullMix < 1f)
        {
            if (_fullMix == 0f)
                _mat.SetShaderParameter("gas_full", _sky.Full!.Texture);
            SetFade("full_mix", ref _fullMix, (float)delta / SharpenSeconds);
        }
    }

    private void SetFade(string parameter, ref float progress, float step)
    {
        progress = Mathf.Min(1f, progress + step);
        _mat.SetShaderParameter(parameter, Mathf.SmoothStep(0f, 1f, progress));
    }

    // Point the sky shader at the DirectionalLight3D's sun: it fades the stars most near there, and leaves a
    // haze of the sun's colour in what hulls reflect. SectorEnvironment.ApplySun calls this after turning or
    // recolouring the light, which shines along -Z, so the sun lies along +Z.
    public void RefreshSun()
    {
        var light = GetNode<DirectionalLight3D>("../DirectionalLight3D");
        _mat.SetShaderParameter("sun_dir", light.GlobalTransform.Basis.Z.Normalized());
        var glow = Sun.EmissionColorFor(light.LightColor);
        _mat.SetShaderParameter("sun_glow_color", new Color(glow.R * 0.5f, glow.G * 0.5f, glow.B * 0.5f));
    }

    // Repaint the backdrop for a sector. A pure function of (sectorId, env): whatever the map authored in
    // `env` wins, the rest is drawn from the sector id. Safe to call again for the same sector: an
    // unchanged look is a no-op (see _painted), while an env that arrived late — or went away on a world
    // rebuild — repaints.
    // `radius`: the sector's, by which its planets shift as the camera crosses it.
    public void SetSector(uint sectorId, SectorEnv? env = null, float radius = 0f)
    {
        var planets = PlanetLooksOf(env);
        float sunRadius = Sun.RadiusOf(env is { HasSun: true, SunSize: > 0f } ? env.SunSize : Sun.DefaultSize);
        if (!planets.AsSpan().SequenceEqual(_planetLooks) || radius != _sectorRadius || sunRadius != _sunRadius)
        {
            _sunRadius = sunRadius;
            _sectorRadius = radius;
            _planetUnit = SkyPlanet.WorldUnit(Array.ConvertAll(planets, p => p.Planet), radius);
            ShowPlanets(planets);
            PlanetShadesSector = Array.Exists(planets, ReachesSector);
            PlanetsVersion++;
        }
        var paint = Resolve(sectorId, env);
        ShineOnSector(paint.Look, env, planets);
        if (_painted == paint)
            return;
        bool newGas = _painted?.Look != paint.Look;
        _painted = paint;

        _mat.SetShaderParameter("nebula_intensity", paint.Intensity);
        _mat.SetShaderParameter("star_gain", paint.Stars);
        if (newGas)
        {
            ShowSky(_baker?.Show(paint.Look));
            var layout = _sky?.Layout ?? new NebulaLayout(paint.Look);
            MainCloudDir = new Vector3(layout.Cloud[0].X, layout.Cloud[0].Y, layout.Cloud[0].Z);
            PaintStars(_mat, paint.Look, layout);
        }

        // Baseline ambient COLOUR that matches the sector's nebula hue (the mean of its two
        // colours) but lifted toward white so it lights the scene without over-saturating
        // the shadowed sides of ships and asteroids. The ENERGY is not ours: see _Ready.
        // Lifted well toward white so a SATURATED nebula (e.g. a red brimstone sector) doesn't flood
        // every surface with its own hue — that flattens ships/asteroids into monochrome silhouettes
        // with no fill/key contrast. A mostly-neutral fill lets the directional sun's warm/cool key read.
    }

    // What the planets add to the sector's ambient light, by the map's `sun.planet-light`. SectorEnvironment adds it to
    // the sector's own, whose energy it owns; the color of the two together is set here.
    public float PlanetAmbient { get; private set; }

    private void ShineOnSector(in NebulaLook look, SectorEnv? env, PlanetLook[] planets)
    {
        var (color, energy) = PlanetLook.Shine(planets);
        PlanetAmbient = energy * (env?.PlanetLight ?? 0f);
        float own = env is { HasSun: true, SunAmbient: >= 0f } ? env.SunAmbient : DefaultAmbient;
        _env.AmbientLightColor = AmbientOf(look).Lerp(color, PlanetAmbient / Mathf.Max(own + PlanetAmbient, 1e-4f));
    }

    private static Color AmbientOf(in NebulaLook look) => look.ColorA.Lerp(look.ColorB, 0.5f).Lerp(Colors.White, 0.65f);

    private static void PaintStars(ShaderMaterial mat, in NebulaLook look, NebulaLayout layout)
    {
        mat.SetShaderParameter("seed3", layout.NoiseSeed);
        mat.SetShaderParameter("band_n", layout.BandNormal);
        mat.SetShaderParameter("faint_stars", look.Style == NebulaStyle.DarkCloud ? 1f : 0f);
        mat.SetShaderParameter("hero", layout.Hero);
        mat.SetShaderParameter("hero_col", layout.HeroColor);
        mat.SetShaderParameter("hero_n", layout.HeroCount);
    }

    // A sector's sky for a viewport of its own. The gas is the small cubemap, which is there within seconds of the
    // match starting. Dispose it, or it stays in graphics memory until the garbage collector comes by.
    public sealed class Backdrop : IDisposable
    {
        private readonly ShaderMaterial _mat;
        private readonly NebulaBaker.Sky? _gas;
        private readonly Starscape _owner;
        private readonly PlanetBaker.Picture[] _planets;
        private bool _hasGas;
        private bool _hasPlanets;

        internal Backdrop(
            Starscape owner,
            ShaderMaterial mat,
            NebulaBaker.Sky? gas,
            PlanetBaker.Picture[] planets,
            Vector3 rotation,
            Color ambient,
            Color sunColor
        )
        {
            (_owner, _mat, _gas, _planets) = (owner, mat, gas, planets);
            (Rotation, Ambient, SunColor) = (rotation, ambient, sunColor);
            Sky = new Sky { SkyMaterial = mat, RadianceSize = Sky.RadianceSizeEnum.Size128 };
            owner._backdrops.Add(this);
            Tick();
        }

        public Sky Sky { get; }
        public Vector3 Rotation { get; } // Environment.SkyRotation
        public Color Ambient { get; }
        public Color SunColor { get; }
        internal bool Churning => _hasPlanets && Array.Exists(_planets, p => p.Layout.Churn > 0f);

        // Its planets are painted, or it has none.
        public bool Ready => _hasPlanets || _planets.Length == 0;

        // Every frame while it is shown or waited for.
        public void Tick()
        {
            if (!_hasPlanets && _planets.Length > 0 && Array.TrueForAll(_planets, p => p.Ready))
            {
                _hasPlanets = true;
                _owner.PaintPlanets(_mat, _planets, 0f);
                _mat.SetShaderParameter("planet_fade", 1f);
            }
            if (_hasGas || _gas is not { LowReady: true })
                return;
            _hasGas = true;
            _mat.SetShaderParameter("gas_low", _gas.Low.Texture);
            _mat.SetShaderParameter("gas_fade", 1f);
        }

        // Their textures are about to go. Tick puts the planets back once they are painted again.
        internal void TakeOffPlanets()
        {
            _hasPlanets = false;
            _owner.WipePlanets(_mat);
        }

        public void Dispose()
        {
            if (!_owner._backdrops.Remove(this))
                return;
            PlanetBaker.LetGo(_planets);
            Sky.Dispose();
            _mat.Dispose();
        }
    }

    // `toSun` is where that viewport has its light, `toCloud` where the sector's main cloud should be seen, `toPlanet`
    // where its largest planet should.
    public Backdrop BackdropOf(uint sectorId, SectorEnv? env, Vector3 toSun, Vector3 toCloud, Vector3 toPlanet)
    {
        var paint = Resolve(sectorId, env);
        var gas = _baker?.Find(paint.Look);
        var layout = gas?.Layout ?? new NebulaLayout(paint.Look);
        var cloud = new Vector3(layout.Cloud[0].X, layout.Cloud[0].Y, layout.Cloud[0].Z).Normalized();
        var turned = new Basis(new Quaternion(cloud, toCloud));
        var sun = env is { HasSun: true, HasSunColor: true }
            ? new Color(env.SunColorR, env.SunColorG, env.SunColorB)
            : GetNode<DirectionalLight3D>("../DirectionalLight3D").LightColor;
        var mat = new ShaderMaterial { Shader = _mat.Shader };
        mat.SetShaderParameter("nebula_intensity", paint.Intensity);
        mat.SetShaderParameter("star_gain", paint.Stars);
        mat.SetShaderParameter("sun_dir", turned.Transposed() * toSun);
        var glow = Sun.EmissionColorFor(sun);
        mat.SetShaderParameter("sun_glow_color", new Color(glow.R * 0.5f, glow.G * 0.5f, glow.B * 0.5f));
        PaintStars(mat, paint.Look, layout);
        var back = turned.Transposed();
        var pictures = _planetBaker?.Hold(Moved(PlanetLooksOf(env), back * toSun, back * toPlanet)) ?? [];
        return new Backdrop(this, mat, gas, pictures, turned.GetEuler(), AmbientOf(paint.Look), sun);
    }

    // The planets of a sector as they look with the largest one at `toPlanet` and the sun at `toSun`. The others keep
    // their places around it as the sun sees them, and with that the shadows they cast on each other.
    private static PlanetLook[] Moved(PlanetLook[] looks, Vector3 toSun, Vector3 toPlanet)
    {
        if (looks.Length == 0)
            return [];
        var main = LargestOf(looks);
        var turn = Facing(toSun, toPlanet) * Facing(looks[0].SunDir, main.Dir).Transposed();
        var moved = Array.ConvertAll(looks, look =>
        {
            var beside = look.Planet.Dir * look.Planet.Distance - main.Dir * main.Distance;
            var at = toPlanet * main.Distance + turn * beside;
            return look.Planet with { Dir = at.Normalized(), Distance = at.Length() };
        });
        moved = Array.FindAll(moved, p => p.Closeness <= Planets.MaxCloseness); // not one that came too near
        return Array.ConvertAll(moved, p => new PlanetLook(p, toSun, looks[0].SunColor, looks[0].Sunlight).ShadedBy(moved));

        static Basis Facing(Vector3 sun, Vector3 other)
        {
            var across = sun.Cross(other);
            if (across.LengthSquared() < 1e-6f) // in line with the sun: any turn will do
                across = sun.Cross(Mathf.Abs(sun.Y) < 0.9f ? Vector3.Up : Vector3.Right);
            across = across.Normalized();
            return new Basis(sun, across, sun.Cross(across));
        }
    }

    // A sector's row arrived: bake its sky before anyone flies there.
    public void Prewarm(uint sectorId, SectorEnv? env)
    {
        _baker?.Want(Resolve(sectorId, env).Look);
        foreach (var look in PlanetLooksOf(env))
            _planetBaker?.Want(look);
    }

    // The world is being rebuilt; its sectors' rows follow.
    public void NewWorld()
    {
        _baker?.NewWorld();
        _planetBaker?.NewWorld();
    }

    private (NebulaLook Look, float Intensity, float Stars) Resolve(uint sectorId, SectorEnv? env)
    {
        ulong seed = env is { HasNebulaSeed: true } ? env.NebulaSeed : SeedFor(sectorId);

        // Unauthored colours and strength come from the sector id, on a stream of their own: a hue and a
        // second one offset around the wheel. Kept dim on purpose: the nebula is a backdrop.
        ulong palette = SeedFor(sectorId) ^ 0xA5A5A5A5UL;
        float Draw(float min, float max) => min + (max - min) * (float)NebulaLayout.Next(ref palette);
        float hueA = Draw(0f, 1f);
        float hueB = Mathf.PosMod(hueA + Draw(0.18f, 0.42f), 1f);
        var colorA = Color.FromHsv(hueA, Draw(0.5f, 0.65f), 0.55f);
        var colorB = Color.FromHsv(hueB, Draw(0.5f, 0.7f), 0.65f);
        float intensity = Draw(0.06f, 0.08f);

        var style = NebulaStyle.Emission;
        var cloudDir = Vector3.Zero;
        float size = 1f,
            stars = 1f;
        if (env is { HasNebula: true })
        {
            if (env.HasNebulaColorA)
                colorA = new Color(env.NebulaColorAR, env.NebulaColorAG, env.NebulaColorAB);
            if (env.HasNebulaColorB)
                colorB = new Color(env.NebulaColorBR, env.NebulaColorBG, env.NebulaColorBB);
            if (env.NebulaIntensity >= 0f)
                intensity = env.NebulaIntensity;
            style = env.NebulaStyle;
            cloudDir = new Vector3(env.NebulaDirX, env.NebulaDirY, env.NebulaDirZ).Normalized();
            size = env.NebulaSize;
            stars = env.NebulaStars;
        }

        // The gas keeps clear of the sun.
        return (new NebulaLook(style, seed, colorA, colorB, SunDirOf(env), cloudDir, size), intensity, stars);
    }

    // A sector's own sun, not the light's: SectorEnvironment only turns the light after SetSector.
    private Vector3 SunDirOf(SectorEnv? env) =>
        env is { HasSun: true }
        && new Vector3(env.SunDirX, env.SunDirY, env.SunDirZ) is var dir
        && dir.LengthSquared() > 1e-6f
            ? dir.Normalized()
            : _bootSunDir;

    // ---- Planets ---------------------------------------------------------------------------------

    private PlanetLook[] PlanetLooksOf(SectorEnv? env)
    {
        if (env is not { Planets: { Length: > 0 } planets })
            return [];
        var sunDir = SunDirOf(env);
        var sunColor = env is { HasSun: true, HasSunColor: true }
            ? new Color(env.SunColorR, env.SunColorG, env.SunColorB)
            : _bootSunColor;
        float energy = env is { HasSun: true, SunEnergy: >= 0f } ? env.SunEnergy : _bootSunEnergy;
        float sunlight = Mathf.Clamp(energy / 4f, 0.06f, 1.5f); // in step with what the star does to hulls
        var looks = Array.ConvertAll(planets, p => new PlanetLook(p, sunDir, sunColor, sunlight).ShadedBy(planets));
        Array.Sort(looks, (a, b) => b.Planet.Distance.CompareTo(a.Planet.Distance));
        return looks.Length > Planets.MaxPerSector ? looks[^Planets.MaxPerSector..] : looks;
    }

    // Planets already painted show at once; others stay out of the sky until TickPlanets sees them all finished.
    private void ShowPlanets(PlanetLook[] looks)
    {
        TakeOffPlanets();
        _planetLooks = looks;
        _planets = _planetBaker?.Show(looks) ?? [];
        if (_planets.Length == 0)
            return;
        _planetFade = 0f;
        if (Array.TrueForAll(_planets, p => p.Ready))
            PutUpPlanets(1f);
    }

    private void PutUpPlanets(float fade)
    {
        PaintPlanets(_mat, _planets, _planetUnit);
        _mat.SetShaderParameter("planet_fade", Mathf.SmoothStep(0f, 1f, _planetFade = fade));
        _churning = Array.Exists(_planets, p => p.Layout.Churn > 0f);
    }

    // `unit`: world units in one of the planets' Distance, by which they shift with the camera; 0 where they stay put, as
    // other viewports want.
    private void PaintPlanets(ShaderMaterial mat, PlanetBaker.Picture[] planets, float unit)
    {
        const int Storms = PlanetLayout.MovingStorms;
        var right = new Vector4[Planets.MaxPerSector];
        var up = new Vector4[Planets.MaxPerSector];
        var fwd = new Vector4[Planets.MaxPerSector];
        var pole = new Vector4[Planets.MaxPerSector];
        var drowns = new Vector3[Planets.MaxPerSector];
        var storm = new Vector4[Planets.MaxPerSector * Storms];
        int around = -1;
        for (int i = 0; i < planets.Length; i++)
        {
            var (layout, look) = (planets[i].Layout, planets[i].Look);
            float scale = unit > 0f ? 1f / (unit * look.Planet.Radius) : 0f; // its radii in a world unit
            if (look.Planet.RingsAround)
            {
                around = i;
                var light = NebulaLayout.Linear(look.Planet.RingColor) * NebulaLayout.Linear(look.SunColor) * look.Sunlight;
                mat.SetShaderParameter("ring_light", With(light, look.Planet.RingStart));
                mat.SetShaderParameter(
                    "ring_eye",
                    scale > 0f ? new Vector4(0f, 0f, 0f, scale) : With(layout.Pole * 0.02f, 0f)
                );
            }
            right[i] = With(layout.Right, layout.Extent);
            up[i] = With(layout.Up, layout.Distance);
            fwd[i] = With(layout.Fwd, layout.Churn);
            pole[i] = With(layout.Pole, 0f);
            drowns[i] = new Vector3(layout.Drowns, layout.DrownsWithin, scale);
            Array.Copy(layout.Storm, 0, storm, i * Storms, Storms);
            mat.SetShaderParameter(PlanetTexture[i], planets[i].Texture);
        }
        mat.SetShaderParameter("planet_right", right);
        mat.SetShaderParameter("planet_up", up);
        mat.SetShaderParameter("planet_fwd", fwd);
        mat.SetShaderParameter("planet_pole", pole);
        mat.SetShaderParameter("planet_drowns", drowns);
        mat.SetShaderParameter("planet_roam", unit > 0f ? SkyPlanet.Roam(_sectorRadius) : 0f);
        mat.SetShaderParameter("planet_storm", storm);
        mat.SetShaderParameter("ring_planet", around);
        mat.Shader = around < 0 ? _plainSky : _ringSky;
        mat.SetShaderParameter("planet_n", planets.Length);

        static Vector4 With(Vector3 v, float w) => new(v.X, v.Y, v.Z, w);
    }

    private void TakeOffPlanets()
    {
        WipePlanets(_mat);
        _planets = [];
        _planetFade = 1f; // nothing to wait for
        _churning = false;
    }

    private void WipePlanets(ShaderMaterial mat)
    {
        mat.Shader = _plainSky;
        mat.SetShaderParameter("planet_n", 0);
        foreach (var name in PlanetTexture)
            mat.SetShaderParameter(name, default(Variant));
    }

    private void TickPlanets(double delta)
    {
        _planetBaker!.Tick();
        if (_planetFade < 1f && Array.TrueForAll(_planets, p => p.Ready))
        {
            float fade = Mathf.Min(1f, _planetFade + (float)delta / PlanetSeconds);
            if (_planetFade == 0f)
                PutUpPlanets(fade);
            else
                _mat.SetShaderParameter("planet_fade", Mathf.SmoothStep(0f, 1f, _planetFade = fade));
        }
        if (_planets.Length > 0 && GetViewport().GetCamera3D() is { } camera)
        {
            RenderingServer.GlobalShaderParameterSet(EyeParam, camera.GlobalPosition);
            PlanetEye = camera.GlobalPosition.LimitLength(SkyPlanet.Roam(_sectorRadius)) / _planetUnit;
        }
        if (_churning || _backdrops.Exists(b => b.Churning))
        {
            _churn = (_churn + delta / ChurnSeconds) % 1.0;
            RenderingServer.GlobalShaderParameterSet(ChurnParam, (float)_churn);
        }
    }

    // Point the material at a sky. A kept one shows at once; a new one stays stars-only until _Process
    // sees its first cubemap finished.
    private void ShowSky(NebulaBaker.Sky? sky)
    {
        _sky = sky;
        _gasFade = sky is { LowReady: true } ? 1f : 0f;
        _fullMix = sky is { FullReady: true } ? 1f : 0f;
        _mat.SetShaderParameter("gas_fade", _gasFade);
        _mat.SetShaderParameter("full_mix", _fullMix);
        _mat.SetShaderParameter("gas_low", sky?.Low.Texture ?? default(Variant));
        _mat.SetShaderParameter("gas_full", sky is { FullReady: true } ? sky.Full!.Texture : default(Variant));
    }

    // Deterministic ulong seed from a sector id (splitmix64 finalizer over a mixed id).
    // Pure function of the id → identical backdrop for every player in that sector.
    private static ulong SeedFor(uint sectorId)
    {
        ulong h = sectorId * 0x9E3779B97F4A7C15UL + 0x1234567UL;
        h ^= h >> 30;
        h *= 0xBF58476D1CE4E5B9UL;
        h ^= h >> 27;
        h *= 0x94D049BB133111EBUL;
        h ^= h >> 31;
        return h;
    }
}
