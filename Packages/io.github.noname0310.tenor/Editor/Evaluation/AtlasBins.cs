using System;
using System.Collections.Generic;
using UnityEngine;

namespace Noname.AvatarTools.Tenor
{
    // Deterministic packing for estimated UV charts and exact texel copies.
    // The rectangles already include any filter guards and block alignment.
    internal static class AtlasBins
    {
        private readonly struct Layout
        {
            internal readonly int Width, Height, LeftMask, Left, Right;
            internal readonly bool Stack;
            internal Layout(int w, int h, int mask = 0, int first = -1, int second = -1, bool stack = false)
            {
                Width = w; Height = h; LeftMask = mask; Left = first; Right = second; Stack = stack;
            }
        }

        // Keep the non-dominated extents of every subset. A smaller extent
        // can always replace a larger one in a horizontal or vertical cut.
        // The shader allows at most eight tiles. All tile extents already
        // include filter guards and are multiples of the same mip block,
        // so placing them edge-to-edge preserves every required alignment.
        internal static bool PackTiles(Vector2Int[] tiles, int maximum, RectInt[] output, out int width, out int height)
        {
            width = height = 0;
            if (tiles.Length == 0 || tiles.Length > 8 || output.Length != tiles.Length ||
                maximum <= 0 || maximum > 16384) return false;
            int all = (1 << tiles.Length) - 1;
            var layouts = new List<Layout>[all + 1];
            for (int i = 0; i < tiles.Length; i++)
            {
                var size = tiles[i];
                if (size.x <= 0 || size.y <= 0 || size.x > maximum || size.y > maximum) return false;
                layouts[1 << i] = new List<Layout> { new(size.x, size.y, first: i) };
            }
            for (int subset = 1; subset <= all; subset++)
            {
                if (layouts[subset] != null) continue;
                var candidates = layouts[subset] = new List<Layout>();
                void Consider(Layout next)
                {
                    if (next.Width > maximum || next.Height > maximum) return;
                    foreach (var item in candidates)
                        if (item.Width <= next.Width && item.Height <= next.Height) return;
                    for (int i = candidates.Count - 1; i >= 0; i--)
                        if (next.Width <= candidates[i].Width && next.Height <= candidates[i].Height)
                            candidates.RemoveAt(i);
                    candidates.Add(next);
                }
                for (int mask = (subset - 1) & subset; mask > 0; mask = (mask - 1) & subset)
                {
                    int other = subset ^ mask;
                    if (mask > other) continue;
                    var left = layouts[mask];
                    var right = layouts[other];
                    for (int i = 0; i < left.Count; i++)
                    for (int j = 0; j < right.Count; j++)
                    {
                        var a = left[i]; var b = right[j];
                        Consider(new Layout(a.Width + b.Width, Math.Max(a.Height, b.Height), mask, i, j));
                        Consider(new Layout(Math.Max(a.Width, b.Width), a.Height + b.Height, mask, i, j, true));
                    }
                }
                // Every subset of a valid slicing layout also has a layout.
                if (candidates.Count == 0) return false;
            }
            int best = -1;
            for (int i = 0; i < layouts[all].Count; i++)
            {
                var item = layouts[all][i];
                int w = Mathf.NextPowerOfTwo(item.Width), h = Mathf.NextPowerOfTwo(item.Height);
                if (w > maximum || h > maximum) continue;
                if (best >= 0 && (w * h > width * height ||
                    w * h == width * height && Math.Max(w,h) >= Math.Max(width,height))) continue;
                best = i; width = w; height = h;
            }
            if (best < 0) return false;
            void Write(int mask, int index, int x, int y)
            {
                var node = layouts[mask][index];
                if (node.LeftMask == 0)
                {
                    output[node.Left] = new RectInt(x,y,node.Width,node.Height);
                    return;
                }
                var first = layouts[node.LeftMask][node.Left];
                Write(node.LeftMask, node.Left, x, y);
                Write(mask ^ node.LeftMask, node.Right, x + (node.Stack ? 0 : first.Width), y + (node.Stack ? first.Height : 0));
            }
            Write(all, best, 0, 0);
            return true;
        }

        internal static int[] Order(IReadOnlyList<Vector2Int> rects)
        {
            var order = new int[rects.Count];
            for (int i = 0; i < order.Length; i++) order[i] = i;
            Array.Sort(order, (a, b) =>
            {
                var p = rects[a]; var q = rects[b];
                int side = Math.Max(q.x,q.y).CompareTo(Math.Max(p.x,p.y));
                if (side != 0) return side;
                int other = Math.Min(q.x,q.y).CompareTo(Math.Min(p.x,p.y));
                return other != 0 ? other : a.CompareTo(b);
            });
            return order;
        }

