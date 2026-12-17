using System;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Materials;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;
using Tile = Noname.AvatarTools.Tenor.SurfaceEncoding.Tile;

namespace Noname.AvatarTools.Tenor
{
    // Atlas staging happens after all geometry and shader checks. The same
    // Texture2D is bound to every participating material of the build.
    internal static class SafetyAtlas
    {
        internal sealed class Page : IDisposable
        {
            internal Texture2D Image;
            internal bool Registered;
            public void Dispose()
            {
                if (!Registered && Image != null) Object.DestroyImmediate(Image);
                Image = null;
            }
        }

        internal static void Prepare(IReadOnlyList<SurfaceEncoding> encodings, SafetyAppearance mode, SafetyAtlasSize resolution)
        {
            if (encodings.Count == 0) return;
            int size = mode == SafetyAppearance.ColorOnly ? 512 : (int)resolution;
            if (!Enum.IsDefined(typeof(SafetyAtlasSize), size))
                throw new ArgumentException("invalid safety atlas size");
            int capacity = (size / 8) * (size / 8);
            var batch = new List<SurfaceEncoding>();
            int count = 0;
            void Finish()
            {
                if (batch.Count == 0) return;
                var page = new Page { Image = Build(batch, mode, resolution) };
                foreach (var item in batch) item.Page = page;
                batch.Clear();
                count = 0;
            }
            foreach (var item in encodings)
            {
                if (item.Tiles.Length == 0) continue;
                if (count + item.Tiles.Length > capacity) Finish();
                batch.Add(item);
                count += item.Tiles.Length;
            }
            Finish();
        }

