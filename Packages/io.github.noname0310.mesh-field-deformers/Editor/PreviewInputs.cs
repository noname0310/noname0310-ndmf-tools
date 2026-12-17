using System.Collections.Generic;
using System.Linq;
using nadena.dev.ndmf.preview;
using UnityEditor;
using UnityEngine;
using SMR = UnityEngine.SkinnedMeshRenderer;

namespace Noname.AvatarTools.Editor
{
    // NDMF reports the union of changes to the whole upstream render group. A
    // different proxy does not necessarily mean a different posed surface.
    // Keep only the inputs that are not already covered by the geometry context.
    internal sealed class PreviewInputs
    {
        private readonly Dictionary<SMR, Surface> inputs = new();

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

        private readonly ComputeContext rig;
        internal bool Reuses(SMR source, PreviewInputs previous) =>
            previous != null && previous.inputs.TryGetValue(source, out var old) && inputs[source] == old;

        internal PreviewInputs(Dictionary<SMR, SMR> proxies, Sampling sampling = Sampling.EnabledVisiblePose,
                               PreviewInputs previous = null, RenderAspects changes = RenderAspects.Everything,
                               ComputeContext generation = null)
        {
            // Keep a single subscription to the original armature across
            // material updates and slider edits. Each source asset still has
            // its own dependency so an in-place mesh edit stays local.
            if (generation != null)
            {
                rig = previous?.rig;
                if (rig == null || rig.IsInvalidated || previous.inputs.Count != proxies.Count ||
                    !proxies.Keys.All(previous.inputs.ContainsKey))
                {
                    rig = new ComputeContext("Deformer armature");
                    var observations = new PreviewObservations(rig);
                    foreach (var renderer in proxies.Keys)
                        observations.Renderer(renderer, observeMesh: false);
                }
                rig.Invalidates(generation);
            }
            foreach (var (source, proxy) in proxies)
            {
                // The identity of the snapshot is a revision token. Keep the
                // original pose on a hit, including the tolerance baseline.
                if (previous == null || !previous.inputs.TryGetValue(source, out var surface) ||
                    surface.Mode != sampling || !surface.Matches(source, proxy, changes))
                    surface = new Surface(source, proxy, sampling, generation != null);
                if (generation != null)
                    surface.Watch(generation);
                inputs.Add(source, surface);
            }
        }

        internal bool Matches(Dictionary<SMR, SMR> proxies, RenderAspects changes)
        {
            if (inputs.Count != proxies.Count)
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
                binding = SkinnedSurface.BindingBone(original, sampled);
                matrix = sampled != null ? sampled.localToWorldMatrix : default;
            }

            internal bool Matches(Transform original, Transform sampled) =>
                ReferenceEquals(binding, SkinnedSurface.BindingBone(original, sampled)) &&
                SamePose(matrix, sampled != null ? sampled.localToWorldMatrix : default);
        }

        // Contact ignores disabled renderers and samples the visible pose of
        // NaN switches. An offset is also needed for hidden garments and bodies
        // and uses the unmodified skinning of the upstream pipeline.
        internal enum Sampling { EnabledVisiblePose, AllRenderers }

        private sealed class Surface
        {
            internal readonly Sampling Mode;
            private readonly ComputeContext authoredMesh;

            private readonly bool enabled;
            private readonly SkinWeights skinWeights = QualitySettings.skinWeights;
            private readonly bool clampShapes = PlayerSettings.legacyClampBlendShapeWeights;
            private readonly Mesh mesh;
            private readonly bool generated;
            private readonly Hash128? fingerprint;
            private readonly SkinQuality quality;
            private readonly Bounds bounds;
            private readonly Matrix4x4 world, boundsSpace;
            private readonly Bone[] bones;
            private readonly float[] weights;

            internal void Watch(ComputeContext generation) => authoredMesh?.Invalidates(generation);

            private static Matrix4x4 BoundsSpace(SMR r) =>
                (r.rootBone != null ? r.rootBone : r.transform).worldToLocalMatrix;

            private Transform Sampled(SMR proxy, Transform bone) =>
                Mode == Sampling.EnabledVisiblePose ? SkinnedSurface.VisiblePose.Resolve(proxy, bone) : bone;

            internal Surface(SMR source, SMR proxy, Sampling sampling, bool watchMesh)
            {
                Mode = sampling;
                if (watchMesh && source.sharedMesh != null)
                {
                    // Preserve in-place edit notifications per renderer across
                    // generations even when another garment invalidates the group.
                    authoredMesh = new ComputeContext("Deformer source mesh");
                    authoredMesh.Observe(source.sharedMesh);
                }
                enabled = sampling == Sampling.AllRenderers || proxy.enabled;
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
                                        Sampled(proxy, current[i]));
                weights = new float[mesh.blendShapeCount];
                for (int i = 0; i < weights.Length; i++)
                    weights[i] = proxy.GetBlendShapeWeight(i);
            }

            internal bool Matches(SMR source, SMR proxy, RenderAspects changes)
            {
                if (authoredMesh?.IsInvalidated == true || skinWeights != QualitySettings.skinWeights ||
                    clampShapes != PlayerSettings.legacyClampBlendShapeWeights ||
                    (Mode == Sampling.EnabledVisiblePose && enabled != proxy.enabled))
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
                                          Sampled(proxy, current[i])))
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
