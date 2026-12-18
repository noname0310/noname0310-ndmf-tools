using System;
using Noname.AvatarTools.Materials;
using UnityEditor;
using UnityEngine;

namespace Noname.AvatarTools.Tenor
{
    // Semantics affect quality budgets only. They never authorize changing
    // texture dimensions, sampler state, readers or a protected resource.
    internal enum SurfaceRole { Unknown, Color, Mask, Normal }

    // A partial sampling proof still needs a positive signal at each
    // uncertain consumer. A familiar use elsewhere cannot certify this one.
    internal struct SurfaceRequirements
    {
        private SurfaceHint required;
        private bool rejected;

        internal void Add(SurfaceHint hint, bool normalSlot, bool primarySlot)
        {
            if (hint == SurfaceHint.None)
                hint = normalSlot ? SurfaceHint.Normal : primarySlot ? SurfaceHint.Color : SurfaceHint.None;
            // A blend weight has the same evidence requirements as a mask.
            // The distinction matters only after all readers are known.
            if (hint == SurfaceHint.BlendWeight) hint = SurfaceHint.Mask;
            // Different names for one slot must agree. A normal declaration
            // is also a storage contract (the alpha lane can encode X).
            if ((hint != SurfaceHint.Color && hint != SurfaceHint.Normal && hint != SurfaceHint.Mask) ||
                normalSlot && hint != SurfaceHint.Normal)
                rejected = true;
            required |= hint;
        }

        internal bool Confirm(ref SurfaceProfile profile, bool srgb)
        {
            if (rejected || required == SurfaceHint.None) return false;
            if ((required & SurfaceHint.Normal) != 0)
                return required == SurfaceHint.Normal && profile.Role == SurfaceRole.Normal && !srgb;
            if (profile.Role == SurfaceRole.Normal) return false;
            bool color = (required & SurfaceHint.Color) != 0;
            if (color && !srgb) return false;
            if ((required & SurfaceHint.Mask) != 0 && profile.Role != SurfaceRole.Mask)
            {
                if (profile.Role != SurfaceRole.Color && !profile.InspectLinear) return false;
                // A mask-like name alone cannot justify resizing a packed
                // signal. Require measured evidence before trying any mip.
                profile = new SurfaceProfile(SurfaceRole.Unknown, profile.Main, inspectLinear: true,
                    blendWeight: profile.BlendWeight);
            }
            return profile.Role != SurfaceRole.Unknown || profile.InspectLinear;
        }
    }

    // A single altered reader can make the unit-strength image visible.
    // Require one fixed attenuation across the entire set of consumers.
    internal struct NormalScaleConsensus
    {
        private bool hasValue;
        private float value;
        internal float Scale => hasValue ? value : 1f;

        internal void Add(float scale)
        {
            scale = Mathf.Abs(scale);
            value = scale < 1f && (!hasValue || scale == value) ? scale : 1f;
            hasValue = true;
        }
    }

    internal struct SurfaceConsumers
    {
        private bool normals, plain, main, single, colorHint, ambiguousColor, weightHint, nonWeight;
        internal void Add(bool normal, bool mainTexture, TextureChannels channels, SurfaceHint hint = SurfaceHint.None)
        {
            // A grayscale garment and a mask can have very similar histograms.
            // A color rule can resolve that ambiguity only for a full-color
            // signal when every consumer agrees. Single lanes stay masks.
            colorHint |= hint == SurfaceHint.Color;
            ambiguousColor |= hint != SurfaceHint.Color || (channels & TextureChannels.Rgb) != TextureChannels.Rgb;
            weightHint |= hint == SurfaceHint.BlendWeight;
            nonWeight |= hint != SurfaceHint.BlendWeight;
            normals |= normal;
            plain |= !normal;
            main |= mainTexture;
            int bits = (int)channels;
            single |= bits != 0 && (bits & (bits - 1)) == 0;
        }

