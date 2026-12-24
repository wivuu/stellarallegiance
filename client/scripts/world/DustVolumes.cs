using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Godot;
using StellarAllegiance.Net;

// Bakes the dust of each sector into a 3D texture (see DustShaders) and keeps it for the length of the world.
// A sector is queued the moment its row arrives and baked a slice per frame, so that a gate only has to switch
// textures; a sector entered before its turn is finished on the spot. The clouds are the ones the server cuts
// radar range by (Simulation.Vision.cs), so thick dust on screen is thick dust to a sensor.
//
// Like NebulaBaker this needs the main RenderingDevice. Without one (headless, or the Compatibility renderer)
// Available is false and there is no dust.
public sealed class DustVolumes
{
    private const int LongSide = 160; // texels along the longest side of the sector's dust
    private const int Group = 8;
    private const int DetailSize = 128;
    private const int DetailLevels = 5;

    // The volume reaches this many cloud radii past a cloud's centre: noise bends the clouds outward.
    private const float Reach = 1.35f;

    // Optical depth across a cloud of density 1 and opacity 1, before noise cuts holes in it.
    private const float Thickness = 4.2f;

    public sealed class Sector
    {
        public required SectorEnv Env;
        internal Vector3 BoxMin,
            BoxSize;
        internal Vector3I Dim;
        internal float Extinction;
        internal Vector3 ToSun;
        internal Rid Clouds,
            BakeInput,
            Look,
            Density,
            Volume,
            DensitySet,
            LightSet;
        internal readonly Texture3Drd Texture = new();
        internal int NextSlice;

        // A grain held up to the light: the authored colour, brighter than the cloud around it.
        internal Color MoteColour
        {
            get
            {
                var c = Env.HasDustColor
                    ? new Color(Env.DustColorR, Env.DustColorG, Env.DustColorB)
                    : new Color(0.2f, 0.17f, 0.14f);
                float peak = Mathf.Max(0.01f, Mathf.Max(c.R, Mathf.Max(c.G, c.B)));
                return Colors.White.Lerp(new Color(c.R / peak, c.G / peak, c.B / peak), 0.7f) * (0.75f * Env.DustBrightness);
            }
        }

        internal int Slices => (Dim.Z + Group - 1) / Group;
        internal bool Ready => NextSlice >= 2 * Slices;

        // Let a material that includes DustShaders.Extinction see this dust.
        public void FeedTo(ShaderMaterial mat)
        {
            mat.SetShaderParameter("dust_volume", Texture);
            mat.SetShaderParameter("dust_min", BoxMin);
            mat.SetShaderParameter("dust_size", BoxSize);
            mat.SetShaderParameter("dust_extinction", Extinction);
        }
    }

    private readonly RenderingDevice? _rd = RenderingServer.GetRenderingDevice();
    private readonly Dictionary<uint, Sector> _sectors = new();
    private readonly List<Sector> _queue = new();
    private readonly List<Rid> _owned = new(); // everything that outlives a world
    private Rid _detailShader,
        _densityShader,
        _lightShader,
        _detailPipeline,
        _densityPipeline,
        _lightPipeline,
        _detailSet,
        _shrinkShader,
        _shrinkPipeline;
    private readonly Rid[] _detailLevels = new Rid[DetailLevels];
    private int _nextDetail;

    public bool Available { get; }
    internal Rid Detail { get; }
    internal Rid Linear { get; }
    internal Rid Tiling { get; }

    public DustVolumes()
    {
        if (_rd is null)
            return;
        (_detailShader, _detailPipeline) = Compute(_rd, DustShaders.Detail, "dust_detail");
        (_densityShader, _densityPipeline) = Compute(_rd, DustShaders.Density, "dust_density");
        (_lightShader, _lightPipeline) = Compute(_rd, DustShaders.Light, "dust_light");
        (_shrinkShader, _shrinkPipeline) = Compute(_rd, DustShaders.Shrink, "dust_shrink");
        foreach (var shader in new[] { _shrinkShader, _detailShader, _densityShader, _lightShader })
            if (shader.IsValid)
                _owned.Add(shader); // takes its pipeline and sets with it
        if (_owned.Count < 4)
            return;
        Linear = Keep(_rd.SamplerCreate(Filter(RenderingDevice.SamplerRepeatMode.ClampToEdge)));
        Tiling = Keep(_rd.SamplerCreate(Filter(RenderingDevice.SamplerRepeatMode.Repeat)));
        Detail = Keep(CreateVolume(Vector3I.One * DetailSize, RenderingDevice.DataFormat.R8Unorm, DetailLevels));
        for (int i = 0; i < DetailLevels; i++)
            _detailLevels[i] = _rd.TextureCreateSharedFromSlice( // goes when Detail goes
                new RDTextureView(),
                Detail,
                0,
                (uint)i,
                1,
                RenderingDevice.TextureSliceType.Slice3D
            );
        _detailSet = _rd.UniformSetCreate([Image(0, _detailLevels[0])], _detailShader, 0);
        Available = true;
    }

