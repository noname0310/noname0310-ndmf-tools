using System;
using System.Collections.Generic;
using nadena.dev.ndmf.preview;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Editor
{
    // A preview has no build-time baker. Extend only verified, row-major vertex
    // streams, transporting custom frames with the deformation. No shader source,
    // material asset or build output changes. Ambiguous layouts pass through.
    internal sealed class ContactVertexTextures : IDisposable
    {
        private readonly List<Object> owned = new();
        private readonly Dictionary<Renderer, Dictionary<Material, Material>> remaps = new();
        private readonly List<Material> slots = new();
        internal bool Any => remaps.Count != 0;

        internal void Prepare(IReadOnlyList<SurfaceOutput> outputs,
                              Dictionary<SkinnedMeshRenderer, SkinnedMeshRenderer> proxies, ComputeContext context)
        {
            // Successive groups can deform the same surface. Remap the initial
            // vertex streams directly to the final mesh, even after proxy disposal.
            var final = new Dictionary<Renderer, Mesh>();
            foreach (var o in outputs)
                final[o.Original] = o.Result != null ? o.Result : o.PreviewSource;
            foreach (var o in outputs)
            {
                if (!final.TryGetValue(o.Original, out var result) || o.Heatmap)
                    continue;
                final.Remove(o.Original);
                if (result == null || result == o.PreviewSource)
                    continue;
                foreach (var material in proxies[o.Original].sharedMaterials)
                {
                    if (material == null)
                        continue;
                    context.Observe(material);
                    if (remaps.TryGetValue(o.Original, out var map) && map.ContainsKey(material))
                        continue;
                    var copy = Extend(material, o.PreviewSource, result, context);
                    if (copy == null)
                        continue;
                    if (map == null)
                        remaps[o.Original] = map = new Dictionary<Material, Material>();
                    map[material] = copy;
                }
            }
        }

        internal void Apply(Renderer original, Renderer proxy)
        {
            if (!remaps.TryGetValue(original, out var map))
                return;
            // Respect animated material swaps and other preview filters.
            proxy.GetSharedMaterials(slots);
            bool changed = false;
            for (int i = 0; i < slots.Count; i++)
            {
                if (slots[i] == null || !map.TryGetValue(slots[i], out var replacement))
                    continue;
                slots[i] = replacement;
                changed = true;
            }
            if (changed)
                proxy.SetSharedMaterials(slots);
            slots.Clear();
        }

        private sealed class Stream
        {
            internal int Id;
            internal Texture2D Original;
            internal Color[] Data;
        }

        internal Material Extend(Material source, Mesh mesh, Mesh result,
                                 ComputeContext context = null)
        {
            var shader = source.shader;
            int count = mesh.vertexCount;
            if (!shader || !mesh.isReadable || !result.isReadable || count == 0 || result.vertexCount < count)
                return null;
            int countId = 0, sizeId = 0, counts = 0, sizes = 0;
            var vectors = new List<int>();
            int width = 0, height = 0;
            for (int i = 0; i < shader.GetPropertyCount(); i++)
            {
                int id = shader.GetPropertyNameId(i);
                switch (shader.GetPropertyType(i))
                {
                case ShaderPropertyType.Float:
                    if (source.GetFloat(id) == count)
                    {
                        counts++;
                        countId = id;
                    }
                    break;
                case ShaderPropertyType.Vector:
                    vectors.Add(id);
                    break;
                }
            }
            if (counts != 1)
                return null;
            foreach (int id in vectors)
            {
                var v = source.GetVector(id);
                if (!(v.x > 0 && v.y > 0 && v.x <= SystemInfo.maxTextureSize && v.y <= SystemInfo.maxTextureSize) ||
                    v.x != (int)v.x || v.y != (int)v.y || (int)v.y != 1 + (count - 1) / (int)v.x ||
                    !Mathf.Approximately(v.z, 1 / v.x) || !Mathf.Approximately(v.w, 1 / v.y))
                    continue;
                width = (int)v.x;
                height = (int)v.y;
                sizeId = id;
                sizes++;
            }
            if (sizes != 1)
                return null;
            int next = result.vertexCount;
            int rows = 1 + (next - 1) / width;
            if (rows > SystemInfo.maxTextureSize)
                return null;
            Stream position = null, normal = null, tangent = null;
            Vector3[] vertices = null, normals = null;
            Vector4[] tangents = null;
            for (int i = 0; i < shader.GetPropertyCount(); i++)
            {
                if (shader.GetPropertyType(i) != ShaderPropertyType.Texture)
                    continue;
                int id = shader.GetPropertyNameId(i);
                var tex = source.GetTexture(id);
                if (tex == null || tex.width != width || tex.height != height)
                    continue;
                if (!(tex is Texture2D table) || !table.isReadable || table.mipmapCount != 1 ||
                    table.filterMode != FilterMode.Point || table.wrapMode != TextureWrapMode.Clamp ||
                    (table.format != TextureFormat.RGBAFloat && table.format != TextureFormat.RGBAHalf))
                    return null;
                context?.Observe(table);
                var stream = new Stream { Id = id, Original = table, Data = table.GetPixels() };
                vertices ??= mesh.vertices;
                normals ??= mesh.normals;
                tangents ??= mesh.tangents;
                bool p = true, n = normals.Length == count, t = tangents.Length == count;
                float tolerance = table.format == TextureFormat.RGBAFloat ? 1e-6f : .001f;
                for (int k = 0; k < count; k++)
                {
                    Vector4 value = stream.Data[k];
                    Vector3 xyz = value;
                    bool unit = Mathf.Abs(xyz.sqrMagnitude - 1) < .002f;
                    p = p && value.w == 1 && (xyz - vertices[k]).sqrMagnitude <= tolerance * tolerance;
                    n = n && value.w == 1 && unit && Vector3.Dot(xyz, normals[k]) > .5f;
                    t = t && value.w == tangents[k].w && Mathf.Abs(value.w) == 1 && unit &&
                        Vector3.Dot(xyz, tangents[k]) > .5f;
                    if (!p && !n && !t)
                        return null;
                }
                // Never overwrite extra data packed after the last vertex.
                for (int k = count; k < stream.Data.Length; k++)
                    if (!stream.Data[k].Equals(Color.clear))
                        return null;
                if (p && !n && !t && position == null)
                    position = stream;
                else if (n && !p && !t && normal == null)
                    normal = stream;
                else if (t && !p && !n && tangent == null)
                    tangent = stream;
                else
                    return null;
            }
            if (position == null || tangent != null && normal == null)
                return null;
            int capacity = rows * width;
            var positions = result.vertices;
            Array.Resize(ref position.Data, capacity);
            for (int i = 0; i < next; i++)
            {
                var p = positions[i];
                position.Data[i] = new Color(p.x, p.y, p.z, 1);
            }
            if (normal != null)
            {
                var ns = result.normals;
                var ts = tangent == null ? null : result.tangents;
                if (ns.Length != next || ts != null && ts.Length != next)
                    return null;
                Array.Resize(ref normal.Data, capacity);
                if (tangent != null)
                    Array.Resize(ref tangent.Data, capacity);
                for (int i = 0; i < next; i++)
                {
                    var n = ns[i].normalized;
                    var t = ts == null ? Vector3.zero : (Vector3)ts[i];
                    if (i < count)
                    {
                        Vector3 oldN = (Vector4)normal.Data[i];
                        Vector3 oldT = ts == null ? Vector3.zero : (Vector3)(Vector4)tangent.Data[i];
                        if (ts != null && Mathf.Abs(Vector3.Dot(oldN, oldT)) > .002f)
                            return null;
                        if (ns[i].Equals(normals[i]) && (ts == null || ts[i].Equals(tangents[i])))
                            continue;
                        // A packed half-precision copy can be rebuilt directly. For
                        // artist-authored differences carry the original frame's rotation.
                        if ((normals[i] - oldN).sqrMagnitude > 1e-6f ||
                            ts != null && ((Vector3)tangents[i] - oldT).sqrMagnitude > 1e-6f)
                        {
                            var rotation = Quaternion.FromToRotation(normals[i], n);
                            if (ts != null)
                            {
                                var from = Vector3.ProjectOnPlane(rotation * (Vector3)tangents[i], n);
                                var to = Vector3.ProjectOnPlane(t, n);
                                if (from.sqrMagnitude > 1e-10f && to.sqrMagnitude > 1e-10f)
                                    rotation = Quaternion.AngleAxis(Vector3.SignedAngle(from, to, n), n) * rotation;
                            }
                            n = (rotation * oldN).normalized;
                            t = rotation * oldT;
                        }
                    }
                    if (n.sqrMagnitude < .99f)
                        return null;
                    normal.Data[i] = new Color(n.x, n.y, n.z, 1);
                    if (ts == null)
                        continue;
                    t = Vector3.ProjectOnPlane(t, n).normalized;
                    if (t.sqrMagnitude < .99f || Mathf.Abs(ts[i].w) != 1)
                        return null;
                    tangent.Data[i] = new Color(t.x, t.y, t.z, ts[i].w);
                }
            }

            var copy = new Material(source) { hideFlags = HideFlags.HideAndDontSave };
            owned.Add(copy);
            void Assign(Stream stream)
            {
                if (stream == null)
                    return;
                var texture = new Texture2D(width, rows, stream.Original.format, false, true)
                {
                    name = stream.Original.name + " (Contact preview)",
                    hideFlags = HideFlags.HideAndDontSave,
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp
                };
                owned.Add(texture);
                texture.SetPixels(stream.Data);
                texture.Apply(false, true);
                copy.SetTexture(stream.Id, texture);
            }
            Assign(position);
            Assign(normal);
            Assign(tangent);
            copy.SetFloat(countId, next);
            copy.SetVector(sizeId, new Vector4(width, rows, 1f / width, 1f / rows));
            return copy;
        }

        public void Dispose()
        {
            foreach (var resource in owned)
                if (resource != null)
                    Object.DestroyImmediate(resource);
            owned.Clear();
            remaps.Clear();
        }
    }
}
