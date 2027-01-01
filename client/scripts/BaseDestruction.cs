using System;
using System.Collections.Generic;
using Godot;

// A station dying, client visual only. One ship blast scaled up would just look like a small explosion
// seen close, so it goes in stages: bursts chain across the hull, quicker and quicker, each scorching it and
// putting windows out; then one long detonation with mid-size blasts around it burns the hull down to a
// charred wreck (BaseWreck), and small fires keep popping afterwards. Every station draws its own order,
// places and sizes. Parent it to the base's node, at the base's centre; it frees itself.
public partial class BaseDestruction : Node3D
{
    internal const double ChainSeconds = 1.9;
    internal const int ChainBursts = 16;
    private const int MidBlasts = 7;
    private const int LateFires = 9;
    private const double Life = ChainSeconds + BaseWreck.CoolSeconds + 1.0;

    private readonly record struct Burst(double At, Vector3 Pos, float Radius, int Pieces, float Pitch);

    private readonly Queue<Burst> _bursts = new();
    private float _radius;
    private MeshRaycaster? _surface;
    private BaseWreck? _wreck;
    private Action _lightsOut = null!;
    private bool _dark;
    private double _age;

    // `surface` finds the hull so bursts sit on it (null = scatter them through the volume), `wreck` is that
    // hull still intact, and `lightsOut` runs at the main blast.
    public static BaseDestruction Create(float radius, MeshRaycaster? surface, BaseWreck? wreck, Action lightsOut) =>
        new()
        {
            Name = "BaseDestruction",
            _radius = radius,
            _surface = surface,
            _wreck = wreck,
            _lightsOut = lightsOut,
        };

    public override void _Ready()
    {
        var bursts = new List<Burst>();
        for (int i = 0; i < ChainBursts; i++)
        {
            // Square root spacing: the gaps shrink as the station loses its hold.
            double at = ChainSeconds * Math.Sqrt((i + 0.6 * GD.Randf()) / ChainBursts);
            bursts.Add(new Burst(at, OnHull(), _radius * Range(0.1f, 0.24f), 3, Range(0.75f, 1f)));
        }
        // The main one is two blasts in one: fire bigger than the station, and wreckage sized well below it.
        bursts.Add(new Burst(ChainSeconds, Vector3.Zero, _radius * 1.7f, 0, 0.42f));
        bursts.Add(new Burst(ChainSeconds, Vector3.Zero, _radius * 0.55f, 40, 0.5f));
        for (int i = 0; i < MidBlasts; i++)
        {
            double at = ChainSeconds + Range(0.05f, 1.1f);
            bursts.Add(new Burst(at, OnHull(), _radius * Range(0.24f, 0.42f), 8, Range(0.5f, 0.65f)));
        }
        for (int i = 0; i < LateFires; i++)
        {
            double at = ChainSeconds + Range(1.8f, 9f);
            bursts.Add(new Burst(at, OnHull(), _radius * Range(0.05f, 0.12f), 2, Range(0.8f, 1.1f)));
        }
        bursts.Sort((a, b) => a.At.CompareTo(b.At));
        foreach (var burst in bursts)
            _bursts.Enqueue(burst);
    }

    public override void _Process(double delta)
    {
        _age += delta;
        while (_bursts.TryPeek(out var burst) && burst.At <= _age)
        {
            _bursts.Dequeue();
            var boom = ExplosionEffect.CreateSized(burst.Radius, burst.Pieces);
            boom.Position = burst.Pos;
            AddChild(boom);
            if (burst.At < ChainSeconds)
                _wreck?.Scorch(ToGlobal(burst.Pos), burst.Radius * 1.7f, _age);
            if (IsVisibleInTree())
                SfxManager.Instance?.PlayAt(SfxManager.BlastOf(burst.Radius), ToGlobal(burst.Pos), pitch: burst.Pitch);
        }
        _wreck?.Advance(_age);
        if (!_dark && _age >= ChainSeconds)
        {
            _dark = true;
            _lightsOut();
        }
        if (_age >= Life)
            QueueFree();
    }

