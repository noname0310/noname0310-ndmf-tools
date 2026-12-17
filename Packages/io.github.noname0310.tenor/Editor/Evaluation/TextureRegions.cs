using System;
using System.Collections.Generic;
using UnityEngine;

namespace Noname.AvatarTools.Tenor
{
    // A quality measurement can use a known UV domain. This is not proof
    // that a shader is allowed to discard or relocate any other texels.
    // One entry addresses an 8x8 workgroup at a particular input mip.
    internal sealed class TextureRegions
    {
        internal sealed class Tiles
        {
            internal readonly int Width, Height, Pixels;
            internal readonly uint[] Groups;
            internal Tiles(int w, int h, int pixels, uint[] groups)
            {
                Width = w;
                Height = h;
                Pixels = pixels;
                Groups = groups;
            }
        }

        private readonly Texture2D image;
        private const int MaxRanges = 1024*1024;
        private readonly List<Rect> boxes = new();
        private readonly HashSet<(Vector2[],int[],Vector2,Vector2)> surfaces = new();
        private readonly Dictionary<int,Tiles> levels = new();
        private bool unrestricted;

        internal TextureRegions(Texture2D texture) => image = texture;

        internal void Add(Rect uv, Vector2 scale, Vector2 offset)
        {
            if (levels.Count != 0) throw new InvalidOperationException("Cannot add UVs after measuring a texture.");
            if (unrestricted) return;
            Vector2 a = Vector2.Scale(uv.min,scale) + offset;
            Vector2 b = Vector2.Scale(uv.max,scale) + offset;
            if (!(a.sqrMagnitude < 1e8f && b.sqrMagnitude < 1e8f))
            {
                unrestricted = true;
                return;
            }
            var lo = Vector2.Min(a,b);
            var hi = Vector2.Max(a,b);
            if (lo.x <= 0 && lo.y <= 0 && hi.x >= 1 && hi.y >= 1) unrestricted = true;
            else boxes.Add(Rect.MinMaxRect(lo.x,lo.y,hi.x,hi.y));
        }

        // Retain a conservative cover of surviving triangles for quality
        // measurements. A long diagonal island can have a bounding box the
        // size of the whole texture even after most of it was removed.
        internal void Add(Vector2[] uvs, int[] indices, Vector2 scale, Vector2 offset)
        {
            if (levels.Count != 0) throw new InvalidOperationException("Cannot add UVs after measuring a texture.");
            if (unrestricted || !surfaces.Add((uvs,indices,scale,offset))) return;
            int width = image.width, height = image.height;
            Vector2 Transform(int i) => Vector2.Scale(uvs[indices[i]],scale) + offset;
            for (int i=0; i<indices.Length; i+=3)
            {
                Vector2 a = Transform(i), b = Transform(i+1), c = Transform(i+2);
                // Many overlapping high-frequency triangles can fill the
                // work budget. Measure the entire texture in that case.
                if (!(a.sqrMagnitude < 1e8f && b.sqrMagnitude < 1e8f && c.sqrMagnitude < 1e8f) ||
                    boxes.Count >= MaxRanges)
                {
                    unrestricted = true;
                    boxes.Clear();
                    return;
                }
                if (a.y > b.y) (a,b) = (b,a);
                if (b.y > c.y) (b,c) = (c,b);
                if (a.y > b.y) (a,b) = (b,a);
                float left = Math.Min(a.x,Math.Min(b.x,c.x)), right = Math.Max(a.x,Math.Max(b.x,c.x));
                if ((c.y-a.y)*height <= 16 || (right-left)*width <= 16)
                {
                    boxes.Add(Rect.MinMaxRect(left,a.y,right,c.y));
                    continue;
                }
                float split = a.x+(c.x-a.x)*((b.y-a.y)/(c.y-a.y));
                float lo = Math.Min(b.x,split), hi = Math.Max(b.x,split);
                Cover(a,lo,hi,b.y,height);
                Cover(c,lo,hi,b.y,height);
            }
        }

