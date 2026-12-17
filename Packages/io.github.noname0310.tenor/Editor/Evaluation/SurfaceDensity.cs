using System;
using System.Collections.Generic;
using Noname.AvatarTools.Materials;
using UnityEngine;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.Tenor
{
    // Estimate texel density for ordinary UV-mapped surfaces. This changes the
    // relative importance of errors on fine mips only. Sampling eligibility,
    // role identification and block encoding are independent of the estimate.
    internal sealed class SurfaceDensity
    {
        private readonly AvatarMaterialAnalysis analysis;
        private readonly MaterialTextureReplacements surfaces;
        private readonly SurfaceRuleBook rules;
        private readonly Dictionary<Material,List<(Renderer renderer, int slot)>> consumers = new();
        private readonly Dictionary<Renderer,Geometry> meshes = new();
        private readonly Dictionary<(Renderer renderer, int slot),float> scales = new();
        private readonly List<int> positions = new();
        private readonly List<int> indices = new();
        private readonly double[] buckets = new double[192];

        internal SurfaceDensity(AvatarMaterialAnalysis analysis, MaterialTextureReplacements surfaces, SurfaceRuleBook rules)
        {
            this.analysis = analysis;
            this.surfaces = surfaces;
            this.rules = rules;
        }

        private List<(Renderer renderer, int slot)> Slots(Material material)
        {
            if (consumers.TryGetValue(material,out var slots)) return slots;
            slots = new List<(Renderer renderer, int slot)>();
            foreach (var renderer in analysis.Consumers(material))
            {
                if (!surfaces.TryGetSurfaceMeshSlots(renderer,material,positions))
                {
                    slots.Clear();
                    break;
                }
                foreach (int index in positions) slots.Add((renderer,index));
            }
            consumers.Add(material,slots);
            return slots;
        }

        // Use the least-dense axis of any reader. A property can be sampled
        // after the material's main texture transform and its own tiling.
        private bool Tiling(Material material, string property, out float scale)
        {
            scale = 0;
            int index = material.shader.FindPropertyIndex(property);
            if (index < 0) return false;
            if (!surfaces.TryGetSurfaceTiling(material,property,out var st)) return false;
            float x = Mathf.Abs(st.x), y = Mathf.Abs(st.y);
            if (!(x > 0) || !(y > 0) || float.IsInfinity(x) || float.IsInfinity(y)) return false;
            scale = Mathf.Min(x, y);
            // An importer can retain a scale for a slot with hidden UV
            // controls even when a shader reads the parent coordinates as is.
            if ((material.shader.GetPropertyFlags(index) & ShaderPropertyFlags.NoScaleOffset) != 0)
                scale = Mathf.Min(1f, scale);
            return true;
        }

        internal float MetersPerTexel(Material material, string property, Texture2D image)
        {
            if (!rules.TryGetProjection(material.shader,property,image.name,out var group) ||
                !Tiling(material,property,out float tiling)) return 0;
            if (group.Tiling.Length > 0 && group.Tiling != property)
            {
                if (!Tiling(material,group.Tiling,out float shared)) return 0;
                // A pass can address either the shared or the original
                // coordinates. Additional repeats must not buy it a lower mip.
                tiling *= Mathf.Min(1f, shared);
            }
            if (!(tiling > 0) || float.IsInfinity(tiling)) return 0;
            var slots = Slots(material);
            if (slots.Count == 0) return 0;
            bool protectedSurface = analysis.IsProtected(material);
            if (protectedSurface)
                foreach (var guard in group.RequireZero)
                    if (!surfaces.TryGetSurfaceFloat(material,guard,out float value) || value != 0)
                        return 0;
            float maximum = 0;
            foreach (var key in slots)
            {
                if (!protectedSurface)
                    foreach (var guard in group.RequireZero)
                        if (!analysis.TryGetConstant(key.renderer,material,guard,out float value) || value != 0)
                            return 0;
                if (!scales.TryGetValue(key,out float scale))
                {
                    if (!meshes.TryGetValue(key.renderer,out var shape))
                        meshes.Add(key.renderer,shape = Geometry.Capture(key.renderer));
                    scale = shape?.Measure(key.slot,indices,buckets) ?? 0;
                    scales.Add(key,scale);
                }
                if (!(scale > 0)) return 0;
                maximum = Mathf.Max(maximum,scale);
            }
            return maximum / (Mathf.Min(image.width,image.height)*tiling);
        }

        internal sealed class Geometry
        {
            private readonly Mesh mesh;
            private readonly Vector3[] points;
            private readonly Vector2[] uv;

            private Geometry(Mesh mesh, Matrix4x4 matrix)
            {
                this.mesh = mesh;
                points = mesh.vertices;
                uv = mesh.uv;
                for (int i = 0; i < points.Length; i++) points[i] = matrix.MultiplyVector(points[i]);
            }

            internal static Geometry Capture(Renderer renderer)
            {
                Mesh source = renderer is SkinnedMeshRenderer skinned ? skinned.sharedMesh :
                    renderer is MeshRenderer && renderer.TryGetComponent<MeshFilter>(out var filter)
                        ? filter.sharedMesh : null;
                if (source == null || !source.isReadable || source.subMeshCount == 0 ||
                    !source.HasVertexAttribute(VertexAttribute.TexCoord0) ||
                    source.GetVertexAttributeDimension(VertexAttribute.TexCoord0) < 2) return null;
                return new Geometry(source,renderer.localToWorldMatrix);
            }

            // The largest singular value of d(position)/d(uv) captures stretch
            // along either axis, even on rotated or mirrored UV islands.
            // Use surface area, not triangle count, as a weight. A handful of
            // near-singular edges must not set the budget for an entire mesh.
            internal float Measure(int slot, List<int> indices, double[] weights)
            {
                if (slot < 0 || weights.Length == 0 || points.Length != uv.Length) return 0;
                slot = Math.Min(slot,mesh.subMeshCount-1);
                if (mesh.GetTopology(slot) != MeshTopology.Triangles) return 0;
                mesh.GetIndices(indices,slot);
                Array.Clear(weights,0,weights.Length);
                double total = 0, degenerate = 0;
                for (int p = 0; p+2 < indices.Count; p+=3)
                {
                    int x = indices[p], y = indices[p+1], z = indices[p+2];
                    if ((uint)x >= points.Length || (uint)y >= points.Length || (uint)z >= points.Length)
                        return 0;
                    Vector3 a = points[y]-points[x], b = points[z]-points[x];
                    double area = Vector3.Cross(a,b).magnitude;
                    if (area == 0) continue;
                    if (double.IsNaN(area) || double.IsInfinity(area)) return 0;
                    Vector2 u = uv[y]-uv[x], v = uv[z]-uv[x];
                    double d = Math.Abs((double)u.x*v.y-(double)u.y*v.x);
                    if (d < 1e-12) { degenerate += area; continue; }
                    double half = ((a*v.y-b*u.y).sqrMagnitude + (a*v.x-b*u.x).sqrMagnitude)/(2*d*d);
                    double det = area/d;
                    double stretch2 = half+Math.Sqrt(Math.Max(0,half*half-det*det));
                    if (!(stretch2 > 0) || double.IsInfinity(stretch2)) return 0;
                    // Round up to an eighth of an octave. No per-triangle allocation.
                    int bin = (int)Math.Ceiling(4*Math.Log(stretch2,2)) + weights.Length/2;
                    if (bin >= weights.Length) return 0;
                    weights[Math.Max(0,bin)] += area;
                    total += area;
                }
                if (total <= 0 || degenerate > total*.1) return 0;
                double remaining = total*.95;
                for (int i = 0; i < weights.Length; i++)
                {
                    remaining -= weights[i];
                    if (remaining <= 0) return (float)Math.Pow(2,(i-weights.Length/2)/8d);
                }
                return 0;
            }
        }
    }
}
