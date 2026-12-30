using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Godot;

// Marches sector skies into cubemaps with a compute shader, a few small tiles per frame.
//
// Nobody should wait for a sky after a gate, so every sector of the map is queued the moment its row
// arrives (Want) and each sky is baked twice: a small cubemap for ALL sectors first (about a tenth of a
// second each), then the sharp ones, the sector on screen before the rest. A sector entered early shows
// its small sky at once and sharpens in place. Finished skies are kept, up to a memory limit.
//
// Everything runs on the main RenderingDevice, which is only reachable from the thread that renders: the
// main thread, under the project's default threading model. Without a RenderingDevice (headless, or the
// Compatibility renderer) Available is false and the sky shows stars only.
public sealed class NebulaBaker
{
    private const int LowSize = 128; // under 1 MB per sky
    private const long FullMemoryLimit = 200L << 20; // all sharp cubemaps together
    private const int MaxSkies = 64;

    // Tiles stay small because one long dispatch can hit the GPU's watchdog, which shows up as blank blocks.
    private const int TileSize = 32;
    private const int GroupSize = 8;
    private const int MaxTilesPerFrame = 24;
    private const int StartTilesPerFrame = 8;
    private const int MinTilesPerFrame = 2;
    private const int FramesBeforeJudging = 5;
    private const int FramesPerCapStep = 12;

    public sealed class Sky
    {
        public required NebulaLook Look;
        public required NebulaLayout Layout;
        public Cubemap Low = null!;
        public Cubemap? Full; // null until its turn comes, and again after an eviction
        internal bool Wanted; // belongs to the current world
        internal long LastShown;
        internal Rid Params;

        public bool LowReady => Low.Ready;
        public bool FullReady => Full is { Ready: true };
    }

    public sealed class Cubemap
    {
        public readonly TextureCubemapRD Texture = new();
        internal int Size;
        internal int NextTile;
        internal Rid Rid;
        internal readonly Rid[] Slices = new Rid[6];
        internal readonly Rid[] Sets = new Rid[6];

        internal int Tiles => 6 * (Size / TileSize) * (Size / TileSize);
        public bool Ready => NextTile >= Tiles;
    }

    private static byte[]? _compiled; // the shader, for every baker after the first: compiling it takes a few frames

    private readonly RenderingDevice? _rd = RenderingServer.GetRenderingDevice();
    private readonly List<Sky> _skies = new(); // in the order they were first asked for
    private Sky? _shown;
    private long _showCount;
    private int _fullSize;
    private Rid _shader;
    private Rid _pipeline;

    private double _idleFrame = 1.0 / 60.0; // smoothed frame time while nothing bakes
    private int _tiles = StartTilesPerFrame;
    private int _tileCap = MaxTilesPerFrame;
    private int _bakingFrames;

    public bool Available => _pipeline.IsValid;

    // True when every sky of the current world that fits in memory is sharp.
    public bool Idle => !Available || NextJob() is null;

    public int SharpSkies => _skies.Count(s => s.FullReady);

    public NebulaBaker(int fullSize)
    {
        _fullSize = fullSize;
        if (_rd is null)
            return;
        if (_compiled is null)
        {
            var source = new RDShaderSource
            {
                Language = RenderingDevice.ShaderLanguage.Glsl,
                SourceCompute = NebulaShaders.Bake,
            };
            var spirv = _rd.ShaderCompileSpirVFromSource(source);
            if (spirv.CompileErrorCompute.Length > 0)
            {
                Log.Error(
                    $"[Nebula] bake shader failed to compile, the sky will show stars only: {spirv.CompileErrorCompute}"
                );
                return;
            }
            _compiled = spirv.BytecodeCompute;
        }
        _shader = _rd.ShaderCreateFromSpirV(new RDShaderSpirV { BytecodeCompute = _compiled }, "nebula_bake");
        _pipeline = _rd.ComputePipelineCreate(_shader);
    }

    // A world rebuild: nothing from the old one is wanted any more. Its skies stay until their memory is
    // needed, because the next match is often on the same map.
    public void NewWorld()
    {
        foreach (var sky in _skies)
            sky.Wanted = false;
    }

    // Queue a sector's sky ahead of anyone going there.
    public void Want(in NebulaLook look)
    {
        if (Available)
            FindOrAdd(look).Wanted = true;
    }

