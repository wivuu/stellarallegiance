using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Godot;
using StellarAllegiance.Net;

// =====================================================================
//  FrameProbe.cs — SLOW-FRAME ATTRIBUTION (opt-in, --frame-probe[=<csv>])
//
//  Average frame time hides hitches, so this records EVERY frame and splits it into where the time went:
//    script  all _Process calls
//    mid     tweens, deferred calls and _Draw (between the last _Process and the renderer)
//    draw    the renderer building and submitting the frame
//    rest    physics, input and waiting for the display
//  plus what usually causes a hitch: pipelines the GPU driver had to compile (by the reason Godot gives),
//  garbage collections, and the marks left by the code that ran in that frame. A pipeline counted under
//  "draw" or "surface" was compiled because something new came on screen, and a LOOK mark names what did: the
//  first node with that mix of material and mesh. RenderWarmup is there to show it before it matters.
//
//  Slow frames are logged as they happen; the CSV has them all. --frame-probe-fx also plays each effect
//  twice in front of the ship: the first shows the cost of first use, the second the cost of the effect.
//
//  --frame-probe-seconds=<n> ends the run by itself and saves a picture next to the CSV.
//
//  Set SA_DISPLAY_PREFS=1: without it such a run ignores the display settings, so it measures without the
//  anti-aliasing that players have by default.
// =====================================================================
public partial class FrameProbe : Node
{
    public static bool Enabled { get; private set; }

    private const double SlowMs = 22.0;

    private static readonly Performance.Monitor[] PipelineMonitors =
    [
        Performance.Monitor.PipelineCompilationsCanvas,
        Performance.Monitor.PipelineCompilationsMesh,
        Performance.Monitor.PipelineCompilationsSurface,
        Performance.Monitor.PipelineCompilationsDraw,
        Performance.Monitor.PipelineCompilationsSpecialization,
    ];

    private static readonly List<string> _marks = [];

    private readonly StringBuilder _csv = new(
        "frame,t,ms,script,mid,draw,rest,canvas,mesh,surface,drawp,spec,gc0,gc1,gc2,gcms,allockb,gpu,draws,prims,nodes,ships,bolts,blasts,sfx,sfxcut,sfxcutbig,memmb,vrammb,marks\n"
    );
    private readonly double[] _pipelines = new double[PipelineMonitors.Length];
    private List<GeometryInstance3D> _arrived = [];
    private List<GeometryInstance3D> _empty = [];
    private readonly HashSet<string> _looks = [];
    private readonly Dictionary<ulong, string> _materialLooks = [];
    private string _csvPath = "";
    private bool _playFx;
    private double _seconds = double.PositiveInfinity;
    private long _start;
    private long _begin;
    private long _scriptEnd;
    private long _drawBegin;
    private long _drawEnd;
    private int _gc0;
    private int _gc1;
    private int _gc2;
    private TimeSpan _gcPause;
    private long _allocated;
    private TimeSpan _jitTime;
    private long _jitMethods;
    private WorldRenderer _world = null!;

    // Parse the flags and join the tree when asked to.
    public static void Install(Node host, WorldRenderer world)
    {
        string csv = "";
        bool on = false;
        bool fx = false;
        double seconds = double.PositiveInfinity;
        foreach (string a in OS.GetCmdlineArgs())
        {
            if (a == "--frame-probe")
                on = true;
            else if (a.StartsWith("--frame-probe="))
            {
                on = true;
                csv = a["--frame-probe=".Length..];
            }
            else if (a.StartsWith("--frame-probe-seconds="))
                seconds = a["--frame-probe-seconds=".Length..].ToFloat();
            else if (a == "--frame-probe-fx")
                on = fx = true;
        }
        if (!on)
            return;
        Enabled = true;
        HoldLaunch = fx;
        host.AddChild(
            new FrameProbe
            {
                Name = "FrameProbe",
                _csvPath = csv,
                _playFx = fx,
                _seconds = seconds,
                _world = world,
                ProcessPriority = int.MinValue,
            }
        );
    }

