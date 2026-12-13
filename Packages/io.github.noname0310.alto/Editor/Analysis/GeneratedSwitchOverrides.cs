using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using nadena.dev.ndmf.animator;
using UnityEngine;

namespace Noname.AvatarTools.Analysis
{
    /// <summary>
    /// A batch of new, caller-owned curves gated by earlier switch layers.
    /// Replays only the transition graph at the end of the controller. Each
    /// source switch is shared by every output that needs its suppression.
    /// </summary>
    public sealed class GeneratedSwitchOverrides
    {
        private readonly Dictionary<VirtualLayer, Dictionary<VirtualClip, VirtualClip>> pending = new();
        private readonly HashSet<VirtualLayer> checkedLayers = new();
        private readonly VirtualAnimatorController controller;
        private bool emitted;

        public GeneratedSwitchOverrides(VirtualAnimatorController controller) =>
            this.controller = controller ?? throw new ArgumentNullException(nameof(controller));

        // Called only for complete, isolated binary sources accepted by BinaryClipAnalysis.
        internal bool CanReplay(VirtualAnimatorController owner, VirtualLayer layer)
        {
            if (owner != controller || emitted) return false;
            if (checkedLayers.Contains(layer)) return true;
            bool Supported(VirtualTransitionBase edge) => !edge.Solo && !edge.Mute &&
                edge.Conditions.All(c => !string.IsNullOrEmpty(c.parameter) &&
                    controller.Parameters.TryGetValue(c.parameter, out var p) &&
                    p.type != AnimatorControllerParameterType.Trigger);
            var sm = layer.StateMachine;
            if (!sm.EntryTransitions.All(Supported) || !sm.States.Any(s => s.State == sm.DefaultState))
                return false;
            var states = new HashSet<VirtualState>();
            foreach (var child in sm.States)
            {
                var s = child.State;
                if (!states.Add(s) || !s.WriteDefaultValues || s.Motion is not VirtualClip ||
                    s.Transitions.Any(t => t.ExitTime.HasValue || !Supported(t))) return false;
            }
            checkedLayers.Add(layer);
            return true;
        }

        internal VirtualClip Target(VirtualLayer layer, VirtualClip source)
        {
            if (!pending.TryGetValue(layer, out var clips)) pending[layer] = clips = new();
            if (!clips.TryGetValue(source, out var target))
                clips.Add(source, target = VirtualClip.Create(source.Name + " (Override)"));
            return target;
        }

        /// <summary>Add the requested override layers after all existing writers.</summary>
        public int Emit(string label)
        {
            if (emitted) throw new InvalidOperationException("Overrides were already emitted.");
            emitted = true;
            foreach (var pair in pending)
            {
                var source = pair.Key.StateMachine;
                var layer = controller.AddLayer(new LayerPriority(int.MaxValue), label + " / " + pair.Key.Name);
                layer.DefaultWeight = 1;
                var sm = layer.StateMachine;
                var states = new Dictionary<VirtualState, VirtualState>();
                var empty = VirtualClip.Create("Pass through");
                foreach (var item in source.States)
                {
                    var s = item.State;
                    var motion = pair.Value.TryGetValue((VirtualClip)s.Motion, out var replacement) ? replacement : empty;
                    var copy = sm.AddState(s.Name, motion, item.Position);
                    copy.WriteDefaultValues = true;
                    states.Add(s, copy);
                }
                sm.DefaultState = states[source.DefaultState];
                VirtualTransitionBase Copy(VirtualTransitionBase edge)
                {
                    var clone = edge.Clone();
                    if (edge.IsExit) clone.SetExitDestination();
                    else clone.SetDestination(states[edge.DestinationState]);
                    return clone;
                }
                sm.EntryTransitions = source.EntryTransitions.Select(t => (VirtualTransition)Copy(t)).ToImmutableList();
                foreach (var entry in states)
                    entry.Value.Transitions = entry.Key.Transitions.Select(t => (VirtualStateTransition)Copy(t))
                        .ToImmutableList();
            }
            return pending.Count;
        }
    }
}