    // A sector's sky without showing it. Its small cubemap stays for as long as the world does; the sharp one may go
    // at any time.
    public Sky? Find(in NebulaLook look)
    {
        if (!Available)
            return null;
        Want(look);
        return FindOrAdd(look);
    }

    // The sky for the sector on screen; it is baked before all others. Poll LowReady / FullReady.
    public Sky? Show(in NebulaLook look)
    {
        if (!Available)
            return null;
        _shown = FindOrAdd(look);
        _shown.LastShown = ++_showCount;
        return _shown;
    }

    // Change the size of the sharp cubemaps. The caller must have taken them off its material.
    public void SetFullSize(int size)
    {
        if (size == _fullSize)
            return;
        _fullSize = size;
        foreach (var sky in _skies)
            FreeFull(sky);
    }

    // Bake the next few tiles. The number per frame climbs until a frame comes in late, then drops and creeps
    // back up, so a slow GPU takes longer instead of stuttering.
    public void Tick(double delta)
    {
        if (!Available)
            return;
        if (NextJob() is not { } job)
        {
            _idleFrame = Mathf.Lerp(_idleFrame, Math.Min(delta, 1.0 / 30.0), 0.05);
            _tiles = StartTilesPerFrame;
            _tileCap = MaxTilesPerFrame;
            _bakingFrames = 0;
            return;
        }
        // The first frames after a sector change are slow for other reasons (warp, inserts).
        if (++_bakingFrames > FramesBeforeJudging)
        {
            if (delta > _idleFrame * 1.35 + 0.002)
                _tileCap = Math.Max(MinTilesPerFrame, _tiles * 2 / 3);
            else if (_bakingFrames % FramesPerCapStep == 0)
                _tileCap = Math.Min(MaxTilesPerFrame, _tileCap + 1);
            _tiles = Math.Min(_tiles + 1, _tileCap);
        }
        // A sector on screen without any sky is worth a few slow frames.
        bool urgent = _shown is { LowReady: false } && job.Sky == _shown;
        Bake(job.Map ?? AddFull(job.Sky), urgent ? MaxTilesPerFrame : _tiles);
    }

    public void Dispose()
    {
        if (_rd is null)
            return;
        foreach (var sky in _skies)
            Free(sky);
        _skies.Clear();
        _shown = null;
        if (_shader.IsValid)
            _rd.FreeRid(_shader); // takes the pipeline with it
        _shader = _pipeline = default;
    }

    // What to bake next; a null map means the sky still needs its sharp cubemap created.
    private (Sky Sky, Cubemap? Map)? NextJob()
    {
        if (_shown is { LowReady: false })
            return (_shown, _shown.Low);
        foreach (var sky in _skies)
            if (sky.Wanted && !sky.LowReady)
                return (sky, sky.Low);
        if (_shown is { FullReady: false })
            return (_shown, _shown.Full);
        // The rest only while there is room, or an old world's sky to replace: evicting one of this map's
        // sharp skies for another would never end.
        foreach (var sky in _skies)
            if (sky.Wanted && !sky.FullReady && (sky.Full is not null || HasRoomForFull(sky)))
                return (sky, sky.Full);
        return null;
    }

    private int MaxFull => (int)Math.Max(2, FullMemoryLimit / (_fullSize * (long)_fullSize * 6 * 8));

    private bool HasRoomForFull(Sky sky) =>
        _skies.Count(s => s.Full is not null) < MaxFull
        || _skies.Exists(s => s.Full is not null && !s.Wanted && s != _shown && s != sky);

    private Cubemap AddFull(Sky sky)
    {
        while (_skies.Count(s => s.Full is not null) >= MaxFull)
            FreeFull(
                _skies.Where(s => s.Full is not null && s != _shown).OrderBy(s => s.Wanted).ThenBy(s => s.LastShown).First()
            );
        return sky.Full = CreateCubemap(_fullSize, sky.Params);
    }

