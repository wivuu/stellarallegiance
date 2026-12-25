using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Godot;

// Draws the dust of the sector on screen into every view of the world (the main camera and the scope): after
// the solid things and the sky, before anything transparent, so engine glows, bolts and markers stay on top.
// The rays are marched at half resolution; see DustShaders for the steps.
public partial class DustEffect : CompositorEffect
{
    private static readonly StringName Context = "sector_dust";
    private static readonly StringName Raw = "raw";
    private static readonly StringName Smooth = "smooth";
    private static readonly StringName HalfDepth = "half_depth";
    private static readonly StringName EngineContext = "render_buffers";
    private static readonly StringName BackColour = "back_color";
    private static readonly StringName Blur = "blur_0";

    private readonly RenderingDevice _rd = null!;
    private readonly DustVolumes _volumes = null!;
    private readonly Rid _denoise,
        _denoisePipeline,
        _nearest,
        _shadowMap;
    private readonly Kit[] _kits = new Kit[2]; // without and with MSAA
    private readonly Dictionary<Rid, Sets> _sets = new(); // by the view's half-resolution picture
    private readonly byte[] _push = new byte[80];

    // The shaders that read the depth buffer, for one kind of depth buffer.
    private sealed class Kit
    {
        public Rid March,
            MarchPipeline,
            Composite,
            CompositePipeline,
            CoverCopy,
            CoverCopyPipeline;
        public long CompositeFormat = -1;
        public bool Works => March.IsValid && Composite.IsValid && CoverCopy.IsValid;
    }

    // One view's bindings, good for as long as the textures behind them stay the same.
    private sealed class Sets
    {
        public Rid Depth,
            Volume,
            March,
            Denoise,
            Composite,
            Copy, // Godot's copy of the picture, and the bindings to draw on it; it can change on its own
            CoverCopy;
    }

    public DustVolumes.Sector? Sector { get; set; }

    // Dust on the screen copy too. Only a warp gate's lens reads that, so only while one is on screen.
    public bool CoverCopy { get; set; }

    public DustEffect() { } // Godot needs one

    public DustEffect(DustVolumes volumes)
    {
        EffectCallbackType = EffectCallbackTypeEnum.PreTransparent;
        Enabled = false;
        _rd = RenderingServer.GetRenderingDevice();
        _volumes = volumes;
        (_denoise, _denoisePipeline) = DustVolumes.Compute(_rd, DustShaders.Denoise, "dust_denoise");
        for (int i = 0; i < _kits.Length; i++)
            _kits[i] = Build("#version 450\n" + (i == 1 ? DustShaders.Multisampled : ""));
        _nearest = _rd.SamplerCreate(new RDSamplerState());
        _shadowMap = _rd.TextureCreate(
            new RDTextureFormat
            {
                Format = RenderingDevice.DataFormat.R16G16Sfloat,
                Width = DustShadowMap.Size,
                Height = DustShadowMap.Size,
                UsageBits = RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.CanUpdateBit,
            },
            new RDTextureView()
        );
    }

    private Kit Build(string head)
    {
        var kit = new Kit();
        (kit.March, kit.MarchPipeline) = DustVolumes.Compute(_rd, head + DustShaders.March, "dust_march");
        (kit.CoverCopy, kit.CoverCopyPipeline) = DustVolumes.Compute(_rd, head + DustShaders.CoverCopy, "dust_cover_copy");
        var glsl = new RDShaderSource
        {
            Language = RenderingDevice.ShaderLanguage.Glsl,
            SourceVertex = DustShaders.CompositeVertex,
            SourceFragment = head + DustShaders.Composite,
        };
        var spirv = _rd.ShaderCompileSpirVFromSource(glsl);
        if (spirv.CompileErrorVertex.Length + spirv.CompileErrorFragment.Length > 0)
            Log.Error($"[Dust] composite failed to compile: {spirv.CompileErrorVertex}{spirv.CompileErrorFragment}");
        else
            kit.Composite = _rd.ShaderCreateFromSpirV(spirv, "dust_composite");
        return kit;
    }

    public bool Works => _denoise.IsValid && _kits[0].Works && _kits[1].Works;

    public void SetShadows(DustShadowMap map) => _rd.TextureUpdate(_shadowMap, 0, map.Bytes);

    public void Release()
    {
        foreach (
            var rid in new[]
            {
                _kits[0].March,
                _kits[0].Composite,
                _kits[0].CoverCopy,
                _kits[1].March,
                _kits[1].Composite,
                _kits[1].CoverCopy,
                _denoise,
                _nearest,
                _shadowMap,
            }
        )
            if (rid.IsValid)
                _rd.FreeRid(rid);
    }

