using System;
using System.Collections.Generic;
using Noname.AvatarTools.Materials;
using UnityEngine;

namespace Noname.AvatarTools.Tenor
{
    // Pack independent scalar fields in the lanes of one native texture.
    // Equality is checked over the entire chain, including authored mips.
    internal sealed class ChannelLayout : SamplingPlan
    {
        private readonly struct Lane
        {
            internal readonly TextureMipChain Chain;
            internal readonly int Stride, Offset;
            internal readonly bool Constant;
            private readonly uint hash;

            internal Lane(TextureMipChain chain, int stride, int offset)
            {
                Chain = chain;
                Stride = stride;
                Offset = offset;
                ReadOnlySpan<byte> data = chain.Data;
                byte first = data[offset];
                bool same = true;
                uint value = 2166136261;
                for (int i = offset; i < data.Length; i += stride)
                {
                    byte x = data[i];
                    if (x != first) same = false;
                    value = unchecked((value ^ x) * 16777619);
                }
                Constant = same;
                hash = value;
            }

            internal bool Same(Lane other)
            {
                if (hash != other.hash || Constant != other.Constant) return false;
                var left = Chain.Data;
                var right = other.Chain.Data;
                if (left.Length / Stride != right.Length / other.Stride) return false;
                for (int x = Offset, y = other.Offset; x < left.Length; x += Stride, y += other.Stride)
                    if (left[x] != right[y]) return false;
                return true;
            }

            internal void Write(byte[] pixels, int step, int offset)
            {
                var source = Chain.Data;
                for (int i = offset, j = Offset; i < pixels.Length; i += step, j += Stride)
                    pixels[i] = source[Constant ? Offset : j];
            }
        }

        private readonly Lane[] lanes;
        private readonly string[] decode;
        private readonly byte[] fill;
        private readonly int width, height, stride, levels;
        private readonly TextureFormat format;

        private ChannelLayout(Texture2D first, Lane[] lanes, string[] decode, int width, int height,
            int levels, int step, TextureFormat format, long bytes, byte[] fill) :
            base(first, "Channels", new EncodingCost(bytes, 0, 1))
        {
            this.lanes = lanes;
            this.fill = fill;
            this.decode = decode;
            this.width = width;
            this.height = height;
            this.levels = levels;
            stride = step;
            this.format = format;
        }

        private static string Layout(TextureFormat format) => format switch
        {
            TextureFormat.R8 => "r",
            TextureFormat.RG16 => "rg",
            TextureFormat.RGB24 => "rgb",
            TextureFormat.RGBA32 => "rgba",
            TextureFormat.BGRA32 => "bgra",
            TextureFormat.ARGB32 => "argb",
            _ => null
        };

        internal static ChannelLayout Plan(IReadOnlyList<Texture2D> images)
        {
            var first = images[0];
            long total = 0;
            foreach (var image in images)
            {
                if (image.width != first.width || image.height != first.height || image.mipmapCount != first.mipmapCount ||
                    image.isDataSRGB != first.isDataSRGB || Layout(image.format) == null) return null;
                total += TextureSelection.Size(image);
            }
            if (total > 128L * 1024 * 1024) return null;
            var rows = new string[images.Count][];
            var decode = new string[images.Count];
            var lanes = new Lane[4];
            int count = 0;
            bool constant = true;
            for (int i = 0; i < images.Count; i++)
            {
                var t = images[i];
                var chain = TextureMipChain.Read(t);
                if (chain == null) return null;
                string layout = Layout(t.format);
                var components = new string[] {"0.0", "0.0", "0.0", "1.0"};
                for (int p = 0; p < layout.Length; p++)
                {
                    var lane = new Lane(chain, layout.Length, p);
                    int channel = "rgba".IndexOf(layout[p]);
                    if (lane.Constant && (chain.Data[p] == 0 || chain.Data[p] == 255))
                    {
                        components[channel] = chain.Data[p] == 0 ? "0.0" : "1.0";
                        continue;
                    }
                    constant &= lane.Constant;
                    // sRGB decode applies to RGB but never alpha.
                    int lower = first.isDataSRGB && channel == 3 ? 3 : 0;
                    int upper = first.isDataSRGB && channel != 3 ? 3 : 4;
                    int chosen = lower;
                    for (; chosen < upper; chosen++)
                    {
                        if (lanes[chosen].Chain == null)
                        {
                            lanes[chosen] = lane;
                            count = Math.Max(count, chosen + 1);
                            break;
                        }
                        if (lanes[chosen].Same(lane)) break;
                    }
                    if (chosen == upper) return null;
                    components[channel] = "v." + "rgba"[chosen];
                }
                rows[i] = components;
            }
            var format = first.isDataSRGB || count > 2 ? TextureFormat.RGBA32 :
                count == 2 ? TextureFormat.RG16 : TextureFormat.R8;
            if (!SystemInfo.SupportsTextureFormat(format)) return null;
            int stride = Layout(format).Length;
            // Some passes use just alpha from this texture and share its
            // sampler with another property. Literal folding could eliminate
            // the corresponding texture, orphaning that sampler in Unity.
            // Use spare native lanes for endpoints without widening the image.
            var fill = new byte[stride];
            string Endpoint(string word, byte value)
            {
                int spare = -1;
                if (word == "1.0" && stride == 4 && lanes[3].Chain == null) spare = 3;
                else
                    for (int i = 0; i < stride; i++)
                        if (lanes[i].Chain == null && fill[i] == 0) { spare = i; break; }
                if (spare < 0) return word;
                fill[spare] = value;
                return "v." + "rgba"[spare];
            }
            // Allocate white first so the zero-filled lane can never be
            // reused for white. Both endpoints survive sRGB conversion.
            bool one = false, zero = false;
            foreach (var row in rows)
                foreach (var field in row)
                {
                    if (field == "1.0") one = true;
                    if (field == "0.0") zero = true;
                }
            string high = one ? Endpoint("1.0", 255) : null;
            string low = zero ? Endpoint("0.0", 0) : null;
            for (int i = 0; i < rows.Length; i++)
            {
                var fields = rows[i];
                for (int j = 0; j < fields.Length; j++)
                {
                    if (fields[j] == "0.0") fields[j] = low;
                    else if (fields[j] == "1.0") fields[j] = high;
                }
                decode[i] = "float4(" + string.Join(",", fields) + ")";
            }
            int w = first.width, h = first.height, levels = first.mipmapCount;
            if (constant)
            {
                levels = Math.Min(2, levels);
                w = h = levels;
            }
            long bytes = 0;
            for (int i = 0; i < levels; i++) bytes += (long)Math.Max(1,w >> i) * Math.Max(1,h >> i) * stride;
            if (bytes >= total) return null;
            return new ChannelLayout(first, lanes, decode, w, h, levels, stride, format, bytes, fill);
        }

        public override Texture2D CreateImage()
        {
            var raw = new byte[checked((int)Cost.Bytes)];
            for (int i = 0; i < stride; i++)
            {
                if (lanes[i].Chain != null) lanes[i].Write(raw, stride, i);
                else if (fill[i] != 0)
                    for (int p = i; p < raw.Length; p += stride) raw[p] = fill[i];
            }
            return Upload(width, height, format, levels, Prototype.isDataSRGB, raw);
        }

        public override string EmitMethods(MaterialSampleSymbols names) =>
            NativeReads(names, "return " + Choose(names.ImageIndex, decode) + ";");
    }
}
