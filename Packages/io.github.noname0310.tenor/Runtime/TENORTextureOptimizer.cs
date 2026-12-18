using System.Collections.Generic;
using UnityEngine;

namespace Noname.AvatarTools.Tenor
{
    public enum TextureQuality { High, Balanced, Compact, Custom }
    public enum SafetyAppearance { PreserveOriginal, Atlas, ColorOnly }
    public enum SafetyAtlasSize { Size128 = 128, Size256 = 256, Size512 = 512, Size1024 = 1024, Size2048 = 2048 }

    [DisallowMultipleComponent, AddComponentMenu("TENOR/TENOR Texture Optimizer")]
    public sealed class TENORTextureOptimizer : ALTOOptimizationComponent
    {
        [Tooltip("Compare texture encodings and lower resolutions. Changes are limited to the built avatar.")]
        public bool OptimizeTextures = true;

        [Tooltip("Only resize textures with proven filtered reads. When off, uncertain readers also need a recognized surface role supported by the image. Rules cannot override a detected hazard. Explicit texel reads and excluded resources stay protected.")]
        public bool StrictTextureSampling;

        [Tooltip("Shared presets for surface hints and protected inputs. Use Assets > Create > TENOR > Texture Rules to add your own. Leave the list empty to disable preset hints. Preserve always takes priority.")]
        public List<TENORTextureRules> TextureRuleSets = new();

#if UNITY_EDITOR
        public const string SettingsTemplatePath =
            "Packages/io.github.noname0310.tenor/Prefabs/TextureOptimizationSettings.prefab";

        // A preset can also come from an older prefab or a serialized
        // override of the enum alone. Start editing from the active values.
        private void OnValidate()
        {
            if (Quality != TextureQuality.Custom) Parameters = TextureQualitySettings.Preset(Quality);
        }

        // Copy references only when the user adds or resets the component.
        // A list cleared in the inspector must stay empty across builds.
        private void Reset()
        {
            var settings = UnityEditor.AssetDatabase.LoadAssetAtPath<GameObject>(SettingsTemplatePath);
            var defaults = settings != null ? settings.GetComponentInChildren<TENORTextureOptimizer>(true) : null;
            TextureRuleSets = defaults != null && defaults.TextureRuleSets != null
                ? new List<TENORTextureRules>(defaults.TextureRuleSets)
                : new List<TENORTextureRules>();
        }
#endif

        [Tooltip("Higher quality protects small details at the cost of additional texture memory.")]
        public TextureQuality Quality = TextureQuality.Balanced;
        public TextureQualitySettings Parameters = new();

        public TextureQualitySettings ResolveQuality() => Quality == TextureQuality.Custom
            ? (Parameters ?? new TextureQualitySettings()).Snapshot()
            : TextureQualitySettings.Preset(Quality);

        [Tooltip("Page budget shared across compatible groups. Distinct reference materials each require at least one page. This limit is independent of the quality preset.")]
        [Min(1)] public int MaximumAtlasPages = 2;

        [UnityEngine.Serialization.FormerlySerializedAs("CreateMobileAtlas")]
        [Tooltip("Create a standalone base color atlas when no ALTO Material Atlas applies. Compatible ALTO groups already use TENOR for layout and encoding.")]
        public bool CreateBaseColorAtlas;

        [UnityEngine.Serialization.FormerlySerializedAs("MobileReference")]
        [Tooltip("The material used by every generated page. It must have a _MainTex texture property.")]
        public Material AtlasReference;

        [Tooltip("Before Generators applies the reference shader before other tools can discard incompatible materials. After Generators keeps the original shaders available to those tools. Both pack UVs after mesh reduction.")]
        public AtlasMaterialConversionTiming MaterialConversion = AtlasMaterialConversionTiming.AfterGenerators;

        [Tooltip("Take over existing TexTransTool UV0 atlases only when every consumer and material can participate. Explicit ALTO Material Atlas settings always take precedence.")]
        public bool ReplaceCoveredAtlases;

        [Tooltip("Let different materials and shaders reuse a texture or store independent masks in its unused channels. This also works with material merging disabled. When Optimize Textures is off, only exact sharing is used.")]
        public bool ShareTextures = true;

        [Tooltip("Allow generated shaders to share images between different draws. This can take longer on the first build. Materials keep their render settings and independent animations.")]
        public bool ShareWithShaderDecoders;

        [Tooltip("Allow compatible material slots to share their texture resources. Requires material merging in ALTO.")]
        public bool PackMaterialTextures = true;

        [Tooltip("Appearance when VRChat replaces the avatar shader for safety. Preserve Original keeps slots separate if their fallback images differ.")]
        public SafetyAppearance SafetyFallback = SafetyAppearance.Atlas;

        [Tooltip("Prioritize the main texture, tint and cutout when VRChat blocks custom shaders. Other fallback details such as smoothness and normal maps can be shared or omitted. Preserve Original always uses strict matching.")]
        public bool AllowSecondaryFallbackChanges = true;

        [Tooltip("Resolution of the shared fallback atlas. For separate draws, this caps the longer side of each fallback image.")]
        public SafetyAtlasSize AtlasSize = SafetyAtlasSize.Size256;

        [Tooltip("Do not encode or repack these textures. Shared textures are protected across renderers. Independently configured atlas tools use their own selection.")]
        public List<Texture2D> PreserveTextures = new();
    }
}
