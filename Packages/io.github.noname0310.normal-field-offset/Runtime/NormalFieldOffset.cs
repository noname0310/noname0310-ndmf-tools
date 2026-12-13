using nadena.dev.ndmf;
using UnityEngine;
using System.Collections.Generic;

namespace Noname.AvatarTools
{
    /// <summary>Build-time clothing displacement using another renderer's surface normals.</summary>
    [AddComponentMenu("Noname/Normal Field Offset")]
    [DisallowMultipleComponent]
    [RequireComponent(typeof(SkinnedMeshRenderer))]
    public sealed class NormalFieldOffset : MonoBehaviour, INDMFEditorOnly
    {
        [Tooltip("The body renderer that supplies the normal field. Its surface is sampled before MA mesh deletion.")]
        public SkinnedMeshRenderer TargetBody;

        [Tooltip("Displacement in world-space meters in the setup pose. Positive = along the body's outward normals; " +
                 "negative = inward.")]
        public float Offset = 0.002f;

        [Min(0)]
        [Tooltip("Only offset vertices this close to the body (meters). 0 = unlimited. The last 20% fades smoothly " +
                 "to zero.")]
        public float MaxDistance;

        public bool CustomDistanceFalloff;
        public AnimationCurve DistanceProfile =
            new AnimationCurve(new Keyframe(0, 1), new Keyframe(.8f, 1), new Keyframe(1, 0));
        [Range(0, 1)]
        public float ClothingNormalBlend;
        public bool OffsetEdges;
        public float ExtraEdgeOffset = .001f;
        public ContactEdgeMode BoundarySelection;
        public List<ContactEdge> SelectedLoops = new List<ContactEdge>();
        [Min(0)]
        public float HemWidthMm = 1.5f;
        [Min(.1f)]
        public float EdgeFalloffMm = 12;
        public AnimationCurve EdgeProfile = AnimationCurve.EaseInOut(0, 1, 1, 0);
        public List<BoneInfluence> LimitToBones = new List<BoneInfluence>();
        public List<BoneInfluence> ProtectBones = new List<BoneInfluence>();
        public List<ContactRegion> Masks = new List<ContactRegion>();
    }
}
