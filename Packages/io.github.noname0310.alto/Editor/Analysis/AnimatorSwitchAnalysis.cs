using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf.animator;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDKBase;

namespace Noname.AvatarTools.Analysis
{
    /// <summary>
    /// Read-only FX queries over the caller's virtual graph. All declared parameters
    /// remain externally writable. No optimization component or build pass is required.
    /// Re-query after mutating a controller.
    /// </summary>
    public static class AnimatorSwitchAnalysis
    {
        public sealed class Channel
        {
            internal readonly float Start;
            internal readonly IReadOnlyDictionary<VirtualClip, AnimationCurve> Curves;

            public Channel(float initial, IReadOnlyDictionary<VirtualClip, AnimationCurve> curves)
            {
                Start = initial;
                Curves = curves ?? throw new ArgumentNullException(nameof(curves));
            }
        }

        public static IReadOnlyCollection<VirtualClip> LiveClips(GameObject avatar, VirtualAnimatorController controller)
        {
            if (avatar == null) throw new ArgumentNullException(nameof(avatar));
            if (controller == null) throw new ArgumentNullException(nameof(controller));
            var result = AnimatorReachability.Analyze(avatar, new[] { controller }, controller.Parameters.Keys,
                                                      reuseFixedInputs: false);
            var live = result.Clips(controller);
            // Preserve controller order. Consumers use traversal order to assign channels.
            return controller.AllReachableNodes().OfType<VirtualClip>().Where(live.Contains).ToArray();
        }

        public static bool IsConstant(AnimationCurve curve, float expected) =>
            MotionAnalysis.Constant(curve, out float value, preserveZeroSign: false) && value == expected;

        /// <summary>
        /// Each gate is a conjunction of channels. Bit j of row i proves gates i and j
        /// cannot both be on, including entry, default states and every reachable pair.
        /// Unknown writers, blends and excessive state products retain both possibilities.
        /// With a prefix length, skip comparisons entirely outside that prefix.
        /// </summary>
        public static int[] ExclusivePairs(VirtualAnimatorController controller, IReadOnlyList<IReadOnlyList<Channel>> gates,
                                           IEnumerable<VirtualAnimatorController> controllers, int prefixLength = 32)
        {
            if (gates == null) throw new ArgumentNullException(nameof(gates));
            if (gates.Count > 32) throw new ArgumentOutOfRangeException(nameof(gates));
            if (prefixLength < 0 || prefixLength > 32) throw new ArgumentOutOfRangeException(nameof(prefixLength));
            var conflicts = new int[gates.Count];
            if (gates.Count < 2 || controller == null)
                return conflicts;
            var layers = controller.Layers.ToArray();
            if (layers.Any(l => l.SyncedLayerIndex >= 0))
                return conflicts;
            var controlled = new HashSet<int>();
            foreach (var graph in controllers.Append(controller).Distinct())
            {
                if (graph == null)
                    continue;
                foreach (var node in graph.AllReachableNodes())
                {
                    if (node is VirtualState state && HasControls(state.Behaviours, controlled) ||
                        node is VirtualStateMachine machine && HasControls(machine.Behaviours, controlled))
                        return conflicts;
                }
            }
            var writers = new Dictionary<VirtualClip, VirtualLayer>();
            foreach (var layer in layers)
                foreach (var clip in layer.AllReachableNodes().OfType<VirtualClip>())
                    writers[clip] = layer;
            var rules = new Dictionary<Channel, Rule>();
            foreach (var s in gates.SelectMany(g => g).Distinct())
            {
                VirtualLayer last = null;
                int index = -1;
                foreach (var clip in s.Curves.Keys)
                    if (writers.TryGetValue(clip, out var writer))
                    {
                        int i = Array.IndexOf(layers, writer);
                        if (i > index)
                            (index, last) = (i, writer);
                    }
                if (last == null || controlled.Contains(last.VirtualLayerIndex) || controlled.Contains(index))
                    continue;
                var rule = Rule.Read(last, s);
                if (rule != null)
                    rules.Add(s, rule);
            }
            for (int i = 0; i < gates.Count; i++)
                for (int j = 0; j < i && j < prefixLength; j++)
                {
                    if (!gates[i].Any(a => rules.TryGetValue(a, out var x) && gates[j].Any(b =>
                            a != b && !(a.Start > .5f && b.Start > .5f) &&
                            rules.TryGetValue(b, out var y) && Exclusive(controller, x, y))))
                        continue;
                    conflicts[i] |= 1 << j;
                    conflicts[j] |= 1 << i;
                }
            return conflicts;
        }

        internal static bool HasControls(IEnumerable<StateMachineBehaviour> behaviours, HashSet<int> controlled)
        {
            foreach (var b in behaviours)
            {
                if (b is VRC_PlayableLayerControl playable && playable.layer == VRC_PlayableLayerControl.BlendableLayer.FX)
                    return true;
                if (b is VRC_AnimatorLayerControl layer && layer.playable == VRC_AnimatorLayerControl.BlendableLayer.FX)
                    controlled.Add(layer.layer);
            }
            return false;
        }

        private sealed class Rule
        {
            internal VirtualStateMachine Machine;
            internal readonly HashSet<VirtualState> Off = new();
            internal readonly List<AnimatorCondition> Tests = new();

