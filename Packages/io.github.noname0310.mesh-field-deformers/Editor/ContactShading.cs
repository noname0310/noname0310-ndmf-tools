using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Unity.Burst;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    // Topology is shared by the base correction and every generated frame.
    // A corner index links a vertex to one of its incident faces.
    [BurstCompile]
    internal sealed class ContactShading
    {
        private readonly int[] indices, first, next, smooth;
        private readonly bool[] affected;
        private readonly Vector3[] metric;
        private readonly int workers;
        private readonly int[] aliases, seen, queue, groups;
        private readonly float[] area;
        private readonly Vector3[] before, after;
        private readonly Vector4[] rotations, neighbors;

        internal ContactShading(Mesh mesh, Vector3[] points, Vector3[] normals) : this(mesh, points, normals, points)
        {
        }

        internal ContactShading(Mesh mesh, Vector3[] points, Vector3[] normals, Vector3[] metric)
        {
            indices = mesh.triangles;
            int n = points.Length;
            first = new int[n];
            Array.Fill(first, -1);
            next = new int[indices.Length];
            for (int i = indices.Length - 1; i >= 0; i--)
            {
                int v = indices[i];
                next[i] = first[v];
                first[v] = i;
            }
            smooth = new int[n];
            for (int i = 0; i < n; i++)
                smooth[i] = i;
            if (normals.Length == n)
                JoinSeams(SurfaceGraph.Representatives(mesh, points), normals);
            affected = new bool[n];
            before = new Vector3[n];
            after = new Vector3[n];
            rotations = new Vector4[n];
            if (metric == null)
                return;
            if (metric.Length != n)
                throw new ArgumentException("Smoothing requires one metric position per vertex.");
            this.metric = metric;
            neighbors = new Vector4[n];
            // Bound scratch storage on large meshes. Each walk may visit at
            // most n distinct vertices, and no worker accesses another's queue.
            workers = Math.Max(1, Math.Min(Math.Min(8, SurfaceWork.Count(n)), 524288 / Math.Max(1, n)));
            seen = new int[workers * n];
            groups = new int[n];
            queue = new int[workers * n];
            area = new float[n];
            aliases = new int[n];
            Array.Fill(aliases, -1);
            for (int i = 0; i < n; i++)
                if (smooth[i] != i)
                {
                    aliases[i] = aliases[smooth[i]];
                    aliases[smooth[i]] = i;
                }
        }

        // Two corners at the same position can belong to unrelated islands.
        // Only smooth, oppositely oriented sides of a manifold edge share rotation.
        private void JoinSeams(int[] weld, Vector3[] normals)
        {
            var seam = new bool[weld.Length];
            bool any = false;
            for (int i = 0; i < weld.Length; i++)
                if (weld[i] != i)
                    any = seam[weld[i]] = true;
            if (!any)
                return;
            var pairs = new Dictionary<long, (int first, int second)>(SurfaceGraph.EdgeHash.Instance);
            int End(int i) => indices[i % 3 == 2 ? i - 2 : i + 1];
            for (int i = 0; i < indices.Length; i++)
            {
                int a = weld[indices[i]], b = weld[End(i)];
                if (a == b || (!seam[a] && !seam[b]))
                    continue;
                long key = SurfaceGraph.Key(a, b);
                if (!pairs.TryGetValue(key, out var pair))
                    pairs.Add(key, (i, -1));
                else
                    pairs[key] = (pair.first, pair.second == -1 ? i : -2);
            }
            int Root(int i)
            {
                while (i != smooth[i])
                    i = smooth[i] = smooth[smooth[i]];
                return i;
            }
            void Join(int a, int b)
            {
                if (a == b || Vector3.Dot(normals[a], normals[b]) < .9998f)
                    return;
                a = Root(a);
                b = Root(b);
                if (Vector3.Dot(normals[a], normals[b]) >= .9998f)
                    smooth[Math.Max(a, b)] = Math.Min(a, b);
            }
            foreach (var pair in pairs.Values)
            {
                if (pair.second < 0)
                    continue;
                int a = indices[pair.first], b = End(pair.first);
                int c = indices[pair.second], d = End(pair.second);
                if (weld[a] != weld[d] || weld[b] != weld[c])
                    continue;
                Join(a, d);
                Join(b, c);
            }
            for (int i = 0; i < smooth.Length; i++)
                smooth[i] = Root(i);
        }


        internal unsafe void Rotate(Vector3[] points, Vector3[] delta, Vector3[] normals, Vector4[] tangents, Vector3[] dn,
                                    Vector3[] dt, float smoothing = 0)
        {
            int count = smooth.Length;
            if (points.Length != count || delta.Length != count || dn.Length < normals.Length ||
                dt.Length < tangents.Length)
                throw new ArgumentException("The contact shading inputs do not match the mesh.");
            Array.Clear(affected, 0, count);
            fixed (int* corners = indices, begin = first, link = next, groups = smooth)
            fixed (int* chain = aliases, mark = seen, pending = queue, root = this.groups)
            fixed (float* mass = area)
            fixed (Vector3* rest = metric)
            fixed (bool* active = affected)
            fixed (Vector3* a = before, b = after, p = points, d = delta, n = normals, changeN = dn, changeT = dt)
            fixed (Vector4* q = rotations, sum = neighbors, t = tangents)
            {
                var work = new Patch {
                    indices = corners, first = begin, next = link, smooth = groups, affected = active,
                    before = a, after = b, points = p, delta = d, rotations = q, neighbors = sum,
                    normals = n, tangents = t, dn = changeN, dt = changeT,
                    aliases = chain, seen = mark, queue = pending, area = mass, metric = rest, groups = root,
                    count = count, normalCount = normals.Length, tangentCount = tangents.Length
                };
                bool filter = metric != null && smoothing > 0;
                Begin(ref work, filter ? 1 : 0);
                if (filter)
                {
                    Array.Clear(seen, 0, seen.Length);
                    if (workers == 1)
                        Filter(ref work, smoothing, 0, count);
                    else
                        FilterParallel(work, smoothing);
                }
                Finish(ref work, filter ? 1 : 0);
            }
        }

        private unsafe void FilterParallel(Patch source, float radius)
        {
            // Finish all reads of the original rotations before committing any
            // weighted average. A range has a private scratch slice and disjoint
            // destination vertices. The caller keeps all arrays pinned until join.
            Parallel.For(0, workers, index =>
            {
                var patch = source;
                patch.seen += index * patch.count;
                patch.queue += index * patch.count;
                Filter(ref patch, radius, index * patch.count / workers, (index + 1) * patch.count / workers);
            });
        }

        [BurstCompile(FloatMode = FloatMode.Strict, CompileSynchronously = true)]
        private static void Begin(ref Patch patch, int filter)
        {
            patch.Mark();
            patch.Accumulate();
            if (filter != 0)
                patch.Measure();
        }

        [BurstCompile(FloatMode = FloatMode.Strict, CompileSynchronously = true)]
        private static void Filter(ref Patch patch, float radius, int start, int end) =>
            patch.Smooth(radius, start, end);

        [BurstCompile(FloatMode = FloatMode.Strict, CompileSynchronously = true)]
        private static void Finish(ref Patch patch, int filter)
        {
            if (filter != 0)
                patch.Commit();
            patch.Apply();
        }

        private unsafe struct Patch
        {
            internal int* indices, first, next, smooth;
            internal bool* affected;
            internal int* aliases, seen, queue, groups;
            internal Vector3* metric;
            internal float* area;
            internal Vector3* before, after, points, delta, normals, dn, dt;
            internal Vector4* rotations, neighbors, tangents;
            internal int count, normalCount, tangentCount;

            internal void Mark()
            {
                // Do not propagate the correction through an unchanged triangle.
                for (int i = 0; i < count; i++)
                {
                    if (delta[i].Equals(Vector3.zero))
                        continue;
                    for (int corner = first[i]; corner >= 0; corner = next[corner])
                    {
                        int f = corner - corner % 3;
                        int a = indices[f], b = indices[f + 1], c = indices[f + 2];
                        if (delta[a].Equals(delta[b]) && delta[a].Equals(delta[c]))
                            continue;
                        affected[smooth[a]] = affected[smooth[b]] = affected[smooth[c]] = true;
                    }
                }
                for (int i = 0; i < count; i++)
                    if (affected[smooth[i]])
                    {
                        before[i] = after[i] = Vector3.zero;
                        rotations[i] = new Vector4(0, 0, 0, 1);
                    }
            }

            private int Group(int i)
            {
                int g = smooth[i];
                return g != i && delta[i].Equals(delta[g]) &&
                       (points[i] - points[g]).sqrMagnitude <= 1e-12f ? g : i;
            }

            // Corner angles stay comparable across refinement levels. A small
            // face can be below Unity's default vector normalization threshold.
            private static Vector3 Weighted(Vector3 u, Vector3 v)
            {
                var cross = Vector3.Cross(u, v);
                float len = Mathf.Sqrt(cross.sqrMagnitude);
                return len > 1e-12f ? cross * (Mathf.Atan2(len, Vector3.Dot(u, v)) / len) : default;
            }

            internal void Accumulate()
            {
                // Unchanged incident faces still contribute at the boundary.
                for (int i = 0; i < count; i++)
                {
                    if (!affected[smooth[i]])
                        continue;
                    int group = Group(i);
                    for (int corner = first[i]; corner >= 0; corner = next[corner])
                    {
                        int f = corner - corner % 3;
                        int b = indices[f + (corner + 1) % 3], c = indices[f + (corner + 2) % 3];
                        var u = points[b] - points[i];
                        var v = points[c] - points[i];
                        before[group] += Weighted(u, v);
                        after[group] += Weighted(u + (delta[b] - delta[i]), v + (delta[c] - delta[i]));
                    }
                }
                for (int i = 0; i < count; i++)
                {
                    if (!affected[smooth[i]] || Group(i) != i)
                        continue;
                    var a = before[i];
                    var b = after[i];
                    if (a.Equals(b) || a.sqrMagnitude < 1e-20f || b.sqrMagnitude < 1e-20f)
                        continue;
                    a /= Mathf.Sqrt(a.sqrMagnitude);
                    b /= Mathf.Sqrt(b.sqrMagnitude);
                    var cross = Vector3.Cross(a, b);
                    float w = 1 + Mathf.Clamp(Vector3.Dot(a, b), -1, 1);
                    if (w < 1e-6f)
                    {
                        cross = Vector3.Cross(a, Mathf.Abs(a.x) < .9f ? Vector3.right : Vector3.up);
                        w = 0;
                    }
                    rotations[i] = new Vector4(cross.x, cross.y, cross.z, w).normalized;
                }
            }

            // Work in the physical metric of the fitted body. Counting one-ring
            // steps alone gives a smaller smoothing radius on the dense side of a
            // transition. Integrate the change in orientation against surface area
            // so splitting a patch does not give it more weight.
            internal void Measure()
            {
                for (int i = 0; i < count; i++)
                {
                    area[i] = 0;
                    groups[i] = Group(i);
                }
                for (int i = 0; i < count; i++)
                {
                    float sum = 0;
                    for (int corner = first[i]; corner >= 0; corner = next[corner])
                    {
                        int f = corner - corner % 3;
                        int a = indices[f + (corner + 1) % 3], b = indices[f + (corner + 2) % 3];
                        sum += Vector3.Cross(metric[a] - metric[i], metric[b] - metric[i]).magnitude;
                    }
                    area[groups[i]] += sum;
                }
            }

            internal void Smooth(float radius, int start, int end)
            {
                float inv = 1 / Mathf.Max(1e-14f, radius * radius);
                for (int i = start; i < end; i++)
                {
                    if (!affected[smooth[i]] || groups[i] != i)
                        continue;
                    int head = 0, tail = 1;
                    queue[0] = i;
                    seen[i] = i + 1;
                    var acc = Vector4.zero;
                    float total = 0;
                    // Stay on this sheet. Bound work on pathological, extremely
                    // dense inputs and finish each admitted ring symmetrically.
                    int ring = tail;
                    while (head < tail)
                    {
                        int j = queue[head++];
                        if (head > ring)
                            ring = tail;
                        bool moves = affected[smooth[j]];
                        var q = moves ? rotations[j] : new Vector4(0, 0, 0, 1);
                        float d2 = (metric[j] - metric[i]).sqrMagnitude * inv;
                        if (d2 > 6.25f || Vector4.Dot(rotations[i], q) < .88f ||
                            (normalCount == count && Vector3.Dot(normals[i], normals[j]) < .65f))
                            continue;
                        float w = Mathf.Exp(-.5f * d2) * Mathf.Min(3, area[j] * inv);
                        acc += q * w;
                        total += w;
                        if (!moves || ring > 96)
                            continue;
                        for (int v = j; v >= 0; v = aliases[v])
                        {
                            if (groups[v] != j)
                                continue;
                            for (int corner = first[v]; corner >= 0; corner = next[corner])
                            {
                                int f = corner - corner % 3;
                                for (int k = 1; k <= 2; k++)
                                {
                                    int peer = groups[indices[f + (corner + k) % 3]];
                                    if (seen[peer] == i + 1)
                                        continue;
                                    seen[peer] = i + 1;
                                    queue[tail++] = peer;
                                }
                            }
                        }
                    }
                    neighbors[i] = total > 1e-10f ? (acc / total).normalized : rotations[i];
                }
            }

            internal void Commit()
            {
                for (int i = 0; i < count; i++)
                    if (affected[smooth[i]] && groups[i] == i)
                        rotations[i] = neighbors[i];
            }

            internal void Apply()
            {
                for (int i = 0; i < count; i++)
                {
                    if (!affected[smooth[i]])
                        continue;
                    var q = rotations[Group(i)];
                    if (q.x == 0 && q.y == 0 && q.z == 0)
                        continue;
                    var rot = new Quaternion(q.x, q.y, q.z, q.w);
                    if (i < normalCount)
                        dn[i] = rot * normals[i] - normals[i];
                    if (i < tangentCount)
                        dt[i] = rot * (Vector3)tangents[i] - (Vector3)tangents[i];
                }
            }
        }
    }
}
