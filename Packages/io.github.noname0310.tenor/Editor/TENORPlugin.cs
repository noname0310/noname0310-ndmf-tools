using System;
using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf;
using Noname.AvatarTools.Materials;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

[assembly: ExportsPlugin(typeof(Noname.AvatarTools.Tenor.TENORPlugin))]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Noname.TENOR.Tests")]

namespace Noname.AvatarTools.Tenor
{
    [RunsOnAllPlatforms]
    public sealed class TENORPlugin : Plugin<TENORPlugin>
    {
        public override string QualifiedName => "noname.tenor";
        public override string DisplayName => "TENOR";

        protected override void Configure()
        {
            InPhase(BuildPhase.Resolving).AfterPlugin("noname.alto")
                .Run("Capture texture settings", Capture);
        }

        internal static void Capture(BuildContext context)
        {
            foreach (var component in context.AvatarRootObject.GetComponentsInChildren<TENORTextureOptimizer>(true))
            {
                if (component.enabled && (component.OptimizeTextures || component.ShareTextures || component.PackMaterialTextures || component.CreateBaseColorAtlas))
                    MaterialOutputProcessor.Register(context, component, new TextureProcessor(component, context.AvatarRootObject));
                Object.DestroyImmediate(component);
            }
        }
    }

    internal sealed class TextureProcessor : MaterialOutputProcessor
    {
        private readonly bool optimize, strictSampling, share, pack, useViews, createAtlas;
        private readonly Material atlasReference;
        // One error budget per input. An image with accumulated error
        // cannot pay a second time. Normals require an angular metric,
        // including when the importer is the only source of that fact.
        private readonly HashSet<Texture2D> noLossyPacking = new();
        private readonly TextureQualitySettings quality;
        private readonly SafetyAppearance appearance;
        private readonly bool simplifyFallback;
        private readonly SafetyAtlasSize size;
        public override int MaximumAtlasPages { get; }
        private readonly HashSet<Texture2D> kept;
        private readonly HashSet<ObjectReference> references;
        private readonly SurfaceRuleBook rules;

        private readonly HashSet<(ObjectReference, string)> preservedSlots = new();

        internal TextureProcessor(TENORTextureOptimizer component, GameObject avatar = null)
        {
            optimize = component.OptimizeTextures;
            strictSampling = component.StrictTextureSampling;
            rules = new SurfaceRuleBook(component.TextureRuleSets);
            share = component.ShareTextures;
            useViews = component.ShareTextures && component.ShareWithShaderDecoders;
            pack = component.PackMaterialTextures;
            quality = component.ResolveQuality();
            MaximumAtlasPages = Math.Max(1, component.MaximumAtlasPages);
            createAtlas = component.CreateBaseColorAtlas;
            atlasReference = component.AtlasReference;
            DefaultAtlasMaterialConversion = component.MaterialConversion;
            ReplaceCoveredAtlases = component.ReplaceCoveredAtlases;
            appearance = component.SafetyFallback;
            simplifyFallback = component.AllowSecondaryFallbackChanges;
            size = component.AtlasSize;
            kept = new HashSet<Texture2D>((component.PreserveTextures ?? new List<Texture2D>()).Where(t => t != null));
            references = new HashSet<ObjectReference>(kept.Select(t => ObjectRegistry.GetReference(t)));
            if (kept.Count != 0 && avatar != null) CapturePreservedSlots(avatar);
        }

        // A UV packer may replace the image without registering the new
        // texture, but keep the material's identity. Capture its slots before
        // in-place edits. Never match generated textures by name.
        private void CapturePreservedSlots(GameObject avatar)
        {
            var seen = new HashSet<Material>();
            var materials = new List<Material>();
            foreach (var renderer in avatar.GetComponentsInChildren<Renderer>(true))
            {
                renderer.GetSharedMaterials(materials);
                foreach (var material in materials)
                {
                    if (material == null || material.shader == null || !seen.Add(material)) continue;
                    foreach (var property in material.GetTexturePropertyNames())
                        if (material.GetTexture(property) is Texture2D image && Protected(image))
                            preservedSlots.Add((ObjectRegistry.GetReference(material), property));
                }
            }
        }

