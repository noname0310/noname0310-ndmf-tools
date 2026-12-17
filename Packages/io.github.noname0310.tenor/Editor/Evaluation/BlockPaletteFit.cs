using System;
using UnityEngine;

namespace Noname.AvatarTools.Tenor
{
    // A Crunch payload cannot be sliced like native mip data. Its *decoded*
    // blocks still have BC palettes. Recover candidate endpoints from observed
    // palette entries if the editor encoder damages a retained mip. Only the
    // hardware comparison against the original can accept the result.
    // https://learn.microsoft.com/en-us/windows/win32/direct3d10/d3d10-graphics-programming-guide-resources-block-compression
    internal static class BlockPaletteFit
    {
        // BC decoders differ in their interpolation precision. Try both
        // ordinary fractions and fixed-point weights, independent of vendor.
        // https://fgiesen.wordpress.com/2021/10/04/gpu-bcn-decoding/
        internal enum Weights { Fractional, FixedPoint }

        internal static bool TryRefit(Texture2D image, int mip, ReadOnlySpan<uint> pixels,
            AlphaThresholds cuts, Weights weights = Weights.Fractional)
        {
            if (!BitConverter.IsLittleEndian || (uint)mip >= (uint)image.mipmapCount || !image.isReadable)
                return false;
            bool bc3 = image.format == TextureFormat.DXT5;
            if (!bc3 && image.format != TextureFormat.DXT1) return false;
            int w = Math.Max(1, image.width >> mip), h = Math.Max(1, image.height >> mip);
            // Bound the fallback on the editor thread. Larger failures keep
            // their source instead of attempting an expensive second encode.
            if (pixels.Length != w*h || pixels.Length > 256*256) return false;
            var words = image.GetPixelData<uint>(mip);
            if (words.Length != ((w+3)/4)*((h+3)/4)*(bc3 ? 4 : 2)) return false;
            Span<uint> block = stackalloc uint[16];
            int dst = 0;
            for (int top = 0; top < h; top += 4)
            for (int left = 0; left < w; left += 4)
            {
                for (int p = 0; p < 16; p++)
                    block[p] = pixels[Math.Min(h-1, top+(p>>2))*w + Math.Min(w-1, left+(p&3))];
                if (bc3)
                {
                    ulong alpha = Alpha(block, cuts, weights);
                    words[dst++] = (uint)alpha;
                    words[dst++] = (uint)(alpha >> 32);
                }
                ulong rgb = Color(block, bc3, weights);
                words[dst++] = (uint)rgb;
                words[dst++] = (uint)(rgb >> 32);
            }
            image.Apply(false, false);
            return true;
        }

        // For extrema occupying entries a,b of a linear palette, extrapolate
        // back to both endpoints. Missing colors are common on small mips.
        private static int Endpoint(int lo, int hi, int a, int b, int position)
        {
            int n = (b-a)*lo + (position-a)*(hi-lo);
            return Math.Min(255, Math.Max(0, (n+(b-a)/2)/(b-a)));
        }

        // A second estimate puts thirds and fifths on a 1/16 grid
        // and sevenths on a 1/64 grid. Both models are only search hints.
        private static int Interpolate(int x, int y, int t, int steps, Weights weights)
        {
            if (weights == Weights.FixedPoint)
            {
                int units = steps == 7 ? 64 : 16;
                t = (t*units + steps/2)/steps;
                steps = units;
            }
            return ((steps-t)*x + t*y + steps/2)/steps;
        }

        private static ulong Alpha(ReadOnlySpan<uint> pixels, AlphaThresholds cuts, Weights weights)
        {
            ulong best = 0;
            int bestScore = int.MaxValue;
            for (int steps = 7; steps >= 5; steps -= 2)
            {
                int low = 255, high = 0;
                for (int p = 0; p < 16; p++)
                {
                    int v = (int)(pixels[p] >> 24);
                    if (steps == 5 && (v == 0 || v == 255)) continue;
                    low = Math.Min(v, low);
                    high = Math.Max(v, high);
                }
                if (low > high) continue;
                if (high == low && steps == 7) return (uint)low;
                for (int a = 0; a < steps; a++)
                for (int b = steps; b > a; b--)
                {
                    int x = Endpoint(low,high,a,b,0), y = Endpoint(low,high,a,b,steps);
                    if (steps == 7 && x == y) continue;
                    ulong bits = (uint)(steps == 7 ? y | (x << 8) : x | (y << 8));
                    int score = 0;
                    for (int p = 0; p < 16 && score < bestScore; p++)
                    {
                        int v = (int)(pixels[p] >> 24);
                        int index, decoded;
                        if (steps == 5 && (v == 0 || v == 255))
                        {
                            index = v == 0 ? 6 : 7;
                            decoded = v;
                        }
                        else
                        {
                            int t = x == y ? 0 : Math.Max(0, Math.Min(steps, ((v-x)*steps+(y-x)/2)/(y-x)));
                            decoded = Interpolate(x,y,t,steps,weights);
                            index = steps == 7 ? t == 0 ? 1 : t == 7 ? 0 : 8-t :
                                t == 0 ? 0 : t == 5 ? 1 : t+1;
                        }
                        int delta = v-decoded;
                        score += delta*delta;
                        if (delta != 0)
                        {
                            // A crossing is one error even when the same
                            // threshold occurs in more than one lane.
                            for (int k = 0; k < 4; k++)
                            {
                                float cut = cuts.Values[k]*255;
                                if ((v >= cut) == (decoded >= cut)) continue;
                                score += 1024;
                                break;
                            }
                        }
                        bits |= (ulong)index << (16 + p*3);
                    }
                    if (score >= bestScore) continue;
                    if (score == 0) return bits;
                    bestScore = score;
                    best = bits;
                }
            }
            return best;
        }

