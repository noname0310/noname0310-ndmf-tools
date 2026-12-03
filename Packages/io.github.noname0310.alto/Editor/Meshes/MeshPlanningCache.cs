using System;
using System.Collections.Generic;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.Build;
using UnityEngine;

namespace Noname.AvatarTools.Meshes
{
    // Live build facts, never persistent artifacts. Unknown mutations retire the
    // entire epoch. A producer may identify a strictly local mesh-data edit; only
    // then can unrelated candidates and their pair proofs survive a fixed point.
    internal sealed class MeshPlanningCache : OptimizationAnalysis.IIncrementalFact
    {
        internal static bool Reuse = true;
        private readonly Dictionary<SkinnedMeshRenderer, (MeshMergeCandidate Candidate, string Reason)> candidates = new();
        private readonly Dictionary<SkinnedMeshRenderer, MeshOptimizationPermissions> permissions = new();
        private AvatarAnimationIndex animations;
        private ShaderPropertyUsage shaders;
        private MeshMergePolicy policy;
        internal MeshMergePlanning Planning { get; private set; }

        internal void Begin(AvatarAnimationIndex index, ShaderPropertyUsage source, MeshMergePolicy next, bool reset = false)
        {
            if (reset || !Reuse || !ReferenceEquals(index, animations) || !ReferenceEquals(source, shaders) ||
                policy == null || policy.Target != next.Target || policy.PreserveVertexIds != next.PreserveVertexIds ||
                policy.ExpandBounds != next.ExpandBounds || policy.PreserveParticleRandomSequence != next.PreserveParticleRandomSequence ||
                policy.AllowCoordinateSpaceChanges != next.AllowCoordinateSpaceChanges || policy.ConvertRigidMeshes != next.ConvertRigidMeshes ||
                policy.AllowMaterialSlotReordering != next.AllowMaterialSlotReordering || policy.AllowTransparentSortingChanges != next.AllowTransparentSortingChanges ||
                policy.AllowShaderIndexChanges != next.AllowShaderIndexChanges || policy.AllowAnimatedMaterialDefaultChanges != next.AllowAnimatedMaterialDefaultChanges ||
                !ReferenceEquals(policy.NumericalPolicy, next.NumericalPolicy))
            {
                candidates.Clear(); permissions.Clear(); Planning = new MeshMergePlanning(next);
            }
            else
            {
                // Permission delegates are recreated per call. Compare their
                // values, not delegate identity, before reusing a pair proof.
                foreach (var entry in permissions)
                    if (entry.Key == null || entry.Value != (next.PermissionsFor?.Invoke(entry.Key) ?? MeshOptimizationPermissions.None))
                    { reset = true; break; }
                if (reset) { candidates.Clear(); permissions.Clear(); Planning.Clear(); }
                Planning.UpdatePolicy(next);
            }
            animations = index; shaders = source; policy = next;
        }

        internal MeshMergeCandidate Inspect(SkinnedMeshRenderer renderer, Func<(MeshMergeCandidate Candidate, string Reason)> inspect,
            out string reason)
        {
            if (Reuse && candidates.TryGetValue(renderer, out var previous))
            { AnalysisCost.Count("Mesh candidates/reused"); reason = previous.Reason; return previous.Candidate; }
            var result = inspect();
            if (Reuse)
            {
                candidates[renderer] = result;
                permissions[renderer] = policy.PermissionsFor?.Invoke(renderer) ?? MeshOptimizationPermissions.None;
            }
            AnalysisCost.Count("Mesh candidates/inspected"); reason = result.Reason; return result.Candidate;
        }

        public bool Invalidate(OptimizationChanges changes)
        {
            if (!Reuse || changes.Domains != AnalysisDomain.Meshes || changes.MeshInputs == null) return false;
            foreach (var renderer in changes.MeshInputs)
            {
                if (!(renderer is SkinnedMeshRenderer skin) || !candidates.TryGetValue(skin, out var old)) continue;
                candidates.Remove(skin);
                permissions.Remove(skin);
                if (old.Candidate != null) Planning?.Invalidate(old.Candidate);
            }
            AnalysisCost.Count("Mesh candidates/local invalidation");
            return true;
        }
    }
}
