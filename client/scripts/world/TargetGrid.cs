using System;
using System.Collections.Generic;
using Godot;

// Finds which of many targets a short line comes near, without looking at the rest. Space is cut into cubes, and every
// target is listed in each cube it reaches into. Filled anew every frame (Clear, then Add); after that it makes no
// garbage.
public sealed class TargetGrid
{
    private const float Cube = 64f; // about a frame's flight of a fast bolt on a slow machine
    private const int Buckets = 4096; // cubes share them; that only costs a needless test now and then
    private const int MostCubes = 256; // whatever spans more is always, or always finds, near

    private readonly int[] _first = new int[Buckets]; // index into _entries + 1, 0 = empty
    private readonly List<(int Target, int Next)> _entries = [];
    private readonly List<int> _everywhere = [];
    private readonly List<int> _near = [];
    private int _count;

    public void Clear()
    {
        Array.Clear(_first);
        _entries.Clear();
        _everywhere.Clear();
        _count = 0;
    }

    // Targets are numbered from 0 in the order they are added.
    public void Add(Vector3 at, float reach)
    {
        int target = _count++;
        var (low, high) = (CubeOf(at - Vector3.One * reach), CubeOf(at + Vector3.One * reach));
        if (Cubes(low, high) > MostCubes)
        {
            _everywhere.Add(target);
            return;
        }
        for (int x = low.X; x <= high.X; x++)
        for (int y = low.Y; y <= high.Y; y++)
        for (int z = low.Z; z <= high.Z; z++)
        {
            ref int first = ref _first[BucketOf(x, y, z)];
            _entries.Add((target, first));
            first = _entries.Count;
        }
    }

    // Every target the line from `a` to `b` may come near, lowest number first; some may repeat. Good until the next call.
    public List<int> Near(Vector3 a, Vector3 b)
    {
        _near.Clear();
        var (low, high) = (CubeOf(a.Min(b)), CubeOf(a.Max(b)));
        if (Cubes(low, high) > MostCubes)
        {
            for (int i = 0; i < _count; i++)
                _near.Add(i);
            return _near;
        }
        _near.AddRange(_everywhere);
        for (int x = low.X; x <= high.X; x++)
        for (int y = low.Y; y <= high.Y; y++)
        for (int z = low.Z; z <= high.Z; z++)
        for (int i = _first[BucketOf(x, y, z)]; i != 0; i = _entries[i - 1].Next)
            _near.Add(_entries[i - 1].Target);
        if (_near.Count > 1)
            _near.Sort();
        return _near;
    }

    private static Vector3I CubeOf(Vector3 at) =>
        new(Mathf.FloorToInt(at.X / Cube), Mathf.FloorToInt(at.Y / Cube), Mathf.FloorToInt(at.Z / Cube));

    private static long Cubes(Vector3I low, Vector3I high) =>
        (high.X - low.X + 1L) * (high.Y - low.Y + 1L) * (high.Z - low.Z + 1L);

    private static int BucketOf(int x, int y, int z) => ((x * 73856093) ^ (y * 19349663) ^ (z * 83492791)) & (Buckets - 1);
}
