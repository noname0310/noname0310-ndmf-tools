using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.AnimatorOptimization;
using Noname.AvatarTools.Build;
using Noname.AvatarTools.ObjectOptimization;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using VRC.SDK3.Avatars.Components;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Materials
{
    internal static partial class SharedShaderConstants
    {
        private const int MaximumUniformDomainValues = 32;
        internal static int Apply(GameObject avatar, IDictionary<object, VirtualAnimatorController> entries,
            IReadOnlyDictionary<string, string> paths, BuildTarget target, Func<Renderer, bool> eligible,
            Func<Material, bool> preservedMaterial, Action<Object> save, IList<string> diagnostics,
            IEnumerable<string> preservedInputs = null, ShaderPropertyUsage shaders = null,
            Func<Renderer, bool> allowInitialChanges = null, Func<Renderer, bool> allowCompilerConstantFolding = null,
            AvatarAnalysisSnapshot facts = null, Action<AnalysisDomain> mutated = null, Action<Object> referenceChanged = null)
        {
            if (!SharedShaderConstantSource.SupportedTarget(target))
            { diagnostics?.Add("Shared shader constants retained: platform shader allowlists or graphics backend prohibit generated shaders."); return 0; }
            var index = facts?.Index ?? AvatarAnimationIndex.Create(avatar, entries, paths, preservedInputs);
            string issue = ObjectOptimizationSafety.UnsupportedRuntime(avatar) ?? index.UnsafeReason;
            if (issue != null) { diagnostics?.Add("Shared shader constants retained: " + issue); return 0; }
            // Avatar assumptions and file snapshots are fresh at this final build
            // boundary. Only immutable source/compiler artifacts cross boundaries.
            var sources = shaders == null ? new ShaderPropertyUsage() : new ShaderPropertyUsage(shaders.Artifacts);
            var references = facts?.References ?? new SerializedReferenceSnapshot();
            var uses = MaterialUseAnalysis.Collect(index, eligible, preservedMaterial, references);
            if (uses.Issue != null) { diagnostics?.Add("Shared shader constants retained: " + uses.Issue); return 0; }
            var shaderGroups = uses.Materials.Keys.Where(m => m.shader != null).GroupBy(m => m.shader).ToArray();
            var replacements = new Dictionary<Material, Material>(); var generated = new List<Object>();
            var replacedShaders = new HashSet<Shader>(); bool saved = false;
            try
            {
                var shaderReplacements = PlanDependencies(index, uses, target, sources, allowInitialChanges, diagnostics, allowCompilerConstantFolding);
                foreach (var pair in shaderReplacements) generated.Add(pair.Value);
                foreach (var group in shaderGroups)
                {
                    if (!shaderReplacements.TryGetValue(group.Key, out var shader)) continue;
                    replacedShaders.Add(group.Key);
                    foreach (var original in group)
                    {
                        var copy = new Material(original) { name = original.name + " (shared shader constants)", shader = shader };
                        // Assigning a shader resets the queue, including on copied materials.
                        copy.renderQueue = original.renderQueue;
                        copy.shaderKeywords = original.shaderKeywords;
                        replacements.Add(original, copy); generated.Add(copy);
                    }
                }
                if (replacements.Count == 0) return 0;
                foreach (var asset in generated) save(asset);
                saved = true;
                // Saving can invoke editor callbacks. Exact renderer writes below
                // do not describe those callbacks, so end the live fact epoch
                // before checking the resulting ownership graph.
                references.Invalidate(AnalysisDomain.All);
                facts?.Invalidate(externalMutation: true);
                foreach (var renderer in avatar.GetComponentsInChildren<Renderer>(true))
                {
                    var materials = renderer.sharedMaterials; bool changed = false;
                    for (int slot = 0; slot < materials.Length; slot++)
                        if (materials[slot] != null && replacements.TryGetValue(materials[slot], out var replacement))
                        { materials[slot] = replacement; changed = true; }
                    if (changed) { renderer.sharedMaterials = materials; references.Invalidate(renderer); referenceChanged?.Invoke(renderer); }
                }
                // Rewrite each curve once after all shader groups are planned.
                // A curve can swap between multiple shaders; group-by-group
                // writes from the old snapshot could restore an earlier shader.
                bool animationChanged = false;
                foreach (var use in uses.Swaps)
                {
                    var keys = use.ObjectKeys.ToArray(); bool changed = false;
                    for (int i = 0; i < keys.Length; i++)
                        if (keys[i].value is Material material && replacements.TryGetValue(material, out var replacement))
                        { keys[i].value = replacement; changed = true; }
                    if (changed) { use.Clip.SetObjectCurve(use.Binding, keys); animationChanged = true; }
                }
                foreach (var replacement in replacements) ObjectRegistry.RegisterReplacedObject(replacement.Key, replacement.Value);
                var final = MaterialUseAnalysis.Collect(AvatarAnimationIndex.Create(avatar, entries, paths, preservedInputs), eligible, preservedMaterial, references);
                var after = final.Materials.Keys.Where(m => m.shader != null).Select(m => m.shader).ToHashSet();
                if (final.Issue != null || after.Overlaps(replacedShaders) || after.Count > shaderGroups.Length)
                    throw new InvalidOperationException("Shared shader replacement did not preserve complete one-for-one shader ownership.");
                mutated?.Invoke(AnalysisDomain.Materials | (animationChanged ? AnalysisDomain.Animation : AnalysisDomain.None));
                return replacedShaders.Count;
            }
            finally
            {
                if (!saved) foreach (var asset in generated.AsEnumerable().Reverse()) if (asset != null) Object.DestroyImmediate(asset);
            }
        }

    }
}
