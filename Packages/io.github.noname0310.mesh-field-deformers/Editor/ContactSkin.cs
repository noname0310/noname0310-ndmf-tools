using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;

namespace Noname.AvatarTools.Editor
{
    // The renderer palette is immutable. Only redistribute mass between bones
    // with the same effective bind transform at the solve pose. This keeps the
    // position, normal and all shape deltas in the space used by inverse skinning.
    internal sealed class ContactSkin
    {
        private readonly int[] starts;
        private readonly BoneWeight1[] source;
        private readonly BoneWeight1[][] edits;
        private bool[] stabilized;
        private readonly int[] spaces;
        private readonly bool[] readOnlySlots;
        private readonly Transform[] bones;
        private readonly Dictionary<Transform, int> slots = new();
        private readonly Transform[] joints;
        private readonly ContactBranch[] branches;
        private int[] parents, labels;
        private readonly Dictionary<Transform, int> jointSlots = new();
        private readonly int limit;
        internal int Changed { get; private set; }

        internal static ContactSkin Read(SurfaceOutput output, ContactBoneField rig = null)
        {
            var r = output.Renderer;
            var mesh = r.sharedMesh;
            var bones = r.bones;
            if (bones.Length < 2 || mesh.bindposeCount != bones.Length)
                return null;
            using var counts = mesh.GetBonesPerVertex();
            using var weights = mesh.GetAllBoneWeights();
            if (counts.Length != mesh.vertexCount || weights.Length == 0)
                return null;
            var original = output.Original.bones;
            var matrices = mesh.bindposes;
            bool[] readOnly = null;
            for (int i = 0; i < bones.Length; i++)
            {
                var alias = output.SkinAliases?.Length == bones.Length ? output.SkinAliases[i] : null;
                if (bones[i] == null || alias == null && output.HiddenPalette != null && bones[i] != output.HiddenPalette[i])
                {
                    bones[i] = null;
                    continue;
                }
                matrices[i] = bones[i].localToWorldMatrix * matrices[i];
                if (alias != null)
                {
                    // Read a visibility split as its joint, but never transfer its
                    // toggle to a neighbour or replace it on the actual mesh.
                    (readOnly ??= new bool[bones.Length])[i] = true;
                    bones[i] = alias;
                }
                else if (original.Length == bones.Length)
                    bones[i] = SkinnedSurface.BindingBone(original[i], bones[i]);
            }
            return new ContactSkin(bones, matrices, counts, weights.ToArray(), SkinnedSurface.InfluenceLimit(r), readOnly, rig);
        }

        private ContactSkin(Transform[] bones, Matrix4x4[] matrices, NativeArray<byte> counts, BoneWeight1[] source,
                            int limit, bool[] readOnly, ContactBoneField rig)
        {
            this.bones = bones;
            joints = new Transform[bones.Length];
            if (rig?.Stabilize == true) branches = new ContactBranch[bones.Length];
            readOnlySlots = readOnly;
            this.source = source;
            this.limit = Mathf.Min(limit, 4);
            starts = new int[counts.Length + 1];
            edits = new BoneWeight1[counts.Length][];
            for (int i = 0; i < counts.Length; i++)
                starts[i + 1] = starts[i] + counts[i];
            var used = new bool[bones.Length];
            foreach (var w in source)
                if (w.weight > 0 && (uint)w.boneIndex < used.Length)
                    used[w.boneIndex] = true;

            spaces = new int[bones.Length];
            var representatives = new List<int>();
            for (int i = 0; i < bones.Length; i++)
            {
                spaces[i] = -1;
                if (!used[i] || bones[i] == null || !float.IsFinite(matrices[i].determinant) ||
                    matrices[i].determinant == 0)
                    continue;
                int index = 0;
                while (index < representatives.Count && !Equivalent(matrices[i], matrices[representatives[index]]))
                    index++;
                if (index == representatives.Count)
                    representatives.Add(i);
                spaces[i] = index;
                // Match across rigs only when both palettes identify one slot
                // for the declared joint. Never collapse slots in the renderer.
                var joint = joints[i] = rig?.Resolve(bones[i]) ?? bones[i];
                if (branches != null && !rig.Articulated(joint)) branches[i] = rig.Branch(joint);
                if (!jointSlots.TryAdd(joint, i)) jointSlots[joint] = -1;
                // Multiple palette entries can share a Transform while having
                // different bind poses. Never guess which space an offset belongs to.
                if (!slots.TryGetValue(bones[i], out int previous))
                    slots.Add(bones[i], i);
                else if (previous < 0 || spaces[previous] != index)
                    slots[bones[i]] = -1;
            }
        }

