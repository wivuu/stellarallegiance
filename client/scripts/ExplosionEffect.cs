using Godot;

// A one-shot explosion, client visual only: a ship's death or a warhead going off. A hard white flash
// throws out sparks, glowing hull pieces and burning streamers, with thin smoke behind them
// (ExplosionLayers) and a light that catches nearby hulls. Every blast draws its own random seed, so
// size, timing, smoke and debris all differ from the last one. The wreckage flies on with the velocity of
// what blew up while the smoke falls behind; then it all frees itself.
public partial class ExplosionEffect : Node3D
{
    private static readonly StringName PiecesParam = "pieces";
    private static readonly StringName SeedParam = "seed";
    private static readonly StringName WarheadParam = "warhead";
    private static readonly StringName BornParam = "born";
    private static readonly StringName TempoParam = "tempo";

    // Blast radius on screen per unit of hull length, and per unit of warhead blast radius.
    private const float RadiusPerHullLength = 1.7f;
    private const float RadiusPerBlastRadius = 0.31f;

    // A capital's blast stays under this so it cannot swallow the sector.
    private const float MaxRadius = 60f;

    private const double Life = 3.6; // the last debris has shrunk away by then
    private const float GasDrag = 1.1f; // how fast smoke and sparks lose the inherited velocity, per second

    // Explosions on screen or off, for FrameProbe.
    public static int LiveCount { get; private set; }

    private float _radius;
    private float _pieces; // of wreckage; a warhead's only show as burning streamers
    private bool _warhead;
    private Vector3 _velocity; // of what blew up; the wreckage keeps it
    private Vector3 _gasVelocity; // what the smoke and sparks have left of it
    private double _age;
    private float _seed;
    private float _tempo = 1f;
    private float _lightPhase;
    private OmniLight3D? _light; // while it is one of the _lit

    // Every light is matched against every mesh around it, and in a big fight the light of one more blast cannot be told
    // apart. So only this many shine at a time: the ones that look biggest from the camera.
    private const int MaxLit = 24;
    private const float LightLife = 1.6f;
    private static readonly System.Collections.Generic.List<ExplosionEffect> _lit = [];
    private readonly System.Collections.Generic.List<MeshInstance3D> _layers = [];
    private readonly System.Collections.Generic.List<GeometryInstance3D> _wreckage = []; // the layers that keep _velocity

    // A hull of `hullLength` units coming apart while moving at `velocity`.
    public static ExplosionEffect CreateShipDeath(float hullLength, Vector3 velocity) =>
        new()
        {
            Name = "Explosion",
            _radius = Mathf.Min(hullLength * RadiusPerHullLength, MaxRadius),
            // Pieces are sized by the blast, so by the hull; a bigger hull also sheds more of them. About
            // 5 for a pod, 8 for a fighter, 10 for a bomber, 28 for a capital.
            _pieces = Mathf.Round(3.2f * Mathf.Sqrt(hullLength)),
            _velocity = velocity,
            _gasVelocity = velocity,
        };

    // A warhead or mine of `blastRadius` units going off: a fireball and a few burning fragments, no
    // wreckage. A splash-less weapon streams 0 and still gets a small pop.
    public static ExplosionEffect CreateBlast(float blastRadius) =>
        new()
        {
            Name = "Explosion",
            _radius = Mathf.Clamp(blastRadius * RadiusPerBlastRadius, 3f, 14f),
            _pieces = 18, // about 6 of them have streamers
            _warhead = true,
        };

    // One blast sized directly: one of the many in a dying station (BaseDestruction), or a rock shot apart.
    public static ExplosionEffect CreateSized(float radius, int pieces) =>
        new()
        {
            Name = "Explosion",
            _radius = radius,
            _pieces = pieces,
        };

    internal static void WarmShaders() => ExplosionLayers.Warm();

    public override void _EnterTree() => LiveCount++;

    public override void _ExitTree()
    {
        LiveCount--;
        _lit.Remove(this);
    }

