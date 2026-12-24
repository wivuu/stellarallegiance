using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Godot;

// Where rocks and stations keep the sun off the dust: a map of the sector seen from the sun. Each texel holds
// how far down-sun the thing covering it stands and the distance to the edge of its outline (negative inside),
// so one lookup per ray step gives a shadow with a crisp or a soft edge at any distance behind the rock, from
// far fewer texels than a picture of the outline would take.
//
// Drawn on the CPU, since a rock covers only a few dozen texels, and by a worker thread, so that no frame waits
// for it. Redrawn a few times a second because rocks tumble.
public sealed class DustShadowMap
{
    public const int Size = 768;
    private const float Nothing = 4000f; // as "distance outside the outline"
    private const float Margin = 3f; // texels drawn around an outline, room for the soft edge

    private readonly Half[] _texels = new Half[Size * Size * 2];
    private readonly float[] _edge = new float[Size * Size];
    private readonly List<Vector2> _points = new();
    private readonly List<Vector2> _hull = new();
    private Vector3 _u,
        _v,
        _down;
    private Vector3 _middle;
    private float _span = 1f;

    public ReadOnlySpan<byte> Bytes => MemoryMarshal.AsBytes(_texels.AsSpan());

    private readonly List<(Transform3D At, Vector3[] Verts)> _work = new();
    private Task? _drawing;

    // Hands out the map once each time a drawing is finished.
    public bool TakeFinished()
    {
        if (_drawing is not { IsCompleted: true } done)
            return false;
        _drawing = null;
        if (done.Exception is { } e)
            Log.Error($"[Dust] shadow map: {e.InnerException}");
        return done.IsCompletedSuccessfully;
    }

    // Rows that take a world point to the map (0..1) and to its distance down-sun.
    public Vector4 RowU => Row(_u / _span, 0.5f);
    public Vector4 RowV => Row(_v / _span, 0.5f);
    public Vector4 RowDown => Row(_down, 0f);

    private Vector4 Row(Vector3 axis, float offset) => new(axis.X, axis.Y, axis.Z, offset - axis.Dot(_middle));

    // Turn the map to a sector: wide enough for its whole dust box.
    public void Aim(Vector3 toSun, Vector3 boxMin, Vector3 boxSize)
    {
        _drawing?.Wait(); // it reads what changes here
        _drawing = null;
        _down = -toSun;
        _u = toSun.Cross(Mathf.Abs(toSun.Y) > 0.95f ? Vector3.Right : Vector3.Up).Normalized();
        _v = toSun.Cross(_u);
        _middle = boxMin + boxSize * 0.5f;
        float Reach(Vector3 axis) => boxSize.Dot(axis.Abs());
        _span = Mathf.Max(Reach(_u), Reach(_v));
    }

    // Start drawing, unless the last one is still under way.
    public void Draw(IReadOnlyList<(Node3D Node, Vector3[] LocalVerts)> occluders)
    {
        if (_drawing != null)
            return;
        _work.Clear();
        foreach (var (node, verts) in occluders)
            if (GodotObject.IsInstanceValid(node) && node.IsInsideTree())
                _work.Add((node.GlobalTransform, verts));
        _drawing = Task.Run(DrawAll);
    }

    private void DrawAll()
    {
        Array.Fill(_edge, Nothing);
        var clear = new Half[] { Half.MaxValue, (Half)Nothing };
        MemoryMarshal.Cast<Half, uint>(_texels.AsSpan()).Fill(MemoryMarshal.Cast<Half, uint>(clear.AsSpan())[0]);
        foreach (var (at, verts) in _work)
            DrawOne(at, verts);
    }

    private void DrawOne(Transform3D at, Vector3[] verts)
    {
        float texel = _span / Size;
        _points.Clear();
        foreach (var vert in verts)
        {
            Vector3 p = at * vert - _middle;
            _points.Add(new Vector2(p.Dot(_u), p.Dot(_v)) / texel + Vector2.One * (Size * 0.5f));
        }
        Outline();
        if (_hull.Count < 3)
            return;
        var depth = (Half)Mathf.Clamp((at.Origin - _middle).Dot(_down), -30000f, 30000f);
        Vector2 lo = _hull[0],
            hi = _hull[0];
        foreach (var p in _hull)
            (lo, hi) = (lo.Min(p), hi.Max(p));
        // A thing smaller than the margin can still soften across it.
        float margin = Margin + 24f / texel;
        int x0 = Mathf.Max(0, Mathf.FloorToInt(lo.X - margin)),
            x1 = Mathf.Min(Size - 1, Mathf.CeilToInt(hi.X + margin)),
            y0 = Mathf.Max(0, Mathf.FloorToInt(lo.Y - margin)),
            y1 = Mathf.Min(Size - 1, Mathf.CeilToInt(hi.Y + margin));
        for (int y = y0; y <= y1; y++)
        for (int x = x0; x <= x1; x++)
        {
            var p = new Vector2(x + 0.5f, y + 0.5f);
            float outside = float.NegativeInfinity;
            for (int i = 0; i < _hull.Count; i++)
            {
                Vector2 a = _hull[i],
                    along = (_hull[(i + 1) % _hull.Count] - a).Normalized();
                outside = Mathf.Max(outside, (p.X - a.X) * along.Y - (p.Y - a.Y) * along.X);
            }
            outside *= texel;
            int at1 = y * Size + x;
            if (outside >= _edge[at1])
                continue;
            _edge[at1] = outside;
            _texels[at1 * 2] = depth;
            _texels[at1 * 2 + 1] = (Half)outside;
        }
    }

    // The convex outline of _points, counter-clockwise (Andrew's monotone chain).
    private void Outline()
    {
        _hull.Clear();
        _points.Sort((a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
        for (int pass = 0; pass < 2; pass++)
        {
            int start = _hull.Count;
            foreach (var p in _points)
            {
                while (_hull.Count >= start + 2 && (_hull[^1] - _hull[^2]).Cross(p - _hull[^1]) <= 1e-6f)
                    _hull.RemoveAt(_hull.Count - 1);
                _hull.Add(p);
            }
            _hull.RemoveAt(_hull.Count - 1);
            _points.Reverse();
        }
    }
}