        // The two edges are linear between consecutive vertices in Y.
        // A strip is bounded by their endpoints. Keep ranges in unwrapped
        // coordinates until the filter footprint for each mip is known.
        private void Cover(Vector2 tip, float left, float right, float y, int height)
        {
            float dy = y-tip.y;
            if (dy == 0) return;
            int count = Math.Clamp(Mathf.CeilToInt(Math.Abs(dy)*height/8),1,64);
            float x0 = tip.x, x1 = tip.x, y0 = tip.y;
            for (int i=1; i<=count; i++)
            {
                float t = (float)i/count;
                float x2 = tip.x+(left-tip.x)*t, x3 = tip.x+(right-tip.x)*t;
                float y1 = tip.y + dy*t;
                boxes.Add(Rect.MinMaxRect(Math.Min(x0,x2),Math.Min(y0,y1),Math.Max(x1,x3),Math.Max(y0,y1)));
                x0=x2; x1=x3; y0=y1;
            }
        }

        // Return up to two half-open spans. Include neighbors across a
        // repeat seam. Mirror folds are bounded by the whole affected axis.
        private static (int start, int end, int head) Span(float lo, float hi, int side,
            TextureWrapMode wrap, int guard)
        {
            int a = Mathf.FloorToInt(lo * side) - guard;
            int b = Mathf.CeilToInt(hi * side) + guard;
            if (wrap == TextureWrapMode.Clamp)
                return (Math.Clamp(a,0,side-1), Math.Clamp(b,1,side), 0);
            if (a >= 0 && b <= side) return (a,b,0);
            int length = b - a;
            if (wrap != TextureWrapMode.Repeat || length >= side) return (0,side,0);
            int start = (a%side+side)%side;
            return (start,Math.Min(start+length,side),Math.Max(0,start+length-side));
        }

        internal Tiles At(int mip)
        {
            if (levels.TryGetValue(mip,out var result)) return result;
            return levels[mip] = Measure(mip);
        }

        private Tiles Measure(int mip)
        {
            if (unrestricted || boxes.Count == 0) return null;
            int w = Math.Max(1,image.width >> mip), h = Math.Max(1,image.height >> mip);
            int columns = (w+7)/8, rows = (h+7)/8;
            if (columns*rows > 1024*1024 || columns*rows <= 1) return null;
            int guard = Math.Max(1, image.anisoLevel);
            int pitch = columns+1;
            var delta = new int[pitch*(rows+1)];
            // Range updates avoid revisiting every texel of overlapping
            // charts. Deduplicate both mirrored geometry and shared inputs.
            void Mark(int x,int u,int y,int v)
            {
                if (u <= x || v <= y) return;
                int left = x/8, right = (u+7)/8, bottom = y/8*pitch, top = (v+7)/8*pitch;
                delta[bottom+left]++;
                delta[bottom+right]--;
                delta[top+left]--;
                delta[top+right]++;
            }
            var wrapU = image.wrapModeU;
            var wrapV = image.wrapModeV;
            foreach (var rect in boxes)
            {
                var x = Span(rect.xMin,rect.xMax,w,wrapU,guard);
                var y = Span(rect.yMin,rect.yMax,h,wrapV,guard);
                Mark(x.start,x.end,y.start,y.end);
                Mark(0,x.head,y.start,y.end);
                Mark(x.start,x.end,0,y.head);
                Mark(0,x.head,0,y.head);
            }
            int pixels = 0;
            var active = new List<uint>();
            for (int y = 0; y < rows; y++)
            {
                int line = 0;
                for (int x = 0; x < columns; x++)
                {
                    int at = y*pitch+x;
                    if (y > 0) delta[at] += delta[at-pitch];
                    line += delta[at];
                    if (line == 0) continue;
                    active.Add((uint)((y << 16) | x));
                    pixels += Math.Min(8,w-8*x)*Math.Min(8,h-8*y);
                }
            }
            if (active.Count == 0 || active.Count == rows*columns) return null;
            return new Tiles(w,h,pixels,active.ToArray());
        }
    }
}
