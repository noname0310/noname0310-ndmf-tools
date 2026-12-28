using System;
using Unity.Burst;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    /// <summary>
    /// Extends the body's interpolated surface normals to nearby space by closest-triangle lookup.
    /// A BVH keeps this practical for dense body and clothing meshes. Positions/normals are world-space.
    /// </summary>
    [BurstCompile]
    internal sealed partial class SurfaceNormalField
    {
        private readonly Vector3[] positions;
        private readonly Vector3[] normals;
        private readonly Triangle[] triangles;
        private readonly Node[] nodes;
        private readonly int nodeCount;
        private readonly object traversal;

        internal bool SameTraversal(SurfaceNormalField other) => other != null && traversal == other.traversal;

        // A refit retains the original partition, which can differ for identical
        // positions reached from different poses. Row order matters to the solve.
        internal void AppendTraversal(ref Hash128 hash)
        {
            hash.Append(triangles.Length);
            hash.Append(triangles);
        }

        // Bounds.SqrDistance invokes native code. Keep the traversal entirely in managed
        // memory so the same immutable tree can serve parallel closest-point queries.
        internal readonly struct Box
        {
            internal readonly Vector3 Min, Max;

            internal Box(Vector3 min, Vector3 max)
            {
                Min = min;
                Max = max;
            }

            internal Box(Vector3 a, Vector3 b, Vector3 c)
                : this(Vector3.Min(a, Vector3.Min(b, c)), Vector3.Max(a, Vector3.Max(b, c)))
            {
            }

            internal Box Union(in Box other) => new Box(Vector3.Min(Min, other.Min), Vector3.Max(Max, other.Max));
            internal bool Intersects(in Box other) => Min.x <= other.Max.x && Max.x >= other.Min.x
                                                      && Min.y <= other.Max.y && Max.y >= other.Min.y
                                                      && Min.z <= other.Max.z && Max.z >= other.Min.z;

            internal float DistanceSq(in Vector3 p)
            {
                float a = p.x < Min.x ? Min.x - p.x : p.x > Max.x ? p.x - Max.x : 0;
                float b = p.y < Min.y ? Min.y - p.y : p.y > Max.y ? p.y - Max.y : 0;
                float c = p.z < Min.z ? Min.z - p.z : p.z > Max.z ? p.z - Max.z : 0;
                return a * a + b * b + c * c;
            }
        }

        internal struct Triangle
        {
            internal int A, B, C, Id;
            internal Box Bounds;
            internal Vector3 Center;
        }

        internal struct Node
        {
            internal Box Bounds;
            internal int Start, Count, Left, Right, End;
        }

        // A mesh cutter can keep a slot alive with a degenerate triangle. Check the posed
        // surface, since a BlendShape may expose a surface again on a later sample.
        internal static bool HasSurface(Vector3[] positions, int[] indices)
        {
            for (int i = 0; i + 2 < indices.Length; i += 3)
            {
                var a = positions[indices[i]];
                var cross = Vector3.Cross(positions[indices[i + 1]] - a, positions[indices[i + 2]] - a);
                if (Finite(cross) && cross.sqrMagnitude >= 1e-20f)
                    return true;
            }
            return false;
        }

        internal unsafe SurfaceNormalField(Vector3[] positions, Vector3[] normals, int[] indices)
        {
            traversal = new object();
            this.positions = positions;
            this.normals = normals;
            var valid = new Triangle[indices.Length / 3];
            int count = 0;
            for (int i = 0; i + 2 < indices.Length; i += 3)
            {
                int a = indices[i], b = indices[i + 1], c = indices[i + 2];
                var cross = Vector3.Cross(positions[b] - positions[a], positions[c] - positions[a]);
                if (!Finite(cross) || cross.sqrMagnitude < 1e-20f)
                    continue;
                var bounds = new Box(positions[a], positions[b], positions[c]);
                valid[count++] =
                    new Triangle { A = a,           B = b,
                                   C = c,           Id = i / 3,
                                   Bounds = bounds, Center = (positions[a] + positions[b] + positions[c]) / 3f };
            }

            if (count == 0)
                throw new InvalidOperationException("Normal Field Offset: the target body has no usable triangles.");
            if (count != valid.Length)
                Array.Resize(ref valid, count);
            triangles = valid;
            // A split produces two children of at least four faces each. A full
            // binary tree has fewer than twice as many nodes as leaves.
            nodes = new Node[Math.Max(1, count / 2)];
            fixed (Triangle* faces = triangles)
            fixed (Node* tree = nodes)
                nodeCount = Build(faces, tree, count);
        }

        private unsafe SurfaceNormalField(SurfaceNormalField previous, Vector3[] positions, Vector3[] normals)
        {
            traversal = previous.traversal;
            this.positions = positions;
            this.normals = normals;
            triangles = (Triangle[])previous.triangles.Clone();
            nodeCount = previous.nodeCount;
            nodes = new Node[nodeCount];
            Array.Copy(previous.nodes, nodes, nodeCount);
            fixed (Triangle* faces = triangles)
            fixed (Vector3* points = positions)
            fixed (Node* tree = nodes)
                RefitBounds(faces, triangles.Length, tree, nodeCount, points);
        }

        [BurstCompile(FloatMode = FloatMode.Strict, CompileSynchronously = true)]
        private static unsafe void RefitBounds(Triangle* triangles, int count, Node* nodes, int nodeCount, Vector3* positions)
        {
            for (int i = 0; i < count; i++)
            {
                var t = triangles[i];
                triangles[i].Bounds = new Box(positions[t.A], positions[t.B], positions[t.C]);
            }
            for (int i = nodeCount - 1; i >= 0; i--)
            {
                var n = nodes[i];
                if (n.Count == 0)
                {
                    n.Bounds = nodes[n.Left].Bounds;
                    n.Bounds = n.Bounds.Union(nodes[n.Right].Bounds);
                }
                else
                {
                    n.Bounds = triangles[n.Start].Bounds;
                    for (int j = n.Start + 1; j < n.Start + n.Count; j++)
                        n.Bounds = n.Bounds.Union(triangles[j].Bounds);
                }
                nodes[i] = n;
            }
        }

        // Use only for a sequence of samples with the same index buffer.
        internal unsafe SurfaceNormalField Refit(Vector3[] p, Vector3[] n, int[] indices)
        {
            if (triangles.Length != indices.Length / 3 || positions.Length != p.Length)
                return new SurfaceNormalField(p, n, indices);
            fixed (Triangle* faces = triangles)
            fixed (Vector3* points = p)
            fixed (int* source = indices)
                if (!CanRefit(faces, triangles.Length, points, source))
                    return new SurfaceNormalField(p, n, indices);
            return new SurfaceNormalField(this, p, n);
        }

        [BurstCompile(FloatMode = FloatMode.Strict, CompileSynchronously = true)]
        private static unsafe bool CanRefit(Triangle* faces, int count, Vector3* p, int* indices)
        {
            for (int i = 0; i < count; i++)
            {
                var face = faces[i];
                // Triangle IDs still refer to the source before collapsed
                // faces were filtered. A replacement index buffer may be shorter.
                if ((uint)face.Id >= (uint)count)
                    return false;
                int f = face.Id * 3;
                if (indices[f] != face.A || indices[f + 1] != face.B || indices[f + 2] != face.C ||
                    !(Vector3.Cross(p[face.B] - p[face.A], p[face.C] - p[face.A]).sqrMagnitude >= 1e-20f))
                    return false;
            }
            return true;
        }

        internal bool Sample(Vector3 point, float maxDistance, out Vector3 normal, out float distance)
        {
            return Closest(point, maxDistance, out _, out _, out normal, out distance);
        }

        // The query is borrowed synchronously, including all parallel readers.
        // End skips a complete subtree without recursion or a per-face stack.
        internal unsafe void WithQuery(Action<Query> read)
        {
            fixed (Node* tree = nodes)
            fixed (Triangle* faces = triangles)
                read(new Query(tree, faces, nodeCount));
        }

        internal readonly unsafe struct Query
        {
            private readonly Node* nodes;
            private readonly Triangle* triangles;
            private readonly int count;

            internal Query(Node* tree, Triangle* faces, int size)
            {
                nodes = tree;
                triangles = faces;
                count = size;
            }

            internal Box Extent => nodes[0].Bounds;
            internal bool Next(in Box box, ref int node, ref int face, ref int end, out int id)
            {
                while (true)
                {
                    while (face < end)
                    {
                        ref readonly var item = ref triangles[face++];
                        if (item.Bounds.Intersects(box))
                        {
                            id = item.Id;
                            return true;
                        }
                    }
                    if (node == count)
                    {
                        id = -1;
                        return false;
                    }
                    ref readonly var n = ref nodes[node];
                    if (!n.Bounds.Intersects(box))
                    {
                        node = n.End;
                        continue;
                    }
                    node++;
                    face = n.Start;
                    end = face + n.Count;
                }
            }
        }

        internal bool Closest(Vector3 point, float maxDistance, out int triangle, out Vector3 barycentric,
                              out Vector3 normal, out float distance)
        {
            triangle = -1;
            float bestDistanceSq = maxDistance > 0 ? maxDistance * maxDistance : float.PositiveInfinity;
            int best = -1;
            barycentric = Vector3.zero;
            Search(0, point, ref bestDistanceSq, ref best, ref barycentric);
            normal = Vector3.zero;
            distance = Mathf.Sqrt(bestDistanceSq);
            if (best < 0)
                return false;

            var t = triangles[best];
            triangle = t.Id;
            normal = normals[t.A] * barycentric.x + normals[t.B] * barycentric.y + normals[t.C] * barycentric.z;
            if (!Finite(normal) || normal.sqrMagnitude < 1e-12f)
                normal = Vector3.Cross(positions[t.B] - positions[t.A], positions[t.C] - positions[t.A]);
            normal.Normalize();
            return normal.sqrMagnitude > 0;
        }

        [BurstCompile(FloatMode = FloatMode.Strict, CompileSynchronously = true)]
        private static unsafe int Build(Triangle* faces, Node* tree, int count)
        {
            var builder = new Builder { triangles = faces, nodes = tree };
            builder.BuildNode(0, count);
            return builder.used;
        }

        private unsafe struct Builder
        {
            internal Node* nodes;
            internal Triangle* triangles;
            internal int used;

            private static float Center(in Triangle t, int axis) => axis == 0   ? t.Center.x
                                                                    : axis == 1 ? t.Center.y
                                                                                : t.Center.z;

            private static int Compare(in Triangle a, in Triangle b, int axis)
            {
                float x = Center(a, axis), y = Center(b, axis);
                return x < y ? -1 : x > y ? 1 : a.Id - b.Id;
            }

            private void Sort(int start, int count, int axis)
            {
                // Tiny ranges or the pathologically unbalanced partition fallback.
                for (int gap = count / 2; gap > 0; gap /= 2)
                    for (int i = start + gap; i < start + count; i++)
                    {
                        var item = triangles[i];
                        int j = i;
                        while (j >= start + gap && Compare(triangles[j - gap], item, axis) > 0)
                        {
                            triangles[j] = triangles[j - gap];
                            j -= gap;
                        }
                        triangles[j] = item;
                    }
            }

            // A median split needs an order statistic, not a full sort at every level.
            // Sort each terminal range on the parent axis so the contact solver visits
            // faces in the same order as a fully sorted tree.
            private void Partition(int start, int count, int axis)
            {
                int mid = start + count / 2, lo = start, hi = start + count - 1;
                for (int attempts = 0; lo < hi; attempts++)
                {
                    if (hi - lo < 16 || attempts > 32)
                    {
                        Sort(lo, hi - lo + 1, axis);
                        if (lo == start && hi == start + count - 1)
                            return;
                        break;
                    }
                    int l = lo, r = hi;
                    var pivot = triangles[lo + (hi - lo) / 2];
                    while (l <= r)
                    {
                        while (Compare(triangles[l], pivot, axis) < 0)
                            l++;
                        while (Compare(triangles[r], pivot, axis) > 0)
                            r--;
                        if (l > r)
                            break;
                        var swap = triangles[l];
                        triangles[l++] = triangles[r];
                        triangles[r--] = swap;
                    }
                    if (mid <= r)
                        hi = r;
                    else if (mid >= l)
                        lo = l;
                    else
                        break;
                }
                if (mid - start <= 8)
                    Sort(start, mid - start, axis);
                if (start + count - mid <= 8)
                    Sort(mid, start + count - mid, axis);
            }

            internal int BuildNode(int start, int count)
            {
                var bounds = triangles[start].Bounds;
                var min = triangles[start].Center;
                var max = min;
                for (int i = start + 1; i < start + count; i++)
                {
                    if (count <= 8)
                        bounds = bounds.Union(triangles[i].Bounds);
                    min = Vector3.Min(min, triangles[i].Center);
                    max = Vector3.Max(max, triangles[i].Center);
                }
                int index = used++;
                if (count <= 8)
                {
                    nodes[index] = new Node { Bounds = bounds, Start = start, Count = count, End = used };
                    return index;
                }

                var size = max - min;
                int axis = size.x >= size.y && size.x >= size.z ? 0 : size.y >= size.z ? 1 : 2;
                Partition(start, count, axis);
                int half = count / 2;
                int left = BuildNode(start, half);
                int right = BuildNode(start + half, count - half);
                nodes[index] = new Node { Bounds = nodes[left].Bounds.Union(nodes[right].Bounds), Left = left,
                                          Right = right, End = used };
                return index;
            }
        }

        private void Search(int index, Vector3 point, ref float bestDistanceSq, ref int best, ref Vector3 barycentric)
        {
            var node = nodes[index];
            if (node.Bounds.DistanceSq(point) > bestDistanceSq)
                return;
            if (node.Count == 0)
            {
                int first = node.Left, second = node.Right;
                if (nodes[second].Bounds.DistanceSq(point) < nodes[first].Bounds.DistanceSq(point))
                {
                    first = node.Right;
                    second = node.Left;
                }
                Search(first, point, ref bestDistanceSq, ref best, ref barycentric);
                Search(second, point, ref bestDistanceSq, ref best, ref barycentric);
                return;
            }

            for (int i = node.Start; i < node.Start + node.Count; i++)
            {
                var t = triangles[i];
                var bary = ClosestBarycentric(point, positions[t.A], positions[t.B], positions[t.C]);
                var closest = positions[t.A] * bary.x + positions[t.B] * bary.y + positions[t.C] * bary.z;
                float d = (point - closest).sqrMagnitude;
                if (d > bestDistanceSq || (d == bestDistanceSq && best >= 0 && t.Id > triangles[best].Id))
                    continue;
                bestDistanceSq = d;
                best = i;
                barycentric = bary;
            }
        }

        // Closest point regions of a triangle; returns weights for normal interpolation too.
        internal static Vector3 ClosestBarycentric(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
        {
            var ab = b - a;
            var ac = c - a;
            var ap = p - a;
            float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
            if (d1 <= 0 && d2 <= 0)
                return new Vector3(1, 0, 0);

            var bp = p - b;
            float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
            if (d3 >= 0 && d4 <= d3)
                return new Vector3(0, 1, 0);
            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0 && d1 >= 0 && d3 <= 0)
            {
                float v = d1 / (d1 - d3);
                return new Vector3(1 - v, v, 0);
            }

            var cp = p - c;
            float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
            if (d6 >= 0 && d5 <= d6)
                return new Vector3(0, 0, 1);
            float vb = d5 * d2 - d1 * d6;
            if (vb <= 0 && d2 >= 0 && d6 <= 0)
            {
                float w = d2 / (d2 - d6);
                return new Vector3(1 - w, 0, w);
            }
            float va = d3 * d6 - d5 * d4;
            if (va <= 0 && d4 - d3 >= 0 && d5 - d6 >= 0)
            {
                float w = (d4 - d3) / ((d4 - d3) + (d5 - d6));
                return new Vector3(0, 1 - w, w);
            }
            float denominator = 1f / (va + vb + vc);
            float insideV = vb * denominator, insideW = vc * denominator;
            return new Vector3(1 - insideV - insideW, insideV, insideW);
        }

        internal static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        internal static bool Finite(Vector3 value) => Finite(value.x) && Finite(value.y) && Finite(value.z);
    }
}