    // A random point just off the hull's surface, found by looking inward from outside.
    private Vector3 OnHull()
    {
        for (int attempt = 0; attempt < 6; attempt++)
        {
            Vector3 dir = Direction();
            Vector3 aim = Direction() * _radius * 0.45f * GD.Randf();
            if (
                _surface != null
                && _surface.IntersectSegment(
                    ToGlobal(aim + dir * _radius * 2.5f),
                    ToGlobal(aim),
                    out Vector3 hit,
                    out Vector3 normal
                )
            )
                return ToLocal(hit + normal * _radius * 0.02f);
        }
        return Direction() * _radius * 0.5f * GD.Randf();
    }

    private static Vector3 Direction() =>
        new Vector3((float)GD.Randfn(0, 1), (float)GD.Randfn(0, 1), (float)GD.Randfn(0, 1) + 1e-4f).Normalized();

    private static float Range(float min, float max) => (float)GD.RandRange(min, max);
}

// A dying station's hull, from intact to what is left of it: charred, eaten through, its ends torn off, the
// torn edges glowing until they cool. The hull keeps its meshes and only its materials are replaced, by ones
// that start out looking exactly like the originals, so nothing jumps when the destruction begins. The wreck
// stays because the hull is still solid, on the server and in prediction.
public sealed class BaseWreck
{
    private static readonly StringName ScorchesParam = "scorches";
    private static readonly StringName BurntParam = "burnt";
    private static readonly StringName PowerParam = "power";
    private static readonly StringName HeatParam = "heat";
    private static readonly StringName ScorchHeatParam = "scorch_heat";

    internal const double CoolSeconds = 30;
    private const double BurnLead = 0.25; // the hull starts to go this long before the main blast
    private const double BurnSeconds = 1.6;

    private const int BiteCount = 3; // the shader's `bites`
    private static Shader? _shader;

    private readonly List<ShaderMaterial> _materials = [];
    private readonly Vector4[] _scorches = new Vector4[BaseDestruction.ChainBursts]; // world position, reach now
    private readonly (float Reach, double At)[] _scorchGrowth = new (float, double)[BaseDestruction.ChainBursts];
    private int _scorchCount;

    internal static void WarmShaders() => _shader ??= new Shader { Code = WreckShader };

    // Take over the look of `hull`, which still looks intact until Advance moves it on.
    public BaseWreck(Node3D hull, MeshRaycaster surface, Vector3 center, float radius)
    {
        WarmShaders();
        var bites = Bites(surface, center, radius);
        var copies = new Dictionary<Material, ShaderMaterial>();
        Replace(hull);

        void Replace(Node node)
        {
            if (node is MeshInstance3D { Mesh: not null, Visible: true } mesh)
                for (int i = 0; i < mesh.Mesh.GetSurfaceCount(); i++)
                    if (mesh.GetActiveMaterial(i) is BaseMaterial3D look)
                    {
                        if (!copies.TryGetValue(look, out var copy))
                        {
                            copies[look] = copy = CopyOf(look);
                            copy.SetShaderParameter("bites", bites);
                            _materials.Add(copy);
                        }
                        mesh.SetSurfaceOverrideMaterial(i, copy);
                    }
            foreach (var child in node.GetChildren())
                Replace(child);
        }
    }

    // A burst on the hull at `age`: a scorched patch grows there to `reach` units.
    public void Scorch(Vector3 at, float reach, double age)
    {
        if (_scorchCount == _scorches.Length)
            return;
        _scorches[_scorchCount] = new Vector4(at.X, at.Y, at.Z, 0f);
        _scorchGrowth[_scorchCount++] = (reach, age);
    }

