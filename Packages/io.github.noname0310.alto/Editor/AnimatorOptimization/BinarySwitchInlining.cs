using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.Analysis;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDKBase;

namespace Noname.AvatarTools.AnimatorOptimization
{
    // Intentional timing change: a relay normally reads the preceding Animator
    // evaluation. Only a total binary selector may follow the writer immediately.
    internal static class BinarySwitchInlining
    {
        internal static int Apply(GameObject avatar, VirtualAnimatorController[] controllers,
                                  IDictionary<object, VirtualAnimatorController> entries, IEnumerable<string> preserve)
        {
            if (entries == null || !entries.TryGetValue(VRCAvatarDescriptor.AnimLayerType.FX, out var fx) ||
                fx == null || !controllers.Contains(fx) || entries.Values.Count(v => v == fx) != 1) return 0;
            var layers = fx.Layers.ToArray();
            if (layers.Any(l => l.SyncedLayerIndex >= 0)) return 0;
            // Rule out ordinary two-state layers before scanning every clip and
            // serialized behaviour in the avatar. Keep the parsed selectors.
            var candidates = new List<(int index, Dictionary<EditorCurveBinding, float> on,
                Dictionary<EditorCurveBinding, float> off, HashSet<string> names)>();
            for (int i = 1; i < layers.Length; i++)
            {
                var layer = layers[i];
                if (layer.StateMachine?.States.Count == 2 &&
                    layer.StateMachine.States.All(s => s.State?.Motion is VirtualClip) &&
                    Selector(layer, out var on, out var off, out var names))
                    candidates.Add((i, on, off, names));
            }
            if (candidates.Count == 0) return 0;

            var graphs = controllers.Concat(entries.Values).Where(c => c != null).Distinct().ToArray();
            var guarded = BinaryClipAnalysis.NonPrivateInputs(avatar, graphs);
            guarded.UnionWith(preserve);
            var writers = new Dictionary<string, Dictionary<VirtualClip, AnimationCurve>>(StringComparer.Ordinal);
            var outputs = new Dictionary<(string path, string property), VirtualLayer>();
            var pinned = new HashSet<int>();
            int prefix = -1;
            foreach (var graph in graphs)
            {
                if (graph != fx) guarded.UnionWith(graph.Parameters.Keys);
                foreach (var layer in graph.Layers)
                foreach (var node in layer.AllReachableNodes())
                {
                    if (node is VirtualClip clip)
                    {
                        foreach (var binding in clip.GetFloatCurveBindings())
                        {
                            string name = binding.propertyName;
                            if (binding.type == typeof(Animator) && fx.Parameters.ContainsKey(name))
                            {
                                if (graph != fx || binding.path.Length != 0) guarded.Add(name);
                                if (!writers.TryGetValue(name, out var map)) writers[name] = map = new();
                                map[clip] = clip.GetFloatCurve(binding);
                            }
                            else if (Visual(binding))
                            {
                                var key = (binding.path, name);
                                if (!outputs.TryGetValue(key, out var owner)) outputs.Add(key, layer);
                                else if (owner != layer) outputs[key] = null;
                            }
                        }
                    }
                    var behaviours = node is VirtualState state ? state.Behaviours :
                                     node is VirtualStateMachine sm ? sm.Behaviours : null;
                    if (behaviours == null) continue;
                    foreach (var b in behaviours.OfType<VRC_AnimatorLayerControl>())
                    {
                        if (b.playable != VRC_AnimatorLayerControl.BlendableLayer.FX) continue;
                        if (graph == fx) pinned.Add(b.layer);
                        else prefix = Math.Max(prefix, b.layer);
                    }
                }
            }
            if (writers.Count == 0) return 0;
            var proof = new BinaryClipAnalysis(avatar, fx, graphs);
            var channels = new Dictionary<string, AnimatorSwitchAnalysis.Channel>();
            var remove = new HashSet<VirtualLayer>();
            foreach (var (index, on, off, names) in candidates)
            {
                var layer = layers[index];
                if (index <= prefix || pinned.Contains(layer.VirtualLayerIndex) || pinned.Contains(index)) continue;
                var inputs = new List<AnimatorSwitchAnalysis.Channel>();
                foreach (string name in names)
                {
                    if (guarded.Contains(name) || !writers.TryGetValue(name, out var curves) ||
                        !fx.Parameters.TryGetValue(name, out var parameter) ||
                        parameter.type != AnimatorControllerParameterType.Float ||
                        parameter.defaultFloat != 0 && parameter.defaultFloat != 1) break;
                    if (!channels.TryGetValue(name, out var channel))
                        channels[name] = channel = new AnimatorSwitchAnalysis.Channel(parameter.defaultFloat, curves);
                    inputs.Add(channel);
                }
                if (inputs.Count != names.Count || !proof.TryPlan(inputs, out var placement)) continue;
                if (on.Keys.Any(k => !outputs.TryGetValue((k.path, k.propertyName), out var owner) ||
                                     owner != layer)) continue;
                foreach (var target in placement)
                foreach (var output in target.Value ? on : off)
                    target.Key.SetFloatCurve(output.Key, new AnimationCurve(new Keyframe(0, output.Value)));
                remove.Add(layer);
            }
            if (remove.Count == 0) return 0;
            fx.RemoveLayers(remove.Contains);
            return layers.Length - fx.Layers.Count();
        }

