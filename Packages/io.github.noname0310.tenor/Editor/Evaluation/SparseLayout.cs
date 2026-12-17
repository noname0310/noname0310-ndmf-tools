using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Noname.AvatarTools.Materials;
using UnityEngine;

namespace Noname.AvatarTools.Tenor
{
    // A crop is valid only if its exterior is one constant on every authored
    // level. Every surviving compressed block is copied without re-encoding.
    internal sealed class SparseLayout : SamplingPlan
    {
        // One census per selection. All mip levels must agree with the
        // same decoded corner color. The crop has no atlas-specific state,
        // so a rejected neighbor cannot affect a later layout.
        internal sealed class Footprint
        {
            internal readonly Vector4 Neutral;
            internal readonly RectInt Region;
            internal readonly int Last;
            internal readonly Texture2D Image;
            private TextureMipChain chain;
            private bool unavailable;
            internal RectInt[] Cells;
            internal readonly Dictionary<int,SparseCuts.Split[]> Partitions = new();
            internal Footprint(Texture2D image, Vector4 neutral, RectInt region, int last)
            {
                Image = image;
                Neutral = neutral;
                Region = region;
                Last = last;
            }

            internal TextureMipChain Blocks()
            {
                if (chain == null && !unavailable)
                {
                    chain = TextureMipChain.Read(Image);
                    unavailable = chain == null;
                }
                return chain;
            }
        }

        internal sealed class Survey
        {
            private readonly TextureMetrics metrics;
            private readonly Dictionary<Texture2D,Footprint> entries = new();

            internal Survey(TextureMetrics metrics) { this.metrics = metrics; }

            internal Footprint Inspect(Texture2D image)
            {
                if (!entries.TryGetValue(image, out var result))
                {
                    // A failed readback is ineligible for the rest of this selection.
                    entries.Add(image, null);
                    entries[image] = result = Crop(metrics, image);
                }
                return result;
            }

            internal SparseCuts.Split[] Cuts(Footprint crop, int last, int block)
            {
                if (crop.Last < 0 || Math.Max(crop.Region.width, crop.Region.height) < (8 << last))
                    return Array.Empty<SparseCuts.Split>();
                if (!crop.Partitions.TryGetValue(last, out var cuts))
                {
                    crop.Cells ??= metrics.OccupiedCells(crop.Image, crop.Last, crop.Region);
                    cuts = SparseCuts.Propose(crop.Region, crop.Cells, last, block);
                    crop.Partitions.Add(last,cuts);
                }
                return cuts;
            }

            internal bool Match(Texture2D first, Texture2D second)
            {
                if (first.graphicsFormat != second.graphicsFormat || first.format != second.format) return false;
                var a = Inspect(first);
                if (a == null) return false;
                var b = Inspect(second);
                return b != null && a.Neutral.Equals(b.Neutral);
            }
        }

        private sealed class Tile
        {
            internal readonly Texture2D Image;
            internal readonly RectInt Region;
            internal readonly int Last, Margin;
            internal TextureMipChain Chain;
            internal int X, Y, Input;
            internal Tile(Texture2D image, RectInt region, int last, int margin)
            {
                Image = image;
                Region = region;
                Last = last;
                Margin = margin;
            }
        }

        private readonly Tile[] tiles;
        private readonly int width, height, levels, block, stride;

        private SparseLayout(Tile[] tiles, int w, int h, int levels, int block, int stride,
            EncodingCost cost) : base(tiles[0].Image, "Sparse", cost)
        {
            this.tiles = tiles;
            width = w;
            height = h;
            this.levels = levels;
            this.block = block;
            this.stride = stride;
        }

        private static (int block, int stride) Format(TextureFormat format) => format switch
        {
            TextureFormat.R8 => (1,1),
            TextureFormat.RG16 => (1,2),
            TextureFormat.RGBA32 or TextureFormat.BGRA32 or TextureFormat.ARGB32 => (1,4),
            TextureFormat.DXT1 or TextureFormat.BC4 => (4,8),
            TextureFormat.DXT5 or TextureFormat.BC5 or TextureFormat.BC7 => (4,16),
            _ => (0,0)
        };