    private void Bake(Cubemap map, int count)
    {
        int end = Math.Min(map.NextTile + count, map.Tiles);
        int perRow = map.Size / TileSize;
        long list = _rd!.ComputeListBegin();
        _rd.ComputeListBindComputePipeline(list, _pipeline);
        Span<int> push = stackalloc int[4];
        for (; map.NextTile < end; map.NextTile++)
        {
            // Shuffled (the stride shares no factor with any tile count), because the costly tiles sit
            // together on the main cloud and would all land in the same few frames.
            int tile = map.NextTile * 1009 % map.Tiles;
            int face = tile / (perRow * perRow);
            int inFace = tile % (perRow * perRow);
            push[0] = inFace % perRow * TileSize;
            push[1] = inFace / perRow * TileSize;
            push[2] = face;
            push[3] = map.Size;
            _rd.ComputeListBindUniformSet(list, map.Sets[face], 0);
            var bytes = MemoryMarshal.AsBytes(push);
            _rd.ComputeListSetPushConstant(list, bytes, (uint)bytes.Length);
            _rd.ComputeListDispatch(list, TileSize / GroupSize, TileSize / GroupSize, 1);
        }
        _rd.ComputeListEnd();
    }

    private Sky FindOrAdd(in NebulaLook look)
    {
        foreach (var known in _skies)
            if (known.Look == look)
                return known;
        if (_skies.Count >= MaxSkies && _skies.Find(s => !s.Wanted && s != _shown) is { } old)
        {
            Free(old);
            _skies.Remove(old);
        }
        var sky = new Sky { Look = look, Layout = new NebulaLayout(look) };
        byte[] data = PackParams(look, sky.Layout);
        sky.Params = _rd!.UniformBufferCreate((uint)data.Length, data);
        sky.Low = CreateCubemap(LowSize, sky.Params);
        _skies.Add(sky);
        return sky;
    }

    private Cubemap CreateCubemap(int size, Rid parameterBuffer)
    {
        var format = new RDTextureFormat
        {
            TextureType = RenderingDevice.TextureType.Cube,
            Format = RenderingDevice.DataFormat.R16G16B16A16Sfloat,
            Width = (uint)size,
            Height = (uint)size,
            ArrayLayers = 6,
            UsageBits = RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.StorageBit,
        };
        var map = new Cubemap { Size = size, Rid = _rd!.TextureCreate(format, new RDTextureView()) };
        for (uint face = 0; face < 6; face++)
        {
            map.Slices[face] = _rd.TextureCreateSharedFromSlice(new RDTextureView(), map.Rid, face, 0);
            var parameters = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = 0 };
            parameters.AddId(parameterBuffer);
            var image = new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 1 };
            image.AddId(map.Slices[face]);
            map.Sets[face] = _rd.UniformSetCreate(new Godot.Collections.Array<RDUniform> { parameters, image }, _shader, 0);
        }
        map.Texture.TextureRdRid = map.Rid;
        return map;
    }

    private void Free(Sky sky)
    {
        FreeFull(sky);
        FreeCubemap(sky.Low);
        _rd!.FreeRid(sky.Params);
    }

    private void FreeFull(Sky sky)
    {
        if (sky.Full is { } full)
            FreeCubemap(full);
        sky.Full = null;
    }

    private void FreeCubemap(Cubemap map)
    {
        map.Texture.TextureRdRid = default;
        foreach (var set in map.Sets)
            _rd!.FreeRid(set);
        foreach (var slice in map.Slices)
            _rd!.FreeRid(slice);
        _rd!.FreeRid(map.Rid);
    }

    // std140, in the order of the Params block in NebulaShaders.Bake: everything is a four-component vector.
    private static byte[] PackParams(in NebulaLook look, NebulaLayout l)
    {
        var data = new List<byte>();
        void Ints(int x, int y, int z, int w) => data.AddRange(MemoryMarshal.AsBytes<int>(new[] { x, y, z, w }));
        void Floats(Vector3 v, float w) => data.AddRange(MemoryMarshal.AsBytes<float>(new[] { v.X, v.Y, v.Z, w }));
        void Vec(Vector4 v) => Floats(new Vector3(v.X, v.Y, v.Z), v.W);

        Ints(l.NoiseSeed.X, l.NoiseSeed.Y, l.NoiseSeed.Z, (int)look.Style);
        Floats(NebulaLayout.Linear(look.ColorA), 0f);
        Floats(NebulaLayout.Linear(look.ColorB), 0f);
        foreach (var cloud in l.Cloud)
            Vec(cloud);
        foreach (var star in l.Star)
            Vec(star);
        foreach (float mix in l.StarMix)
            Floats(new Vector3(mix, 0f, 0f), 0f);
        Floats(l.BandNormal, 0f);
        Floats(l.Grain, 0f);
        Ints(l.StarCount, 0, 0, 0);
        return data.ToArray();
    }
}
