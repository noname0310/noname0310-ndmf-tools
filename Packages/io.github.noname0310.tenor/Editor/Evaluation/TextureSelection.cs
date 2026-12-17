using System;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Materials;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Tenor
{
    internal readonly struct EncodingCost
    {
        internal readonly long Bytes;
        internal readonly float Risk, RelativeSampleCost;
        internal EncodingCost(long bytes, float risk, float sampleCost)
        {
            Bytes = bytes;
            Risk = risk;
            RelativeSampleCost = sampleCost;
        }

        // Among ordinary single-image candidates with identical sample
        // costs, compare linear footprint. A further octave saves three
        // quarters of the remaining storage even after the first reduction.
        // Keep the absolute-byte preference for the highest quality preset.
        internal double ImageScore(long originalBytes, TextureQualitySettings quality)
        {
            if (quality.ScoreByBytes || RelativeSampleCost != 1) return Score(originalBytes, quality);
            if (Bytes <= 0 || Bytes >= originalBytes || !(Risk >= 0 && Risk <= 1)) return double.PositiveInfinity;
            double price = quality.ImageErrorCost;
            return Math.Sqrt((double)Bytes / originalBytes) + price * Risk * Risk;
        }

        // Memory savings must also pay for decoding. The same comparison
        // applies to a native texture, a table or a reconstructed signal.
        internal double Score(long originalBytes, TextureQualitySettings quality)
        {
            if (Bytes <= 0 || Bytes >= originalBytes || !(Risk >= 0 && Risk <= 1) ||
                !(RelativeSampleCost > 0) || float.IsInfinity(RelativeSampleCost)) return double.PositiveInfinity;
            double qualityWeight = quality.EncodingErrorCost;
            double sampleWeight = quality.SampleCost;
            return (double)Bytes / originalBytes + qualityWeight * Risk * Risk +
                sampleWeight * Math.Max(0, RelativeSampleCost - 1);
        }
    }

    internal static class TextureSelection
    {
        internal static long Size(Texture2D image) => Size(image, image.graphicsFormat);

        internal static long Size(Texture2D image, GraphicsFormat format, int firstLevel = 0)
        {
            long total = 0;
            for (int i = firstLevel; i < image.mipmapCount; i++)
                total += GraphicsFormatUtility.ComputeMipmapSize(Math.Max(1, image.width >> i),
                    Math.Max(1, image.height >> i), format);
            return total;
        }

        internal static bool Supported(Texture2D texture)
        {
            if (texture == null || texture.width < 8 || texture.height < 8 || texture.width > 8192 || texture.height > 8192 ||
                texture.dimension != TextureDimension.Tex2D || texture.streamingMipmaps && texture.loadedMipmapLevel != 0 || texture.vtOnly ||
                texture.activeMipmapLimit != 0 || !string.IsNullOrEmpty(texture.mipmapLimitGroup) ||
                texture.filterMode == FilterMode.Point || texture.graphicsFormat == GraphicsFormat.None) return false;
            switch (texture.format)
            {
                case TextureFormat.R8: case TextureFormat.RG16:
                case TextureFormat.RGB24: case TextureFormat.RGBA32: case TextureFormat.BGRA32: case TextureFormat.ARGB32:
                case TextureFormat.DXT1Crunched: case TextureFormat.DXT5Crunched:
                case TextureFormat.DXT1: case TextureFormat.DXT5: case TextureFormat.BC4:
                case TextureFormat.BC5: case TextureFormat.BC7: case TextureFormat.ASTC_4x4:
                case TextureFormat.ASTC_5x5: case TextureFormat.ASTC_6x6: case TextureFormat.ASTC_8x8:
                    return true;
                default: return false;
            }
        }

        internal static bool Recoverable(Exception e) => e is InvalidOperationException || e is ArgumentException ||
            e is NotSupportedException || e is UnityException || e is OverflowException;

        internal static void Encode(AvatarMaterialAnalysis view, MaterialTextureReplacements changes,
            TextureQualitySettings quality, Func<Texture2D,bool> keep, bool optimize, bool share,
            Action<Texture2D> noLossyPacking, bool strictSampling, SurfaceRuleBook rules)
        {
            using var metrics = TextureMetrics.Create();
            if (metrics == null && optimize)
                changes.Report("TENOR needs a compute-capable editor for error measurements. Only exact texture sharing is available.");
            using var plan = new TextureSharingPlan(metrics, quality, optimize);
            var density = new SurfaceDensity(view,changes,rules);
            int analyzed = 0, unknown = 0, protectedImages = 0, skipped = 0;
            int inferred = 0, unclearRoles = 0;
            long inferredBytes = 0;
            foreach (var uses in view.Textures().Where(use => use.Texture is Texture2D).GroupBy(use => (Texture2D)use.Texture))
            {
                var source = uses.Key;
                Texture2D result = null;
                try
                {
                    if (!Supported(source) || !share && Size(source) < 8192 || keep(source))
                    { protectedImages++; continue; }
                    bool mutable = changes.CanReplace(source);
                    bool infer = !strictSampling && optimize && metrics != null && Size(source) >= 8192;
                    if (!mutable && !infer) { protectedImages++; continue; }
                    bool resize = true, unresolved = !mutable;
                    bool fixedCutout = infer && mutable && source.format == TextureFormat.DXT5;
                    var signals = new SurfaceConsumers();
                    SurfaceRequirements required = default;
                    AlphaThresholds cutoff = default;
                    TextureChannels channels = TextureChannels.None;
                    foreach (var use in uses)
                    {
                        var shader = use.Material.shader;
                        int index = shader.FindPropertyIndex(use.Property);
                        if (index < 0) { unresolved = true; infer = false; break; }
                        var sampling = view.Sampling(use.Material, use.Property);
                        if (sampling == TextureSampling.Unknown) unresolved = true;
                        else if (sampling != TextureSampling.Filtered)
                        {
                            if (infer && view.ReadsOnlyBaseLevel(use.Material,use.Property)) unresolved = true;
                            else resize = false;
                        }
                        var lanes = view.SampledChannels(use.Material, use.Property);
                        channels |= lanes;
                        var flags = shader.GetPropertyFlags(index);
                        bool normal = (flags & ShaderPropertyFlags.Normal) != 0;
                        bool primary = (flags & ShaderPropertyFlags.MainTexture) != 0;
                        // Some shaders have neither a main texture declaration
                        // nor a _MainTex slot. Reading Material.mainTexture then logs
                        // an error. A conventional name only affects the quality budget.
                        var hint = infer ? rules.Match(shader, use.Property, source.name) : SurfaceHint.None;
                        signals.Add(normal, primary || use.Property == "_MainTex", lanes, hint);
                        if (infer && (!mutable || sampling != TextureSampling.Filtered))
                            required.Add(hint, normal, primary);
                        if (fixedCutout && ((!primary && use.Property != "_MainTex") ||
                            use.Material.GetTag("RenderType", false, "") != "TransparentCutout"))
                            fixedCutout = false;
                        if (cutoff.Continuous) continue;

                        // The conventional cutout threshold, when provided, belongs
                        // to the consumer. Reserve the fallback threshold only for
                        // readers that provide no usable cutoff of their own.
                        const string clip = "_Cutoff";
                        int clipSlot = shader.FindPropertyIndex(clip);
                        if (clipSlot < 0 || (shader.GetPropertyType(clipSlot) != ShaderPropertyType.Float &&
                            shader.GetPropertyType(clipSlot) != ShaderPropertyType.Range))
                        {
                            fixedCutout = false;
                            cutoff = cutoff.With(.5f);
                        }
                        else if (changes.TryGetSurfaceFloat(use.Material, clip, out float threshold))
                            cutoff = cutoff.With(threshold);
                        else
                            cutoff = AlphaThresholds.All;
                    }
                    var profile = signals.Profile(source);
                    if (profile.Role == SurfaceRole.Normal || signals.MixedNormals)
                        noLossyPacking?.Invoke(source);
                    if (signals.MixedNormals || unresolved &&
                        (!infer || !resize || !changes.CanResizeSurface(source)))
                    { unknown++; continue; }
                    if (unresolved)
                    {
                        if (!required.Confirm(ref profile, source.isDataSRGB))
                        {
                            noLossyPacking?.Invoke(source);
                            unclearRoles++;
                            continue;
                        }
                        channels = TextureChannels.All;
                    }
                    NormalScaleConsensus normals = default;
                    if (infer && resize && (profile.Role != SurfaceRole.Unknown || profile.InspectLinear))
                    {
                        // No single consumer can grant an image-wide discount.
                        // A new, unmapped use reverts to the global quality model.
                        float meters = 0;
                        foreach (var use in uses)
                        {
                            float scale = density.MetersPerTexel(use.Material,use.Property,source);
                            if (!(scale > 0)) { meters = 0; break; }
                            meters = Mathf.Max(meters,scale);
                            if (!unresolved && profile.Role == SurfaceRole.Normal)
                            {
                                bool declared = rules.TryGetNormalScale(use.Material.shader,use.Property,
                                    source.name,out var property);
                                normals.Add(declared && changes.TryGetSurfaceFloat(use.Material,property,out float strength)
                                    ? strength : 1f);
                            }
                        }
                        if (!(meters > 0)) normals = default;
                        profile = profile.WithDensity(meters, detailOnly: unresolved);
                    }
                    var meaning = profile.Role == SurfaceRole.Normal ? TextureMeaning.Normal :
                        source.isDataSRGB ? TextureMeaning.Color : TextureMeaning.Data;
                    analyzed++;
                    EncodingCost cost = default;
                    if (optimize && metrics != null && Size(source) >= 8192)
                        result = Select(metrics, source, quality, meaning, resize, cutoff, view.Target, out cost,
                            channels, profile, nativeOnly: unresolved, normalScale: normals.Scale, fixedCutout: fixedCutout);
                    if (result != null && !TextureMipChain.EnableStreaming(result, source.streamingMipmapsPriority))
                    {
                        Object.DestroyImmediate(result);
                        result = null;
                    }
                    if (unresolved)
                    {
                        // Do not propagate a guess to aliasing, channel packing,
                        // sampler rewriting, blending or shader specialization.
                        if (result != null && changes.TryResizeSurface(source, result))
                        {
                            inferred++;
                            inferredBytes += Size(source) - Size(result);
                            var staged = result;
                            result = null;
                            noLossyPacking?.Invoke(staged);
                            var inferredRole = profile.InspectLinear ? SurfaceRole.Mask : profile.Role;
                            changes.Report($"TENOR inferred {inferredRole} for {source.name}, {source.width}x{source.height} to {staged.width}x{staged.height}, error ratio {cost.Risk:F3}.");
                        }
                        continue;
                    }
                    plan.Add(new TextureSharingPlan.Choice
                    {
                        Original = source, Candidate = result, Meaning = meaning, Filtered = resize,
                        Thresholds = cutoff, Channels = channels, Risk = result != null ? cost.Risk : 0
                    });
                    result = null;
                }
                catch (Exception e) when (Recoverable(e))
                {
                    if (++skipped <= 5) changes.Report($"TENOR kept {source.name}. {e.Message}");
                }
                finally { if (result != null) Object.DestroyImmediate(result); }
            }
            plan.Commit(changes, share, out int encoded, out int retired, out long saved, noLossyPacking);
            changes.Report($"TENOR evaluated {analyzed} textures, encoded {encoded + inferred}, saved {saved + inferredBytes} bytes. Shared away {retired} images. " +
                $"Inferred surface resizes {inferred}, uncertain or conflicting roles {unclearRoles}. " +
                $"Unresolved sampling {unknown}, protected or unsupported {protectedImages}, encoding errors {skipped}.");
        }

        internal static Texture2D Select(TextureMetrics metrics, Texture2D source, TextureQualitySettings quality,
            TextureMeaning meaning, bool resize, AlphaThresholds cutoff, BuildTarget target, out EncodingCost selected,
            TextureChannels channels = TextureChannels.All, SurfaceProfile profile = default, bool nativeOnly = false,
            float normalScale = 1f, bool fixedCutout = false)
        {
            selected = default;
            int max = 0;
            while (resize && max < 4 && max + 1 < source.mipmapCount &&
                (Math.Min(source.width, source.height) >> (max + 1)) >= 16) max++;
            bool blocks = !nativeOnly && NativeBlocks.Accepts(source, meaning, target);
            bool rgb = !nativeOnly && source.format == TextureFormat.DXT5 && target == BuildTarget.StandaloneWindows64 &&
                meaning != TextureMeaning.Normal && (channels & TextureChannels.Alpha) == 0;
            bool scalar = !nativeOnly && ScalarBlocks.Supports(source, channels, meaning, target);
            if (max == 0 && !blocks && !rgb && !scalar) return null;
            var features = metrics.Features(source, meaning, channels);
            bool refit = resize && BlendWeightRefit.Eligible(source,target,profile,features,nativeOnly);
            profile = profile.Classify(features);
            int limit = profile.Limit(source, quality, features);
            bool cutout = fixedCutout && resize && limit > 0 &&
                CutoutRefit.Eligible(source,target,profile,meaning,channels,cutoff,nativeOnly);
            if (nativeOnly)
            {
                max = Math.Min(max, limit);
                if (max == 0) return null;
            }
            if (source.format == TextureFormat.DXT1Crunched || source.format == TextureFormat.DXT5Crunched)
                return NativeBlocks.ResizeCrunch(metrics, source, Math.Min(max, limit), target,
                    quality, meaning, channels, cutoff, profile, out selected, refit);
            var chain = TextureMipChain.Read(source);
            if (chain == null) return null;
            int start = features.FirstLevel(quality, max);
            var bytes = Size(source);
            EncodingCost best = default;
            double bestScore = 1d;
            Texture2D winner = null;
            try
            {
                int winningMip = 0;
                void Consider(Texture2D candidate, int skip, bool unchangedTail, bool compactedMip = false)
                {
                    if (candidate == null) return;
                    try
                    {
                        long weight = Size(candidate);
                        if (weight >= bytes || (double)weight / bytes >= bestScore) return;
                        float risk = 0;
                        SurfaceProfile.OmittedLevels omitted = default;
                        int levels = unchangedTail ? skip : source.mipmapCount;
                        for (int i = 0; i < levels; i++)
                        {
                            var e = metrics.Error(source, candidate, meaning, i, Math.Max(i - skip, 0), cutoff,
                                channels, nativeHalfResolution: unchangedTail && skip == 1 && quality.AllowNativeHalfResolution);
                            if (i < skip && omitted.Reject(profile, quality, i, e.Outliers, e.Rms, e.LostBoundary)) return;
                            float step = e.Risk(quality, meaning);
                            // A compacted native mip competes with the accepted
                            // native copy of the same size. Compare both directly
                            // with the original. Every retained level must also
                            // pass the stricter block encoding test.
                            if ((unchangedTail || compactedMip) && i < skip && skip <= limit)
                                step = Mathf.Min(step, profile.Risk(quality, meaning, e, cutoff, i));
                            // The texture has one known attenuation before reconstructing Z.
                            // Recheck only the first native reduction, without stacking a UV
                            // density discount. Keep at least 80% of the original risk, so
                            // a low material coefficient cannot hide a large error.
                            if (i == 0 && unchangedTail && skip == 1 && limit >= 1 && step > 1f && step <= 1.25f &&
                                !nativeOnly && normalScale >= 0 && normalScale < 1 &&
                                meaning == TextureMeaning.Normal && profile.Role == SurfaceRole.Normal &&
                                profile.Projection(quality) == 1 && target == BuildTarget.StandaloneWindows64 &&
                                !source.isDataSRGB && (source.format == TextureFormat.DXT5 || source.format == TextureFormat.BC5))
                            {
                                var decoded = metrics.Error(source,candidate,meaning,0,0,cutoff,channels,normalScale: normalScale);
                                step = Mathf.Max(.8f*step,profile.Risk(quality,meaning,decoded,cutoff));
                            }
                            if (step > 1 && i == 0 && unchangedTail && skip <= limit &&
                                (refit && BlendWeightRefit.NearBoundary(e,quality,skip) ||
                                 cutout && skip == 1 && e.LosesCoverage(quality)))
                            {
                                // Assess also checks every omitted level and the
                                // altered top level. The rest are exact copies.
                                risk = NativeMipRefit.Assess(metrics,source,candidate,skip,quality,
                                    meaning,channels,cutoff,profile);
                                if (!(risk <= 1)) return;
                                break;
                            }
                            risk = Math.Max(risk, step);
                            if (!(risk <= 1)) return;
                        }
                        var score = new EncodingCost(weight, risk, 1f);
                        double rank = score.ImageScore(bytes, quality);
                        if (rank >= bestScore) return;
                        if (winner != null) Object.DestroyImmediate(winner);
                        winner = candidate;
                        candidate = null;
                        best = score;
                        bestScore = rank;
                        winningMip = unchangedTail ? skip : 0;
                    }
                    finally { if (candidate != null) Object.DestroyImmediate(candidate); }
                }
                if (rgb) Consider(chain.CopyRgb(), 0, true);
                // Search both sides of the estimate. Artist-authored mips
                // need not have monotone quality or monotone coverage.
                for (int i = 0; i <= max; i++)
                {
                    int level = (start + max + 1 - i) % (max + 1);
                    // Removing an unused BC3 alpha and selecting a native
                    // mip are compatible. Price the exact RGB copy at each
                    // resolution, including the single-block tail.
                    double estimate = (double)chain.RemainingBytes(level) / bytes;
                    if (level > 0 && (rgb ? estimate * .5 : estimate) < bestScore)
                    {
                        var compact = rgb ? chain.CopyRgb(level) : null;
                        Consider(compact ?? chain.CopyFrom(level), level, true);
                    }
                    if (blocks && (level == 0 || level == start))
                        Consider(NativeBlocks.Encode(source, chain, level, features.Opaque, target), level, false);
                }
                if (scalar)
                {
                    // Reuse the resolution selected from the original chain.
                    // Read directly from that source mip rather than encoding
                    // an already quantized candidate. Keep the full-size option.
                    var format = GraphicsFormatUtility.GetGraphicsFormat(TextureFormat.DXT1, source.isDataSRGB);
                    bool red = ScalarBlocks.SupportsRed(source, channels, meaning);
                    void CompareScalar(int firstLevel)
                    {
                        if ((double)Size(source, format, firstLevel) / bytes >= bestScore) return;
                        void TryEncode(bool redBlock)
                        {
                            try
                            {
                                var proposal = ScalarBlocks.Encode(source, channels, meaning, redBlock, firstLevel);
                                Consider(proposal, firstLevel, false, compactedMip: firstLevel > 0);
                            }
                            catch (Exception e) when (Recoverable(e)) { }
                        }
                        if (red) TryEncode(true);
                        TryEncode(false);
                    }
                    if (winningMip > 0) CompareScalar(winningMip);
                    CompareScalar(0);
                }
                selected = best;
                var answer = winner;
                winner = null;
                return answer;
            }
            finally { if (winner != null) Object.DestroyImmediate(winner); }
        }
    }
}