        internal bool MixedNormals => normals && plain;

        internal static TextureImporterType ImportType(Texture image)
        {
            var path = AssetDatabase.GetAssetPath(image);
            var importer = string.IsNullOrEmpty(path) ? null : AssetImporter.GetAtPath(path) as TextureImporter;
            return importer != null ? importer.textureType : TextureImporterType.Default;
        }

        internal SurfaceProfile Profile(Texture2D image)
        {
            // A preset cannot supply missing importer or pixel evidence.
            if (MixedNormals) return default;
            bool weight = weightHint && !nonWeight && !normals && !main;
            switch (ImportType(image))
            {
                case TextureImporterType.NormalMap: return new SurfaceProfile(SurfaceRole.Normal, false);
                case TextureImporterType.SingleChannel: return new SurfaceProfile(SurfaceRole.Mask, main, blendWeight: weight);
                case TextureImporterType.Default: break;
                default: return new SurfaceProfile(SurfaceRole.Unknown, main);
            }
            if (normals) return new SurfaceProfile(SurfaceRole.Normal, false);
            if (single || image.format == TextureFormat.BC4 || image.format == TextureFormat.R8)
                return new SurfaceProfile(SurfaceRole.Mask, main, blendWeight: weight);
            if (image.isDataSRGB) return new SurfaceProfile(SurfaceRole.Color, main,
                declaredColor: colorHint && !ambiguousColor, blendWeight: weight);
            // Linear multi-channel maps have no reliable color-space label.
            // Allow a mask budget only after measuring a mask-like distribution.
            // Raw data textures and unrecognized importer types stay unknown.
            return !main && UnityEngine.Experimental.Rendering.GraphicsFormatUtility.IsCompressedFormat(image.graphicsFormat)
                ? new SurfaceProfile(SurfaceRole.Unknown, false, inspectLinear: true, blendWeight: weight)
                : new SurfaceProfile(SurfaceRole.Unknown, main);
        }
    }