    // The hull as it looks `age` seconds into the destruction.
    public void Advance(double age)
    {
        double sinceBlast = age - BaseDestruction.ChainSeconds;
        for (int i = 0; i < _scorchCount; i++)
        {
            var (reach, at) = _scorchGrowth[i];
            _scorches[i].W = reach * Mathf.Sqrt((float)Math.Clamp((age - at) / 1.1, 0, 1));
        }
        float burnt = Mathf.SmoothStep(0f, 1f, (float)Math.Clamp((sinceBlast + BurnLead) / BurnSeconds, 0, 1));
        float power = sinceBlast < 0 ? 1f - 0.8f * (float)(age / BaseDestruction.ChainSeconds) : 0f;
        foreach (var material in _materials)
        {
            material.SetShaderParameter(ScorchesParam, _scorches);
            material.SetShaderParameter(BurntParam, burnt);
            material.SetShaderParameter(PowerParam, power);
            material.SetShaderParameter(HeatParam, 1f - (float)Math.Clamp(sinceBlast / CoolSeconds, 0, 1));
            material.SetShaderParameter(ScorchHeatParam, 1f - (float)Math.Clamp((sinceBlast - 0.5) / 5.0, 0, 1));
        }
    }

    // Straight to the end: a wreck found long after the fact.
    public void Finish() => Advance(BaseDestruction.ChainSeconds + CoolSeconds);

    // Where the big chunks are missing, as world position and size. They sit on the parts that stick out
    // furthest: losing those breaks the outline, and few pilots fly close enough there to notice that the
    // hull is still solid. Drawn from the station's place in the world, so every client sees the same wreck.
    private static Vector4[] Bites(MeshRaycaster surface, Vector3 center, float radius)
    {
        var rng = new RandomNumberGenerator { Seed = (ulong)GD.Hash(center) };
        var tips = new List<Vector3>();
        for (int i = 0; i < 300; i++)
        {
            Vector3 dir = new Vector3(rng.Randfn(), rng.Randfn(), rng.Randfn() + 1e-4f).Normalized();
            if (surface.IntersectSegment(center + dir * radius * 2.5f, center, out Vector3 hit, out _))
                tips.Add(hit);
        }
        // Some chance in the ranking, or stations of one type would all lose the same ends.
        var reach = new Dictionary<Vector3, float>();
        foreach (var tip in tips)
            reach[tip] = tip.DistanceTo(center) * rng.RandfRange(0.8f, 1f);
        tips.Sort((a, b) => reach[b].CompareTo(reach[a]));

        var bites = new Vector4[BiteCount];
        int found = 0;
        foreach (var tip in tips)
        {
            bool apart = true;
            for (int i = 0; i < found; i++)
                apart &= tip.DistanceTo(new Vector3(bites[i].X, bites[i].Y, bites[i].Z)) > radius * 0.75f;
            if (!apart)
                continue;
            bites[found++] = new Vector4(tip.X, tip.Y, tip.Z, radius * rng.RandfRange(0.42f, 0.62f));
            if (found == BiteCount)
                break;
        }
        return bites;
    }

    // Everything the station models' own materials use.
    private static ShaderMaterial CopyOf(BaseMaterial3D look)
    {
        var copy = new ShaderMaterial { Shader = _shader };
        void Set(string name, Variant value) => copy.SetShaderParameter(name, value);
        Set("albedo", look.AlbedoColor);
        Set("albedo_tex", look.AlbedoTexture);
        if (look.DetailEnabled)
            Set("paint_tex", look.DetailAlbedo); // ModelPaint
        Set("metallic", look.Metallic);
        Set("metallic_tex", look.MetallicTexture);
        Set("metallic_channel", Channel(look.MetallicTextureChannel));
        Set("specular", look.MetallicSpecular);
        Set("roughness", look.Roughness);
        Set("roughness_tex", look.RoughnessTexture);
        Set("roughness_channel", Channel(look.RoughnessTextureChannel));
        Set("normal_tex", look.NormalTexture);
        Set("normal_scale", look.NormalEnabled ? look.NormalScale : 0f);
        if (look.AOEnabled)
        {
            Set("ao_tex", look.AOTexture);
            Set("ao_channel", Channel(look.AOTextureChannel));
            Set("ao_light_affect", look.AOLightAffect);
        }
        if (look.EmissionEnabled)
        {
            bool multiply = look.EmissionOperator == BaseMaterial3D.EmissionOperatorEnum.Multiply;
            Set("emission_tex", look.EmissionTexture);
            // Added to a missing texture, the original counts that as black.
            Set(
                "emission_mul",
                multiply ? look.Emission
                    : look.EmissionTexture == null ? Colors.Black
                    : Colors.White
            );
            Set("emission_add", multiply ? Colors.Black : look.Emission);
            Set("emission_energy", look.EmissionEnergyMultiplier);
        }
        return copy;

        static Vector4 Channel(BaseMaterial3D.TextureChannel channel) =>
            channel switch
            {
                BaseMaterial3D.TextureChannel.Red => new Vector4(1f, 0f, 0f, 0f),
                BaseMaterial3D.TextureChannel.Green => new Vector4(0f, 1f, 0f, 0f),
                BaseMaterial3D.TextureChannel.Blue => new Vector4(0f, 0f, 1f, 0f),
                BaseMaterial3D.TextureChannel.Alpha => new Vector4(0f, 0f, 0f, 1f),
                _ => new Vector4(1f / 3f, 1f / 3f, 1f / 3f, 0f),
            };
    }

