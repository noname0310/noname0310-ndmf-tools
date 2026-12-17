using System;
using UnityEngine;

namespace Noname.AvatarTools.Tenor
{
    public enum TextureExtent { Size32 = 32, Size64 = 64, Size128 = 128, Size256 = 256, Size512 = 512,
        Size1024 = 1024, Size2048 = 2048, Size4096 = 4096, Size8192 = 8192 }

    /// <summary>All preset-dependent decisions. The page budget is an independent output constraint.</summary>
    [Serializable]
    public sealed class TextureQualitySettings
    {
        [Tooltip("Projected screen pixels per meter. Higher values protect fine detail at closer distances.")]
        [Min(1)] public int PixelsPerMeter = 640;
        [Tooltip("Do not downsample a main color texture below this long edge. Smaller inputs are never enlarged.")]
        public TextureExtent MainMinimum = TextureExtent.Size256;
        [Tooltip("Minimum long edge when reducing other surface textures.")]
        public TextureExtent OtherMinimum = TextureExtent.Size128;
        [Tooltip("Starting mip reduction for a smooth surface. One level halves each dimension. Projection and error checks still apply.")]
        [Range(0,4.5f)] public float SmoothMipReduction = 3.35f;
        [Tooltip("Reduce the mip allowance by up to this many levels for high-detail surfaces.")]
        [Range(0,4)] public float DetailProtection = 2.25f;
        [Tooltip("Try at least this many mip levels for normals before angular error checks. Zero follows the surface estimate.")]
        [Range(0,4)] public int NormalMipTrials = 3;
        [Tooltip("Initial reduction estimate for images without a measured surface profile.")]
        [Range(0,4)] public int ImageMipReduction = 3;

        [Tooltip("Multiplier for acceptable error on measured surfaces. Lower values protect more detail.")]
        [Min(.01f)] public float SurfaceError = 1f;
        [Tooltip("Multiplier for image error thresholds, including coverage checks.")]
        [Min(.01f)] public float ImageError = 1f;
        [Tooltip("Maximum allowed contrast loss for small isolated marks in color, opacity and mask channels. A value of one disables this test.")]
        [Range(.05f, 1f)] public float SmallDetailLoss = .16f;
        [Tooltip("Reject candidates with concentrated errors on fine color, mask and normal features.")]
        public bool ProtectLocalDetail;
        [Tooltip("Maximum channel difference when considering a single-channel mask representation.")]
        [Range(0,1)] public float MaskChannelTolerance = .12f;
        [Tooltip("Allow a half-resolution candidate using the original mip chain at the normal quality threshold.")]
        public bool AllowNativeHalfResolution = true;

        [Tooltip("Use the byte fraction for a native texture. Otherwise compare the linear footprint.")]
        public bool ScoreByBytes;
        [Tooltip("Penalty for error when comparing native texture footprints.")]
        [Min(0)] public double ImageErrorCost = .24;
        [Tooltip("Penalty for error when comparing byte sizes and alternative encodings.")]
        [Min(0)] public double EncodingErrorCost = .28;
        [Tooltip("Penalty for additional texture reads when considering a shader decoder.")]
        [Min(0)] public double SampleCost = .34;

        [Tooltip("Penalty for losing texel density when comparing atlas layouts.")]
        [Min(0)] public float AtlasDensityCost = 52f;
        [Tooltip("Memory cost assigned to one extra page, expressed as the side of an equivalent square texture.")]
        public TextureExtent ExtraPageCost = TextureExtent.Size512;
        [Tooltip("Largest page edge when TENOR creates a standalone atlas. Authored ALTO groups specify their own size.")]
        public TextureExtent MaximumAtlasSize = TextureExtent.Size2048;
        [Tooltip("Output compression for a standalone atlas. Authored ALTO groups specify their own format.")]
        public AtlasCompression AtlasEncoding = AtlasCompression.Normal;

        public static TextureQualitySettings Preset(TextureQuality preset) => preset switch
        {
            TextureQuality.High => new TextureQualitySettings
            {
                PixelsPerMeter = 1600, MainMinimum = TextureExtent.Size512, OtherMinimum = TextureExtent.Size256,
                SmoothMipReduction = 1.75f, DetailProtection = 1.8f, NormalMipTrials = 0, ImageMipReduction = 2,
                SurfaceError = .62f, ImageError = .55f, SmallDetailLoss = .1f, ProtectLocalDetail = true,
                MaskChannelTolerance = .06f, AllowNativeHalfResolution = false,
                ScoreByBytes = true, ImageErrorCost = .48, EncodingErrorCost = .48, SampleCost = .34,
                AtlasDensityCost = 340, ExtraPageCost = TextureExtent.Size256,
                MaximumAtlasSize = TextureExtent.Size4096, AtlasEncoding = AtlasCompression.High
            },
            TextureQuality.Compact => new TextureQualitySettings
            {
                PixelsPerMeter = 400, MainMinimum = TextureExtent.Size64, OtherMinimum = TextureExtent.Size64,
                SmoothMipReduction = 4.4f, DetailProtection = 2.4f, NormalMipTrials = 4, ImageMipReduction = 4,
                SurfaceError = 1.32f, ImageError = 1.65f, SmallDetailLoss = .2f, MaskChannelTolerance = .2f,
                ImageErrorCost = .14, EncodingErrorCost = .14, SampleCost = .13,
                AtlasDensityCost = 9, ExtraPageCost = TextureExtent.Size1024,
                MaximumAtlasSize = TextureExtent.Size1024, AtlasEncoding = AtlasCompression.Low
            },
            _ => new TextureQualitySettings()
        };

        public TextureQualitySettings Snapshot()
        {
            var copy = (TextureQualitySettings)MemberwiseClone();
            copy.PixelsPerMeter = Mathf.Clamp(PixelsPerMeter, 1, 1000000);
            copy.SmoothMipReduction = Mathf.Clamp(SmoothMipReduction, 0, 4.5f);
            copy.DetailProtection = Mathf.Clamp(DetailProtection, 0, 4);
            copy.NormalMipTrials = Mathf.Clamp(NormalMipTrials, 0, 4);
            copy.ImageMipReduction = Mathf.Clamp(ImageMipReduction, 0, 4);
            copy.SurfaceError = Mathf.Max(.01f, SurfaceError);
            copy.ImageError = Mathf.Max(.01f, ImageError);
            copy.SmallDetailLoss = Mathf.Clamp(SmallDetailLoss, .05f, 1f);
            copy.MaskChannelTolerance = Mathf.Clamp01(MaskChannelTolerance);
            copy.ImageErrorCost = Math.Max(0, ImageErrorCost);
            copy.EncodingErrorCost = Math.Max(0, EncodingErrorCost);
            copy.SampleCost = Math.Max(0, SampleCost);
            copy.AtlasDensityCost = Mathf.Max(0, AtlasDensityCost);
            return copy;
        }

        public static implicit operator TextureQualitySettings(TextureQuality preset) => Preset(preset);
    }
}