    internal readonly struct SurfaceProfile
    {
        internal readonly SurfaceRole Role;
        internal readonly bool Main, InspectLinear, BlendWeight;
        private readonly bool declaredColor;
        private readonly float metersPerTexel;
        private readonly bool detailOnly;

        internal SurfaceProfile(SurfaceRole role, bool main, bool inspectLinear = false, bool declaredColor = false,
            bool blendWeight = false, float metersPerTexel = 0, bool detailOnly = false)
        {
            Role = role;
            Main = main;
            InspectLinear = inspectLinear;
            this.declaredColor = declaredColor;
            BlendWeight = blendWeight;
            this.metersPerTexel = metersPerTexel;
            this.detailOnly = detailOnly;
        }

        // Inferred reads can use a declared UV mapping to locate fine
        // detail, but keep the full risk, original search limit and unit
        // normal strength for all samples.
        internal SurfaceProfile WithDensity(float scale, bool detailOnly = false) =>
            new(Role, Main, InspectLinear, declaredColor, BlendWeight, scale, detailOnly);

        // A reference projection is a quality heuristic, not an assertion about
        // a user's camera. Mips at or below this density have full weight.
        internal float Projection(TextureQualitySettings quality, int mip = 0) =>
            detailOnly ? 1f : DetailProjection(quality, mip);

        private float DetailProjection(TextureQualitySettings quality, int mip)
        {
            if (!(metersPerTexel > 0)) return 1;
            int pixelsPerMeter = quality.PixelsPerMeter;
            return Mathf.Min(1, metersPerTexel * pixelsPerMeter * (1 << mip));
        }

        internal SurfaceProfile Classify(TextureFeatures features)
        {
            if (features.BinaryLike && Role == SurfaceRole.Mask && BlendWeight)
                return new SurfaceProfile(SurfaceRole.Mask, Main, metersPerTexel: metersPerTexel, detailOnly: detailOnly);
            if (!features.MaskLike) return this;
            if (InspectLinear || Role == SurfaceRole.Color && !Main && (!declaredColor || features.BinaryLike))
                return new SurfaceProfile(SurfaceRole.Mask, Main, blendWeight: BlendWeight && !features.BinaryLike,
                    metersPerTexel: metersPerTexel, detailOnly: detailOnly);
            return this;
        }

        // Physical limits apply even when the generic image metric permits
        // a coarser mip than the projected surface metric. Always allow mip
        // zero so a format change can still save bytes without resizing.
        internal int SizeLimit(Texture2D source, TextureQualitySettings quality)
        {
            int width = source.width, height = source.height;
            int longest = Math.Max(width, height);
            int shortest = Math.Min(width, height);
            int minimum = (int)(Main ? quality.MainMinimum : quality.OtherMinimum);
            int last = Math.Min(4, source.mipmapCount - 1);
            int level = 0;
            while (level < last && (longest >> (level + 1)) >= minimum &&
                (shortest >> (level + 1)) >= 16) level++;
            return level;
        }

        // Search in octaves, then test every affected authored mip.
        // Additional candidates require a surface estimate from every use.
        internal int Limit(Texture2D source, TextureQualitySettings quality, TextureFeatures f)
        {
            float projection = Projection(quality);
            // A nearly pixel-sized texel leaves too little headroom for a
            // whole mip reduction on a detailed color or mask texture.
            // Require a full octave of surplus before raising that ceiling.
            bool spareMip = projection <= .5f;
            if (Role == SurfaceRole.Unknown || source.mipmapCount < 2 ||
                source.filterMode == FilterMode.Point ||
                f.Complexity >= (Role == SurfaceRole.Normal || spareMip ? .96f : .86f) ||
                Mathf.Min(source.width,source.height) < 32) return 0;
            float complexity = f.Complexity;
            var edge = Mathf.Clamp01((complexity - .16f) / .7f);
            float levels = quality.SmoothMipReduction - edge * quality.DetailProtection;
            if (Role == SurfaceRole.Mask && f.Detail < .004f) levels += .45f;
            if (Main && f.Detail > .003f) levels -= .35f;
            // A noisy normal map can have high entropy and little angular
            // variation. Measure the decoded angles before giving up.
            if (Role == SurfaceRole.Normal && quality.NormalMipTrials > 0)
                levels = Mathf.Max(quality.NormalMipTrials, levels);
            if (projection < 1)
                levels = Mathf.Max(levels, Mathf.Ceil(-Mathf.Log(Mathf.Max(.0625f, projection), 2)));
            return Mathf.Clamp(Mathf.RoundToInt(levels), 0, SizeLimit(source, quality));
        }

        private const float OutlierBudget = .28f;

        // One instance per candidate, visited from the finest discarded
        // mip to the coarsest. Retained mips never update this state.
        internal struct OmittedLevels
        {
            // Halve the allowed linear extent of large errors in High.
            private const float HighAreaBudget = OutlierBudget * .5f * .5f;
            // Same half-chord as the outlier counter in TextureMetrics.compute.
            private const float AngularOutlier = .075f;
            private bool previousBroadError;
            private float originalEnergy;

            internal bool Reject(SurfaceProfile profile, TextureQualitySettings quality, int mip, float outliers,
                float rms, float lostBoundary)
            {
                float weight = Mathf.Max(1f/3f, profile.DetailProjection(quality, mip));
                if (quality.ProtectLocalDetail)
                {
                    bool broadDetail = outliers * weight * weight > HighAreaBudget;
                    if (profile.Role == SurfaceRole.Color && profile.Main) return broadDetail;
                    // At high quality one discarded mip can already change
                    // highlights across the surface. Require both projected
                    // area and angular energy so isolated errors and low
                    // amplitude grain do not force a full-size normal map.
                    if (profile.Role == SurfaceRole.Normal && broadDetail &&
                        rms * weight > AngularOutlier * QualityScale(quality)) return true;
                    if (profile.Role == SurfaceRole.Mask)
                    {
                        // Stop after one octave if a mask loses a substantial
                        // part of its smaller region. Empty space is irrelevant.
                        previousBroadError |= lostBoundary > HighAreaBudget;
                        return mip > 0 && previousBroadError;
                    }
                }
                if (profile.Role != SurfaceRole.Normal) return false;

                // Direction changes confined to a single level can be fine
                // grain. Preserve widespread changes on adjacent levels and
                // concentrated features that survive two octaves with more
                // than half of their initial mean square error.
                weight /= QualityScale(quality);
                bool broad = outliers * weight * weight > OutlierBudget;
                float energy = rms * rms;
                if (mip == 0) originalEnergy = energy;
                bool persistent = mip >= 2 && originalEnergy > 0 && energy * 2 > originalEnergy &&
                    rms * weight > AngularOutlier;
                bool reject = previousBroadError && broad || persistent;
                previousBroadError = broad;
                return reject;
            }
        }

        private float ErrorWeight(TextureQualitySettings quality, int mip) =>
            Mathf.Max(1f/3f, Projection(quality,mip));

        internal static float QualityScale(TextureQualitySettings quality) =>
            quality.SurfaceError;

        // Spatial loss is measured against an existing native mip. If its
        // representation is compacted, retained mips must independently
        // meet the block budget. Never use this for generated decoders.
        internal float Risk(TextureQualitySettings quality, TextureMeaning meaning, TextureError e, AlphaThresholds cutoffs, int mip = 0)
        {
            if (Role == SurfaceRole.Unknown || e.SmallDetailLoss > quality.SmallDetailLoss) return float.PositiveInfinity;
            if (cutoffs.Continuous && e.PeakAlpha > 0) return float.PositiveInfinity;
            bool normal = Role == SurfaceRole.Normal;
            bool mask = Role == SurfaceRole.Mask;
            float scale = QualityScale(quality);

            // The normal metric is sin(theta/2) in decoded tangent space.
            // Masks are compared lane by lane, in the sampled color space.
            float rms = normal ? .197f : mask ? .12f : .126f;
            float risk = Mathf.Max(e.Rms / rms, e.Alpha / .087f);
            risk = Mathf.Max(risk, Mathf.Sqrt(e.Coverage / .042f));
            if (mask)
            {
                float boundaryRisk = Mathf.Sqrt(e.Boundaries / .047f);
                // A small continuous change around 0.5 can flip every binary
                // comparison without visibly changing a weighted blend. Only
                // unanimous weight readers can use the bounded alternative.
                if (BlendWeight) boundaryRisk = Mathf.Min(boundaryRisk, e.PeakWeight / .35f);
                risk = Mathf.Max(risk, boundaryRisk);
            }
            // The outlier threshold is a half-chord of .075 (about 8.6
            // degrees) on normals. In that domain it measures angular texture
            // density. RMS is a stronger measure for fine, repetitive relief.
            if (!normal) risk = Mathf.Max(risk, Mathf.Sqrt(e.Outliers / OutlierBudget));
            // Large errors confined to a sparse feature must not be diluted
            // by empty space. Also reject frames with a changed cutout that
            // loses a disproportionate part of a small foreground.
            if (e.Outliers < .0005f && e.Peak > TextureError.PeakTolerance(meaning))
                return float.PositiveInfinity;
            if (e.PeakAlpha > .112f && e.Alpha < .003f) return float.PositiveInfinity;
            if (e.LosesCoverage(quality) || mask && e.LostBoundary > .28f * scale) return float.PositiveInfinity;
            // Charge densely repeated detail in proportion to its projected
            // size. Never discount isolated features or the minority checks
            // above. At least one third of full-resolution error still counts.
            return risk * ErrorWeight(quality, mip) / scale;
        }
    }
}
