using System;
using Noname.AvatarTools.Materials;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Tenor
{
    // No shader or UV change is necessary when two independent consumers
    // observe disjoint physical lanes. Copy authored mips verbatim, including
    // their tail blocks. Never convert the source through RGBA floats.
    internal static class NativePlanes
    {
        private const TextureChannels Alpha = TextureChannels.Alpha;
        private const TextureChannels Rgb = TextureChannels.Rgb;
        private const TextureChannels R = TextureChannels.Red;
        private const TextureChannels G = TextureChannels.Green;

        internal static bool Compatible(Texture2D a, Texture2D b) =>
            SamplingPlanner.Compatible(a, b) && a.width == b.width && a.height == b.height &&
            a.mipmapCount == b.mipmapCount && a.isDataSRGB == b.isDataSRGB &&
            a.alphaIsTransparency == b.alphaIsTransparency;

        private static bool Canonical(Texture2D image) =>
            image.graphicsFormat == GraphicsFormatUtility.GetGraphicsFormat(image.format,
                image.isDataSRGB && QualitySettings.activeColorSpace == ColorSpace.Linear);

        internal static bool SameImage(Texture2D a, Texture2D b)
        {
            if (a == b) return true;
            if (!Compatible(a, b) || a.format != b.format || a.graphicsFormat != b.graphicsFormat) return false;
            var left = a.imageContentsHash;
            var right = b.imageContentsHash;
            if (left.isValid && right.isValid && left != right) return false;
            var x = TextureMipChain.Read(a);
            if (x == null) return false;
            var y = TextureMipChain.Read(b);
            return y != null && x.Data.SequenceEqual(y.Data);
        }

        private static string Channels(TextureFormat format) => format switch
        {
            TextureFormat.R8 => "r",
            TextureFormat.RG16 => "rg",
            TextureFormat.RGB24 => "rgb",
            TextureFormat.RGBA32 => "rgba",
            TextureFormat.BGRA32 => "bgra",
            TextureFormat.ARGB32 => "argb",
            _ => null
        };

        private static bool IsColorBlock(TextureFormat f) => f == TextureFormat.DXT5 || f == TextureFormat.DXT1;
        private static bool IsMaskBlock(TextureFormat f) => f == TextureFormat.BC4 || f == TextureFormat.BC5;

        internal static Texture2D Compose(Texture2D a, TextureChannels left, Texture2D b, TextureChannels right)
        {
            if ((left & right) != 0 || left == 0 || right == 0 || !Compatible(a,b) ||
                !Canonical(a) || !Canonical(b)) return null;
            TextureChannels lanes = left | right;
            long budget = TextureSelection.Size(a) + TextureSelection.Size(b);
            if (budget > 128L * 1024 * 1024) return null;
            if ((left & Alpha) != 0 || left == G) return ComposeOrdered(b, right, a, left, lanes, budget);
            return ComposeOrdered(a, left, b, right, lanes, budget);
        }

        private static Texture2D ComposeOrdered(Texture2D a, TextureChannels left, Texture2D b, TextureChannels right,
            TextureChannels lanes, long budget)
        {
            TextureFormat format;
            if (right == Alpha && (left & Rgb) != 0 && IsColorBlock(a.format) && b.format == TextureFormat.DXT5)
                format = TextureFormat.DXT5;
            else if (left == R && right == G && IsMaskBlock(a.format) && b.format == TextureFormat.BC5)
                format = TextureFormat.BC5;
            else if (Channels(a.format) != null && Channels(b.format) != null)
                format = !a.isDataSRGB && lanes == (R | G) ? TextureFormat.RG16 : TextureFormat.RGBA32;
            else return null;
            if (!SystemInfo.SupportsTextureFormat(format)) return null;

            var x = TextureMipChain.Read(a);
            var y = TextureMipChain.Read(b);
            if (x == null || y == null) return null;
            byte[] data;
            if (format == TextureFormat.DXT5 || format == TextureFormat.BC5)
            {
                if (y.Bytes >= budget || y.Bytes % 16 != 0) return null;
                bool wide = a.format == TextureFormat.DXT5 || a.format == TextureFormat.BC5;
                int stride = wide ? 16 : 8;
                if (x.Bytes / stride != y.Bytes / 16) return null;
                data = y.Data.ToArray();
                for (int offset = 0, dest = 0; dest < data.Length; offset += stride, dest += 16)
                {
                    int start = offset + (a.format == TextureFormat.DXT5 ? 8 : 0);
                    var part = x.Data.Slice(start, 8);
                    // BC1 uses a three-color palette for ascending endpoints.
                    // BC3 always interpolates four colors. Only codes 0 and 1
                    // are interchangeable in a three-color block.
                    // https://learn.microsoft.com/en-us/windows/win32/direct3d9/opaque-and-1-bit-alpha-textures
                    if (a.format == TextureFormat.DXT1 &&
                        part[0] + 256 * part[1] <= part[2] + 256 * part[3] &&
                        ((part[4] | part[5] | part[6] | part[7]) & 0xAA) != 0) return null;
                    part.CopyTo(data.AsSpan(dest + (format == TextureFormat.DXT5 ? 8 : 0), 8));
                }
            }
            else
            {
                string first = Channels(a.format), second = Channels(b.format), output = Channels(format);
                int count = x.Bytes / first.Length;
                if (count * second.Length != y.Bytes || count * output.Length >= budget) return null;
                data = new byte[count * output.Length];
                for (int k = 0; k < output.Length; k++)
                {
                    bool useFirst = ((int)left & (1 << k)) != 0;
                    var source = useFirst ? x.Data : y.Data;
                    string swizzle = useFirst ? first : second;
                    int slot = swizzle.IndexOf(output[k]);
                    if (slot < 0)
                    {
                        if (k == 3) for (int i = k; i < data.Length; i += output.Length) data[i] = 255;
                        continue;
                    }
                    for (int i = k; i < data.Length; i += output.Length, slot += swizzle.Length) data[i] = source[slot];
                }
            }
            return Upload(a, "Shared Channels", a.width, a.height, format, a.mipmapCount, a.isDataSRGB,
                data.Length, t => t.LoadRawTextureData(data));
        }

        // The data producer owns the encoding. Every path must preserve the
        // sampler and streaming contract, including generated native assets.
        internal static Texture2D Upload(Texture2D source, string label, int width, int height,
            TextureFormat format, int levels, bool srgb, int size, Action<Texture2D> copy)
        {
            var result = new Texture2D(width, height, format, levels, !srgb);
            try
            {
                if (result.format != format || !Canonical(result) || result.isDataSRGB != srgb ||
                    result.mipmapCount != levels || result.GetRawTextureData<byte>().Length != size) return null;
                result.name = source.name + " (TENOR " + label + ")";
                result.filterMode = source.filterMode;
                result.wrapModeU = source.wrapModeU;
                result.wrapModeV = source.wrapModeV;
                result.wrapModeW = source.wrapModeW;
                result.mipMapBias = source.mipMapBias;
                result.anisoLevel = source.anisoLevel;
                result.alphaIsTransparency = source.alphaIsTransparency;
                if (result.ignoreMipmapLimit != source.ignoreMipmapLimit) result.ignoreMipmapLimit = source.ignoreMipmapLimit;
                copy(result);
                result.Apply(false, false);
                if (!TextureMipChain.EnableStreaming(result, source.streamingMipmapsPriority, source.streamingMipmaps))
                    return null;
                var answer = result;
                result = null;
                return answer;
            }
            finally { if (result != null) Object.DestroyImmediate(result); }
        }
    }
}
