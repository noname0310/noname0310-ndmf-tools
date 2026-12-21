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
    [InitializeOnLoad]
    internal static class BlendShapeRemovalInputs
    {
        static BlendShapeRemovalInputs() => PendingBlendShapeInputs.Collect += Collect;

        private static void Collect(GameObject root, PendingBlendShapeInputs inputs)
        {
            var selectors = root.GetComponentsInChildren<RemoveMeshByBlendShape>(true);
            if (selectors.Length == 0) return;

            // AAO's public set accessors require Initialize on a new component.
            // Read a serialized copy so AAO resolves its own prefab overrides
            // without initializing, modifying or warning on another tool's input.
            var probe = EditorUtility.CreateGameObjectWithHideFlags("ALTO mesh input reader", HideFlags.HideAndDontSave);
            try
            {
                probe.SetActive(false);
                var reader = probe.AddComponent<RemoveMeshByBlendShape>();
                reader.Initialize(1);
                MergeSkinnedMesh mergeReader = null;
                var visited = new HashSet<SMR>();
                var stack = new Stack<SMR>();
                foreach (var selector in selectors)
                {
                    EditorUtility.CopySerialized(selector, reader);
                    var names = reader.ShapeKeys.ToArray();
                    if (names.Length == 0) continue;
                    visited.Clear();
                    stack.Push(selector.GetComponent<SMR>());
                    while (stack.Count != 0)
                    {
                        var renderer = stack.Pop();
                        if (renderer == null || !visited.Add(renderer)) continue;
                        foreach (var name in names) inputs.Require(renderer, name);
                        if (!renderer.TryGetComponent<MergeSkinnedMesh>(out var merge)) continue;
                        if (mergeReader == null)
                        {
                            mergeReader = probe.AddComponent<MergeSkinnedMesh>();
                            mergeReader.Initialize(2);
                        }
                        EditorUtility.CopySerialized(merge, mergeReader);
                        foreach (var source in mergeReader.SourceSkinnedMeshRenderers)
                        {
                            if (source == null) continue;
                            stack.Push(source);
                            // AAO can prefix names on each merge. Resolve the
                            // original suffix even through nested merge targets.
                            var mesh = source.sharedMesh;
                            if (mesh == null) continue;
                            for (int i = 0; i < mesh.blendShapeCount; i++)
                            {
                                string shape = mesh.GetBlendShapeName(i);
                                foreach (string name in names)
                                    if (name != null && name.EndsWith("__" + shape, StringComparison.Ordinal))
                                        inputs.Require(source, shape);
                            }
                        }
                    }
                }
            }
            finally { Object.DestroyImmediate(probe); }
        }
    }
}
