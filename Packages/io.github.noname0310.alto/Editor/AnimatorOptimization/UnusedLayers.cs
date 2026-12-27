using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.Analysis;
using UnityEditor;
using UnityEditor.Animations;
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
            var byController = ownersToInspect.ToDictionary(c => c, c => UnreachableBindingCoverage.Behaviours(c)
                .OfType<VRC_AnimatorLayerControl>().Distinct().ToArray());
            bool hasControls = byController.Values.Any(c => c.Length != 0);
            if (hasControls && entries == null) return;
            bool knownEffects = analysis != null && analysis.FallbackReason == null &&
                UnreachableBindingCoverage.HasKnownBehaviourEffects(ownersToInspect);
            foreach (var controller in controllers)
            {
                var layers = controller.Layers.ToArray();
                string playable = null;
                var synced = new HashSet<int>(layers.Where(l => l.SyncedLayerIndex >= 0).Select(l => l.SyncedLayerIndex));
                var keep = new HashSet<int>(synced);
                int prefix = 0; // Unity gives the first layer special weight semantics.
                // SDK controls address an index within a playable, and base-layer
                // weight is fixed. Keep referenced indices or their entire prefix
                // where the binding system cannot relocate cross-playable controls.
                // https://creators.vrchat.com/avatars/state-behaviors/#animator-layer-controller
                if (hasControls)
                {
                    var owners = entries.Where(e => e.Value == controller).Select(e => e.Key).ToArray();
                    if (owners.Length != 1 || owners[0] is not VRCAvatarDescriptor.AnimLayerType type || type == VRCAvatarDescriptor.AnimLayerType.Additive) continue;
                    playable = type.ToString();
                    foreach (var source in entries)
                    foreach (var control in byController[source.Value])
                    {
                        if (control.playable.ToString() != playable) continue;
                        if (source.Key is VRCAvatarDescriptor.AnimLayerType owner && owner == type)
                            keep.Add(control.layer); // NDMF virtualizes references within this playable.
                        else
                            // Cross-playable controls retain physical indices in NDMF. Keep the
                            // entire prefix so a different playable's index cannot shift.
                            prefix = Math.Max(prefix, control.layer);
                    }
                }
                bool Eligible(int index) => index > prefix && !synced.Contains(layers[index].VirtualLayerIndex) &&
                    layers[index].SyncedLayerIndex < 0 && !layers[index].IKPass &&
                    layers[index].BlendingMode == AnimatorLayerBlendingMode.Override && layers[index].StateMachine != null;
                var remove = knownEffects
                    ? ZeroWeightLayers.Find(layers, Eligible, playable, ownersToInspect, analysis)
                    : new HashSet<VirtualLayer>();
                for (int i = 1; i < layers.Length; i++)
                {
                    var layer = layers[i];
                    if (!Eligible(i) || remove.Contains(layer)) continue;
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
    }
}