    private Rid Keep(Rid rid)
    {
        _owned.Add(rid);
        return rid;
    }

    private static RDSamplerState Filter(RenderingDevice.SamplerRepeatMode edge) =>
        new()
        {
            MipFilter = RenderingDevice.SamplerFilter.Linear,
            MinFilter = RenderingDevice.SamplerFilter.Linear,
            MagFilter = RenderingDevice.SamplerFilter.Linear,
            RepeatU = edge,
            RepeatV = edge,
            RepeatW = edge,
        };

    internal static (Rid Shader, Rid Pipeline) Compute(RenderingDevice rd, string source, string name)
    {
        var glsl = new RDShaderSource { Language = RenderingDevice.ShaderLanguage.Glsl, SourceCompute = source };
        var spirv = rd.ShaderCompileSpirVFromSource(glsl);
        if (spirv.CompileErrorCompute.Length > 0)
        {
            Log.Error($"[Dust] {name} failed to compile, sectors will show no dust: {spirv.CompileErrorCompute}");
            return default;
        }
        var shader = rd.ShaderCreateFromSpirV(spirv, name);
        return (shader, rd.ComputePipelineCreate(shader));
    }

    internal static RDUniform Image(int binding, Rid texture) => Bind(RenderingDevice.UniformType.Image, binding, texture);

    internal static RDUniform Buffer(int binding, Rid buffer) =>
        Bind(RenderingDevice.UniformType.UniformBuffer, binding, buffer);

    internal static RDUniform Sampled(int binding, Rid sampler, Rid texture) =>
        Bind(RenderingDevice.UniformType.SamplerWithTexture, binding, sampler, texture);

    private static RDUniform Bind(RenderingDevice.UniformType type, int binding, params Rid[] ids)
    {
        var uniform = new RDUniform { UniformType = type, Binding = binding };
        foreach (var id in ids)
            uniform.AddId(id);
        return uniform;
    }

    // Queue a sector's dust ahead of anyone going there. A sector asked for again keeps what it has.
    public void Want(uint id, SectorEnv? env)
    {
        if (!Available || env is not { HasDust: true } || env.DustClouds.Length == 0 || _sectors.ContainsKey(id))
            return;
        _queue.Add(_sectors[id] = Create(env));
    }

    // The finished dust of a sector, null where there is none.
    public Sector? Show(uint id, SectorEnv? env)
    {
        Want(id, env);
        if (env is not { HasDust: true } || !_sectors.TryGetValue(id, out var sector))
            return null;
        while (_nextDetail < DetailSize / Group)
            BakeDetail();
        while (!sector.Ready)
            BakeSlice(sector);
        _queue.Remove(sector);
        return sector;
    }

    // One slice of one sector per frame, about a millisecond on a laptop GPU.
    public void Tick()
    {
        if (_queue.Count == 0)
            return;
        if (_nextDetail < DetailSize / Group)
        {
            BakeDetail();
            return;
        }
        BakeSlice(_queue[0]);
        if (_queue[0].Ready)
            _queue.RemoveAt(0);
    }

    // A world rebuild: the sectors stream in again.
    public void Clear()
    {
        foreach (var sector in _sectors.Values)
        {
            sector.Texture.TextureRdRid = default;
            foreach (var rid in new[] { sector.Volume, sector.Density, sector.Look, sector.BakeInput, sector.Clouds })
                if (rid.IsValid)
                    _rd!.FreeRid(rid);
        }
        _sectors.Clear();
        _queue.Clear();
    }

    public void Free()
    {
        Clear();
        foreach (var rid in _owned)
            _rd!.FreeRid(rid);
        _owned.Clear();
    }

