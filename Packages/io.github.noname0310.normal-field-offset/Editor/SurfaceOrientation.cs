using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    internal static class SurfaceOrientation
    {
        // Project onto the original normal. The signed area is quadratic in the
        // blend weight, so testing just the final pose can miss an inversion.
        private static bool Safe(Vector3 a, Vector3 b, Vector3 da, Vector3 db)
        {
            var n = Vector3.Cross(a, b);
            float area = n.sqrMagnitude;
            if (area < 1e-20f)
                return true;
            float linear = Vector3.Dot(n, Vector3.Cross(a, db) + Vector3.Cross(da, b));
            float square = Vector3.Dot(n, Vector3.Cross(da, db));
            float t = square > 0 ? Mathf.Clamp01(-.5f * linear / square) : 1;
            return area * .85f + t * (linear + t * square) >= 0;
        }

        internal static float[] Limit(SurfaceGraph g, Vector3[] delta)
        {
            float[] scale = null, next = null;
            var f = g.Faces;
            for (int pass = 0; pass < 12; pass++)
            {
                bool bad = false;
                for (int j = 0; j < f.Length; j += 3)
                {
                    int a = g.Rep[f[j]], b = g.Rep[f[j + 1]], c = g.Rep[f[j + 2]];
                    var u = delta[a];
                    var v = delta[b];
                    var w = delta[c];
                    if (scale != null)
                    {
                        u *= scale[a];
                        v *= scale[b];
                        w *= scale[c];
                    }
                    if (u.Equals(v) && u.Equals(w))
                        continue;
                    if (Safe(g.P[b] - g.P[a], g.P[c] - g.P[a], v - u, w - u))
                        continue;
                    if (!bad)
                    {
                        bad = true;
                        if (scale == null)
                        {
                            scale = new float[g.Count];
                            System.Array.Fill(scale, 1);
                        }
                        next ??= new float[g.Count];
                        System.Array.Copy(scale, next, g.Count);
                    }
                    float bound = .6f * Mathf.Min(scale[a], Mathf.Min(scale[b], scale[c]));
                    Clamp(a, bound);
                    Clamp(b, bound);
                    Clamp(c, bound);
                }
                if (!bad)
                    break;
                if (pass == 11)
                {
                    // Very thin triangles can remain ill-conditioned. A uniform
                    // backtrack preserves shared edges and all pins in that case.
                    float factor = 1;
                    for (int j = 0; j < f.Length; j += 3)
                    {
                        int a = g.Rep[f[j]], b = g.Rep[f[j + 1]], c = g.Rep[f[j + 2]];
                        var u = delta[a] * scale[a];
                        var db = delta[b] * scale[b] - u;
                        var dc = delta[c] * scale[c] - u;
                        while (factor > 0 && !Safe(g.P[b] - g.P[a], g.P[c] - g.P[a], db * factor, dc * factor))
                            factor = factor < 1e-5f ? 0 : factor * .5f;
                    }
                    for (int i = 0; i < scale.Length; i++)
                        scale[i] *= factor;
                    break;
                }
                (scale, next) = (next, scale);
            }
            if (scale != null)
            {
                g.Scatter(scale);
                for (int i = 0; i < delta.Length; i++)
                    delta[i] *= scale[i];
            }
            return scale;

            void Clamp(int i, float cap)
            {
                next[i] = Mathf.Min(next[i], cap);
                foreach (int j in g.Neighbors[i])
                    next[j] = Mathf.Min(next[j], Mathf.Lerp(cap, scale[j], .45f));
            }
        }
    }
}
