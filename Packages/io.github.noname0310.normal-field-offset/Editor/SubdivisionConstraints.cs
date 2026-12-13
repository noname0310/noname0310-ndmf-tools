using System;
using System.Collections.Generic;
using nadena.dev.ndmf.preview;
using UnityEngine;
#if MFD_AAO
using Anatawa12.AvatarOptimizer.API;
#endif

namespace Noname.AvatarTools.Editor
{
    // Reject an edge for every incident triangle, including the opposite side of a UV seam.
    // Do this before spending the shared triangle budget or generating any new indices.
    internal static class SubdivisionConstraints
    {
        internal static bool Filter(SurfaceGraph g, SkinnedMeshRenderer original, Dictionary<long, float> candidates,
                                    HashSet<Vector3> firstLevel, ComputeContext preview)
        {
            if (firstLevel != null && firstLevel.Count != 0)
            {
                var vertices = g.Mesh.vertices;
                foreach (var edge in g.Edges.Keys)
                    if (firstLevel.Contains(vertices[SurfaceGraph.A(edge)]) ||
                        firstLevel.Contains(vertices[SurfaceGraph.B(edge)]))
                        candidates.Remove(edge);
            }
            if (candidates.Count == 0)
                return false;
            PreserveInfluences(g, candidates);
#if MFD_AAO
            if (preview != null)
                foreach (var component in preview.GetComponents<Component>(original.gameObject))
                    if (component != null && component.GetType().Namespace == "Anatawa12.AvatarOptimizer")
                        preview.Observe(component);

            return WithRemovalRules(
                g, original, g.Mesh,
                provider =>
                {
                    int offset = 0;
                    for (int s = 0; s < g.Mesh.subMeshCount; s++)
                    {
                        int end = offset + (int)g.Mesh.GetIndexCount(s);
                        for (; offset < end; offset += 3)
                        {
                            if (!provider.WillRemovePrimitive(MeshTopology.Triangles, s, g.Faces.AsSpan(offset, 3)))
                                continue;
                            int a = g.Rep[g.Faces[offset]], b = g.Rep[g.Faces[offset + 1]],
                                c = g.Rep[g.Faces[offset + 2]];
                            candidates.Remove(SurfaceGraph.Key(a, b));
                            candidates.Remove(SurfaceGraph.Key(b, c));
                            candidates.Remove(SurfaceGraph.Key(c, a));
                        }
                    }
                    return true;
                });
#else
            return false;
#endif
        }

#if MFD_AAO
        // Always evaluate the same mesh that supplied the indices. A preceding filter can
        // change the proxy's vertex order, deltas or UVs without changing its vertex count.
        private static bool WithRemovalRules(SurfaceGraph graph, SkinnedMeshRenderer original, Mesh mesh,
                                             Func<MeshRemovalProvider, bool> check)
        {
            var source = graph.Renderer;
            if (original == source && source.sharedMesh == mesh)
            {
                using var current = MeshRemovalProvider.GetForRenderer(source);
                return current != null && check(current);
            }

            GameObject probe = null;
            SurfaceOutput restore = null;
            try
            {
                var renderer = source;
                if (source != original)
                {
                    // Preview renderers have no removal components. Copy the rules onto a
                    // temporary renderer, keeping both the scene object and the proxy intact.
                    foreach (var rule in original.GetComponents<Component>())
                    {
                        if (rule == null)
                            continue;
                        var type = rule.GetType();
                        if (type.Namespace != "Anatawa12.AvatarOptimizer" ||
                            !(type.Name.StartsWith("RemoveMesh", StringComparison.Ordinal) ||
                              type.Name == "InternalEvacuateUVChannel"))
                            continue;
                        if (probe == null)
                        {
                            probe = UnityEditor.EditorUtility.CreateGameObjectWithHideFlags(
                                "Contact mesh removal check", HideFlags.HideAndDontSave);
                            probe.SetActive(false);
                            probe.transform.SetPositionAndRotation(source.transform.position,
                                                                   source.transform.rotation);
                            probe.transform.localScale = source.transform.lossyScale;
                            renderer = probe.AddComponent<SkinnedMeshRenderer>();
                            renderer.quality = source.quality;
                            renderer.bones = source.bones;
                            renderer.rootBone = source.rootBone;
                        }
                        UnityEditor.EditorUtility.CopySerialized(rule, probe.AddComponent(type));
                    }
                    if (probe == null)
                        return false;
                }
                // Only the isolated build clone can be rebound for a candidate check.
                var snapshot = new SurfaceOutput(original, source);
                if (renderer == source)
                    restore = snapshot;
                snapshot.Bind(renderer, mesh);
                using var provider = MeshRemovalProvider.GetForRenderer(renderer);
                return provider != null && check(provider);
            }
            finally
            {
                if (probe != null)
                    UnityEngine.Object.DestroyImmediate(probe);
                restore?.Restore();
            }
        }
#endif

