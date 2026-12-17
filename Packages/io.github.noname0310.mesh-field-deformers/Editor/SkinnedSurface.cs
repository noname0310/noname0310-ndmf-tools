using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Editor
{
    internal static class SkinnedSurface
    {
        // Mesh-section visibility can be encoded as a scale switch on an otherwise
        // identity bone. Its initial constraint may already have evaluated between
        // build passes. Sample the visible pose for both BakeMesh and inverse skinning.
        // Only change the build/preview renderer's palette, never the driven transform,
        // the weights or the bind poses. Keep invalid geometry errors for other cases.
        internal sealed class VisiblePose : IDisposable
        {
            private List<(SkinnedMeshRenderer renderer, Transform[] original)> saved;

            internal static Transform Resolve(SkinnedMeshRenderer renderer, Transform bone)
            {
                if (bone == null)
                    return null;
                var scale = bone.localScale;
                if (!float.IsNaN(scale.x) || !float.IsNaN(scale.y) || !float.IsNaN(scale.z) ||
                    !bone.localPosition.Equals(Vector3.zero) || !bone.localRotation.Equals(Quaternion.identity) ||
                    bone.parent == null || renderer.transform.IsChildOf(bone) ||
                    (renderer.rootBone != null && renderer.rootBone.IsChildOf(bone)))
                    return bone;
                return bone.parent;
            }

            internal Transform[] Sample(SkinnedMeshRenderer renderer)
            {
                var original = renderer.bones;
                Transform[] visible = null;
                bool[] invalid = null;
                for (int i = 0; i < original.Length; i++)
                {
                    var bone = Resolve(renderer, original[i]);
                    if (bone != null && !Finite(bone.localToWorldMatrix))
                        (invalid ??= new bool[original.Length])[i] = true;
                    if (bone == original[i])
                        continue;
                    visible ??= (Transform[])original.Clone();
                    visible[i] = bone;
                }
                if (invalid != null)
                {
                    CheckInfluences(renderer, visible ?? original, invalid);
                    // BakeMesh can still read discarded influences for its bounds.
                    // Keep these unused slots finite only while sampling.
                    visible ??= (Transform[])original.Clone();
                    for (int i = 0; i < invalid.Length; i++)
                        if (invalid[i])
                            visible[i] = renderer.transform;
                }
                if (visible == null)
                    return null;
                saved ??= new List<(SkinnedMeshRenderer, Transform[])>();
                saved.Add((renderer, original));
                renderer.bones = visible;
                return original;
            }

            private static bool Finite(Matrix4x4 m) =>
                SurfaceNormalField.Finite(m.GetColumn(0)) && SurfaceNormalField.Finite(m.GetColumn(1)) &&
                SurfaceNormalField.Finite(m.GetColumn(2)) && SurfaceNormalField.Finite(m.GetColumn(3));

            // BakeMesh builds its bounds before we can inspect the vertices. Reject
            // malformed skinning here, after resolving visibility switches. Only
            // inspect vertex weights if the sampled palette contains a bad matrix.
            private static void CheckInfluences(SkinnedMeshRenderer renderer, Transform[] bones, bool[] invalid)
            {
                var mesh = renderer.sharedMesh;
                using var counts = mesh.GetBonesPerVertex();
                using var weights = mesh.GetAllBoneWeights();
                int limit = InfluenceLimit(renderer);
                int start = 0;
                for (int vertex = 0; vertex < counts.Length; vertex++)
                {
                    int count = counts[vertex];
                    for (int i = 0; i < count && i < limit; i++)
                    {
                        var w = weights[start + i];
                        int slot = w.boneIndex;
                        if (w.weight > 0 && (uint)slot < invalid.Length && invalid[slot])
                            throw new InvalidOperationException(
                                $"Mesh Field Deformers: '{renderer.name}' uses bone '{bones[slot].name}' " +
                                $"with a non-finite transform at vertex {vertex}.");
                    }
                    start += count;
                }
            }

            public void Dispose()
            {
                if (saved == null)
                    return;
                for (int i = saved.Count - 1; i >= 0; i--)
                    if (saved[i].renderer != null)
                        saved[i].renderer.bones = saved[i].original;
                saved = null;
            }
        }

        // NDMF can replace every transform with a shadow bone. Skin with the proxy, but
        // resolve humanoid, physics and mask membership through the authored bone slots.
        internal static Transform BindingBone(Transform source, Transform bone) =>
            source != null && bone != null && bone.root != source.root ? source : bone;

        internal static void BakeWorld(SkinnedMeshRenderer renderer, out Vector3[] positions, out Vector3[] normals)
        {
            var baked = new Mesh();
            try
            {
                // true is essential: the baked coordinates are then in renderer-local space,
                // including compensation for the renderer's scale (FBX renderers often use 100).
                renderer.BakeMesh(baked, true);
                if (baked.vertexCount != renderer.sharedMesh.vertexCount)
                    throw new InvalidOperationException($"Mesh Field Deformers: could not bake '{renderer.name}'.");
                positions = baked.vertices;
                normals = baked.normals;
                if (normals.Length != positions.Length)
                {
                    baked.RecalculateNormals();
                    normals = baked.normals;
                }
                var toWorld = renderer.localToWorldMatrix;
                var normalToWorld = toWorld.inverse.transpose;
                for (int i = 0; i < positions.Length; i++)
                {
                    positions[i] = toWorld.MultiplyPoint3x4(positions[i]);
                    normals[i] = normalToWorld.MultiplyVector(normals[i]).normalized;
                    if (!SurfaceNormalField.Finite(positions[i]))
                        throw new InvalidOperationException(
                            $"Mesh Field Deformers: '{renderer.name}' contains non-finite vertices.");
                }
            }
            finally
            {
                Object.DestroyImmediate(baked);
            }
        }

        // Evaluate authored BlendShapes in bind space. A contact correction is
        // stored before skinning. Its normal change must start from this pose,
        // while the original mesh and the authored frames remain independent.
        internal static void ApplyShapePose(Mesh mesh, float[] pose, ref Vector3[] points, ref Vector3[] normals,
                                            ref Vector4[] tangents)
        {
            Vector3[] dp = null, dn = null, dt = null;
            bool clamp = PlayerSettings.legacyClampBlendShapeWeights;
            for (int shape = 0; shape < pose.Length; shape++)
            {
                int count = mesh.GetBlendShapeFrameCount(shape);
                if (count == 0)
                    continue;
                float weight = pose[shape];
                float first = mesh.GetBlendShapeFrameWeight(shape, 0);
                if (weight == 0 && first >= 0)
                    continue;
                if (clamp)
                {
                    weight = Mathf.Max(0, weight);
                    if (weight == 0 && first > 0)
                        continue;
                }
                if (dp == null)
                {
                    points = (Vector3[])points.Clone();
                    normals = (Vector3[])normals.Clone();
                    tangents = (Vector4[])tangents.Clone();
                    dp = new Vector3[points.Length];
                    dn = new Vector3[points.Length];
                    dt = new Vector3[points.Length];
                }

                if (count == 1 || weight < first)
                {
                    // A lone zero-weight frame is a step with legacy clamping.
                    // It has no finite slope for extrapolation.
                    float scale = first != 0 ? weight / first : (clamp && weight > 0 ? 1 : 0);
                    ApplyFrame(mesh, shape, 0, clamp ? Mathf.Clamp01(scale) : scale,
                               points, normals, tangents, dp, dn, dt);
                    continue;
                }
                int next = 1;
                while (next < count - 1 && weight > mesh.GetBlendShapeFrameWeight(shape, next))
                    next++;
                float start = mesh.GetBlendShapeFrameWeight(shape, next - 1);
                float end = mesh.GetBlendShapeFrameWeight(shape, next);
                float t = end > start ? (weight - start) / (end - start) : 1;
                // Above the last frame BakeMesh still measures t from the preceding
                // weight, but drops that frame's delta instead of subtracting it.
                if (weight <= end)
                    ApplyFrame(mesh, shape, next - 1, 1 - t, points, normals, tangents, dp, dn, dt);
                else if (clamp)
                    t = 1;
                ApplyFrame(mesh, shape, next, t, points, normals, tangents, dp, dn, dt);
            }
        }

        private static void ApplyFrame(Mesh mesh, int shape, int frame, float scale, Vector3[] points, Vector3[] normals,
                                       Vector4[] tangents, Vector3[] dp, Vector3[] dn, Vector3[] dt)
        {
            if (scale == 0)
                return;
            mesh.GetBlendShapeFrameVertices(shape, frame, dp, dn, dt);
            for (int i = 0; i < points.Length; i++)
                points[i] += dp[i] * scale;
            for (int i = 0; i < normals.Length; i++)
                normals[i] += dn[i] * scale;
            for (int i = 0; i < tangents.Length; i++)
                tangents[i] += (Vector4)(dt[i] * scale);
        }

        internal static int InfluenceLimit(SkinnedMeshRenderer renderer)
        {
            int limit = renderer.quality == SkinQuality.Auto ? (int)QualitySettings.skinWeights : (int)renderer.quality;
            return limit <= 0 ? 255 : limit;
        }

        // A collapsed accessory can share its renderer with an unrelated contact patch.
        // An inverse is needed only at vertices that actually have a displacement.
        internal static Matrix4x4[] InverseSkinning(SkinnedMeshRenderer renderer, Vector3[] displacement,
                                                    Matrix4x4[] result = null)
        {
            var mesh = renderer.sharedMesh;
            result ??= new Matrix4x4[mesh.vertexCount];
            int first = 0;
            while (first < result.Length && (displacement[first].Equals(Vector3.zero) || result[first].m33 != 0))
                first++;
            if (first == result.Length)
                return result;
            var bones = renderer.bones;
            var bindposes = mesh.bindposes;
            var boneMatrices = new Matrix4x4[bindposes.Length];
            for (int i = 0; i < boneMatrices.Length; i++)
                if (i < bones.Length && bones[i] != null)
                    boneMatrices[i] = bones[i].localToWorldMatrix * bindposes[i];

            using var counts = mesh.GetBonesPerVertex();
            using var weights = mesh.GetAllBoneWeights();
            int cursor = 0;
            int limit = InfluenceLimit(renderer);
            for (int vertex = 0; vertex < result.Length; vertex++)
            {
                int count = counts.Length == result.Length ? counts[vertex] : 0;
                if (vertex < first || result[vertex].m33 != 0 || displacement[vertex].Equals(Vector3.zero))
                {
                    cursor += count;
                    continue;
                }
                var matrix = Matrix4x4.zero;
                float total = 0;
                for (int j = 0; j < count; j++)
                {
                    var weight = weights[cursor++];
                    if (j >= limit || weight.weight <= 0)
                        continue;
                    int bone = weight.boneIndex;
                    if (bone >= bones.Length || bone >= boneMatrices.Length || bone < 0 || bones[bone] == null)
                        throw new InvalidOperationException(
                            $"Mesh Field Deformers: '{renderer.name}' has a missing skinning bone.");
                    var m = boneMatrices[bone];
                    float w = weight.weight;
                    matrix.m00 += m.m00 * w;
                    matrix.m01 += m.m01 * w;
                    matrix.m02 += m.m02 * w;
                    matrix.m10 += m.m10 * w;
                    matrix.m11 += m.m11 * w;
                    matrix.m12 += m.m12 * w;
                    matrix.m20 += m.m20 * w;
                    matrix.m21 += m.m21 * w;
                    matrix.m22 += m.m22 * w;
                    total += w;
                }
                if (total <= 0)
                {
                    matrix = renderer.localToWorldMatrix;
                }
                else
                {
                    // Unity renormalizes the influences when the renderer quality limits their count.
                    for (int row = 0; row < 3; row++)
                        for (int col = 0; col < 3; col++)
                            matrix[row, col] /= total;
                    matrix.m33 = 1;
                }
                float scaleProduct = ((Vector3)matrix.GetColumn(0)).magnitude *
                                     ((Vector3)matrix.GetColumn(1)).magnitude *
                                     ((Vector3)matrix.GetColumn(2)).magnitude;
                if (!SurfaceNormalField.Finite(scaleProduct) || scaleProduct <= 0 ||
                    Mathf.Abs(matrix.determinant) < 1e-8f * scaleProduct)
                    throw new InvalidOperationException(
                        $"Mesh Field Deformers: '{renderer.name}' has singular skinning at displaced vertex {vertex}. Remove zero scales or use a neutral pose.");
                result[vertex] = matrix.inverse;
            }
            return result;
        }
    }
}
