using System;
using System.Collections.Generic;
using UnityEngine;

namespace Noname.AvatarTools
{
    public enum MaterialMergeStrategy
    {
        PrioritizePerformance,
        MinimizeMaterialSlots
    }

    [AddComponentMenu("Noname/ALTO Trace And Optimize Materials")]
    [DisallowMultipleComponent]
    [UnityEngine.Scripting.APIUpdating.MovedFrom(true, "Noname.AvatarTools", "Noname.AdvancedAvatarOptimizer", "AdvancedTraceAndOptimizeMaterials")]
    public sealed class ALTOTraceAndOptimizeMaterials : ALTOOptimizationComponent
    {
        [Tooltip("Bake supported static lilToon main color adjustments and secondary textures into a generated main texture on PC and mobile. Animated or unsupported settings are retained. Uses lilToon's texture baker; filtering, mipmaps and shader fallback appearance can differ from runtime composition.")]
        public bool BakeLilToonMainTextures;

        [Tooltip("Replace verified immutable numeric shader inputs with shared constants after all material processing. Every use of a shader must agree on each value; animated or externally written inputs remain uniforms. Produces one replacement per shader, without per-material shader permutations. Unsupported source contracts and mobile shader allowlists remain protected.")]
        public bool BakeConstantShaderInputs;

        [Tooltip("Remove saved properties and texture references only when no shader branch, dependency or VRChat fallback can use them. Source assets and Material Variants are retained.")]
        public bool RemoveUnusedSavedProperties = true;

        [Tooltip("Remove texture references only after proving that no executable shader pass, reachable variant, animation, sampler state, derived texture value or VRChat fallback can observe them. Uses immutable material values for analysis without requiring shader replacement. Unknown uses and externally produced textures are retained.")]
        public bool RemoveUnusedMaterialResources = true;

        [Tooltip("Share materials only when their serialized rendering settings, shader, keywords, tags, properties and textures match exactly. Editor labels may differ.")]
        public bool ShareEquivalentMaterials = true;

        [Tooltip("Share byte-identical texture data with matching sampling settings. Compact supported masks only when the exact sampled channels and every mip can be preserved. Does not resample images or change UVs.")]
        public bool OptimizeTextureStorage = true;

        [Tooltip("Share identical streamed textures with matching mip chains, priority and sampling settings. Their renderers then request mip levels for the same texture. Disable to keep independent loading decisions.")]
        public bool ShareStreamingTextures = true;

        [Tooltip("On supported PC targets, combine compatible mesh slots into one draw using a per-vertex material index. Pass state, keywords and the original VRChat Safety Fallback must match. Combining nonadjacent slots or regrouping additional lighting passes requires Allow Material Slot Reordering. First-time shader validation can be expensive.")]
        public bool MergeCompatibleMaterials;

        [Tooltip("Prioritize Performance favors small value tables and compatible texture layouts. Minimize Material Slots also accepts more costly lookups and independent texture samples. Both strategies require the same rendering and animation safety checks.")]
        public MaterialMergeStrategy MergeStrategy = MaterialMergeStrategy.PrioritizePerformance;

        [Tooltip("Keep these materials unchanged by this component.")]
        public List<Material> PreserveMaterials = new();

        [NonSerialized] public Renderer[] BuildInputRenderers = Array.Empty<Renderer>();
    }
}