        internal static bool RejectNewCuts(SurfaceGraph graph, SkinnedMeshRenderer original, Mesh candidate,
                                           List<SubdivisionVertex> midpoints, Dictionary<long, float> candidates)
        {
#if MFD_AAO
            return WithRemovalRules(
                graph, original, candidate,
                provider =>
                {
                    int initial = candidates.Count;
                    var indices = new List<int>();
                    Span<int> triangle = stackalloc int[3];
                    for (int s = 0; s < candidate.subMeshCount; s++)
                    {
                        candidate.GetTriangles(indices, s);
                        for (int i = 0; i < indices.Count; i += 3)
                        {
                            triangle[0] = indices[i];
                            triangle[1] = indices[i + 1];
                            triangle[2] = indices[i + 2];
                            if (triangle[0] < graph.Count && triangle[1] < graph.Count && triangle[2] < graph.Count)
                                continue;
                            if (!provider.WillRemovePrimitive(MeshTopology.Triangles, s, triangle))
                                continue;
                            for (int j = 0; j < 3; j++)
                                if (triangle[j] >= graph.Count)
                                {
                                    var edge = midpoints[triangle[j] - graph.Count];
                                    candidates.Remove(SurfaceGraph.Key(graph.Rep[edge.A], graph.Rep[edge.B]));
                                }
                        }
                    }
                    return candidates.Count < initial;
                });
#else
            return false;
#endif
        }

        private static void PreserveInfluences(SurfaceGraph g, Dictionary<long, float> candidates)
        {
            var counts = g.Mesh.GetBonesPerVertex();
            var weights = g.Mesh.GetAllBoneWeights();
            if (weights.Length == 0)
                return;
            int limit = SkinnedSurface.InfluenceLimit(g.Renderer);
            var start = new int[counts.Length + 1];
            for (int v = 0; v < counts.Length; v++)
                start[v + 1] = start[v] + counts[v];

            // A single weighted corner can hide an entire primitive. Every new midpoint
            // must retain both endpoints' influences even after Unity's skinning cap.
            // Check every actual pair, since welded corners may have separate indices.
            bool Safe(int a, int b)
            {
                if (counts[a] + counts[b] <= limit)
                    return true;
                int influenceCount = counts[a];
                for (int i = start[b]; i < start[b + 1]; i++)
                {
                    int j = start[a];
                    while (j < start[a + 1] && weights[j].boneIndex != weights[i].boneIndex)
                        j++;
                    if (j == start[a + 1] && ++influenceCount > limit)
                        return false;
                }
                return influenceCount <= limit;
            }
            for (int f = 0; f < g.Faces.Length; f += 3)
                for (int k = 0; k < 3; k++)
                {
                    int a = g.Faces[f + k], b = g.Faces[f + (k + 1) % 3];
                    long key = SurfaceGraph.Key(g.Rep[a], g.Rep[b]);
                    if (candidates.ContainsKey(key) && !Safe(a, b))
                        candidates.Remove(key);
                }
        }
    }
}
