using System;
using System.Collections.Generic;
using System.Reflection;
using nadena.dev.ndmf.preview;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    // Only hints from the rig are used. Generic renderers do not require an avatar or SDK.
    internal sealed class ContactRig
    {
        private readonly HashSet<Transform> dynamicBones = new HashSet<Transform>();
        // Garment ownership includes fixed forks at the roots of simulated
        // ornaments. These forks must never make the body itself softer.
        private readonly HashSet<Transform> trimBones = new HashSet<Transform>();
        private readonly Dictionary<Transform, Segment> segments = new Dictionary<Transform, Segment>();
        private readonly Dictionary<Transform, Segment> segmentCache = new Dictionary<Transform, Segment>();
        private readonly ContactDeformation settings;
        internal readonly ContactBoneField BoneField;
        internal readonly MotionJoints Motion;

        private readonly struct Segment
        {
            internal readonly Vector3 Joint, Axis;

            internal Segment(Transform joint, Transform end)
            {
                Joint = joint.position;
                Axis = end.position - Joint;
            }
        }

        internal ContactRig(Transform avatar, ContactDeformation c) : this(avatar, c, null) { }

        internal ContactRig(Transform avatar, ContactDeformation c, ComputeContext context,
                            Dictionary<SkinnedMeshRenderer, SkinnedMeshRenderer> proxies = null,
                            ContactSkinBindings bindings = null)
        {
            settings = c;
            if (c.FilterContactByBoneWeights)
                BoneField = new ContactBoneField(avatar, c, context, proxies, bindings);
            if (c.ProtectAnimatedClearance && c.AdaptSkinWeights && BoneField != null)
                Motion = new MotionJoints(avatar, BoneField, c.SoftBones, context);
            var animator = avatar.GetComponent<Animator>();
            if (c.UseHumanoidJointProtection && animator != null && animator.avatar != null &&
                animator.avatar.isValid && animator.isHuman)
            {
                if (c.StabilizeNarrowGaps && c.AdaptSkinWeights) BoneField?.ProtectArticulation(animator);
                Limb(HumanBodyBones.LeftUpperArm, HumanBodyBones.LeftLowerArm, HumanBodyBones.LeftHand);
                Limb(HumanBodyBones.RightUpperArm, HumanBodyBones.RightLowerArm, HumanBodyBones.RightHand);
                Limb(HumanBodyBones.LeftUpperLeg, HumanBodyBones.LeftLowerLeg, HumanBodyBones.LeftFoot);
                Limb(HumanBodyBones.RightUpperLeg, HumanBodyBones.RightLowerLeg, HumanBodyBones.RightFoot);
            }
            void Limb(HumanBodyBones a, HumanBodyBones b, HumanBodyBones e)
            {
                var u = animator.GetBoneTransform(a);
                var j = animator.GetBoneTransform(b);
                var end = animator.GetBoneTransform(e);
                if (u == null || j == null || end == null)
                    return;
                segments[u] = new Segment(j, u);
                segments[j] = new Segment(j, end);
                segments[end] = default;
            }
            if (c.TreatPhysBonesAsSoft || c.RelaxPhysBoneTrim || Motion != null)
                AddPhysics(avatar, context);
            if (trimBones.Count != 0)
                ExcludeBodyBones(avatar, animator);
        }

        // Optional SDK. https://creators.vrchat.com/common-components/physbones/#transforms
        private void AddPhysics(Transform root, ComputeContext context)
        {
            const string className = "VRC.SDK3.Dynamics.PhysBone.Components.VRCPhysBone";
            Type type = null;
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                if ((type = assembly.GetType(className)) != null)
                    break;
            if (type == null)
                return;
            var chains = new List<(Component pb, Transform start)>();
            var starts = new HashSet<Transform>();
            object Read(Component pb, string field) =>
                type.GetField(field, BindingFlags.Public | BindingFlags.Instance)?.GetValue(pb);
            var components = context == null ? root.GetComponentsInChildren(type, true)
                                             : context.GetComponentsInChildren(root.gameObject, type, true);
            foreach (var pb in components)
            {
                context?.Observe(pb);
                if (NormalFieldOffsetPlugin.IsEditorOnly(pb.transform))
                    continue;
                var start = Read(pb, "rootTransform") as Transform;
                if (start == null)
                    start = pb.transform;
                if (!start.IsChildOf(root))
                    continue;
                chains.Add((pb, start));
                starts.Add(start);
            }
            foreach (var (pb, start) in chains)
            {
                var skip = Read(pb, "ignoreTransforms") as IList<Transform>;
                bool nested = Read(pb, "ignoreOtherPhysBones") is true;
                bool ignore = Read(pb, "multiChildType")?.ToString() == "Ignore";
                bool endpoint = Read(pb, "endpointPosition") is Vector3 v && v.sqrMagnitude > 0;
                float sweep = MotionJoints.DefaultAngle;
                if (Motion != null && Read(pb, "limitType") is object limit && Convert.ToInt32(limit) != 0 &&
                    Read(pb, "maxAngleX") is float degrees)
                {
                    if (limit.ToString() == "Polar" && Read(pb, "maxAngleZ") is float z)
                        degrees = Mathf.Max(degrees, z);
                    if (float.IsFinite(degrees)) sweep = Mathf.Clamp(degrees, 0, MotionJoints.DefaultAngle);
                }
                bool usable = settings.RelaxPhysBoneTrim && !NormalFieldOffsetPlugin.IsEditorOnly(start);
                bool Participates(Transform child) =>
                    skip?.Contains(child) != true && !(nested && starts.Contains(child));
                Walk(start);
                bool Walk(Transform t)
                {
                    int count = 0;
                    bool movingChild = false;
                    foreach (Transform child in t)
                    {
                        if (!Participates(child))
                            continue;
                        count++;
                        movingChild |= Walk(child);
                    }
                    bool moves = count == 1 || (count > 1 && !ignore) || (count == 0 && endpoint);
                    if (moves)
                    {
                        dynamicBones.Add(t);
                        Motion?.Add(t, sweep);
                    }
                    // Ignore at a fork fixes the junction itself. Its skinned
                    // knot still belongs to the child chains. An empty chain
                    // without an endpoint supplies no such evidence.
                    if (usable && (moves || movingChild))
                    {
                        trimBones.Add(t);
                        // End bones inherit motion even without a virtual tip.
                        if (moves && !endpoint)
                            foreach (Transform child in t)
                                if (Participates(child))
                                    trimBones.Add(child);
                    }
                    return moves || movingChild;
                }
            }
        }

        private void ExcludeBodyBones(Transform root, Animator animator)
        {
            // A garment often shares the body's simulated breast or hip bones.
            // Only positive skin weights count. Exporters commonly put every
            // bone in each renderer's bind-pose table.
            if (animator != null && animator.avatar != null && animator.avatar.isValid && animator.isHuman)
                for (int i = 0; i < (int)HumanBodyBones.LastBone; i++)
                    trimBones.Remove(animator.GetBoneTransform((HumanBodyBones)i));
            foreach (var r in settings.InnerMeshes)
            {
                if (r == null || r.sharedMesh == null || !r.transform.IsChildOf(root) ||
                    NormalFieldOffsetPlugin.IsEditorOnly(r.transform))
                    continue;
                var bones = r.bones;
                if (!Array.Exists(bones, trimBones.Contains))
                    continue;
                var weights = r.sharedMesh.GetAllBoneWeights();
                for (int i = 0; i < weights.Length; i++)
                {
                    var w = weights[i];
                    if (w.weight > 0 && (uint)w.boneIndex < bones.Length)
                        trimBones.Remove(bones[w.boneIndex]);
                }
            }
        }

        private static Transform[] BindingBones(SurfaceGraph g, SkinnedMeshRenderer original) =>
            BindingBones(g.Renderer, original);

        internal static Transform[] BindingBones(SkinnedMeshRenderer renderer, SkinnedMeshRenderer original)
        {
            var bones = renderer.bones;
            if (original == null || original == renderer)
                return bones;
            var source = original.bones;
            if (source.Length != bones.Length)
                return bones;
            for (int i = 0; i < bones.Length; i++)
                bones[i] = SkinnedSurface.BindingBone(source[i], bones[i]);
            return bones;
        }

        // Return null for ordinary fitted garments. A renderer may list the
        // entire rig even when none of its vertices use the simulated bones.
        internal float[] TrimSupport(SurfaceGraph g, SkinnedMeshRenderer original)
        {
            if (trimBones.Count == 0 || !g.HasSurface)
                return null;
            var bones = BindingBones(g, original);
            if (!Array.Exists(bones, trimBones.Contains))
                return null;
            var simulated = Array.ConvertAll(bones, trimBones.Contains);
            var counts = g.Mesh.GetBonesPerVertex();
            if (counts.Length != g.Count)
                return null;
            var weights = g.Mesh.GetAllBoneWeights();
            float[] support = null;
            for (int i = 0, k = 0; i < g.Count; i++)
            {
                float influence = 0;
                int end = k + counts[i];
                for (; k < end; k++)
                {
                    var w = weights[k];
                    if ((uint)w.boneIndex < simulated.Length && simulated[w.boneIndex])
                        influence += w.weight;
                }
                if (influence <= .05f || g.Rep[i] != i)
                    continue;
                if (support == null)
                {
                    support = new float[g.Count];
                    Array.Fill(support, 1);
                }
                support[i] = Mathf.SmoothStep(1, 0, Mathf.InverseLerp(.05f, .95f, influence));
            }
            return support;
        }

        internal void Apply(SurfaceGraph g, SkinnedMeshRenderer original, float[] softness, Vector3[] directions,
                            Vector3[] axes)
        {
            var c = settings;
            var bones = BindingBones(g, original);
            var counts = g.Mesh.GetBonesPerVertex();
            var weights = g.Mesh.GetAllBoneWeights();
            var lines = new Segment[bones.Length];
            var softJoint = new bool[bones.Length];
            var protect = new bool[bones.Length];
            for (int i = 0; i < bones.Length; i++)
            {
                var t = bones[i];
                if (t == null)
                    continue;
                softJoint[i] = c.TreatPhysBonesAsSoft && dynamicBones.Contains(t);
                if (!segmentCache.TryGetValue(t, out var line))
                {
                    for (var p = t; p != null; p = p.parent)
                        if (segments.TryGetValue(p, out line))
                            break;
                    segmentCache[t] = line;
                }
                protect[i] = line.Axis.sqrMagnitude > 1e-10f;
                if (line.Axis.sqrMagnitude < 1e-10f &&
                    (c.BoneAxisBlend > 0 || c.RecoveryMode == ContactRecovery.BoneAxis) && t.childCount == 1)
                    line = new Segment(t, t.GetChild(0));
                lines[i] = line;
            }
            for (int i = 0, k = 0; i < g.Count; i++)
            {
                float value = c.BaseSoftness, physics = 0;
                var radial = Vector3.zero;
                var axis = Vector3.zero;
                int end = k + (counts.Length == g.Count ? counts[i] : 0);
                for (; k < end; k++)
                {
                    var w = weights[k];
                    int id = w.boneIndex;
                    if ((uint)id >= bones.Length)
                        continue;
                    if (softJoint[id])
                        physics += w.weight;
                    var line = lines[id];
                    float len = line.Axis.sqrMagnitude;
                    if (len < 1e-10f)
                        continue;
                    var offset = g.P[i] - line.Joint;
                    float t = Vector3.Dot(offset, line.Axis) / len;
                    if (protect[id])
                    {
                        float free = Mathf.SmoothStep(0, 1, Mathf.Abs(t) / Mathf.Max(.001f, c.JointWidth));
                        value += w.weight *
                                 (Mathf.Lerp(c.BaseSoftness * (1 - c.JointProtection), 1, free) - c.BaseSoftness);
                    }
                    var a = line.Axis.normalized;
                    axis += a * (Vector3.Dot(axis, a) < 0 ? -w.weight : w.weight);
                    radial += (offset - line.Axis * t).normalized * w.weight;
                }
                if (physics > 0)
                    value = Mathf.Lerp(value, 1, c.PhysBoneInfluence.Evaluate(physics));
                softness[i] = Mathf.Clamp01(value);
                axes[i] = axis.normalized;
                directions[i] = g.N[i];
                if (c.BoneAxisBlend > 0 && Vector3.Dot(radial.normalized, g.N[i]) > .25f)
                    directions[i] = Vector3.Lerp(g.N[i], radial.normalized, c.BoneAxisBlend).normalized;
            }
            ApplyOverrides(g, bones, softness, c.SoftBones, 1);
            ApplyOverrides(g, bones, softness, c.RigidBones, 0);
        }

        internal static float[] Influence(SurfaceGraph g, List<BoneInfluence> include, List<BoneInfluence> exclude,
                                          SkinnedMeshRenderer original = null)
        {
            var result = new float[g.Count];
            if (!include.Exists(x => x?.Bone != null))
                Array.Fill(result, 1f);
            var bones = BindingBones(g, original);
            ApplyOverrides(g, bones, result, include, 1);
            ApplyOverrides(g, bones, result, exclude, 0);
            return result;
        }

        private static void ApplyOverrides(SurfaceGraph g, Transform[] bones, float[] softness,
                                           List<BoneInfluence> entries, float target)
        {
            if (entries.Count == 0)
                return;
            var counts = g.Mesh.GetBonesPerVertex();
            var weights = g.Mesh.GetAllBoneWeights();
            foreach (var entry in entries)
            {
                if (entry?.Bone == null)
                    continue;
                var matched = new bool[bones.Length];
                for (int j = 0; j < bones.Length; j++)
                    matched[j] = bones[j] != null &&
                                 (bones[j] == entry.Bone || entry.IncludeChildren && bones[j].IsChildOf(entry.Bone));
                for (int i = 0, k = 0; i < g.Count && i < counts.Length; i++)
                {
                    float sum = 0;
                    for (int j = 0; j < counts[i]; j++, k++)
                        if ((uint)weights[k].boneIndex < matched.Length && matched[weights[k].boneIndex])
                            sum += weights[k].weight;
                    if (sum > 0)
                        softness[i] = Mathf.Lerp(softness[i], target, entry.Strength * entry.Falloff.Evaluate(sum));
                }
            }
        }
    }
}
