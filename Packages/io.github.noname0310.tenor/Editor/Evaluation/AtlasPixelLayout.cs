using System;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Materials;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.Tenor
{
    // A chart lives in the texel coordinates of the selected source mip.
    // Transforms are translations and quarter turns. We never round the
    // vertex UVs themselves, only the rectangle enclosing the triangle set.
    internal sealed class AtlasPixelLayout : MaterialAtlasRaster
    {
        internal sealed class Tile
        {
            internal Texture2D Image;
            internal int Level;
            internal RectInt Source, Destination;
            internal bool Turn;
            internal int FixedGuard;
            internal bool FixedFootprint => FixedGuard > 0;
            internal Tile Container;

            internal Vector2 Map(Vector2 pixel)
            {
                // A contained chart retains its own wrap origin. Translate
                // before rotating the allocation that supplies its pixels.
                var root = Container ?? this;
                pixel += (Vector2)(Source.position - root.Source.position);
                return (Vector2)root.Destination.position +
                    (root.Turn ? new Vector2(root.Source.height - pixel.y, pixel.x) : pixel);
            }
        }

        private sealed class Patch
        {
            internal readonly Tile Tile;
            private readonly Vector2 scale, offset;
            internal Patch(Tile tile, Vector2 scale, Vector2 offset)
            {
                Tile = tile;
                this.scale = scale;
                this.offset = offset;
            }
            internal Vector2 Map(Vector2 uv) => Tile.Map(Vector2.Scale(uv, scale) + offset);
        }

        // A disconnected chart with one UV has zero derivatives, even if
        // other charts using the same image need a reduced mip. Keep its
        // original bilinear footprint when there is room on the same page.
        // Reserve entire destination blocks so a new sample cannot change
        // the encoding of any existing level-zero texel or its guard.
        internal sealed class PointCells
        {
            private readonly Dictionary<(Texture2D, Vector2Int), Tile> added = new();
            private readonly int block, span, columns, rows, budget;
            private readonly bool[] used;
            private int next;

            internal PointCells(Tile[] placed, int width, int height, int padding, int block)
            {
                // Bound the number of additional dispatches on meshes with
                // thousands of points sharing a small number of atlas tiles.
                budget = placed.Length;
                this.block = block;
                // Center the 2x2 footprint at the corner of four blocks.
                // Each of the four taps then has a uniform compression block
                // instead of sharing endpoints with the other three colors.
                // A point has no screen-space derivatives. Use as many
                // whole blocks per tap as fit the normal border, at least one.
                span = 2 * Math.Max(1,(padding+1)/block);
                columns = Math.Max(0,width/block-span+1);
                rows = Math.Max(0,height/block-span+1);
                used = new bool[columns * rows];
                foreach (var tile in placed) Occupy(tile.Destination,padding);
            }

            // Each entry represents a possible block-aligned origin. Mark
            // every origin whose footprint could touch this allocation.
            private void Occupy(RectInt r, int padding)
            {
                int xMin = Math.Max(0,(r.x-padding)/block-span+1);
                int yMin = Math.Max(0,(r.y-padding)/block-span+1);
                int xEnd = Math.Min(columns,(r.xMax+padding+block-1)/block);
                int yEnd = Math.Min(rows,(r.yMax+padding+block-1)/block);
                for (int y=yMin; y<yEnd; y++)
                    for (int x=xMin; x<xEnd; x++)
                        used[y*columns+x] = true;
            }

            internal Tile Claim(Texture2D image, Vector2Int start)
            {
                if (added.TryGetValue((image,start), out var existing)) return existing;
                if (added.Count >= budget) return null;
                while (next < used.Length && used[next]) next++;
                if (next == used.Length) return null;
                int inset = span*block/2-1;
                var dst = new RectInt(next%columns*block+inset,next/columns*block+inset,2,2);
                Occupy(dst,inset);
                next++;
                var tile = new Tile
                {
                    Image=image, Source=new RectInt(start.x,start.y,2,2), Destination=dst, FixedGuard=inset
                };
                added.Add((image,start), tile);
                return tile;
            }

            internal Tile[] AppendTo(Tile[] placed)
            {
                if (added.Count == 0) return placed;
                var result = new Tile[placed.Length+added.Count];
                placed.CopyTo(result,0);
                added.Values.CopyTo(result,placed.Length);
                return result;
            }
        }

        internal sealed class Input
        {
            internal readonly Dictionary<RectInt, Tile> Tiles = new();
            private readonly Dictionary<(Renderer, int), List<(int[] Vertices, Patch Patch)>> bindings = new();
            private readonly Dictionary<(Renderer, int), Dictionary<int, Patch>> slots = new();
            private readonly Dictionary<(Renderer, int), (Vector2 Scale, Vector2 Offset)> transforms = new();
            private Dictionary<Patch, Vector2> points;
            // Preserve an existing full-size native block when the output
            // format permits a bit-for-bit copy.
            internal bool NeedsPointCells(TextureFormat format) =>
                points != null && (level > 0 || image.format != format);
            private readonly Texture2D image;
            internal AtlasPages.Sampling Sampling => new(image);
            private readonly int level;
            private readonly int w, h;

            internal Input(Texture2D texture, float resolution)
            {
                image = texture;
                level = Mathf.RoundToInt(-Mathf.Log(resolution, 2));
                w = image == null ? 1 : Math.Max(1, image.width >> level);
                h = image == null ? 1 : Math.Max(1, image.height >> level);
            }

            // Keep a complete triangle together across a wrap. Equivalent
            // charts separated by a whole period can share physical pixels.
            private static int Origin(int start, int size, TextureWrapMode wrap)
            {
                int period = wrap == TextureWrapMode.Repeat ? size :
                    wrap == TextureWrapMode.Mirror ? size * 2 : 0;
                return period == 0 ? start : ((start % period) + period) % period;
            }

            internal bool Add(Renderer renderer, int subMesh, Material material, SurfaceCharts.Patch[] patches, int grid,
                string textureProperty = "_MainTex")
            {
                if (patches.Length == 0 || image != null &&
                    (image.activeMipmapLimit != 0 || image.streamingMipmaps && image.loadedMipmapLevel != 0 ||
                     image.vtOnly || level >= image.mipmapCount)) return false;
                var size = new Vector2(w, h);
                var tiling = image == null ? Vector2.zero : material.GetTextureScale(textureProperty);
                var shift = image == null ? Vector2.zero : material.GetTextureOffset(textureProperty);
                var scale = Vector2.Scale(tiling,size);
                var offset = image == null ? new Vector2(.5f,.5f) : Vector2.Scale(shift,size);
                if (!tiling.Equals(Vector2.one) || !shift.Equals(Vector2.zero))
                    transforms.Add((renderer,subMesh),(tiling,shift));
                var lookup = new List<(int[], Patch)>(patches.Length);
                bindings.Add((renderer, subMesh), lookup);
                foreach (var patch in patches)
                {
                    Vector2 a = Vector2.Scale(patch.Bounds.min, scale) + offset;
                    Vector2 b = Vector2.Scale(patch.Bounds.max, scale) + offset;
                    if (!(a.sqrMagnitude < 1e12f && b.sqrMagnitude < 1e12f)) return false;
                    Vector2 lo = Vector2.Min(a,b), hi = Vector2.Max(a,b);
                    int x = Mathf.FloorToInt(lo.x/grid)*grid;
                    int y = Mathf.FloorToInt(lo.y/grid)*grid;
                    int dx = Math.Max(grid, Mathf.CeilToInt(hi.x/grid)*grid-x);
                    int dy = Math.Max(grid, Mathf.CeilToInt(hi.y/grid)*grid-y);
                    var rect = new RectInt(image == null ? x : Origin(x,w,image.wrapModeU),
                        image == null ? y : Origin(y,h,image.wrapModeV), dx, dy);
                    if (!Tiles.TryGetValue(rect, out var tile))
                        Tiles.Add(rect, tile = new Tile { Image = image, Level = level, Source = rect });
                    var entry = new Patch(tile, scale, offset - new Vector2(x,y));
                    lookup.Add((patch.Vertices, entry));
                    if (image != null && (patch.Bounds.width == 0 || tiling.x == 0) &&
                        (patch.Bounds.height == 0 || tiling.y == 0))
                    {
                        var uv = Vector2.Scale(patch.Bounds.min,tiling) + shift;
                        var at = Vector2.Scale(uv,new Vector2(image.width,image.height));
                        if (at.sqrMagnitude < 1e12f)
                            (points ??= new Dictionary<Patch,Vector2>()).Add(entry,at);
                    }
                }
                return true;
            }

            // Disconnected geometry can read overlapping regions of the same
            // source mip. Share a rectangle only if its padded area is no
            // larger and the whole result still fits the maximum page.
            internal void ShareOverlaps(int side, int padding)
            {
                if (Tiles.Count < 2) return;
                long Cost(RectInt r) => (long)(r.width + padding * 2) * (r.height + padding * 2);
                var original = Tiles.Values.OrderByDescending(t => Cost(t.Source))
                    .ThenBy(t => t.Source.y).ThenBy(t => t.Source.x).ToArray();
                var roots = new List<Tile>();
                int remaining = 262144;
                foreach (var tile in original)
                {
                    var a = tile.Source;
                    RectInt union = default;
                    long best = 0;
                    int match = -1;
                    for (int j = 0; j < roots.Count && remaining > 0; j++)
                    {
                        remaining--;
                        var b = roots[j].Source;
                        var min = Vector2Int.Min(a.min,b.min);
                        var size = Vector2Int.Max(a.max,b.max) - min;
                        if (size.x + 2*padding > side || size.y + 2*padding > side) continue;
                        var candidate = new RectInt(min,size);
                        long saving = Cost(a) + Cost(b) - Cost(candidate);
                        if (saving <= best) continue;
                        union = candidate;
                        match = j;
                        best = saving;
                        if (candidate.Equals(b)) break;
                    }
                    if (match < 0) roots.Add(tile);
                    else
                    {
                        var root = roots[match];
                        if (!union.Equals(root.Source))
                        {
                            var existing = new Tile { Source = union, Image = image, Level = level };
                            root.Container = roots[match] = existing;
                        }
                        tile.Container = roots[match];
                    }
                }

                Tiles.Clear();
                foreach (var root in roots)
                {
                    if (!Tiles.TryGetValue(root.Source,out var same)) Tiles.Add(root.Source,root);
                    else root.Container = same;
                }
                // Flatten the chains so mapping cost is independent of the
                // number of nested UV charts in this image.
                foreach (var tile in original)
                {
                    var top = tile;
                    while (top.Container != null) top = top.Container;
                    var node = tile;
                    while (node.Container != null)
                    {
                        var next = node.Container;
                        node.Container = top;
                        node = next;
                    }
                }
            }

            // Resolve per-vertex destinations only on the winning layout.
            // Retrying a mip should cost O(charts), not O(vertices).
            internal void Bind(PointCells cells)
            {
                slots.Clear();
                foreach (var pair in bindings)
                {
                    int length = 0;
                    foreach (var patch in pair.Value) length += patch.Vertices.Length;
                    var lookup = new Dictionary<int,Patch>(length);
                    foreach (var patch in pair.Value)
                    {
                        var entry = patch.Patch;
                        if (cells != null && points != null && points.TryGetValue(entry,out var at))
                        {
                            var start = Vector2Int.FloorToInt(at - new Vector2(.5f,.5f));
                            var cell = cells.Claim(image,start);
                            if (cell != null) entry = new Patch(cell,Vector2.zero,at - start);
                        }
                        foreach (int v in patch.Vertices) lookup.Add(v,entry);
                    }
                    slots.Add(pair.Key,lookup);
                }
            }

            internal Vector2 Map(Renderer renderer, int slot, int vertex, Vector2 uv)
                => slots[(renderer,slot)][vertex].Map(uv);

            // Do not wrap at vertices. A triangle may cross any number of
            // periods and the dedicated page retains the source's sampler.
            internal Vector2 MapSheet(Renderer renderer, int slot, Vector2 uv)
                => transforms.TryGetValue((renderer,slot),out var st) ? Vector2.Scale(uv,st.Scale) + st.Offset : uv;

            internal IEnumerable<(Renderer,int)> Slots => bindings.Keys;
        }

        private readonly Dictionary<(Renderer, int), Input> slots = new();
        private readonly Tile[] tiles;
        private readonly int width, height, padding;
        private readonly TextureQualitySettings quality;
        private readonly AtlasPages.Sampling sampling;

        private AtlasPixelLayout(Tile[] tiles, Input[] inputs, int width, int height, int padding, TextureQualitySettings quality, TextureFormat format)
        {
            this.width = width;
            this.height = height;
            this.padding = padding;
            this.quality = quality;
            PointCells cells = null;
            int block = AtlasPixelWriter.BlockSize(format);
            foreach (var source in inputs)
            {
                sampling.Include(source.Sampling);
                if (padding > 0)
                {
                    if (block > 0 && source.NeedsPointCells(format))
                    {
                        cells ??= new PointCells(tiles,width,height,padding,block);
                        source.Bind(cells);
                    }
                    else source.Bind(null);
                }
                foreach (var slot in source.Slots) slots.Add(slot, source);
            }
            this.tiles = cells?.AppendTo(tiles) ?? tiles;
        }

        // Spend spare space on block alignment before re-encoding. Never
        // grow the page, trim a guard, change a mip, or sacrifice a coarser
        // native block alignment that the original packing already achieved.
        private static void PreferNativeBlocks(Tile[] tiles, int width, int height, int padding, TextureFormat format)
        {
            int block = AtlasPixelWriter.BlockSize(format);
            if (block == 0) return;
            int period = 4;
            while (period % block != 0) period += 4;
            int minimum = period;
            bool useful = false;
            var native = new bool[tiles.Length];
            for (int i = 0; i < tiles.Length; i++)
            {
                var t = tiles[i];
                if (t.Image == null || !t.Image.isDataSRGB || t.Image.format != format) continue;
                native[i] = true;
                var delta = t.Destination.position - t.Source.position;
                int previous = 0;
                if (!t.Turn)
                    for (int step = block; step <= block * padding; step *= 2)
                    {
                        if (delta.x % step != 0 || delta.y % step != 0) break;
                        previous = step;
                    }
                minimum = Math.Max(minimum,previous);
                useful |= previous < block * padding;
            }
            if (!useful) return;
            var shifts = new Vector2Int[tiles.Length];
            var boxes = new Vector2Int[tiles.Length];
            var packed = new RectInt[tiles.Length];
            for (int step = block * padding; step >= minimum; step >>= 1)
            {
                int Inset(int x) => padding + ((x-padding)%step+step)%step;
                int Extent(int pixels) => (pixels+padding+step-1)/step*step;
                for (int i = 0; i < tiles.Length; i++)
                {
                    var t = tiles[i];
                    var r = native[i] ? t.Source : t.Destination;
                    var shift = shifts[i] = native[i] ? new Vector2Int(Inset(r.x),Inset(r.y))
                        : new Vector2Int(padding,padding);
                    boxes[i] = new Vector2Int(Extent(shift.x + r.width),Extent(shift.y + r.height));
                }
                if (!AtlasBins.Place(boxes,AtlasBins.Order(boxes),width,height,false,packed)) continue;
                for (int i = 0; i < tiles.Length; i++)
                {
                    var t = tiles[i];
                    if (native[i]) t.Turn = false;
                    t.Destination = new RectInt(packed[i].position + shifts[i],native[i] ? t.Source.size : t.Destination.size);
                }
                return;
            }
        }

        internal static AtlasPixelLayout Place(AtlasPages.Page page, Input[] inputs,
            TextureQualitySettings quality, BuildTarget target = BuildTarget.NoTarget, bool fixedSize = false)
        {
            int p = page.Padding;
            if (page.Dedicated)
            {
                var first = inputs.Single().Tiles.Values.First();
                var size = page.Units.Single().Dedicated;
                var full = new RectInt(Vector2Int.zero,size);
                var entire = new Tile { Image=first.Image, Level=first.Level, Source=full, Destination=full };
                return new AtlasPixelLayout(new[] { entire },inputs,size.x,size.y,0,quality,default);
            }
            var tiles = inputs.SelectMany(src => src.Tiles.Values).ToArray();
            var boxes = tiles.Select(t => t.Source.size + new Vector2Int(2*p,2*p)).ToArray();
            var order = AtlasBins.Order(boxes);
            var result = new RectInt[tiles.Length];
            int width = page.Extent.x > 0 ? page.Extent.x : page.Size;
            int height = page.Extent.y > 0 ? page.Extent.y : page.Size;
            // A planner estimate, particularly for fragmented meshes, must
            // never be used as a substitute for a verified physical layout.
            if (!AtlasBins.Place(boxes, order, width, height, true, result)) return null;
            int right = 0, end = 0;
            for (int i = 0; i < tiles.Length; i++)
            {
                RectInt r = result[i];
                right = Math.Max(right,r.xMax);
                end = Math.Max(end,r.yMax);
                tiles[i].Turn = r.width != boxes[i].x;
                tiles[i].Destination = new RectInt(r.x+p, r.y+p, r.width-2*p, r.height-2*p);
            }
            if (!fixedSize)
            {
                width = Math.Min(width,Math.Max(128,Mathf.NextPowerOfTwo(right)));
                height = Math.Min(height,Math.Max(128,Mathf.NextPowerOfTwo(end)));
            }
            var format = AtlasPixelWriter.PageFormat(quality,target);
            if (target != BuildTarget.NoTarget)
                PreferNativeBlocks(tiles,width,height,p,format);
            return new AtlasPixelLayout(tiles, inputs, width, height, p, quality, format);
        }

        public override bool AllowsTiledUVs => padding == 0;

        public override Vector2 Map(Renderer renderer, int slot, int vertex, Vector2 uv)
        {
            if (padding == 0) return slots[(renderer,slot)].MapSheet(renderer,slot,uv);
            var p = slots[(renderer,slot)].Map(renderer, slot, vertex, uv);
            return new Vector2(p.x / width, p.y / height);
        }

        internal int BudgetReductions;
        public override string Details => (BudgetReductions == 0
            ? "All selected mip resolutions fit."
            : "Reduced " + BudgetReductions + " source images below target to meet the page limit.") +
            (sampling.Mixed ? " Conflicting filter settings use page defaults." : "");

        public override Texture2D CreateImage(BuildTarget target)
            => AtlasPixelWriter.Compose(tiles, width, height, padding, quality, target, sampling);
    }
}