        private static bool Equivalent(Matrix4x4 a, Matrix4x4 b)
        {
            for (int i = 0; i < 3; i++)
            {
                Vector3 x = a.GetColumn(i), y = b.GetColumn(i);
                if (!((x - y).sqrMagnitude <= 1e-8f * Mathf.Min(x.sqrMagnitude, y.sqrMagnitude)))
                    return false;
            }
            return ((Vector3)(a.GetColumn(3) - b.GetColumn(3))).sqrMagnitude <= 2.5e-9f;
        }

        internal ReadOnlySpan<BoneWeight1> Weights(int v, bool original = false)
        {
            if (!original && edits[v] != null)
                return edits[v];
            return new ReadOnlySpan<BoneWeight1>(source, starts[v], starts[v + 1] - starts[v]);
        }

        internal int PaletteCount => joints.Length;
        internal Transform Joint(int slot) => joints[slot];

        // Interpolate only between two rows already validated in the same bind
        // space. Never drop a fifth influence to make an intermediate row fit.
        internal bool CanRetain(int vertex)
        {
            // Coupled transfers protect both sides of a pinch. Undoing one
            // side in isolation would invalidate the other side's bound.
            if (edits[vertex] == null || stabilized?[vertex] == true) return false;
            var before = Weights(vertex, true);
            int count = before.Length;
            foreach (var weight in edits[vertex])
            {
                int j = 0;
                while (j < before.Length && before[j].boneIndex != weight.boneIndex) j++;
                if (j == before.Length) count++;
            }
            return count <= limit;
        }

        internal void Retain(int vertex, float amount)
        {
            if (!(amount > .0001f) || !CanRetain(vertex)) return;
            if (amount >= 1)
            {
                edits[vertex] = null;
                return;
            }
            Span<BoneWeight1> blend = stackalloc BoneWeight1[4];
            int n = 0;
            foreach (var w in edits[vertex])
                blend[n++] = new BoneWeight1 { boneIndex = w.boneIndex, weight = (1 - amount) * w.weight };
            foreach (var w in Weights(vertex, true))
            {
                int j = 0;
                while (j < n && blend[j].boneIndex != w.boneIndex) j++;
                if (j == n) blend[n++] = new BoneWeight1 { boneIndex = w.boneIndex };
                blend[j].weight += amount * w.weight;
            }
            for (int i = 1; i < n; i++)
            {
                var w = blend[i];
                int j = i;
                while (j > 0 && blend[j - 1].weight < w.weight)
                {
                    blend[j] = blend[j - 1];
                    j--;
                }
                blend[j] = w;
            }
            edits[vertex] = blend.Slice(0, n).ToArray();
        }

        // Build on the main thread. Nearest-surface queries and interpolation
        // then use only compact numeric indices and the immutable donor rows.
        internal sealed class Map
        {
            internal readonly ContactSkin Donor;
            internal readonly int[] Destination;
            internal readonly bool[] Shared;