        private static Texture2D Build(IEnumerable<SurfaceEncoding> projections,
            SafetyAppearance mode, SafetyAtlasSize resolution)
        {
            var groups = projections.Distinct().ToArray();
            if (groups.Length == 0) return null;
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null ||
                !SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf))
                throw new InvalidOperationException("no GPU fallback sampling support");
            foreach (var group in groups.Where(g => g.ReplaceVertexRgb))
                foreach (var tile in group.Tiles) tile.Color = Average(Sample(tile, 32));
            return BuildPage(groups.Where(g => !g.ReplaceVertexRgb).SelectMany(g => g.Tiles), mode, resolution);
        }

        internal static Texture2D BuildPage(IEnumerable<Tile> source, SafetyAppearance mode, SafetyAtlasSize resolution)
        {
            var entries = source.GroupBy(tile => (tile.Image, tile.Tint, tile.Min, tile.Max, tile.PreserveAlpha, tile.AlphaShift)).ToArray();
            if (entries.Length == 0) return null;
            bool solid = mode == SafetyAppearance.ColorOnly;
            bool palette = solid && !entries.Any(group => group.Key.PreserveAlpha);
            int columns = Mathf.CeilToInt(Mathf.Sqrt(entries.Length));
            int size = palette ? Mathf.NextPowerOfTwo(columns) : solid ? 512 : (int)resolution;
            if (size < 1 || size > 2048 || size > SystemInfo.maxTextureSize ||
                !palette && (!Mathf.IsPowerOfTwo(size) || size / columns < 8))
                throw new InvalidOperationException("too many tiles for fallback resolution");
            // Every tile starts on a block boundary at every retained level.
            // Stop while each tile still has its own bilinear guard. This also
            // keeps a small accessory from picking up adjacent colors at a distance.
            int last = 0;
            if (!palette)
            {
                last = 1;
                while ((32 << last) <= size / columns) last++;
            }
            int alignment = 4 << last;
            int cell = palette ? 1 : size / columns / alignment * alignment;
            int border = palette ? 0 : 1 << last;
            int side = cell - 2 * border;
            var pixels = new Color32[size * size];
            bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            for (int i = 0; i < entries.Length; i++)
            {
                var tile = entries[i].First();
                int x = i % columns * cell + border, y = i / columns * cell + border;
                var sample = Sample(tile, palette ? 32 : side);
                var representative = solid ? Average(sample) : Color.white;
                if (!tile.PreserveAlpha && solid) representative.a = 1;
                for (int dy = -border; dy < side + border; dy++)
                    for (int dx = -border; dx < side + border; dx++)
                    {
                        int u = Mathf.Clamp(dx, 0, side - 1), v = Mathf.Clamp(dy, 0, side - 1);
                        var value = solid ? representative : sample[v * side + u];
                        if (solid && tile.PreserveAlpha) value.a = sample[v * side + u].a;
                        pixels[(y + dy) * size + x + dx] = linear ? value.gamma : value;
                    }
                foreach (var other in entries[i])
                {
                    var extent = other.Max - other.Min;
                    other.Origin = new Vector2((x + .5f) / size, (y + .5f) / size);
                    other.Scale = new Vector2(extent.x <= 1e-8f ? 0 : (side - 1f) / (size * extent.x),
                        extent.y <= 1e-8f ? 0 : (side - 1f) / (size * extent.y));
                }
            }
            return Upload(pixels, size, last + 1, entries.Any(e => e.Key.PreserveAlpha), palette);
        }

        private static Texture2D Upload(Color32[] pixels, int size, int levels, bool alpha, bool palette)
        {
            var atlas = new Texture2D(size, size, TextureFormat.RGBA32, levels, false)
            {
                name = palette ? "TENOR Fallback Colors" : "TENOR Fallback Atlas",
                filterMode = palette ? FilterMode.Point : FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp, anisoLevel = 0
            };
            try
            {
                atlas.SetPixels32(pixels);
                atlas.Apply(!palette, false);
                var format = alpha ? TextureFormat.BC7 : TextureFormat.DXT1;
                if (!palette && SystemInfo.SupportsTextureFormat(format))
                    EditorUtility.CompressTexture(atlas, format, TextureCompressionQuality.Normal);
                if (atlas.mipmapCount != levels || !atlas.isDataSRGB)
                    throw new InvalidOperationException("unexpected fallback layout");
                atlas.Apply(false, true);
                if (!TextureMipChain.EnableStreaming(atlas, 0))
                    throw new InvalidOperationException("could not retain fallback streaming");
                return atlas;
            }
            catch { Object.DestroyImmediate(atlas); throw; }
        }

        private static Color Average(Color[] values)
        {
            var sum = Vector3.zero;
            float weight = 0;
            foreach (var c in values)
            {
                sum += new Vector3(c.r, c.g, c.b) * c.a;
                weight += c.a;
            }
            if (weight == 0) return Color.clear;
            sum /= weight;
            return new Color(sum.x, sum.y, sum.z, weight / values.Length);
        }

        // The source may be non-readable, compressed, or have wrap settings
        // independent of other rows. Sampling it directly retains those modes.
        // https://docs.unity3d.com/2022.3/Documentation/ScriptReference/Graphics.Blit.html
        private static Color[] Sample(Tile tile, int size)
        {
            var previous = RenderTexture.active; bool srgb = GL.sRGBWrite;
            var target = RenderTexture.GetTemporary(size, size, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
            Texture2D read = null;
            try
            {
                GL.sRGBWrite = false;
                Graphics.Blit(tile.Image, target, tile.Max - tile.Min, tile.Min);
                RenderTexture.active = target;
                read = new Texture2D(size, size, TextureFormat.RGBAFloat, false, true);
                read.ReadPixels(new Rect(0, 0, size, size), 0, 0, false);
                var values = read.GetPixels();
                for (int i = 0; i < values.Length; i++)
                {
                    var v = values[i] * tile.Tint;
                    if (tile.PreserveAlpha) v.a += tile.AlphaShift;
                    else v.a = 1;
                    if (!SurfaceEncoding.Finite(v)) throw new InvalidOperationException("non-finite fallback sample");
                    values[i] = new Color(Mathf.Clamp01(v.r), Mathf.Clamp01(v.g), Mathf.Clamp01(v.b), Mathf.Clamp01(v.a));
                }
                return values;
            }
            finally
            {
                if (read != null) Object.DestroyImmediate(read);
                RenderTexture.active = previous; GL.sRGBWrite = srgb;
                RenderTexture.ReleaseTemporary(target);
            }
        }
    }
}
