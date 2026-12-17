using System;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.AnimatorOptimization;
using Noname.AvatarTools.Meshes;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.Materials
{
    /// <summary>What the current avatar can write to a material property.</summary>
    public enum MaterialInputKind
    {
        Unknown,
        Static,
        Animated,
        FullyDriven
    }

    /// <summary>One material reference, including materials reachable only through swap clips.</summary>
    public readonly struct MaterialTextureUse
    {
        public Material Material { get; }
        public string Property { get; }
        public Texture Texture { get; }
        internal MaterialTextureUse(Material material, string property, Texture texture)
        {
            Material = material;
            Property = property;
            Texture = texture;
        }
    }

    /// <summary>
    /// Read-only view of one final build graph. Queries expire when the callback returns.
    /// All Unity objects in this view are borrowed. Change outputs through the supplied plan.
    /// </summary>
    public sealed partial class AvatarMaterialAnalysis
    {
        private MaterialOutputInputs inputs;
        internal MaterialOutputInputs Inputs => inputs ?? throw new ObjectDisposedException(nameof(AvatarMaterialAnalysis));
        internal AvatarMaterialAnalysis(MaterialOutputInputs inputs) => this.inputs = inputs;
        internal void Close() => inputs = null;

        private RendererActivationGroups activation;

        /// <summary>
        /// A packing hint scoped to this analysis. Positive IDs identify renderers
        /// with matching hierarchy and enabled signals. Zero means unknown.
        /// A shared ID does not grant permission to reorder or merge draws.
        /// </summary>
        public int ActivationGroup(Renderer renderer)
        {
            var current = Inputs;
            return (activation ??= new RendererActivationGroups(current.Index)).Group(renderer);
        }

        public BuildTarget Target => Inputs.Target;
        public IEnumerable<Material> Materials => Inputs.Uses.Materials.Keys;
        public IEnumerable<Renderer> Consumers(Material material) =>
            material != null && Inputs.Uses.Materials.TryGetValue(material, out var users)
                ? users.ToArray() : Array.Empty<Renderer>();

        /// <summary>
        /// Collects all slots that can draw a material on the renderer's current
        /// mesh, including slots populated only by object-reference keys.
        /// Returns false if the mesh can change or slot ownership is uncertain.
        /// This is a usage query and grants no permission to rewrite a draw.
        /// </summary>
        public bool TryGetMeshSlots(Renderer renderer, Material material, List<int> destination)
        {
            if (destination == null) throw new ArgumentNullException(nameof(destination));
            destination.Clear();
            if (!Known(renderer, material) || renderer.HasPropertyBlock()) return false;
            return CollectMeshSlots(renderer, material, destination);
        }

        // Callers authorize a use separately. A slot reference alone says
        // nothing about property overrides, sampling or rewrite eligibility.
        internal bool CollectMeshSlots(Renderer renderer, Material material, List<int> destination)
        {
            var snapshot = Inputs;
            if (snapshot.Issue != null) return false;
            if (renderer is MeshRenderer)
            {
                var filter = renderer.GetComponent<MeshFilter>();
                if (filter == null || filter.sharedMesh == null ||
                    snapshot.Index.ForObject(filter).Any(b => b.Binding.isPPtrCurve)) return false;
            }
            else if (!(renderer is SkinnedMeshRenderer skinned) || skinned.sharedMesh == null) return false;
            var slots = renderer.sharedMaterials;
            for (int i = 0; i < slots.Length; i++)
                if (slots[i] == material) destination.Add(i);
            foreach (var binding in snapshot.Index.ForObject(renderer))
            {
                if (!binding.Binding.isPPtrCurve) continue;
                if (!snapshot.Uses.Swaps.Contains(binding) ||
                    !ConstantMaterialSlots.TrySlot(binding.Binding.propertyName, out int slot) ||
                    (uint)slot >= (uint)slots.Length)
                {
                    destination.Clear();
                    return false;
                }
                if (destination.Contains(slot)) continue;
                foreach (var key in binding.ObjectKeys)
                {
                    if (key.value != material) continue;
                    destination.Add(slot);
                    break;
                }
            }
            destination.Sort();
            return destination.Count != 0;
        }

        public IEnumerable<MaterialTextureUse> Textures()
        {
            foreach (var material in Materials)
                foreach (var item in UnusedMaterialResources.Textures(material))
                    yield return new MaterialTextureUse(material, item.Property, item.Texture);
        }

        public bool IsProtected(Material material) => material == null || !Inputs.Uses.Materials.ContainsKey(material) ||
            Inputs.Protected(material);

        public bool HasExternalReader(Texture texture) => texture == null || Inputs.Uses.ExternalTextures.Contains(texture);

        public bool MayUseForFallback(Material material, string name)
        {
            if (material == null || material.shader == null || string.IsNullOrEmpty(name)) return true;
            if (VrcFallbackPropertyContract.Tag(material) == "Hidden") return false;
            int index = material.shader.FindPropertyIndex(name);
            return Inputs.Fallbacks.MayUse(material, name) || index >= 0 &&
                (material.shader.GetPropertyFlags(index) & (ShaderPropertyFlags.MainTexture | ShaderPropertyFlags.MainColor)) != 0;
        }

        public bool MayControlRenderState(Material material, string name)
        {
            if (material == null || material.shader == null || string.IsNullOrEmpty(name)) return true;
            var source = Inputs.Shaders.GetPrograms(material.shader);
            return source.Uncertain != null || !source.ShaderLabStatesComplete || source.ShaderLabStateIdentifiers.Contains(name);
        }

        public bool MayRead(Material material, Renderer renderer, string name)
        {
            if (!Known(renderer, material)) return true;
            var state = Inputs.Inputs(renderer);
            return state.Unknown || Inputs.Shaders.MayRead(material, renderer, Inputs.Index, name, state.Properties, Target);
        }

        /// <summary>
        /// Proves a scalar for draws using this material on this renderer.
        /// A slot swap may choose another material with a different value.
        /// Check every user of a shared resource before rewriting it.
        /// </summary>
        public bool TryGetConstant(Renderer renderer, Material material, string property, out float value)
        {
            value = default;
            return Known(renderer, material) && !string.IsNullOrEmpty(property) &&
                Input(renderer, property) == MaterialInputKind.Static &&
                Inputs.Index.MaterialInputs.ConstantUniforms(renderer, material, Inputs.Uses.Swaps).TryGetValue(property, out value);
        }

        private bool Known(Renderer renderer, Material material) => renderer != null && material != null && !IsProtected(material) &&
            Inputs.Uses.Materials.TryGetValue(material, out var users) && users.Contains(renderer);

        /// <summary>
        /// Classifies renderer-wide property writers, independently of material-slot swaps.
        /// A fully driven value is still dynamic. It must not be folded into a texture.
        /// </summary>
        public MaterialInputKind Input(Renderer renderer, string property)
        {
            if (renderer == null || string.IsNullOrEmpty(property) || !renderer.transform.IsChildOf(Inputs.Avatar.transform) ||
                renderer.HasPropertyBlock()) return MaterialInputKind.Unknown;
            var state = Inputs.Inputs(renderer);
            if (state.Unknown || state.External.Contains(property)) return MaterialInputKind.Unknown;
            if (!state.Properties.Contains(property)) return MaterialInputKind.Static;
            var channels = state.Profile(property);
            if (channels == null) return MaterialInputKind.Unknown;
            return Inputs.Index.MaterialInputs.FullyDriven(renderer, property, channels.Keys.ToArray())
                ? MaterialInputKind.FullyDriven : MaterialInputKind.Animated;
        }

        /// <summary>
        /// Proves identical animated outputs, including controller identity, curve keys, masks
        /// and observable native defaults. Two static properties are not an animated signal.
        /// </summary>
        public bool HaveEquivalentBindings(Renderer first, Renderer second, string property)
        {
            if (Input(first, property) < MaterialInputKind.Animated || Input(second, property) < MaterialInputKind.Animated)
                return false;
            if (first == second) return true;
            var a = Inputs.Inputs(first);
            var b = Inputs.Inputs(second);
            var left = a.Profile(property);
            var right = b.Profile(property);
            if (first.GetType() != second.GetType() || a.Slots.Count != 0 || b.Slots.Count != 0 ||
                !MeshMaterialAnimationPlan.SameProfile(left, right)) return false;
            string Mask(Renderer r) => MeshMergeAnalysis.MaskCoverage(Inputs.Avatar, r.transform, Inputs.Index, typeof(Renderer));
            if (Mask(first) != Mask(second)) return false;
            return Inputs.Index.MaterialInputs.RelocationIncompatibility(first, second, property,
                left.Keys.OrderBy(n => n, StringComparer.Ordinal).ToArray(), true, false) == null;
        }

        /// <summary>Checks the texture binding and its derived data. Animated tiling is independent.</summary>
        public bool MayChangeTexture(Material material, string property) =>
            MayChangeTexture(material, property, includeTransform: false);

        /// <summary>
        /// Also check tiling and offset when the caller needs a fixed UV mapping.
        /// Replacing texture data alone leaves the transform in place.
        /// </summary>
        public bool MayChangeTexture(Material material, string property, bool includeTransform)
        {
            if (IsProtected(material) || string.IsNullOrEmpty(property) || !material.HasProperty(property)) return true;
            int index = material.shader.FindPropertyIndex(property);
            if (index < 0 || material.shader.GetPropertyType(index) != ShaderPropertyType.Texture ||
                (material.shader.GetPropertyFlags(index) & ShaderPropertyFlags.PerRendererData) != 0) return true;
            var family = UnusedMaterialResources.InputFamily(property, Inputs.Shaders.Get(material.shader));
            if (includeTransform) family.Add(property + "_ST");
            foreach (var r in Inputs.Uses.Materials[material])
            {
                var state = Inputs.Inputs(r);
                if (state.Unknown || state.Properties.Overlaps(family)) return true;
            }
            return false;
        }
    }
}
