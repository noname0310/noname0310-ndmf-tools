using System;
using Noname.AvatarTools.Analysis;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Materials
{
    /// <summary>
    /// Encodes an authored, complete RGBA32 mip chain into native GPU blocks.
    /// Each invocation returns an independent, readable texture. The caller
    /// owns its sampling state, streaming policy and lifetime.
    /// </summary>
    public static class TextureBlockEncoder
    {
        private const string Kind = AnalysisCacheContracts.EncodedTexture;

        private static int Count(int w, int h)
        {
            if (w <= 0 || h <= 0 || w > 16384 || h > 16384)
                throw new ArgumentOutOfRangeException(nameof(w), "Invalid texture dimensions.");
            int result = 0;
            while (true)
            {
                result += w * h;
                if (w == 1 && h == 1) return result;
                w = Math.Max(1,w >> 1);
                h = Math.Max(1,h >> 1);
            }
        }

        internal static string Key(ContentFactCache cache, uint[] rgba, int width, int height,
            bool linear, TextureFormat format, TextureCompressionQuality quality, BuildTarget target)
        {
            // Include every mip, even when level zero alone is unchanged.
            // The payload ends before any source-specific block restoration.
            // An encoder hit must not skip reapplying the current provenance.
            if (!ContentFactCache.Enabled || rgba.Length < 65536 || rgba.Length > 32*1024*1024) return null;
            return cache.Key(Kind, Application.unityVersion, Application.platform.ToString(),
                EditorUserBuildSettings.activeBuildTarget.ToString(), target.ToString(),
                QualitySettings.activeColorSpace.ToString(), SystemInfo.graphicsDeviceType.ToString(),
                width.ToString(), height.ToString(), linear.ToString(), format.ToString(), quality.ToString(),
                Convert.ToBase64String(ContentDigest.BlittableArray(rgba)));
        }

        /// <summary>
        /// Pixels have the in-memory layout of TextureFormat.RGBA32, from
        /// level zero through 1x1. The target selects a separate cache entry.
        /// </summary>
        public static Texture2D Encode(uint[] rgba, int width, int height, bool linear,
            TextureFormat format, TextureCompressionQuality quality, BuildTarget target)
            => Encode(ContentFactCache.Shared,rgba,width,height,linear,format,quality,target);

        internal static Texture2D Encode(ContentFactCache cache, uint[] rgba, int width, int height,
            bool linear, TextureFormat format, TextureCompressionQuality quality, BuildTarget target)
        {
            if (rgba == null || rgba.Length != Count(width,height))
                throw new ArgumentException("A complete RGBA32 mip chain is required.", nameof(rgba));
            if (!Supported(format)) throw new ArgumentException("Unsupported block format.", nameof(format));
            string key = Key(cache,rgba,width,height,linear,format,quality,target);
            if (key != null && cache.TryReadBlob(Kind,key,out var bytes))
            {
                var copy = Restore(width,height,linear,format,bytes);
                if (copy != null) return copy;
                cache.Reject(Kind);
            }

            var image = new Texture2D(width,height,TextureFormat.RGBA32,true,linear);
            try
            {
                image.GetRawTextureData<uint>().CopyFrom(rgba);
                image.Apply(false,false);
                // https://docs.unity3d.com/2022.3/Documentation/ScriptReference/EditorUtility.CompressTexture.html
                EditorUtility.CompressTexture(image,format,quality);
                if (image.format != format || image.isDataSRGB == linear)
                    throw new NotSupportedException("Texture block encoding changed the format or color space.");
                image.Apply(false,false);
                if (key != null && TexturePayload.CanonicalFormat(image) &&
                    image.GetRawTextureData<byte>().Length == TexturePayload.Bytes(image))
                    cache.StoreBlob(Kind,key,image.GetRawTextureData());
                return image;
            }
            catch { Object.DestroyImmediate(image); throw; }
        }

        private static bool Supported(TextureFormat format) => format is
            TextureFormat.DXT1 or TextureFormat.DXT5 or TextureFormat.BC7 or
            TextureFormat.ASTC_4x4 or TextureFormat.ASTC_5x5 or TextureFormat.ASTC_6x6 or
            TextureFormat.ASTC_8x8 or TextureFormat.ASTC_10x10 or TextureFormat.ASTC_12x12;

        private static Texture2D Restore(int width, int height, bool linear, TextureFormat format, byte[] bytes)
        {
            Texture2D image = null;
            bool success = false;
            try
            {
                image = new Texture2D(width,height,format,true,linear);
                if (image.format != format || image.isDataSRGB == linear ||
                    !TexturePayload.CanonicalFormat(image) || TexturePayload.Bytes(image) != bytes.Length ||
                    image.GetRawTextureData<byte>().Length != bytes.Length) return null;
                image.LoadRawTextureData(bytes);
                image.Apply(false,false);
                success = true;
                return image;
            }
            catch (Exception e) when (e is UnityException || e is InvalidOperationException ||
                                      e is ArgumentException || e is NotSupportedException) { return null; }
            finally { if (!success && image != null) Object.DestroyImmediate(image); }
        }
    }
}
