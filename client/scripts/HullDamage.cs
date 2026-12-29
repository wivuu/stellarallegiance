using System;
using System.Collections.Generic;
using System.Linq;
using Godot;

// How battered one ship looks, visual only: scorch marks that add up as the hull drops, then smoke, and near the
// end sparks and embers. Also the glowing spot each hit on bare hull leaves for a moment (the flash and sparks
// are HullHit). Everything goes away again as the hull is repaired.
//
// It hangs under "ShipModel" beside the hull, so first person hides it: no smoke in the pilot's own view. It
// fades with the hull under a cloak, and a cloaked ship neither smokes nor sparks.
//
// ShipRenderer makes one at a ship's first hit or damage and feeds it (HitHull, ObserveHull).
public partial class HullDamage : Node3D
{
    // Shares of the full hull.
    private const float ScorchBelow = 0.8f;
    private const float SmokeBelow = 0.5f;
    private const float CriticalBelow = HullCues.HullCriticalFrac;

    private const int MaxMarks = 8;
    private const int MaxHot = 8;
    private const int MaxSpots = MaxMarks + MaxHot; // as in ScorchCode
    private const float MarkSeconds = 0.5f; // for a mark to appear or go
    private const float MatchSeconds = 0.5f; // how far apart a hit and the damage it did may be seen
    private const float HotSeconds = 0.5f; // glow of a hit by a small gun
    private const float SmokeRange = 900f; // units from the camera
    private const float SmokeFullSpeed = 150f; // units per second
    private const float SparkRange = 400f;
    private const float CloakedBelow = 0.95f; // share of the hull still shown

    private static readonly NodePath PathInShip = "ShipModel/HullDamage";
    private static readonly Shader ScorchShader = new() { Code = ScorchCode };
    private static readonly StringName SpotsParam = "spots";
    private static readonly StringName LooksParam = "looks";
    private static readonly StringName CountParam = "count";
    private static readonly StringName CriticalParam = "critical";
    private static readonly StringName ShownParam = "shown";

    internal static void WarmShaders()
    {
        EngineGlow.WarmShaders(); // the smoke
        _ = ScorchShader;
    }

    private sealed class Mark
    {
        public Vector3 At;
        public Vector3 Outward;
        public float Radius;
        public float Soot; // 0..1, how much of it shows
        public bool Going;
    }

    private struct HotSpot
    {
        public Vector3 At;
        public float Radius;
        public float Age; // 0..1 over Seconds
        public float Seconds;
    }

    private readonly Aabb _box;
    private readonly ulong _seed;
    private readonly float _markRadius;
    private readonly MeshRaycaster _surface;
    private readonly List<MeshInstance3D> _skin = new();
    private readonly ShaderMaterial _mat;
    private readonly List<Mark> _marks = new(); // oldest first; the smoke comes from the first one
    private readonly List<HotSpot> _hot = new();
    private readonly Vector4[] _spots = new Vector4[MaxSpots]; // place and radius
    private readonly Vector2[] _looks = new Vector2[MaxSpots]; // soot, glow
    private GpuParticles3D? _smoke;
    private float _smokeShown = -1f;
    private Vector3 _lastPlace;
    private float _speed;
    private float _hull = 1f;
    private int _owed; // marks still waiting for the hit that made them
    private float _owedFor;
    private int _placed; // marks put at a place of their own, so each gets another one
    private (Vector3 At, Vector3 Outward)? _lastHit; // not yet given a mark
    private float _lastHitAge;
    private float _shown = 1f;
    private float _nextSpark;
    private bool _dirty;

    // `hull` is the visual hull and `box` its box, both in this node's own frame. `seed` decides where marks go
    // that no visible hit explains, so every player sees those in the same places.
    public HullDamage(Node3D hull, Aabb box, ulong seed)
    {
        WarmShaders();
        Name = "HullDamage";
        _box = box;
        _seed = seed;
        float length = box.Size[(int)box.Size.MaxAxisIndex()];
        _markRadius = Mathf.Clamp(length * 0.13f, 0.4f, 5f);
        _surface = new MeshRaycaster(hull, Transform3D.Identity);
        _mat = new ShaderMaterial { Shader = ScorchShader };
        _mat.SetShaderParameter("grain", _markRadius);
        ShieldSkin.CoverMeshes(this, hull, hull.Transform, _skin);
        foreach (var layer in _skin)
            layer.MaterialOverride = _mat;
        SetProcess(false);
    }

