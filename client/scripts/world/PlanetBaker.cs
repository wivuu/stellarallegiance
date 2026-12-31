using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Godot;

// Paints planets into textures with a compute shader, a few tiles per frame, one texture per planet.
//
// A planet is lit by its sector's sun and seen from its sector only, so its whole picture can be made once. That
// is far cheaper than a sky's gas (a surface instead of a volume), so there is no small first version: every planet
// of the map is painted as its sector's row arrives (Want), and one that is shown early comes first.
//
// Threading and availability are as in NebulaBaker: main thread only, and without a RenderingDevice no planets.
public sealed class PlanetBaker
{
    public const int TileSize = 64;
    private const int GroupSize = 8;
    private const int TilesPerFrame = 6; // ahead of time, beside a running game
    private const int UrgentTilesPerFrame = 32; // the planet belongs on screen now
    private const long MemoryLimit = 160L << 20;

    public sealed class Picture
    {
        public required PlanetLook Look;
        public required PlanetLayout Layout;
        public readonly Texture2Drd Texture = new();
        internal bool Wanted; // belongs to the current world
        internal bool Shown; // in the sector's own sky
        internal int Held; // by how many other viewports
        internal long LastShown;
        internal int Size; // 0 = no texture at the moment
        internal int NextTile;
        internal Rid Params;
        internal Rid Rid;
        internal Rid Set;

        internal int Tiles => Size / TileSize * (Size / TileSize);
        internal bool InUse => Shown || Held > 0;
        internal long Bytes => Size * (long)Size * 8;
        public bool Ready => Size > 0 && NextTile >= Tiles;
    }

    private readonly RenderingDevice? _rd = RenderingServer.GetRenderingDevice();
    private readonly List<Picture> _pictures = new();
    private float _texelsPerRadian;
    private long _showCount;
    private Rid _shader;
    private Rid _pipeline;

    public bool Available => _pipeline.IsValid;
    public bool Idle => !Available || NextJob() is null;

    public PlanetBaker(float texelsPerRadian)
    {
        _texelsPerRadian = texelsPerRadian;
        if (_rd is null)
            return;
        var source = new RDShaderSource
        {
            Language = RenderingDevice.ShaderLanguage.Glsl,
            SourceCompute = PlanetShaders.Bake,
        };
        var spirv = _rd.ShaderCompileSpirVFromSource(source);
        if (spirv.CompileErrorCompute.Length > 0)
        {
            Log.Error($"[Planets] bake shader failed to compile, no planets will show: {spirv.CompileErrorCompute}");
            return;
        }
        _shader = _rd.ShaderCreateFromSpirV(spirv, "planet_bake");
        _pipeline = _rd.ComputePipelineCreate(_shader);
    }

    // A world rebuild: the old planets stay until their memory is needed, for the next match on the same map.
    public void NewWorld()
    {
        foreach (var picture in _pictures)
            picture.Wanted = false;
        _pictures.RemoveAll(p => p.Size == 0 && !p.InUse);
    }

    public void Want(in PlanetLook look)
    {
        if (Available)
            FindOrAdd(look).Wanted = true;
    }

    // The planets on screen, which are painted before all others. Poll Ready on each.
    public Picture[] Show(ReadOnlySpan<PlanetLook> looks)
    {
        foreach (var picture in _pictures)
            picture.Shown = false;
        if (!Available)
            return [];
        var shown = new Picture[looks.Length];
        _showCount++;
        for (int i = 0; i < looks.Length; i++)
        {
            shown[i] = FindOrAdd(looks[i]);
            (shown[i].Shown, shown[i].LastShown) = (true, _showCount);
        }
        return shown;
    }

    // The same for a viewport beside the sector's own sky, until it lets go of them.
    public Picture[] Hold(PlanetLook[] looks)
    {
        if (!Available)
            return [];
        var held = Array.ConvertAll(looks, look => FindOrAdd(look));
        foreach (var picture in held)
            picture.Held++;
        return held;
    }

    public static void LetGo(Picture[] pictures)
    {
        foreach (var picture in pictures)
            picture.Held--;
    }

    // Change how sharp planets are. The caller must have taken them off every material.
    public void SetDetail(float texelsPerRadian)
    {
        if (texelsPerRadian == _texelsPerRadian)
            return;
        _texelsPerRadian = texelsPerRadian;
        foreach (var picture in _pictures)
            FreeTexture(picture);
    }

    public void Tick()
    {
        if (!Available || NextJob() is not { } picture)
            return;
        if (picture.Size == 0)
            CreateTexture(picture);
        Bake(picture, picture.InUse ? UrgentTilesPerFrame : TilesPerFrame);
    }

    public void Dispose()
    {
        if (_rd is null)
            return;
        foreach (var picture in _pictures)
            FreeTexture(picture);
        _pictures.Clear();
        if (_shader.IsValid)
            _rd.FreeRid(_shader); // takes the pipeline with it
        _shader = _pipeline = default;
    }

    private Picture? NextJob()
    {
        foreach (var picture in _pictures)
            if (picture.InUse && !picture.Ready)
                return picture;
        // The rest only while there is room, or an old world's planet to replace: evicting one of this map's planets
        // for another would never end.
        foreach (var picture in _pictures)
            if (picture.Wanted && !picture.Ready && (picture.Size > 0 || HasRoomFor(picture)))
                return picture;
        return null;
    }

