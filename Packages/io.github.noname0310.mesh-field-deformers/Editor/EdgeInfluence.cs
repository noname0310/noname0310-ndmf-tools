using System;
using System.Collections.Generic;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    internal readonly struct EdgeProfile
    {
        internal readonly float HemWidthMm, EdgeFalloffMm;
        internal readonly AnimationCurve Curve;
        internal readonly ContactEdgeMode BoundarySelection;
        internal readonly List<ContactEdge> SelectedLoops;

        internal EdgeProfile(float width, float falloff, AnimationCurve curve, ContactEdgeMode mode,
                             List<ContactEdge> loops)
        {
            HemWidthMm = width;
            EdgeFalloffMm = falloff;
            Curve = curve;
            BoundarySelection = mode;
            SelectedLoops = loops;
        }
    }

    internal static class EdgeInfluence
    {
        internal static List<List<int>> BoundaryLoops(SurfaceGraph g)
        {
            var links = new Dictionary<int, List<int>>();
            void Add(int a, int b)
            {
                if (!links.TryGetValue(a, out var list))
                    links[a] = list = new List<int>();
                list.Add(b);
            }
            foreach (var pair in g.Edges)
            {
                if (pair.Value != 1)
                    continue;
                int a = SurfaceGraph.A(pair.Key), b = SurfaceGraph.B(pair.Key);
                Add(a, b);
                Add(b, a);
            }
            var visited = new HashSet<int>();
            var result = new List<List<int>>();
            foreach (int seed in links.Keys)
            {
                if (!visited.Add(seed))
                    continue;
                var loop = new List<int> { seed };
                for (int k = 0; k < loop.Count; k++)
                    foreach (int j in links[loop[k]])
                        if (visited.Add(j))
                            loop.Add(j);
                result.Add(loop);
            }
            return result;
        }

        // A preceding deformer may change all positions while retaining the index buffer.
        internal static int Topology(int vertexCount, int[] indices)
        {
            int hash = vertexCount;
            foreach (var index in indices)
                hash = unchecked((hash ^ index) * 16777619);
            return hash;
        }

        internal static HashSet<int> Resolve(SurfaceGraph g, SkinnedMeshRenderer renderer, List<ContactEdge> picks)
        {
            var chosen = new HashSet<int>();
            var vertices = g.Mesh.vertices;
            int topology = Topology(g.Count, g.Faces);
            Dictionary<Vector3Int, int> byPosition = null;
            int[] next = null;
            const float cellSize = .00001f;
            const float toleranceSquared = cellSize * cellSize;
            Vector3Int Cell(Vector3 point) => Vector3Int.FloorToInt(point / cellSize);
            int FindPoint(Vector3 point)
            {
                // A cutter can discard hundreds of points on the same selected loop.
                // Index surviving points once instead of scanning the mesh for each miss.
                if (byPosition == null)
                {
                    byPosition = new Dictionary<Vector3Int, int>(vertices.Length);
                    next = new int[vertices.Length];
                    for (int i = 0; i < vertices.Length; i++)
                    {
                        var key = Cell(vertices[i]);
                        next[i] = byPosition.TryGetValue(key, out int first) ? first : -1;
                        byPosition[key] = i;
                    }
                }
                var center = Cell(point);
                int match = -1;
                float best = toleranceSquared;
                for (int x = -1; x <= 1; x++)
                    for (int y = -1; y <= 1; y++)
                        for (int z = -1; z <= 1; z++)
                        {
                            if (!byPosition.TryGetValue(center + new Vector3Int(x, y, z), out int i))
                                continue;
                            for (; i >= 0; i = next[i])
                            {
                                float d = (vertices[i] - point).sqrMagnitude;
                                if (d < best || (d == best && i > match))
                                {
                                    best = d;
                                    match = i;
                                }
                            }
                        }
                return match;
            }
            foreach (var pick in picks)
            {
                if (pick == null || pick.Renderer != renderer)
                    continue;
                int v = pick.Vertex;
                if (v < 0 || v >= g.Count ||
                    (pick.Topology != topology && (vertices[v] - pick.LocalPoint).sqrMagnitude > toleranceSquared))
                    v = FindPoint(pick.LocalPoint);
                if (v >= 0)
                    chosen.Add(g.Rep[v]);
            }
            return chosen;
        }

        internal static void Apply(ContactSurface s, EdgeProfile c)
        {
            if (c.BoundarySelection == ContactEdgeMode.Mask)
                return;
            var g = s.G;
            var seeds = new List<int>();
            var chosen = c.BoundarySelection == ContactEdgeMode.SelectedLoops
                             ? Resolve(g, s.Original, c.SelectedLoops) : null;
            foreach (var loop in BoundaryLoops(g))
            {
                if (c.BoundarySelection == ContactEdgeMode.SelectedLoops)
                {
                    if (!loop.Exists(chosen.Contains))
                        continue;
                }
                else
                {
                    var box = new Bounds(g.P[loop[0]], Vector3.zero);
                    foreach (int i in loop)
                        box.Encapsulate(g.P[i]);
                    if (box.size.magnitude < .004f)
                        continue;
                }
                seeds.AddRange(loop);
            }
            if (c.BoundarySelection == ContactEdgeMode.Automatic)
            {
                // A closed band can expose an inside/outside rim with no open index edges.
                int initial = seeds.Count;
                var open = new HashSet<int>(seeds);
                for (int k = 0; k < seeds.Count; k++)
                    foreach (int j in g.Neighbors[seeds[k]])
                        if (open.Add(j))
                            seeds.Add(j);
                seeds.RemoveRange(initial, seeds.Count - initial);
                foreach (var pair in g.Edges)
                {
                    int a = SurfaceGraph.A(pair.Key), b = SurfaceGraph.B(pair.Key);
                    if (open.Contains(a) || s.Direction[a] == Vector3.zero || s.Direction[b] == Vector3.zero)
                        continue;
                    if (Vector3.Dot(g.N[a], s.Direction[a]) * Vector3.Dot(g.N[b], s.Direction[b]) < 0)
                    {
                        seeds.Add(a);
                        seeds.Add(b);
                    }
                }
            }
            var support = c.BoundarySelection == ContactEdgeMode.Automatic ? s.TrimSupport : null;
            if (support != null)
                seeds.RemoveAll(i => support[i] <= 0);
            float range = Mathf.Max(.0001f, c.EdgeFalloffMm * .001f), band = c.HemWidthMm * .001f;
            var dists = g.Distances(seeds, range + band, out var source);
            float Profile(float d) => Mathf.Clamp01(c.Curve.Evaluate(Mathf.Clamp01((d - band) / range)));
            for (int i = 0; i < g.Count; i++)
            {
                if (g.Rep[i] != i || source[i] < 0)
                    continue;
                float w = Profile(dists[i]), opposite = 0;
                if (support != null)
                    w *= support[source[i]];
                var dir = g.P[source[i]] - g.P[i];
                foreach (int j in g.Neighbors[i])
                {
                    if (source[j] < 0 || source[j] == source[i])
                        continue;
                    var other = g.P[source[j]] - g.P[i];
                    if (Vector3.Dot(dir.normalized, other.normalized) > -.5f)
                        continue;
                    float dist = dists[j] + Vector3.Distance(g.P[i], g.P[j]);
                    opposite = Mathf.Max(opposite, Profile(dist) * (support?[source[j]] ?? 1));
                }
                float edge = 1 - (1 - w) * (1 - opposite);
                s.Edge[i] = Mathf.Max(s.Edge[i], Mathf.Min(edge, support?[i] ?? 1));
            }
            g.Scatter(s.Edge);
        }
    }
}