        private static bool Supported(TextureWrapMode mode) =>
            mode == TextureWrapMode.Repeat || mode == TextureWrapMode.Clamp;

        private static Footprint Crop(TextureMetrics metrics, Texture2D image)
        {
            int block = Format(image.format).block;
            if (block == 0 || image.filterMode == FilterMode.Point || image.anisoLevel > 1 ||
                !Supported(image.wrapModeU) || !Supported(image.wrapModeV) ||
                !Mathf.IsPowerOfTwo(image.width) || !Mathf.IsPowerOfTwo(image.height) ||
                image.width > 8192 || image.height > 8192 || image.width < 32 || image.height < 32)
                return null;
            int x = image.width, y = image.height, right = 0, top = 0;
            int last = -1;
            Vector4 neutral = default;
            // Start at the coarsest mip. Non-uniform tails and edge-touching
            // gradients usually disqualify ordinary maps in the first dispatch.
            for (int level = image.mipmapCount - 1; level >= 0; level--)
            {
                var box = metrics.Occupied(image, level, out neutral);
                if (box.width == 0) continue;
                if (last < 0) last = level;
                x = Math.Min(x, box.xMin << level);
                y = Math.Min(y, box.yMin << level);
                right = Math.Max(right, box.xMax << level);
                top = Math.Max(top, box.yMax << level);
                if (x < block || y < block || right + block > image.width || top + block > image.height)
                    return null;
            }
            return new Footprint(image, neutral, last < 0 ? default : new RectInt(x, y, right-x, top-y), last);
        }

        private static Tile Align(Footprint crop, RectInt region, int last, int block)
        {
            var image = crop.Image;
            int alignment = block << last;
            // Reserve a neutral tile even for an entirely constant source. A
            // neighbor with a longer tail can otherwise bleed into this one.
            if (crop.Last < 0)
            {
                int size = Math.Max(alignment, 4 << last);
                return new Tile(image, new RectInt(0,0,size,size), -1, 1 << last);
            }
            // One texel on either side of the clamp point on the coarsest
            // surviving mip. More than one tap per axis remains available.
            var rect = SparseCuts.Align(region, last, block);
            if (rect.xMin < 0 || rect.yMin < 0 || rect.xMax > image.width || rect.yMax > image.height) return null;
            return new Tile(image, rect, crop.Last, 1 << last);
        }

        private static bool Pack(Tile[] tiles, out int width, out int height)
        {
            var sizes = new Vector2Int[tiles.Length];
            var placements = new RectInt[tiles.Length];
            for (int i = 0; i < tiles.Length; i++) sizes[i] = tiles[i].Region.size;
            if (!AtlasBins.PackTiles(sizes, Math.Min(SystemInfo.maxTextureSize,8192), placements,
                    out width, out height)) return false;
            for (int i = 0; i < tiles.Length; i++)
            {
                tiles[i].X = placements[i].x;
                tiles[i].Y = placements[i].y;
            }
            return true;
        }

        private static int Blocks(int n, int block) => Math.Max(n / block, 1);

