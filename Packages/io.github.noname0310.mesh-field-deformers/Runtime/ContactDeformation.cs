using System;
using System.Collections.Generic;
using nadena.dev.ndmf;
using UnityEngine;

namespace Noname.AvatarTools
{
    public enum ContactEdgeMode
    {
        Automatic,
        SelectedLoops,
        Mask
    }

    public enum ContactMaskChannel
    {
        Red,
        Green,
        Blue,
        Alpha
    }

    public enum ContactRegionShape
    {
        Box,
        Sphere,
        Capsule,
        Texture
    }

    public enum ContactControl
    {
        Softness,
        Pull,
        Pressure,
        Recovery,
        Edge,
        Pin
    }

    public enum ContactOperation
    {
        Set,
        Multiply,
        Add
    }

    public enum ContactRecovery
    {
        Uniform,
        BoneAxis,
        Direction
    }

    public enum ContactPreview
    {
        Deformed,
        Softness,
        EdgeInfluence,
        Pressure,
        Displacement
    }

    [Serializable]
    public sealed class BoneInfluence
    {
        public Transform Bone;
        public bool IncludeChildren = true;
        [Range(0, 1)]
        public float Strength = 1;
        public AnimationCurve Falloff = AnimationCurve.Linear(0, 0, 1, 1);
    }

    [Serializable]
    public sealed class ContactRegion
    {
        public ContactControl Control;
        public ContactOperation Operation;
        [Range(-1, 1)]
        public float Value = 1;
        public SkinnedMeshRenderer Renderer;
        public ContactRegionShape Shape;
        public Transform Center;
        public Vector3 Size = new Vector3(.1f, .1f, .1f);
        [Min(0)]
        public float FeatherMm = 5;
        public Texture2D Mask;
        [Min(0)]
        public int MaterialSlot;
        public ContactMaskChannel Channel;
        public bool Invert;
    }

    [Serializable]
    public sealed class ContactEdge
    {
        public SkinnedMeshRenderer Renderer;
        public int Vertex;
        public Vector3 LocalPoint;
        [HideInInspector] public int Topology;
    }

    [Serializable]
    public sealed class OuterMeshWeight
    {
        public SkinnedMeshRenderer Renderer;
        [Range(0, 1)]
        public float Weight = 1;
        public List<SkinnedMeshRenderer> SurfaceFollowers = new List<SkinnedMeshRenderer>();
    }

    [Serializable]
    public sealed class ContactLayerMeshSettings
    {
        public SkinnedMeshRenderer Renderer;
        public List<SkinnedMeshRenderer> SurfaceFollowers = new List<SkinnedMeshRenderer>();
        // Unity zero-fills new fields on existing prefab array overrides.
        // Store a delta so those rows retain the neutral multiplier.
        [HideInInspector] public float SoftnessScaleDelta;
        public float SoftnessScale
        {
            get => 1 + SoftnessScaleDelta;
            set => SoftnessScaleDelta = value - 1;
        }
        [HideInInspector] public float PressureWeightDelta;
        public float PressureWeight
        {
            get => float.IsFinite(PressureWeightDelta) ? Mathf.Clamp01(1 + PressureWeightDelta) : 1;
            set => PressureWeightDelta = float.IsFinite(value) ? Mathf.Clamp01(value) - 1 : 0;
        }
        public bool FixInitialPenetration;
        public bool OverrideAttachment;
        [Range(0, 1)] public float Attachment = 1;
    }

    [Serializable]
    public sealed class ContactLayer
    {
        public List<SkinnedMeshRenderer> Meshes = new List<SkinnedMeshRenderer>();
        [Tooltip("Fit this layer against the surfaces below it and apply pressure even without an outer garment.")]
        public bool ApplyPressure;
        [Min(0)] public float GapMm = .5f;
        [Range(0, 1)] public float Attachment = 1;
        public List<ContactLayerMeshSettings> MeshSettings = new List<ContactLayerMeshSettings>();

        private ContactLayerMeshSettings SettingsFor(SkinnedMeshRenderer renderer)
        {
            if (renderer != null && MeshSettings != null)
                foreach (var item in MeshSettings)
                    if (item != null && item.Renderer == renderer)
                        return item;
            return null;
        }

        public bool FixesInitialPenetration(SkinnedMeshRenderer renderer) =>
            SettingsFor(renderer)?.FixInitialPenetration == true;

        // Only the outgoing load is optional. A passive mesh still receives contact from above.
        public float PressureWeightFor(SkinnedMeshRenderer renderer) =>
            ApplyPressure ? (SettingsFor(renderer)?.PressureWeight ?? 1) : 0;

