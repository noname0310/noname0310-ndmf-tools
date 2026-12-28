using Unity.Burst;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    [BurstCompile]
    internal static class SurfaceOrientation
    {
        // Project onto the original normal. The signed area is quadratic in the
        // blend weight, so testing just the final pose can miss an inversion.
        internal static bool Safe(Vector3 a, Vector3 b, Vector3 da, Vector3 db)
            => Margin(a, b, da, db, out _, out _, out _) >= 0;

        private static float Margin(Vector3 a, Vector3 b, Vector3 da, Vector3 db,
                                    out Vector3 n, out float area, out float t)
        {
            n = Vector3.Cross(a, b);
            area = n.sqrMagnitude;
            t = 1;
            if (area < 1e-20f)
                return 0;
            float linear = Vector3.Dot(n, Vector3.Cross(a, db) + Vector3.Cross(da, b));
            float square = Vector3.Dot(n, Vector3.Cross(da, db));
            if (square > 0)
                t = Mathf.Clamp01(-.5f * linear / square);
            return area * .85f + t * (linear + t * square);
        }

        // A uniform scale reduction around a fold also cancels useful motion
        // on neighbouring triangles. First shorten only the displacements
        // that reduce the signed area at its minimum.
        // Limit still checks the entire interpolation after this projection.
        internal static unsafe void ProjectRepair(SurfaceGraph g, Vector3[] direction, float[] u)
        {
            fixed (int* faces = g.ContactTriangles, rep = g.Rep)
            fixed (Vector3* p = g.P, d = direction)
            fixed (float* values = u)
                Project(faces, g.ContactTriangles.Length, rep, p, d, values);
        }

        [BurstCompile(FloatMode = FloatMode.Strict, CompileSynchronously = true)]
        private static unsafe void Project(int* faces, int count, int* rep, Vector3* p, Vector3* d, float* u)
        {
            for (int pass = 0; pass < 6; pass++)
            {
                bool changed = false;
                for (int i = 0; i < count; i += 3)
                {
                    int k = (pass & 1) == 0 ? i : count - 3 - i;
                    int a = rep[faces[k]], b = rep[faces[k + 1]], c = rep[faces[k + 2]];
                    if (u[a] == 0 && u[b] == 0 && u[c] == 0) continue;
                    var ab = p[b] - p[a];
                    var ac = p[c] - p[a];
                    var da = d[a] * u[a];
                    var dab = d[b] * u[b] - da;
                    var dac = d[c] * u[c] - da;
                    float margin = Margin(ab, ac, dab, dac, out var n, out float area, out float t);
                    if (margin >= 0) continue;
                    var gb = Vector3.Cross(ac + dac * t, n) * t;
                    var gc = Vector3.Cross(n, ab + dab * t) * t;
                    float x = -Vector3.Dot(gb + gc, d[a]);
                    float y = Vector3.Dot(gb, d[b]);
                    float z = Vector3.Dot(gc, d[c]);
                    if (x * u[a] >= 0) x = 0;
                    if (y * u[b] >= 0) y = 0;
                    if (z * u[c] >= 0) z = 0;
                    float norm = x*x + y*y + z*z;
                    if (norm <= 1e-35f) continue;
                    float step = (.02f * area - margin) / norm;
                    u[a] = Mathf.MoveTowards(u[a], 0, Mathf.Abs(step * x));
                    u[b] = Mathf.MoveTowards(u[b], 0, Mathf.Abs(step * y));
                    u[c] = Mathf.MoveTowards(u[c], 0, Mathf.Abs(step * z));
                    changed = true;
                }
                if (!changed) break;
            }
        }

        // Record failed faces in scan order. A pass reads only the current
        // scale, so the neighbour updates can be applied in bounded batches
        // without changing which faces fail or the order of the reductions.
        private const int Batch = 128;

        [BurstCompile(FloatMode = FloatMode.Strict, CompileSynchronously = true)]
        private static unsafe int FindFolds(int* faces, int length, int* rep, Vector3* p, Vector3* delta,
                                            float* scale, Vector3* fit, int start, int* failed, out int count)
        {
            count = 0;
            for (int j = start; j < length; j += 3)
            {
                int a = rep[faces[j]], b = rep[faces[j + 1]], c = rep[faces[j + 2]];
                var u = delta[a];
                var v = delta[b];
                var w = delta[c];
                if (scale != null)
                {
                    u *= scale[a];
                    v *= scale[b];
                    w *= scale[c];
                }
                if (fit != null)
                {
                    u += fit[a];
                    v += fit[b];
                    w += fit[c];
                }
                if (u.Equals(v) && u.Equals(w)) continue;
                if (Safe(p[b] - p[a], p[c] - p[a], v - u, w - u)) continue;
                failed[count++] = j;
                if (count == Batch) return j + 3;
            }
            return length;
        }

        // A fitted lining has already passed the full interpolation test.
        // Test the combined path from the authored pose but back off only the
        // extra displacement. Zero correction must recover the validated fit.
        internal static unsafe float[] Limit(SurfaceGraph g, Vector3[] delta, Vector3[] fit = null)
        {
            float[] scale = null, next = null;
            // Already collapsed or inverted faces must not suppress nearby
            // motion. Keep testing the entire blend on each usable face.
            var f = g.ContactTriangles;
            int* failed = stackalloc int[Batch];
            fixed (int* faces = f, rep = g.Rep)
            fixed (Vector3* points = g.P, motion = delta, baseline = fit)
            for (int pass = 0; pass < 12; pass++)
            {
                bool bad = false;
                int cursor = 0;
                fixed (float* current = scale)
                while (cursor < f.Length)
                {
                    cursor = FindFolds(faces, f.Length, rep, points, motion, current, baseline, cursor, failed,
                                       out int count);
                    if (count == 0) break;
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
                    for (int k = 0; k < count; k++)
                    {
                        int j = failed[k];
                        int a = rep[faces[j]], b = rep[faces[j + 1]], c = rep[faces[j + 2]];
                        float bound = .6f * Mathf.Min(scale[a], Mathf.Min(scale[b], scale[c]));
                        Clamp(a, bound);
                        Clamp(b, bound);
                        Clamp(c, bound);
                    }
                }
                if (!bad)
                    break;
                (scale, next) = (next, scale);
                if (pass == 11)
                    LimitRemaining(g, delta, scale, fit);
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
        private static void LimitRemaining(SurfaceGraph g, Vector3[] delta, float[] scale, Vector3[] fit)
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
                if (fit != null)
                {
                    u += fit[a];
                    v += fit[b];
                    w += fit[c];
                }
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
