using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.Build;
using Noname.AvatarTools.ObjectOptimization;
using Noname.AvatarTools.ParameterPolicy;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.PhysBone.Components;

namespace Noname.AvatarTools.Physics
{
    internal static class UnusedPhysBones
    {
        internal static OptimizationChanges Apply(BuildContext context,
            IDictionary<object, VirtualAnimatorController> entries, ResolvedParameterPolicy policy,
            IReadOnlyDictionary<string, string> paths = null)
        {
            var settings = context.GetState<PhysBoneOptimizationState>();
            if (!settings.RemoveUnused || settings.Scope == null || policy.Uncertain) return default;
            var avatar = context.AvatarRootObject;
            var bones = avatar.GetComponentsInChildren<VRCPhysBone>(true);
            if (bones.Length == 0) return default;
            using var cost = AnalysisCost.Measure("Unused PhysBone outputs");
            var facts = context.GetState<OptimizationAnalysis>().Avatar(avatar, entries, paths, policy.Preserved);
            var animations = facts.Index;
            var objects = context.GetState<ObjectOptimizationState>();
            var report = context.GetState<OptimizationBuildReport>();
            var external = ExternalParameterAccess.Collect();
            string reason = ObjectOptimizationSafety.UnsupportedRuntime(avatar) ?? animations.UnsafeReason;
            if (reason == null && external.Uncertain) reason = string.Join("; ", external.Diagnostics);
            // A runtime change of simulation membership can add a consumer after
            // the static graph was built or invalidate an implicit nested boundary.
            if (reason == null && bones.Any(b => b.GetType() != typeof(VRCPhysBone) ||
                !PhysBoneHierarchy.FixedExclusions(b, animations) ||
                animations.ForObject(b).Any(u => u.Binding.propertyName == "ignoreOtherPhysBones" || u.Binding.propertyName == "parameter")))
                reason = "simulation membership or output names may change at runtime";
            if (reason != null)
            {
                report.Messages.Add("Unused PhysBone removal retained simulations: " + reason);
                return default;
            }

            var controllers = entries.Values.Distinct().ToArray();
            var declared = new HashSet<string>(controllers.SelectMany(c => c.Parameters.Keys), StringComparer.Ordinal);
            var used = SensorParameterPruning.Referenced(controllers);
            used.UnionWith(policy.Preserved);
            used.UnionWith(ParameterFreezeSelection.MenuInputs(avatar));
            var expressions = avatar.GetComponent<VRCAvatarDescriptor>()?.expressionParameters;
            if (expressions?.parameters != null)
                foreach (var parameter in expressions.parameters)
                    if (parameter != null) used.Add(parameter.name);
            bool ObservedParameters(VRCPhysBone bone)
            {
                if (string.IsNullOrEmpty(bone.parameter)) return false;
                bool prunedFamily = AvatarParameterInputs.PhysBoneSuffixes.Any(s => objects.PrunedSensorInputs.Contains(bone.parameter + s));
                if (!prunedFamily) return true;
                foreach (string suffix in AvatarParameterInputs.PhysBoneSuffixes)
                {
                    string name = bone.parameter + suffix;
                    // Recheck current observers: a generator may add one after an
                    // earlier sensor-pruning proof. Undeclared external sensors do
                    // not become internal merely because their clip was not found.
                    // One removed consumer identifies this generated output family.
                    // Sibling outputs with no declaration/reader need no synthetic
                    // pruning entry. A late declaration still revokes that proof.
                    if (declared.Contains(name) || used.Contains(name) ||
                        external.IsRead(name) || external.IsWritten(name)) return true;
                }
                return false;
            }
            var candidates = new HashSet<VRCPhysBone>(bones.Where(b =>
                !PhysBoneOptimizationPass.Protected(settings, b, objects) && b.GetRootTransform() != null &&
                b.GetRootTransform().IsChildOf(avatar.transform) && !ObservedParameters(b) &&
                (!settings.PreserveGrabbable || !MayBeGrabbed(b, animations))));
            if (candidates.Count == 0) return default;

            // Analyze consumers across the entire avatar independently of whether
            // object collection is enabled. Its preservation rules still apply.
            var graphSettings = new ObjectOptimizationState
            {
                Scope = new OptimizationBuildScope { Root = avatar.transform },
                RuntimeDependenciesOnly = objects.RuntimeDependenciesOnly
            };
            graphSettings.ProtectedSubtrees.AddRange(objects.ProtectedSubtrees);
            graphSettings.ProtectedComponents.UnionWith(objects.ProtectedComponents);
            graphSettings.PrunedSensorInputs.UnionWith(objects.PrunedSensorInputs);
            foreach (var collider in avatar.GetComponentsInChildren<VRCPhysBoneCollider>(true))
                if (PhysBoneOptimizationPass.Protected(settings, collider, objects))
                    graphSettings.ProtectedComponents.Add(ObjectRegistry.GetReference(collider));
            var graph = AvatarDependencyGraph.Create(avatar, animations, graphSettings, true,
                context.GetState<OptimizationAnalysis>().Shaders, facts.References, candidates);
            var removed = new HashSet<VRCPhysBone>(candidates.Where(b => !graph.IsLive(b)));
            if (removed.Count == 0) return default;

            var curves = animations.Bindings.Where(u => u.Complete && !u.Immutable)
                .Select(u => (Use: u, Targets: u.Objects().ToArray()))
                .Where(c => c.Targets.Length > 0 && c.Targets.All(t => t is VRCPhysBone b && removed.Contains(b))).ToArray();
            int beforeBoundaries = bones.Sum(b => b.ignoreTransforms?.Count ?? 0);
            PhysBoneFilterPass.PreserveNestedBoundaries(bones, removed);
            int boundaries = bones.Sum(b => b.ignoreTransforms?.Count ?? 0) - beforeBoundaries;
            int components = 0;
            var changedOwners = new HashSet<GameObject>();
            foreach (var bone in removed)
            {
                string path = AnimationUtility.CalculateTransformPath(bone.transform, avatar.transform);
                string target = AnimationUtility.CalculateTransformPath(bone.GetRootTransform(), avatar.transform);
                var owner = bone.gameObject;
                if (objects.TryDestroy(bone))
                {
                    components++;
                    changedOwners.Add(owner);
                    report.Messages.Add("Removed unused PhysBone: " + path + " (root: " + target +
                        "; no surviving transform or parameter consumers).");
                }
                else report.Messages.Add("Retained unused PhysBone after deletion was declined: " + path);
            }
            int registrations = NetworkIdDependencies.RemoveUnusedRegistrations(avatar, changedOwners);
            int bindings = 0;
            foreach (var group in curves.Where(c => c.Targets.All(t => t == null)).GroupBy(c => c.Use.Clip))
            {
                var keys = group.Select(c => c.Use.Binding).ToArray();
                MotionAnalysis.RemoveCurves(group.Key, keys); bindings += keys.Length;
            }
            return OptimizationChanges.From(components + boundaries + bindings + registrations,
                AnalysisDomain.Physics | AnalysisDomain.Hierarchy | AnalysisDomain.Animation | AnalysisDomain.ExternalInputs);
        }

        private static bool MayBeGrabbed(VRCPhysBone bone, AvatarAnimationIndex animations) =>
            PhysBonePermissions.MayAllow(bone.allowGrabbing, bone.grabFilter) ||
            animations.ForObject(bone).Any(u => u.Binding.propertyName == "allowGrabbing" ||
                u.Binding.propertyName.StartsWith("grabFilter", StringComparison.Ordinal));
    }
}
