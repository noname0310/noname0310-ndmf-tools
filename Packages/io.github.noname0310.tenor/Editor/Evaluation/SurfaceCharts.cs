using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.Tenor
{
    // A mesh can have several disconnected surface patches in one material
    // slot. Work in UV space so an unused gap between them costs no texels.
    internal sealed class SurfaceCharts
    {
        private readonly Mesh mesh;
        private readonly Vector2[] uvs;
        private Vector3[] positions;
        private readonly int[] parents;
        internal readonly struct Patch
        {
            internal readonly Rect Bounds;
            internal readonly int[] Vertices;
            internal Patch(Rect box, int[] vertices) { Bounds = box; Vertices = vertices; }
        }
        private readonly Dictionary<int, (Patch[] Charts, double Area, int[] Indices)> slots = new();

        internal SurfaceCharts(Mesh source)
        {
            mesh = source;
            if (source == null || !source.isReadable || !source.HasVertexAttribute(VertexAttribute.TexCoord0)) return;
            uvs = source.uv;
            parents = new int[uvs.Length];
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        internal void AddRegions(int slot, TextureRegions regions, Vector2 scale, Vector2 offset)
        {
            if (slots.TryGetValue(slot,out var item)) regions.Add(uvs,item.Indices,scale,offset);
        }

        // Measure the same indexed triangles as the UV search. A tiny
        // prop can repeat a large image many times, so UV area alone is
        // a poor estimate of how much of an avatar it covers. Use a
        // scale-aware reference pose. Animation and visibility are unknown.
        internal double SurfaceArea(int slot, Matrix4x4 toWorld)
        {
            if (!slots.TryGetValue(slot, out var patch) ||
                !mesh.HasVertexAttribute(VertexAttribute.Position)) return 0;
            positions ??= mesh.vertices;
            if (positions.Length != uvs.Length) return 0;
            int[] indices = patch.Indices;
            double area = 0;
            for (int i = 0; i < indices.Length; i += 3)
            {
                var a = positions[indices[i]];
                var b = toWorld.MultiplyVector(positions[indices[i+1]] - a);
                var c = toWorld.MultiplyVector(positions[indices[i+2]] - a);
                area += Vector3.Cross(b,c).magnitude;
            }
            return double.IsNaN(area) || double.IsInfinity(area) ? 0 : area * .5;
        }

        internal Rect[] Get(int slot) => Get(slot,out _);

        internal Rect[] Get(int slot, out double area)
        {
            var charts = Patches(slot);
            area = slots.TryGetValue(slot, out var value) ? value.Area : 0;
            return Array.ConvertAll(charts, p => p.Bounds);
        }

        internal Patch[] Patches(int slot)
        {
            if (uvs == null || uvs.Length != mesh.vertexCount || slot < 0 || slot >= mesh.subMeshCount ||
                mesh.GetTopology(slot) != MeshTopology.Triangles) return Array.Empty<Patch>();
            if (slots.TryGetValue(slot, out var known)) return known.Charts;
            var indices = mesh.GetIndices(slot, true);
            if (indices.Length % 3 != 0) return Array.Empty<Patch>();
            foreach (int i in indices)
            {
                if ((uint)i >= uvs.Length || !Finite(uvs[i].x) || !Finite(uvs[i].y))
                    return Array.Empty<Patch>();
                parents[i] = i;
            }

            int Find(int i)
            {
                while (i != parents[i])
                {
                    parents[i] = parents[parents[i]];
                    i = parents[i];
                }
                return i;
            }
            void Join(int a, int b)
            {
                a = Find(a);
                b = Find(b);
                if (a != b) parents[Math.Max(a,b)] = Math.Min(a,b);
            }
            // Placement charges a rectangle once. Quality is instead
            // weighted by every surviving triangle sampling the texture,
            // including mirrored copies and UVs that intentionally overlap.
            double twiceArea = 0;
            var repeated = new Dictionary<Vector2, int>();
            for (int i = 0; i < indices.Length; i++)
            {
                int vertex = indices[i];
                if (i % 3 != 0) Join(indices[i - 1], vertex);
                else
                {
                    var a = uvs[vertex];
                    var b = uvs[indices[i+1]];
                    var c = uvs[indices[i+2]];
                    twiceArea += Math.Abs(((double)b.x-a.x)*(c.y-(double)a.y) - ((double)b.y-a.y)*(c.x-(double)a.x));
                }
                // Unity splits vertices at normals and tangent seams.
                // Equal UV values on both sides still share the same image.
                if (repeated.TryGetValue(uvs[vertex], out int first)) Join(first, vertex);
                else repeated.Add(uvs[vertex], vertex);
            }
            var bounds = new Dictionary<int, Rect>();
            foreach (var entry in repeated)
            {
                int k = Find(entry.Value);
                var point = entry.Key;
                if (!bounds.TryGetValue(k, out var rect)) rect = new Rect(point, Vector2.zero);
                else
                {
                    rect.min = Vector2.Min(rect.min, point);
                    rect.max = Vector2.Max(rect.max, point);
                }
                bounds[k] = rect;
            }
            // A seam can have several vertices at exactly the same UV. Map
            // each referenced index once, even for a shared base vertex.
            var members = new Dictionary<int, List<int>>();
            var seen = new HashSet<int>();
            foreach (int index in indices)
            {
                if (!seen.Add(index)) continue;
                int k = Find(index);
                if (!members.TryGetValue(k, out var vs)) members.Add(k, vs = new List<int>());
                vs.Add(index);
            }
            var result = new Patch[bounds.Count];
            int p = 0;
            foreach (var pair in members)
                result[p++] = new Patch(bounds[pair.Key], pair.Value.ToArray());
            slots[slot] = (result,twiceArea*.5,indices);
            return result;
        }
    }
}
