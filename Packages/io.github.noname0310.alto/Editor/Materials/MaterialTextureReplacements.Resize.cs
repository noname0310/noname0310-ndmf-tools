using System;
using System.Collections.Generic;
using Noname.AvatarTools.Analysis;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.Materials
{
    public sealed partial class MaterialTextureReplacements
    {
        private readonly HashSet<Texture2D> dedicated = new();
        private readonly Dictionary<(Material, string), bool> resizeChecks = new();
        private readonly Dictionary<Renderer, MaterialPropertyBlock[]> blocks = new();
        private readonly Dictionary<Shader, TextureSamplingAnalysis> captures = new();

        /// <summary>
        /// For processors which explicitly allow inferred surface sampling.
        /// This is an exclusion test, not a proof of normalized sampling. The
        /// processor must recognize every consumer and evaluate all channels.
        /// It grants no permission to change a shader, share storage or change
        /// an atlas layout. For a proof use CanReplace and Sampling instead.
        /// </summary>
        public bool CanResizeSurface(Texture2D source)
        {
            _ = view.Inputs;
            if (source == null || source.GetType() != typeof(Texture2D) || source.filterMode == FilterMode.Point ||
                source.mipmapCount <= 1 || retained.Contains(source) || images.ContainsKey(source) ||
                view.HasExternalReader(source) || processor?.Retain(source) == true ||
                !uses.TryGetValue(source, out var consumers)) return false;
            foreach (var use in consumers)
            {
                var key = (use.Material, use.Property);
                if (!resizeChecks.TryGetValue(key, out bool allowed))
                    resizeChecks.Add(key, allowed = AllowsResize(use.Material, use.Property));
                if (!allowed) return false;
            }
            return consumers.Count != 0;
        }

        private bool TrySurfaceReaders(Material material, out HashSet<Renderer> readers)
        {
            readers = null;
            var inputs = view.Inputs;
            return material && material.shader && inputs.Issue == null &&
                !inputs.Uses.DirectShaderReferences.Contains(material.shader) &&
                (!inputs.Protected(material) || inputs.Uses.SurfaceResizeOnly.Contains(material)) &&
                inputs.Uses.Materials.TryGetValue(material, out readers) && readers.Count != 0;
        }

        // A property block can carry unrelated particle or instance data.
        // For surface quality decisions, inspect the requested property and
        // all its aliases on every consumer, including alternative slots.
        private bool Unchanged(Material material, string property, out int slot, out HashSet<string> family,
            bool includeTransform = false)
        {
            slot = -1;
            family = null;
            var inputs = view.Inputs;
            if (string.IsNullOrEmpty(property) || !TrySurfaceReaders(material, out var consumers)) return false;
            slot = material.shader.FindPropertyIndex(property);
            if (slot < 0 || (material.shader.GetPropertyFlags(slot) & ShaderPropertyFlags.PerRendererData) != 0)
                return false;
            family = UnusedMaterialResources.InputFamily(property, inputs.Shaders.Get(material.shader));
            if (includeTransform) family.Add(property + "_ST");
            foreach (var renderer in consumers)
            {
                var writers = inputs.Inputs(renderer);
                if (writers.Unknown || writers.Properties.Overlaps(family)) return false;
                if (renderer.HasPropertyBlock() && Overrides(renderer, family)) return false;
            }
            return true;
        }

        /// <summary>
        /// Read a stable numeric setting such as an alpha cutoff when estimating
        /// surface image error. A different material in the same slot may have
        /// a different value. This grants no permission to change a shader or
        /// to replace the material or its properties.
        /// </summary>
        public bool TryGetSurfaceFloat(Material material, string property, out float value)
        {
            value = default;
            if (!Unchanged(material, property, out int slot, out _)) return false;
            var type = material.shader.GetPropertyType(slot);
            if (type != ShaderPropertyType.Float && type != ShaderPropertyType.Range) return false;
            float current = material.GetFloat(property);
            if (float.IsNaN(current) || float.IsInfinity(current)) return false;
            value = current;
            return true;
        }

        /// <summary>
        /// Collect mesh slot assignments for estimating surface texel density.
        /// A property block can change the mapping without changing these slots.
        /// Check the mapping separately with TryGetSurfaceTiling and
        /// TryGetSurfaceFloat. This never authorizes a draw rewrite.
        /// </summary>
        public bool TryGetSurfaceMeshSlots(Renderer renderer, Material material, List<int> destination)
        {
            if (destination == null) throw new ArgumentNullException(nameof(destination));
            destination.Clear();
            if (!renderer || !TrySurfaceReaders(material, out var users) || !users.Contains(renderer)) return false;
            return view.CollectMeshSlots(renderer, material, destination);
        }

        /// <summary>
        /// Retrieve the fixed XY scale of a texture transform or vector used
        /// to estimate surface quality. Check both the texture and its _ST
        /// aliases across animated slots and renderer or slot property blocks.
        /// </summary>
        public bool TryGetSurfaceTiling(Material material, string property, out Vector2 scale)
        {
            scale = default;
            if (!Unchanged(material, property, out int slot, out _, includeTransform: true)) return false;
            var shader = material.shader;
            Vector2 value;
            switch (shader.GetPropertyType(slot))
            {
                case ShaderPropertyType.Texture:
                    if (shader.GetPropertyTextureDimension(slot) != TextureDimension.Tex2D) return false;
                    value = material.GetTextureScale(property);
                    break;
                case ShaderPropertyType.Vector:
                    value = material.GetVector(property);
                    break;
                default:
                    return false;
            }
            if (float.IsNaN(value.x) || float.IsInfinity(value.x) ||
                float.IsNaN(value.y) || float.IsInfinity(value.y)) return false;
            scale = value;
            return true;
        }

        private bool AllowsResize(Material material, string property)
        {
            if (!Unchanged(material, property, out int slot, out var family)) return false;
            var inputs = view.Inputs;
            var shader = material.shader;
            if (shader.GetPropertyType(slot) != ShaderPropertyType.Texture ||
                shader.GetPropertyTextureDimension(slot) != TextureDimension.Tex2D) return false;
            if (inputs.Shaders.GetPrograms(shader).ShaderLabStateIdentifiers.Overlaps(family) ||
                view.HasGeometryTextureUse(material, property)) return false;
            var access = inputs.Samples(shader).Reads(property);
            return access == TextureSampling.Filtered ||
                access == TextureSampling.ExplicitMip && view.ReadsOnlyBaseLevel(material, property) ||
                access == TextureSampling.Unknown && (!inputs.DependsOnDimensions(shader, property) ||
                    BaseLevelAcrossCapture(material, property));
        }

        private bool BaseLevelAcrossCapture(Material material, string property)
        {
            var shader = material.shader;
            var inputs = view.Inputs;
            if (!captures.TryGetValue(shader, out var samples))
            {
                var program = inputs.DrawSource(shader, MaterialMergeStrategy.MinimizeMaterialSlots);
                samples = program.CaptureSampling(shader, inputs.Shaders.Get(shader));
                captures.Add(shader, samples);
            }
            // Capture is still observable for a draw. Reuse only the scalar
            // proof, and recompute it for every consuming material.
            return view.HasFixedBaseReads(material, property, samples);
        }

        private bool Overrides(Renderer renderer, HashSet<string> names)
        {
            // https://docs.unity3d.com/2022.3/Documentation/ScriptReference/Renderer.GetPropertyBlock.html
            // A slot can receive this material through a swap clip. Check
            // every slot, including slots that currently use another material.
            if (!blocks.TryGetValue(renderer, out var list))
            {
                list = new MaterialPropertyBlock[renderer.sharedMaterials.Length + 1];
                renderer.GetPropertyBlock(list[0] = new MaterialPropertyBlock());
                for (int i = 1; i < list.Length; i++)
                    renderer.GetPropertyBlock(list[i] = new MaterialPropertyBlock(), i - 1);
                blocks.Add(renderer, list);
            }
            foreach (var block in list)
                if (!block.isEmpty)
                    foreach (string name in names)
                        if (block.HasProperty(name)) return true;
            return false;
        }

        /// <summary>
        /// Stage a dedicated lower resolution texture in the same native
        /// storage format, preserving the complete remaining mip chain.
        /// </summary>
        public bool TryResizeSurface(Texture2D source, Texture2D result)
        {
            if (result == null || source == result || result.GetType() != typeof(Texture2D) ||
                uses.ContainsKey(result) || images.ContainsKey(result) || acquired.Contains(result) ||
                EditorUtility.IsPersistent(result) || view.HasExternalReader(result) || !CanResizeSurface(source) ||
                result.graphicsFormat != source.graphicsFormat || result.isDataSRGB != source.isDataSRGB ||
                !TexturePayload.SameSampling(source, result) || result.ignoreMipmapLimit != source.ignoreMipmapLimit ||
                result.mipmapCount < 2 || !result.streamingMipmaps ||
                result.streamingMipmapsPriority != source.streamingMipmapsPriority) return false;
            int shift = source.mipmapCount - result.mipmapCount;
            if (shift <= 0 || shift >= 31 || Math.Max(1,source.width >> shift) != result.width ||
                Math.Max(1,source.height >> shift) != result.height) return false;
            images.Add(source, result);
            acquired.Add(result);
            dedicated.Add(result);
            return true;
        }
    }
}