        private static int Lane(uint color, int shift) => (byte)(color >> shift);

        private static uint Pack(uint low, uint high, int a, int b, int position)
        {
            int r = Endpoint(Lane(low,0),Lane(high,0),a,b,position);
            int g = Endpoint(Lane(low,8),Lane(high,8),a,b,position);
            int blue = Endpoint(Lane(low,16),Lane(high,16),a,b,position);
            return (uint)(((r*31+127)/255 << 11) | ((g*63+127)/255 << 5) | ((blue*31+127)/255));
        }

        private static int Expand(uint value, int shift)
        {
            int x = shift == 0 ? (int)(value >> 11) : shift == 8 ? (int)(value >> 5) & 63 : (int)value & 31;
            return shift == 8 ? (x<<2) | (x>>4) : (x<<3) | (x>>2);
        }

        private static ulong Color(ReadOnlySpan<uint> pixels, bool bc3, Weights weights)
        {
            uint low = 0, high = 0;
            int span = -1;
            bool transparent = false;
            for (int shift = 0; shift <= 16; shift += 8)
            {
                int min = 256, max = -1;
                uint start = 0, end = 0;
                foreach (uint color in pixels)
                {
                    if (!bc3 && color >> 24 == 0) { transparent = true; continue; }
                    int v = Lane(color,shift);
                    if (v < min) { min = v; start = color; }
                    if (v > max) { max = v; end = color; }
                }
                if (max-min <= span) continue;
                span = max-min;
                low = start;
                high = end;
            }
            if (span < 0) return 0xffffffff00000000UL;
            ulong best = 0;
            int bestScore = int.MaxValue;
            Span<int> values = stackalloc int[12];
            for (int steps = transparent ? 2 : 3; steps >= (bc3 ? 3 : 2); steps--)
            for (int a = 0; a < steps; a++)
            for (int b = steps; b > a; b--)
            {
                // Extrapolate missing endpoints also from rounded positions
                // in the four-color palette. BC1's three-color midpoint is exact.
                bool rounded = steps == 3 && weights == Weights.FixedPoint;
                int v0 = rounded ? (a*16+1)/3 : a;
                int v1 = rounded ? (b*16+1)/3 : b;
                uint x = Pack(low,high,v0,v1,0), y = Pack(low,high,v0,v1,rounded ? 16 : steps);
                if (steps == 3 && !bc3 && x == y) continue;
                if (steps == 3 ? x < y : x > y) (x,y) = (y,x);
                for (int k = 0; k < 3; k++)
                {
                    int m = Expand(x,k*8), n = Expand(y,k*8);
                    values[k] = m;
                    values[3+k] = n;
                    // Green has six endpoint bits. Its interpolation can
                    // round differently from the two five-bit channels.
                    var model = k == 1 ? weights : Weights.Fractional;
                    values[6+k] = Interpolate(m,n,1,steps,model);
                    values[9+k] = Interpolate(m,n,2,steps,model);
                }
                ulong result = x | (y << 16);
                int score = 0;
                for (int p = 0; p < 16 && score < bestScore; p++)
                {
                    uint v = pixels[p];
                    int index = 3;
                    if (bc3 || v >> 24 != 0)
                    {
                        int smallest = int.MaxValue;
                        for (int j = 0; j <= steps; j++)
                        {
                            int cost = 0;
                            for (int k = 0; k < 3; k++)
                            {
                                int u = Lane(v,k*8), t = values[j*3+k];
                                // Favor the original side of the mask midpoint.
                                cost += (u-t)*(u-t) + ((u^t) & 128);
                            }
                            if (cost < smallest) { index = j; smallest = cost; }
                        }
                        score += smallest;
                    }
                    result |= (ulong)index << (32+p*2);
                }
                if (score >= bestScore) continue;
                if (score == 0) return result;
                bestScore = score;
                best = result;
            }
            return best;
        }
    }
}
