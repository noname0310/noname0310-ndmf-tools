using System;
using System.Collections.Generic;
using System.Linq;
using Anatawa12.AvatarOptimizer;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;
using SMR = UnityEngine.SkinnedMeshRenderer;

namespace Noname.AvatarTools.BlendShapeOptimization
{
    // AAO consumes a renderer's inputs in this order: merge, region removal,
    // freeze, rename. A downstream merge sees the renamed producer output.
    [InitializeOnLoad]
    internal static class BlendShapeRemovalInputs
    {
        static BlendShapeRemovalInputs() => PendingBlendShapeInputs.Collect += Collect;

        private static void Collect(GameObject root, PendingBlendShapeInputs inputs)
        {
            var graph = new InputGraph(root, inputs);
            try { graph.Collect(); }
            finally { graph.Dispose(); }
        }

        private sealed class InputGraph : IDisposable
        {
            private readonly GameObject root;
            private readonly PendingBlendShapeInputs inputs;
            private readonly Dictionary<SMR, Node> nodes = new();
            private GameObject probe;
            private MergeSkinnedMesh mergeReader;
            private RemoveMeshByBlendShape removalReader;
            private readonly HashSet<SMR> affected = new();
            private readonly Dictionary<SMR, HashSet<string>> downstream = new();

            internal InputGraph(GameObject root, PendingBlendShapeInputs inputs)
            {
                this.root = root;
                this.inputs = inputs;
            }

            private sealed class Node
            {
                internal readonly List<SMR> Sources = new();
                internal readonly HashSet<string> Required = new(StringComparer.Ordinal);
                internal Dictionary<string, string> Rename;
                internal bool Prefix, Pose, KeepAll;
            }

            private Node Get(SMR renderer)
            {
                if (!nodes.TryGetValue(renderer, out var node)) nodes.Add(renderer, node = new Node());
                return node;
            }

            // AAO requires versioned accessors. Initialize a scratch component,
            // never the user's serialized component or its prefab overrides.
            private T Copy<T>(T source, ref T reader, Action<T> initialize) where T : Component
            {
                if (reader == null)
                {
                    if (probe == null)
                    {
                        probe = EditorUtility.CreateGameObjectWithHideFlags("ALTO mesh input reader", HideFlags.HideAndDontSave);
                        probe.SetActive(false);
                    }
                    reader = probe.AddComponent<T>();
                    initialize(reader);
                }
                EditorUtility.CopySerialized(source, reader);
                return reader;
            }

            internal void Collect()
            {
                foreach (var selector in root.GetComponentsInChildren<RemoveMeshByBlendShape>(true))
                    if (selector.TryGetComponent<SMR>(out var r))
                        Get(r).Required.UnionWith(Copy(selector, ref removalReader, x => x.Initialize(1)).ShapeKeys);
                foreach (var box in root.GetComponentsInChildren<RemoveMeshInBox>(true))
                    if (box.TryGetComponent<SMR>(out var r)) Get(r).Pose = true;
                foreach (var merge in root.GetComponentsInChildren<MergeSkinnedMesh>(true))
                {
                    if (!merge.TryGetComponent<SMR>(out var target)) continue;
                    var node = Get(target);
                    var copy = Copy(merge, ref mergeReader, x => x.Initialize(2));
                    using var serialized = new SerializedObject(copy);
                    // Legacy compatibility mode also combines equal names.
                    node.Prefix = serialized.FindProperty("blendShapeMode")?.intValue == 1;
                    foreach (var source in copy.SourceSkinnedMeshRenderers)
                        if (source != null) { node.Sources.Add(source); Get(source); }
                }
                ReadSelectors();
                if (nodes.Count == 0) return;
                foreach (var pair in nodes)
                {
                    var renderer = pair.Key;
                    var node = pair.Value;
                    if (node.Sources.Count != 0 || node.Rename != null)
                    {
                        foreach (string name in inputs.OutputReaders(renderer))
                            if (name != null) RequireOutput(renderer, name, true);
                    }
                    foreach (string name in node.Required)
                        if (!string.IsNullOrEmpty(name)) RequireInput(renderer, name);
                    if (node.KeepAll || node.Pose) VisitSources(renderer, node.KeepAll, node.Pose);
                }
                // Only colliding output names become one signal. All other
                // source channels can be optimized before this assembly.
                foreach (var pair in nodes)
                {
                    if (pair.Value.Prefix || pair.Value.Sources.Count < 2) continue;
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var source in pair.Value.Sources)
                        foreach (string name in OutputNames(source))
                            if (!seen.Add(name)) RequireInput(pair.Key, name);
                }
                if (affected.Count != 0)
                {
                    var sources = affected;
                    var mutations = downstream;
                    var readers = inputs;
                    var aliases = nodes.Where(pair => pair.Value.Rename != null)
                        .ToDictionary(pair => pair.Key, pair => pair.Value.Rename);
                    inputs.BeforeExternal += (avatar, provenance) =>
                        BlendShapeMapping.Capture(avatar, provenance, sources, readers, mutations, aliases);
                }
            }

