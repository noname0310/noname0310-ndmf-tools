using System;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Meshes;
using UnityEngine;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.MaterialAtlas
{
    internal static class AtlasMeshRemap
    {
        // Duplicate only vertices shared by slots with different UV transforms. Keep
        // every source attribute, arbitrary skinning influences and all morph frames.
        internal static Mesh Apply(Mesh source, Rect?[] regions, Rect domain)
        {
            if (regions.Length != source.subMeshCount) throw new ArgumentException("Atlas regions must match submeshes.");
            return Apply(source, (slot, _, uv) => regions[slot] is Rect region
                ? new Vector2(region.x + (uv.x - domain.x) / domain.width * region.width,
                    region.y + (uv.y - domain.y) / domain.height * region.height)
                : uv);
        }

        // A vertex shared by several charts can retain its index whenever
        // the destination coordinates agree. Unreferenced UVs are untouched.
        internal static Mesh Apply(Mesh source, Func<int, int, Vector2, Vector2> map)
            => Prepare(source,map).Create(source);

        // Resolve every coordinate before reserving a secondary UV channel or
        // touching the renderer. A slot with no indices requires no mapping.
        internal static Plan Prepare(Mesh source, Func<int, int, Vector2, Vector2> map)
        {
            bool changed = false;
            var originalUv = new List<Vector4>(source.vertexCount);
            source.GetUVs(0, originalUv);
            if (originalUv.Count != source.vertexCount) throw new ArgumentException("Missing UV0 channel.");
            var mappedUv = new List<Vector4>(originalUv);
            var assigned = new int[source.vertexCount];
            var cached = new int[source.vertexCount];
            Dictionary<(int, Vector2), int> copies = null;
            List<int> vertices = null;
            var indices = new int[source.subMeshCount][];
            for (int slot = 0; slot < indices.Length; slot++)
            {
                var stream = indices[slot] = source.GetIndices(slot, true);
                for (int i = 0; i < stream.Length; i++)
                {
                    int original = stream[i];
                    if (assigned[original] == slot + 1)
                    {
                        stream[i] = cached[original];
                        continue;
                    }
                    var value = originalUv[original];
                    var uv = map(slot, original, new Vector2(value.x, value.y));
                    changed |= !((Vector2)value).Equals(uv);
                    int mapped = original;
                    if (assigned[original] != 0 && !((Vector2)mappedUv[original]).Equals(uv))
                    {
                        copies ??= new Dictionary<(int,Vector2),int>();
                        if (!copies.TryGetValue((original,uv), out mapped))
                        {
                            vertices ??= Enumerable.Range(0, source.vertexCount).ToList();
                            mapped = vertices.Count;
                            vertices.Add(original);
                            mappedUv.Add(value);
                            copies.Add((original,uv),mapped);
                        }
                    }
                    value.x = uv.x;
                    value.y = uv.y;
                    mappedUv[mapped] = value;
                    assigned[original] = slot + 1;
                    stream[i] = cached[original] = mapped;
                }
            }
            return new Plan(changed,mappedUv,vertices,indices);
        }

        internal sealed class Plan
        {
            internal readonly bool Changed;
            private readonly List<Vector4> mappedUv;
            private readonly List<int> vertices;
            private readonly int[][] indices;

            internal Plan(bool changed, List<Vector4> uv, List<int> remap, int[][] streams)
            {
                Changed = changed;
                mappedUv = uv;
                vertices = remap;
                indices = remap == null ? null : streams;
            }

            internal Mesh Create(Mesh source)
            {
                // Most atlases only change UVs. Keep the original base vertices,
                // submesh ranges and all native streams when no split is needed.
                var output = vertices == null ? UnityEngine.Object.Instantiate(source) : new Mesh
                    { indexFormat = vertices.Count > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16 };
                try
                {
                    output.name = source.name + " (Chained atlas)";
                    if (vertices != null) MeshVertexCopy.Streams(source, output, vertices);
                    int dimension = source.GetVertexAttributeDimension(VertexAttribute.TexCoord0);
                    if (dimension == 2) output.SetUVs(0, mappedUv.ConvertAll(v => new Vector2(v.x, v.y)));
                    else if (dimension == 3) output.SetUVs(0, mappedUv.ConvertAll(v => new Vector3(v.x, v.y, v.z)));
                    else output.SetUVs(0, mappedUv);
                    if (vertices != null)
                    {
                        output.subMeshCount = indices.Length;
                        for (int slot = 0; slot < indices.Length; slot++) output.SetIndices(indices[slot], source.GetTopology(slot), slot, false);
                        MeshVertexCopy.Morphs(source, output, vertices);
                    }
                    output.bounds = source.bounds;
                    return output;
                }
                catch { UnityEngine.Object.DestroyImmediate(output); throw; }
            }
        }
    }
}