            internal static Rule Read(VirtualLayer layer, Channel signal)
            {
                var sm = layer.StateMachine;
                if (layer.DefaultWeight != 1 || layer.AvatarMask != null ||
                    layer.BlendingMode != AnimatorLayerBlendingMode.Override ||
                    sm?.DefaultState == null || sm.StateMachines.Count != 0 || sm.States.Count > 16 ||
                    sm.AnyStateTransitions.Count != 0 || sm.Behaviours.Count != 0)
                    return null;
                var rule = new Rule { Machine = sm };
                var states = new HashSet<VirtualState>(sm.States.Select(s => s.State));
                if (!states.Contains(sm.DefaultState))
                    return null;
                foreach (var t in sm.EntryTransitions)
                {
                    if (t.Mute || t.Solo || t.IsExit || !states.Contains(t.DestinationState))
                        return null;
                    rule.Tests.AddRange(t.Conditions);
                }
                foreach (var state in states)
                {
                    if (state == null || state.Behaviours.Count != 0)
                        return null;
                    // Missing bindings, trees and varying curves may be visible.
                    if (state.Motion is VirtualClip clip && signal.Curves.TryGetValue(clip, out var curve) &&
                        IsConstant(curve, 0))
                        rule.Off.Add(state);
                    foreach (var t in state.Transitions)
                    {
                        if (t.Mute || t.Solo || t.Duration != 0 || t.ExitTime.HasValue ||
                            (!t.IsExit && !states.Contains(t.DestinationState)))
                            return null;
                        rule.Tests.AddRange(t.Conditions);
                    }
                }
                return rule.Off.Count == 0 ? null : rule;
            }

            internal VirtualState Enter(Dictionary<string, float> values)
            {
                foreach (var t in Machine.EntryTransitions)
                    if (Pass(t, values))
                        return t.DestinationState;
                return Machine.DefaultState;
            }

            internal VirtualState Step(VirtualState state, Dictionary<string, float> values)
            {
                foreach (var t in state.Transitions)
                    if (Pass(t, values))
                        return t.IsExit ? Enter(values) : t.DestinationState;
                return state;
            }

            private static bool Pass(VirtualTransitionBase edge, Dictionary<string, float> values)
            {
                foreach (var test in edge.Conditions)
                {
                    float x = values[test.parameter];
                    if (!(test.mode switch
                    {
                        AnimatorConditionMode.Greater => x > test.threshold,
                        AnimatorConditionMode.Less => x < test.threshold,
                        AnimatorConditionMode.If => x != 0,
                        AnimatorConditionMode.IfNot => x == 0,
                        _ => false
                    }))
                        return false;
                }
                return true;
            }
        }

        // One representative of each interval, plus the thresholds themselves.
        // Two adjacent floats have no midpoint. Preserve that fact for complementary
        // strict comparisons. Unsupported modes or a large product fall back to solving.
        private static bool Exclusive(VirtualAnimatorController controller, Rule a, Rule b)
        {
            var domains = new Dictionary<string, HashSet<float>>();
            foreach (var condition in a.Tests.Concat(b.Tests))
            {
                string name = condition.parameter;
                if (string.IsNullOrEmpty(name) || !controller.Parameters.TryGetValue(name, out var parameter))
                    return false;
                if (!domains.TryGetValue(name, out var domain))
                    domains.Add(name, domain = new HashSet<float>());
                if (parameter.type == AnimatorControllerParameterType.Bool &&
                    (condition.mode == AnimatorConditionMode.If || condition.mode == AnimatorConditionMode.IfNot))
                {
                    domain.Add(0);
                    domain.Add(1);
                }
                else if (parameter.type == AnimatorControllerParameterType.Float && float.IsFinite(condition.threshold) &&
                         (condition.mode == AnimatorConditionMode.Greater || condition.mode == AnimatorConditionMode.Less))
                {
                    float x = condition.threshold;
                    domain.Add(float.NegativeInfinity);
                    domain.Add(x);
                    domain.Add(x == 0 ? float.Epsilon :
                               BitConverter.Int32BitsToSingle(BitConverter.SingleToInt32Bits(x) + (x > 0 ? 1 : -1)));
                }
                else
                    return false;
            }

            var keys = domains.Keys.ToArray();
            int work = a.Machine.States.Count * b.Machine.States.Count;
            foreach (var key in keys)
            {
                if (domains[key].Count > 32768 / work)
                    return false;
                work *= domains[key].Count;
            }
            var values = new Dictionary<string, float>();
            var seen = new HashSet<(VirtualState, VirtualState)>();
            var pending = new Queue<(VirtualState, VirtualState)>();
            bool Visit(VirtualState x, VirtualState y)
            {
                if (!a.Off.Contains(x) && !b.Off.Contains(y))
                    return false;
                if (seen.Add((x, y)))
                    pending.Enqueue((x, y));
                return true;
            }

            bool Explore(int index, VirtualState x, VirtualState y)
            {
                if (index == keys.Length)
                    return x == null ? Visit(a.Enter(values), b.Enter(values))
                                     : Visit(a.Step(x, values), b.Step(y, values));
                string key = keys[index];
                foreach (float value in domains[key])
                {
                    values[key] = value;
                    if (!Explore(index + 1, x, y))
                        return false;
                }
                return true;
            }

            if (!Visit(a.Machine.DefaultState, b.Machine.DefaultState) || !Explore(0, null, null))
                return false;
            while (pending.Count > 0)
            {
                var (x, y) = pending.Dequeue();
                if (!Explore(0, x, y))
                    return false;
            }
            return true;
        }
    }
}
