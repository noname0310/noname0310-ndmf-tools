using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.BlendShapeOptimization;
using Noname.AvatarTools.Build;
using Noname.AvatarTools.ObjectOptimization;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Meshes
{
    internal static class PermanentlyHiddenGeometry
    {
        internal static int Apply(GameObject avatar, IEnumerable<SkinnedMeshRenderer> renderers,
            MeshOptimizationState settings, ObjectOptimizationState objects, AvatarAnimationIndex animations,
            AvatarDependencyGraph references, ShaderPropertyUsage shaders, BuildTarget target,
            Action<Mesh> save, ICollection<string> messages, BlendShapeProvenance shapeProvenance = null,
            Func<Transform, bool> allowInitialChanges = null)
        {
            if (!settings.RemoveHiddenGeometry || animations.UnsafeReason != null || references.UnsafeReason != null) return 0;
            int removed = 0, assumed = 0;
            NonFiniteSkinningProof nonFinite = null;
            bool animatedNaN = animations.Bindings.Any(u => u.Binding.type == typeof(Transform) &&
                u.Binding.propertyName.StartsWith("m_LocalScale.", StringComparison.Ordinal) && u.Curve != null &&
                u.Curve.length == 1 && float.IsNaN(u.Curve.keys[0].value));
            var fullReaders = BlendShapeEffectAnalysis.FindFullVertexReaders(avatar, animations);
            bool visibilityAffectsAnimation = avatar.GetComponentsInChildren<Animator>(true).Any(a =>
                a.cullingMode != AnimatorCullingMode.AlwaysAnimate || animations.Writes(a, "m_CullingMode"));
            foreach (var renderer in renderers)
            {
                if (renderer == null || !settings.Scope.Contains(renderer.transform) || objects.Protected(renderer) ||
                    settings.Preserved.Contains(ObjectRegistry.GetReference(renderer)) ||
                    MeshOptimizationPass.InputProtected(settings, renderer, out _) || fullReaders.Contains(renderer) ||
                    renderer.GetComponent<Cloth>() != null || renderer.HasPropertyBlock()) continue;
                var mesh = renderer.sharedMesh;
                if (mesh == null || !mesh.isReadable || mesh.subMeshCount == 0) continue;
                if (references.ReferenceOwners.TryGetValue(mesh, out var meshReaders) && meshReaders.Any(r => !(r is Renderer))) continue;
                var swaps = new Dictionary<int, HashSet<Material>>(); bool unsupported = false;
                foreach (var use in animations.ForObject(renderer))
                {
                    if (!use.Complete || use.Targets.Length != 1 || use.Objects().Count() != 1) { unsupported = true; break; }
                    if (!use.Binding.isPPtrCurve) continue;
                    if (!MaterialFilterPass.TrySlot(use.Binding.propertyName, out int slot) || use.ObjectKeys == null)
                    { unsupported = true; break; }
                    if (!swaps.TryGetValue(slot, out var materials)) swaps.Add(slot, materials = new());
                    foreach (var key in use.ObjectKeys)
                        if (key.value is Material material) materials.Add(material); else unsupported = true;
                }
                if (unsupported) continue;
                HiddenTriangleProof proof;
                try { proof = new HiddenTriangleProof(mesh); }
                catch (Exception) { continue; }
                var masks = proof.Candidates.Select(c => c == null ? null : (bool[])c.Clone()).ToArray();
                bool[] poisoned = null;
                try
                {
                    if (animatedNaN || renderer.bones.Any(b => b != null &&
                        float.IsNaN(b.localScale.x) && float.IsNaN(b.localScale.y) && float.IsNaN(b.localScale.z)))
                    {
                        nonFinite ??= new NonFiniteSkinningProof(avatar, animations);
                        poisoned = nonFinite.Vertices(renderer, allowInitialChanges?.Invoke(renderer.transform) == true);
                    }
                }
                catch (Exception) { /* An unsupported native skinning layout has no nonfinite certificate. */ }
                byte[][] nonFiniteCorners = null;
                if (poisoned != null && poisoned.Any(value => value))
                {
                    nonFiniteCorners = new byte[masks.Length][];
                    for (int slot = 0; slot < masks.Length; slot++)
                    {
                        if (masks[slot] == null) continue;
                        var indices = proof.Indices[slot];
                        for (int triangle = 0; triangle < masks[slot].Length; triangle++)
                        {
                            byte cornerCount = 0;
                            for (int corner = 0; corner < 3; corner++)
                                if (poisoned[indices[triangle * 3 + corner]]) cornerCount++;
                            if (cornerCount == 0) continue;
                            nonFiniteCorners[slot] ??= new byte[masks[slot].Length];
                            nonFiniteCorners[slot][triangle] = cornerCount;
                            masks[slot][triangle] = true;
                        }
                    }
                }
                if (proof.CandidateCount == 0 && nonFiniteCorners == null) continue;
                bool assumeNaN = nonFiniteCorners != null &&
                    (settings.PermissionsFor(renderer) & MeshOptimizationPermissions.NaNPositionsHideTriangles) != 0;
                var initial = renderer.sharedMaterials;
                for (int slot = 0; slot < Math.Max(mesh.subMeshCount, initial.Length); slot++)
                {
                    int submesh = Math.Min(slot, mesh.subMeshCount - 1);
                    if (masks[submesh] == null || !masks[submesh].Any(v => v)) continue;
                    var corners = nonFiniteCorners?[submesh];
                    if (!swaps.TryGetValue(slot, out var materials)) materials = new();
                    materials.Add(slot < initial.Length ? initial[slot] : null);
                    foreach (var material in materials)
                    {
                        // Vertex numbering is retained. Primitive numbering changes
                        // in the edited submesh and therefore needs an absence proof.
                        if (material == null || shaders.MeshInputs.Issue(material, renderer, animations,
                            new ShaderInputQuery(new ShaderInputQuery.Semantic("SV_PrimitiveID")), target) != null)
                        { Array.Clear(masks[submesh], 0, masks[submesh].Length); break; }
                        bool assume = assumeNaN && corners != null;
                        if (assume)
                        {
                            string issue = shaders.MeshInputs.TriangleRasterizationIssue(material.shader);
                            if (issue != null)
                            {
                                Array.Clear(masks[submesh], 0, masks[submesh].Length);
                                messages.Add("Hidden geometry retained on '" + renderer.name + "': " + issue + ".");
                                break;
                            }
                        }
                        // Coincident triangles without a NaN corner require the
                        // usual proof, even in a submesh using the assumption.
                        var inputs = assume && !proof.Candidates[submesh].Any(v => v) ? null :
                            shaders.MeshInputs.PositionInputs(material, renderer, animations, target, !assume && corners != null);
                        var mask = masks[submesh];
                        for (int triangle = 0; triangle < mask.Length; triangle++)
                        {
                            if (!mask[triangle]) continue;
                            if (corners != null && corners[triangle] != 0 &&
                                (assume || inputs.HidesNonFiniteCorners(corners[triangle]))) continue;
                            mask[triangle] = inputs != null && inputs.Issue == null && proof.Equivalent(submesh, triangle, inputs);
                        }
                        if (inputs?.Issue != null)
                            messages.Add("Vertex output proof unavailable on '" + renderer.name + "': " + inputs.Issue + ".");
                        else if (inputs?.NonFiniteIssue != null)
                            messages.Add("Nonfinite hidden geometry retained on '" + renderer.name + "': " + inputs.NonFiniteIssue + ".");
                    }
                }
                int count = masks.Sum(mask => mask?.Count(v => v) ?? 0);
                if (count > 0 && visibilityAffectsAnimation)
                {
                    // An empty draw can stop participating in native visibility
                    // tracking. Materials may differ in shadow/depth participation,
                    // so retain one primitive in each submesh that would be emptied.
                    int retained = 0;
                    foreach (var mask in masks)
                    {
                        if (mask == null || mask.Length == 0 || !mask.All(value => value)) continue;
                        mask[0] = false; count--; retained++;
                    }
                    if (retained != 0) messages.Add("Hidden geometry retained " + retained + " submesh primitives on '" +
                        renderer.name + "' for Animator visibility culling.");
                }
                if (count == 0) continue;
                var copy = Object.Instantiate(mesh); copy.name = mesh.name + " (Hidden geometry removed)";
                try
                {
                    for (int slot = 0; slot < masks.Length; slot++)
                    {
                        var mask = masks[slot]; if (mask == null || !mask.Any(v => v)) continue;
                        var kept = new List<int>(); int baseVertex = checked((int)mesh.GetBaseVertex(slot));
                        for (int triangle = 0; triangle < mask.Length; triangle++)
                            if (!mask[triangle]) for (int corner = 0; corner < 3; corner++)
                                kept.Add(proof.Indices[slot][triangle * 3 + corner] - baseVertex);
                        copy.SetIndices(kept, MeshTopology.Triangles, slot, false, baseVertex);
                    }
                    save?.Invoke(copy); shapeProvenance?.RecordMeshRewrite(renderer, mesh, copy);
                    renderer.sharedMesh = copy; removed += count;
                    if (assumeNaN)
                        for (int slot = 0; slot < masks.Length; slot++)
                        {
                            var corners = nonFiniteCorners[slot];
                            if (corners == null) continue;
                            for (int i = 0; i < corners.Length; i++)
                                if (masks[slot][i] && corners[i] > 0) assumed++;
                        }
                }
                catch { Object.DestroyImmediate(copy); throw; }
            }
            if (removed > 0) messages.Add("Removed " + removed + " permanently hidden triangles. Original vertex IDs and bounds retained." +
                (assumed == 0 ? "" : " Used Assume NaN Positions Hide Triangles for " + assumed + " triangles."));
            return removed;
        }
    }
}