    private Sector Create(SectorEnv env)
    {
        Vector3 lo = Vector3.Inf,
            hi = -Vector3.Inf;
        float radius = 0f,
            density = 0f;
        foreach (var c in env.DustClouds)
        {
            var at = new Vector3(c.PosX, c.PosY, c.PosZ);
            lo = lo.Min(at - Vector3.One * c.Radius * Reach);
            hi = hi.Max(at + Vector3.One * c.Radius * Reach);
            radius += c.Radius / env.DustClouds.Length;
            density += c.Density / env.DustClouds.Length;
        }
        Vector3 size = hi - lo;
        float texel = size[(int)size.MaxAxisIndex()] / LongSide;
        int Texels(float length) => Mathf.CeilToInt(length / texel / Group) * Group;
        var dim = new Vector3I(Texels(size.X), Texels(size.Y), Texels(size.Z));
        var sector = new Sector
        {
            Env = env,
            BoxMin = lo,
            BoxSize = size,
            Dim = dim,
            Extinction = Thickness * density * Mathf.Clamp(env.DustOpacity, 0f, 1f) * env.DustDensity / (2f * radius),
            ToSun = SunDirection(env),
        };

        var rng = new RandomNumberGenerator { Seed = SeedOf(env.DustClouds) };
        var clouds = new List<Vector4>();
        foreach (var c in env.DustClouds)
        {
            // A tilted, stretched ball, no two alike, that keeps the volume of the sphere the server uses.
            var stretch = new Vector3(rng.RandfRange(0.8f, 1.25f), rng.RandfRange(0.7f, 1f), rng.RandfRange(0.8f, 1.25f));
            var axis = new Vector3(rng.Randfn(), rng.Randfn(), rng.Randfn()).Normalized();
            var into = new Basis(axis, rng.RandfRange(0f, Mathf.Tau)).Transposed();
            var at = new Vector3(c.PosX, c.PosY, c.PosZ);
            for (int i = 0; i < 3; i++)
            {
                Vector3 row = new Vector3(into.X[i], into.Y[i], into.Z[i]) / (c.Radius * stretch[i]);
                clouds.Add(new Vector4(row.X, row.Y, row.Z, -row.Dot(at)));
            }
            clouds.Add(new Vector4(Mathf.Max(0.05f, c.Density), 0f, 0f, 0f));
        }
        byte[] cloudBytes = Pack(clouds);
        sector.Clouds = _rd!.StorageBufferCreate((uint)cloudBytes.Length, cloudBytes);

        byte[] input = Pack([Vec(lo, sector.Extinction), Vec(size, radius), Vec(sector.ToSun, 0f)]);
        byte[] tail = MemoryMarshal
            .AsBytes<int>(
                new[]
                {
                    rng.RandiRange(-500, 500),
                    rng.RandiRange(-500, 500),
                    rng.RandiRange(-500, 500),
                    env.DustClouds.Length,
                }
            )
            .ToArray();
        byte[] all = [.. input, .. tail];
        sector.BakeInput = _rd.UniformBufferCreate((uint)all.Length, all);

        sector.Density = CreateVolume(dim);
        sector.Volume = CreateVolume(dim);
        var cloudList = Bind(RenderingDevice.UniformType.StorageBuffer, 1, sector.Clouds);
        sector.DensitySet = _rd.UniformSetCreate(
            [Buffer(0, sector.BakeInput), cloudList, Image(2, sector.Density)],
            _densityShader,
            0
        );
        sector.LightSet = _rd.UniformSetCreate(
            [Buffer(0, sector.BakeInput), Sampled(1, Linear, sector.Density), Image(2, sector.Volume)],
            _lightShader,
            0
        );
        byte[] look = PackLook(sector, null);
        sector.Look = _rd.UniformBufferCreate((uint)look.Length, look);
        return sector;
    }

    private Rid CreateVolume(
        Vector3I dim,
        RenderingDevice.DataFormat format = RenderingDevice.DataFormat.R8G8B8A8Unorm,
        int levels = 1
    ) =>
        _rd!.TextureCreate(
            new RDTextureFormat
            {
                TextureType = RenderingDevice.TextureType.Type3D,
                Format = format,
                Mipmaps = (uint)levels,
                Width = (uint)dim.X,
                Height = (uint)dim.Y,
                Depth = (uint)dim.Z,
                UsageBits = RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.StorageBit,
            },
            new RDTextureView()
        );

    private void BakeDetail()
    {
        Dispatch(_detailPipeline, _detailSet, _nextDetail, DetailSize / Group, DetailSize / Group);
        if (++_nextDetail < DetailSize / Group)
            return;
        for (int i = 1; i < DetailLevels; i++)
        {
            int groups = (DetailSize >> i) / Group;
            Rid set = _rd!.UniformSetCreate([Image(0, _detailLevels[i - 1]), Image(1, _detailLevels[i])], _shrinkShader, 0);
            Dispatch(_shrinkPipeline, set, 0, groups, groups, groups);
            _rd.FreeRid(set);
        }
    }