        public float AttachmentFor(SkinnedMeshRenderer renderer)
        {
            var settings = SettingsFor(renderer);
            return settings != null && settings.OverrideAttachment && float.IsFinite(settings.Attachment)
                ? Mathf.Clamp01(settings.Attachment) : Mathf.Clamp01(Attachment);
        }
    }

    [AddComponentMenu("Noname/Contact Deformation")]
    public sealed class ContactDeformation : MonoBehaviour, INDMFEditorOnly
    {
        public List<SkinnedMeshRenderer> InnerMeshes = new List<SkinnedMeshRenderer>();
        [HideInInspector] public List<ContactLayerMeshSettings> InnerMeshSettings = new List<ContactLayerMeshSettings>();
        // Layer zero keeps the original serialized path and prefab overrides.
        public List<ContactLayer> AdditionalLayers = new List<ContactLayer>();

        public IEnumerable<SkinnedMeshRenderer> AllInnerMeshes()
        {
            foreach (var r in InnerMeshes)
                yield return r;
            foreach (var layer in AdditionalLayers)
                if (layer != null)
                    foreach (var r in layer.Meshes)
                        yield return r;
        }

        public int LayerOf(SkinnedMeshRenderer r)
        {
            for (int i = 0; i < AdditionalLayers.Count; i++)
                if (AdditionalLayers[i] != null && AdditionalLayers[i].Meshes.Contains(r))
                    return i + 1;
            return 0;
        }

        public float GetSoftnessScale(SkinnedMeshRenderer renderer)
        {
            if (renderer == null)
                return 1;
            int layer = LayerOf(renderer);
            var settings = layer == 0 ? InnerMeshSettings : AdditionalLayers[layer - 1].MeshSettings;
            if (settings != null)
                foreach (var entry in settings)
                    if (entry != null && entry.Renderer == renderer && float.IsFinite(entry.SoftnessScale))
                        return Mathf.Clamp(entry.SoftnessScale, 0, 2);
            return 1;
        }

        public float GetFitGapMm(SkinnedMeshRenderer renderer)
        {
            int layer = LayerOf(renderer);
            return layer == 0 ? ClearanceMm : AdditionalLayers[layer - 1].GapMm;
        }

        public List<SkinnedMeshRenderer> OuterMeshes = new List<SkinnedMeshRenderer>();
        // Sparse renderer keys keep existing prefab overrides and list indices intact.
        [HideInInspector] public List<OuterMeshWeight> OuterMeshWeights = new List<OuterMeshWeight>();

        public float GetOuterWeight(SkinnedMeshRenderer renderer)
        {
            foreach (var item in OuterMeshWeights)
                if (item != null && item.Renderer == renderer)
                    return float.IsFinite(item.Weight) ? Mathf.Clamp01(item.Weight) : 1;
            return 1;
        }

        public float GetPressureWeight(SkinnedMeshRenderer renderer)
        {
            int layer = LayerOf(renderer);
            return layer > 0 ? AdditionalLayers[layer - 1].PressureWeightFor(renderer) : GetOuterWeight(renderer);
        }

