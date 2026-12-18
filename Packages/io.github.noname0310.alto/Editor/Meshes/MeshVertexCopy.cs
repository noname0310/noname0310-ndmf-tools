using System;
using System.Collections.Generic;
using System.Linq;
using Unity.Collections;
using UnityEngine;

namespace Noname.AvatarTools.Meshes
{
    // Both atlas UV splits and material-row splits must carry all source
    // streams, arbitrary influences, bind poses and every morph frame.
    internal static class MeshVertexCopy
    {
        // Unity supplies the preceding UV stream when a channel is missing.
        // A missing source is all zero. A present stream is widened to xy01
        // or xyz1, which differs from Mesh.GetUVs<Vector4>'s zero padding.
        // See the native draw cases in SkinnedMeshAssemblyTests.
        internal static Vector4 ShaderUv(Vector4 value, int dimension)
        {
            if (dimension == 0) return Vector4.zero;
            if (dimension < 3) value.z = 0;
            if (dimension < 4) value.w = 1;
            return value;
        }

        internal static void Streams(Mesh source, Mesh output, List<int> vertices)
        {
            output.SetVertexBufferParams(vertices.Count, source.GetVertexAttributes());
            using (var data = Mesh.AcquireReadOnlyMeshData(source))
                for (int stream = 0; stream < source.vertexBufferCount; stream++)
                {
                    int stride = source.GetVertexBufferStride(stream);
                    if (output.GetVertexBufferStride(stream) != stride) throw new InvalidOperationException("Unsupported vertex stream layout.");
                    var input = data[0].GetVertexData<byte>(stream);
                    using var buffer = new NativeArray<byte>(checked(vertices.Count * stride), Allocator.Temp);
                    for (int i = 0; i < vertices.Count; i++) NativeArray<byte>.Copy(input, vertices[i] * stride, buffer, i * stride, stride);
                    output.SetVertexBufferData(buffer, 0, 0, buffer.Length, stream);
                }
            output.bindposes = source.bindposes;
            using (var counts = source.GetBonesPerVertex())
            using (var weights = source.GetAllBoneWeights())
                if (weights.Length != 0)
                {
                    // Unity compacts a one-influence SetBoneWeights stream
                    // to implicit weights, even when the source explicitly
                    // supplied four weight/index lanes. Preserve that layout
                    // and any zero-weight lanes on legacy four-wide sources.
                    if (source.GetVertexAttributeDimension(UnityEngine.Rendering.VertexAttribute.BlendWeight) == 4 &&
                        source.GetVertexAttributeDimension(UnityEngine.Rendering.VertexAttribute.BlendIndices) == 4 &&
                        FourOrFewer(counts))
                    {
                        var original = source.boneWeights;
                        if (original.Length == source.vertexCount)
                        {
                            output.boneWeights = vertices.Select(i => original[i]).ToArray();
                            return;
                        }
                    }
                    var offsets = new int[source.vertexCount + 1];
                    for (int i = 0; i < source.vertexCount; i++) offsets[i + 1] = offsets[i] + counts[i];
                    using var newCounts = new NativeArray<byte>(vertices.Select(v => counts[v]).ToArray(), Allocator.Temp);
                    using var newWeights = new NativeArray<BoneWeight1>(vertices.Sum(v => (int)counts[v]), Allocator.Temp);
                    int offset = 0;
                    foreach (int vertex in vertices)
                    { NativeArray<BoneWeight1>.Copy(weights, offsets[vertex], newWeights, offset, counts[vertex]); offset += counts[vertex]; }
                    output.SetBoneWeights(newCounts, newWeights);
                }
        }

        private static bool FourOrFewer(NativeArray<byte> counts)
        {
            for (int i = 0; i < counts.Length; i++) if (counts[i] > 4) return false;
            return true;
        }

        internal static void Morphs(Mesh source, Mesh output, List<int> vertices)
        {
            var positions = new Vector3[source.vertexCount]; var normals = new Vector3[source.vertexCount]; var tangents = new Vector3[source.vertexCount];
            for (int shape = 0; shape < source.blendShapeCount; shape++)
                for (int frame = 0; frame < source.GetBlendShapeFrameCount(shape); frame++)
                {
                    source.GetBlendShapeFrameVertices(shape, frame, positions, normals, tangents);
                    output.AddBlendShapeFrame(source.GetBlendShapeName(shape), source.GetBlendShapeFrameWeight(shape, frame),
                        vertices.Select(v => positions[v]).ToArray(), vertices.Select(v => normals[v]).ToArray(), vertices.Select(v => tangents[v]).ToArray());
                }
        }
    }
}
