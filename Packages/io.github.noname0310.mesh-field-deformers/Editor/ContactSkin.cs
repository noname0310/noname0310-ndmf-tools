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
        private readonly int[] spaces;
        private readonly bool[] readOnlySlots;
        private readonly Transform[] bones;
        private readonly Dictionary<Transform, int> slots = new();
        private readonly Transform[] joints;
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

        private ReadOnlySpan<BoneWeight1> Weights(int v, bool original = false)
        {
            if (!original && edits[v] != null)
                return edits[v];
            return new ReadOnlySpan<BoneWeight1>(source, starts[v], starts[v + 1] - starts[v]);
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
            internal readonly BoneWeight1[] Row = new BoneWeight1[16];
        }

        internal void Fit(int vertex, Map map, int[] faces, int triangle, Vector3 bary, float strength, Scratch scratch)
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
