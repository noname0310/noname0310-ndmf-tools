using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace Noname.AvatarTools.Tenor
{
    // Each unit is indivisible. A texture used on several garments therefore
    // occupies a single page, regardless of the number of renderer slots.
    internal static class AtlasPages
    {
        // A base-color page has one hardware sampler. Wrapping is local
        // to the texel copy, but filtering and LOD controls are page-wide.
        internal struct Sampling
        {
            private bool any;
            private FilterMode? filter;
            private int? anisotropy, priority;
            private float? bias;

            internal Sampling(Texture2D image)
            {
                this = default;
                if (image == null) return;
                any = true;
                filter = image.filterMode;
                anisotropy = image.anisoLevel;
                bias = image.mipMapBias;
                priority = image.streamingMipmaps ? image.streamingMipmapsPriority : 0;
            }

            internal void Include(Sampling other)
            {
                if (!other.any) return;
                if (!any) { this = other; return; }
                if (filter != other.filter) filter = null;
                if (anisotropy != other.anisotropy) anisotropy = null;
                if (bias != other.bias) bias = null;
                if (priority != other.priority) priority = null;
            }

            internal bool Mixed => any && (filter == null || anisotropy == null || bias == null);
            internal int Priority => priority ?? 0;

            internal void Apply(Texture2D page)
            {
                if (filter.HasValue) page.filterMode = filter.Value;
                if (anisotropy.HasValue) page.anisoLevel = anisotropy.Value;
                if (bias.HasValue) page.mipMapBias = bias.Value;
            }
        }

        internal sealed class Unit
        {
            internal readonly int Id;
            internal readonly Vector2Int[] Charts;
            internal readonly long Area;
            internal readonly float Detail;
            internal readonly TextureActivity Activity;
            internal readonly Vector2Int Dedicated;
            internal readonly Sampling Sampler;
            internal Unit(int id, Vector2Int[] charts, float detail, TextureActivity activity = default,
                Vector2Int dedicated = default, Sampling sampler = default)
            {
                Id = id;
                Charts = charts;
                Detail = Mathf.Clamp01(detail);
                Activity = activity;
                Dedicated = dedicated;
                Sampler = sampler;
                foreach (var r in charts) Area += (long)r.x * r.y;
            }
        }

        internal sealed class Page
        {
            internal int Size, Padding;
            internal Vector2Int Extent;
            internal Unit[] Units;
            internal double Score;
            internal bool FullDensity, Dedicated;
        }

        private sealed class Planner
        {
            private readonly int minimum, maximum;
            private readonly float densityPenalty;
            private readonly int drawCost;
            private readonly bool allowRotation;
            private readonly bool exactPixels;
            private readonly int fixedPadding;

            internal Planner(int lower, int upper, TextureQualitySettings quality, bool rotate, bool exact, int fixedPadding)
            {
                exactPixels = exact;
                minimum = lower;
                maximum = upper;
                allowRotation = rotate;
                this.fixedPadding = fixedPadding;
                densityPenalty = quality.AtlasDensityCost;
                drawCost = (int)quality.ExtraPageCost * (int)quality.ExtraPageCost;
            }

            internal Page Evaluate(Unit[] group)
            {
                var dims = new List<Vector2Int>();
                double weighted = 0;
                Sampling sampling = default;
                foreach (var unit in group)
                {
                    dims.AddRange(unit.Charts);
                    sampling.Include(unit.Sampler);
                    weighted += unit.Area * (1d + 2d * unit.Detail);
                }
                // A bounded preference for co-visible charts. It cannot justify
                // an extra page when a single page fits at the same quality.
                double separation = TextureActivity.Separation(group, u => u.Activity, u => u.Area);
                var order = AtlasBins.Order(dims);
                var boxes = new Vector2Int[dims.Count];
                var result = new Page { Score = double.PositiveInfinity, Units = group };

                for (int side = minimum; side <= maximum; side *= 2)
                {
                    int padding = fixedPadding > 0 ? fixedPadding : Math.Min(8, side >> 5);
                    bool Fits(float scale)
                    {
                        long area = 0;
                        for (int i = 0; i < dims.Count; i++)
                        {
                            int x = Math.Max(1, Mathf.CeilToInt(dims[i].x * scale)) + padding * 2;
                            int y = Math.Max(1, Mathf.CeilToInt(dims[i].y * scale)) + padding * 2;
                            if (x > side || y > side) return false;
                            area += (long)x * y;
                            if (area > (long)side * side) return false;
                            boxes[i] = new Vector2Int(x,y);
                        }
                        if (exactPixels)
                        {
                            // The long side is fixed by the maximum chart
                            // dimension. Test rectangular pages before paying
                            // for a square. The physical placement is repeated
                            // in the same order when publishing the winner.
                            int atLeast = Mathf.NextPowerOfTwo((int)((area+side-1)/side));
                            for (int edge = Math.Max(atLeast,minimum); edge <= side; edge *= 2)
                            {
                                if (AtlasBins.Place(boxes,order,side,edge,allowRotation))
                                {
                                    result.Extent = new Vector2Int(side,edge);
                                    return true;
                                }
                                if (edge < side && AtlasBins.Place(boxes,order,edge,side,allowRotation))
                                {
                                    result.Extent = new Vector2Int(edge,side);
                                    return true;
                                }
                            }
                            return false;
                        }
                        // Only estimate when an external backend decides the
                        // placement for a very fragmented input.
                        return dims.Count > 256 ? area <= .70d * side * side
                            : AtlasBins.Place(boxes, order, side, side, allowRotation);
                    }
                    if (exactPixels)
                    {
                        // No amount of saved space can buy a second resize.
                        // Infeasible subsets must be representable in the
                        // partition search without infinities in greedy deltas.
                        // A texture that occupies an entire page has no
                        // neighbors to bleed into. Never reduce a full UV
                        // sheet solely to add gutters around its outside.
                        bool placed = Fits(1);
                        long pixels = (long)result.Extent.x * result.Extent.y;
                        var native = group[0].Dedicated;
                        if (group.Length == 1 && native.x > 0 && native.y > 0 &&
                            Math.Max(native.x,native.y) >= minimum &&
                            native.x <= side && native.y <= side &&
                            (fixedPadding == 0 || native.x == side && native.y == side) &&
                            (!placed || (long)native.x*native.y <= pixels))
                        {
                            result.Dedicated = true;
                            result.Extent = native;
                            pixels = (long)native.x*native.y;
                        }
                        else if (!placed) continue;
                        result.Size = side;
                        result.Padding = padding;
                        // Prefer compatible hardware filters on a tie.
                        // Never reject a full-resolution candidate for this.
                        result.Score = pixels + drawCost +
                            Math.Min(drawCost * .4d, pixels * .12d) * separation +
                            (sampling.Mixed ? Math.Min(drawCost * .25d, pixels * .1d) : 0);
                        result.FullDensity = true;
                        return result;
                    }
                    // If the filter borders alone fill a page, assigning
                    // zero detail a low score can favor a tiny, unusable page.
                    // Try the next size first. Only relax the guard when even
                    // the largest permitted page cannot hold one texel per chart.
                    if (!Fits(0))
                    {
                        if (side < maximum) continue;
                        while (padding > 1 && !Fits(0)) padding--;
                    }
                    float density = 1;
                    if (!Fits(1))
                    {
                        float lo = 0, hi = 1;
                        for (int step = 0; step < 8; step++)
                        {
                            float mid = (lo + hi) * .5f;
                            if (Fits(mid)) lo = mid; else hi = mid;
                        }
                        density = lo;
                    }
                    double deficit = 1d - density;
                    double cost = (double)side * side + drawCost + weighted * densityPenalty * deficit * deficit;
                    cost += Math.Min(drawCost * .4d, side * side * .12d) * separation;
                    if (density == 0 && side != maximum) continue;
                    if (cost < result.Score)
                    {
                        result.Score = cost;
                        result.Size = side;
                        result.Padding = padding;
                    }
                    if (density == 1) break;
                }
                if (exactPixels)
                    result.Score = 1e14 + weighted;
                return result;
            }

            internal Page[] Exact(Unit[] units, int limit)
            {
                int all = (1 << units.Length) - 1;
                var pages = new Page[all + 1];
                var best = new (double cost, int part)[limit + 1, all + 1];
                for (int mask = 1; mask <= all; mask++)
                {
                    var group = new List<Unit>();
                    for (int i = 0; i < units.Length; i++)
                        if ((mask & (1 << i)) != 0) group.Add(units[i]);
                    pages[mask] = Evaluate(group.ToArray());
                    best[1, mask] = (pages[mask].Score, mask);
                }
                for (int count = 2; count <= limit; count++)
                for (int mask = 1; mask <= all; mask++)
                {
                    var candidate = best[count-1, mask];
                    int head = mask & -mask;
                    for (int part = (mask-1)&mask; part != 0; part = (part-1)&mask)
                    {
                        if ((part & head) == 0) continue;
                        double cost = pages[part].Score + best[count-1, mask ^ part].cost;
                        if (cost < candidate.cost) candidate = (cost, part);
                    }
                    best[count, mask] = candidate;
                }
                var output = new List<Page>();
                while (all != 0)
                {
                    int part = best[limit--,all].part;
                    output.Add(pages[part]); all ^= part;
                }
                return output.ToArray();
            }

            internal Page[] Greedy(Unit[] units, int limit)
            {
                var pages = new List<Page>();
                // Best-fit insertion followed by exchanges between pages.
                // Retain the one-page reference as an upper cost bound.
                var reference = Evaluate(units);
                foreach (var item in units)
                {
                    Page next = pages.Count < limit ? Evaluate(new[] { item }) : null;
                    double cost = next?.Score ?? double.PositiveInfinity;
                    int selected = -1;
                    for (int i = 0; i < pages.Count; i++)
                    {
                        var merged = Evaluate(pages[i].Units.Append(item).ToArray());
                        double change = merged.Score - pages[i].Score;
                        if (change > cost) continue;
                        cost = change; next = merged; selected = i;
                    }
                    if (selected < 0) pages.Add(next);
                    else pages[selected] = next;
                }
                if (units.Length <= 64 && pages.Count > 1)
                {
                    foreach (var unit in units)
                    {
                        int old = pages.FindIndex(p => p.Units.Contains(unit));
                        var source = pages[old];
                        if (source.Units.Length == 1) continue;
                        var left = Evaluate(source.Units.Where(u => u != unit).ToArray());
                        int chosen = -1;
                        Page right = null;
                        double change = 0;
                        for (int i = 0; i < pages.Count; i++)
                        {
                            if (i == old) continue;
                            var candidate = Evaluate(pages[i].Units.Append(unit).ToArray());
                            double delta = left.Score + candidate.Score - pages[i].Score - source.Score;
                            if (delta >= change) continue;
                            change = delta; chosen = i; right = candidate;
                        }
                        if (chosen < 0) continue;
                        pages[old] = left; pages[chosen] = right;
                    }
                }
                return pages.Sum(p => p.Score) < reference.Score ? pages.ToArray() : new[] { reference };
            }
        }

        internal static Page[] Select(IEnumerable<Unit> demands, int minimum, int maximum, int limit,
            TextureQualitySettings quality, bool rotate = true, bool exactPixels = false, int fixedPadding = 0)
        {
            if (minimum < 32 || maximum > 8192 || maximum < minimum ||
                !Mathf.IsPowerOfTwo(minimum) || !Mathf.IsPowerOfTwo(maximum) || limit < 1)
                throw new ArgumentOutOfRangeException(nameof(maximum));
            var units = demands.OrderByDescending(t => t.Area).ThenBy(t => t.Activity.First).ThenBy(t => t.Id).ToArray();
            if (units.Length == 0) return Array.Empty<Page>();
            limit = Math.Min(limit, units.Length);
            var planner = new Planner(minimum, maximum, quality, rotate, exactPixels, fixedPadding);
            if (limit == 1) return new[] { planner.Evaluate(units) };
            // Each chart occurs in half the subsets. Keep the work budget
            // of nine sources with 128 charts, allowing more detailed meshes
            // when the number of different source images is small.
            const int maxChartVisits = 128 << 8;
            bool exact = units.Length <= 9 &&
                         units.Sum(u => (long)u.Charts.Length) <= (maxChartVisits >> (units.Length - 1));
            return exact ? planner.Exact(units, limit) : planner.Greedy(units, limit);
        }
    }
}
