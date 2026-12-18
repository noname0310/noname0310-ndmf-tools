using System;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Meshes;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Materials
{
    // The row is a vertex input. A vertex shared by two different rows
    // needs a copy even when the two slots have identical UVs. Preserve the
    // original index for every untouched slot before assigning any rows.
    internal sealed class MaterialRowMesh
    {
        internal sealed class Group
        {
            internal Material Material;
            internal int Stream;
            internal bool OriginalMaterial;
            internal MaterialRowShader.Carrier Carrier;
            internal MaterialDrawEncoding Encoding;
            internal readonly List<int> Slots = new();
            internal readonly List<int> Rows = new();
            internal void Add(int slot, int row) { Slots.Add(slot); Rows.Add(row); }
        }

        internal readonly List<Group> Groups = new();
        private readonly Mesh source;
        private readonly int[][] indices;
        private readonly List<int> vertices;
        private readonly List<int> selectors;
        // Zero is the shared COLOR.a layout. Other layouts may assign different
        // data to the same row number and therefore require separate vertices.
        private readonly List<Group> layouts = new() { null };
        internal int ExtraVertices => vertices.Count - source.vertexCount;
        internal bool NeedsColor { get; }
        internal bool ChangesIndexWidth { get; }

        internal MaterialRowMesh(Mesh source, IReadOnlyList<Material> materials, IReadOnlyList<Group> groups)
        {
            this.source = source;
            int count = source.vertexCount;
            vertices = Enumerable.Range(0, count).ToList();
            selectors = Enumerable.Repeat(-2, count).ToList();
            if (materials.Count < source.subMeshCount) throw new ArgumentException("Each submesh needs a material.");
            indices = new int[source.subMeshCount][];
            var members = new Group[source.subMeshCount];
            foreach (var group in groups)
                foreach (int slot in group.Slots)
                {
                    if (materials.Count > source.subMeshCount && slot == source.subMeshCount - 1)
                        throw new InvalidOperationException("a layered submesh must remain last and unmodified");
                    if (members[slot] != null) throw new InvalidOperationException("overlapping draw groups");
                    members[slot] = group;
                }
            for (int i = 0; i < members.Length; i++)
            {
                indices[i] = source.GetIndices(i);
                if (members[i] == null)
                {
                    var unchanged = new Group { Material = materials[i] };
                    unchanged.Add(i, -1); Groups.Add(unchanged);
                    foreach (int index in indices[i]) selectors[index] = -1;
                }
                else
                {
                    var group = members[i];
                    if (group.Slots[0] == i) Groups.Add(group);
                    if (group.OriginalMaterial)
                        foreach (int index in indices[i]) selectors[index] = -1;
                }
            }

            var splits = new Dictionary<(int Vertex, int Row), int>();
            foreach (var group in groups)
            {
                if (group.OriginalMaterial) continue;
                int layout = 0;
                if (group.Stream != 0 || group.Carrier.Packed || group.Carrier.ColorUv || group.Encoding?.ReplaceVertexRgb == true)
                {
                    layout = layouts.Count;
                    layouts.Add(group);
                }
                for (int i = 0; i < group.Slots.Count; i++)
                {
                    int row = group.Rows[i];
                    if ((uint)row > byte.MaxValue) throw new InvalidOperationException("material row index exceeds the color channel");
                    row |= layout << 8;
                    var triangles = indices[group.Slots[i]];
                    for (int j = 0; j < triangles.Length; j++)
                    {
                        int old = triangles[j];
                        if (selectors[old] == -2) selectors[old] = row;
                        if (selectors[old] == row) continue;
                        if (!splits.TryGetValue((old, row), out int existing))
                        {
                            existing = vertices.Count;
                            vertices.Add(old); selectors.Add(row);
                            splits.Add((old, row), existing);
                        }
                        triangles[j] = existing;
                    }
                }
            }
            NeedsColor = groups.Any(g => !g.OriginalMaterial && (g.Stream == 0 || g.Encoding?.ReplaceVertexRgb == true));
            PromotesColor = source.HasVertexAttribute(VertexAttribute.Color) &&
                source.GetVertexAttributeFormat(VertexAttribute.Color) == VertexAttributeFormat.UNorm8 &&
                groups.Any(g => g.Carrier.ColorUv);
            ChangesIndexWidth = source.indexFormat == IndexFormat.UInt16 && vertices.Count > 65535;
        }

        internal static bool CanWrite(Mesh mesh)
        {
            if (!mesh.HasVertexAttribute(VertexAttribute.Color)) return true;
            if (mesh.GetVertexAttributeDimension(VertexAttribute.Color) != 4) return false;
            var format = mesh.GetVertexAttributeFormat(VertexAttribute.Color);
            if (format != VertexAttributeFormat.Float32 && format != VertexAttributeFormat.UNorm8) return false;
            return true;
        }

        internal static MaterialRowShader.Carrier CarrierFor(Mesh mesh, Color[] colors, List<int> slots,
            Material[] materials, List<Material> rows)
        {
            if (colors == null || colors.Length != mesh.vertexCount) return default;
            // Keep one restoration value per row when possible. When a
            // small common palette exists, use the high bits of the same
            // byte as a palette index. The selector remains flat per face.
            int rowBits = 1;
            while ((1 << rowBits) < rows.Count) rowBits++;
            int limit = Math.Min(8, 256 >> rowBits);
            var palette = new List<int>(limit + 1);
            bool varying = false;
            var seen = new bool[rows.Count];
            var alpha = new int[rows.Count];
            var indices = new List<int>();
            foreach (int slot in slots)
            {
                int row = rows.IndexOf(materials[slot]);
                mesh.GetIndices(indices, slot);
                foreach (int i in indices)
                {
                    float a = colors[i].a;
                    if (float.IsNaN(a) || float.IsInfinity(a)) return default;
                    int bits = BitConverter.SingleToInt32Bits(a);
                    if (palette.Count <= limit && !palette.Contains(bits)) palette.Add(bits);
                    if (seen[row] && alpha[row] != bits) varying = true;
                    if (varying && palette.Count > limit) return default;
                    seen[row] = true;
                    alpha[row] = bits;
                }
            }
            if (seen.Any(s => !s)) return default;
            if (varying) return new MaterialRowShader.Carrier(palette.ToArray(), rowBits);
            if (alpha.All(a => a == alpha[0])) return new MaterialRowShader.Carrier(new[] { alpha[0] });
            return rows.Count <= 8 ? new MaterialRowShader.Carrier(alpha) : default;
        }

        // Some renderers already use every safe TEXCOORD. Reuse two
        // constant float components per row and restore their original
        // values before any artist vertex code. Do not quantize UV0.
        internal static MaterialRowShader.Carrier TryColorUv(Mesh mesh, Color[] colors, List<int> slots,
            Material[] materials, List<Material> rows, bool allowPalette = false, bool allowExpanded = false)
        {
            if (rows.Count == 0 || rows.Count > 8 || !CanWrite(mesh) || colors == null || colors.Length != mesh.vertexCount ||
                !mesh.HasVertexAttribute(VertexAttribute.Color) ||
                !mesh.HasVertexAttribute(VertexAttribute.TexCoord0) ||
                mesh.GetVertexAttributeDimension(VertexAttribute.TexCoord0) < 2 ||
                mesh.GetVertexAttributeFormat(VertexAttribute.TexCoord0) != VertexAttributeFormat.Float32) return default;
            if (mesh.GetVertexAttributeFormat(VertexAttribute.Color) == VertexAttributeFormat.UNorm8 &&
                (!allowExpanded || !allowPalette || materials.Length != mesh.subMeshCount ||
                 !CanExpandOtherSlots(mesh, colors, slots))) return default;
            var carrier = CarrierFor(mesh, colors, slots, materials, rows);
            if (!carrier.Restore) return Palette();
            var indices = new List<int>();
            var red = new int[rows.Count];
            var green = new int[rows.Count];
            var seen = new bool[rows.Count];
            foreach (int slot in slots)
            {
                int row = rows.IndexOf(materials[slot]);
                mesh.GetIndices(indices, slot);
                foreach (var index in indices)
                {
                    var c = colors[index];
                    if (!MaterialDrawContract.Finite((Vector4)c)) return default;
                    int r = BitConverter.SingleToInt32Bits(c.r), g = BitConverter.SingleToInt32Bits(c.g);
                    if (seen[row] && (red[row] != r || green[row] != g)) return Palette();
                    red[row] = r; green[row] = g;
                    seen[row] = true;
                }
            }
            return carrier.WithOriginalRg(red, green);

            // This trades vertex shader instructions for fewer draw calls.
            // Never approximate colors, even when neighboring floats round
            // to the same UNorm8 value. Preserve one unrestricted channel.
            // Try RGA first so an available layout keeps its compiled program.
            MaterialRowShader.Carrier Palette()
            {
                if (!allowPalette) return default;
                var layout = Search(16);
                return layout.ColorUv || !allowExpanded ? layout : Search(64);
            }

            MaterialRowShader.Carrier Search(int maximum)
            {
                var layout = TryLanes(MaterialRowShader.ColorLanes.Default, maximum);
                if (!layout.ColorUv) layout = TryLanes(new MaterialRowShader.ColorLanes(0, 1, 2), maximum);
                if (!layout.ColorUv) layout = TryLanes(new MaterialRowShader.ColorLanes(0, 2, 3), maximum);
                if (!layout.ColorUv) layout = TryLanes(new MaterialRowShader.ColorLanes(1, 2, 3), maximum);
                return layout;
            }

            MaterialRowShader.Carrier TryLanes(MaterialRowShader.ColorLanes lanes, int maximum)
            {
                int bits = 1;
                while ((1 << bits) < rows.Count) bits++;
                // The high bits are available for exact restoration up to
                // the capacity left by the row. Reserve the larger palette
                // for slot minimization after all small layouts failed.
                int limit = Math.Min(maximum, 256 >> bits);
                var palette = new List<(int U, int V, int Id)>(limit);
                var buffer = new List<int>();
                int used = 0;
                foreach (int slot in slots)
                {
                    int row = rows.IndexOf(materials[slot]);
                    if (row < 0) return default;
                    mesh.GetIndices(buffer, slot);
                    if (buffer.Count == 0) continue;
                    used |= 1 << row;
                    foreach (int index in buffer)
                    {
                        var c = colors[index];
                        if (!MaterialDrawContract.Finite((Vector4)c)) return default;
                        var key = (BitConverter.SingleToInt32Bits(c[lanes.U]), BitConverter.SingleToInt32Bits(c[lanes.V]),
                            BitConverter.SingleToInt32Bits(c[lanes.Id]));
                        if (palette.Contains(key)) continue;
                        if (palette.Count >= limit) return default;
                        palette.Add(key);
                    }
                }
                if (used != (1 << rows.Count) - 1) return default;
                var u = new int[palette.Count];
                var v = new int[palette.Count];
                var ids = new int[palette.Count];
                for (int i = 0; i < palette.Count; i++) (u[i], v[i], ids[i]) = palette[i];
                return new MaterialRowShader.Carrier(ids, bits, u, v, lanes);
            }
        }

        // UVs require a Float32 stream. The selector restores colors on its
        // own draws. On other draws only the UNorm endpoints are exactly
        // representable as floats, independent of hardware normalization.
        // Test indices even when a vertex is also in the candidate group.
        private static bool CanExpandOtherSlots(Mesh mesh, Color[] colors, List<int> slots)
        {
            if (slots.Count == mesh.subMeshCount) return true;
            var triangles = new List<int>();
            for (int i = 0; i < mesh.subMeshCount; i++)
            {
                if (slots.Contains(i)) continue;
                mesh.GetIndices(triangles, i);
                foreach (int vertex in triangles)
                {
                    var c = colors[vertex];
                    if (!Endpoint(c.r) || !Endpoint(c.g) || !Endpoint(c.b) || !Endpoint(c.a)) return false;
                }
            }
            return true;

            static bool Endpoint(float value) => value == 0f || value == 1f;
        }

        private bool PromotesColor { get; }

        private void WriteRows(Mesh output)
        {
            if (!NeedsColor) return;
            bool hasColors = source.HasVertexAttribute(VertexAttribute.Color);
            bool colorUv = layouts.Any(g => g?.Carrier.ColorUv == true);
            if (hasColors ? source.GetVertexAttributeFormat(VertexAttribute.Color) == VertexAttributeFormat.Float32 || PromotesColor : colorUv)
            {
                var src = hasColors ? source.colors : null;
                var dst = new Color[vertices.Count];
                var sourceUv = colorUv ? source.uv : null;
                for (int i = 0; i < dst.Length; i++)
                {
                    dst[i] = hasColors ? src[vertices[i]] : Color.white;
                    int key = selectors[i];
                    dst[i] = EncodeColor(dst[i], key);
                    if (key >= 0 && layouts[key >> 8]?.Carrier.ColorUv == true)
                    {
                        var uv = sourceUv[vertices[i]];
                        var lanes = layouts[key >> 8].Carrier.Lanes;
                        dst[i][lanes.U] = uv.x;
                        dst[i][lanes.V] = uv.y;
                    }
                }
                output.colors = dst;
            }
            else
            {
                var src = hasColors ? source.colors32 : null;
                var dst = new Color32[vertices.Count];
                for (int i = 0; i < dst.Length; i++)
                {
                    dst[i] = hasColors ? src[vertices[i]] : new Color32(255, 255, 255, 255);
                    if (selectors[i] >= 0) dst[i] = EncodeColor(dst[i], selectors[i]);
                }
                output.colors32 = dst;
                if (output.GetVertexAttributeFormat(VertexAttribute.Color) != VertexAttributeFormat.UNorm8)
                    throw new InvalidOperationException("material row carrier was widened");
            }
        }

        private Color EncodeColor(Color original, int key)
        {
            if (key < 0) return original;
            var group = layouts[key >> 8];
            if (group == null) original.a = (key & 255) / 255f;
            else if (group.Stream == 0)
            {
                int lane = group.Carrier.ColorUv ? group.Carrier.Lanes.Id : 3;
                original[lane] = group.Carrier.Encode(key & 255, original) / 255f;
            }
            if (group?.Encoding?.ReplaceVertexRgb == true)
            {
                var tint = group.Encoding.VertexColor(key & 255);
                original.r = tint.r; original.g = tint.g; original.b = tint.b;
            }
            return original;
        }

        private void WriteStreams(Mesh output)
        {
            bool remap = layouts.Any(g => g?.Encoding?.RemapPrimaryUv == true);
            var uv = new List<Vector4>();
            if (remap) output.GetUVs(0, uv);
            // A missing UV aliases the nearest preceding authored channel.
            // Changing UV0 or filling a hole can therefore also change UV1..7.
            // Restore the old value at the first absent successor, once for
            // the entire run. An explicit source channel ends that run.
            int changedChannels = remap ? 1 : 0;
            int wideChannels = 0;
            foreach (var layout in layouts)
            {
                if (layout == null || layout.Stream == 0) continue;
                changedChannels |= 1 << layout.Stream;
                if (layout.Encoding?.RemapPrimaryUv == true) wideChannels |= 1 << layout.Stream;
            }
            var values = new List<Vector4>();
            int previous = source.HasVertexAttribute(VertexAttribute.TexCoord0) ? 0 : -1;
            for (int channel = 1; channel < 8; channel++)
            {
                int bit = 1 << channel;
                bool payload = (changedChannels & bit) != 0;
                if (source.HasVertexAttribute(VertexAttribute.TexCoord0 + channel))
                {
                    if (payload) throw new InvalidOperationException("material row stream is occupied");
                    previous = channel;
                    continue;
                }
                if (!payload && (changedChannels & (bit >> 1)) == 0) continue;
                // Read from the already split but not yet remapped input.
                // Inserting a payload must not change another group's values,
                // including those of vertices split off an untouched slot.
                int width = 0;
                if (previous >= 0)
                {
                    width = source.GetVertexAttributeDimension(VertexAttribute.TexCoord0 + previous);
                    if (width < 2 || width > 4) throw new InvalidOperationException("unsupported aliased UV width");
                    output.GetUVs(previous, values);
                }
                int dimension = Math.Max(width == 0 ? 4 : width, (wideChannels & bit) == 0 ? 2 : 3);
                var data = new Vector4[vertices.Count];
                for (int i = 0; i < data.Length; i++)
                {
                    if (width != 0) data[i] = MeshVertexCopy.ShaderUv(values[i], width);
                    if (!payload || selectors[i] < 0) continue;
                    var group = layouts[selectors[i] >> 8];
                    if (group == null || group.Stream != channel) continue;
                    int row = selectors[i] & 255;
                    data[i].x = row;
                    if (group.Encoding?.RemapPrimaryUv != true) continue;
                    data[i].y = uv[i].x;
                    data[i].z = uv[i].y;
                }
                if (dimension == 2) output.SetUVs(channel, Array.ConvertAll(data, v => (Vector2)v));
                else if (dimension == 3) output.SetUVs(channel, Array.ConvertAll(data, v => (Vector3)v));
                else output.SetUVs(channel, data);
            }
            if (!remap) return;
            for (int i = 0; i < selectors.Count; i++)
            {
                int key = selectors[i];
                if (key < 0) continue;
                var group = layouts[key >> 8];
                if (group?.Encoding?.RemapPrimaryUv != true) continue;
                if (!group.Carrier.RestoreUv) throw new InvalidOperationException("missing original UV stream");
                var value = uv[i];
                Vector2 changed = group.Encoding.MapUv(key & 255, value);
                if (!MaterialDrawContract.Finite((Vector4)changed)) throw new InvalidOperationException("non-finite encoded UV");
                value.x = changed.x; value.y = changed.y; uv[i] = value;
            }
            switch (source.GetVertexAttributeDimension(VertexAttribute.TexCoord0))
            {
                case 2: output.SetUVs(0, uv.ConvertAll(v => (Vector2)v)); break;
                case 3: output.SetUVs(0, uv.ConvertAll(v => (Vector3)v)); break;
                case 4: output.SetUVs(0, uv); break;
                default: throw new InvalidOperationException("unsupported primary UV layout");
            }
        }

        internal Mesh Build()
        {
            var output = ExtraVertices == 0 ? Object.Instantiate(source) : new Mesh();
            try
            {
                output.name = source.name + " (ALTO slots)";
                if (ExtraVertices != 0)
                {
                    output.indexFormat = ChangesIndexWidth ? IndexFormat.UInt32 : source.indexFormat;
                    MeshVertexCopy.Streams(source, output, vertices);
                }
                WriteRows(output);
                if (layouts.Count > 1) WriteStreams(output);
                foreach (var attribute in source.GetVertexAttributes())
                    if (output.GetVertexAttributeFormat(attribute.attribute) !=
                        (attribute.attribute == VertexAttribute.Color && PromotesColor ? VertexAttributeFormat.Float32 : attribute.format) ||
                        output.GetVertexAttributeDimension(attribute.attribute) != attribute.dimension)
                        throw new InvalidOperationException($"vertex layout conversion for {attribute.attribute} from {attribute.format}/{attribute.dimension} to {output.GetVertexAttributeFormat(attribute.attribute)}/{output.GetVertexAttributeDimension(attribute.attribute)}");
                output.subMeshCount = Groups.Count;
                for (int i = 0; i < Groups.Count; i++)
                {
                    var group = Groups[i];
                    int[] data = group.Slots.Count == 1 ? indices[group.Slots[0]] : new int[group.Slots.Sum(s => indices[s].Length)];
                    var bounds = source.GetSubMesh(group.Slots[0]).bounds;
                    int offset = 0;
                    if (group.Slots.Count > 1)
                        foreach (int slot in group.Slots)
                        {
                            indices[slot].CopyTo(data, offset);
                            offset += indices[slot].Length;
                            bounds.Encapsulate(source.GetSubMesh(slot).bounds);
                        }
                    output.SetIndices(data, source.GetTopology(group.Slots[0]), i, false);
                    var descriptor = output.GetSubMesh(i); descriptor.bounds = bounds;
                    output.SetSubMesh(i, descriptor, MeshUpdateFlags.DontRecalculateBounds);
                }
                if (ExtraVertices != 0) MeshVertexCopy.Morphs(source, output, vertices);
                output.bounds = source.bounds;
                if (output.blendShapeCount != source.blendShapeCount || output.vertexCount != vertices.Count)
                    throw new InvalidOperationException("incomplete vertex copy");
                return output;
            }
            catch { Object.DestroyImmediate(output); throw; }
        }
    }
}
