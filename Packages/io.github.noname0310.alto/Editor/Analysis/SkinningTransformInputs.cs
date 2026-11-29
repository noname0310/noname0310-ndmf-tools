using System;
using System.Collections.Generic;
using UnityEngine;

namespace Noname.AvatarTools.Analysis
{
    // A build-epoch proof about transform reads, not a bone-palette rewrite.
    // Root bones, renderer transforms and non-skinning readers remain graph edges.
    internal sealed class SkinningTransformInputs
    {
        private readonly AvatarAnimationIndex animations;
        private readonly Dictionary<Mesh, HashSet<int>> meshInputs = new();
        private readonly Dictionary<SkinnedMeshRenderer, HashSet<Transform>> rendererInputs = new();

        internal SkinningTransformInputs(AvatarAnimationIndex animations) => this.animations = animations;

        internal bool MayRead(SkinnedMeshRenderer renderer, Transform bone)
        {
            if (!rendererInputs.TryGetValue(renderer, out var inputs))
                rendererInputs.Add(renderer, inputs = Collect(renderer));
            return inputs == null || inputs.Contains(bone);
        }

        private HashSet<Transform> Collect(SkinnedMeshRenderer renderer)
        {
            var meshes = new HashSet<Mesh>();
            if (renderer.sharedMesh != null) meshes.Add(renderer.sharedMesh);
            foreach (var use in animations.ForObject(renderer))
            {
                if (!use.Complete || use.Immutable || use.Binding.propertyName.StartsWith("m_Bones", StringComparison.Ordinal)) return null;
                if (use.Binding.propertyName != "m_Mesh") continue;
                if (!use.Binding.isPPtrCurve || use.ObjectKeys == null) return null;
                foreach (var key in use.ObjectKeys)
                {
                    if (key.value == null) continue;
                    if (key.value is not Mesh mesh) return null;
                    meshes.Add(mesh);
                }
            }
            var bones = renderer.bones;
            var result = new HashSet<Transform>();
            foreach (var mesh in meshes)
            {
                if (!meshInputs.TryGetValue(mesh, out var indices)) meshInputs.Add(mesh, indices = Collect(mesh));
                if (indices == null) return null;
                foreach (int index in indices)
                {
                    if (index >= bones.Length || bones[index] == null) return null;
                    result.Add(bones[index]);
                }
            }
            return result;
        }

        private static HashSet<int> Collect(Mesh mesh)
        {
            if (!mesh.isReadable) return null;
            var result = new HashSet<int>();
            using var counts = mesh.GetBonesPerVertex();
            using var weights = mesh.GetAllBoneWeights();
            // An unskinned mesh has no palette reads. A malformed partial buffer
            // does not prove that any transform is unobserved.
            if (weights.Length == 0 && counts.Length == 0) return result;
            if (counts.Length != mesh.vertexCount) return null;
            long total = 0;
            foreach (byte count in counts) total += count;
            if (total != weights.Length) return null;
            var poses = mesh.bindposes;
            foreach (var influence in weights)
            {
                // Valid native weight buffers contain positive entries. Retain
                // invalid/zero entries rather than reasoning about NaN * zero.
                if (!MotionAnalysis.Finite(influence.weight) || influence.weight <= 0 || influence.weight > 1 ||
                    influence.boneIndex < 0 || influence.boneIndex >= poses.Length) return null;
                result.Add(influence.boneIndex);
            }
            foreach (int index in result)
                for (int element = 0; element < 16; element++)
                    if (!MotionAnalysis.Finite(poses[index][element])) return null;
            return result;
        }
    }
}