        internal bool PreservedSlot(Material material, string property)
        {
            if (references.Count == 0 || material == null) return false;
            var reference = ObjectRegistry.GetReference(material);
            if (preservedSlots.Contains((reference, property))) return true;
            // A swap clip may be the only reference to the source material.
            return reference.Object is Material original && original != null && original != material &&
                original.HasTexture(property) && original.GetTexture(property) is Texture2D image && Protected(image);
        }

        public override MaterialAtlasGroup CreateDefaultAtlas(BuildTarget target)
        {
            if (!createAtlas) return null;
            var material = atlasReference;
            if (material == null || material.shader == null || !material.HasTexture("_MainTex"))
                throw new InvalidOperationException("Choose an atlas reference material with a _MainTex texture property.");
            int resolution = (int)quality.MaximumAtlasSize;
            return new MaterialAtlasGroup
            {
                Name = "Base Color", ReferenceMaterial = material, AtlasSize = resolution,
                PaddingPixels = Math.Min(8, resolution >> 5),
                Compression = quality.AtlasEncoding, GenerateMipMaps = true
            };
        }

        public override AtlasMaterialConversionTiming DefaultAtlasMaterialConversion { get; }
        public override bool ReplaceCoveredAtlases { get; }
        public override bool LayoutAfterMeshReduction => true;

        // A pixel page carries one color sample per texel. Preserve authored
        // mappings that need other channels or manual resolution priorities
        // by leaving their entire UV transaction to ALTO.
        internal static bool Compatible(MaterialAtlasGroup group) =>
            group != null && group.GenerateMipMaps && group.TextureMappings?.Count == 1 &&
            group.TextureMappings[0] is { Linear: false } mapping &&
            mapping.MissingTextureColor.Equals(Color.white) &&
            !(group.ResolutionPriorities?.Count > 0);

        public override bool SupportsAuthoredAtlas(MaterialAtlasGroup group) => Compatible(group);

        public override IReadOnlyList<MaterialAtlasPage> LayoutAtlas(MaterialAtlasLayoutRequest request)
        {
            var settings = quality.Snapshot();
            settings.MaximumAtlasSize = (TextureExtent)request.Group.AtlasSize;
            settings.AtlasEncoding = request.Group.Compression;
            return BaseColorAtlasLayout.Plan(request.Surfaces, settings, request.MaximumPages,
                request.Target, request.IsAuthored ? request.Group.PaddingPixels : 0);
        }

        public override bool PreferOriginalAtlasTexture(Texture2D source, Texture2D atlas, BuildTarget target)
        {
            if (!createAtlas || source == null || atlas == null || !source.streamingMipmaps ||
                !TextureSelection.Supported(source) || source.mipmapCount < 2 ||
                source.isDataSRGB != atlas.isDataSRGB) return false;
            int limit = (int)quality.MaximumAtlasSize;
            if (source.width > limit || source.height > limit) return false;
            // Do not carry a texture imported for another graphics device into
            // a build. This can occur with textures generated by other tools.
            bool compatible = source.format switch
            {
                TextureFormat.DXT1 or TextureFormat.DXT5 or TextureFormat.BC7 =>
                    target == BuildTarget.StandaloneWindows64,
                TextureFormat.ASTC_4x4 or TextureFormat.ASTC_5x5 or TextureFormat.ASTC_6x6 or
                    TextureFormat.ASTC_8x8 => target == BuildTarget.Android || target == BuildTarget.iOS,
                TextureFormat.RGBA32 or TextureFormat.RGB24 => true,
                _ => false
            };
            return compatible && TextureSelection.Size(source) <= TextureSelection.Size(atlas);
        }