    // Note what the current frame did. Free when the probe is off, as long as the text is a constant.
    public static void Mark(string what)
    {
        if (Enabled)
            _marks.Add(what);
    }

    // Time a block and note it: var t = FrameProbe.Now(); ...; FrameProbe.Mark("x", t);
    public static long Now() => Enabled ? Stopwatch.GetTimestamp() : 0;

    public static void Mark(string what, long since)
    {
        if (Enabled)
            _marks.Add($"{what}={Ms(since, Stopwatch.GetTimestamp()).ToString("0.0", CultureInfo.InvariantCulture)}");
    }

    public override void _Ready()
    {
        _start = _begin = Stopwatch.GetTimestamp();
        AddChild(new Tail { Probe = this, ProcessPriority = int.MaxValue });
        RenderingServer.FramePreDraw += OnPreDraw;
        RenderingServer.FramePostDraw += OnPostDraw;
        RenderingServer.ViewportSetMeasureRenderTime(GetViewport().GetViewportRid(), true);
        GetTree().NodeAdded += OnNodeAdded;
    }

    public override void _ExitTree()
    {
        RenderingServer.FramePreDraw -= OnPreDraw;
        RenderingServer.FramePostDraw -= OnPostDraw;
        GetTree().NodeAdded -= OnNodeAdded;
        if (_csvPath.Length > 0)
            System.IO.File.WriteAllText(_csvPath, _csv.ToString());
    }

    private void OnNodeAdded(Node node)
    {
        if (node is GeometryInstance3D drawn)
            _arrived.Add(drawn);
    }

    // Name every arrival whose mix of material and mesh is the first of its kind.
    private void MarkNewLooks()
    {
        foreach (var node in _arrived)
        {
            if (!IsInstanceValid(node) || !node.IsInsideTree())
                continue;
            bool empty = true;
            foreach (string look in LooksOf(node))
            {
                empty = false;
                if (_looks.Add(look))
                    _marks.Add($"LOOK:{node.GetParent().Name}/{node.Name}".Replace(' ', '_'));
            }
            if (empty)
                _empty.Add(node); // a trail, say, that gets its mesh as it moves
        }
        _arrived.Clear();
        (_arrived, _empty) = (_empty, _arrived);

        IEnumerable<string> LooksOf(GeometryInstance3D node)
        {
            var mesh = node switch
            {
                MeshInstance3D m => m.Mesh,
                GpuParticles3D p => p.DrawPass1,
                MultiMeshInstance3D mm => mm.Multimesh?.Mesh,
                _ => null,
            };
            string common = $"{node.GetClass()} {node.Transparency > 0f} {node.CastShadow}";
            if (node is Label3D label)
                yield return $"{common} {label.NoDepthTest} {label.Shaded} {label.AlphaCut} {label.FixedSize} {label.Billboard}";
            if (node is GpuParticles3D { ProcessMaterial: { } motion })
                yield return "motion " + LookOf(motion);
            for (int i = 0; i < (mesh?.GetSurfaceCount() ?? 0); i++)
            {
                var material = node.MaterialOverride
                    ?? (node as MeshInstance3D)?.GetSurfaceOverrideMaterial(i)
                    ?? mesh!.SurfaceGetMaterial(i);
                string format = mesh is ArrayMesh array ? $"{(long)array.SurfaceGetFormat(i):x}" : mesh!.GetClass();
                yield return $"{common} {format} {(material != null ? LookOf(material) : "none")}";
            }
        }

        // The shader for one with its own, else every switch the material's shader is generated from.
        string LookOf(Material material)
        {
            if (material is ShaderMaterial { Shader: { } shader })
                return $"shader {shader.GetInstanceId()}";
            if (_materialLooks.TryGetValue(material.GetInstanceId(), out string? known))
                return known;
            var look = new StringBuilder(material.GetClass());
            foreach (var property in material.GetPropertyList())
            {
                var type = (Variant.Type)property["type"].AsInt32();
                string name = property["name"].AsString();
                if (type is Variant.Type.Bool or Variant.Type.Int && name != "render_priority")
                    look.Append(' ').Append(material.Get(name).AsInt64());
                else if (type == Variant.Type.Object)
                    look.Append(material.Get(name).AsGodotObject() != null ? " t" : " -");
            }
            return _materialLooks[material.GetInstanceId()] = look.ToString();
        }
    }

