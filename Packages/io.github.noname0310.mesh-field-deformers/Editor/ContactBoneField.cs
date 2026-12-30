using System.Collections.Generic;
using nadena.dev.ndmf.preview;
using UnityEngine;
using SMR = UnityEngine.SkinnedMeshRenderer;
#if MFD_MA
using Merge = nadena.dev.modular_avatar.core.ModularAvatarMergeArmature;
#endif

namespace Noname.AvatarTools.Editor
{
    // Numeric snapshots only. The projection loop also runs on Burst workers.
    internal readonly struct ContactBranch
    {
        internal readonly int Fork, Arm;
        internal readonly float Weight;
        internal const float Strong = .8f;

        internal ContactBranch(int fork, int arm, float weight)
        {
            Fork = fork;
            Arm = arm;
            Weight = weight;
        }

        internal bool Same(ContactBranch other) =>
            Fork == other.Fork && Arm == other.Arm && Weight == other.Weight;

        // Contributions omitted at a mixed vertex count as unknown, never as
        // evidence for a different arm. Compare at the clipped polygon corner.
        internal static ContactBranch Sample(ContactBranch a, ContactBranch b, ContactBranch c, Vector3 bary)
        {
            float x = bary.x * a.Weight, y = bary.y * b.Weight, z = bary.z * c.Weight;
            if (a.Arm == b.Arm) { x += y; y = 0; }
            if (a.Arm == c.Arm) { x += z; z = 0; }
            if (b.Arm == c.Arm) { y += z; z = 0; }
            if (y > x && y >= z) return new ContactBranch(b.Fork, b.Arm, y);
            if (z > x) return new ContactBranch(c.Fork, c.Arm, z);
            return new ContactBranch(a.Fork, a.Arm, x);
        }

        // A differently rigged panel can intentionally press on its only support.
        // Suppress a second projection only with positive evidence of a matching
        // branch at the garment's nearest physical support.
        internal ContactBranch SupportedBy(ContactSurface surface, int face, Vector3 bary)
        {
            if (Arm == 0 || surface.Branches == null) return default;
            var indices = surface.G.ContactTriangles;
            var rows = surface.Branches;
            int i = 3 * face;
            var closest = Sample(rows[indices[i]], rows[indices[i + 1]], rows[indices[i + 2]], bary);
            // The support confirms the branch. Its skin weights must not
            // replace the garment's weights in the overlap bound below.
            return closest.Arm == Arm && closest.Weight >= Strong ? this : new ContactBranch(Fork, Arm, 0);
        }

        // A garment spanning several arms of one fork can be visible in
        // multiple projection prisms, even at a joint with mixed weights.
        // Zero means unknown, a positive ID is the first supported arm.
        internal static int[] SharedForks(ContactBranch[] supported)
        {
            if (supported == null) return null;
            int[] forks = null;
            bool shared = false;
            foreach (var row in supported)
            {
                if (row.Weight < Strong) continue;
                if (forks == null || row.Fork >= forks.Length)
                    System.Array.Resize(ref forks, 2 * (row.Fork + 1));
                ref int arm = ref forks[row.Fork];
                if (arm == 0) arm = row.Arm;
                else if (arm != row.Arm)
                {
                    arm = -1;
                    shared = true;
                }
            }
            return shared ? forks : null;
        }

        // At most (1 - a) + (1 - b) can be shared between disjoint arms.
        // Leave joint blends and different levels of the hierarchy undecided.
        internal bool Conflicts(ContactBranch other) =>
            Fork == other.Fork && Arm != other.Arm && Weight + other.Weight >= 1 + Strong;
    }

    // Capture the declared joint correspondence before generators rearrange
    // the skeleton. The same resolver is used on the live preview hierarchy.
    internal sealed class ContactBoneMap
    {
#if MFD_MA
        private readonly Dictionary<Transform, Transform> aliases = new();
        private readonly Dictionary<Transform, Merge> merges = new();
        private readonly HashSet<Transform> visited = new();
        private readonly ComputeContext preview;
#endif
        internal ContactBoneMap(Transform root, ComputeContext context)
        {
#if MFD_MA
            // Before Merge Armature the two palettes may refer to different
            // skeletons. Use MA's correspondence, including prefix and suffix.
            preview = context;
            var components = context == null ? root.GetComponentsInChildren<Merge>(true)
                                             : context.GetComponentsInChildren<Merge>(root.gameObject, true);
            foreach (var merge in components)
                if (merge != null) merges[merge.transform] = merge;
#endif
        }