        // The general free-rectangle list is quadratic for fragmented UVs.
        // A shelf holds a row of disjoint rectangles. The number of shelves
        // is bounded by page height divided by the smallest guarded tile.
        // Prefer the tall orientation to keep row heights nonincreasing in
        // longest-side order. Try the other orientation to reuse a short row.
        private static bool Shelves(IReadOnlyList<Vector2Int> rects, int[] order, int width, int height,
            bool rotate, RectInt[] output)
        {
            var rows = new List<RectInt>();
            int bottom = 0;
            foreach (int index in order)
            {
                var size = rects[index];
                if (rotate && size.x > size.y) size = new Vector2Int(size.y,size.x);
                int row = -1, dx = 0, dy = 0;
                long best = long.MaxValue;
                for (int j = 0; j < rows.Count; j++)
                {
                    var free = rows[j];
                    for (int turn = 0; turn < (rotate && size.x != size.y ? 2 : 1); turn++)
                    {
                        int x = turn == 0 ? size.x : size.y;
                        int y = turn == 0 ? size.y : size.x;
                        if (x > free.width || y > free.height) continue;
                        long score = ((long)(free.height-y) << 32) + free.width-x;
                        if (score >= best) continue;
                        row = j; dx = x; dy = y; best = score;
                    }
                    if (best == 0) break;
                }
                if (row < 0)
                {
                    dx = size.x; dy = size.y;
                    if (rotate && (dx > width || bottom + dy > height)) (dx,dy) = (dy,dx);
                    if (dx > width || bottom + dy > height) return false;
                    row = rows.Count;
                    rows.Add(new RectInt(0,bottom,width,dy));
                    bottom += dy;
                }
                var line = rows[row];
                if (output != null) output[index] = new RectInt(line.x,line.y,dx,dy);
                if (line.width == dx)
                {
                    rows[row] = rows[rows.Count-1];
                    rows.RemoveAt(rows.Count-1);
                }
                else rows[row] = new RectInt(line.x + dx,line.y,line.width - dx,line.height);
            }
            return true;
        }

        internal static bool Place(IReadOnlyList<Vector2Int> rects, int[] order, int width, int height,
            bool rotate, RectInt[] output = null)
        {
            if (width < 1 || height < 1 || rects.Count == 0 || rects.Count != order.Length) return false;
            long budget = (long)width * height;
            foreach (var index in order)
            {
                var r = rects[index];
                if (r.x < 1 || r.y < 1 || (r.x > width || r.y > height) &&
                    (!rotate || r.y > width || r.x > height)) return false;
                if ((budget -= (long)r.x * r.y) < 0) return false;
            }
            if (rects.Count > 1536) return Shelves(rects,order,width,height,rotate,output);
            // Keep a disjoint set of free rectangles. Splitting along the
            // longer remainder avoids locking a narrow strip to a whole row.
            var free = new List<RectInt> { new(0,0,width,height) };
            foreach (int index in order)
            {
                var r = rects[index];
                int choice = -1, dx = 0, dy = 0;
                long best = long.MaxValue;
                for (int j = 0; j < free.Count; j++)
                {
                    var cell = free[j];
                    for (int turn = 0; turn < (rotate && r.x != r.y ? 2 : 1); turn++)
                    {
                        int x = turn == 0 ? r.x : r.y;
                        int y = turn == 0 ? r.y : r.x;
                        int w = cell.width - x, h = cell.height - y;
                        if (w < 0 || h < 0) continue;
                        long score = ((long)Math.Min(w,h) << 32) + Math.Max(w,h);
                        if (score >= best) continue;
                        best = score; choice = j; dx = x; dy = y;
                    }
                }
                if (choice < 0) return Shelves(rects,order,width,height,rotate,output);
                var box = free[choice];
                int last = free.Count - 1;
                free[choice] = free[last]; free.RemoveAt(last);
                if (output != null) output[index] = new RectInt(box.x, box.y, dx, dy);
                int right = box.width - dx, bottom = box.height - dy;
                if (right > 0) free.Add(new RectInt(box.x + dx, box.y, right, right > bottom ? box.height : dy));
                if (bottom > 0) free.Add(new RectInt(box.x, box.y + dy, right > bottom ? dx : box.width, bottom));
            }
            return true;
        }
    }
}
