using System;
using System.Collections.Generic;
using UnityEngine;

namespace Noname.AvatarTools.Tenor
{
    // Cuts are legal only across a strip of constant texels on every mip.
    // An empty cell is a sufficient condition. A partially occupied cell
    // counts in full, so the grid resolution cannot remove a small mark.
    internal static class SparseCuts
    {
        internal readonly struct Split
        {
            internal readonly RectInt Parent, First, Second;
            internal readonly long Benefit;
            internal Split(RectInt parent, RectInt a, RectInt b, long benefit)
            {
                Parent = parent; First = a; Second = b; Benefit = benefit;
            }
        }

        private static RectInt Union(RectInt a, RectInt b)
        {
            if (a.width == 0) return b;
            int x = Math.Min(a.xMin, b.xMin), y = Math.Min(a.yMin,b.yMin);
            return new RectInt(x, y, Math.Max(a.xMax,b.xMax)-x, Math.Max(a.yMax,b.yMax)-y);
        }

        private static long Area(RectInt r) => (long)r.width * r.height;

        internal static RectInt Align(RectInt rect, int last, int block)
        {
            int guard = 2 << last;
            int alignment = block << last;
            int x = (rect.xMin - guard) & -alignment;
            int y = (rect.yMin - guard) & -alignment;
            int right = (rect.xMax + guard + alignment - 1) & -alignment;
            int top = (rect.yMax + guard + alignment - 1) & -alignment;
            return new RectInt(x, y, right - x, top - y);
        }

        private static Split Best(RectInt region, RectInt[] cells, int last, int block)
        {
            long total = Area(Align(region,last,block));
            Split best = default;
            // Sweep cell boundaries in both directions. Prefix and suffix
            // bounds let each candidate account for hardware filter margins
            // and alignment in the compressed block grid.
            var sorted = new List<RectInt>();
            foreach (var cell in cells)
                if (region.Overlaps(cell)) sorted.Add(cell);
            if (sorted.Count < 2) return best;
            var suffix = new RectInt[sorted.Count + 1];
            for (int axis = 0; axis < 2; axis++)
            {
                if (axis == 0) sorted.Sort((a,b) => a.x.CompareTo(b.x));
                else sorted.Sort((a,b) => a.y.CompareTo(b.y));
                for (int i = sorted.Count - 1; i >= 0; i--)
                    suffix[i] = Union(suffix[i+1], sorted[i]);
                if (!suffix[0].Equals(region)) return default;
                var left = default(RectInt);
                for (int i = 1; i < sorted.Count; i++)
                {
                    left = Union(left, sorted[i-1]);
                    var right = suffix[i];
                    if (axis == 0 ? left.xMax >= right.xMin : left.yMax >= right.yMin) continue;
                    var a = Align(left,last,block);
                    var b = Align(right,last,block);
                    if (a.Overlaps(b)) continue;
                    long gain = total - Area(a) - Area(b);
                    if (gain > best.Benefit) best = new Split(region,left,right,gain);
                }
            }
            return best;
        }

        internal static Split[] Propose(RectInt region, RectInt[] cells, int last, int block)
        {
            var root = Best(region, cells, last, block);
            if (root.Benefit == 0) return Array.Empty<Split>();
            var pending = new List<Split> { root };
            var cuts = new List<Split>();
            // Bound the shader selection work. The unsplit rectangle always
            // competes against all proposed layouts.
            while (pending.Count != 0 && cuts.Count < 5)
            {
                int next = 0;
                for (int i = 1; i < pending.Count; i++)
                    if (pending[i].Benefit > pending[next].Benefit) next = i;
                var cut = pending[next];
                pending.RemoveAt(next);
                cuts.Add(cut);
                var first = Best(cut.First, cells, last, block);
                var second = Best(cut.Second, cells, last, block);
                if (first.Benefit > 0) pending.Add(first);
                if (second.Benefit > 0) pending.Add(second);
            }
            return cuts.ToArray();
        }
    }
}