    // The one on this ship. `make` builds it if there is none yet; null = none, or the ship has no model for it.
    public static HullDamage? Of(Node3D ship, ulong shipId, bool make)
    {
        if (ship.GetNodeOrNull<HullDamage>(PathInShip) is { } existing)
            return existing;
        if (
            !make
            || ship.GetNodeOrNull<Node3D>("ShipModel") is not { } model
            || !model.HasMeta(ShipModelLoader.ModelBoxMeta)
            || ShipModelLoader.HullOf(model) is not { } hull
        )
            return null;
        var damage = new HullDamage(hull, model.GetMeta(ShipModelLoader.ModelBoxMeta).AsAabb(), shipId);
        // A ship already cloaked: CloakFx only gets round to new meshes a moment later.
        Node? mesh = hull as MeshInstance3D ?? hull.FindChildren("*", nameof(MeshInstance3D), owned: false).FirstOrDefault();
        if (mesh is MeshInstance3D { Transparency: > 0f } faded)
            NodeFx.DimNode(damage, faded.Transparency);
        model.AddChild(damage);
        return damage;
    }

    // Does a ship with this share of its hull left look any different from a whole one?
    public static bool Shows(float hull) => hull < ScorchBelow;

    // The newest share of the hull left, 0..1. `before` = the damage was done before the ship came into view.
    public void Observe(float hull, bool before = false)
    {
        if (hull == _hull)
            return;
        _hull = hull;
        _mat.SetShaderParameter(
            CriticalParam,
            hull < CriticalBelow ? 1f - 0.5f * Mathf.Clamp(hull / CriticalBelow, 0f, 1f) : 0f
        );
        int want = Shows(hull) ? Mathf.Clamp(Mathf.CeilToInt((1f - hull / ScorchBelow) * MaxMarks), 1, MaxMarks) : 0;
        int have = _marks.Count(m => !m.Going);

        // Repaired: the newest marks go first.
        _owed = Math.Max(want - have, 0);
        for (int i = _marks.Count - 1; i >= 0 && have > want; i--)
            if (!_marks[i].Going)
            {
                _marks[i].Going = true;
                have--;
            }

        if (before)
        {
            for (; _owed > 0; _owed--)
                AddMark(OwnPlace(), 1f);
        }
        else if (_owed > 0 && _lastHit is { } hit)
            Settle(hit);
        SetProcess(true);
    }

    // A shot of `damage` points passing through world point `at` along `direction` struck bare hull. Returns where
    // on the surface, in world space.
    public Vector3 Hit(Node3D ship, Vector3 at, Vector3 direction, float damage)
    {
        Transform3D toHull = GlobalTransform.AffineInverse();
        var (point, outward) = Impact(toHull * at, (toHull.Basis * direction).Normalized());
        // A Gat round is about half a unit; the Rail Gun is under four times that.
        float size = Mathf.Clamp(0.55f * Mathf.Pow(Mathf.Max(damage, 1f) / 10f, 0.3f), 0.45f, 2f);
        if (_hot.Count == MaxHot)
            _hot.RemoveAt(0);
        _hot.Add(
            new HotSpot
            {
                At = point,
                Radius = size * 0.8f,
                Seconds = HotSeconds * Mathf.Max(size / 0.55f, 1f),
            }
        );
        Vector3 world = GlobalTransform * point;
        Transform3D toShip = ship.GlobalTransform.AffineInverse();
        HullHit.Spawn(ship, toShip * world, toShip.Basis * (GlobalTransform.Basis * outward), size);
        if (_owed > 0)
            Settle((point, outward));
        else
        {
            _lastHit = (point, outward);
            _lastHitAge = 0f;
        }
        SetProcess(true);
        return world;
    }

    // One owed mark goes where the shot struck.
    private void Settle((Vector3 At, Vector3 Outward) hit)
    {
        AddMark(hit, 0f);
        _owed--;
        _owedFor = 0f;
        _lastHit = null;
    }

    private void AddMark((Vector3 At, Vector3 Outward) place, float soot)
    {
        if (_marks.Count == MaxMarks)
            _marks.RemoveAt(Math.Max(_marks.FindIndex(m => m.Going), 0));
        // The first one is the worst.
        float size = _marks.Count == 0 ? 1.3f : 0.7f + 0.5f * Fraction(_placed + _marks.Count * 7);
        _marks.Add(
            new Mark
            {
                At = place.At,
                Outward = place.Outward,
                Radius = _markRadius * size,
                Soot = soot,
            }
        );
        _dirty = true;
    }

    // Where a shot through `at` meets the hull. Bolts count as hits a little way off a small ship: one that passes
    // it by strikes the side it came past.
    private (Vector3 At, Vector3 Outward) Impact(Vector3 at, Vector3 along)
    {
        Vector3 far = along * (_box.Size.Length() * 2f);
        if (_surface.IntersectSegment(at - far, at + far, out Vector3 struck, out Vector3 normal))
            return (struck, normal.Dot(along) > 0f ? -normal : normal);
        Vector3 centre = _box.GetCenter();
        return FromOutside((at - along * _markRadius - centre).Normalized());
    }

