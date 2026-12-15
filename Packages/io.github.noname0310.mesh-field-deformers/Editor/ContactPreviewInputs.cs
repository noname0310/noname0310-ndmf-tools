using System.Collections.Generic;
using nadena.dev.ndmf.preview;
using UnityEngine;
using SMR = UnityEngine.SkinnedMeshRenderer;

namespace Noname.AvatarTools.Editor
{
    // NDMF reports the union of changes to the whole upstream render group. A
    // different proxy does not necessarily mean a different posed surface.
    // Keep only the inputs that are not already covered by the geometry context.
    internal sealed class ContactPreviewInputs
    {
        private readonly Dictionary<SMR, Surface> inputs = new();
        private readonly SkinWeights quality = QualitySettings.skinWeights;

        // Constraint evaluation can round a stationary bone differently on
        // successive editor ticks. Compare to the captured pose, never to the
        // last poll, so small intentional steps eventually invalidate the solve.
        internal static bool SamePose(Matrix4x4 captured, Matrix4x4 current)
        {
            if (captured.Equals(current))
                return true;
            for (int column = 0; column < 4; column++)
            {
                var a = captured.GetColumn(column);
                var b = current.GetColumn(column);
                if (a.Equals(b))
                    continue;
                // One micrometre of translation in Unity units, and a relative
                // tolerance on each basis axis. A zero axis must remain zero.
                float scale = column == 3 ? 1 : Mathf.Max(Mathf.Abs(a.x), Mathf.Max(Mathf.Abs(a.y), Mathf.Abs(a.z)));
                float epsilon = scale * 1e-6f;
                if (!float.IsFinite(epsilon) || !a.w.Equals(b.w) ||
                    !(Mathf.Abs(a.x - b.x) <= epsilon && Mathf.Abs(a.y - b.y) <= epsilon &&
                      Mathf.Abs(a.z - b.z) <= epsilon))
                    return false;
            }
            return true;
        }

        internal ContactPreviewInputs(Dictionary<SMR, SMR> proxies)
        {
            foreach (var pair in proxies)
                inputs.Add(pair.Key, new Surface(pair.Key, pair.Value));
        }

        internal bool Matches(Dictionary<SMR, SMR> proxies, RenderAspects changes)
        {
            if (quality != QualitySettings.skinWeights || inputs.Count != proxies.Count)
                return false;
            foreach (var pair in proxies)
                if (pair.Key == null || pair.Value == null || !inputs.TryGetValue(pair.Key, out var surface) ||
                    !surface.Matches(pair.Key, pair.Value, changes))
                    return false;
            return true;
        }

        private readonly struct Bone
        {
            private readonly Transform binding;
            private readonly Matrix4x4 matrix;

            internal Bone(Transform original, Transform sampled)
            {
                binding = ContactRig.BindingBone(original, sampled);
                matrix = sampled != null ? sampled.localToWorldMatrix : default;
            }

            internal bool Matches(Transform original, Transform sampled) =>
                ReferenceEquals(binding, ContactRig.BindingBone(original, sampled)) &&
                SamePose(matrix, sampled != null ? sampled.localToWorldMatrix : default);
        }

        private sealed class Surface
        {
            private readonly bool enabled;
            private readonly Mesh mesh;
            private readonly bool generated;
            private readonly Hash128? fingerprint;
            private readonly SkinQuality quality;
            private readonly Bounds bounds;
            private readonly Matrix4x4 world, boundsSpace;
            private readonly Bone[] bones;
            private readonly float[] weights;

            private static Matrix4x4 BoundsSpace(SMR r) =>
                (r.rootBone != null ? r.rootBone : r.transform).worldToLocalMatrix;

            internal Surface(SMR source, SMR proxy)
            {
                enabled = proxy.enabled;
                mesh = proxy.sharedMesh;
                if (!enabled || mesh == null)
                    return;

                generated = mesh != source.sharedMesh;
                if (generated && mesh.isReadable)
                    fingerprint = Fingerprint(mesh);
                quality = proxy.quality;
                bounds = proxy.localBounds;
                world = proxy.localToWorldMatrix;
                boundsSpace = BoundsSpace(proxy);
                var original = source.bones;
                var current = proxy.bones;
                bones = new Bone[current.Length];
                for (int i = 0; i < current.Length; i++)
                    bones[i] = new Bone(original.Length == current.Length ? original[i] : null,
                                        SkinnedSurface.VisiblePose.Resolve(proxy, current[i]));
                weights = new float[mesh.blendShapeCount];
                for (int i = 0; i < weights.Length; i++)
                    weights[i] = proxy.GetBlendShapeWeight(i);
            }