            internal Map(ContactSkin target, ContactSkin donor)
            {
                Donor = donor;
                Destination = new int[donor.bones.Length];
                Array.Fill(Destination, -1);
                Shared = new bool[target.bones.Length];
                for (int i = 0; i < Destination.Length; i++)
                {
                    var bone = donor.bones[i];
                    if (donor.spaces[i] < 0 || donor.slots[bone] < 0) continue;
                    if (!target.slots.TryGetValue(bone, out int j))
                    {
                        var joint = donor.joints[i];
                        if (donor.jointSlots[joint] != i || !target.jointSlots.TryGetValue(joint, out j)) continue;
                    }
                    if (j < 0 || target.readOnlySlots?[j] == true) continue;
                    Destination[i] = j;
                    Shared[j] = true;
                }
                for (int j = 0; j < Shared.Length; j++)
                {
                    var bone = target.bones[j];
                    Shared[j] |= target.spaces[j] >= 0 && target.readOnlySlots?[j] != true && target.slots[bone] >= 0 &&
                                donor.slots.TryGetValue(bone, out int slot) && slot >= 0;
                }
            }
        }

        // One scratch buffer per worker. Up to four existing influences plus
        // the four strongest corners of each of three triangle vertices.
        internal sealed class Scratch
        {
            internal readonly int[] Id = new int[16];
            internal readonly float[] Prior = new float[16], Goal = new float[16];
            internal readonly float[] Split = new float[16];
            internal readonly BoneWeight1[] Row = new BoneWeight1[16];
        }

        internal void Fit(int vertex, Map map, int[] faces, int triangle, Vector3 bary, float strength, Scratch scratch,
                          float span = 0)
        {
            var prior = Weights(vertex);
            if (prior.Length == 0 || prior.Length > limit || !(strength > 0))
                return;
            int count = prior.Length;
            var id = scratch.Id;
            var initial = scratch.Prior;
            var goal = scratch.Goal;
            var row = scratch.Row;
            Array.Clear(initial, 0, 16);
            Array.Clear(goal, 0, 16);
            for (int k = 0; k < count; k++)
            {
                int slot = id[k] = prior[k].boneIndex;
                if ((uint)slot >= spaces.Length || spaces[slot] < 0 || readOnlySlots?[slot] == true)
                    return;
                initial[k] = prior[k].weight;
            }
            bool self = map.Donor == this;
            for (int corner = 0; corner < 3; corner++)
            {
                if (!(bary[corner] > 0))
                    continue;
                var weights = map.Donor.Weights(faces[3 * triangle + corner], self);
                if (weights.Length > map.Donor.limit || weights.Length == 0)
                    return;
                foreach (var w in weights)
                {
                    if ((uint)w.boneIndex >= map.Destination.Length)
                        return;
                    int slot = map.Destination[w.boneIndex];
                    if (slot < 0)
                        continue;
                    int k = 0;
                    while (k < count && !ReferenceEquals(bones[id[k]], bones[slot]))
                        k++;
                    if (k == count)
                        id[count++] = slot;
                    goal[k] += w.weight * bary[corner];
                }
            }

            if (span > 0 && branches != null && prior.Length > 1)
                PreserveSplit(map, scratch, prior.Length, count, span);

            float change = 0;
            int written = 0;
            for (int k = 0; k < count; k++)
            {
                int slot = id[k];
                float value = initial[k];
                if (map.Shared[slot])
                {
                    float oldMass = 0, newMass = 0;
                    for (int j = 0; j < count; j++)
                        if (spaces[id[j]] == spaces[slot] && map.Shared[id[j]])
                        {
                            oldMass += initial[j];
                            newMass += goal[j];
                        }
                    if (newMass > 1e-6f && oldMass > 0)
                    {
                        // Keep the relative split of duplicate, compatible slots.
                        float same = 0, desired = 0;
                        for (int j = 0; j < count; j++)
                            if (ReferenceEquals(bones[id[j]], bones[slot]))
                            {
                                same += initial[j];
                                desired += goal[j];
                            }
                        float fraction = same > 0 ? value / same : 1;
                        // An unmapped donor influence is unknown. Fill only the
                        // covered part of this bind space, leaving the remainder
                        // in its original proportions. A tiny residual weight
                        // must not become the only influence on a glove vertex.
                        float covered = Mathf.Min(oldMass, newMass);
                        value += strength * (desired * fraction * (covered / newMass) - value * (covered / oldMass));
                    }
                }
                change = Mathf.Max(change, Mathf.Abs(value - initial[k]));
                if (!(value > 0))
                    continue;
                int pos = written++;
                while (pos > 0 && row[pos - 1].weight < value)
                {
                    row[pos] = row[pos - 1];
                    pos--;
                }
                row[pos] = new BoneWeight1 { boneIndex = slot, weight = value };
            }
            if (written > limit || written == 0 || !(change > .0001f))
                return;
            float sum = 0;
            for (int k = 0; k < written; k++)
                sum += row[k].weight;
            if (!(Mathf.Abs(sum - 1) < .0002f))
                return;
            var result = new BoneWeight1[written];
            Array.Copy(row, result, written);
            edits[vertex] = result;
        }

