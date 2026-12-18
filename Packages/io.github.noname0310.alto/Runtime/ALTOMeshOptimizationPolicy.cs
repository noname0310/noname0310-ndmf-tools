using UnityEngine;

namespace Noname.AvatarTools
{
    [AddComponentMenu("Noname/ALTO Mesh Optimization Policy")]
    public sealed class ALTOMeshOptimizationPolicy : ALTOPlatformOptimizationComponent
    {
        [Tooltip("Allow different object coordinate systems during mesh optimization. World geometry and independent toggles remain protected, but object-space shader effects can change.")]
        public bool AllowCoordinateSpaceChanges;

        [Tooltip("Convert eligible MeshRenderers and unweighted skinned meshes to rigid skinning. Requires coordinate-space changes and Merge Compatible Skinned Meshes in Trace And Optimize Meshes.")]
        public bool ConvertRigidMeshes = true;

        [Tooltip("Allow transparent renderers to merge even though they lose independent camera-distance sorting. Transparency, overlapping surfaces and their ordering relative to other renderers can change. Other compatibility checks still apply.")]
        public bool AllowTransparentSortingChanges;

        [Tooltip("Allow mesh optimization without proving that shaders are independent of mesh IDs and skinning inputs. Vertex/primitive IDs, bone indices and skinning weights may change, affecting index-based masks, deformation and other effects. Also permits shaders whose input usage could not be verified. Other compatibility checks still apply.")]
        public bool AllowShaderIndexChanges;

        [InspectorName("Assume NaN Positions Hide Triangles")]
        [Tooltip("Let Remove Permanently Hidden Geometry discard a triangle if any skinned vertex position is always NaN. This assumes the shader and GPU hide it, even when the target cannot guarantee that behavior. Animated visibility and mesh consumers are still checked.")]
        public bool AssumeNaNPositionsHideTriangles;

        [Tooltip("Allow renderers driven by the same material animation to merge despite different animated starting values. The retained renderer supplies the starting values, including during partial-weight blending and default restoration. Unanimated properties and channels must remain unchanged.")]
        public bool AllowAnimatedMaterialDefaultChanges;

        [Tooltip("Allow compatible slots to merge across intervening materials. Also allow ForwardBase and ForwardAdd draws to be grouped by pass when combining material slots. Overlapping, stencil, lighting and depth effects can change. Requires Merge Identical Material Slots in Trace And Optimize Meshes.")]
        public bool AllowMaterialSlotReordering;

        [Tooltip("When Allow Material Slot Reordering is enabled, also group repeated passes of a compatible shader across material slots. Outlines, stencil, shadows and depth on overlapping surfaces can change. Requires Merge Compatible Materials in Trace And Optimize Materials.")]
        public bool AllowRepeatedPassReordering;

        [Tooltip("Combine isolated render queues up to two positions apart. Preserve the avatar's draw order within each pass. World geometry and other avatars can now draw before or after the entire group. Requires Merge Compatible Materials and Merge Identical Material Slots.")]
        public bool AllowExternalRenderQueueChanges;

        [Tooltip("Combine otherwise compatible materials with different face culling. The fragment shader discards the original hidden faces. This can increase rasterization cost and change fallback rendering. Requires Merge Compatible Materials.")]
        public bool AllowShaderBasedCulling;

        [Tooltip("Combine materials whose color pass blends with earlier draws, even in an opaque queue. Overlapping layers can look different, including when an animation makes clothes translucent. Transparent queues still require Allow Transparent Sorting Changes. Requires Merge Compatible Materials.")]
        public bool AllowBlendedMaterialOrderChanges;

        [Tooltip("Exact private override tags that may differ when merging materials. Use names beginning with an underscore. The merged material keeps the first value. Leave empty to preserve these tags. This does not affect shader properties or render state.")]
        public string[] IgnoredMaterialTags = System.Array.Empty<string>();
    }
}
