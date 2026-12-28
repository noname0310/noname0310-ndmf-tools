using System;
using Unity.Burst;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    internal sealed partial class SurfaceNormalField
    {
        // These flags belong to a single posed BVH, never to its reusable partition.
        private volatile byte[] folds;
        private readonly object foldLock = new object();

        internal bool HasFolds
        {
            get
            {
                if (folds == null) PrepareFolds();
                return folds.Length != 0;
            }
        }

        internal bool NearFold(int face)
        {
            if (folds == null) PrepareFolds();
            return (uint)face < (uint)folds.Length && folds[face] != 0;
        }

        private unsafe void PrepareFolds()
        {
            lock (foldLock)
            {
                if (folds != null) return;
                int last = 0;
                foreach (var t in triangles) last = Math.Max(last, t.Id);
                var flags = new byte[last + 1];
                fixed (Triangle* faces = triangles)
                fixed (Node* tree = nodes)
                fixed (Vector3* p = positions)
                fixed (byte* zone = flags)
                    folds = MarkFolds(faces, triangles.Length, tree, nodeCount, p, zone) ? flags : Array.Empty<byte>();
            }
        }

        // Strict transverse intersections only. Adjacent faces, disconnected UV
        // copies of a boundary and coincident flat sheets are not evidence of a fold.
        [BurstCompile(FloatMode = FloatMode.Strict, CompileSynchronously = true)]
        private static unsafe bool MarkFolds(Triangle* faces, int count, Node* tree, int size, Vector3* p, byte* zone)
        {
            bool found = false;
            // Leaves and faces share depth-first order. All pairs before
            // the current leaf were visited from their earlier endpoint.
            int leaf = 0;
            for (int i = 0; i < count; i++)
            {
                ref readonly var a = ref faces[i];
                while (tree[leaf].Count == 0 || i >= tree[leaf].Start + tree[leaf].Count) leaf++;
                for (int k = leaf; k < size;)
                {
                    ref readonly var node = ref tree[k];
                    if (!node.Bounds.Intersects(a.Bounds)) { k = node.End; continue; }
                    k++;
                    for (int j = Math.Max(i + 1, node.Start); j < node.Start + node.Count; j++)
                    {
                        ref readonly var b = ref faces[j];
                        if (!a.Bounds.Intersects(b.Bounds) ||
                            a.A == b.A || a.A == b.B || a.A == b.C ||
                            a.B == b.A || a.B == b.B || a.B == b.C ||
                            a.C == b.A || a.C == b.B || a.C == b.C)
                            continue;
                        if (Cuts(p, a, b) || Cuts(p, b, a))
                        {
                            zone[a.Id] = zone[b.Id] = 2;
                            found = true;
                        }
                    }
                }
            }
            if (!found) return false;
            // Also visit the interior of the overlapping patch. Only this
            // neighbourhood pays for directional inside/outside queries.
            var halo = new Vector3(.015f, .015f, .015f);
            var query = new Query(tree, faces, size);
            for (int i = 0; i < count; i++)
            {
                ref readonly var t = ref faces[i];
                if (zone[t.Id] != 2) continue;
                var box = new Box(t.Bounds.Min - halo, t.Bounds.Max + halo);
                int k = 0, first = 0, end = 0;
                while (query.Next(box, ref k, ref first, ref end, out int hit))
                    if (zone[hit] == 0) zone[hit] = 1;
            }
            return true;
        }

        private static unsafe bool Cuts(Vector3* p, in Triangle a, in Triangle b)
        {
            Vector3 q = p[b.A], e = p[b.B] - q, f = p[b.C] - q;
            var n = Vector3.Cross(e, f);
            Vector3 x = p[a.A] - q, y = p[a.B] - q, z = p[a.C] - q;
            float ax = Vector3.Dot(n,x), ay = Vector3.Dot(n,y), az = Vector3.Dot(n,z);
            if (Mathf.Min(ax, Mathf.Min(ay,az)) >= 0 || Mathf.Max(ax, Mathf.Max(ay,az)) <= 0)
                return false;
            float area = n.sqrMagnitude;
            return Crosses(x,y,ax,ay,e,f,n,area) || Crosses(y,z,ay,az,e,f,n,area) || Crosses(z,x,az,ax,e,f,n,area);
        }

        private static bool Crosses(Vector3 x, Vector3 y, float a, float b, Vector3 e, Vector3 f, Vector3 n, float area)
        {
            if ((a >= 0 && b >= 0) || (a <= 0 && b <= 0)) return false;
            float t = a / (a - b);
            if (t <= .0001f || t >= .9999f) return false;
            var hit = x + (y - x) * t;
            float u = Vector3.Dot(n, Vector3.Cross(hit, f));
            float v = Vector3.Dot(n, Vector3.Cross(e, hit));
            return u > 1e-5f * area && v > 1e-5f * area && u + v < .99999f * area;
        }

        // Only sample triangles close to a real crossing. The candidate list
        // lives for one pose and visibility mask; containment is tested again
        // after every correction on the current positions.
        internal unsafe int[] FoldSamples(GarmentFit cover, float radius)
        {
            if (!HasFolds) return Array.Empty<int>();
            var field = cover.Field;
            var marked = new byte[cover.Fitted.Length];
            int count;
            fixed (byte* zone = folds, selected = marked)
            fixed (Triangle* body = triangles, cloth = field.triangles)
            fixed (Node* tree = field.nodes)
            fixed (int* indices = cover.Faces)
            fixed (Vector3* points = cover.Fitted)
                count = SelectFoldSamples(body, triangles.Length, zone, radius, tree, cloth, field.nodeCount,
                                          indices, points, selected);
            if (count == 0) return Array.Empty<int>();
            // Preserve source vertex order even when a vertex has many overlapping faces.
            var ids = new int[count];
            for (int i = 0, j = 0; i < marked.Length; i++)
                if (marked[i] != 0) ids[j++] = i;
            return ids;
        }

        [BurstCompile(FloatMode = FloatMode.Strict, CompileSynchronously = true)]
        private static unsafe int SelectFoldSamples(Triangle* body, int size, byte* zone, float radius,
                                                    Node* tree, Triangle* cloth, int nodes, int* indices,
                                                    Vector3* points, byte* selected)
        {
            var pad = new Vector3(radius, radius, radius);
            var query = new Query(tree, cloth, nodes);
            int count = 0;
            for (int t = 0; t < size; t++)
            {
                ref readonly var face = ref body[t];
                if (zone[face.Id] != 2) continue;
                var box = new Box(face.Bounds.Min - pad, face.Bounds.Max + pad);
                int node = 0, index = 0, end = 0;
                while (query.Next(box, ref node, ref index, ref end, out int f))
                    for (int i = 3 * f; i < 3 * f + 3; i++)
                    {
                        int v = indices[i];
                        if (selected[v] != 0 || box.DistanceSq(points[v]) != 0) continue;
                        selected[v] = 1;
                        count++;
                    }
            }
            return count;
        }

        // Mutable bounds belong only to this private working copy. The posed
        // source tree and its fold labels may be read by other masks.
        internal sealed class FoldProbe
        {
            private readonly SurfaceNormalField source;
            private readonly int[] indices;
            private readonly Triangle[] faces;
            private readonly Node[] tree;
            private SurfaceNormalField replacement;
            private int[] ranges;
            private Vector3[] points;

            internal FoldProbe(SurfaceNormalField source, int[] indices)
            {
                this.source = source;
                this.indices = indices;
                faces = (Triangle[])source.triangles.Clone();
                tree = (Node[])source.nodes.Clone();
            }

            internal unsafe void Refit(Vector3[] next)
            {
                points = next;
                fixed (Triangle* triangles = faces)
                fixed (Node* nodes = tree)
                fixed (Vector3* p = next)
                fixed (int* ids = indices)
                {
                    if (faces.Length == indices.Length / 3 && CanRefit(triangles, faces.Length, p, ids))
                    {
                        RefitBounds(triangles, faces.Length, nodes, source.nodeCount, p);
                        replacement = null;
                    }
                    else
                        replacement = new SurfaceNormalField(next, source.normals, indices);
                }
            }

            internal unsafe int Sample(int[] vertices, Vector3[] garment, float reach, InteriorSample[] hits)
            {
                if (vertices.Length == 0 || !source.HasFolds) return 0;
                int count = SurfaceWork.Count(vertices.Length);
                if (count == 1) return Collect(vertices, garment, reach, hits, 0, vertices.Length);

                // A range emits at most one hit per vertex. Write into its own
                // slice, then compact in source order so the strongest load wins
                // ties exactly as it does for the single-threaded path.
                if (ranges == null || ranges.Length < count) ranges = new int[count];
                SurfaceWork.For(vertices.Length, (i, start, end) =>
                    ranges[i] = Collect(vertices, garment, reach, hits, start, end));
                int used = ranges[0];
                for (int i = 1; i < count; i++)
                {
                    int start = (int)((long)vertices.Length * i / count);
                    if (ranges[i] > 0 && start != used)
                        Array.Copy(hits, start, hits, used, ranges[i]);
                    used += ranges[i];
                }
                return used;
            }

            private unsafe int Collect(int[] vertices, Vector3[] garment, float reach, InteriorSample[] hits,
                                       int start, int end)
            {
                fixed (byte* labels = source.folds)
                fixed (Triangle* triangles = replacement?.triangles ?? faces)
                fixed (Node* nodes = replacement?.nodes ?? tree)
                fixed (Vector3* p = points, n = source.normals, targets = garment)
                fixed (int* samples = vertices)
                fixed (InteriorSample* output = hits)
                    return CollectInterior(triangles, nodes, replacement?.nodeCount ?? source.nodeCount, p, n,
                                           labels, source.folds.Length, samples + start, end - start, targets, reach, output + start);
            }
        }

        internal struct InteriorSample
        {
            internal int Vertex, Face;
            internal float Distance;
            internal Vector3 Bary;
        }

        // Scan one garment in a single native call. Each iteration uses the
        // refitted tree but the original fold labels. Tree traversal order is
        // immaterial because equal distances prefer the lower source face ID.
        [BurstCompile(FloatMode = FloatMode.Strict, CompileSynchronously = true)]
        private static unsafe int CollectInterior(Triangle* faces, Node* tree, int size, Vector3* points,
                                                  Vector3* normals, byte* labels, int labelCount, int* vertices,
                                                  int count, Vector3* garment, float reach, InteriorSample* hits)
        {
            int found = 0;
            for (int s = 0; s < count; s++)
            {
                int v = vertices[s], best = -1;
                var p = garment[v];
                float d2 = reach * reach;
                Vector3 bary = default;
                for (int k = 0; k < size;)
                {
                    ref readonly var node = ref tree[k];
                    if (node.Bounds.DistanceSq(p) > d2) { k = node.End; continue; }
                    k++;
                    for (int i = node.Start; i < node.Start + node.Count; i++)
                    {
                        ref readonly var t = ref faces[i];
                        var a = points[t.A];
                        var b = points[t.B];
                        var c = points[t.C];
                        var w = ClosestBarycentric(p, a, b, c);
                        float d = (p - (a * w.x + b * w.y + c * w.z)).sqrMagnitude;
                        if (d > d2 || (d == d2 && best >= 0 && t.Id > faces[best].Id)) continue;
                        d2 = d;
                        best = i;
                        bary = w;
                    }
                }
                if (best < 0 || d2 < 1e-12f) continue;
                ref readonly var f = ref faces[best];
                if ((uint)f.Id >= (uint)labelCount || labels[f.Id] == 0) continue;
                var n = normals[f.A] * bary.x + normals[f.B] * bary.y + normals[f.C] * bary.z;
                if (!Finite(n) || n.sqrMagnitude < 1e-12f)
                    n = Vector3.Cross(points[f.B] - points[f.A], points[f.C] - points[f.A]);
                if (n.sqrMagnitude <= 1e-10f || !Enclosed(faces, tree, size, points, p)) continue;
                hits[found++] = new InteriorSample { Vertex = v, Face = f.Id, Bary = bary, Distance = Mathf.Sqrt(d2) };
            }
            return found;
        }

        // A buried sheet has non-zero oriented crossing counts on BOTH sides
        // of the test point. Require agreement along a second, unrelated axis:
        // an open patch or a grazing ray alone cannot establish containment.
        internal unsafe bool Enclosed(Vector3 point)
        {
            fixed (Triangle* faces = triangles)
            fixed (Node* tree = nodes)
            fixed (Vector3* points = positions)
                return Enclosed(faces, tree, nodeCount, points, point);
        }

        [BurstCompile(FloatMode = FloatMode.Strict, CompileSynchronously = true)]
        private static unsafe bool Enclosed(Triangle* faces, Node* tree, int count, Vector3* source, in Vector3 p) =>
            Through(faces, tree, count, source, p, new Vector3(.87931f, .31823f, .35407f)) &&
            Through(faces, tree, count, source, p, new Vector3(-.25461f, .84977f, .46234f));

        private static unsafe bool Through(Triangle* triangles, Node* nodes, int nodeCount, Vector3* positions,
                                           Vector3 point, Vector3 axis)
        {
            var inv = new Vector3(1 / axis.x, 1 / axis.y, 1 / axis.z);
            int positive = 0, negative = 0;
            for (int k = 0; k < nodeCount;)
            {
                ref readonly var node = ref nodes[k];
                var a = Vector3.Scale(node.Bounds.Min - point, inv);
                var b = Vector3.Scale(node.Bounds.Max - point, inv);
                var lo = Vector3.Min(a, b);
                var hi = Vector3.Max(a, b);
                if (Mathf.Max(lo.x, Mathf.Max(lo.y,lo.z)) > Mathf.Min(hi.x, Mathf.Min(hi.y,hi.z)))
                {
                    k = node.End;
                    continue;
                }
                k++;
                for (int i = node.Start; i < node.Start + node.Count; i++)
                {
                    ref readonly var t = ref triangles[i];
                    Vector3 origin = positions[t.A], e = positions[t.B] - origin, f = positions[t.C] - origin;
                    var cross = Vector3.Cross(axis, f);
                    float det = Vector3.Dot(e, cross);
                    if (Mathf.Abs(det) < 1e-15f) continue;
                    var delta = point - origin;
                    float u = Vector3.Dot(delta, cross) / det;
                    if (u < 0 || u > 1) continue;
                    var r = Vector3.Cross(delta, e);
                    float v = Vector3.Dot(axis, r) / det;
                    if (v < 0 || u + v > 1) continue;
                    float distance = Vector3.Dot(f, r) / det;
                    int side = det < 0 ? 1 : -1;
                    if (distance > 1e-6f) positive += side;
                    else if (distance < -1e-6f) negative -= side;
                }
            }
            return positive != 0 && negative == positive;
        }
    }
}
