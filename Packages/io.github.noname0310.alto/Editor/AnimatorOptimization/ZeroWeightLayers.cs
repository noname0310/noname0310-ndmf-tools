using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.Analysis;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDKBase;
using Tracking = VRC.SDKBase.VRC_AnimatorTrackingControl.TrackingType;

namespace Noname.AvatarTools.AnimatorOptimization
{
    // An Animator Layer Control makes its owner and target inseparable for this
    // proof. Removing just the target would leave a live control with a stale index.
    internal static class ZeroWeightLayers
    {
        internal static HashSet<VirtualLayer> Find(VirtualLayer[] layers, Func<int, bool> eligible,
            string playable, VirtualAnimatorController[] controllers, AnimatorReachability analysis)
        {
            var candidates = new HashSet<VirtualLayer>();
            for (int i = 1; i < layers.Length; i++)
                if (eligible(i) && layers[i].DefaultWeight == 0) candidates.Add(layers[i]);
            if (candidates.Count == 0) return candidates;

            var indices = new Dictionary<int, VirtualLayer>();
            foreach (var layer in layers)
                if (!indices.TryAdd(layer.VirtualLayerIndex, layer)) return new HashSet<VirtualLayer>();
            var links = new Dictionary<VirtualLayer, List<VirtualLayer>>();
            var owners = new Dictionary<StateMachineBehaviour, VirtualLayer>();
            var retained = new Queue<VirtualLayer>();
            var requiredTracking = new Dictionary<VirtualLayer, int>();
            int guaranteed = 0, conflicting = 0;
            var anchors = new List<VirtualLayer>();
            var muscles = new Lazy<HashSet<string>>(() => RetainedMuscles(anchors, controllers));

            void Keep(VirtualLayer layer)
            {
                if (candidates.Remove(layer)) retained.Enqueue(layer);
            }

            void Link(VirtualLayer from, VirtualLayer to)
            {
                if (!links.TryGetValue(from, out var adjacent)) links.Add(from, adjacent = new List<VirtualLayer>());
                adjacent.Add(to);
            }

            // A surviving control, even in an unreachable state, must keep its
            // addressed layer. A reachable control also has to preserve weight zero.
            void Inspect(VirtualLayer owner, StateMachineBehaviour behaviour, bool reachable, bool oneShot)
            {
                if (behaviour == null) { Keep(owner); return; }
                if (owners.TryGetValue(behaviour, out var other) && other != owner)
                {
                    Keep(other);
                    Keep(owner);
                }
                else owners[behaviour] = owner;

                if (behaviour is VRCAnimatorLayerControl control)
                {
                    if (control.playable.ToString() != playable || !indices.TryGetValue(control.layer, out var target))
                    {
                        if (reachable) Keep(owner);
                        return;
                    }
                    if (target != owner)
                    {
                        Link(owner, target);
                        Link(target, owner);
                    }
                    if (reachable && (control.goalWeight != 0 || !MotionAnalysis.Finite(control.blendDuration) ||
                        control.blendDuration < 0 || !string.IsNullOrEmpty(control.debugString))) Keep(owner);
                    return;
                }
                if (!reachable) return;
                if (behaviour is VRCAnimatorTrackingControl tracking)
                {
                    int mask = Channels(tracking, out int conflicts);
                    conflicting |= conflicts;
                    if (oneShot && mask != 0 && conflicts == 0 && string.IsNullOrEmpty(tracking.debugString))
                    {
                        requiredTracking.TryGetValue(owner, out var previous);
                        requiredTracking[owner] = previous | mask;
                        return;
                    }
                }
                // Weight does not suppress SDK callbacks (Drivers, audio, tracking, etc.).
                Keep(owner);
            }

            foreach (var layer in layers)
            {
                bool candidate = candidates.Contains(layer);
                if (!candidate) retained.Enqueue(layer);
                var machine = layer.StateMachine;
                var nodes = layer.AllReachableNodes().ToArray();
                bool anchor = (layer == layers[0] || layer.DefaultWeight > 0) && layer.SyncedLayerIndex < 0 &&
                    machine?.DefaultState != null && analysis.IsReachable(machine.DefaultState) &&
                    machine.EntryTransitions.Count == 0;
                bool oneShot = candidate && machine?.DefaultState != null &&
                    !nodes.OfType<VirtualTransitionBase>().Any();
                if (candidate && (machine?.DefaultState == null || !analysis.IsReachable(machine.DefaultState))) Keep(layer);

                int common = -1;
                foreach (var state in nodes.OfType<VirtualState>())
                {
                    bool reachable = analysis.IsReachable(state);
                    int writes = 0;
                    foreach (var behaviour in state.Behaviours)
                    {
                        Inspect(layer, behaviour, reachable, oneShot && state == machine.DefaultState);
                        if (anchor && reachable && behaviour is VRCAnimatorTrackingControl tracking)
                            writes |= Channels(tracking, out _);
                    }
                    if (reachable) common &= writes;
                }
                if (anchor && common != -1)
                {
                    guaranteed |= common;
                    anchors.Add(layer);
                }

                foreach (var m in nodes.OfType<VirtualStateMachine>())
                    foreach (var b in m.Behaviours) Inspect(layer, b, analysis.IsReachable(m), false);
                foreach (var behaviours in layer.SyncedLayerBehaviourOverrides.Values)
                    foreach (var b in behaviours) Inspect(layer, b, true, false);
            }

            // Only discard startup Tracking already written by a retained layer
            // in *every* reachable state of the same playable. A later re-entry
            // could undo another playable's temporary override, e.g. during AFK.
            // https://creators.vrchat.com/avatars/state-behaviors/#animator-tracking-control
            foreach (var pair in requiredTracking)
                if ((pair.Value & (~guaranteed | conflicting)) != 0) Keep(pair.Key);
            foreach (var layer in candidates.ToArray())
                if (!OnlyPoseCurves(layer, muscles)) Keep(layer);

            while (retained.Count > 0)
                if (links.TryGetValue(retained.Dequeue(), out var adjacent))
                    foreach (var layer in adjacent) Keep(layer);
            return candidates;
        }

