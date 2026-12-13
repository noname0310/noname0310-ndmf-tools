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

        internal float[] Distances(IEnumerable<int> starts, float limit, out int[] origin)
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
                if (d[i] == 0)
                    continue;
                d[i] = 0;
                origin[i] = i;
                queue.Push(0, i);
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
