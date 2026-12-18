using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.Materials
{
    // Only a raw full-resolution chain is acceptable here. Re-encoding a
    // compressed image, generating mips or reading back a converted format
    // can change filtered and explicit-LOD samples.
    internal static class TexturePayload
    {
        private const int MaximumBytes = 128 * 1024 * 1024;

        internal static bool Supported(Texture2D texture, bool readStreaming = false)
        {
            if (texture == null || texture.GetType() != typeof(Texture2D) ||
                texture.width <= 0 || texture.height <= 0 || texture.mipmapCount < 1 ||
                texture.streamingMipmaps && (!readStreaming || texture.loadedMipmapLevel != 0) || texture.vtOnly || texture.activeMipmapLimit != 0 ||
                !string.IsNullOrEmpty(texture.mipmapLimitGroup) || texture.dimension != TextureDimension.Tex2D ||
                texture.graphicsFormat == GraphicsFormat.None || !ConsistentColorSpace(texture) ||
                texture.format == TextureFormat.DXT1Crunched || texture.format == TextureFormat.DXT5Crunched ||
                texture.format == TextureFormat.ETC_RGB4Crunched || texture.format == TextureFormat.ETC2_RGBA8Crunched) return false;
            return Bytes(texture) > 0;
        }

        // Gamma projects bind sRGB-encoded data as UNorm. Keep both the
        // serialized color-space flag and the actual sample interpretation.
        // https://docs.unity3d.com/2022.3/Documentation/ScriptReference/Texture-isDataSRGB.html
        private static bool ConsistentColorSpace(Texture2D texture) =>
            GraphicsFormatUtility.IsSRGBFormat(texture.graphicsFormat) ==
            (texture.isDataSRGB && QualitySettings.activeColorSpace == ColorSpace.Linear);

        // Unity's legacy TextureFormat can alias a different numeric encoding.
        // Only copy channels or blocks with the precise layout expected by
        // the new Texture2D constructor. Exact sharing uses SameStorage.
        internal static bool CanonicalFormat(Texture2D source) =>
            source.graphicsFormat == GraphicsFormatUtility.GetGraphicsFormat(source.format,
                source.isDataSRGB && QualitySettings.activeColorSpace == ColorSpace.Linear);

        internal static bool SameStorage(Texture2D a, Texture2D b) =>
            a.width == b.width && a.height == b.height && a.mipmapCount == b.mipmapCount &&
            a.format == b.format && a.graphicsFormat == b.graphicsFormat && a.isDataSRGB == b.isDataSRGB &&
            a.alphaIsTransparency == b.alphaIsTransparency && a.isReadable == b.isReadable &&
            a.ignoreMipmapLimit == b.ignoreMipmapLimit && SameSampling(a, b);

        internal static bool SameSampling(Texture a, Texture b) =>
            a.filterMode == b.filterMode && a.anisoLevel == b.anisoLevel &&
            BitConverter.SingleToInt32Bits(a.mipMapBias) == BitConverter.SingleToInt32Bits(b.mipMapBias) &&
            a.wrapModeU == b.wrapModeU && a.wrapModeV == b.wrapModeV && a.wrapModeW == b.wrapModeW;

        internal static void CopySampling(Texture a, Texture b)
        {
            b.filterMode = a.filterMode; b.anisoLevel = a.anisoLevel; b.mipMapBias = a.mipMapBias;
            b.wrapModeU = a.wrapModeU; b.wrapModeV = a.wrapModeV; b.wrapModeW = a.wrapModeW;
        }

        internal static int MipBytes(Texture2D source, int mip) => checked((int)GraphicsFormatUtility.ComputeMipmapSize(
            Math.Max(1, source.width >> mip), Math.Max(1, source.height >> mip), source.graphicsFormat));

        internal static int Bytes(Texture2D texture)
        {
            long bytes = 0;
            for (int i = 0; i < texture.mipmapCount; i++)
            {
                bytes += MipBytes(texture, i);
                if (bytes > MaximumBytes) return 0;
            }
            return (int)bytes;
        }

        // https://docs.unity3d.com/2022.3/Documentation/ScriptReference/Texture2D.GetRawTextureData.html
        // https://docs.unity3d.com/2022.3/Documentation/ScriptReference/Rendering.AsyncGPUReadback.Request.html
        internal static byte[] Read(Texture2D source, bool readStreaming = false)
        {
            if (!Supported(source, readStreaming)) return null;
            int bytes = Bytes(source);
            if (source.isReadable)
            {
                var data = source.GetRawTextureData<byte>();
                return data.Length == bytes ? data.ToArray() : null;
            }
            if (!SystemInfo.supportsAsyncGPUReadback || SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null ||
                !SystemInfo.IsFormatSupported(source.graphicsFormat, FormatUsage.ReadPixels)) return null;
            // Do not specify a destination format. Compressed formats are
            // accepted only if the driver exposes the native block layout.
            var result = new byte[bytes];
            int offset = 0;
            for (int mip = 0; mip < source.mipmapCount; mip++)
            {
                var request = AsyncGPUReadback.Request(source, mip);
                request.WaitForCompletion();
                int size = MipBytes(source, mip);
                if (request.hasError || request.layerCount != 1 || request.layerDataSize != size) return null;
                var raw = request.GetData<byte>();
                if (raw.Length != size) return null;
                Unity.Collections.NativeArray<byte>.Copy(raw, 0, result, offset, size);
                offset += size;
            }
            return result;
        }

        internal static bool Equal(Texture2D a, Texture2D b, bool shareStreaming = false)
        {
            if (a == b) return true;
            if (!Supported(a, shareStreaming) || !Supported(b, shareStreaming) || !SameStorage(a, b) ||
                a.streamingMipmaps != b.streamingMipmaps ||
                a.streamingMipmaps && a.streamingMipmapsPriority != b.streamingMipmapsPriority) return false;
            // The serialized-block fallback also covers imported, non-readable BC textures.
            var left = TextureMipChain.ReadAllLevels(a);
            if (left == null) return false;
            var right = TextureMipChain.ReadAllLevels(b);
            return right != null && left.AsSpan().SequenceEqual(right);
        }

        internal static bool CanCompact(Texture2D source) => !source.isDataSRGB && !source.alphaIsTransparency &&
            (source.format == TextureFormat.RGBA32 || source.format == TextureFormat.RG16 ||
             source.format == TextureFormat.RGB24 || source.format == TextureFormat.BC5);

        // Both encodings use two RGB565 endpoints and a 2-bit color index.
        // BC1 can also use a different, three-color palette. A whole BC3
        // chain is convertible only when the omitted alpha always decodes
        // to 1 and every used color index decodes the same way in BC1.
        // https://learn.microsoft.com/en-us/windows/win32/direct3d10/d3d10-graphics-programming-guide-resources-block-compression
        // https://learn.microsoft.com/en-us/windows/win32/direct3d9/opaque-and-1-bit-alpha-textures
        private static bool Opaque(ulong block)
        {
            byte a = (byte)block, b = (byte)(block >> 8);
            ulong codes = block >> 16;
            const ulong all = (1UL << 48) - 1;
            if (codes == 0) return a == 255;
            if (codes == all) return a <= b;
            if (a > b) return false; // Only endpoint 0 could be 255, handled above.
            for (int i = 0; i < 16; i++, codes >>= 3)
            {
                int code = (int)(codes & 7);
                if (code == 7) continue;
                if (code == 6 || b != 255 || code != 1 && a != 255) return false;
            }
            return true;
        }

        internal static Texture2D CompactOpaqueBlocks(Texture2D source, bool preserveAlpha = true)
        {
            if (source == null || source.format != TextureFormat.DXT5) return null;
            return CompactColorBlocks(source, TextureMipChain.ReadAllLevels(source), preserveAlpha);
        }

        internal static Texture2D CompactColorBlocks(Texture2D source, byte[] data, bool preserveAlpha, int firstLevel = 0)
        {
            if (!BitConverter.IsLittleEndian || !Supported(source, readStreaming: true) || source.format != TextureFormat.DXT5 ||
                !CanonicalFormat(source) || !SystemInfo.SupportsTextureFormat(TextureFormat.DXT1) ||
                (uint)firstLevel >= source.mipmapCount || data == null || data.Length % 16 != 0) return null;
            var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(data.AsSpan());
            for (int i = 0; i < words.Length; i += 2)
            {
                ulong color = words[i + 1];
                if (preserveAlpha && !Opaque(words[i])) return null;
                ushort a = (ushort)color, b = (ushort)(color >> 16);
                if (a <= b && (color & 0xAAAAAAAA00000000UL) != 0)
                {
                    // BC3 always uses four colors. Put unequal endpoints in
                    // BC1 four-color order. Exchanging endpoints also swaps
                    // the two interpolants (0 <-> 1 and 2 <-> 3). Equal
                    // endpoints have just one color, even for index three.
                    // https://learn.microsoft.com/windows/win32/direct3d9/opaque-and-1-bit-alpha-textures
                    color = a == b ? (uint)color :
                        ((color ^ 0x5555555500000000UL) & 0xffffffff00000000UL) | ((ulong)a << 16) | b;
                }
                words[i / 2] = color;
            }
            Array.Resize(ref data, data.Length / 2);
            return Create(source, TextureFormat.DXT1, data, false, firstLevel);
        }

        // Keep a prefix of the original channels, without conversion or
        // re-encoding. BC5_UNORM consists of two BC4_UNORM blocks, red first.
        internal static Texture2D Compact(Texture2D source, int width, bool normalized)
        {
            if (!Supported(source, readStreaming: true)) return null;
            bool block = source.format == TextureFormat.BC5;
            int stride = block ? 16 : source.format == TextureFormat.RGBA32 ? 4 : source.format == TextureFormat.RGB24 ? 3 : 2;
            bool narrow = CanCompact(source) && (width == 1 || !block && width == 2 && stride > 2);
            bool constant = normalized && source.mipmapCount == 1 && source.filterMode == FilterMode.Point &&
                (source.format == TextureFormat.RGBA32 || source.format == TextureFormat.RG16 || source.format == TextureFormat.R8) &&
                (source.width != 1 || source.height != 1);
            if ((!narrow && !constant) || !CanonicalFormat(source)) return null;
            var format = !narrow ? source.format : block ? TextureFormat.BC4 : width == 1 ? TextureFormat.R8 : TextureFormat.RG16;
            if (!SystemInfo.SupportsTextureFormat(format)) return null;
            var data = TextureMipChain.ReadAllLevels(source);
            if (data == null) return null;
            if (narrow)
            {
                if (data.Length % stride != 0) return null;
                int size = data.Length / stride * (block ? 8 : width);
                if (block)
                {
                    var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(data.AsSpan());
                    for (int i = 0; i < words.Length; i += 2) words[i / 2] = words[i];
                }
                else if (width == 1)
                    for (int i = 0; i < size; i++) data[i] = data[i * stride];
                else for (int i = 0, j = 0; i < size; i += 2, j += stride)
                {
                    data[i] = data[j]; data[i + 1] = data[j + 1];
                }
                Array.Resize(ref data, size);
            }
            if (constant)
            {
                int size = format == TextureFormat.R8 ? 1 : format == TextureFormat.RG16 ? 2 : 4;
                constant = data.AsSpan(size).SequenceEqual(data.AsSpan(0, data.Length - size));
                if (constant) Array.Resize(ref data, size);
            }
            return narrow || constant ? Create(source, format, data, constant) : null;
        }

        private static Texture2D Create(Texture2D source, TextureFormat format, byte[] data, bool constant, int firstLevel = 0)
        {
            Texture2D result = null;
            try
            {
                int width = constant ? 1 : Math.Max(1, source.width >> firstLevel);
                int height = constant ? 1 : Math.Max(1, source.height >> firstLevel);
                int levels = source.mipmapCount - firstLevel;
                result = new Texture2D(width, height, format, levels, !source.isDataSRGB) { name = source.name + " (ALTO)" };
                CopySampling(source, result);
                result.alphaIsTransparency = source.alphaIsTransparency;
                if (result.ignoreMipmapLimit != source.ignoreMipmapLimit) result.ignoreMipmapLimit = source.ignoreMipmapLimit;
                if (result.format != format || !ConsistentColorSpace(result) || !CanonicalFormat(result) ||
                    result.isDataSRGB != source.isDataSRGB || result.mipmapCount != levels ||
                    !SameSampling(source, result) || result.ignoreMipmapLimit != source.ignoreMipmapLimit ||
                    result.activeMipmapLimit != 0 || data.Length != Bytes(result)) return null;
                result.LoadRawTextureData(data);
                result.Apply(false, !source.isReadable);
                if (source.streamingMipmaps && (!TextureMipChain.EnableStreaming(result, source.streamingMipmapsPriority) ||
                    !result.streamingMipmaps || result.streamingMipmapsPriority != source.streamingMipmapsPriority)) return null;
                var complete = result; result = null; return complete;
            }
            finally { if (result != null) UnityEngine.Object.DestroyImmediate(result); }
        }
    }
}
