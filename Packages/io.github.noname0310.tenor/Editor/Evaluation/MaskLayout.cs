using System;
using System.Collections.Generic;
using Noname.AvatarTools.Materials;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Tenor
{
    // Distinct shaders can all read the red component. Store their independent
    // fields in different lanes and restore each read after hardware filtering.
    // Multiple authored mip chains are repacked, never regenerated from level 0.
    internal sealed class MaskLayout : SamplingPlan
    {
        private readonly TextureFormat format;
        private readonly byte[] bytes;
        private readonly bool opaque;
        private MaskLayout(Texture2D prototype, Texture2D candidate, EncodingCost cost, bool opaque) :
            base(prototype, "Masks", cost)
        {
            this.opaque = opaque;
            format = candidate.format;
            bytes = candidate.GetRawTextureData();
        }

        public override Texture2D CreateImage() =>
            Upload(Prototype.width, Prototype.height, format, Prototype.mipmapCount, Prototype.isDataSRGB, bytes);

        public override string EmitMethods(MaterialSampleSymbols names) =>
            NativeReads(names, opaque ? "return float4(v[" + names.ImageIndex + "].xxx, 1);" :
                "return v[" + names.ImageIndex + "].xxxx;");

        internal static int Lane(TextureChannels channels) => channels switch
        {
            TextureChannels.Red => 0,
            TextureChannels.Green => 1,
            TextureChannels.Blue => 2,
            TextureChannels.Alpha => 3,
            _ => -1
        };

        // Some consumers read RGB even though all visible components
        // carry one signal. Samples only nominate a candidate. Every used
        // component, including every alpha texel, is verified after encoding.
        internal static bool Scalar(Vector4[] samples, TextureChannels channels, TextureQualitySettings quality)
        {
            if (Lane(channels) >= 0) return true;
            if (channels != TextureChannels.Rgb && channels != TextureChannels.All) return false;
            float limit = quality.MaskChannelTolerance;
            float squared = 0;
            foreach (var value in samples)
            {
                if (channels == TextureChannels.All && value.w != 1) return false;
                float error = Mathf.Max(Mathf.Abs(value.x - value.y), Mathf.Abs(value.z - value.y));
                if (error > limit) return false;
                squared += error * error;
            }
            return squared <= samples.Length * .0004f;
        }

        internal static MaskLayout Plan(IReadOnlyList<Texture2D> images, IReadOnlyList<TextureChannels> channels,
            long budget, TextureQualitySettings quality, double bestScore = 1, TextureMetrics metrics = null)
        {
            if (channels == null || images.Count < 2 || images.Count > 4 || images.Count != channels.Count ||
                budget <= 0 || !BitConverter.IsLittleEndian) return null;
            var first = images[0];
            if (first == null || (first.width & 3) != 0 || (first.height & 3) != 0 ||
                first.width * (long)first.height > 4096L * 4096 || first.filterMode == FilterMode.Point) return null;
            int[] lanes = new int[4];
            bool opaque = false, alpha = false;
            for (int i = 0; i < images.Count; i++)
            {
                var image = images[i];
                lanes[i] = Lane(channels[i]);
                if (channels[i] == TextureChannels.Rgb || channels[i] == TextureChannels.All)
                    lanes[i] = 1;
                opaque |= channels[i] == TextureChannels.All;
                alpha |= channels[i] == TextureChannels.Alpha;
                if (lanes[i] < 0 || opaque && alpha || !NativePlanes.Compatible(first, image)) return null;
                switch (image.format)
                {
                    case TextureFormat.DXT1: case TextureFormat.DXT5: case TextureFormat.BC4:
                    case TextureFormat.BC5: case TextureFormat.BC7: case TextureFormat.R8:
                    case TextureFormat.RG16: case TextureFormat.RGBA32: case TextureFormat.RGB24:
                    case TextureFormat.ARGB32: case TextureFormat.BGRA32: break;
                    default: return null;
                }
            }
            using var own = metrics == null ? TextureMetrics.Create() : null;
            metrics ??= own;
            if (metrics == null) return null;
            for (int i = 0; i < images.Count; i++)
                if (Lane(channels[i]) < 0 && !Scalar(metrics.Samples(images[i]), channels[i], quality)) return null;
            Texture2D raw = null;
            MaskLayout best = null;
            try
            {
                void Try(TextureFormat fmt)
                {
                    if (!SystemInfo.SupportsTextureFormat(fmt)) return;
                    long count = 0;
                    var format = GraphicsFormatUtility.GetGraphicsFormat(fmt, first.isDataSRGB);
                    for (int i = 0; i < first.mipmapCount; i++)
                        count += GraphicsFormatUtility.ComputeMipmapSize(Math.Max(1, first.width >> i),
                            Math.Max(1, first.height >> i), format);
                    if ((double)count / budget >= bestScore) return;
                    if (raw == null)
                    {
                        raw = new Texture2D(first.width, first.height, TextureFormat.RGBA32, first.mipmapCount, !first.isDataSRGB);
                        metrics.CollectMasks(images, lanes, raw);
                    }
                    var candidate = Object.Instantiate(raw);
                    try
                    {
                        if (fmt != TextureFormat.RGBA32)
                            EditorUtility.CompressTexture(candidate, fmt, TextureCompressionQuality.Normal);
                        if (candidate.format != fmt || candidate.mipmapCount != first.mipmapCount ||
                            candidate.isDataSRGB != first.isDataSRGB || candidate.width != first.width ||
                            candidate.height != first.height || TextureSelection.Size(candidate) != count) return;
                        candidate.filterMode = first.filterMode;
                        candidate.wrapModeU = first.wrapModeU;
                        candidate.wrapModeV = first.wrapModeV;
                        candidate.mipMapBias = first.mipMapBias;
                        candidate.anisoLevel = first.anisoLevel;
                        candidate.Apply(false, false);
                        float risk = 0;
                        for (int mip = 0; mip < first.mipmapCount; mip++)
                        for (int i = 0; i < images.Count; i++)
                        {
                            var error = metrics.CompareMask(images[i], candidate, channels[i], i, mip, opaque);
                            risk = Mathf.Max(risk, error.Risk(quality, TextureMeaning.Data));
                            if (!(risk <= 1) || error.Coverage != 0 ||
                                (channels[i] & TextureChannels.Alpha) != 0 && error.PeakAlpha > 0) return;
                        }
                        var cost = new EncodingCost(count, risk, 1.02f);
                        double score = cost.Score(budget, quality);
                        if (score >= bestScore) return;
                        bestScore = score;
                        best = new MaskLayout(first, candidate, cost, opaque);
                    }
                    finally { Object.DestroyImmediate(candidate); }
                }

                if (images.Count <= 3) Try(TextureFormat.DXT1);
                Try(TextureFormat.BC7);
                Try(TextureFormat.RGBA32);
                return best;
            }
            finally { if (raw != null) Object.DestroyImmediate(raw); }
        }
    }
}