    public override void _RenderCallback(int effectCallbackType, RenderData renderData)
    {
        if (Sector is not { Ready: true } sector || !Works)
            return;
        if (renderData.GetRenderSceneBuffers() is not RenderSceneBuffersRD buffers)
            return;
        Vector2I full = buffers.GetInternalSize();
        if (full.X < 2 || full.Y < 2)
            return;
        Vector2I half = (full + Vector2I.One) / 2;
        FillPush(renderData.GetRenderSceneData(), full, half);

        const RenderingDevice.DataFormat Colour = RenderingDevice.DataFormat.R16G16B16A16Sfloat;
        const RenderingDevice.DataFormat Single = RenderingDevice.DataFormat.R32Sfloat;
        Rid raw = Target(buffers, Raw, Colour, half),
            smooth = Target(buffers, Smooth, Colour, half),
            halfDepth = Target(buffers, HalfDepth, Single, half);
        bool multisampled = buffers.GetMsaa3D() != RenderingServer.ViewportMsaa.Disabled;
        Kit kit = _kits[multisampled ? 1 : 0];
        Sets sets = SetsFor(kit, sector, raw, smooth, halfDepth, buffers.GetDepthLayer(0, multisampled));

        uint groupsX = (uint)(half.X + 7) / 8,
            groupsY = (uint)(half.Y + 7) / 8;
        long list = _rd.ComputeListBegin();
        _rd.ComputeListBindComputePipeline(list, kit.MarchPipeline);
        _rd.ComputeListBindUniformSet(list, sets.March, 0);
        _rd.ComputeListSetPushConstant(list, _push, (uint)_push.Length);
        _rd.ComputeListDispatch(list, groupsX, groupsY, 1);
        _rd.ComputeListEnd();
        list = _rd.ComputeListBegin();
        _rd.ComputeListBindComputePipeline(list, _denoisePipeline);
        _rd.ComputeListBindUniformSet(list, sets.Denoise, 0);
        _rd.ComputeListDispatch(list, groupsX, groupsY, 1);
        _rd.ComputeListEnd();

        // Under MSAA the transparent things still to come are drawn on the multisampled picture: so is this.
        Rid picture = buffers.GetColorLayer(0, multisampled);
        Rid frame = FramebufferCacheRD.GetCacheMultipass([picture], [], 1);
        PreparePipeline(kit, frame, picture);
        list = _rd.DrawListBegin(frame);
        _rd.DrawListBindRenderPipeline(list, kit.CompositePipeline);
        _rd.DrawListBindUniformSet(list, sets.Composite, 0);
        _rd.DrawListSetPushConstant(list, _push, (uint)_push.Length);
        _rd.DrawListDraw(list, false, 1, 3);
        _rd.DrawListEnd();

        if (!CoverCopy || ScreenCopy(buffers) is not { IsValid: true } copy)
            return;
        list = _rd.ComputeListBegin();
        _rd.ComputeListBindComputePipeline(list, kit.CoverCopyPipeline);
        _rd.ComputeListBindUniformSet(list, CoverCopySet(kit, sets, copy, smooth, halfDepth), 0);
        _rd.ComputeListSetPushConstant(list, _push, (uint)_push.Length);
        _rd.ComputeListDispatch(list, (uint)(full.X + 7) / 8, (uint)(full.Y + 7) / 8, 1);
        _rd.ComputeListEnd();
    }

    // What hint_screen_texture reads in this view. The names are Godot's own (render_scene_buffers_rd.h): it
    // keeps a separate copy only while it scales the picture up. Should they ever change, gates bend an
    // undusted picture again and nothing else breaks.
    private static Rid ScreenCopy(RenderSceneBuffersRD buffers)
    {
        foreach (var name in new[] { BackColour, Blur })
            if (buffers.HasTexture(EngineContext, name))
            {
                bool drawable =
                    buffers.GetTextureFormat(EngineContext, name)
                        is { Format: RenderingDevice.DataFormat.R16G16B16A16Sfloat } format
                    && format.UsageBits.HasFlag(RenderingDevice.TextureUsageBits.StorageBit);
                return drawable ? buffers.GetTextureSlice(EngineContext, name, 0, 0, 1, 1) : default;
            }
        return default;
    }

    private Rid CoverCopySet(Kit kit, Sets sets, Rid copy, Rid smooth, Rid halfDepth)
    {
        if (sets.Copy == copy && _rd.UniformSetIsValid(sets.CoverCopy))
            return sets.CoverCopy;
        if (_rd.UniformSetIsValid(sets.CoverCopy))
            _rd.FreeRid(sets.CoverCopy);
        sets.Copy = copy;
        return sets.CoverCopy = _rd.UniformSetCreate(
            [
                DustVolumes.Sampled(0, _nearest, smooth),
                DustVolumes.Sampled(1, _nearest, halfDepth),
                DustVolumes.Sampled(2, _nearest, sets.Depth),
                DustVolumes.Image(3, copy),
            ],
            kit.CoverCopy,
            0
        );
    }