    private void OnPreDraw() => _drawBegin = Stopwatch.GetTimestamp();

    private void OnPostDraw() => _drawEnd = Stopwatch.GetTimestamp();

    private static double Ms(long from, long to) => (to - from) * 1000.0 / Stopwatch.Frequency;

    // Runs before every other _Process, so it closes the previous frame.
    public override void _Process(double delta)
    {
        long now = Stopwatch.GetTimestamp();
        if (_scriptEnd > _begin && _drawEnd > _scriptEnd)
            Close(now);
        else
            _marks.Clear();
        // Not `now`: naming the materials of a station that just arrived takes this probe itself 30-40 ms.
        _begin = Stopwatch.GetTimestamp();
        if (_playFx)
            PlayFx(delta);
        if (Ms(_start, now) > _seconds * 1000)
            Finish();
    }

    // --frame-probe-seconds: the end of a timed run. The picture next to the CSV shows what was measured.
    private void Finish()
    {
        _seconds = double.PositiveInfinity;
        if (_csvPath.Length > 0)
            GetViewport().GetTexture().GetImage().SavePng(System.IO.Path.ChangeExtension(_csvPath, ".png"));
        GetTree().Quit();
    }

    private void Close(long now)
    {
        double ms = Ms(_begin, now);
        if (double.IsInfinity(_seconds))
            MarkNewLooks(); // about 3 ms a frame in a big fight, so not in a timed run
        else
            _arrived.Clear();
        var compiled = new double[_pipelines.Length];
        double total = 0;
        for (int i = 0; i < _pipelines.Length; i++)
        {
            double count = Performance.GetMonitor(PipelineMonitors[i]);
            compiled[i] = count - _pipelines[i];
            _pipelines[i] = count;
            total += compiled[i];
        }
        int gc0 = GC.CollectionCount(0);
        int gc1 = GC.CollectionCount(1);
        int gc2 = GC.CollectionCount(2);
        var pause = GC.GetTotalPauseDuration();
        long allocated = GC.GetTotalAllocatedBytes();
        double gpu = RenderingServer.ViewportGetMeasuredRenderTimeGpu(GetViewport().GetViewportRid());

        if (gc0 != _gc0)
        {
            var info = GC.GetGCMemoryInfo(GCKind.Any);
            _marks.Add(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"GC:gen{info.Generation}:promoted={info.PromotedBytes / 1024}k:finalize={info.FinalizationPendingCount}:pinned={info.PinnedObjectsCount}:compact={info.Compacted}:heap={info.HeapSizeBytes >> 20}m:gen0={info.GenerationInfo[0].SizeBeforeBytes >> 10}k:gen1={info.GenerationInfo[1].SizeBeforeBytes >> 10}k:gen2={info.GenerationInfo[2].SizeBeforeBytes >> 20}m:loh={info.GenerationInfo[3].SizeBeforeBytes >> 20}m"
                )
            );
        }