        internal Transform Resolve(Transform bone)
        {
#if MFD_MA
            // Visit only armatures that own a skin in this fit. A malformed
            // cycle cannot provide a correspondence.
            for (int i = 0; bone != null && merges.Count != 0; i++)
            {
                for (var t = bone; t != null && visited.Add(t); t = t.parent)
                {
                    preview?.Observe(t.gameObject, o => o.name);
                    if (!merges.TryGetValue(t, out var merge)) continue;
                    preview?.Observe(merge);
                    if (merge.mergeTarget == null || NormalFieldOffsetPlugin.IsEditorOnly(t)) break;
                    var pairs = merge.GetBonesMapping();
                    if (pairs != null)
                        foreach (var (target, source) in pairs)
                            if (target != null && source != null) aliases[source] = target;
                    break;
                }
                if (!aliases.TryGetValue(bone, out var mapped)) break;
                if (i >= merges.Count) return null;
                bone = mapped;
            }
#endif
            return bone;
        }

    }

    // Compare only the part of the skin that both renderers can identify.
    // Missing mass (trim, private joints, truncated influences) is unknown.
    internal struct ContactWeights
    {
        private int a, b, c, d;
        private Vector4 weights;
        internal float Mass => weights.x + weights.y + weights.z + weights.w;

        internal void Add(int bone, float w)
        {
            if (bone == 0 || !(w > 0)) return;
            if (a == 0 || a == bone) { a = bone; weights.x += w; }
            else if (b == 0 || b == bone) { b = bone; weights.y += w; }
            else if (c == 0 || c == bone) { c = bone; weights.z += w; }
            else if (d == 0 || d == bone) { d = bone; weights.w += w; }
        }

        internal void Blend(in ContactWeights source, float fraction)
        {
            Add(source.a, source.weights.x * fraction);
            Add(source.b, source.weights.y * fraction);
            Add(source.c, source.weights.z * fraction);
            Add(source.d, source.weights.w * fraction);
        }

        internal float At(int id) => a == id ? weights.x : b == id ? weights.y :
                                    c == id ? weights.z : d == id ? weights.w : 0;

        private static float Common(int id, float w, in ContactWeights x, in ContactWeights y,
                                    in ContactWeights z, Vector3 bary) =>
            w <= 0 ? 0 : Mathf.Min(w, x.At(id) * bary.x + y.At(id) * bary.y + z.At(id) * bary.z);

        internal float Difference(in ContactWeights x, in ContactWeights y, in ContactWeights z, Vector3 bary)
        {
            float known = Mathf.Min(Mass, x.Mass * bary.x + y.Mass * bary.y + z.Mass * bary.z);
            return Mathf.Max(0, known - Common(a, weights.x, x, y, z, bary) - Common(b, weights.y, x, y, z, bary)
                - Common(c, weights.z, x, y, z, bary) - Common(d, weights.w, x, y, z, bary));
        }
    }

    // One field per fit profile. Build the forks from the bones actually used
    // by the innermost skin, not accessory transforms or unused bind poses.
    internal sealed class ContactBoneField
    {
        private readonly Dictionary<Transform, ContactBranch> anchors = new();
        private HashSet<Transform> articulated;
        internal readonly bool Stabilize;
        private readonly Dictionary<Transform, int> jointIds = new();
        private readonly Dictionary<(SMR, Mesh), ContactWeights[]> weightsByMesh = new();
        private readonly ContactSkinBindings bindings;
        private readonly ContactBoneMap correspondence;
        private readonly Dictionary<(SMR, Mesh), ContactBranch[]> samples = new();


        internal ContactBoneField(Transform root, ContactDeformation c, ComputeContext context,
                                  Dictionary<SMR, SMR> proxies, ContactSkinBindings bindings = null)
        {
            this.bindings = bindings;
            Stabilize = c.StabilizeNarrowGaps && c.AdaptSkinWeights;
            correspondence = new ContactBoneMap(root, context);
            var used = new HashSet<Transform>();
            foreach (var original in c.InnerMeshes)
            {
                var r = ContactGroup.ResolveSurface(original, root, proxies);
                if (r == null || r.sharedMesh == null) continue;
                var bones = BindingBones(r, original);
                var active = new bool[bones.Length];
                foreach (var w in r.sharedMesh.GetAllBoneWeights())
                    if (w.weight > 0 && (uint)w.boneIndex < active.Length)
                        active[w.boneIndex] = true;
                for (int i = 0; i < active.Length; i++)
                    if (active[i] && Resolve(bones[i]) is Transform bone && bone.IsChildOf(root))
                        if (used.Add(bone)) jointIds.Add(bone, jointIds.Count + 1);
            }

            // A null child marks a fork. Collapse single-child chains, so e.g.
            // a distal segment and its proximal segment belong to the same arm.
            var children = new Dictionary<Transform, Transform>();
            foreach (var bone in used)
                for (var t = bone; t != root; t = t.parent)
                {
                    var parent = t.parent;
                    if (children.TryAdd(parent, t)) continue;
                    if (children[parent] != t) children[parent] = null;
                    break;
                }
            // Local labels keep cached solves independent of Unity instance IDs.
            var ids = new Dictionary<Transform, int>();
            int Id(Transform t)
            {
                if (ids.TryGetValue(t, out int id)) return id;
                id = ids.Count + 1;
                ids.Add(t, id);
                return id;
            }
            foreach (var bone in used)
                for (var t = bone; t != root; t = t.parent)
                    if (children[t.parent] == null)
                    {
                        anchors[bone] = new ContactBranch(Id(t.parent), Id(t), 1);
                        break;
                    }
        }

