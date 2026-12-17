using System;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Materials
{
    /// <summary>A native GPU block chain. A copy never depends on a subsequent GPU upload to populate CPU bytes.</summary>
    public sealed class TextureMipChain
    {
        private readonly Texture2D image;
        private readonly int[] starts;
        private readonly byte[] data;
        public int Bytes => data.Length;
        public int Levels => starts.Length;

        public static TextureMipChain Read(Texture2D texture)
        {
            var raw = ReadAllLevels(texture);
            return raw == null ? null : new TextureMipChain(texture, raw);
        }

        internal static byte[] ReadAllLevels(Texture2D texture)
        {
            var raw = TexturePayload.Read(texture, readStreaming: true);
            if (raw == null && TexturePayload.Supported(texture, readStreaming: true) &&
                !texture.isReadable && TexturePayload.CanonicalFormat(texture))
                raw = ReadSerializedBlocks(texture);
            return raw;
        }

        // D3D11 may expose sampled BC blocks without ReadPixels. Work only
        // on an editor-owned duplicate and never modify the source importer.
        private static byte[] ReadSerializedBlocks(Texture2D source)
        {
            // Instantiating a non-readable Texture2D logs an editor error
            // even if Unity returns a clone. Copy serialized CPU blocks into
            // a private object instead. Never toggle flags on the input.
            // https://docs.unity3d.com/2022.3/Documentation/ScriptReference/EditorUtility.CopySerialized.html
            var copy = new Texture2D(2, 2, TextureFormat.RGBA32, false, true);
            try
            {
                EditorUtility.CopySerialized(source, copy);
                using var so = new SerializedObject(copy);
                var readable = so.FindProperty("m_IsReadable");
                if (readable == null) return null;
                readable.boolValue = true;
                so.ApplyModifiedPropertiesWithoutUndo();
                if (!copy.isReadable || copy.width != source.width || copy.height != source.height ||
                    copy.mipmapCount != source.mipmapCount || copy.graphicsFormat != source.graphicsFormat ||
                    copy.format != source.format || copy.isDataSRGB != source.isDataSRGB) return null;
                return TexturePayload.Read(copy, readStreaming: true);
            }
            catch (UnityException) { return null; }
            finally { Object.DestroyImmediate(copy); }
        }

        /// <summary>
        /// Enable streaming on a newly generated native texture. Imported
        /// assets must retain their original TextureImporter settings.
        /// </summary>
        public static bool EnableStreaming(Texture2D result, int priority) =>
            EnableStreaming(result, priority, false);

        /// <summary>
        /// Preserve the serialized streaming flag and priority when the
        /// original image opted in even with a single authored mip. This
        /// does not add levels or change which ones can be streamed.
        /// </summary>
        public static bool EnableStreaming(Texture2D result, int priority, bool preserveSingleLevelFlag)
        {
            if (result == null || EditorUtility.IsPersistent(result)) return false;
            if (result.mipmapCount < 2 && !preserveSingleLevelFlag) return true;
            if (!result.streamingMipmaps || result.streamingMipmapsPriority != priority)
            {
                // https://docs.unity3d.com/2022.3/Documentation/ScriptReference/Texture2D-streamingMipmaps.html
                // Native Texture2D assets have no importer. Both public
                // properties are read-only, so verify the serialized result.
                using var serialized = new SerializedObject(result);
                var enabled = serialized.FindProperty("m_StreamingMipmaps");
                var rank = serialized.FindProperty("m_StreamingMipmapsPriority");
                if (enabled == null || rank == null) return false;
                enabled.boolValue = true;
                rank.intValue = priority;
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }
            return result.streamingMipmaps && result.streamingMipmapsPriority == priority;
        }

        private TextureMipChain(Texture2D texture, byte[] raw)
        {
            image = texture;
            data = raw;
            starts = new int[texture.mipmapCount];
            for (int i = 1; i < starts.Length; i++)
                starts[i] = starts[i - 1] + TexturePayload.MipBytes(texture, i - 1);
        }

        /// <summary>Native texel or compressed block bytes, in mip order. The view is read-only.</summary>
        public ReadOnlySpan<byte> Data => data;
        public ReadOnlySpan<byte> Level(int level)
        {
            int start = starts[level];
            return data.AsSpan(start, (level + 1 == Levels ? data.Length : starts[level + 1]) - start);
        }

        public int RemainingBytes(int firstLevel) => Bytes - starts[firstLevel];

        /// <summary>
        /// Keep the RGB samples of a BC3 chain, including every authored mip.
        /// Alpha becomes one. The caller must verify every alpha consumer.
        /// Returns null if lossless RGB conversion is unavailable.
        /// </summary>
        public Texture2D CopyRgb() => CopyRgb(0);

        /// <summary>
        /// Copy the RGB of the selected BC3 mip and its smaller levels.
        /// The omitted alpha must be unobservable at every consumer.
        /// No filtering or recompression takes place here.
        /// </summary>
        public Texture2D CopyRgb(int firstLevel)
        {
            if ((uint)firstLevel >= Levels) throw new ArgumentOutOfRangeException(nameof(firstLevel));
            if (image.format != TextureFormat.DXT5) return null;
            return TexturePayload.CompactColorBlocks(image, data.AsSpan(starts[firstLevel]).ToArray(), false, firstLevel);
        }

        // https://docs.unity3d.com/2022.3/Documentation/ScriptReference/Texture2D.SetPixelData.html
        public Texture2D CopyFrom(int firstLevel)
        {
            if ((uint)firstLevel >= Levels) throw new ArgumentOutOfRangeException(nameof(firstLevel));
            var result = new Texture2D(Math.Max(1, image.width >> firstLevel), Math.Max(1, image.height >> firstLevel),
                image.format, Levels - firstLevel, !image.isDataSRGB);
            try
            {
                result.name = image.name;
                TexturePayload.CopySampling(image, result);
                if (image.mipmapCount > 1 && result.mipmapCount > 1 && image.ignoreMipmapLimit)
                    result.ignoreMipmapLimit = true;
                if (result.graphicsFormat != image.graphicsFormat || result.mipmapCount != Levels - firstLevel ||
                    TexturePayload.Bytes(result) != RemainingBytes(firstLevel))
                    throw new InvalidOperationException("texture mip layout changed");
                for (int i = firstLevel; i < Levels; i++)
                    result.SetPixelData(data, i - firstLevel, starts[i]);
                result.Apply(false, false);
                if (image.streamingMipmaps && !EnableStreaming(result, image.streamingMipmapsPriority))
                    throw new InvalidOperationException("could not retain texture streaming");
                return result;
            }
            catch
            {
                Object.DestroyImmediate(result);
                throw;
            }
        }
    }
}