        var jitTime = System.Runtime.JitInfo.GetCompilationTime(currentThread: true);
        long jitMethods = System.Runtime.JitInfo.GetCompiledMethodCount(currentThread: true);
        if (jitMethods != _jitMethods)
            _marks.Add(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"JIT:{jitMethods - _jitMethods}={(jitTime - _jitTime).TotalMilliseconds:0.0}"
                )
            );
        _jitTime = jitTime;
        _jitMethods = jitMethods;

        string line = string.Create(
            CultureInfo.InvariantCulture,
            $"{Engine.GetProcessFrames()},{Ms(_start, now) / 1000:0.000},{ms:0.0},{Ms(_begin, _scriptEnd):0.0},{Ms(_scriptEnd, _drawBegin):0.0},{Ms(_drawBegin, _drawEnd):0.0},{Ms(_drawEnd, now):0.0},{compiled[0]},{compiled[1]},{compiled[2]},{compiled[3]},{compiled[4]},{gc0 - _gc0},{gc1 - _gc1},{gc2 - _gc2},{(pause - _gcPause).TotalMilliseconds:0.0},{(allocated - _allocated) / 1024},{gpu:0.0},{Counters()},{string.Join(' ', _marks)}"
        );
        _csv.Append(line).Append('\n');
        if (ms > SlowMs)
            Log.Print(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"[frame-probe] {ms:0}ms: script {Ms(_begin, _scriptEnd):0.0} mid {Ms(_scriptEnd, _drawBegin):0.0} draw {Ms(_drawBegin, _drawEnd):0.0} rest {Ms(_drawEnd, now):0.0} | pipelines {total} (canvas {compiled[0]} mesh {compiled[1]} surface {compiled[2]} draw {compiled[3]} spec {compiled[4]}) | gc {(pause - _gcPause).TotalMilliseconds:0.0}ms | {string.Join(' ', _marks)}"
                )
            );
        _gc0 = gc0;
        _gc1 = gc1;
        _gc2 = gc2;
        _gcPause = pause;
        _allocated = allocated;
        _marks.Clear();
    }

    private string Counters() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.TotalDrawCallsInFrame)},{RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.TotalPrimitivesInFrame)},{Performance.GetMonitor(Performance.Monitor.ObjectNodeCount)},{_world.Ships.Nodes.Count},{_world.Bolts.LiveCount},{ExplosionEffect.LiveCount},{SfxManager.Started},{SfxManager.CutOff},{SfxManager.CutOffBig},{Performance.GetMonitor(Performance.Monitor.MemoryStatic) / 1048576:0},{RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.VideoMemUsed) / 1048576}"
        );

    // Keeps the autopilot client in the hangar, so that the launch is measured like a player's: with everything
    // preloaded and the hangar on screen.
    public static bool HoldLaunch { get; private set; }

    private const double HangarSeconds = 5.0;
    private double _hangarClock;

    private double _fxClock = -5.0; // let the launch settle first
    private int _fxStep;

    private void HoldInHangar(double delta)
    {
        if (!HoldLaunch || !RenderWarmup.Done || !MethodWarmup.Done || _world.Phase != MatchPhase.Active)
            return;
        if (_hangarClock == 0)
        {
            Mark("HANGAR");
            GetNodeOrNull<Hud>("../../Hud")?.RequestDeploy();
        }
        _hangarClock += delta;
        if (_hangarClock < HangarSeconds)
            return;
        HoldLaunch = false;
        Mark("LAUNCH");
    }

    // One effect every 4 s, each kind twice, then quit.
    private void PlayFx(double delta)
    {
        HoldInHangar(delta);
        if (_world.Ships.LocalShip is not { } ship)
            return;
        _fxClock += delta;
        if (_fxClock < _fxStep * 4.0)
            return;
        (string name, Node3D? fx) = _fxStep switch
        {
            0 or 1 => ("ship-death", ExplosionEffect.CreateShipDeath(5.5f, Vector3.Zero)),
            2 or 3 => ("warhead", ExplosionEffect.CreateBlast(25f)),
            _ => ("", null),
        };
        if (fx == null)
        {
            _playFx = false;
            GetTree().Quit();
            return;
        }
        Mark($"FX:{name}#{_fxStep % 2 + 1}");
        _fxStep++;
        var at = ship.GlobalPosition + ship.GlobalTransform.Basis.Z * 90f;
        _world.SpawnEffect(fx, at, _world.LocalSector);
        SfxManager.Instance?.PlayAt(SfxManager.SfxId.Explosion, at);
    }

    // Runs after every other _Process.
    private partial class Tail : Node
    {
        public required FrameProbe Probe;

        public override void _Process(double delta) => Probe._scriptEnd = Stopwatch.GetTimestamp();
    }
}