        internal bool SpansFork(int vertex)
        {
            var row = Weights(vertex, true);
            if (branches == null || row.Length < 2 || row.Length > limit) return false;
            for (int i = 0; i < row.Length; i++)
            {
                int a = row[i].boneIndex;
                if ((uint)a >= branches.Length || branches[a].Fork == 0 || row[i].weight < .05f) continue;
                for (int j = i + 1; j < row.Length; j++)
                {
                    int b = row[j].boneIndex;
                    if ((uint)b < branches.Length && row[j].weight >= .05f && spaces[a] == spaces[b] &&
                        branches[b].Fork == branches[a].Fork && branches[b].Arm != branches[a].Arm) return true;
                }
            }
            return false;
        }

        // A single nearby sheet can describe the total load on a fork but
        // cannot give the split across the arms of a spanning panel. Keep the
        // authored split as one arm vanishes from the sample. Restrict the
        // change to the shared bind space, including for tangential resampling.
        private void PreserveSplit(Map map, Scratch scratch, int existing, int count, float span)
        {
            var id = scratch.Id;
            var prior = scratch.Prior;
            var goal = scratch.Goal;
            for (int i = 0; i < existing; i++)
            {
                int first = id[i];
                int fork = branches[first].Fork;
                if (fork == 0 || !map.Shared[first]) continue;
                bool Member(int k) => map.Shared[id[k]] && spaces[id[k]] == spaces[first] &&
                                      branches[id[k]].Fork == fork;
                int start = 0;
                while (start < i && !Member(start)) start++;
                if (start != i) continue;
                float old = 0, next = 0;
                bool spans = false;
                for (int j = i; j < count; j++)
                {
                    if (!Member(j)) continue;
                    old += prior[j];
                    next += goal[j];
                    spans |= prior[j] > 0 && branches[first].Arm != branches[id[j]].Arm;
                }
                if (!spans || old <= 0 || next <= 0) continue;

                float coverage = 1;
                for (int j = i; j < count; j++)
                {
                    if (!Member(j)) continue;
                    int arm = branches[id[j]].Arm;
                    float before = 0, after = 0;
                    for (int k = i; k < count; k++)
                        if (Member(k) && branches[id[k]].Arm == arm)
                        {
                            before += prior[k];
                            after += goal[k];
                        }
                    if (before > 0) coverage = Mathf.Min(coverage, (after / next) / (before / old));
                    // Preserve the authored share between arms, but follow
                    // the donor's proportions within each observed arm.
                    scratch.Split[j] = after > 0 ? (goal[j] / after) * before : prior[j];
                }
                // Fully represented arms still follow the fitted surface.
                float keep = span * Mathf.SmoothStep(1, 0, coverage * 4);
                if (keep <= 0) continue;
                for (int j = i; j < count; j++)
                    if (Member(j))
                        goal[j] = Mathf.Lerp(goal[j], (scratch.Split[j] / old) * next, keep);
            }
        }

        // Identify shared weighted ancestors on the main thread. Do not
        // transfer to an unused slot, a visibility switch or a private rig.
        internal void PrepareAnchors(ContactBoneField rig)
        {
            if (parents != null) return;
            parents = new int[bones.Length];
            labels = new int[bones.Length];
            Array.Fill(parents, -1);
            for (int i = 0; i < bones.Length; i++)
            {
                var joint = joints[i];
                if (joint == null || jointSlots[joint] != i || readOnlySlots?[i] == true) continue;
                labels[i] = rig.JointId(joint);
                if (rig.Articulated(joint)) continue;
                for (var t = joint.parent; t != null; t = t.parent)
                    if (jointSlots.TryGetValue(t, out int parent))
                    {
                        parents[i] = parent;
                        break;
                    }
            }
        }