            // These two components have no public type in AAO 1.x. Resolve
            // prefab overrides with AAO's own accessors, not mainSet alone.
            private void ReadSelectors()
            {
                var assembly = typeof(MergeSkinnedMesh).Assembly;
                var freeze = assembly.GetType("Anatawa12.AvatarOptimizer.FreezeBlendShape");
                var rename = assembly.GetType("Anatawa12.AvatarOptimizer.RenameBlendShape");
                if (freeze != null)
                    foreach (var component in root.GetComponentsInChildren(freeze, true))
                    {
                        if (!component.TryGetComponent<SMR>(out var r)) continue;
                        if (freeze.GetProperty("FreezingShapeKeys")?.GetValue(component) is IEnumerable<string> keys)
                            Get(r).Required.UnionWith(keys);
                        else Get(r).KeepAll = true;
                    }
                if (rename == null) return;
                var field = rename.GetField("nameMap", System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                foreach (var component in root.GetComponentsInChildren(rename, true))
                {
                    if (!component.TryGetComponent<SMR>(out var r)) continue;
                    var map = field?.GetValue(component);
                    if (map?.GetType().GetMethod("GetAsMap", Type.EmptyTypes)?.Invoke(map, null) is Dictionary<string, string> names)
                    {
                        var node = Get(r);
                        node.Rename = names;
                        node.Required.UnionWith(names.Keys);
                    }
                    else Get(r).KeepAll = true;
                }
            }

            private readonly HashSet<SMR> visiting = new();
            private readonly Dictionary<SMR, HashSet<string>> outputs = new();
            private HashSet<string> OutputNames(SMR renderer)
            {
                if (outputs.TryGetValue(renderer, out var cached)) return cached;
                var node = nodes[renderer];
                var names = new HashSet<string>(StringComparer.Ordinal);
                outputs.Add(renderer, names);
                var mesh = renderer.sharedMesh;
                if (mesh != null)
                    for (int i = 0; i < mesh.blendShapeCount; i++) names.Add(mesh.GetBlendShapeName(i));
                var prefixes = new HashSet<string>(StringComparer.Ordinal);
                foreach (var source in node.Sources)
                {
                    if (source == renderer || !visiting.Add(source)) continue;
                    string prefix = "";
                    if (node.Prefix)
                    {
                        string stem = source.name.Length + "_" + source.name;
                        prefix = stem + "__";
                        for (int i = 1; !prefixes.Add(prefix); i++) prefix = stem + "_" + i + "__";
                    }
                    foreach (string name in OutputNames(source)) names.Add(prefix + name);
                    visiting.Remove(source);
                }
                if (node.Rename != null)
                    outputs[renderer] = names = names.Select(n => node.Rename.TryGetValue(n, out var result) && result != null
                        ? result : n).ToHashSet(StringComparer.Ordinal);
                return names;
            }

            private readonly HashSet<(SMR, string, bool)> requested = new();
            private void RequireOutput(SMR renderer, string name, bool runtime = false)
            {
                var rename = nodes[renderer].Rename;
                if (rename == null || !rename.ContainsKey(name)) RequireInput(renderer, name, runtime);
                if (rename == null) return;
                foreach (var item in rename)
                    if (item.Value == name) RequireInput(renderer, item.Key, runtime);
            }

            private void RequireInput(SMR renderer, string name, bool runtime = false)
            {
                if (!requested.Add((renderer, name, runtime))) return;
                var mesh = renderer.sharedMesh;
                if (mesh != null && mesh.GetBlendShapeIndex(name) >= 0)
                {
                    inputs.Require(renderer, name);
                    affected.Add(renderer);
                    if (runtime)
                    {
                        if (!downstream.TryGetValue(renderer, out var keys))
                            downstream.Add(renderer, keys = new HashSet<string>(StringComparer.Ordinal));
                        keys.Add("blendShape." + name);
                    }
                }
                var node = nodes[renderer];
                foreach (var source in node.Sources)
                {
                    if (!node.Prefix) RequireOutput(source, name, runtime);
                    else
                    {
                        // A disabled sibling may disappear before AAO assigns
                        // suffixes. Only accept complete upstream shape names.
                        int split = name.IndexOf("__", StringComparison.Ordinal);
                        if (split < 0) continue;
                        var available = OutputNames(source);
                        for (; split >= 0; split = name.IndexOf("__", split + 1, StringComparison.Ordinal))
                        {
                            string candidate = name.Substring(split + 2);
                            if (available.Contains(candidate)) RequireOutput(source, candidate, runtime);
                        }
                    }
                }
            }

            private void VisitSources(SMR renderer, bool all, bool pose)
            {
                if (!visiting.Add(renderer)) return;
                affected.Add(renderer);
                if (pose) inputs.RequireInitialPose(renderer);
                var mesh = renderer.sharedMesh;
                if (all && mesh != null)
                    for (int i = 0; i < mesh.blendShapeCount; i++) inputs.Require(renderer, mesh.GetBlendShapeName(i));
                foreach (var source in nodes[renderer].Sources) VisitSources(source, all, pose);
                visiting.Remove(renderer);
            }

            public void Dispose() { if (probe != null) Object.DestroyImmediate(probe); }
        }
    }
}