        private Transform[] BindingBones(SMR renderer, SMR original)
        {
            var bones = ContactRig.BindingBones(renderer, original);
            var aliases = bindings?.Aliases(original);
            if (aliases != null && aliases.Length == bones.Length)
                for (int i = 0; i < bones.Length; i++)
                    if (aliases[i] != null) bones[i] = aliases[i];
            return bones;
        }

        // A retained joint can outlive the Merge Armature component.
        internal Transform Resolve(Transform bone) =>
            bindings?.Correspondence(bone) ?? correspondence.Resolve(bone);

        // A narrow space between fingers or legs is part of the articulation.
        // It must not transfer finger motion to the hand, or leg motion to hips.
        internal void ProtectArticulation(Animator animator)
        {
            articulated = new HashSet<Transform>();
            for (int i = 0; i < (int)HumanBodyBones.LastBone; i++)
            {
                var t = animator.GetBoneTransform((HumanBodyBones)i);
                while (t != null && t != animator.transform && articulated.Add(t))
                    t = t.parent;
            }
        }

        internal bool Articulated(Transform joint) => articulated?.Contains(joint) == true;

        internal int JointId(Transform joint) =>
            joint != null && jointIds.TryGetValue(joint, out int id) ? id : 0;

        internal ContactBranch Branch(Transform joint)
        {
            // A retained garment child may follow the mapped bone after a merge.
            for (var t = joint; t != null; t = t.parent)
                if (anchors.TryGetValue(t, out var branch)) return branch;
            return default;
        }

        internal ContactWeights[] Weights(SurfaceGraph g, SMR original)
        {
            if (!g.HasSurface || jointIds.Count < 2) return null;
            var key = (g.Renderer, g.Mesh);
            if (weightsByMesh.TryGetValue(key, out var cached)) return cached;
            var bones = BindingBones(g.Renderer, original);
            var palette = new int[bones.Length];
            for (int i = 0; i < bones.Length; i++)
            {
                var joint = Resolve(bones[i]);
                if (joint != null) jointIds.TryGetValue(joint, out palette[i]);
            }
            var counts = g.Mesh.GetBonesPerVertex();
            if (counts.Length != g.Count) return null;
            var source = g.Mesh.GetAllBoneWeights();
            var rows = new ContactWeights[g.Count];
            for (int v = 0, k = 0; v < rows.Length; v++)
            {
                int end = k + counts[v];
                if (end > source.Length) return null;
                for (; k < end; k++)
                {
                    var w = source[k];
                    if ((uint)w.boneIndex < palette.Length) rows[v].Add(palette[w.boneIndex], w.weight);
                }
            }
            return weightsByMesh[key] = rows;
        }

        internal ContactBranch[] Sample(SurfaceGraph graph, SMR original)
        {
            if (anchors.Count == 0 || !graph.HasSurface) return null;
            var key = (graph.Renderer, graph.Mesh);
            if (samples.TryGetValue(key, out var found)) return found;
            return samples[key] = Build(graph, original);
        }

        private ContactBranch[] Build(SurfaceGraph graph, SMR original)
        {
            var bones = BindingBones(graph.Renderer, original);
            var palette = new ContactBranch[bones.Length];
            for (int i = 0; i < bones.Length; i++)
                palette[i] = Branch(Resolve(bones[i]));

            var counts = graph.Mesh.GetBonesPerVertex();
            if (counts.Length != graph.Count) return null;
            var weights = graph.Mesh.GetAllBoneWeights();
            ContactBranch[] result = null;
            for (int i = 0, start = 0; i < counts.Length; i++)
            {
                int end = start + counts[i];
                // Skin weights are sorted by descending influence. Sum all
                // contributions to the leading arm, including split/twist bones.
                if (end > weights.Length) return null;
                if (start < end && (uint)weights[start].boneIndex < palette.Length)
                {
                    var first = palette[weights[start].boneIndex];
                    if (first.Arm != 0)
                    {
                        float sum = 0, total = 0;
                        for (int j = start; j < end; j++)
                        {
                            var w = weights[j];
                            total += w.weight;
                            if ((uint)w.boneIndex < palette.Length && palette[w.boneIndex].Arm == first.Arm)
                                sum += w.weight;
                        }
                        if (sum > 0 && Mathf.Abs(total - 1) < .001f)
                        {
                            result ??= new ContactBranch[graph.Count];
                            result[i] = new ContactBranch(first.Fork, first.Arm, sum / total);
                        }
                    }
                }
                start = end;
            }
            return result;
        }
    }
}
