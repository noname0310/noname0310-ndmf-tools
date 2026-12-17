using System;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Materials;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.Tenor
{
    // A budget hint, independent of a particular camera or avatar size.
    // A share of the available page pixels approximates a front-facing
    // surface. It can change a choice of mip, never a UV or a page cap.
    internal readonly struct AtlasSurfaceDemand
    {
        private readonly double projected;
        private readonly double weight;

        internal AtlasSurfaceDemand(double fraction, double capacity, double totalSamples)
        {
            projected = fraction * capacity;
            weight = fraction * totalSamples;
        }

        // Begin the competing layout with more detail on under-sampled
        // surfaces. Never reduce an image solely because of this estimate.
        internal int StartLevel(double samples, int target)
        {
            if (!(projected > 0 && samples > 0)) return target;
            int level = 0;
            while (level < target && samples >= 4 * projected)
            {
                samples *= .25;
                level++;
            }
            return level;
        }

        internal double Importance(double samples, int level)
        {
            if (!(projected > 0 && samples > 0)) return Math.Max(1,samples);
            // With many texels per projected pixel, a missing level is
            // unlikely to be sampled at normal distances. Retain a floor
            // for close-ups and separately test alpha and cutout errors.
            double coverage = projected / samples * (1L << (level * 2));
            return weight * Math.Clamp(coverage,1d/16,1);
        }
    }

    internal static partial class BaseColorAtlasLayout
    {
        // All choices address an authored mip directly. No intermediate
        // compressed texture or per-triangle fractional resize is needed.
        private sealed class Footprint
        {
            internal readonly int Level;
            internal readonly AtlasPixelLayout.Input Input;
            internal readonly AtlasPages.Unit Unit;
            internal readonly long Padded, SharedPadded;
            private readonly int limit, border;
            private bool? fitsShared;
            internal long Cost(bool shared) => shared ? SharedPadded : Padded;

            // A full sheet can use its own page without gutters. It cannot
            // do so if this is the only page and other sources must fit.
            internal bool Fits(bool shared)
            {
                if (!shared && Unit.Dedicated != default) return true;
                if (fitsShared.HasValue) return fitsShared.Value;
                if (SharedPadded > (long)limit*limit) return false;
                var padded = new Vector2Int[Unit.Charts.Length];
                for (int i = 0; i < padded.Length; i++)
                    padded[i] = Unit.Charts[i] + new Vector2Int(border,border);
                bool result = AtlasBins.Place(padded, AtlasBins.Order(padded), limit, limit, true);
                fitsShared = result;
                return result;
            }

            internal Footprint(int level, int id, Source source, AtlasPixelLayout.Input input, int limit, int fixedPadding)
            {
                Level = level;
                this.limit = limit;
                border = 2 * (fixedPadding > 0 ? fixedPadding : Math.Min(8, limit >> 5));
                Input = input;
                var image = source.Image;
                Vector2Int dedicated = default;
                if (image != null && Mathf.IsPowerOfTwo(image.width) && Mathf.IsPowerOfTwo(image.height) &&
                    Math.Max(image.width,image.height) >> level <= limit)
                    dedicated = new Vector2Int(Math.Max(1,image.width >> level),Math.Max(1,image.height >> level));
                if (fixedPadding > 0 && (dedicated.x != limit || dedicated.y != limit)) dedicated = default;
                Unit = new AtlasPages.Unit(id,input.Tiles.Keys.Select(r => r.size).ToArray(),
                    source.Detail,new TextureActivity(source.Activations),dedicated,source.Sampling);
                foreach (var pair in Unit.Charts)
                    SharedPadded += (long)(pair.x + border)*(pair.y + border);
                Padded = dedicated == default ? SharedPadded :
                    Math.Min(SharedPadded,(long)dedicated.x*dedicated.y);
            }
        }

        private sealed class Demand
        {
            private readonly int id, limit, fixedPadding;
            private readonly Source source;
            private readonly Dictionary<Mesh,SurfaceCharts> meshes;
            private readonly Dictionary<(int,int),Footprint> choices = new();
            private readonly Dictionary<int,double> losses = new();
            private readonly Dictionary<int,double> marginalPrices = new();

            internal Demand(int index, int maximum, Source item, Dictionary<Mesh,SurfaceCharts> charts, int fixedPadding)
            {
                id = index;
                limit = maximum;
                this.fixedPadding = fixedPadding;
                source = item;
                meshes = charts;
            }

            internal Footprint At(int level, int alignment)
            {
                if (choices.TryGetValue((level,alignment),out var previous)) return previous;
                var image = source.Image;
                if (level != source.TargetLevel && (image == null || level >= image.mipmapCount ||
                    level > source.TargetLevel + 4 || (Math.Min(image.width,image.height) >> level) < 16))
                    return choices[(level,alignment)] = null;
                var input = new AtlasPixelLayout.Input(image, 1f / (1 << level));
                foreach (var s in source.Surfaces)
                    if (!input.Add(s.Renderer, s.SubMesh, s.Material,
                        meshes[s.Mesh].Patches(s.SubMesh), alignment, s.TextureProperty)) return null;
                input.ShareOverlaps(limit, fixedPadding > 0 ? Math.Min(fixedPadding,4) : 4);
                return choices[(level,alignment)] = new Footprint(level,id,source,input,limit,fixedPadding);
            }

            // This price is only used by explicit base-color conversion
            // under a hard page cap. Presentation-preserving material packing
            // never trades a user's selected mip for more space.
            internal double Price(TextureMetrics metrics, int level, bool marginal)
            {
                int Pressure(int start) => 1 << (level - start - 1);
                if (!marginal)
                {
                    double extent = Math.Sqrt(At(source.TargetLevel,1).Unit.Area);
                    return Loss(metrics,level) * Pressure(source.TargetLevel) * Math.Max(16,extent);
                }

                // Compare adjacent choices to the same source. A step that
                // removes little of the remaining detail can still compound
                // error introduced by the first omitted mip.
                if (marginalPrices.TryGetValue(level,out double cost)) return cost;
                try
                {
                    double delta = source.Distortion(metrics,level) - source.Distortion(metrics,level-1);
                    cost = double.IsNaN(delta) ? double.PositiveInfinity : Pressure(source.SurfaceLevel) * Math.Sqrt(Math.Max(0,delta));
                }
                catch (Exception e) when (TextureSelection.Recoverable(e)) { cost = double.PositiveInfinity; }
                return marginalPrices[level] = cost;
            }

            private double Loss(TextureMetrics metrics, int level)
            {
                if (losses.TryGetValue(level,out double cached)) return cached;
                var image = source.Image;
                double loss = 1 + 2*source.Detail;
                if (metrics != null && TextureSelection.Supported(image))
                {
                    try
                    {
                        var meaning = image.isDataSRGB ? TextureMeaning.Color : TextureMeaning.Data;
                        var error = metrics.Error(image,image,meaning,level-1,level,.5f,regions:source.Regions);
                        loss += 24*error.Rms + 48*error.Alpha + 2*error.Peak + 3*error.PeakAlpha +
                            12*error.LostCoverage + 6*error.LostBoundary;
                    }
                    catch (Exception e) when (TextureSelection.Recoverable(e)) { loss += 10; }
                }
                return losses[level] = loss;
            }
        }

        private static void DistributeBudget(List<Source> sources, Dictionary<Mesh,SurfaceCharts> meshes,
            long capacity)
        {
            var areas = new double[sources.Count];
            double totalArea = 0, samples = 0;
            for (int i = 0; i < sources.Count; i++)
            {
                var source = sources[i];
                if (source.Image == null || !(source.SampledPixels > 0)) continue;
                double area = 0;
                foreach (var surface in source.Surfaces)
                {
                    double part = meshes[surface.Mesh].SurfaceArea(surface.SubMesh,surface.Renderer.localToWorldMatrix);
                    // Treat a missing pose or collapsed geometry as unknown.
                    // It might be visible at another point in an animation.
                    if (!(part > 0)) { area = 0; break; }
                    area += part;
                }
                if (!(area > 0)) continue;
                areas[i] = area;
                totalArea += area;
                samples += source.SampledPixels;
            }
            if (totalArea <= 0) return;
            for (int i = 0; i < sources.Count; i++)
                if (areas[i] > 0)
                    sources[i].Projection = new AtlasSurfaceDemand(areas[i]/totalArea,capacity,samples);
        }

        private static List<MaterialAtlasPage> PixelPages(List<Source> sources,
            Dictionary<Mesh,SurfaceCharts> meshes, TextureQualitySettings quality, int limit, int pageCount,
            int fixedPadding, TextureMetrics metrics, BuildTarget target)
        {
            if (!SystemInfo.supportsComputeShaders) return null;
            int count = sources.Count;
            int minimum = fixedPadding > 0 ? limit : Math.Min(128,limit);
            long capacity = (long)limit * limit * pageCount;
            var demands = sources.Select((s,i) => new Demand(i,limit,s,meshes,fixedPadding)).ToArray();
            var targets = sources.Select(s => s.TargetLevel).ToArray();

            // Keep the attempts immutable. A failed late restore must not
            // overwrite an earlier page's UV transform or build per-vertex
            // dictionaries for a resolution that is about to be discarded.
            (AtlasPages.Page[] Bins, Footprint[] Inputs)? Fit(int[] levels, int grid)
            {
                var inputs = new Footprint[count];
                long used = 0;
                for (int i = 0; i < count; i++)
                {
                    var input = inputs[i] = demands[i].At(levels[i], grid);
                    if (input == null || (used += Math.Min(input.Unit.Area,input.Padded)) > capacity) return null;
                }
                var bins = AtlasPages.Select(inputs.Select(i => i.Unit),minimum,limit,pageCount,quality,
                    exactPixels:true, fixedPadding:fixedPadding);
                if (bins.Any(page => !page.FullDensity)) return null;
                return (bins,inputs);
            }

            List<MaterialAtlasPage> Commit((AtlasPages.Page[] Bins, Footprint[] Inputs) result)
            {
                var pages = new List<MaterialAtlasPage>();
                foreach (var page in result.Bins)
                {
                    var raster = AtlasPixelLayout.Place(page,page.Units.Select(u => result.Inputs[u.Id].Input).ToArray(),
                        quality,target, fixedSize:fixedPadding > 0);
                    if (raster == null) return null;
                    var resolutions = new Dictionary<Material,float>();
                    int reduced = 0;
                    foreach (var unit in page.Units)
                    {
                        int id = unit.Id;
                        int level = result.Inputs[id].Level;
                        if (level > sources[id].TargetLevel) reduced++;
                        foreach (var material in sources[id].Materials)
                            resolutions.Add(material, 1f / (1 << level));
                    }
                    raster.BudgetReductions = reduced;
                    pages.Add(new MaterialAtlasPage(page.Size,page.Padding,resolutions,raster));
                }
                return pages;
            }

            // Preserve the preferred resolution before optimizing page count.
            // Four-texel alignment keeps the original phase through mip two.
            (AtlasPages.Page[] Bins, Footprint[] Inputs)? TryLayout(int[] levels) => Fit(levels,4) ?? Fit(levels,1);
            var exact = TryLayout(targets);
            if (exact != null) return Commit(exact.Value);

            (AtlasPages.Page[] Bins, Footprint[] Inputs)? Reduce(bool marginal)
            {
                var levels = (int[])targets.Clone();
                int remaining = count * 4;
                if (marginal)
                {
                    for (int i = 0; i < count; i++)
                    {
                        levels[i] = sources[i].SurfaceLevel;
                        remaining += targets[i] - levels[i];
                    }
                }
                (AtlasPages.Page[] Bins, Footprint[] Inputs)? choice = null;
                bool shared = marginal && pageCount == 1 && count > 1;
                // A fixed cap might be smaller than even the sum of the source
                // rectangles. Buy pixels where a single authored octave hurts
                // least, instead of continuously shrinking every UV island.
                var steps = new List<(int Index,int Previous)>();
                while (remaining-- > 0)
                {
                    bool blocked = false;
                    long required = 0;
                    for (int i = 0; i < count; i++)
                    {
                        var input = demands[i].At(levels[i],1);
                        if (input == null) return null;
                        blocked |= !input.Fits(shared);
                        required += input.Cost(shared);
                    }
                    double best = double.PositiveInfinity;
                    int selected = -1;
                    for (int i = 0; i < count; i++)
                    {
                        var demand = demands[i];
                        var current = demand.At(levels[i],1);
                        if (blocked && current.Fits(shared)) continue;
                        var next = demand.At(levels[i]+1,1);
                        if (next == null) continue;
                        long gain = current.Cost(shared) - next.Cost(shared);
                        if (gain <= 0) continue;
                        // A reduction beyond the deficit has diminishing returns.
                        long deficit = Math.Max(capacity / 16, required - capacity);
                        double score = demand.Price(metrics,next.Level,marginal) / Math.Min(gain,deficit);
                        if (!(score < best)) continue;
                        best = score;
                        selected = i;
                    }
                    if (selected < 0) return null;
                    steps.Add((selected,levels[selected]));
                    levels[selected]++;
                    choice = TryLayout(levels);
                    if (choice != null) break;
                }
                if (choice == null) return null;

                // Restore expensive detail whenever later decisions freed space.
                // Recheck the actual placement, not just the summed area.
                foreach (var step in steps.OrderByDescending(s => demands[s.Index].Price(metrics,s.Previous+1,marginal)))
                {
                    if (levels[step.Index] != step.Previous+1) continue;
                    levels[step.Index]--;
                    var restored = TryLayout(levels);
                    if (restored != null) choice = restored;
                    else levels[step.Index]++;
                }
                return choice;
            }

            // Shrinking a texture already reduced by the preset can cost
            // far more than spending the same space on its neighbors. Compare
            // both allocations against the original, before writing a pixel.
            var primary = Reduce(false);
            if (metrics != null && count > 1)
            {
                DistributeBudget(sources,meshes,capacity);
                var other = Reduce(true);
                if (other != null && (primary == null || Prefer(other.Value,primary.Value))) primary = other;
            }
            return primary == null ? null : Commit(primary.Value);

            bool Prefer((AtlasPages.Page[] Bins, Footprint[] Inputs) candidate,
                (AtlasPages.Page[] Bins, Footprint[] Inputs) original)
            {
                if (candidate.Bins.Length > original.Bins.Length) return false;
                int block = AtlasPixelWriter.BlockSize(AtlasPixelWriter.PageFormat(quality,target));
                if (quality.AtlasEncoding == AtlasCompression.None) block = 1;
                if (block == 0 || Blocks(candidate.Bins,block) > Blocks(original.Bins,block)) return false;
                double delta = 0, beforePeak = 0, afterPeak = 0;
                try
                {
                    for (int i = 0; i < count; i++)
                    {
                        int a = candidate.Inputs[i].Level, b = original.Inputs[i].Level;
                        if (a == b) continue;
                        double after = sources[i].Distortion(metrics,a);
                        double before = sources[i].Distortion(metrics,b);
                        delta += after - before;
                        afterPeak = Math.Max(afterPeak,after);
                        beforePeak = Math.Max(beforePeak,before);
                    }
                }
                catch (Exception e) when (TextureSelection.Recoverable(e)) { return false; }
                // A lower total must not concentrate the error on a
                // single surface. Unknown measurements keep the first fit.
                return delta < 0 && afterPeak <= beforePeak;
            }
        }

        private static long Blocks(AtlasPages.Page[] pages, int block)
        {
            long count = 0;
            foreach (var page in pages)
            {
                int w = page.Extent.x, h = page.Extent.y;
                while (true)
                {
                    count += (long)((w+block-1)/block)*((h+block-1)/block);
                    if (w <= 1 && h <= 1) break;
                    w = Math.Max(1,w >> 1);
                    h = Math.Max(1,h >> 1);
                }
            }
            return count;
        }
    }
}
