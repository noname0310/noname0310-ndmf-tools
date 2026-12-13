using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf.animator;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using Noname.AvatarTools.Expressions;
using VRC.SDK3.Avatars.Components;
using Channel = Noname.AvatarTools.Analysis.AnimatorSwitchAnalysis.Channel;

namespace Noname.AvatarTools.Analysis
{
    /// <summary>
    /// Proves when a new output can follow a set of binary clip writers in
    /// the same evaluation. Only returns a placement plan; the caller owns
    /// the output and decides whether to write the new curves.
    /// </summary>
    public sealed class BinaryClipAnalysis
    {
        private readonly VirtualAnimatorController controller;
        private readonly VirtualLayer[] layers;
        private readonly Dictionary<VirtualClip, int> owner = new();
        private readonly HashSet<int> controlled = new();
        private readonly Dictionary<Channel, Source> sources = new();
        private readonly GameObject avatar;
        private readonly VirtualAnimatorController[] graphs;
        private HashSet<string> external;
        private readonly Dictionary<string, bool> unitWeights = new(StringComparer.Ordinal);
        private readonly bool unavailable;

        private sealed class Source
        {
            internal int Base;
            internal readonly HashSet<VirtualClip> On = new(), Off = new();
        }

        /// <summary>Supply all playable controllers to detect shared clips and layer controls.</summary>
        public BinaryClipAnalysis(GameObject avatar, VirtualAnimatorController controller,
                                  IEnumerable<VirtualAnimatorController> controllers)
        {
            this.controller = controller ?? throw new ArgumentNullException(nameof(controller));
            layers = controller.Layers.ToArray();
            this.avatar = avatar;
            graphs = controllers.Append(controller).Where(c => c != null).Distinct().ToArray();
            if (layers.Any(l => l.SyncedLayerIndex >= 0))
            {
                unavailable = true;
                return;
            }
            var foreign = new HashSet<VirtualClip>();
            foreach (var graph in graphs)
            {
                foreach (var node in graph.AllReachableNodes())
                {
                    if (graph != controller && node is VirtualClip clip)
                        foreign.Add(clip);
                    var behaviours = node is VirtualState s ? s.Behaviours :
                                     node is VirtualStateMachine sm ? sm.Behaviours : null;
                    if (behaviours != null && AnimatorSwitchAnalysis.HasControls(behaviours, controlled))
                    {
                        unavailable = true;
                        return;
                    }
                }
            }
            for (int i = 0; i < layers.Length; i++)
                foreach (var clip in layers[i].AllReachableNodes().OfType<VirtualClip>().Distinct())
                    owner[clip] = foreign.Contains(clip) || owner.ContainsKey(clip) ? -1 : i;
        }

