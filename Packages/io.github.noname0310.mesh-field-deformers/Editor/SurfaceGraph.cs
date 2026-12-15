using System;
using System.Collections.Generic;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    // Positions belong to a single posed snapshot. Only adjacency is welded. Attribute
    // indices, material cuts and per-corner data always belong to the source mesh.
    internal sealed class SurfaceGraph
    {
        internal readonly Vector3[] P, N;
        internal readonly int[] Faces, ContactTriangles, Rep;
        internal readonly List<int>[] Neighbors;

        // Int64.GetHashCode folds the two indices with XOR. Most edges connect
        // consecutive indices, so that default hash degenerates on regular grids.
        internal sealed class EdgeHash : IEqualityComparer<long>
        {
            internal static readonly EdgeHash Instance = new EdgeHash();
            public int GetHashCode(long edge) => unchecked(A(edge) * 73856093 ^ B(edge) * 19349663);
            public bool Equals(long x, long y) => x == y;
        }

        internal readonly Dictionary<long, int> Edges;
        internal readonly float[] Area;
        internal readonly int Count;
        private SurfaceNormalField field;
        internal readonly bool HasSurface;
        internal SurfaceNormalField Field => HasSurface ? field ??= new SurfaceNormalField(P, N, ContactTriangles) : null;

        internal void Reuse(SurfaceNormalField previous)
        {
            if (previous != null && HasSurface)
                field = previous.Refit(P, N, ContactTriangles);
        }

        internal readonly Mesh Mesh;
        internal readonly SkinnedMeshRenderer Renderer;
        internal readonly SurfaceGraph Unfitted;
        internal readonly Vector3[] FitDelta, FitDirection;

        // Use an active layer's own fit as the reference for all loads from
        // above. Keep the authored graph immutable across poses and masks.
        internal SurfaceGraph(SurfaceGraph source, GarmentFit fit)
        {
            Unfitted = source;
            FitDelta = fit.Delta;
            FitDirection = fit.Direction;
            P = fit.Fitted;
            N = source.N;
            field = fit.Field;
            HasSurface = field != null;
            Count = source.Count;
            Mesh = source.Mesh;
            Renderer = source.Renderer;
            Faces = source.Faces;
            ContactTriangles = source.ContactTriangles;
            Neighbors = source.Neighbors;
            Edges = source.Edges;
            Rep = source.Rep;
            Area = new float[Count];
            for (int k = 0; k < ContactTriangles.Length; k += 3)
            {
                int a = Rep[ContactTriangles[k]], b = Rep[ContactTriangles[k + 1]], c = Rep[ContactTriangles[k + 2]];
                float mass = Vector3.Cross(P[b] - P[a], P[c] - P[a]).magnitude / 6;
                Area[a] += mass;
                Area[b] += mass;
                Area[c] += mass;
            }
        }
        internal static long Key(int a, int b) => a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
        internal static int A(long key) => (int)(key >> 32);
        internal static int B(long key) => (int)key;

        internal SurfaceGraph(SkinnedMeshRenderer renderer) : this(renderer, false) { }

        internal SurfaceGraph(SkinnedMeshRenderer renderer, bool ignoreCollapsed)
        {
            Renderer = renderer;
            Mesh = renderer.sharedMesh;
            for (int s = 0; s < Mesh.subMeshCount; s++)
                if (Mesh.GetTopology(s) != MeshTopology.Triangles)
                    throw new InvalidOperationException(
                        $"Contact Deformation requires triangular surfaces on {renderer.name}.");
            SkinnedSurface.BakeWorld(renderer, out P, out N);
            Count = P.Length;
            Faces = Mesh.triangles;
            var rest = Mesh.vertices;
            List<int> skipped = null;
            ContactTriangles = ignoreCollapsed ? ContactFaces.Select(renderer, rest, Faces, out skipped) : Faces;
            HasSurface = SurfaceNormalField.HasSurface(P, ContactTriangles);
            Rep = Representatives(Mesh, P, rest);
            Edges = new Dictionary<long, int>(Faces.Length / 2, EdgeHash.Instance);
            Area = new float[Count];
            Neighbors = new List<int>[Count];
            for (int i = 0; i < Count; i++)
                if (i == Rep[i])
                    Neighbors[i] = new List<int>(6);
            var active = ContactTriangles;
            for (int f = 0; f < active.Length; f += 3)
            {
                int a = Rep[active[f]], b = Rep[active[f + 1]], c = Rep[active[f + 2]];
                if (a == b || b == c || c == a)
                    continue;
                var mass = Vector3.Cross(P[b] - P[a], P[c] - P[a]).magnitude / 6;
                Area[a] += mass;
                Area[b] += mass;
                Area[c] += mass;
                Link(a, b);
                Link(b, c);
                Link(c, a);
            }
            if (skipped == null)
                return;

            // Refinement must still pay for every incident triangle, including
            // the inactive side of a cut. Only solver adjacency is filtered.
            foreach (int f in skipped)
            {
                int a = Rep[Faces[f]], b = Rep[Faces[f + 1]], c = Rep[Faces[f + 2]];
                if (a == b || b == c || c == a)
                    continue;
                CountEdge(a, b);
                CountEdge(b, c);
                CountEdge(c, a);
            }
        }

        private int CountEdge(int a, int b)
        {
            long key = Key(a, b);
            Edges.TryGetValue(key, out int n);
            Edges[key] = n + 1;
            return n + 1;
        }

        private void Link(int a, int b)
        {
            if (CountEdge(a, b) > 1)
                return;
            Neighbors[a].Add(b);
            Neighbors[b].Add(a);
        }

        internal static int[] Representatives(Mesh mesh, Vector3[] posed, Vector3[] vertices = null)
        {
            vertices ??= mesh.vertices;
            var ids = new int[vertices.Length];
            var buckets = new Dictionary<Vector3, int>(vertices.Length);
            var links = new int[vertices.Length];
            var counts = mesh.GetBonesPerVertex();
            var weights = mesh.GetAllBoneWeights();
            var offsets = new int[ids.Length + 1];
            if (counts.Length == ids.Length)
                for (int i = 0; i < ids.Length; i++)
                    offsets[i + 1] = offsets[i] + counts[i];
            for (int i = 0; i < ids.Length; i++)
            {
                ids[i] = i;
                if (!buckets.TryGetValue(vertices[i], out int first))
                {
                    buckets.Add(vertices[i], i);
                    continue;
                }
                int last = first;
                for (int j = first; j >= 0; j = links[j] - 1)
                {
                    last = j;
                    if ((posed[i] - posed[j]).sqrMagnitude > 1e-10f ||
                        offsets[i + 1] - offsets[i] != offsets[j + 1] - offsets[j])
                        continue;
                    bool match = true;
                    for (int u = offsets[i], v = offsets[j]; u < offsets[i + 1]; u++, v++)
                    {
                        if (weights[u].boneIndex == weights[v].boneIndex &&
                            Mathf.Abs(weights[u].weight - weights[v].weight) < 1e-5f)
                            continue;
                        match = false;
                        break;
                    }
                    if (match)
                    {
                        ids[i] = j;
                        break;
                    }
                }
                if (ids[i] == i)
                    links[last] = i + 1;
            }
            return ids;
        }

        internal void Scatter<T>(T[] values)
        {
            for (int i = 0; i < Count; i++)
                if (Rep[i] != i)
                    values[i] = values[Rep[i]];
        }

        // A tiny return at a fold can have a nearly sideways normal. Estimate
        // its support from the connected cloth, never from a spatial neighbor
        // on the other side of a gap. Two one-ring passes reach past the lip
        // without smoothing positions or changing the mesh's shading normals.
        internal void StabilizeFoldDirections(Vector3[] directions)
        {
            // Half weight at 2 mm. Taper to zero by 6 mm instead of allowing
            // a long edge to carry support across an entire garment panel.
            const float falloff = .002f;
            const float radius = 3 * falloff;
            const float smooth = .95f, crease = .8f;
            var scratch = new Vector3[Count];
            if (Smooth(directions, scratch))
                Smooth(scratch, directions);

            bool Smooth(Vector3[] source, Vector3[] output)
            {
                bool changed = false;
                for (int i = 0; i < Count; i++)
                {
                    if (Rep[i] != i)
                        continue;
                    var original = directions[i];
                    var d = source[i];
                    output[i] = d;
                    if (Area[i] <= 0)
                        continue;
                    var sum = d * Area[i];
                    float alignment = 1;
                    foreach (int j in Neighbors[i])
                    {
                        float distance2 = (P[i] - P[j]).sqrMagnitude;
                        if (distance2 > radius * radius || Area[j] <= 0)
                            continue;
                        float dot = Vector3.Dot(d, source[j]);
                        // Ignore non-manifold joins and fade out the opposite
                        // side of a fold before its direction can cancel ours.
                        if (dot <= -smooth || Edges[Key(i, j)] > 2)
                            continue;
                        float w = Mathf.Min(1, (dot + smooth) / (smooth - crease)) *
                                  Mathf.Min(1, 2 * (1 - distance2 / (radius * radius)));
                        alignment = Mathf.Min(alignment, 1 - w * (1 - dot));
                        sum += source[j] * (w * Area[j] / (1 + distance2 / (falloff * falloff)));
                    }
                    if (alignment >= smooth || sum.sqrMagnitude < 1e-20f)
                        continue;
                    var average = sum / Mathf.Sqrt(sum.sqrMagnitude);
                    // Even two successive turns must stay in the original
                    // hemisphere. This direction is also used to apply motion.
                    float facing = Vector3.Dot(original, average);
                    if (facing <= 0)
                        continue;
                    float blend = Mathf.Min(1, (smooth - alignment) / (smooth - crease));
                    output[i] = Vector3.Lerp(d, average, blend * Mathf.Min(1, facing / .2f)).normalized;
                    changed = true;
                }
                return changed;
            }
        }

        internal Vector3 Point(int face, Vector3 b)
        {
            int i = 3 * face;
            return P[ContactTriangles[i]] * b.x + P[ContactTriangles[i + 1]] * b.y + P[ContactTriangles[i + 2]] * b.z;
        }

        internal float Interpolate(float[] data, int face, Vector3 b)
        {
            int i = 3 * face;
            return data[ContactTriangles[i]] * b.x + data[ContactTriangles[i + 1]] * b.y +
                   data[ContactTriangles[i + 2]] * b.z;
        }

        // Distance ties are broken by vertex index. A later improvement can leave
        // a stale entry in the heap, which the distance check discards on pop.
        private sealed class DistanceHeap
        {
            private (float distance, int index)[] heap;
            private int count;

            internal DistanceHeap(int capacity) { heap = new(float, int)[Math.Max(4, capacity)]; }

            private static bool Earlier((float d, int i)x, (float d, int i)y) => x.d < y.d || x.d == y.d && x.i < y.i;

            internal void Push(float distance, int index)
            {
                if (count == heap.Length)
                    Array.Resize(ref heap, count * 2);
                int i = count++;
                var value = (distance, index);
                while (i > 0 && Earlier(value, heap[(i - 1) / 2]))
                {
                    int parent = (i - 1) / 2;
                    heap[i] = heap[parent];
                    i = parent;
                }
                heap[i] = value;
            }

            internal bool Pop(out(float distance, int index) value)
            {
                value = heap[0];
                if (count == 0)
                    return false;
                var last = heap[--count];
                int i = 0;
                while (2 * i + 1 < count)
                {
                    int child = 2 * i + 1;
                    if (child + 1 < count && Earlier(heap[child + 1], heap[child]))
                        child++;
                    if (!Earlier(heap[child], last))
                        break;
                    heap[i] = heap[child];
                    i = child;
                }
                heap[i] = last;
                return true;
            }
        }

        // Upper envelope of pressure samples, fading along the welded surface.
        // A high displacement may support refinement across a zero-contact face.
        // The width has world units and disconnected sheets cannot share detail.
        internal void Grade(float[] density, float width)
        {
            if (width <= 0)
                return;
            var queue = new DistanceHeap(Count);
            for (int i = 0; i < Count; i++)
                if (Rep[i] == i && density[i] > 0)
                    queue.Push(-density[i], i);
            while (queue.Pop(out var item))
            {
                int a = item.index;
                if (-item.distance < density[a])
                    continue;
                foreach (int b in Neighbors[a])
                {
                    float next = density[a] - (P[a] - P[b]).magnitude / width;
                    if (next <= density[b])
                        continue;
                    density[b] = next;
                    queue.Push(-next, b);
                }
            }
        }

        internal float[] Distances(IEnumerable<int> starts, float limit, out int[] origin, float[] initial = null)
        {
            var d = new float[Count];
            origin = new int[Count];
            for (int i = 0; i < Count; i++)
            {
                d[i] = float.PositiveInfinity;
                origin[i] = -1;
            }
            var queue = new DistanceHeap(Count);
            foreach (int raw in starts)
            {
                int i = Rep[raw];
                float start = initial?[i] ?? 0;
                if (d[i] <= start)
                    continue;
                d[i] = start;
                origin[i] = i;
                queue.Push(start, i);
            }
            while (queue.Pop(out var item))
            {
                int a = item.index;
                if (item.distance > d[a])
                    continue;
                foreach (int b in Neighbors[a])
                {
                    float next = item.distance + (P[a] - P[b]).magnitude;
                    if (next > limit || next >= d[b])
                        continue;
                    d[b] = next;
                    origin[b] = origin[a];
                    queue.Push(next, b);
                }
            }
            Scatter(d);
            Scatter(origin);
            return d;
        }
    }
}
