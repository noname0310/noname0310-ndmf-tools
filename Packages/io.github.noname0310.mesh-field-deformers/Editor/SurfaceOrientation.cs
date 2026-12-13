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
            // Already collapsed or inverted faces must not suppress nearby
            // motion. Keep testing the entire blend on each usable face.
            var f = g.ContactTriangles;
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
                (scale, next) = (next, scale);
                if (pass == 11)
                    LimitRemaining(g, delta, scale);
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
                if (delta[i].Equals(Vector3.zero))
                    return;
                next[i] = Mathf.Min(next[i], cap);
                foreach (int j in g.Neighbors[i])
                    next[j] = Mathf.Min(next[j], Mathf.Lerp(cap, scale[j], .45f));
            }
        }

        // A very thin triangle may still fail after smoothing. Backtrack only
        // its moving corners, then recheck every face whose motion changed.
        // Each update halves a positive scale or pins the vertex, so even a
        // chain of degenerate patches terminates without a global reduction.
        private static void LimitRemaining(SurfaceGraph g, Vector3[] delta, float[] scale)
        {
            var faces = g.ContactTriangles;
            var first = new int[g.Count];
            var next = new int[faces.Length];
            var pending = new bool[faces.Length / 3];
            var queue = new System.Collections.Generic.Queue<int>();
            for (int k = 0; k < faces.Length; k++)
            {
                int i = g.Rep[faces[k]];
                next[k] = first[i];
                first[i] = k + 1;
            }
            for (int j = 0; j < faces.Length; j += 3)
                Check(j);
            while (queue.Count != 0)
            {
                int face = queue.Dequeue();
                pending[face] = false;
                Check(face * 3);
            }

            void Check(int j)
            {
                int a = g.Rep[faces[j]], b = g.Rep[faces[j + 1]], c = g.Rep[faces[j + 2]];
                var u = delta[a] * scale[a];
                var v = delta[b] * scale[b];
                var w = delta[c] * scale[c];
                if (u.Equals(v) && u.Equals(w) || Safe(g.P[b] - g.P[a], g.P[c] - g.P[a], v - u, w - u))
                    return;
                Reduce(a);
                Reduce(b);
                Reduce(c);
            }

            void Reduce(int i)
            {
                if (scale[i] == 0 || delta[i].Equals(Vector3.zero))
                    return;
                scale[i] = scale[i] < 1e-5f ? 0 : scale[i] * .5f;
                for (int k = first[i] - 1; k >= 0; k = next[k] - 1)
                {
                    int face = k / 3;
                    if (pending[face])
                        continue;
                    pending[face] = true;
                    queue.Enqueue(face);
                }
            }
        }
    }
}