    // The outermost surface on this side of the hull.
    private (Vector3 At, Vector3 Outward) FromOutside(Vector3 side)
    {
        Vector3 centre = _box.GetCenter();
        Vector3 far = side * _box.Size.Length();
        if (_surface.IntersectSegment(centre + far, centre - far, out Vector3 struck, out Vector3 normal))
            return (struck, normal.Dot(side) < 0f ? -normal : normal);
        return (centre, side);
    }

    // The next place of the ship's own for a mark no hit was seen for.
    private (Vector3 At, Vector3 Outward) OwnPlace()
    {
        int n = _placed++;
        // Spread over the length of the hull, seen from above, below and the sides alike.
        float turn = Fraction(n * 2) * Mathf.Tau;
        var side = new Vector3(Mathf.Cos(turn), Mathf.Sin(turn), 0f);
        Vector3 on = _box.GetCenter() + Vector3.Back * ((Fraction(n * 2 + 1) - 0.5f) * 0.7f * _box.Size.Z);
        Vector3 far = side * _box.Size.Length();
        if (_surface.IntersectSegment(on + far, on - far, out Vector3 struck, out Vector3 normal))
            return (struck, normal.Dot(side) < 0f ? -normal : normal);
        return FromOutside(side);
    }

    // The ship's own random number `n`, 0..1.
    private float Fraction(int n)
    {
        ulong x = (_seed + 1) * 0x9E3779B97F4A7C15UL + (ulong)n * 0xD1B54A32D192ED03UL;
        x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
        x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
        return ((x ^ (x >> 31)) >> 40) / (float)(1 << 24);
    }

    public override void _Process(double delta)
    {
        float dt = (float)delta;
        // The skin carries whatever fade the ship's meshes were given: a cloak, or a contact being lost.
        float shown = _skin.Count > 0 ? 1f - _skin[0].Transparency : 1f;
        if (shown != _shown)
        {
            _shown = shown;
            _mat.SetShaderParameter(ShownParam, shown);
        }

        if (_lastHit != null && (_lastHitAge += dt) > MatchSeconds)
            _lastHit = null;
        if (_owed > 0 && (_owedFor += dt) > MatchSeconds)
        {
            for (; _owed > 0; _owed--)
                AddMark(OwnPlace(), 0f);
            _owedFor = 0f;
        }

        foreach (var mark in _marks)
        {
            float soot = Mathf.MoveToward(mark.Soot, mark.Going ? 0f : 1f, dt / MarkSeconds);
            _dirty |= soot != mark.Soot;
            mark.Soot = soot;
        }
        _marks.RemoveAll(m => m.Going && m.Soot <= 0f);
        for (int i = _hot.Count - 1; i >= 0; i--)
        {
            HotSpot hot = _hot[i];
            hot.Age += dt / hot.Seconds;
            _hot[i] = hot;
            _dirty = true;
            if (hot.Age >= 1f)
                _hot.RemoveAt(i);
        }
        if (_dirty)
            Upload();
        Smoke(dt);
        Spark(dt);

        // Nothing left to do: a whole hull that was hit, or repaired.
        if (_marks.Count == 0 && _hot.Count == 0 && _owed == 0 && _lastHit == null)
            SetProcess(false);
    }

    private void Upload()
    {
        _dirty = false;
        int count = 0;
        foreach (var mark in _marks)
        {
            _spots[count] = new Vector4(mark.At.X, mark.At.Y, mark.At.Z, mark.Radius);
            _looks[count++] = new Vector2(mark.Soot, 0f);
        }
        foreach (var hot in _hot)
        {
            _spots[count] = new Vector4(hot.At.X, hot.At.Y, hot.At.Z, hot.Radius);
            _looks[count++] = new Vector2(0f, (1f - hot.Age) * (1f - hot.Age));
        }
        _mat.SetShaderParameter(SpotsParam, _spots);
        _mat.SetShaderParameter(LooksParam, _looks);
        _mat.SetShaderParameter(CountParam, count);
        foreach (var layer in _skin)
            layer.Visible = count > 0;
    }