    private Sets SetsFor(Kit kit, DustVolumes.Sector sector, Rid raw, Rid smooth, Rid halfDepth, Rid depth)
    {
        if (
            _sets.TryGetValue(raw, out var sets)
            && sets.Depth == depth
            && sets.Volume == sector.Volume
            && _rd.UniformSetIsValid(sets.March)
            && _rd.UniformSetIsValid(sets.Denoise)
            && _rd.UniformSetIsValid(sets.Composite)
        )
            return sets;
        // A resized or closed view takes its textures, and with them its sets, away.
        foreach (var (key, old) in _sets.ToArray())
        {
            if (key != raw && _rd.UniformSetIsValid(old.Denoise))
                continue;
            foreach (var set in new[] { old.March, old.Denoise, old.Composite, old.CoverCopy })
                if (_rd.UniformSetIsValid(set))
                    _rd.FreeRid(set);
            _sets.Remove(key);
        }
        return _sets[raw] = new Sets
        {
            Depth = depth,
            Volume = sector.Volume,
            March = _rd.UniformSetCreate(
                [
                    DustVolumes.Buffer(0, sector.Look),
                    DustVolumes.Sampled(1, _volumes.Linear, sector.Volume),
                    DustVolumes.Sampled(2, _volumes.Tiling, _volumes.Detail),
                    DustVolumes.Sampled(3, _volumes.Linear, _shadowMap),
                    DustVolumes.Sampled(4, _nearest, depth),
                    DustVolumes.Image(5, raw),
                    DustVolumes.Image(6, halfDepth),
                ],
                kit.March,
                0
            ),
            Denoise = _rd.UniformSetCreate(
                [
                    DustVolumes.Sampled(0, _nearest, raw),
                    DustVolumes.Sampled(1, _nearest, halfDepth),
                    DustVolumes.Image(2, smooth),
                ],
                _denoise,
                0
            ),
            Composite = _rd.UniformSetCreate(
                [
                    DustVolumes.Sampled(0, _nearest, smooth),
                    DustVolumes.Sampled(1, _nearest, halfDepth),
                    DustVolumes.Sampled(2, _nearest, depth),
                ],
                kit.Composite,
                0
            ),
        };
    }

    private static Rid Target(
        RenderSceneBuffersRD buffers,
        StringName name,
        RenderingDevice.DataFormat format,
        Vector2I size
    ) =>
        buffers.HasTexture(Context, name)
            ? buffers.GetTexture(Context, name)
            : buffers.CreateTexture(
                Context,
                name,
                format,
                (uint)(RenderingDevice.TextureUsageBits.SamplingBit | RenderingDevice.TextureUsageBits.StorageBit),
                RenderingDevice.TextureSamples.Samples1,
                size,
                1,
                1,
                true,
                false
            );

    // Settles after the first frame, and again after a change of anti-aliasing.
    private void PreparePipeline(Kit kit, Rid frame, Rid picture)
    {
        long format = _rd.FramebufferGetFormat(frame);
        if (format == kit.CompositeFormat && kit.CompositePipeline.IsValid)
            return;
        if (kit.CompositePipeline.IsValid)
            _rd.FreeRid(kit.CompositePipeline);
        var blend = new RDPipelineColorBlendState();
        blend.Attachments =
        [
            new RDPipelineColorBlendStateAttachment
            {
                EnableBlend = true,
                SrcColorBlendFactor = RenderingDevice.BlendFactor.One,
                DstColorBlendFactor = RenderingDevice.BlendFactor.SrcAlpha,
                SrcAlphaBlendFactor = RenderingDevice.BlendFactor.Zero,
                DstAlphaBlendFactor = RenderingDevice.BlendFactor.One,
            },
        ];
        kit.CompositePipeline = _rd.RenderPipelineCreate(
            kit.Composite,
            format,
            -1,
            RenderingDevice.RenderPrimitive.Triangles,
            new RDPipelineRasterizationState(),
            new RDPipelineMultisampleState { SampleCount = _rd.TextureGetFormat(picture).Samples },
            new RDPipelineDepthStencilState(),
            blend
        );
        kit.CompositeFormat = format;
    }

    private void FillPush(RenderSceneData scene, Vector2I full, Vector2I half)
    {
        Transform3D cam = scene.GetCamTransform();
        // The matrix the picture was drawn with, reversed depth included: depth = W.Z / distance - Z.Z.
        Projection lens = scene.GetCamProjection();
        var f = MemoryMarshal.Cast<byte, float>(_push.AsSpan());
        static void Put(Span<float> to, Vector3 v, float w) => (to[0], to[1], to[2], to[3]) = (v.X, v.Y, v.Z, w);
        Put(f, cam.Origin, lens.W.Z);
        Put(f[4..], cam.Basis.X / Mathf.Abs(lens.X.X), lens.Z.Z);
        Put(f[8..], cam.Basis.Y / Mathf.Abs(lens.Y.Y), 0f);
        Put(f[12..], -cam.Basis.Z, 0f);
        var i = MemoryMarshal.Cast<byte, int>(_push.AsSpan(64));
        (i[0], i[1], i[2], i[3]) = (full.X, full.Y, half.X, half.Y);
    }
}