            internal bool Matches(SMR source, SMR proxy, RenderAspects changes)
            {
                if (enabled != proxy.enabled)
                    return false;
                if (!enabled)
                    return true;
                var currentMesh = proxy.sharedMesh;
                if (currentMesh == null)
                    return weights == null;
                if (weights == null || weights.Length != currentMesh.blendShapeCount ||
                    generated != (currentMesh != source.sharedMesh))
                    return false;

                // NDMF observes the authored mesh directly. Cloning it can
                // increment Unity's dirty count even though no vertex changed.
                // Do not make that assumption about mutable upstream outputs.
                if ((!generated && !ReferenceEquals(mesh, currentMesh)) || quality != proxy.quality ||
                    !bounds.Equals(proxy.localBounds) || !SamePose(world, proxy.localToWorldMatrix) ||
                    !SamePose(boundsSpace, BoundsSpace(proxy)))
                    return false;
                for (int i = 0; i < weights.Length; i++)
                    if (!weights[i].Equals(proxy.GetBlendShapeWeight(i)))
                        return false;
                var original = source.bones;
                var current = proxy.bones;
                if (bones.Length != current.Length)
                    return false;
                for (int i = 0; i < current.Length; i++)
                    if (!bones[i].Matches(original.Length == current.Length ? original[i] : null,
                                          SkinnedSurface.VisiblePose.Resolve(proxy, current[i])))
                        return false;
                if (!generated || (ReferenceEquals(mesh, currentMesh) && (changes & RenderAspects.Mesh) == 0))
                    return true;
                return fingerprint.HasValue && currentMesh.isReadable &&
                       fingerprint.Value.Equals(Fingerprint(currentMesh));
            }

            // Only upstream-generated meshes require a content key. Include
            // every channel copied to the result, not just collision positions.
            private static Hash128 Fingerprint(Mesh input)
            {
                var hash = new Hash128();
                hash.Append(input.name);
                hash.Append(input.vertexCount);
                hash.Append((int)input.indexFormat);
                var bounds = input.bounds;
                hash.Append(ref bounds);
                var layout = input.GetVertexAttributes();
                hash.Append(layout.Length);
                if (layout.Length > 0)
                    hash.Append(layout);
                using (var data = Mesh.AcquireReadOnlyMeshData(input))
                {
                    var m = data[0];
                    hash.Append(m.vertexBufferCount);
                    for (int i = 0; i < m.vertexBufferCount; i++)
                    {
                        var bytes = m.GetVertexData<byte>(i);
                        hash.Append(bytes.Length);
                        if (bytes.Length > 0)
                            hash.Append(bytes);
                    }
                    var indices = m.GetIndexData<byte>();
                    hash.Append(indices.Length);
                    if (indices.Length > 0)
                        hash.Append(indices);
                    hash.Append(m.subMeshCount);
                    for (int i = 0; i < m.subMeshCount; i++)
                    {
                        var sub = m.GetSubMesh(i);
                        hash.Append(ref sub);
                    }
                }
                var poses = input.bindposes;
                hash.Append(poses.Length);
                if (poses.Length > 0)
                    hash.Append(poses);
                var counts = input.GetBonesPerVertex();
                var influences = input.GetAllBoneWeights();
                hash.Append(counts.Length);
                if (counts.Length > 0)
                    hash.Append(counts);
                hash.Append(influences.Length);
                if (influences.Length > 0)
                    hash.Append(influences);
                hash.Append(input.blendShapeCount);
                if (input.blendShapeCount == 0 || input.vertexCount == 0)
                    return hash;
                var positions = new Vector3[input.vertexCount];
                var normals = new Vector3[input.vertexCount];
                var tangents = new Vector3[input.vertexCount];
                for (int i = 0; i < input.blendShapeCount; i++)
                {
                    hash.Append(input.GetBlendShapeName(i));
                    int frames = input.GetBlendShapeFrameCount(i);
                    hash.Append(frames);
                    for (int j = 0; j < frames; j++)
                    {
                        hash.Append(input.GetBlendShapeFrameWeight(i, j));
                        input.GetBlendShapeFrameVertices(i, j, positions, normals, tangents);
                        hash.Append(positions);
                        hash.Append(normals);
                        hash.Append(tangents);
                    }
                }
                return hash;
            }
        }
    }
}
