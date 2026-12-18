using System;
using System.Collections.Generic;
using UnityEngine;

namespace Noname.AvatarTools
{
    [AddComponentMenu("Noname/ALTO Trace And Optimize Objects")]
    [DisallowMultipleComponent]
    [UnityEngine.Scripting.APIUpdating.MovedFrom(true, "Noname.AvatarTools", "Noname.AdvancedAvatarOptimizer", "AdvancedTraceAndOptimizeObjects")]
    public sealed class ALTOTraceAndOptimizeObjects : ALTOOptimizationComponent
    {
        [Tooltip("Remove unused sensor parameter declarations and disable Contact Advanced Parameters groups when every output is proven unused. Requires a former local consumer or an explicit input-freeze policy. Network, menu, preserved and external outputs are retained. Local Expression declarations are handled jointly when Prune Unused Local Parameters is enabled.")]
        public bool PruneUnusedSensorParameters = true;

        [Tooltip("Remove redundant Active/Enabled curves only when every reachable output equals the initial state. Initial activation and initialization side effects remain unchanged. Occlusion and mesh grouping can use the resulting constant visibility.")]
        public bool BakeConstantVisibility = true;

        [Tooltip("Remove redundant local transform curves and bake proven constant visual positions/scales. Changing authored starting poses requires Optimization Policy permission and no simulation/sensor reader of that pose. Humanoid, physics and constraint writers remain protected. The mesh optimizer can then rebind eligible static skin bones.")]
        public bool BakeConstantTransforms = true;

        [Tooltip("Bake proven constant renderer and light configuration, and remove invariant Contact/PhysBone Collider spatial tracks. Changing visual starting values requires Optimization Policy permission. Lifecycle, native output and simulation initialization fields remain protected.")]
        public bool BakeConstantComponentProperties = true;

        [Tooltip("Remove constraints and transform/activation curves whose outputs cannot reach a renderer, bone, physics object, contact or other runtime consumer. References, scope boundaries and explicit preservation are respected.")]
        public bool RemoveUnusedTransformOutputs = true;

        [Tooltip("Simplify constraints whose behavior is proved redundant: constant zero-weight sources, unchanged local scale, unchanged parent-constraint rest poses, and full parent following representable by hierarchy parenting. Dynamic settings, scale differences, references, scope boundaries and explicit preservation are respected.")]
        public bool RemoveRedundantConstraints = true;

        [Tooltip("Flatten static Transform-only grouping objects when child transforms, activation, animation paths, masks and runtime references remain equivalent. Humanoid and simulation chains, unknown readers and unrepresentable transforms are preserved.")]
        public bool MergeStaticObjects = true;

        [Tooltip("Relocate supported components to an equivalent parent without changing their runtime targets, activation, animation, references or component multiplicity. Unknown and owner-dependent components remain in place. Empty hosts can then be removed by the hierarchy passes.")]
        public bool HoistComponents = true;

        [Tooltip("Replace static helper transforms with equivalent component positions, rotations, dimensions or source offsets. Only proven equivalent spatial settings are changed; native coordinate outputs, dynamic scale and animation interfaces remain protected.")]
        public bool FoldStaticTransformsIntoComponents = true;

        [Tooltip("Assume external animations do not change humanoid bone scale. Enables additional scale-dependent hierarchy, collider and mesh proofs. Humanoid positions and rotations remain dynamic; explicit scale animations, constraints and simulations are still analyzed. Disabled by default because external clips are not available during the build.")]
        public bool AssumeFixedHumanoidBoneScale;

        public ComponentHoistingOptions ComponentHoisting = new();

        [Tooltip("Remove objects and components with no observable runtime consumer after other build generators have finished. Animation writers alone do not preserve an unused object. Bones, constraints, references, external inputs and explicit preservation remain protected.")]
        public bool RemoveUnusedObjects = true;

        [Tooltip("Protect these objects and their descendants from this component and Avatar Optimizer's automatic removal or bone merging.")]
        public List<GameObject> PreserveObjects = new();

        [Tooltip("Protect individual components. Preserved renderers remain separate during AAO automatic renderer merging; texture atlasing can still include them.")]
        public List<Component> PreserveComponents = new();

        // Build-only dependencies for the optional Avatar Optimizer integration. Never serialized.
        [NonSerialized] public Component[] BuildPreservedComponents = Array.Empty<Component>();
    }
}
