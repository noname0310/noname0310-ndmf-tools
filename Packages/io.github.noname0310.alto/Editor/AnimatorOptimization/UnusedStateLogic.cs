using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.Analysis;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.AnimatorOptimization
{
    internal static class UnusedStateLogic
    {
        internal static void Apply(VirtualAnimatorController[] controllers,
            AnimatorOptimizationReport report, Func<VirtualClip, EditorCurveBinding, bool> observableBinding)
        {
            var defaults = new DefaultWriteAnalysis();
            // Snapshot ownership before rewriting any graph: a mutation must not
            // conceal an alias from a later layer's proof. Shared clips are safe;
            // only states and machines are mutated by this pass.
            var owners = new Dictionary<object, VirtualLayer>();
            var shared = new HashSet<object>();
            var synchronized = new HashSet<VirtualLayer>();
            foreach (var controller in controllers)
            {
                var syncSources = new HashSet<int>(controller.Layers.Select(l => l.SyncedLayerIndex));
                foreach (var layer in controller.Layers)
                {
                    if (syncSources.Contains(layer.VirtualLayerIndex)) synchronized.Add(layer);
                    foreach (var node in layer.AllReachableNodes())
                    {
                        if (!(node is VirtualState || node is VirtualStateMachine)) continue;
                        if (owners.TryGetValue(node, out var owner))
                        { if (owner != layer) shared.Add(node); }
                        else owners.Add(node, layer);
                    }
                }
            }
            foreach (var controller in controllers)
            foreach (var layer in controller.Layers)
            {
                if (layer.SyncedLayerIndex != -1 || layer.StateMachine == null) continue;
                var machine = layer.StateMachine;
                var nodes = layer.AllReachableNodes().ToArray();
                var states = nodes.OfType<VirtualState>().ToArray();
                var clips = nodes.OfType<VirtualClip>().ToArray();
                var initial = machine.DefaultState;
                // A default can reference a descendant state. Ownership follows the
                // containment tree, not transition/default edges in AllReachableNodes.
                // https://docs.unity3d.com/2022.3/Documentation/Manual/NestedStateMachines.html
                // https://docs.unity3d.com/2022.3/Documentation/ScriptReference/Animations.AnimatorStateMachine-defaultState.html
                if (initial == null || !TryOwnedInitial(machine, initial, out var initialChild) || states.Length == 0 ||
                    states.Any(s => s.Behaviours.Count != 0) || nodes.OfType<VirtualStateMachine>().Any(s => s.Behaviours.Count != 0)) continue;
                // A synchronized consumer can override motions and behaviours:
                // no output in the source does not prove no output in consumers.
                // https://docs.unity3d.com/2022.3/Documentation/Manual/AnimationLayers.html
                if (synchronized.Contains(layer) || shared.Contains(initial) || shared.Contains(machine)) continue;
                // State/SM callbacks are observable even when all motions are empty;
                // interrupted transitions and synchronized layers also invoke them.
                // https://docs.unity3d.com/2022.3/Documentation/ScriptReference/StateMachineBehaviour.html
                if (clips.Any(c => c.IsMarkerClip || c.Legacy || c.AdditiveReferencePoseClip != null ||
                    MotionAnalysis.Source(c) == null || MotionAnalysis.Source(c).humanMotion || MotionAnalysis.Source(c).events.Length != 0 ||
                    c.GetFloatCurveBindings().Concat(c.GetObjectCurveBindings()).Any(b => observableBinding == null || observableBinding(c, b)))) continue;
                // Preserving an input preserves its value and observable consumers, not an
                // otherwise effect-free state graph. In particular, a shared empty clip must
                // not connect the control dependencies of unrelated layers.
                // Keep the state's implicit defaults while removing unobservable control flow.
                bool allOff = states.All(s => !s.WriteDefaultValues);
                bool uniformDefaults = defaults.Uniform(states);
                if (!allOff && !uniformDefaults) continue;
                // This layer has no effects, behaviours or preserved inputs. Its duration is
                // no longer observable once its transitions are removed. Reuse an ordinary
                // leaf to retain WD semantics without evaluating a dead Blend Tree.
                if (initial.Motion is VirtualBlendTree && (allOff || uniformDefaults))
                {
                    var leaf = MotionAnalysis.Clips(initial.Motion).FirstOrDefault();
                    if (leaf != null)
                    {
                        report.Trees += initial.Motion.AllReachableNodes().OfType<VirtualBlendTree>().Count();
                        initial.Motion = leaf;
                    }
                }
                int transitions = nodes.OfType<VirtualTransitionBase>().Count();
                if (states.Length == 1 && transitions == 0 && machine.StateMachines.Count == 0 &&
                    initial.TimeParameter == null && initial.SpeedParameter == null &&
                    initial.CycleOffsetParameter == null && initial.MirrorParameter == null) continue;
                report.States += states.Length - 1;
                report.Transitions += transitions;
                report.StateMachines++;
                initial.Transitions = initial.Transitions.Clear();
                initial.TimeParameter = initial.SpeedParameter = initial.CycleOffsetParameter = initial.MirrorParameter = null;
                // Promote the owned leaf only after proving the entire hierarchy
                // effect-free with uniform defaults. Keep its WD mode and the layer
                // identity; final layer removal separately checks external indices.
                machine.States = ImmutableList.Create(initialChild);
                machine.StateMachines = machine.StateMachines.Clear();
                machine.AnyStateTransitions = machine.AnyStateTransitions.Clear();
                machine.EntryTransitions = machine.EntryTransitions.Clear();
                machine.StateMachineTransitions = machine.StateMachineTransitions.Clear();
            }
        }

        private static bool TryOwnedInitial(VirtualStateMachine root, VirtualState initial,
            out VirtualStateMachine.VirtualChildState child)
        {
            child = default;
            var pending = new Stack<VirtualStateMachine>(); pending.Push(root);
            var visited = new HashSet<VirtualStateMachine>(); int matches = 0;
            while (pending.Count != 0)
            {
                var machine = pending.Pop();
                if (machine == null || !visited.Add(machine)) return false;
                foreach (var entry in machine.States)
                    if (entry.State == initial) { child = entry; if (++matches > 1) return false; }
                foreach (var entry in machine.StateMachines) pending.Push(entry.StateMachine);
            }
            return matches == 1;
        }
    }
}