        private static int Channels(VRCAnimatorTrackingControl control, out int conflicts)
        {
            int writes = 0, other = 0;
            void Add(Tracking value, int bit)
            {
                if (value == Tracking.Tracking) writes |= bit;
                else if (value != Tracking.NoChange) other |= bit;
            }
            Add(control.trackingHead, 1 << 0);
            Add(control.trackingLeftHand, 1 << 1);
            Add(control.trackingRightHand, 1 << 2);
            Add(control.trackingHip, 1 << 3);
            Add(control.trackingLeftFoot, 1 << 4);
            Add(control.trackingRightFoot, 1 << 5);
            Add(control.trackingLeftFingers, 1 << 6);
            Add(control.trackingRightFingers, 1 << 7);
            Add(control.trackingEyes, 1 << 8);
            Add(control.trackingMouth, 1 << 9);
            conflicts = other;
            return writes;
        }

        private static readonly Lazy<HashSet<string>> Muscles = new Lazy<HashSet<string>>(() =>
            new HashSet<string>(HumanTrait.MuscleName, StringComparer.Ordinal));

        private static bool IsMuscle(string property)
        {
            // Unity's finger bindings use e.g. "LeftHand.Index.1 Stretched"
            // for the HumanTrait muscle "Left Index 1 Stretched".
            if (property.StartsWith("LeftHand.", StringComparison.Ordinal) ||
                property.StartsWith("RightHand.", StringComparison.Ordinal))
                property = property.Replace("Hand.", " ").Replace('.', ' ');
            return Muscles.Value.Contains(property);
        }

        // Most controllers only animate object properties. Visit retained clips
        // on demand when a candidate actually contains humanoid channels.
        private static HashSet<string> RetainedMuscles(IEnumerable<VirtualLayer> anchors,
            VirtualAnimatorController[] controllers)
        {
            var covered = new HashSet<string>(StringComparer.Ordinal);
            foreach (var layer in anchors)
            foreach (var clip in layer.AllReachableNodes().OfType<VirtualClip>())
            {
                var source = MotionAnalysis.Source(clip);
                if (source == null || !source.humanMotion) continue;
                foreach (var binding in clip.GetFloatCurveBindings())
                    if (binding.type == typeof(Animator) && binding.path == "" && IsMuscle(binding.propertyName))
                        covered.Add(binding.propertyName);
            }
            foreach (var controller in controllers) covered.ExceptWith(controller.Parameters.Keys);
            return covered;
        }

        private static bool OnlyPoseCurves(VirtualLayer layer, Lazy<HashSet<string>> covered)
        {
            foreach (var clip in layer.AllReachableNodes().OfType<VirtualClip>())
            {
                var source = MotionAnalysis.Source(clip);
                if (clip.IsMarkerClip || clip.Legacy || clip.AdditiveReferencePoseClip != null ||
                    source == null || source.events.Length != 0) return false;
                bool human = source.humanMotion, hasMuscle = false;
                foreach (var binding in clip.GetFloatCurveBindings())
                {
                    if (binding.type != typeof(Animator)) continue;
                    // Keep parameter curves, root motion and any muscle whose
                    // controller-wide default binding would disappear with us.
                    if (!human || binding.path != "" || !covered.Value.Contains(binding.propertyName)) return false;
                    hasMuscle = true;
                }
                if ((human && !hasMuscle) || clip.GetObjectCurveBindings().Any(b => b.type == typeof(Animator))) return false;
            }
            return true;
        }
    }
}