        internal static SparseLayout Plan(IReadOnlyList<Texture2D> images, long budget, double limit, TextureQualitySettings quality,
            TextureMetrics metrics = null, Survey survey = null)
        {
            if (images.Count < 1 || images.Count > 8) return null;
            var first = images[0];
            if (first.filterMode == FilterMode.Point || first.anisoLevel > 1 ||
                !Supported(first.wrapModeU) || !Supported(first.wrapModeV) || budget < 32768)
                return null;
            var (block, stride) = Format(first.format);
            if (block == 0) return null;
            // A merged image cannot adopt multiple residency policies.
            // Account for the importer's memory format before copying bytes.
            long inputBytes = 0;
            foreach (var t in images)
            {
                if (t.format != first.format || t.graphicsFormat != first.graphicsFormat ||
                    !SamplingPlanner.Compatible(first,t)) return null;
                inputBytes += TextureSelection.Size(t);
            }
            if (inputBytes > 256L * 1024 * 1024) return null;
            using var local = survey == null && metrics == null ? TextureMetrics.Create() : null;
            if (survey == null)
            {
                metrics ??= local;
                if (metrics == null) return null;
                survey = new Survey(metrics);
            }
            var crops = new Footprint[images.Count];
            int last = 0;
            for (int i = 0; i < crops.Length; i++)
            {
                var crop = crops[i] = survey.Inspect(images[i]);
                // Unity's Vector4 operator == is approximate.
                if (crop == null || !crop.Neutral.Equals(crops[0].Neutral)) return null;
                last = Math.Max(last, crop.Last);
            }
            // Search several placements without materializing the images.
            // Only the winning layout will read back the source blocks.
            var regions = crops.Select(c => c.Region).ToList();
            var owners = Enumerable.Range(0, crops.Length).ToList();
            var cuts = new SparseCuts.Split[crops.Length][];
            var cursor = new int[crops.Length];
            var bestScore = limit;
            SparseLayout best = null;
            for (;;)
            {
                var tiles = new Tile[regions.Count];
                for (int i = 0; i < tiles.Length; i++)
                {
                    int index = owners[i];
                    var t = Align(crops[index], regions[i], last, block);
                    if (t == null) return null;
                    t.Input = index;
                    tiles[i] = t;
                }
                if (Pack(tiles,out int w,out int h))
                {
                    int levels = first.mipmapCount == 1 ? 1 : 1 + Mathf.FloorToInt(Mathf.Log(Math.Max(w,h),2));
                    long bytes = 0;
                    for (int i = 0; i < levels; i++)
                        bytes += (long)Blocks(w>>i,block)*Blocks(h>>i,block)*stride;
                    // The hardware still filters the selected source. Pay for
                    // the extra comparisons when several islands share an input.
                    var cost = new EncodingCost(bytes, .12f,
                        1.24f + .06f * (images.Count - 1) + .095f * (tiles.Length - images.Count));
                    double score = cost.Score(budget, quality);
                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = new SparseLayout(tiles, w, h, levels, block, stride, cost);
                    }
                }

                if (tiles.Length >= 8) break;
                int candidate = -1;
                long gain = 0;
                for (int i = 0; i < crops.Length; i++)
                {
                    cuts[i] ??= survey.Cuts(crops[i], last, block);
                    if (cursor[i] >= cuts[i].Length) continue;
                    long area = cuts[i][cursor[i]].Benefit;
                    if (gain >= area) continue;
                    candidate = i;
                    gain = area;
                }
                if (candidate < 0) break;
                var split = cuts[candidate][cursor[candidate]++];
                int at = regions.FindIndex(0, regions.Count, r => r.Equals(split.Parent));
                while (at >= 0 && owners[at] != candidate)
                    at = regions.FindIndex(at + 1, r => r.Equals(split.Parent));
                if (at < 0) throw new InvalidOperationException("Invalid sparse atlas partition.");
                regions[at] = split.First;
                regions.Add(split.Second);
                owners.Add(candidate);
            }
            if (best == null) return null;
            foreach (var tile in best.tiles)
            {
                tile.Chain = crops[tile.Input].Blocks();
                if (tile.Chain == null) return null;
            }
            return best;
        }

        public override bool RequiresSourceSampler => true;

