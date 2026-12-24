using System.Collections.Generic;
using Godot;

// The few points of a mesh that can ever be on its outline, whichever way it is turned. DustShadowMap draws the
// shadows of rocks and stations from them.
public static class ShadowOutline
{
    // Reduce a raw mesh vertex cloud to just its directional extremes — a hull vertex is always the
    // farthest point along SOME direction, so ~48 evenly-spread directions leave a tiny superset of the
    // true silhouette with no visible change (mirrors ConvexHull.ReduceToExtremes). Keeps the per-occluder
    // hull build to a few dozen points instead of the thousands an art mesh carries.
    public static Vector3[] Extremes(IReadOnlyList<Vector3> pts, int dirCount = 48)
    {
        if (pts.Count <= dirCount)
        {
            var all = new Vector3[pts.Count];
            for (int i = 0; i < pts.Count; i++)
                all[i] = pts[i];
            return all;
        }
        Vector3[] dirs = FibonacciSphere(dirCount);
        var bestIdx = new int[dirs.Length];
        var bestDot = new float[dirs.Length];
        for (int d = 0; d < dirs.Length; d++)
            bestDot[d] = float.NegativeInfinity;
        for (int i = 0; i < pts.Count; i++)
        {
            Vector3 p = pts[i];
            for (int d = 0; d < dirs.Length; d++)
            {
                float dot = p.Dot(dirs[d]);
                if (dot > bestDot[d])
                {
                    bestDot[d] = dot;
                    bestIdx[d] = i;
                }
            }
        }
        var keep = new HashSet<int>(bestIdx);
        var outPts = new Vector3[keep.Count];
        int k = 0;
        foreach (int i in keep)
            outPts[k++] = pts[i];
        return outPts;
    }

    private static Vector3[] FibonacciSphere(int n)
    {
        var dirs = new Vector3[n];
        float golden = Mathf.Pi * (3f - Mathf.Sqrt(5f));
        for (int i = 0; i < n; i++)
        {
            float y = 1f - (i + 0.5f) * 2f / n;
            float r = Mathf.Sqrt(Mathf.Max(0f, 1f - y * y));
            float theta = golden * i;
            dirs[i] = new Vector3(Mathf.Cos(theta) * r, y, Mathf.Sin(theta) * r);
        }
        return dirs;
    }
}
