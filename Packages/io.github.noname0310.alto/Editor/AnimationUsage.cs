using Noname.AvatarTools.Analysis;
using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf.animator;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

namespace Noname.AvatarTools.BlendShapeOptimization
{
    internal sealed class CurveUse
    {
        internal VirtualClip Clip;
        internal EditorCurveBinding Binding;
        internal AnimationCurve Curve;
        internal int ClipId;
        internal bool ReadOnly, Additive, Unreachable, UnnormalizedDirect, AmplifiesRetainedValue;
        internal readonly HashSet<int> DefaultContexts = new();
    }

    internal sealed class AnimationUsage
    {
        private readonly Dictionary<SkinnedMeshRenderer, Dictionary<string, List<CurveUse>>> usages = new();
        internal readonly HashSet<SkinnedMeshRenderer> MeshSwaps = new();
        private readonly Dictionary<VirtualClip, int> clipIds = new();
        private readonly Dictionary<(VirtualClip, EditorCurveBinding), HashSet<SkinnedMeshRenderer>> destinations = new();
        private int nextDefaultContext;
        internal AnimatorReachability Reachability;
        internal int ClipCount => clipIds.Count;

        internal IEnumerable<string> BoundShapes(SkinnedMeshRenderer renderer) =>
            usages.TryGetValue(renderer, out var shapes) ? shapes.Keys : Array.Empty<string>();

        internal IReadOnlyList<CurveUse> Get(SkinnedMeshRenderer renderer, string name)
            => usages.TryGetValue(renderer, out var shapes) && shapes.TryGetValue(name, out var uses)
                ? uses : Array.Empty<CurveUse>();

        internal static AnimationUsage Collect(GameObject avatar, VirtualControllerContext controllers,
            IReadOnlyDictionary<string, string> pathMap = null, bool analyzeReachability = false,
            IEnumerable<string> preservedParameters = null)
            => Collect(avatar, controllers.Controllers, pathMap, analyzeReachability, preservedParameters);

        internal static AnimationUsage Collect(GameObject avatar, IDictionary<object, VirtualAnimatorController> controllers,
            IReadOnlyDictionary<string, string> pathMap = null, bool analyzeReachability = false,
            IEnumerable<string> preservedParameters = null)
        {
            var result = new AnimationUsage();
            // NDMF can retain controller entries after another build pass removes their component.
            var entries = controllers.Where(e => !(e.Key is UnityEngine.Object owner) || owner != null).ToArray();
            if (analyzeReachability)
                result.Reachability = AnimatorReachability.Analyze(avatar, entries.Select(e => e.Value), preservedParameters);
            foreach (var entry in entries)
            {
                var root = AnimatorBindingRoot.For(avatar, entry.Key).Root;
                bool additivePlayable = entry.Key is VRCAvatarDescriptor.AnimLayerType type &&
                                        type == VRCAvatarDescriptor.AnimLayerType.Additive;
                var additiveClips = new HashSet<VirtualClip>();
                foreach (var layer in entry.Value.Layers)
                    if (additivePlayable || layer.BlendingMode == AnimatorLayerBlendingMode.Additive)
                        additiveClips.UnionWith(layer.AllReachableNodes().OfType<VirtualClip>());
                result.AddController(avatar.transform, root, entry.Value, additiveClips, pathMap, result.Reachability?.Clips(entry.Value));
            }
            // A shared virtual clip can be installed at more than one animation root. Rewriting a binding
            // in that case would affect another renderer, possibly outside the requested mesh scope.
            foreach (var item in result.destinations.Where(x => x.Value.Count > 1))
                foreach (var renderer in item.Value)
                    foreach (var use in result.Get(renderer, item.Key.Item2.propertyName.Substring(11)))
                        if (use.Clip == item.Key.Item1 && use.Binding.Equals(item.Key.Item2)) use.ReadOnly = true;
            return result;
        }