        private bool Protected(Texture2D texture) => kept.Contains(texture) ||
            references.Count != 0 && references.Contains(ObjectRegistry.GetReference(texture));

        public override bool PreserveTexture(Texture2D texture) => Protected(texture);

        public override bool AllowsTextureStorageChange(MaterialTextureUse input, Texture2D replacement)
        {
            // Equal pixel data can have different roles. A new name must not
            // erase an exclusion or grant a hint to a different reader.
            if (PreservedSlot(input.Material, input.Property)) return false;
            var shader = input.Material.shader;
            var hint = rules.Match(shader, input.Property, input.Texture.name);
            if ((hint & SurfaceHint.Preserve) != 0 || hint != rules.Match(shader, input.Property, replacement.name))
                return false;
            return !optimize || SurfaceConsumers.ImportType(input.Texture) == SurfaceConsumers.ImportType(replacement);
        }

        public override void OptimizeTextures(AvatarMaterialAnalysis analysis, MaterialTextureReplacements changes)
        {
            // One unsafe consumer vetoes changes to the same image in
            // other materials, later packing passes and generated draws.
            int protectedByRule = 0;
            foreach (var use in analysis.Textures())
            {
                if (!(use.Texture is Texture2D image) || kept.Contains(image)) continue;
                if (PreservedSlot(use.Material, use.Property))
                    kept.Add(image);
                else if ((rules.Match(use.Material.shader, use.Property, image.name) & SurfaceHint.Preserve) != 0)
                {
                    protectedByRule++;
                    kept.Add(image);
                }
                else if (optimize && analysis.HasGeometryTextureUse(use.Material, use.Property))
                    kept.Add(image);
            }
            if (protectedByRule > 0)
                changes.Report($"TENOR preserved {protectedByRule} images by texture rules.");
            if (optimize || share) TextureSelection.Encode(analysis, changes, quality, Protected, optimize, share,
                t => noLossyPacking.Add(t), strictSampling, rules);
        }

        public override bool UsesTextureViews => useViews;

        // Independent draws retain their own UVs and texture transforms.
        // No reliance on a replacement shader copying a private atlas transform.
        // https://creators.vrchat.com/avatars/shader-fallback-system/
        public override int TextureViewFallbackMip(MaterialTextureUse input) =>
            IndependentFallbackLevel(input.Material, input.Property, input.Texture);

        internal int IndependentFallbackLevel(Material material, string property, Texture texture)
        {
            if (!useViews || !optimize || appearance != SafetyAppearance.Atlas || property != "_MainTex" ||
                texture is not Texture2D image || !TextureSelection.Supported(image) ||
                !Enum.IsDefined(typeof(SafetyAtlasSize), size) || Protected(image) ||
                PreservedSlot(material, property)) return 0;

            int limit = (int)size;
            int side = Math.Max(image.width, image.height);
            int level = 0;
            while (side > limit && level + 1 < image.mipmapCount)
            {
                side >>= 1;
                level++;
            }
            // Avoid unexpectedly using a truncated chain above the chosen cap.
            return side <= limit ? level : 0;
        }

        public override void PackTextures(AvatarMaterialAnalysis analysis, MaterialTexturePacking packing)
        {
            if (useViews)
                IndependentPacking.Apply(analysis, packing, quality, optimize, noLossyPacking);
        }

        public override MaterialDrawEncoder GetDrawEncoder(AvatarMaterialAnalysis analysis, Renderer renderer)
        {
            if (!pack) return null;
            return new DrawEncoder(analysis, renderer, appearance, Protected, quality, optimize, noLossyPacking, simplifyFallback);
        }

        public override void PrepareDraws(IReadOnlyList<MaterialDrawEncoding> encodings)
        {
            SafetyAtlas.Prepare(encodings.OfType<SurfaceEncoding>().ToList(), appearance, size);
        }
    }
}