    private long BytesOf(Picture picture)
    {
        long size = picture.Layout.TexelsAcross(_texelsPerRadian);
        return size * size * 8;
    }

    private bool HasRoomFor(Picture picture) =>
        _pictures.Where(p => p.Wanted || p.InUse).Sum(p => p.Bytes) + BytesOf(picture) <= MemoryLimit;

    private Picture FindOrAdd(in PlanetLook look)
    {
        foreach (var known in _pictures)
            if (known.Look == look)
                return known;
        var picture = new Picture { Look = look, Layout = new PlanetLayout(look) };
        _pictures.Add(picture);
        return picture;
    }

    private void CreateTexture(Picture picture)
    {
        long needed = BytesOf(picture);
        while (
            _pictures.Sum(p => p.Bytes) + needed > MemoryLimit
            && _pictures.Where(p => p.Size > 0 && !p.InUse).OrderBy(p => p.Wanted).ThenBy(p => p.LastShown).FirstOrDefault()
                is { } old
        )
        {
            FreeTexture(old);
            if (!old.Wanted)
                _pictures.Remove(old);
        }

        int size = picture.Layout.TexelsAcross(_texelsPerRadian);
        var format = new RDTextureFormat
        {
            Format = RenderingDevice.DataFormat.R16G16B16A16Sfloat,
            Width = (uint)size,
            Height = (uint)size,
            UsageBits = RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.StorageBit,
        };
        picture.Rid = _rd!.TextureCreate(format, new RDTextureView());
        byte[] data = PackParams(picture.Look, picture.Layout);
        picture.Params = _rd.UniformBufferCreate((uint)data.Length, data);
        var parameters = new RDUniform { UniformType = RenderingDevice.UniformType.UniformBuffer, Binding = 0 };
        parameters.AddId(picture.Params);
        var image = new RDUniform { UniformType = RenderingDevice.UniformType.Image, Binding = 1 };
        image.AddId(picture.Rid);
        picture.Set = _rd.UniformSetCreate(new Godot.Collections.Array<RDUniform> { parameters, image }, _shader, 0);
        picture.Texture.TextureRdRid = picture.Rid;
        (picture.Size, picture.NextTile) = (size, 0);
    }

    private void Bake(Picture picture, int count)
    {
        int end = Math.Min(picture.NextTile + count, picture.Tiles);
        int perRow = picture.Size / TileSize;
        long list = _rd!.ComputeListBegin();
        _rd.ComputeListBindComputePipeline(list, _pipeline);
        _rd.ComputeListBindUniformSet(list, picture.Set, 0);
        Span<int> push = stackalloc int[4];
        for (; picture.NextTile < end; picture.NextTile++)
        {
            push[0] = picture.NextTile % perRow * TileSize;
            push[1] = picture.NextTile / perRow * TileSize;
            push[2] = picture.Size;
            var bytes = MemoryMarshal.AsBytes(push);
            _rd.ComputeListSetPushConstant(list, bytes, (uint)bytes.Length);
            _rd.ComputeListDispatch(list, TileSize / GroupSize, TileSize / GroupSize, 1);
        }
        _rd.ComputeListEnd();
    }

    private void FreeTexture(Picture picture)
    {
        if (picture.Size == 0)
            return;
        picture.Texture.TextureRdRid = default;
        _rd!.FreeRid(picture.Set);
        _rd.FreeRid(picture.Params);
        _rd.FreeRid(picture.Rid);
        (picture.Size, picture.NextTile) = (0, 0);
    }

    // std140, in the order of the Params block in PlanetShaders.Bake: everything is a four-component vector.
    private static byte[] PackParams(in PlanetLook look, PlanetLayout l)
    {
        var planet = look.Planet;
        var data = new List<byte>();
        void Ints(int x, int y, int z, int w) => data.AddRange(MemoryMarshal.AsBytes<int>(new[] { x, y, z, w }));
        void Floats(Vector3 v, float w) => data.AddRange(MemoryMarshal.AsBytes<float>(new[] { v.X, v.Y, v.Z, w }));

        Ints(l.NoiseSeed.X, l.NoiseSeed.Y, l.NoiseSeed.Z, (int)planet.Type);
        Floats(NebulaLayout.Linear(planet.ColorA), planet.Atmosphere);
        Floats(
            NebulaLayout.Linear(planet.ColorB),
            planet.RingsAround ? 2f
                : planet.HasRings ? 1f
                : 0f
        );
        Floats(NebulaLayout.Linear(planet.RingColor), planet.RingStart);
        Floats(l.Right, l.Extent);
        Floats(l.Up, l.Distance);
        Floats(l.Fwd, 0f);
        Floats(l.Pole, 0f);
        Floats(look.SunDir, 0f);
        Floats(NebulaLayout.Linear(look.SunColor) * look.Sunlight, 0f);
        foreach (var storm in l.Storm)
            Floats(new Vector3(storm.X, storm.Y, storm.Z), storm.W);
        Ints(l.StormCount, planet.Style, 0, 0);
        foreach (var shade in new[] { look.ShadeA, look.ShadeB, look.ShadeC })
            Floats(new Vector3(shade.X, shade.Y, shade.Z), shade.W);
        return data.ToArray();
    }
}