        internal void AddController(Transform avatarRoot, Transform animationRoot, VirtualAnimatorController controller,
            HashSet<VirtualClip> additiveClips = null, IReadOnlyDictionary<string, string> pathMap = null,
            HashSet<VirtualClip> reachableClips = null)
        {
            var amplifiedClips = new HashSet<VirtualClip>();
            var amplifiedNodes = new HashSet<VirtualNode>();
            var pending = new Stack<VirtualNode>();
            foreach (var tree in controller.AllReachableNodes().OfType<VirtualBlendTree>())
                if (tree.BlendType == BlendTreeType.Direct && !tree.NormalizedBlendValues)
                    pending.Push(tree);
            // Shared or nested Direct trees are visited once, rather than
            // enumerating their entire descendant graph for each ancestor.
            while (pending.Count != 0)
            {
                var node = pending.Pop();
                if (node == null || !amplifiedNodes.Add(node)) continue;
                if (node is VirtualClip clip) amplifiedClips.Add(clip);
                foreach (var child in node.EnumerateChildren()) pending.Push(child);
            }
            var retained = amplifiedClips.Count == 0 ? null : RetainedDirectBindings(controller);
            var defaultContexts = new Dictionary<VirtualClip, HashSet<int>>();
            foreach (var layer in reachableClips == null ? Enumerable.Empty<VirtualLayer>() : controller.Layers)
            {
                int context = nextDefaultContext++;
                foreach (var clip in layer.AllReachableNodes().OfType<VirtualClip>().Distinct())
                {
                    if (!defaultContexts.TryGetValue(clip, out var contexts)) defaultContexts.Add(clip, contexts = new());
                    contexts.Add(context);
                }
            }
            foreach (var clip in controller.AllReachableNodes().OfType<VirtualClip>().Distinct())
            {
                if (!clipIds.TryGetValue(clip, out int id)) clipIds.Add(clip, id = clipIds.Count);
                foreach (var binding in clip.GetFloatCurveBindings())
                {
                    if (binding.type != typeof(SkinnedMeshRenderer) ||
                        !binding.propertyName.StartsWith("blendShape.", StringComparison.Ordinal)) continue;
                    var targets = Resolve(avatarRoot, animationRoot, binding.path, pathMap);
                    foreach (var target in targets)
                    {
                        var renderer = target.GetComponent<SkinnedMeshRenderer>();
                        if (renderer == null) continue;
                        if (!usages.TryGetValue(renderer, out var shapes)) usages.Add(renderer, shapes = new());
                        var name = binding.propertyName.Substring(11);
                        if (!shapes.TryGetValue(name, out var uses)) shapes.Add(name, uses = new());
                        bool unreachable = reachableClips != null && !reachableClips.Contains(clip);
                        var use = uses.FirstOrDefault(u => u.Clip == clip && u.Binding.Equals(binding));
                        if (use == null)
                            uses.Add(use = new CurveUse { Clip = clip, Binding = binding, Curve = clip.GetFloatCurve(binding),
                                ClipId = id, ReadOnly = clip.IsMarkerClip || targets.Count != 1,
                                Unreachable = unreachable });
                        use.Unreachable &= unreachable;
                        use.Additive |= additiveClips != null && additiveClips.Contains(clip);
                        use.UnnormalizedDirect |= amplifiedClips.Contains(clip);
                        use.AmplifiesRetainedValue |= retained != null && retained.Contains(binding);
                        if (defaultContexts.TryGetValue(clip, out var layerContexts)) use.DefaultContexts.UnionWith(layerContexts);
                        var key = (clip, binding);
                        if (!destinations.TryGetValue(key, out var renderers)) destinations.Add(key, renderers = new());
                        renderers.Add(renderer);
                    }
                }
                foreach (var binding in clip.GetObjectCurveBindings())
                    if (binding.type == typeof(SkinnedMeshRenderer) && binding.propertyName == "m_Mesh")
                        foreach (var target in Resolve(avatarRoot, animationRoot, binding.path, pathMap))
                        {
                            var renderer = target.GetComponent<SkinnedMeshRenderer>();
                            if (renderer != null) MeshSwaps.Add(renderer);
                        }
            }
        }

        // WD Off can feed the previous output through an unbound Direct child.
        // Once amplified, the individual shapes may clamp at different times.
        // Inspect motion edges only, including synced overrides and shared trees.
        private static HashSet<EditorCurveBinding> RetainedDirectBindings(VirtualAnimatorController controller)
        {
            var retained = new HashSet<EditorCurveBinding>();
            var seen = new HashSet<VirtualMotion>();
            var bindings = new Dictionary<VirtualMotion, HashSet<EditorCurveBinding>>();
            var pending = new Stack<VirtualMotion>();
            foreach (var state in controller.AllReachableNodes().OfType<VirtualState>())
                if (!state.WriteDefaultValues && state.Motion != null) pending.Push(state.Motion);
            foreach (var layer in controller.Layers)
                foreach (var pair in layer.SyncedLayerMotionOverrides)
                    if (!pair.Key.WriteDefaultValues && pair.Value != null) pending.Push(pair.Value);
            while (pending.Count > 0)
            {
                var motion = pending.Pop();
                if (!seen.Add(motion) || motion is not VirtualBlendTree tree) continue;
                foreach (var child in tree.Children)
                    if (child.Motion != null) pending.Push(child.Motion);
                if (tree.BlendType != BlendTreeType.Direct || tree.NormalizedBlendValues || tree.Children.Count < 2) continue;
                var counts = new Dictionary<EditorCurveBinding, int>();
                foreach (var child in tree.Children)
                {
                    if (child.Motion == null) continue;
                    if (!bindings.TryGetValue(child.Motion, out var outputs))
                        bindings.Add(child.Motion, outputs = MotionAnalysis.Bindings(child.Motion));
                    foreach (var output in outputs)
                    {
                        if (output.type != typeof(SkinnedMeshRenderer) ||
                            !output.propertyName.StartsWith("blendShape.", StringComparison.Ordinal)) continue;
                        counts.TryGetValue(output, out int n);
                        counts[output] = n + 1;
                    }
                }
                foreach (var item in counts)
                    if (item.Value < tree.Children.Count) retained.Add(item.Key);
            }
            return retained;
        }

        internal static List<Transform> Resolve(Transform avatar, Transform root, string path,
            IReadOnlyDictionary<string, string> pathMap)
            => AnimatorBindingRoot.ResolvePath(avatar, root, path, pathMap);

        internal static List<Transform> ResolveHierarchy(Transform avatar, Transform root, string path,
            IReadOnlyDictionary<string, string> pathMap)
        {
            if (root == avatar && pathMap != null && pathMap.TryGetValue(path, out var mapped))
            {
                if (mapped == null) return new();
                path = mapped;
            }
            var current = new List<Transform> { root };
            if (string.IsNullOrEmpty(path)) return current;
            foreach (var part in path.Split('/'))
            {
                var next = new List<Transform>();
                foreach (var parent in current)
                    foreach (Transform child in parent)
                        if (child.name == part) next.Add(child);
                current = next;
                if (current.Count == 0) break;
            }
            return current;
        }

        internal static bool IsConstantZero(AnimationCurve curve)
            => MotionAnalysis.Constant(curve, out float value) && value == 0;

        internal static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }
}