        private static bool Selector(VirtualLayer layer, out Dictionary<EditorCurveBinding, float> on,
                                     out Dictionary<EditorCurveBinding, float> off, out HashSet<string> names)
        {
            on = off = null;
            names = new HashSet<string>(StringComparer.Ordinal);
            var sm = layer.StateMachine;
            if (layer.DefaultWeight != 1 || layer.AvatarMask != null || layer.IKPass ||
                layer.BlendingMode != AnimatorLayerBlendingMode.Override || sm.Behaviours.Count != 0 ||
                sm.StateMachines.Count != 0 || sm.EntryTransitions.Count != 0 || sm.AnyStateTransitions.Count != 0 ||
                !sm.States.Any(s => s.State == sm.DefaultState)) return false;
            var a = sm.States[0].State;
            var b = sm.States[1].State;
            if (a == b || a.Behaviours.Count != 0 || b.Behaviours.Count != 0 ||
                !a.WriteDefaultValues || !b.WriteDefaultValues) return false;
            if (!EnableEdge(a, b)) (a, b) = (b, a);
            if (!EnableEdge(a, b)) return false;
            foreach (var test in a.Transitions[0].Conditions)
                if (string.IsNullOrEmpty(test.parameter) || !names.Add(test.parameter)) return false;
            var release = new HashSet<string>(StringComparer.Ordinal);
            foreach (var edge in b.Transitions)
                if (!Edge(edge, a, AnimatorConditionMode.Less) || edge.Conditions.Count != 1 ||
                    !release.Add(edge.Conditions[0].parameter)) return false;
            return names.SetEquals(release) && Values((VirtualClip)b.Motion, out on) &&
                   Values((VirtualClip)a.Motion, out off) && on.Count == off.Count && on.Keys.All(off.ContainsKey);
        }

        private static bool EnableEdge(VirtualState a, VirtualState b) =>
            a.Transitions.Count == 1 && Edge(a.Transitions[0], b, AnimatorConditionMode.Greater);

        private static bool Edge(VirtualStateTransition edge, VirtualState to, AnimatorConditionMode mode) =>
            !edge.Mute && !edge.Solo && !edge.IsExit && !edge.ExitTime.HasValue && edge.Duration == 0 &&
            edge.DestinationState == to && edge.Conditions.Count > 0 &&
            edge.Conditions.All(c => c.mode == mode && c.threshold > 0 && c.threshold < 1);

        private static bool Visual(EditorCurveBinding binding) =>
            binding.type == typeof(SkinnedMeshRenderer) && binding.propertyName.StartsWith("blendShape.", StringComparison.Ordinal) ||
            binding.type == typeof(GameObject) && binding.propertyName == "m_IsActive" ||
            typeof(Renderer).IsAssignableFrom(binding.type) && binding.propertyName == "m_Enabled";

        private static bool Values(VirtualClip clip, out Dictionary<EditorCurveBinding, float> result)
        {
            result = new();
            var source = MotionAnalysis.Source(clip);
            if (clip.IsMarkerClip || clip.Legacy || clip.AdditiveReferencePoseClip != null || source == null ||
                source.humanMotion || source.events.Length != 0 || clip.GetObjectCurveBindings().Any()) return false;
            foreach (var binding in clip.GetFloatCurveBindings())
            {
                if (!Visual(binding) || !MotionAnalysis.Constant(clip.GetFloatCurve(binding), out float value) ||
                    !result.TryAdd(binding, value)) return false;
            }
            return result.Count != 0;
        }
    }
}