        private bool BelongsTo(int slot, int anchor)
        {
            if (spaces[slot] != spaces[anchor] || labels[slot] == 0) return false;
            for (int i = parents[slot]; i >= 0; i = parents[i])
                if (i == anchor) return true;
            return false;
        }

        internal int Anchor(int vertex, out float support, out float moving)
        {
            support = moving = 0;
            var row = Weights(vertex);
            if (row.Length < 2 || row.Length > limit) return 0;
            int result = 0;
            float best = 0;
            foreach (var w in row)
                if ((uint)w.boneIndex >= spaces.Length || spaces[w.boneIndex] < 0 ||
                    readOnlySlots?[w.boneIndex] == true) return 0;
            foreach (var w in row)
            {
                int slot = w.boneIndex;
                if (labels[slot] == 0) continue;
                float children = 0;
                foreach (var other in row)
                    if (BelongsTo(other.boneIndex, slot)) children += other.weight;
                float product = children * w.weight;
                if (product <= best) continue;
                best = product;
                support = w.weight;
                moving = children;
                result = labels[slot];
            }
            return result;
        }

        // Retain every child and its relative share. Only the total load
        // under a verified common anchor changes. The renderer palette,
        // number of influences and effective bind transform are unchanged.
        internal void Stabilize(int vertex, int label, float strength)
        {
            if (label == 0 || !(strength > 0) || parents == null) return;
            var row = Weights(vertex);
            if (row.Length < 2 || row.Length > limit) return;
            int index = -1;
            for (int i = 0; i < row.Length; i++)
            {
                int slot = row[i].boneIndex;
                if ((uint)slot >= spaces.Length || spaces[slot] < 0 || readOnlySlots?[slot] == true) return;
                if (labels[slot] == label) index = i;
            }
            if (index < 0) return;
            int anchor = row[index].boneIndex;
            float moved = 0;
            var factor = Mathf.Clamp01(strength);
            Span<BoneWeight1> adjusted = stackalloc BoneWeight1[4];
            for (int i = 0; i < row.Length; i++)
            {
                var w = row[i];
                if (BelongsTo(w.boneIndex, anchor))
                {
                    float part = w.weight * factor;
                    moved += part;
                    w.weight -= part;
                }
                adjusted[i] = w;
            }
            if (!(moved > .0001f)) return;
            (stabilized ??= new bool[edits.Length])[vertex] = true;
            adjusted[index].weight += moved;
            var result = edits[vertex] ??= new BoneWeight1[row.Length];
            for (int i = 0; i < row.Length; i++)
            {
                int k = i;
                while (k > 0 && result[k - 1].weight < adjusted[i].weight)
                {
                    result[k] = result[k - 1];
                    k--;
                }
                result[k] = adjusted[i];
            }
        }

        internal void Scatter(int[] rep)
        {
            for (int i = 0; i < rep.Length; i++)
                edits[i] = edits[rep[i]];
        }

        internal void Commit(SurfaceOutput output)
        {
            int count = 0;
            for (int i = 0; i < edits.Length; i++)
            {
                if (edits[i] != null)
                    Changed++;
                count += Weights(i).Length;
            }
            if (Changed == 0)
                return;
            using var countBuffer = new NativeArray<byte>(edits.Length, Allocator.Temp);
            using var weightBuffer = new NativeArray<BoneWeight1>(count, Allocator.Temp);
            var counts = countBuffer;
            var weights = weightBuffer;
            int cursor = 0;
            for (int i = 0; i < edits.Length; i++)
            {
                var row = Weights(i);
                counts[i] = (byte)row.Length;
                foreach (var weight in row)
                    weights[cursor++] = weight;
            }
            output.EnsureCopy();
            output.Result.SetBoneWeights(counts, weights);
        }
    }
}