        public override Texture2D CreateImage()
        {
            var pixels = new byte[checked((int)Cost.Bytes)];
            // Replicate a neutral block from the validated border, including
            // the full small-mip tail. No shader-side texture filtering.
            tiles[0].Chain.Data.Slice(0,stride).CopyTo(pixels);
            for (int i = stride; i < pixels.Length; i *= 2)
                Buffer.BlockCopy(pixels,0,pixels,i,Math.Min(i,pixels.Length-i));
            int offset = 0;
            for (int m = 0; m < levels; m++)
            {
                int pitch = stride * Blocks(width>>m,block);
                foreach (var t in tiles)
                {
                    if (m > t.Last) continue;
                    var source = t.Chain.Level(m);
                    int sourcePitch = stride * Blocks(t.Image.width>>m,block);
                    int read = ((t.Region.y>>m)/block)*sourcePitch + ((t.Region.x>>m)/block)*stride;
                    int write = offset + ((t.Y>>m)/block)*pitch + ((t.X>>m)/block)*stride;
                    int rows = (t.Region.height>>m)/block;
                    int length = (t.Region.width>>m)/block*stride;
                    for (int y = 0; y < rows; y++)
                    {
                        source.Slice(read,length).CopyTo(pixels.AsSpan(write,length));
                        read += sourcePitch;
                        write += pitch;
                    }
                }
                offset += pitch*Blocks(height>>m,block);
            }
            return Upload(width,height,Prototype.format,levels,Prototype.isDataSRGB,pixels);
        }

        public override string EmitMethods(MaterialSampleSymbols names)
        {
            int inputs = 1 + tiles.Max(t => t.Input);
            string Vector(params int[] values) =>
                "float" + values.Length + "(" +
                string.Join(",",values.Select(x => x.ToString(CultureInfo.InvariantCulture)+".0")) + ")";
            string Route(Func<Tile,string> get) => Choose(names.ImageIndex, tiles.Take(inputs).Select(get).ToArray());
            string Wrap(TextureWrapMode mode, string v) => (mode == TextureWrapMode.Repeat ? "frac(" : "saturate(") + v + ")";
            string Region(Tile t) => Vector(t.Image.width,t.Image.height,t.X-t.Region.x,t.Y-t.Region.y);
            string Bounds(Tile t) => Vector(t.X+t.Margin,t.Y+t.Margin,t.X+t.Region.width-t.Margin,t.Y+t.Region.height-t.Margin);
            string region = Route(Region);
            string clamp = Route(Bounds);
            var select = new StringBuilder();
            for (int i = inputs; i < tiles.Length; i++)
            {
                var t = tiles[i];
                var r = t.Region;
                // Every selection boundary is in the constant guard. A
                // coordinate outside all islands clamps to that same value.
                select.Append("if (");
                if (inputs > 1) select.Append("(").Append(names.ImageIndex).Append(") == ").Append(t.Input).Append("u && ");
                select.Append("all(pixel >= ").Append(Vector(r.xMin,r.yMin))
                    .Append(") && all(pixel < ").Append(Vector(r.xMax,r.yMax))
                    .Append(")) { region = ").Append(Region(t)).Append("; bounds = ").Append(Bounds(t)).Append("; }\n");
            }
            var source = new StringBuilder();
            void Add(string method, string parameters, string sample, string derivative)
            {
                source.Append("float4 ").Append(method).Append("(SamplerState s, float2 uv").Append(parameters)
                    .Append(") {\nfloat4 region = ").Append(region).Append(";\nfloat4 bounds = ").Append(clamp)
                    .Append(";\nfloat2 tile = float2(").Append(Wrap(Prototype.wrapModeU,"uv.x")).Append(",")
                    .Append(Wrap(Prototype.wrapModeV,"uv.y")).Append(");\nfloat2 size = float2(")
                    .Append(width).Append(".0,").Append(height).Append(".0);\n")
                    .Append("float2 pixel = tile*region.xy;\n").Append(select)
                    .Append("float2 mapped = clamp(pixel+region.zw,bounds.xy,bounds.zw)/size;\n")
                    .Append("float2 scale = region.xy/size;\nreturn ").Append(names.Image).Append(".")
                    .Append(sample).Append("(s,mapped,").Append(derivative).Append(");\n}\n");
            }
            // Compute derivatives before wrapping or clamping the coordinates.
            // Bias, Load, Gather and comparison operations cannot use this path.
            Add("Sample","","SampleGrad","ddx(uv)*scale,ddy(uv)*scale");
            Add("SampleGrad",", float2 dx, float2 dy","SampleGrad","dx*scale,dy*scale");
            Add("SampleLevel",", float level","SampleLevel","level");
            return source.ToString();
        }
    }
}