    // All of the density first: the light needs its surroundings.
    private void BakeSlice(Sector s)
    {
        bool light = s.NextSlice >= s.Slices;
        Dispatch(
            light ? _lightPipeline : _densityPipeline,
            light ? s.LightSet : s.DensitySet,
            s.NextSlice % s.Slices,
            s.Dim.X / Group,
            s.Dim.Y / Group
        );
        s.NextSlice++;
        if (!s.Ready)
            return;
        _rd!.FreeRid(s.Density); // and the two sets that used it
        s.Density = default;
        s.Texture.TextureRdRid = s.Volume;
    }

    private void Dispatch(Rid pipeline, Rid set, int slice, int groupsX, int groupsY, int groupsZ = 1)
    {
        byte[] push = MemoryMarshal.AsBytes<int>(new[] { 0, 0, slice * Group, 0 }).ToArray();
        long list = _rd!.ComputeListBegin();
        _rd.ComputeListBindComputePipeline(list, pipeline);
        _rd.ComputeListBindUniformSet(list, set, 0);
        _rd.ComputeListSetPushConstant(list, push, (uint)push.Length);
        _rd.ComputeListDispatch(list, (uint)groupsX, (uint)groupsY, (uint)groupsZ);
        _rd.ComputeListEnd();
    }

    internal void UpdateLook(Sector sector, DustShadowMap? shadows)
    {
        byte[] look = PackLook(sector, shadows);
        _rd!.BufferUpdate(sector.Look, 0, (uint)look.Length, look);
    }

    // In the order of the Look block in DustShaders. The authored dust colour is what the dust looks like in
    // plain light, so it doubles as the share of light the grains throw back.
    private static byte[] PackLook(Sector s, DustShadowMap? shadows)
    {
        var env = s.Env;
        var dust = env.HasDustColor
            ? new Color(env.DustColorR, env.DustColorG, env.DustColorB)
            : new Color(0.2f, 0.17f, 0.14f);
        var sun = env.HasSunColor ? new Color(env.SunColorR, env.SunColorG, env.SunColorB) : new Color(1f, 0.85f, 0.6f);
        float energy = env.SunEnergy >= 0f ? env.SunEnergy : 1.3f;
        float ambient = env.SunAmbient >= 0f ? env.SunAmbient : 0.25f;
        var sunlight = env.HasSun
            ? new Vector3(sun.R, sun.G, sun.B) * (0.5f * Mathf.Sqrt(energy) * env.DustBrightness)
            : Vector3.Zero;
        var skylight = new Vector3(0.75f, 0.85f, 1f) * (0.9f * ambient * env.DustBrightness);
        var warm = new Vector3(dust.R * 1.12f, dust.G, dust.B * 0.88f);
        var cool = new Vector3(dust.R * 0.74f, dust.G * 0.8f, dust.B * 0.95f);
        return Pack([
            Vec(s.BoxMin, s.Extinction),
            Vec(s.BoxSize, 0f),
            Vec(s.ToSun, shadows != null ? 1f : 0f),
            Vec(sunlight, 0f),
            Vec(skylight, 0f),
            Vec(warm, 0f),
            Vec(cool, 0f),
            shadows?.RowU ?? default,
            shadows?.RowV ?? default,
            shadows?.RowDown ?? default,
        ]);
    }

    private static Vector4 Vec(Vector3 v, float w) => new(v.X, v.Y, v.Z, w);

    private static byte[] Pack(List<Vector4> rows)
    {
        var data = new float[rows.Count * 4];
        for (int i = 0; i < data.Length; i++)
            data[i] = rows[i / 4][i % 4];
        return MemoryMarshal.AsBytes<float>(data).ToArray();
    }

    // From the row, not from the live light: a sector is baked before anyone stands in it.
    private static Vector3 SunDirection(SectorEnv env)
    {
        var dir = new Vector3(env.SunDirX, env.SunDirY, env.SunDirZ);
        return env.HasSun && dir.LengthSquared() > 1e-6f ? dir.Normalized() : new Vector3(0.35f, 0.71f, 0.61f).Normalized();
    }

    // The same clouds on every client: the seed comes from where the server put them.
    private static ulong SeedOf(DustCloud[] clouds)
    {
        ulong h = 1469598103934665603UL;
        foreach (var c in clouds)
        foreach (float f in new[] { c.PosX, c.PosY, c.PosZ, c.Radius })
        {
            h ^= (uint)Mathf.RoundToInt(f * 4f);
            h *= 1099511628211UL;
        }
        return h;
    }
}