    private const string WreckShader = """
        shader_type spatial;
        // Burley, as the engine's own materials: a shader's default shading is a different one.
        render_mode cull_disabled, diffuse_burley;

        // The original look (CopyOf).
        uniform vec4 albedo : source_color = vec4(1.0);
        uniform sampler2D albedo_tex : source_color, hint_default_white, filter_linear_mipmap, repeat_enable;
        uniform sampler2D paint_tex : source_color, hint_default_transparent, filter_linear_mipmap, repeat_enable;
        uniform float metallic = 0.0;
        uniform sampler2D metallic_tex : hint_default_white, filter_linear_mipmap, repeat_enable;
        uniform vec4 metallic_channel = vec4(1.0, 0.0, 0.0, 0.0);
        uniform float specular = 0.5;
        uniform float roughness = 1.0;
        uniform sampler2D roughness_tex : hint_default_white, filter_linear_mipmap, repeat_enable;
        uniform vec4 roughness_channel = vec4(1.0, 0.0, 0.0, 0.0);
        uniform sampler2D normal_tex : hint_normal, filter_linear_mipmap, repeat_enable;
        uniform float normal_scale = 0.0;
        uniform sampler2D ao_tex : hint_default_white, filter_linear_mipmap, repeat_enable;
        uniform vec4 ao_channel = vec4(1.0, 0.0, 0.0, 0.0);
        uniform float ao_light_affect = 0.0;
        uniform sampler2D emission_tex : source_color, hint_default_white, filter_linear_mipmap, repeat_enable;
        uniform vec4 emission_mul : source_color = vec4(1.0);
        uniform vec4 emission_add : source_color = vec4(0.0);
        uniform float emission_energy = 0.0;

        // The damage (Advance). These defaults are the intact hull.
        uniform float burnt = 0.0; // 0 whole .. 1 the finished wreck
        uniform float heat = 1.0; // glow of the torn edges
        uniform float power = 1.0; // share of the windows still lit
        uniform float scorch_heat = 1.0; // glow of the scorched patches
        uniform vec4 scorches[16]; // a burnt patch each: world position and reach; 0 = none
        uniform vec4 bites[3]; // a chunk that goes missing each: world position and size; 0 = none
        varying vec3 at;

        float hash(vec3 p) {
            p = fract(p * 0.3183099 + 0.1);
            p *= 17.0;
            return fract(p.x * p.y * p.z * (p.x + p.y + p.z));
        }
        float value_noise(vec3 p) {
            vec3 i = floor(p);
            vec3 f = fract(p);
            f = f * f * (3.0 - 2.0 * f);
            return mix(
                mix(mix(hash(i), hash(i + vec3(1, 0, 0)), f.x),
                    mix(hash(i + vec3(0, 1, 0)), hash(i + vec3(1, 1, 0)), f.x), f.y),
                mix(mix(hash(i + vec3(0, 0, 1)), hash(i + vec3(1, 0, 1)), f.x),
                    mix(hash(i + vec3(0, 1, 1)), hash(i + vec3(1, 1, 1)), f.x), f.y), f.z);
        }

        // Below zero inside the chunk, on the same scale as `left`.
        float outside(vec4 bite, float ragged) {
            return bite.w > 0.0 ? (distance(at, bite.xyz) / bite.w - 0.7 - 0.65 * ragged) * 0.45 : 1.0;
        }

        void vertex() {
            at = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
        }

        void fragment() {
            // Small holes, and big bites with ragged edges.
            float n = value_noise(at * 0.034) * 0.66 + value_noise(at * 0.15) * 0.22 + value_noise(at * 0.7) * 0.12;
            float left = 0.57 - n; // below zero the hull is gone
            float ragged = value_noise(at * 0.09 + 3.0) * 0.6 + value_noise(at * 0.35) * 0.28 + value_noise(at * 1.3) * 0.12;
            for (int i = 0; i < 3; i++)
                left = min(left, outside(bites[i], ragged));
            // Nothing in `left` is below -0.61, so this much more keeps the intact hull clear of any effect;
            // taking it away burns each hole open from its middle.
            left += (1.0 - burnt) * 0.9;
            if (left < 0.0)
                discard;

            float scorch = 0.0;
            for (int i = 0; i < 16; i++) {
                if (scorches[i].w > 0.0)
                    scorch = max(scorch, smoothstep(1.0, 0.4, distance(at, scorches[i].xyz) / scorches[i].w + ragged - 0.5));
            }
            float soot = smoothstep(0.22, 0.02, left);
            // How far this spot has gone from its old look to charred; the last of the hull follows the fire.
            float spread = smoothstep(0.0, 0.35, burnt * 1.35 - value_noise(at * 0.05 + 19.0));
            float charred = max(max(scorch * 0.9, soot), spread);

            float blotch = smoothstep(0.3, 0.7, value_noise(at * 0.06 + 11.0));
            float shade = mix(mix(0.36, 0.15, blotch), 0.035, max(soot, scorch * 0.75 * (1.0 - burnt)));
            vec3 base = texture(albedo_tex, UV).rgb * albedo.rgb;
            vec4 paint = texture(paint_tex, UV);
            base = mix(base, paint.rgb, paint.a);
            // Seen through a hole, the inside is darker still.
            ALBEDO = mix(base, base * shade * (FRONT_FACING ? 1.0 : 0.35), charred);
            METALLIC = mix(dot(texture(metallic_tex, UV), metallic_channel) * metallic, 0.3, charred);
            ROUGHNESS = mix(dot(texture(roughness_tex, UV), roughness_channel) * roughness, 0.85, charred);
            SPECULAR = specular;
            NORMAL_MAP = texture(normal_tex, UV).rgb;
            NORMAL_MAP_DEPTH = normal_scale;
            AO = dot(texture(ao_tex, UV), ao_channel);
            AO_LIGHT_AFFECT = ao_light_affect;

            // The windows go out section by section, some stuttering first.
            vec3 section = floor(at / 14.0);
            float stutter = power < 1.0 ? 0.3 * step(0.6, hash(section + floor(TIME * 16.0))) : 0.0;
            float lit = power >= 1.0 ? 1.0 : step(hash(section), power - stutter);
            vec3 windows = (emission_add.rgb + texture(emission_tex, UV).rgb * emission_mul.rgb) * emission_energy;

            // Patchy embers along the tears, broad while the hull is burning away and drawing back to the
            // very edge as they cool.
            float burning = 4.0 * burnt * (1.0 - burnt);
            float patches = max(smoothstep(0.45, 0.8, value_noise(at * 0.12 + 7.0)), burning);
            float rim = smoothstep(0.03 * heat + 0.05 * burning + 0.003, 0.0, left) * patches * heat;
            // Scorched plating glows along veins.
            float veins = smoothstep(0.8, 1.0, 1.0 - abs(2.0 * value_noise(at * 0.3 + 5.0) - 1.0));
            rim = max(rim, smoothstep(0.7, 1.0, scorch) * veins * scorch_heat * 0.6);
            EMISSION = windows * lit * (1.0 - charred)
                + mix(vec3(1.0, 0.09, 0.0), vec3(1.0, 0.36, 0.05), rim * heat) * rim * 3.0;
        }
        """;
}
