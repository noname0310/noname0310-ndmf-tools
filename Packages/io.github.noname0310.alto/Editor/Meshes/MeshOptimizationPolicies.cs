using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using Noname.AvatarTools.Build;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Meshes
{
    [Flags]
    internal enum MeshOptimizationPermissions
    {
        None = 0,
        CoordinateSpaceChanges = 1,
        RigidConversion = 2,
        MaterialSlotReordering = 4,
        TransparentSortingChanges = 8,
        ShaderIndexChanges = 16,
        AnimatedMaterialDefaultChanges = 32,
        RepeatedPassReordering = 64,
        ExternalRenderQueueChanges = 128,
        ShaderBasedCulling = 256,
        BlendedMaterialOrderChanges = 512,
        NaNPositionsHideTriangles = 1024,
        All = CoordinateSpaceChanges | RigidConversion | MaterialSlotReordering | TransparentSortingChanges |
              ShaderIndexChanges | AnimatedMaterialDefaultChanges | RepeatedPassReordering | ExternalRenderQueueChanges |
              ShaderBasedCulling | BlendedMaterialOrderChanges | NaNPositionsHideTriangles
    }

    // Capture both types of permission before NDMF can move or destroy
    // policy objects. A combined renderer can only keep their intersection.
    internal readonly struct MeshPolicyGrant
    {
        internal readonly MeshOptimizationPermissions Permissions;
        private readonly string[] tags;
        internal IReadOnlyList<string> IgnoredTags => tags ?? Array.Empty<string>();

        internal MeshPolicyGrant(MeshOptimizationPermissions permissions, IEnumerable<string> ignoredTags = null)
        {
            Permissions = permissions;
            tags = ignoredTags?.Where(PrivateTag).Distinct(StringComparer.Ordinal)
                .OrderBy(s => s, StringComparer.Ordinal).ToArray();
        }

        private MeshPolicyGrant(string[] normalized, MeshOptimizationPermissions permissions)
        {
            Permissions = permissions;
            tags = normalized;
        }

        internal static bool PrivateTag(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length < 2 || value[0] != '_') return false;
            for (int i = 1; i < value.Length; i++)
            {
                char c = value[i];
                if (c != '_' && !(c >= '0' && c <= '9') &&
                    !(c >= 'a' && c <= 'z') && !(c >= 'A' && c <= 'Z')) return false;
            }
            return true;
        }

        internal bool Matches(MeshPolicyGrant other) => Permissions == other.Permissions &&
            IgnoredTags.SequenceEqual(other.IgnoredTags, StringComparer.Ordinal);

        internal MeshPolicyGrant WithPermissions(MeshOptimizationPermissions allowed) => new(tags, allowed);

        internal MeshPolicyGrant Intersect(MeshPolicyGrant other)
        {
            var allowed = Permissions & other.Permissions;
            if (IgnoredTags.Count == 0 || other.IgnoredTags.Count == 0) return new MeshPolicyGrant(allowed);
            if (ReferenceEquals(tags, other.tags)) return WithPermissions(allowed);
            return new MeshPolicyGrant(tags.Intersect(other.tags, StringComparer.Ordinal).ToArray(), allowed);
        }
    }

    internal sealed class MeshOptimizationPolicies
    {
        private sealed class Rule
        {
            internal OptimizationBuildScope Scope;
            internal int Depth;
            internal MeshPolicyGrant Grant;
        }

        private readonly List<Rule> rules = new();
        internal bool MayConvertRigid => rules.Any(r => (r.Grant.Permissions & MeshOptimizationPermissions.RigidConversion) != 0);

        internal static MeshOptimizationPermissions Permissions(bool coordinates, bool rigid, bool reorder, bool transparentSorting = false, bool shaderIndices = false, bool animatedMaterialDefaults = false,
            bool repeatedPasses = false, bool externalQueueChanges = false, bool shaderBasedCulling = false,
            bool blendedOrder = false, bool nanPositionsHideTriangles = false) =>
            (coordinates ? MeshOptimizationPermissions.CoordinateSpaceChanges : 0) |
            (coordinates && rigid ? MeshOptimizationPermissions.RigidConversion : 0) |
            (reorder ? MeshOptimizationPermissions.MaterialSlotReordering : 0) |
            (reorder && repeatedPasses ? MeshOptimizationPermissions.RepeatedPassReordering : 0) |
            (externalQueueChanges ? MeshOptimizationPermissions.ExternalRenderQueueChanges : 0) |
            (shaderBasedCulling ? MeshOptimizationPermissions.ShaderBasedCulling : 0) |
            (blendedOrder ? MeshOptimizationPermissions.BlendedMaterialOrderChanges : 0) |
            (transparentSorting ? MeshOptimizationPermissions.TransparentSortingChanges : 0) |
            (shaderIndices ? MeshOptimizationPermissions.ShaderIndexChanges : 0) |
            (nanPositionsHideTriangles ? MeshOptimizationPermissions.NaNPositionsHideTriangles : 0) |
            (animatedMaterialDefaults ? MeshOptimizationPermissions.AnimatedMaterialDefaultChanges : 0);

        internal void Capture(BuildContext context)
        {
            var all = context.AvatarRootObject.GetComponentsInChildren<ALTOMeshOptimizationPolicy>(true);
            foreach (var component in all.Where(c => OptimizationBuildScope.Applies(c, context)))
            {
                var scope = OptimizationBuildScope.Capture(component, context.AvatarRootObject);
                int depth = 0;
                for (var current = scope.Root; current != context.AvatarRootTransform; current = current.parent) depth++;
                var permissions = Permissions(component.AllowCoordinateSpaceChanges, component.ConvertRigidMeshes,
                    component.AllowMaterialSlotReordering, component.AllowTransparentSortingChanges, component.AllowShaderIndexChanges,
                    component.AllowAnimatedMaterialDefaultChanges, component.AllowRepeatedPassReordering,
                    component.AllowExternalRenderQueueChanges, component.AllowShaderBasedCulling, component.AllowBlendedMaterialOrderChanges,
                    component.AssumeNaNPositionsHideTriangles);
                var grant = new MeshPolicyGrant(permissions, component.IgnoredMaterialTags);
                if (rules.Any(r => r.Scope.Root == scope.Root && !r.Grant.Matches(grant)))
                    throw new InvalidOperationException("Mesh Optimization Policies with the same scope and platform must use matching options.");
                rules.Add(new Rule { Scope = scope, Depth = depth, Grant = grant });
            }
            // Policies are configuration only. Keep their captured scopes through
            // generators without leaving authoring references for dependency analysis.
            foreach (var component in all) Object.DestroyImmediate(component);
        }

        internal MeshPolicyGrant Resolve(Transform target)
        {
            Rule selected = null;
            foreach (var rule in rules)
            {
                if (!rule.Scope.Contains(target) || selected != null && rule.Depth < selected.Depth) continue;
                if (selected != null && rule.Depth == selected.Depth && !rule.Grant.Matches(selected.Grant))
                    throw new InvalidOperationException("Equally specific Mesh Optimization Policies overlap after hierarchy changes. Use matching options or non-overlapping scopes.");
                selected = rule;
            }
            // More-specific scopes can explicitly keep all relaxations disabled.
            return selected?.Grant ?? default;
        }
    }
}
