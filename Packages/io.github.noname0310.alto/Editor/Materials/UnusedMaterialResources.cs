using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using nadena.dev.ndmf.animator;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.Build;
using Noname.AvatarTools.ObjectOptimization;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Materials
{
    // A material resource is removable only when its complete observable input
    // family is dead. Texture storage, sampler state and Unity-derived values
    // share this contract. Unknown resource types retain their references.
    internal static class UnusedMaterialResources
    {
        private static bool ValidName(string name) => !string.IsNullOrEmpty(name) && PpLexer.IdentifierStart(name[0]) &&
            name.All(PpLexer.IdentifierPart);

        internal readonly struct TextureReference
        {
            internal readonly string Property;
            internal readonly Texture Texture;
            internal TextureReference(string property, Texture texture) { Property = property; Texture = texture; }
        }

        internal static List<TextureReference> Textures(Material material)
        {
            var result = new List<TextureReference>();
            using var serialized = new SerializedObject(material);
            var array = serialized.FindProperty("m_SavedProperties.m_TexEnvs");
            if (array == null || !array.isArray) return result;
            var names = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < array.arraySize; i++)
            {
                var entry = array.GetArrayElementAtIndex(i);
                string name = entry.FindPropertyRelative("first")?.stringValue;
                if (string.IsNullOrEmpty(name) || !names.Add(name)) return new();
                var texture = entry.FindPropertyRelative("second.m_Texture")?.objectReferenceValue as Texture;
                if (texture != null && ValidName(name)) result.Add(new TextureReference(name, texture));
            }
            return result;
        }

        internal static HashSet<string> InputFamily(string property, ShaderPropertyUsage.Proof source)
        {
            // Unity's binding contract (texture reads alone are insufficient):
            // https://docs.unity3d.com/2022.3/Documentation/Manual/SL-SamplerStates.html
            // https://docs.unity3d.com/2022.3/Documentation/Manual/SL-PropertiesInPrograms.html
            // Unity's separate sampler convention accepts sampler_Texture and
            // samplerTexture. Include all source sampler spellings containing
            // this texture's name, including case variants and inline states.
            // Retain any derived property except _ST: clearing only m_Texture
            // preserves the existing serialized scale and offset exactly.
            var result = new HashSet<string>(StringComparer.Ordinal)
            { property, "sampler" + property, "sampler_" + property, property + "_TexelSize", property + "_HDR",
              property + "_MipInfo", property + "_StreamingMipmaps" };
            string stem = property.TrimStart('_');
            foreach (string token in source.Tokens)
                if (token.StartsWith(property + "_", StringComparison.Ordinal) && token != property + "_ST" ||
                    stem.Length != 0 && token.IndexOf("sampler", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    token.IndexOf(stem, StringComparison.OrdinalIgnoreCase) >= 0) result.Add(token);
            return result;
        }

        internal static string RetentionReason(Material material, TextureReference resource, IEnumerable<Renderer> renderers,
            AvatarAnimationIndex index, ShaderPropertyUsage sources, VrcFallbackPropertyContract fallbacks, BuildTarget target,
            ISet<string> changingInputs)
        {
            if (!ValidName(resource.Property)) return "unsupported shader property name";
            // RenderTexture/CustomRenderTexture can keep producer systems alive;
            // a shader-read proof alone does not cover their update/lifetime API.
            if (!(resource.Texture is Texture2D || resource.Texture is Texture3D || resource.Texture is Cubemap ||
                resource.Texture is Texture2DArray || resource.Texture is CubemapArray)) return "external or unsupported resource lifetime";
            if (fallbacks.MayUse(material, resource.Property)) return "VRChat fallback input";
            var source = sources.Get(material.shader);
            var programs = sources.GetPrograms(material.shader);
            // A lexical include can be unavailable only in an inactive branch.
            // Imported program/state coverage and the complete native input proof
            // below can still certify that branch's absence in this build.
            if (programs.Uncertain != null ||
                !programs.ShaderLabStatesComplete || programs.Passes.Count == 0) return "incomplete shader program or render-state coverage";
            var family = InputFamily(resource.Property, source);
            if (programs.ShaderLabStateIdentifiers.Overlaps(family)) return "ShaderLab render-state input";
            var query = ShaderInputQuery.Uniforms(family);
            // MPBs take precedence over material values. Unknown per-renderer
            // inputs cannot inherit a constant proof from the material asset.
            // https://docs.unity3d.com/2022.3/Documentation/Manual/SL-PropertiesInPrograms.html
            foreach (var renderer in renderers)
            {
                if (renderer == null || renderer.HasPropertyBlock()) return "unknown renderer inputs";
                foreach (var use in index.ForObject(renderer))
                {
                    if (!use.Complete) return "incomplete animation binding";
                    if (!use.Binding.propertyName.StartsWith("material.", StringComparison.Ordinal)) continue;
                    string name = MaterialAnimationInputs.PropertyName(use.Binding.propertyName);
                    if (name == null || family.Contains(name)) return "animated resource or derived input";
                }
                string issue = sources.MeshInputs.Issue(material, renderer, index, query, target, changingInputs);
                if (issue != null) return issue;
            }
            return null;
        }

        internal static int Apply(GameObject avatar, IDictionary<object, VirtualAnimatorController> entries,
            IReadOnlyDictionary<string, string> paths, BuildTarget target, Func<Renderer, bool> eligible,
            Func<Material, bool> preservedMaterial, Action<Object> save, IList<string> diagnostics,
            IEnumerable<string> preservedInputs = null, ShaderPropertyUsage shaders = null,
            AvatarAnalysisSnapshot facts = null, Action<AnalysisDomain> mutated = null, Action<Object> referenceChanged = null)
        {
            var index = facts?.Index ?? AvatarAnimationIndex.Create(avatar, entries, paths, preservedInputs);
            string unsafeReason = ObjectOptimizationSafety.UnsupportedRuntime(avatar) ?? index.UnsafeReason;
            if (unsafeReason != null) { diagnostics?.Add("Material resources retained: " + unsafeReason); return 0; }
            var references = facts?.References ?? new SerializedReferenceSnapshot();
            var uses = MaterialUseAnalysis.Collect(index, eligible, preservedMaterial, references);
            if (uses.Issue != null) { diagnostics?.Add("Material resources retained: " + uses.Issue); return 0; }
            var sources = shaders ?? new ShaderPropertyUsage();
            var fallbacks = new VrcFallbackPropertyContract();
            var replacements = new Dictionary<Material, Material>();
            bool saved = false; int removed = 0;
            try
            {
                foreach (var pair in uses.Materials)
                {
                    var material = pair.Key;
                    if (material.shader == null || uses.BlockedMaterials.ContainsKey(material) ||
                        uses.DirectShaderReferences.Contains(material.shader)) continue;
                    var resources = Textures(material);
                    if (resources.Count == 0) continue;
                    // Prove every removal without assuming any other candidate's
                    // derived values. Independent certificates then compose.
                    var changing = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var resource in resources) changing.UnionWith(InputFamily(resource.Property, sources.Get(material.shader)));
                    var dead = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var resource in resources)
                        if (RetentionReason(material, resource, pair.Value, index, sources, fallbacks, target, changing) == null)
                            dead.Add(resource.Property);
                    if (dead.Count == 0) continue;
                    var copy = Object.Instantiate(material); copy.name = material.name + " (unused resources removed)";
                    replacements.Add(material, copy);
                    using (var serialized = new SerializedObject(copy))
                    {
                        var array = serialized.FindProperty("m_SavedProperties.m_TexEnvs");
                        for (int i = 0; i < array.arraySize; i++)
                        {
                            var entry = array.GetArrayElementAtIndex(i);
                            if (dead.Contains(entry.FindPropertyRelative("first").stringValue))
                                entry.FindPropertyRelative("second.m_Texture").objectReferenceValue = null;
                        }
                        serialized.ApplyModifiedPropertiesWithoutUndo();
                    }
                    removed += dead.Count;
                    diagnostics?.Add("Removed unused material resources from " + material.name + ": " + string.Join(", ", dead.OrderBy(n => n, StringComparer.Ordinal)));
                }
                if (replacements.Count == 0) return 0;
                foreach (var copy in replacements.Values) save(copy);
                saved = true;
                references.Invalidate(AnalysisDomain.All); facts?.Invalidate(externalMutation: true);
                foreach (var renderer in avatar.GetComponentsInChildren<Renderer>(true))
                {
                    var materials = renderer.sharedMaterials; bool changed = false;
                    for (int slot = 0; slot < materials.Length; slot++)
                        if (materials[slot] != null && replacements.TryGetValue(materials[slot], out var replacement))
                        { materials[slot] = replacement; changed = true; }
                    if (changed) { renderer.sharedMaterials = materials; references.Invalidate(renderer); referenceChanged?.Invoke(renderer); }
                }
                bool animationChanged = false;
                foreach (var use in uses.Swaps)
                {
                    var keys = use.ObjectKeys.ToArray(); bool changed = false;
                    for (int i = 0; i < keys.Length; i++)
                        if (keys[i].value is Material material && replacements.TryGetValue(material, out var replacement))
                        { keys[i].value = replacement; changed = true; }
                    if (changed) { use.Clip.SetObjectCurve(use.Binding, keys); animationChanged = true; }
                }
                foreach (var pair in replacements) ObjectRegistry.RegisterReplacedObject(pair.Key, pair.Value);
                mutated?.Invoke(AnalysisDomain.Materials | (animationChanged ? AnalysisDomain.Animation : AnalysisDomain.None));
                diagnostics?.Add("Removed " + removed + " unused resource references from " + replacements.Count + " materials.");
                return removed;
            }
            finally
            {
                if (!saved) foreach (var copy in replacements.Values) if (copy != null) Object.DestroyImmediate(copy);
            }
        }
    }
}
