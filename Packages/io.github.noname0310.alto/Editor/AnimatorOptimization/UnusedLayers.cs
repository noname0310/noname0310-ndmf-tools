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
    // Design references: AAO 1.9.20 RemoveMeaninglessLayer and NDMF 1.14.8
    // GlobalTransformations.RemoveEmptyLayers. This independently implemented proof also
    // handles ordinary empty states. It runs only after all SDK generators have finished.
    internal static class UnusedLayers
    {
        internal static void Apply(VirtualAnimatorController[] controllers, AnimatorOptimizationReport report,
            Func<VirtualClip, EditorCurveBinding, bool> observable,
            IDictionary<object, VirtualAnimatorController> entries, AnimatorReachability analysis = null)
        {
            if (observable == null) return;
            var ownersToInspect = entries?.Values.Distinct().ToArray() ?? controllers;
            var byController = ownersToInspect.ToDictionary(c => c, c => c.AllReachableNodes().OfType<VirtualState>().SelectMany(s => s.Behaviours)
                .Concat(c.AllReachableNodes().OfType<VirtualStateMachine>().SelectMany(s => s.Behaviours))
                .OfType<VRC_AnimatorLayerControl>().Distinct().ToArray());
            var controls = byController.Values.SelectMany(c => c).ToArray();
            if (controls.Length != 0 && entries == null) return;
            bool knownEffects = analysis != null && analysis.FallbackReason == null &&
                UnreachableBindingCoverage.HasKnownBehaviourEffects(ownersToInspect);
            foreach (var controller in controllers)
            {
                var layers = controller.Layers.ToArray();
                var remove = new HashSet<VirtualLayer>();
                var synced = new HashSet<int>(layers.Where(l => l.SyncedLayerIndex >= 0).Select(l => l.SyncedLayerIndex));
                var keep = new HashSet<int>(synced);
                int prefix = 0; // Unity gives the first layer special weight semantics.
                // SDK controls address an index within a playable, and base-layer
                // weight is fixed. Keep referenced indices or their entire prefix
                // where the binding system cannot relocate cross-playable controls.
                // https://creators.vrchat.com/avatars/state-behaviors/#animator-layer-controller
                if (controls.Length != 0)
                {
                    var owners = entries.Where(e => e.Value == controller).Select(e => e.Key).ToArray();
                    if (owners.Length != 1 || owners[0] is not VRCAvatarDescriptor.AnimLayerType type || type == VRCAvatarDescriptor.AnimLayerType.Additive) continue;
                    foreach (var source in entries)
                    foreach (var control in byController[source.Value])
                    {
                        if (control.playable.ToString() != type.ToString()) continue;
                        if (source.Key is VRCAvatarDescriptor.AnimLayerType owner && owner == type)
                            keep.Add(control.layer); // NDMF virtualizes references within this playable.
                        else
                            // Cross-playable controls retain physical indices in NDMF. Keep the
                            // entire prefix so a different playable's index cannot shift.
                            prefix = Math.Max(prefix, control.layer);
                    }
                }
                for (int i = 1; i < layers.Length; i++)
                {
                    var layer = layers[i];
                    if (i <= prefix || synced.Contains(layer.VirtualLayerIndex) || layer.SyncedLayerIndex >= 0 || layer.IKPass ||
                        layer.BlendingMode != AnimatorLayerBlendingMode.Override || layer.StateMachine == null) continue;
                    if (knownEffects && PermanentlyZero(controller, layer, entries, byController, analysis))
                    {
                        remove.Add(layer);
                        continue;
                    }
                    if (keep.Contains(layer.VirtualLayerIndex) || layer.AvatarMask != null) continue;
                    var nodes = layer.AllReachableNodes().ToArray();
                    var states = nodes.OfType<VirtualState>().ToArray();
                    if (states.Length != 1 || states[0] != layer.StateMachine.DefaultState ||
                        nodes.OfType<VirtualTransitionBase>().Any() || nodes.OfType<VirtualStateMachine>().Count() != 1 ||
                        !states[0].WriteDefaultValues || states[0].Behaviours.Count != 0 || layer.StateMachine.Behaviours.Count != 0 ||
                        states[0].Motion is not VirtualClip clip) continue;
                    var sourceClip = MotionAnalysis.Source(clip);
                    if (clip.IsMarkerClip || clip.Legacy || clip.AdditiveReferencePoseClip != null || sourceClip == null ||
                        sourceClip.humanMotion || sourceClip.events.Length != 0 ||
                        clip.GetFloatCurveBindings().Concat(clip.GetObjectCurveBindings()).Any(b => observable(clip, b))) continue;
                    // Empty additive motions and WD-Off layers can retain/contribute a
                    // previous pose. Only ordinary WD-On overrides satisfy this proof.
                    remove.Add(layer);
                }
                // NDMF's bulk API also removes layers cloned without a priority lookup.
                // Count completed mutations so dependency convergence cannot retry forever.
                if (remove.Count == 0) continue;
                controller.RemoveLayers(remove.Contains);
                report.Layers += layers.Length - controller.Layers.Count();
            }
        }

        private static bool PermanentlyZero(VirtualAnimatorController controller, VirtualLayer layer,
            IDictionary<object, VirtualAnimatorController> entries,
            IDictionary<VirtualAnimatorController, VRC_AnimatorLayerControl[]> controls, AnimatorReachability analysis)
        {
            if (layer.DefaultWeight != 0) return false;
            var nodes = layer.AllReachableNodes().ToArray();
            var states = nodes.OfType<VirtualState>().ToArray();
            var machines = nodes.OfType<VirtualStateMachine>().ToArray();
            if (layer.StateMachine.DefaultState == null || !analysis.IsReachable(layer.StateMachine.DefaultState)) return false;
            var owned = new HashSet<StateMachineBehaviour>(states.SelectMany(s => s.Behaviours)
                .Concat(machines.SelectMany(m => m.Behaviours)));
            if (controller.Layers.Where(l => l != layer).SelectMany(l => l.AllReachableNodes())
                .SelectMany(n => n is VirtualState s ? s.Behaviours : n is VirtualStateMachine m ? m.Behaviours :
                    Enumerable.Empty<StateMachineBehaviour>()).Any(owned.Contains)) return false;
            var owners = entries?.Where(e => e.Value == controller).Select(e => e.Key).ToArray() ?? Array.Empty<object>();
            // A self-control is removed together with its layer. Keep every externally
            // addressed target, including unreachable references, so no surviving index
            // can accidentally address another layer after committing the controller.
            bool IsSelf(VRC_AnimatorLayerControl control) => owners.Length == 1 &&
                owners[0] is VRCAvatarDescriptor.AnimLayerType type && control.playable.ToString() == type.ToString() &&
                control.layer == layer.VirtualLayerIndex;
            foreach (var entry in controls)
            foreach (var control in entry.Value)
            {
                if (entry.Key == controller && IsSelf(control))
                {
                    if (!owned.Contains(control)) return false;
                }
                else if (owners.Any(o => o is VRCAvatarDescriptor.AnimLayerType type && control.playable.ToString() == type.ToString()) &&
                    control.layer == controller.Layers.TakeWhile(l => l != layer).Count()) return false;
            }
            bool NoEffect(StateMachineBehaviour behaviour) => behaviour != null && behaviour.GetType() == typeof(VRCAnimatorLayerControl) &&
                IsSelf((VRC_AnimatorLayerControl)behaviour) && ((VRC_AnimatorLayerControl)behaviour).goalWeight == 0 &&
                MotionAnalysis.Finite(((VRC_AnimatorLayerControl)behaviour).blendDuration) &&
                ((VRC_AnimatorLayerControl)behaviour).blendDuration >= 0;
            // Zero pose weight does not disable Parameter Drivers or other SDK effects.
            // Reachability applies to callbacks; pose/default-write coverage is discarded
            // only because no execution can ever give this layer a nonzero weight.
            if (states.Where(analysis.IsReachable).Any(s => s.Behaviours.Any(b => !NoEffect(b))) ||
                machines.Where(analysis.IsReachable).Any(m => m.Behaviours.Any(b => !NoEffect(b)))) return false;
            foreach (var clip in nodes.OfType<VirtualClip>())
            {
                var source = MotionAnalysis.Source(clip);
                if (clip.IsMarkerClip || clip.Legacy || clip.AdditiveReferencePoseClip != null || source == null ||
                    source.humanMotion || source.events.Length != 0 ||
                    clip.GetFloatCurveBindings().Concat(clip.GetObjectCurveBindings()).Any(b => b.type == typeof(Animator))) return false;
            }
            return true;
        }
    }
}
