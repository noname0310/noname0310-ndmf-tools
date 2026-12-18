using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using Noname.AvatarTools.Analysis;
using Noname.AvatarTools.Build;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Materials
{
    internal static class TextureStorageOptimization
    {
        private sealed class Image
        {
            internal readonly Texture2D Source;
            internal readonly List<(Material Material, string Name)> Uses = new();
            internal bool Protected;
            internal bool ExactOnly;
            internal Texture2D Result;
            internal Image(Texture2D source) { Source = Result = source; }

            internal bool Accepts(MaterialOutputProcessor processor, Texture2D replacement)
            {
                if (processor == null) return true;
                foreach (var (material, property) in Uses)
                {
                    var input = new MaterialTextureUse(material, property, Source);
                    if (!processor.AllowsTextureStorageChange(input, replacement)) return false;
                }
                return true;
            }
        }

        private static bool CanReduce(Image image, MaterialOutputInputs inputs, out int width, out bool normalized)
        {
            width = TexturePayload.CanCompact(image.Source) ? 1 : 4;
            normalized = image.Source.filterMode == FilterMode.Point && image.Source.mipmapCount == 1;
            if (width > 2 && !normalized || image.Protected || !SharedShaderConstantSource.SupportedTarget(inputs.Target)) return false;
            foreach (var use in image.Uses)
            {
                var shader = use.Material.shader;
                int index = shader.FindPropertyIndex(use.Name);
                if (index < 0 || shader.GetPropertyType(index) != ShaderPropertyType.Texture ||
                    shader.GetPropertyTextureDimension(index) != TextureDimension.Tex2D ||
                    (shader.GetPropertyFlags(index) & (ShaderPropertyFlags.PerRendererData | ShaderPropertyFlags.MainTexture |
                        ShaderPropertyFlags.Normal)) != 0 || inputs.Fallbacks.MayUse(use.Material, use.Name)) return false;
                var program = inputs.Source(shader);
                if (!program.Reads(use.Name, out int required, out bool onlyNormalized)) return false;
                width = Math.Max(width, required); normalized &= onlyNormalized;
                if (width > 2 && !normalized) return false;
                var pass = inputs.Shaders.GetPrograms(shader);
                if (pass.Uncertain != null || !pass.ShaderLabStatesComplete || pass.Passes.Count == 0 ||
                    pass.Passes.Count != program.Programs.Count || pass.ShaderLabStateIdentifiers.Contains(use.Name)) return false;
                var proof = inputs.Shaders.Get(shader);
                if (proof.Uncertain != null || proof.FixedFunctionUncertain != null) return false;
                var family = UnusedMaterialResources.InputFamily(use.Name, proof);
                if (pass.ShaderLabStateIdentifiers.Overlaps(family)) return false;
                foreach (var renderer in inputs.Uses.Materials[use.Material])
                {
                    var writers = inputs.Inputs(renderer);
                    if (writers.Unknown || writers.Properties.Overlaps(family)) return false;
                }
            }
            return width <= 2 || normalized;
        }

        // The content hash only selects candidates. Compare the entire byte
        // chain after checking all sampling settings, even for equal hashes.
        private static void Share(List<Image> images, MaterialOutputProcessor processor, bool shareStreaming)
        {
            var candidates = new Dictionary<(Hash128, int, int, TextureFormat, int), List<Texture2D>>();
            foreach (var image in images)
            {
                if (image.Protected || !shareStreaming && image.Source.streamingMipmaps) continue;
                var texture = image.Result;
                var hash = texture.imageContentsHash;
                if (!hash.isValid && !texture.isReadable) continue;
                var key = (hash, texture.width, texture.height, texture.format, texture.mipmapCount);
                if (!candidates.TryGetValue(key, out var list)) candidates.Add(key, list = new());
                foreach (var existing in list)
                    if (TexturePayload.Equal(existing, texture, shareStreaming) && image.Accepts(processor, existing))
                    { image.Result = existing; break; }
                if (image.Result == texture) list.Add(texture);
            }
        }

        // An exact alias between existing, unanimated particle surfaces only
        // changes serialized ownership. It cannot change a mesh slot, the set
        // of shader inputs, or a material animation. The packing worklist still
        // invalidates references and observes the new users on its next pass.
        internal static bool OnlySharesStaticParticleMaterials(MaterialOutputInputs before, OptimizationChanges change)
        {
            if (change.Domains != AnalysisDomain.Materials || change.ReferenceOwners == null ||
                change.ReferenceOwners.Count == 0) return false;
            foreach (var owner in change.ReferenceOwners)
            {
                if (!(owner is ParticleSystemRenderer renderer) || before.Index.ForObject(renderer).Count != 0) return false;
                foreach (var material in renderer.sharedMaterials)
                {
                    if (material == null) continue;
                    if (!before.Uses.RestrictedSurfaces.Contains(material) ||
                        !before.Uses.Materials.TryGetValue(material, out var users)) return false;
                    foreach (var user in users)
                        if (!(user is ParticleSystemRenderer) || before.Index.ForObject(user).Count != 0) return false;
                }
            }
            return true;
        }

        internal static OptimizationChanges Apply(MaterialOutputInputs inputs, bool shareMaterials,
            Action<Object> save, IList<string> diagnostics, MaterialOutputProcessor processor = null,
            bool shareStreaming = true)
        {
            if (inputs.Issue != null) return default;
            var images = new Dictionary<Texture2D, Image>();
            foreach (var pair in inputs.Uses.Materials)
            {
                var material = pair.Key;
                bool protectedUse = !inputs.SupportsSurfaceStorage(material);
                foreach (var resource in UnusedMaterialResources.Textures(material))
                {
                    if (!(resource.Texture is Texture2D texture)) continue;
                    if (!images.TryGetValue(texture, out var image))
                    {
                        images.Add(texture, image = new Image(texture));
                        image.Protected = inputs.Uses.ExternalTextures.Contains(texture) ||
                            !TexturePayload.Supported(texture, readStreaming: true) || processor?.Retain(texture) == true;
                    }
                    image.Protected |= protectedUse || !material.HasProperty(resource.Property);
                    image.ExactOnly |= inputs.Uses.RestrictedSurfaces.Contains(material);
                    image.Uses.Add((material, resource.Property));
                }
            }

            var created = new HashSet<Object>();
            var analysis = new AvatarMaterialAnalysis(inputs);
            try
            {
                var ordered = images.Values.ToList();
                foreach (var image in ordered)
                {
                    if (image.Protected || image.ExactOnly || !SharedShaderConstantSource.SupportedTarget(inputs.Target)) continue;
                    Texture2D result;
                    if (image.Source.format == TextureFormat.DXT5)
                    {
                        // A normal map can store X in alpha. An unfamiliar
                        // shader or fallback must retain the full vector.
                        bool needAlpha = image.Uses.Any(u =>
                            inputs.Source(u.Material.shader).Issue != null ||
                            (analysis.SampledChannels(u.Material, u.Name) & TextureChannels.Alpha) != 0);
                        result = TexturePayload.CompactOpaqueBlocks(image.Source, needAlpha);
                    }
                    else if (CanReduce(image, inputs, out int width, out bool normalized))
                        result = TexturePayload.Compact(image.Source, width, normalized);
                    else continue;
                    if (result == null) continue;
                    created.Add(result);
                    if (image.Accepts(processor, result)) image.Result = result;
                }
                Share(ordered, processor, shareStreaming);

                var copies = new Dictionary<Material, Material>();
                long before = 0, after = 0;
                int changed = 0, shared = 0;
                var newTextures = new HashSet<Texture2D>();
                foreach (var image in ordered)
                {
                    if (image.Result == image.Source) continue;
                    changed++; before += TexturePayload.Bytes(image.Source);
                    if (created.Contains(image.Result) && newTextures.Add(image.Result)) after += TexturePayload.Bytes(image.Result);
                    foreach (var use in image.Uses)
                    {
                        if (!copies.TryGetValue(use.Material, out var copy))
                        {
                            copies.Add(use.Material, copy = Object.Instantiate(use.Material));
                            copy.name = use.Material.name + " (ALTO textures)";
                            created.Add(copy);
                        }
                        copy.SetTexture(use.Name, image.Result);
                    }
                }
                if (shareMaterials)
                {
                    // Cleaned references or specialization may make old
                    // materials equivalent even without a texture conversion.
                    var groups = new Dictionary<Shader, List<Material>>();
                    foreach (var original in inputs.Uses.Materials.Keys)
                    {
                        if (!inputs.SupportsSurfaceStorage(original)) continue;
                        if (!copies.TryGetValue(original, out var copy)) copy = original;
                        if (!groups.TryGetValue(copy.shader, out var group)) groups.Add(copy.shader, group = new());
                        var canonical = group.Find(m => SavedMaterialProperties.Equivalent(m, copy));
                        if (canonical == null) group.Add(copy);
                        else { copies[original] = canonical; shared++; }
                    }
                }
                if (copies.Count == 0) return default;
                foreach (var tex in newTextures) { save(tex); created.Remove(tex); }
                foreach (var pair in copies)
                {
                    if (!created.Contains(pair.Value)) continue;
                    save(pair.Value); created.Remove(pair.Value);
                    ObjectRegistry.RegisterReplacedObject(pair.Key, pair.Value);
                }
                var owners = new HashSet<Object>();
                bool animation = inputs.Uses.Replace(inputs.Avatar, copies, inputs.References, inputs.Facts, owner => owners.Add(owner));
                diagnostics?.Add($"Texture storage optimized {changed} images, saved {before - after} bytes of mip data and shared {shared} equivalent materials.");
                return new OptimizationChanges(copies.Count, AnalysisDomain.Materials |
                    (animation ? AnalysisDomain.Animation : AnalysisDomain.None), owners);
            }
            finally
            {
                analysis.Close();
                foreach (var asset in created) if (asset != null && !EditorUtility.IsPersistent(asset)) Object.DestroyImmediate(asset);
            }
        }
    }
}