    public override void _Ready()
    {
        WarmShaders();
        _seed = GD.Randf();
        _radius *= (float)GD.RandRange(0.88, 1.15);
        // Bigger blasts burn slower, which is most of what makes them look big.
        _tempo = Mathf.Clamp(Mathf.Pow(9f / _radius, 0.35f), 0.4f, 1.5f) * (float)GD.RandRange(0.9, 1.1);
        _lightPhase = GD.Randf() * 100f;

        ExplosionLayers.LightSmoke(Sun.SkyDirection);
        ExplosionLayers.Tick(GetProcessDeltaTime(), first: LiveCount == 1);
        // The layers share one origin, so their draw order has to be spelled out.
        AddLayer(ExplosionLayers.Smoke, 0f);
        if (_pieces > 0f)
            AddLayer(ExplosionLayers.Streamers, 1f);
        if (_pieces > 0f && !_warhead)
            AddLayer(ExplosionLayers.Debris, 0f);
        AddLayer(ExplosionLayers.Sparks, 2f);
        AddLayer(ExplosionLayers.Flash, 3f);

        Light();
        Advance(0);
    }

    private void Light()
    {
        if (_lit.Count >= MaxLit)
        {
            Vector3 eye = GetViewport().GetCamera3D()?.GlobalPosition ?? Vector3.Zero;
            var least = this;
            foreach (var other in _lit)
                if (Size(other) < Size(least))
                    least = other;
            if (least == this)
                return;
            least.Darken();

            float Size(ExplosionEffect blast) =>
                blast.IsVisibleInTree() ? blast._radius / Mathf.Max(eye.DistanceTo(blast.GlobalPosition), 1f) : 0f;
        }
        _light = new OmniLight3D
        {
            OmniRange = _radius * 7f,
            OmniAttenuation = 1.3f,
            ShadowEnabled = false,
        };
        AddChild(_light);
        _lit.Add(this);
    }

    private void Darken()
    {
        _light?.QueueFree();
        _light = null;
        _lit.Remove(this);
    }

    private void AddLayer(Mesh mesh, float order)
    {
        var layer = new MeshInstance3D
        {
            Mesh = mesh,
            Scale = Vector3.One * _radius,
            SortingOffset = order,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
        };
        AddChild(layer);
        layer.SetInstanceShaderParameter(BornParam, ExplosionLayers.Now);
        layer.SetInstanceShaderParameter(TempoParam, _tempo);
        layer.SetInstanceShaderParameter(SeedParam, _seed);
        layer.SetInstanceShaderParameter(WarheadParam, _warhead ? 1f : 0f);
        if (mesh == ExplosionLayers.Streamers || mesh == ExplosionLayers.Debris)
        {
            layer.SetInstanceShaderParameter(PiecesParam, _pieces);
            _wreckage.Add(layer);
        }
        _layers.Add(layer);
    }

    public override void _Process(double delta)
    {
        ExplosionLayers.Tick(delta, first: false);
        // The node follows the gas, and the wreckage flies on out of it at the ship's own speed.
        // Moving a node costs time even by nothing, so what stands still is left alone.
        if (_gasVelocity != Vector3.Zero)
        {
            Position += _gasVelocity * (float)delta;
            foreach (var layer in _wreckage)
                layer.Position += (_velocity - _gasVelocity) * (float)delta;
            _gasVelocity *= Mathf.Exp(-GasDrag * (float)delta);
        }
        Advance(delta * _tempo);
        if (_age >= Life)
            QueueFree();
    }

    private void Advance(double step)
    {
        _age += step;
        float t = (float)_age;
        for (int i = _layers.Count - 1; i >= 0; i--)
            if (t > ExplosionLayers.LifeOf(_layers[i].Mesh))
            {
                _layers[i].Visible = false;
                _layers.RemoveAt(i);
            }

        if (_light == null)
            return;
        if (t >= LightLife)
        {
            Darken();
            return;
        }
        // A white slam, then firelight that gutters out over about a second.
        float flicker = 0.8f + 0.2f * Mathf.Sin(t * 41f + _lightPhase) * Mathf.Sin(t * 23f + _lightPhase);
        _light.LightEnergy = 20f * Mathf.Exp(-t * 16f) + 9f * flicker * Mathf.Exp(-t * 3.4f);
        _light.LightColor = new Color(1f, 0.55f, 0.25f).Lerp(new Color(1f, 0.93f, 0.8f), Mathf.Exp(-t * 9f));
    }
}
