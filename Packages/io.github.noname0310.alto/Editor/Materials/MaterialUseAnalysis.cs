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
    // Shared ownership proof for shader specialization and material resource rewrites.
    internal sealed class MaterialUseAnalysis
    {
        internal readonly Dictionary<Material, HashSet<Renderer>> Materials = new();
        internal readonly Dictionary<Shader, string> Blocked = new();
        internal readonly Dictionary<Material, string> BlockedMaterials = new();
        // A dedicated mip reduction can tolerate unrelated property blocks
        // and ordinary particle draws. This never grants general permission
        // to rewrite a material, redirect a sampler or share its storage.
        // An independent ownership failure always revokes the exception.
        internal readonly HashSet<Material> SurfaceResizeOnly = new();
        internal readonly HashSet<Shader> DirectShaderReferences = new();
        internal readonly HashSet<Texture> ExternalTextures = new();
        internal readonly HashSet<Shader> ReferencedShaders = new();
        internal readonly List<AvatarAnimationIndex.BindingUse> Swaps = new();
        internal string Issue;
        internal void Block(Material material, string reason)
        {
            if (material == null) return;
            SurfaceResizeOnly.Remove(material);
            BlockedMaterials.TryAdd(material, reason);
            BlockShader(material.shader, reason);
        }
        internal void Block(Shader shader, string reason)
        { if (shader != null) DirectShaderReferences.Add(shader); BlockShader(shader, reason); }
        private void BlockShader(Shader shader, string reason)
        { if (shader != null) { ReferencedShaders.Add(shader); if (!Blocked.ContainsKey(shader)) Blocked.Add(shader, reason); } }
        internal void Add(Renderer renderer, Material material)
        {
            if (material == null) return;
            if (material.shader != null) ReferencedShaders.Add(material.shader);
            if (!Materials.TryGetValue(material, out var renderers)) Materials.Add(material, renderers = new());
            renderers.Add(renderer);
        }
        internal static MaterialUseAnalysis Collect(AvatarAnimationIndex index, Func<Renderer, bool> eligible, Func<Material, bool> preservedMaterial,
            SerializedReferenceSnapshot snapshot = null)
        {
            var result = new MaterialUseAnalysis(); var renderers = index.Avatar.GetComponentsInChildren<Renderer>(true).ToHashSet();
            foreach (var renderer in renderers) foreach (var material in renderer.sharedMaterials) result.Add(renderer, material);
            foreach (var use in index.Bindings.Where(u => u.Binding.isPPtrCurve))
            {
                var targets = use.Objects().ToArray();
                bool safe = use.Complete && !use.Protected && ConstantMaterialSlots.TrySlot(use.Binding.propertyName, out int slot) &&
                    targets.Length != 0 && targets.All(o => o is Renderer r && slot < r.sharedMaterials.Length) &&
                    use.ObjectKeys != null && use.ObjectKeys.All(k => k.value == null || k.value is Material);
                if (safe)
                {
                    result.Swaps.Add(use);
                    foreach (var renderer in targets.Cast<Renderer>())
                    foreach (var material in use.ObjectKeys.Select(k => k.value).OfType<Material>()) result.Add(renderer, material);
                }
                else
                {
                    foreach (var material in (use.ObjectKeys ?? Array.Empty<ObjectReferenceKeyframe>()).Select(k => k.value).OfType<Material>())
                        result.Block(material, "unsupported or protected animation reference");
                    foreach (var shader in (use.ObjectKeys ?? Array.Empty<ObjectReferenceKeyframe>()).Select(k => k.value).OfType<Shader>())
                        result.Block(shader, "an animation directly references the shader");
                    if (use.Binding.propertyName.StartsWith("m_Materials", StringComparison.Ordinal))
                        foreach (var renderer in targets.OfType<Renderer>()) foreach (var material in renderer.sharedMaterials)
                            result.Block(material, "incomplete material-slot animation");
                }
            }
            foreach (var pair in result.Materials)
            {
                if (preservedMaterial?.Invoke(pair.Key) == true || pair.Key.parent != null)
                    result.Block(pair.Key, "preserved material or Material Variant");
                foreach (var renderer in pair.Value)
                {
                    bool mesh = renderer is MeshRenderer || renderer is SkinnedMeshRenderer;
                    if (eligible?.Invoke(renderer) == false || !mesh && !ParticleSurface(index, renderer))
                        result.Block(pair.Key, "preserved/unsupported renderer or MaterialPropertyBlock");
                    else if ((!mesh || renderer.HasPropertyBlock()) && !result.BlockedMaterials.ContainsKey(pair.Key))
                    {
                        result.Block(pair.Key, "preserved/unsupported renderer or MaterialPropertyBlock");
                        result.SurfaceResizeOnly.Add(pair.Key);
                    }
                }
            }
            snapshot ??= new SerializedReferenceSnapshot(); var visited = new HashSet<Object>();
            void Inspect(Object owner)
            {
                if (owner == null || !visited.Add(owner)) return;
                if (visited.Count > 4096) throw new InvalidOperationException("material reference traversal budget exceeded");
                foreach (var entry in snapshot.Get(owner))
                {
                    if (owner is Renderer renderer && renderers.Contains(renderer) && ConstantMaterialSlots.TrySlot(entry.Path, out _)) continue;
                    if (owner is Material owned && result.Materials.ContainsKey(owned) && entry.Path == "m_Shader") continue;
                    if (entry.Value is Texture texture && (!(owner is Material container) || !result.Materials.ContainsKey(container) ||
                        !entry.Path.StartsWith("m_SavedProperties.m_TexEnvs.", StringComparison.Ordinal)))
                        result.ExternalTextures.Add(texture);
                    if (entry.Value is Material material)
                    {
                        result.Block(material, "material reference outside a remappable renderer slot");
                        Inspect(material);
                    }
                    else if (entry.Value is Shader shader) result.Block(shader, "direct serialized shader reference");
                    else if (entry.Value is RuntimeAnimatorController && OwnedControllerReference(index, owner, entry.Path)) continue;
                    // Texture assets can contain native material references, for
                    // example CustomRenderTexture's update/initialization materials.
                    // Only the exact controller fields represented by the virtual
                    // index are remapped later; arbitrary clip/controller references
                    // must retain every material they can introduce.
                    else if (!(entry.Value is Transform || entry.Value is Mesh || entry.Value is AudioClip ||
                        entry.Value is MonoScript)) Inspect(entry.Value);
                }
            }
            try
            {
                foreach (var material in result.Materials.Keys) Inspect(material);
                foreach (var use in index.Bindings.Where(u => u.Binding.isPPtrCurve))
                foreach (var key in use.ObjectKeys ?? Array.Empty<ObjectReferenceKeyframe>())
                {
                    if (key.value is Texture texture) result.ExternalTextures.Add(texture);
                    if (!(key.value is Material || key.value is Shader)) Inspect(key.value);
                }
                foreach (var component in index.Avatar.GetComponentsInChildren<Component>(true)) Inspect(component);
                foreach (var controller in index.Controllers)
                foreach (var node in controller.AllReachableNodes())
                {
                    if (node is VirtualState state) foreach (var behavior in state.Behaviours) Inspect(behavior);
                    if (node is VirtualStateMachine machine) foreach (var behavior in machine.Behaviours) Inspect(behavior);
                }
            }
            catch (Exception exception) { result.Issue = "serialized shader/material references are incomplete: " + exception.Message; }
            return result;
        }

        // Plan all replacements before changing any object curve. The same
        // clip can switch between several shaders, so rewriting by shader
        // would restore an earlier key from a stale snapshot.
        internal bool Replace(GameObject avatar, IReadOnlyDictionary<Material, Material> replacements,
            SerializedReferenceSnapshot references, AvatarAnalysisSnapshot facts, Action<Object> referenceChanged)
        {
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
            bool animationChanged = false;
            foreach (var use in Swaps)
            {
                var keys = use.ObjectKeys.ToArray(); bool changed = false;
                for (int i = 0; i < keys.Length; i++)
                    if (keys[i].value is Material material && replacements.TryGetValue(material, out var replacement))
                    { keys[i].value = replacement; changed = true; }
                if (changed) { use.Clip.SetObjectCurve(use.Binding, keys); animationChanged = true; }
            }
            return animationChanged;
        }

        // A sprite sheet can select sprites backed by another object and
        // a grid is sensitive to bleeding across frame boundaries. The
        // narrow surface path accepts neither, including animated modules.
        // https://docs.unity3d.com/2022.3/Documentation/Manual/PartSysTexSheetAnimModule.html
        private static bool ParticleSurface(AvatarAnimationIndex index, Renderer renderer)
        {
            if (!(renderer is ParticleSystemRenderer) || !renderer.TryGetComponent<ParticleSystem>(out var system) ||
                system.textureSheetAnimation.enabled) return false;
            foreach (var use in index.ForObject(system))
            {
                if (!use.Complete || use.Binding.isPPtrCurve ||
                    use.Binding.propertyName.StartsWith("UVModule.", StringComparison.Ordinal)) return false;
            }
            return true;
        }

        private static bool OwnedControllerReference(AvatarAnimationIndex index, Object owner, string path)
        {
            if (owner is Animator animator && path == "m_Controller") return index.ControllerEntries.ContainsKey(animator);
            if (!(owner is VRCAvatarDescriptor descriptor) || descriptor.gameObject != index.Avatar) return false;
            bool Layer(VRCAvatarDescriptor.CustomAnimLayer[] layers, string field)
            {
                for (int i = 0; i < (layers?.Length ?? 0); i++)
                    if (path == field + ".Array.data[" + i + "].animatorController")
                        return index.ControllerEntries.ContainsKey(layers[i].type);
                return false;
            }
            return Layer(descriptor.baseAnimationLayers, "baseAnimationLayers") ||
                Layer(descriptor.specialAnimationLayers, "specialAnimationLayers");
        }

    }
}