    private void Smoke(float dt)
    {
        // Eased, and a warp's jump counts as no more than full speed.
        Vector3 place = GlobalPosition;
        float speed = Mathf.Min(place.DistanceTo(_lastPlace) / Mathf.Max(dt, 1e-4f), SmokeFullSpeed);
        _speed = Mathf.Lerp(_speed, speed, 1f - Mathf.Exp(-4f * dt));
        _lastPlace = place;
        bool smoking = _hull < SmokeBelow && _marks.Count > 0 && _shown > CloakedBelow;
        if (smoking && _smoke == null)
        {
            float vent = _markRadius * 0.4f;
            var flow = new EngineGlow.SmokeFlow(
                Amount: 100,
                Lifetime: 1.8f,
                // No up or down out here: it seeps out and spreads evenly. More swirl than this would push all
                // the smoke of a ship that holds still the same way.
                Speed: 0.5f,
                Spread: 3f,
                Swirl: 2.5f,
                Billowing: 0.85f
            );
            var soot = new Color(0.05f, 0.045f, 0.04f);
            _smoke = EngineGlow.NewSmoke([new Vector4(0f, 0f, 0f, vent)], 1, flow, soot, EngineGlow.DamageSmokeLook);
            _smoke.VisibilityRangeEnd = SmokeRange;
            AddChild(_smoke);
        }
        if (_smoke == null)
            return;
        _smoke.Emitting = smoking;
        if (_marks.Count > 0)
            _smoke.Transform = new Transform3D(ModelGeom.BasisFacingZ(-_marks[0].Outward), _marks[0].At);
        EngineGlow.LightSmoke();
        // Thin at first, thick near the end.
        float shown = _shown * (_hull < CriticalBelow ? 1f : 0.5f);
        // A fast ship draws the same smoke out over a longer trail: make up for some of that.
        shown *= Mathf.Lerp(1f, 3f, _speed / SmokeFullSpeed);
        if (Mathf.Abs(shown - _smokeShown) > 0.01f)
            _smoke.SetInstanceShaderParameter(ShownParam, _smokeShown = shown);
    }

    private void Spark(float dt)
    {
        if (_hull >= CriticalBelow || _marks.Count == 0 || (_nextSpark -= dt) > 0f)
            return;
        _nextSpark = (float)GD.RandRange(1.2, 4.0);
        if (_shown <= CloakedBelow || !IsVisibleInTree())
            return;
        if (GetViewport().GetCamera3D() is not { } cam || cam.GlobalPosition.DistanceTo(GlobalPosition) > SparkRange)
            return;
        Mark mark = _marks[(int)(GD.Randi() % (uint)_marks.Count)];
        HullHit.Spawn(this, mark.At, mark.Outward, Mathf.Clamp(_markRadius * 0.6f, 0.35f, 2f), flash: 0.15f);
    }

    // Soot darkens the hull underneath and the glow is added to it, hence premultiplied alpha.
    private const string ScorchCode =
        """
            shader_type spatial;
            render_mode unshaded, blend_premul_alpha, cull_back, depth_draw_never, shadows_disabled, skip_vertex_transform;

            uniform vec4 spots[16]; // place in units, radius
            uniform vec2 looks[16]; // soot, glow; each 0..1
            uniform int count = 0;
            uniform float grain = 1.0; // size of the pattern, in units
            uniform float critical = 0.0; // embers in the soot
            uniform float shown = 1.0;

            """
        + ShieldSkin.SkinVertexCode
        + ShieldSkin.NoiseCode
        + """

            void fragment() {
                vec3 q = at / grain;
                float ragged = vnoise(q * 1.7) * 0.55 + vnoise(q * 4.6 + 3.0) * 0.3 + vnoise(q * 11.0) * 0.15;
                float soot = 0.0;
                float hot = 0.0;
                for (int i = 0; i < count; i++) {
                    float d = distance(at, spots[i].xyz) / spots[i].w;
                    soot = max(soot, looks[i].x * smoothstep(1.0, 0.45, d + ragged * 1.2 - 0.55));
                    hot = max(hot, looks[i].y * exp(-d * d * 5.0) * (0.55 + 0.9 * ragged));
                }
                // Embers creep along veins in the burnt plating.
                float veins = smoothstep(0.88, 1.0, 1.0 - abs(2.0 * vnoise(q * 3.4 + 7.0) - 1.0));
                float flicker = 0.55 + 0.45 * vnoise(vec3(q.xy * 1.5, TIME * 2.6 + q.z));
                float ember = smoothstep(0.6, 1.0, soot) * veins * flicker * critical * smoothstep(0.8, 1.0, shown);
                float heat = max(hot, ember * 0.5);

                ALPHA = soot * (1.15 - 0.2 * soot) * 0.96 * shown; // dark well before its middle
                ALBEDO = vec3(0.011, 0.010, 0.009) * ALPHA
                    + mix(vec3(1.0, 0.10, 0.01), vec3(1.0, 0.62, 0.25), heat) * heat * 3.0 * shown;
            }
            """;
}