        /// <summary>True if copying an existing scalar track to another renderer
        /// in the same controller cannot cross an avatar mask or shared clip.</summary>
        public bool CanRetarget(IEnumerable<VirtualClip> clips)
        {
            if (unavailable) return false;
            foreach (var clip in clips)
            {
                if (!owner.TryGetValue(clip, out int i) || i < 0) return false;
                var layer = layers[i];
                if (layer.AvatarMask != null || layer.IKPass || layer.BlendingMode != AnimatorLayerBlendingMode.Override ||
                    layer.DefaultWeight != 1 || controlled.Contains(i) || controlled.Contains(layer.VirtualLayerIndex))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// For a conjunction, true clips provide full weight and false clips
        /// suppress it. An optional continuous source replaces the constant
        /// true value. Earlier suppressors need a caller-owned override batch.
        /// </summary>
        public bool TryPlan(IEnumerable<Channel> gates, out IReadOnlyDictionary<VirtualClip, bool> placement,
                            IReadOnlyCollection<VirtualClip> continuousSource = null, GeneratedSwitchOverrides overrides = null)
        {
            placement = null;
            if (unavailable) return false;
            var plan = new Dictionary<VirtualClip, bool>();
            Source first = null;
            foreach (var gate in gates)
            {
                if (!sources.TryGetValue(gate, out var src))
                    sources.Add(gate, src = Analyze(gate));
                if (src == null) return false;
                if (first == null) first = src;
                else if (!src.On.SetEquals(first.On) || src.Base != first.Base) return false;
                foreach (var clip in src.Off) plan[clip] = false;
            }
            if (first == null) return false;
            if (continuousSource != null)
            {
                int last = -1;
                foreach (var clip in continuousSource)
                {
                    if (!owner.TryGetValue(clip, out int i) || i < 0) return false;
                    last = Math.Max(i, last);
                }
                if (last < 0) return false;
                var early = plan.Keys.Where(c => owner[c] <= last).ToArray();
                foreach (var clip in early)
                    if (overrides == null || !overrides.CanReplay(controller, layers[owner[clip]])) return false;
                foreach (var clip in early)
                {
                    plan.Remove(clip);
                    plan.Add(overrides.Target(layers[owner[clip]], clip), false);
                }
                foreach (var clip in continuousSource)
                    plan[clip] = true;
            }
            else
                foreach (var clip in first.On)
                    if (!plan.TryAdd(clip, true)) return false;
            placement = plan;
            return true;
        }
        private Source Analyze(Channel channel)
        {
            // Walk only contributing layers, from the final writer to the
            // first complete assignment. A WD On omission exposes the lower
            // writer. A WD Off omission may retain a previous value.
            var indices = new SortedSet<int>();
            foreach (var clip in channel.Curves.Keys)
            {
                if (!owner.TryGetValue(clip, out int i) || i < 0) return null;
                indices.Add(i);
            }
            var src = new Source();
            foreach (int i in indices.Reverse())
            {
                var layer = layers[i];
                var sm = layer.StateMachine;
                if (controlled.Contains(i) || controlled.Contains(layer.VirtualLayerIndex) ||
                    layer.DefaultWeight != 1 || layer.IKPass || layer.AvatarMask != null ||
                    layer.BlendingMode != AnimatorLayerBlendingMode.Override ||
                    sm?.DefaultState == null || sm.StateMachines.Count > 0 || sm.Behaviours.Count > 0 ||
                    sm.AnyStateTransitions.Count > 0 ||
                    sm.EntryTransitions.Any(t => !Local(t, sm))) return null;
                bool partial = false;
                int before = src.On.Count;
                foreach (var child in sm.States)
                {
                    var state = child.State;
                    if (state == null || state.Behaviours.Count != 0 ||
                        state.Transitions.Any(t => t.Duration != 0 || !Local(t, sm))) return null;
                    var clip = SingleClip(state.Motion);
                    if (clip == null || clip.IsMarkerClip || clip.Legacy || clip.AdditiveReferencePoseClip != null)
                        return null;
                    if (!channel.Curves.TryGetValue(clip, out var curve))
                    {
                        if (!state.WriteDefaultValues) return null;
                        partial = true;
                        continue;
                    }
                    if (AnimatorSwitchAnalysis.IsConstant(curve, 0)) src.Off.Add(clip);
                    else if (AnimatorSwitchAnalysis.IsConstant(curve, 1)) src.On.Add(clip);
                    else return null;
                }
                if (!partial)
                {
                    src.Base = i;
                    return src.On.Count == 0 ? null : src;
                }
                if (src.On.Count != before) return null;
            }
            return null;
        }

        private static bool Local(VirtualTransitionBase edge, VirtualStateMachine sm) =>
            edge.IsExit || sm.States.Any(s => s.State == edge.DestinationState);

        private VirtualClip SingleClip(VirtualMotion motion)
        {
            if (motion is VirtualClip clip) return clip;
            if (motion is not VirtualBlendTree tree || tree.BlendType != BlendTreeType.Direct ||
                tree.Children.Count != 1 || tree.Children[0].Motion is not VirtualClip only) return null;
            string weight = tree.Children[0].DirectBlendParameter;
            if (string.IsNullOrEmpty(weight) || !controller.Parameters.TryGetValue(weight, out var p) ||
                p.type != AnimatorControllerParameterType.Float || p.defaultFloat != 1) return null;
            if (!unitWeights.TryGetValue(weight, out bool fixedWeight))
                unitWeights.Add(weight, fixedWeight = IsPrivateConstant(weight));
            return fixedWeight ? only : null;
        }

        private bool IsPrivateConstant(string weight)
        {
            external ??= NonPrivateInputs(avatar, graphs);
            if (external.Contains(weight) || graphs.Any(g => g != controller && g.Parameters.ContainsKey(weight)))
                return false;
            foreach (var graph in graphs)
                foreach (var c in graph.AllReachableNodes().OfType<VirtualClip>())
                    if (c.GetFloatCurveBindings().Any(b => b.type == typeof(Animator) && b.propertyName == weight))
                        return false;
            return true;
        }

        internal static HashSet<string> NonPrivateInputs(GameObject avatar, VirtualAnimatorController[] graphs)
        {
            var names = new HashSet<string>(graphs.SelectMany(c => c.Parameters.Keys), StringComparer.Ordinal);
            var external = ExternalParameterAccess.Collect();
            var keep = new HashSet<string>(AnimatorReachability.BuiltIns, StringComparer.Ordinal);
            keep.UnionWith(AvatarParameterInputs.ExternalNames(avatar));
            keep.UnionWith(ExpressionMenuOptimizer.Menus(avatar.GetComponent<VRCAvatarDescriptor>()?.expressionsMenu)
                .SelectMany(m => m.controls ?? new()).SelectMany(ExpressionMenuOptimizer.Parameters));
            keep.UnionWith(names.Where(n => external.IsRead(n) || external.IsWritten(n)));
            // SDK parameter drivers and editor integrations can supply values
            // outside ordinary curves. Do not infer constants for their inputs.
            var nodes = graphs.SelectMany(c => c.AllReachableNodes()).Distinct().ToArray();
            foreach (var behaviour in nodes.OfType<VirtualState>().SelectMany(s => s.Behaviours)
                .Concat(nodes.OfType<VirtualStateMachine>().SelectMany(s => s.Behaviours)).Distinct())
            {
                if (behaviour == null) continue;
                using var serialized = new SerializedObject(behaviour);
                var property = serialized.GetIterator();
                while (property.Next(true))
                    if (property.propertyType == SerializedPropertyType.String && names.Contains(property.stringValue))
                        keep.Add(property.stringValue);
            }
            return keep;
        }
    }
}