        public bool PullOuterMeshIn = true;
        [Min(0)]
        public float ClearanceMm = .5f;
        [Min(.1f)]
        public float CaptureMm = 15;
        [Min(0)]
        public float MaximumPullMm = 9;
        [Range(0, 1)]
        public float FitStrength = .9f;
        [Range(0, 1)]
        public float Tension = .3f;
        [Range(0, 1)]
        public float BendingResistance = .7f;
        [Min(0)]
        public float DetailScaleMm = 10;
        public bool PreventFoldovers = true;
        public bool IgnoreCollapsedInnerFaces = true;
        [Range(0, 1)]
        public float ShapePreservation = .7f;
        public bool EdgePressure = true;
        [Tooltip("Ease off pressure and pull on loose PhysBone-driven trim. Keep the fit near its attachment to rigid fabric.")]
        public bool RelaxPhysBoneTrim = true;
        public ContactEdgeMode BoundarySelection;
        public List<ContactEdge> SelectedLoops = new List<ContactEdge>();
        [Min(0)]
        public float HemWidthMm = 1.5f;
        [Min(.1f)]
        public float EdgeFalloffMm = 12;
        [Range(0, 1)]
        public float InteriorFit = .5f;
        [Range(0, 1)]
        public float EdgeFit = 1;
        [Min(0)]
        public float EdgeCompression = 1.5f;
        public AnimationCurve EdgeProfile =
            new AnimationCurve(new Keyframe(0, 1), new Keyframe(.5f, .5f, -1.875f, -1.875f), new Keyframe(1, 0));
        [Range(0, 1)]
        public float EdgeShapePreservation = .85f;
        public bool ResolvePenetration = true;
        public bool FilterContactByBoneWeights = true;
        // Keep the serialized depth so existing contact bands open at the same settings.
        public float CompressionMm = 2;
        public float InnerOffsetMm
        {
            get => -CompressionMm;
            set => CompressionMm = -value;
        }
        [Min(.1f)]
        public float MaximumIndentMm = 12;
        [Min(.1f)]
        public float InfluenceMm = 18;
        [Range(0, 1)]
        public float ContactSmoothing = .65f;
        [Range(0, 1)]
        public float VolumeRecovery = .7f;
        [Min(0)]
        public float MaximumBulgeMm = 3;
        public ContactRecovery RecoveryMode;
        public Transform Direction;
        [Range(-1, 1)]
        public float DirectionBias;
        public AnimationCurve RecoveryProfile =
            new AnimationCurve(new Keyframe(0, 0), new Keyframe(.32f, 1), new Keyframe(1, 0));
        [Range(0, 1)]
        public float BaseSoftness = .6f;
        public bool UseHumanoidJointProtection = true;
        [Range(0, 1)]
        public float JointProtection = .8f;
        [Range(.02f, .5f)]
        public float JointWidth = .2f;
        public bool TreatPhysBonesAsSoft = true;
        public AnimationCurve PhysBoneInfluence = AnimationCurve.EaseInOut(.01f, 0, .25f, 1);
        public List<BoneInfluence> SoftBones = new List<BoneInfluence>();
        public List<BoneInfluence> RigidBones = new List<BoneInfluence>();
        [Range(0, 1)]
        public float BoneAxisBlend;
        public List<ContactRegion> Masks = new List<ContactRegion>();
        public bool AdaptiveTessellation = true;
        [Range(1, 3)]
        public int SubdivisionLevels = 3;
        [Min(0)]
        public float RefinementWidthMm = 12;
        [Min(.5f)]
        public float TargetEdgeMm = 5;
        [Min(0)]
        public int AdditionalTriangles = 8000;
        public bool AdaptSkinWeights = true;
        [Tooltip("Limit local pull and weight transfers where bending simulated or explicitly soft bones can close the gap.")]
        public bool ProtectAnimatedClearance = true;
        public bool StabilizeNarrowGaps;
        public bool SyncVisibility = true;
        public bool FollowAnimatedShapes = true;
        [Range(1, 4)]
        public int ShapeSamples = 1;
        [Min(0)]
        public float CorrectionToleranceMm = .05f;
        public ContactPreview Visualization;
#if UNITY_EDITOR
        // Only suggest on component creation or Reset. Existing user selections are never re-guessed.
        private void Reset()
        {
            InnerMeshes.Clear();
            InnerMeshSettings.Clear();
            AdditionalLayers.Clear();
            OuterMeshes.Clear();
            OuterMeshWeights.Clear();
            var root = nadena.dev.ndmf.runtime.RuntimeUtil.FindAvatarInParents(transform);
            if (root == null)
                root = GetComponentInParent<Animator>(true)?.transform ?? transform.root;
            var animator = root.GetComponent<Animator>();
            var joints = new HashSet<Transform>();
            if (animator != null && animator.avatar != null && animator.avatar.isValid && animator.isHuman)
                for (int id = 0; id <= (int)HumanBodyBones.RightHand; id++)
                {
                    var bone = animator.GetBoneTransform((HumanBodyBones)id);
                    if (bone != null)
                        joints.Add(bone);
                }
            float best = -1;
            SkinnedMeshRenderer body = null;
            foreach (var r in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                var mesh = r.sharedMesh;
                if (mesh == null || mesh.vertexCount == 0 || r.CompareTag("EditorOnly"))
                    continue;
                int used = 0;
                if (joints.Count > 0 && mesh.isReadable)
                {
                    var bones = r.bones;
                    var matched = new HashSet<Transform>();
                    var weights = mesh.boneWeights;
                    for (int k = 0; k < weights.Length; k++)
                    {
                        var w = weights[k];
                        if ((uint)w.boneIndex0 < bones.Length && joints.Contains(bones[w.boneIndex0]))
                            matched.Add(bones[w.boneIndex0]);
                    }
                    used = matched.Count;
                }
                float score = used * 3f + Mathf.Log(1 + mesh.vertexCount) + Mathf.Min(10, mesh.blendShapeCount * .15f) +
                              (r.enabled && r.gameObject.activeSelf ? 1 : 0);
                if (score <= best)
                    continue;
                best = score;
                body = r;
            }
            if (body != null)
                InnerMeshes.Add(body);
            if (transform != root && (body == null || !body.transform.IsChildOf(transform)))
                foreach (var r in GetComponentsInChildren<SkinnedMeshRenderer>(true))
                    if (r != body && r.sharedMesh != null && !r.CompareTag("EditorOnly"))
                        OuterMeshes.Add(r);
        }
#endif
    }
}
