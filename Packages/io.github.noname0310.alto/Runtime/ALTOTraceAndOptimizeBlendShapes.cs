using System.Collections.Generic;
using nadena.dev.ndmf;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

namespace Noname.AvatarTools
{
    [AddComponentMenu("Noname/ALTO Trace And Optimize BlendShapes")]
    [DisallowMultipleComponent]
    [UnityEngine.Scripting.APIUpdating.MovedFrom(true, "Noname.AvatarTools", "Noname.AdvancedAvatarOptimizer", "AdvancedTraceAndOptimizeBlendShapes")]
    public sealed class ALTOTraceAndOptimizeBlendShapes : MonoBehaviour, INDMFEditorOnly
    {
        [Tooltip("Optional replacement for this object's subtree. Must belong to the same avatar.")]
        public Transform ScopeRoot;

        [Tooltip("Preserve recognized Japanese and English MMD morph names in every scoped renderer.")]
        public bool PreserveMmdBlendShapes = true;

        [Tooltip("Remove BlendShapes whose position, normal and tangent deltas are exactly zero on every vertex used by any submesh, in every frame. Includes empty separators and shapes left ineffective by geometry removal. Protected shapes are retained.")]
        public bool RemoveIneffectiveBlendShapes = true;

        [Tooltip("Bake BlendShapes whose final animation output is provably constant, including nonzero values and fixed Blend Tree results. Changing authored starting weights requires Optimization Policy permission. Protected shapes and runtime-driven outputs remain intact.")]
        public bool FreezeConstantAnimatedBlendShapes = true;

        [UnityEngine.Serialization.FormerlySerializedAs("OptimizeZeroResetAnimations")]
        [Tooltip("Merge shapes with identical animation coverage and proportional weights relative to their current defaults. Includes matching multi-frame deformation and proportional curves. Independent controls, unsafe amplification and additive animation are preserved.")]
        public bool MergeProportionalBlendShapes = true;

        [Tooltip("Replace sequences of accumulating deformations with complete poses to reduce the number of simultaneously active BlendShapes. Requires BlendShape and animation output rounding permissions. May increase sparse frame data by up to 10% per sequence.")]
        public bool OptimizeCumulativeBlendShapes = true;

        [Tooltip("Ignore states proven unreachable by transition and parameter analysis. Runtime inputs and uncertain paths are preserved. This does not remove states from the controller.")]
        public bool IgnoreUnreachableStates = true;

        [Tooltip("Ignore these clips when deciding which BlendShapes to freeze or merge in this scope. Bindings to optimized shapes are removed from their build copies. Other animation tracks are retained.")]
        public List<AnimationClip> ExcludedAnimations = new();

        public VRCAvatarDescriptor FindDescriptor()
        {
            for (var current = transform; current != null; current = current.parent)
            {
                var descriptor = current.GetComponent<VRCAvatarDescriptor>();
                if (descriptor != null) return descriptor;
            }
            return null;
        }
    }
}
