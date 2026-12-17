using System;
using System.Collections.Generic;
using Noname.AvatarTools.Materials;
using UnityEngine;

namespace Noname.AvatarTools.Tenor
{
    internal sealed class LearnedLayout : SamplingPlan
    {
        private readonly TextureMipChain basis;
        private readonly ColorModel[] signals;
        private LearnedLayout(Texture2D prototype, TextureMipChain chain, ColorModel[] signals,
            bool nonlinear, EncodingCost cost) : base(prototype, nonlinear ? "ReLU" : "Affine", cost)
        {
            basis = chain;
            this.signals = signals;
        }

        private static bool Supported(Texture2D image)
        {
            if (!image.isDataSRGB || image.width < 16 || image.height < 16 ||
                image.width > 8192 || image.height > 8192 || image.filterMode == FilterMode.Point)
                return false;
            switch (image.format)
            {
                case TextureFormat.RGB24: case TextureFormat.RGBA32: case TextureFormat.BGRA32:
                case TextureFormat.ARGB32: case TextureFormat.DXT1: case TextureFormat.DXT5:
                case TextureFormat.BC7: return true;
                default: return false;
            }
        }

        // Adjacent pixel centers and fractional LODs exercise the decoder
        // after hardware interpolation. The actual mip chain may be hand painted.
        private static float Verify(TextureMetrics metrics, Texture2D target, Texture2D basis,
            ColorModel model, TextureQualitySettings quality)
        {
            float worst = 0;
            bool fractional = target.filterMode == FilterMode.Trilinear || target.anisoLevel > 1;
            for (int mip = 0; mip < basis.mipmapCount; mip++)
            {
                int count = model.Nonlinear ? (fractional && mip + 1 < basis.mipmapCount ? 5 : 4) : 1;
                for (int i = 0; i < count; i++)
                {
                    var offset = i switch
                    {
                        0 => Vector4.zero,
                        1 => new Vector4(.5f,0,0,1),
                        2 => new Vector4(0,.5f,0,1),
                        3 => new Vector4(.5f,.5f,0,1),
                        _ => new Vector4(.25f,.25f,.5f,1)
                    };
                    var delta = metrics.Reconstructed(target, basis, model, mip, offset);
                    if (delta.PeakAlpha != 0) return float.PositiveInfinity;
                    worst = Math.Max(worst, delta.Risk(quality, TextureMeaning.Color));
                    if (!(worst <= 1)) return float.PositiveInfinity;
                }
            }
            return worst;
        }

        internal static LearnedLayout Plan(IReadOnlyList<Texture2D> sources, long budget,
            double limit, TextureQualitySettings quality, bool allowNonlinear, TextureMetrics metrics = null)
        {
            if (sources.Count < 2 || sources.Count > 4 || budget < 4096 ||
                QualitySettings.activeColorSpace != ColorSpace.Linear) return null;
            var first = sources[0];
            foreach (var image in sources)
                if (!Supported(image) || first.width != image.width || first.height != image.height ||
                    first.mipmapCount != image.mipmapCount || !SamplingPlanner.Compatible(first, image)) return null;
            using var local = metrics == null ? TextureMetrics.Create() : null;
            metrics ??= local;
            if (metrics == null) return null;
            var samples = new Vector4[sources.Count][];
            LearnedLayout best = null;
            for (int depth = 0; depth <= (allowNonlinear ? 1 : 0); depth++)
            {
                // Penalize per-row arithmetic at the same sample count.
                // Avoid deep networks or separate coefficient textures on a per-pixel path.
                bool hidden = depth > 0;
                float work = 1 + (hidden ? .76f : .18f) * (sources.Count - 1);
                for (int pivot = 0; pivot < sources.Count; pivot++)
                {
                    var anchor = sources[pivot];
                    long bytes = TextureSelection.Size(anchor);
                    if (new EncodingCost(bytes, 0, work).Score(budget, quality) >= limit) continue;
                    samples[pivot] ??= metrics.Samples(anchor);
                    var signals = new ColorModel[sources.Count];
                    bool good = true;
                    for (int j = 0; j < sources.Count; j++)
                    {
                        if (pivot == j) continue;
                        samples[j] ??= metrics.Samples(sources[j]);
                        var model = ColorModel.Fit(samples[pivot], samples[j], hidden);
                        if (model == null || model.TrainingError > .085) { good = false; break; }
                        signals[j] = model;
                    }
                    if (!good) continue;
                    float risk = 0;
                    for (int j = 0; j < signals.Length; j++)
                    {
                        if (signals[j] == null) continue;
                        risk = Math.Max(risk, Verify(metrics, sources[j], anchor, signals[j], quality));
                        if (!(risk <= 1)) break;
                    }
                    var cost = new EncodingCost(bytes, risk, work);
                    double score = cost.Score(budget, quality);
                    if (!(score < limit)) continue;
                    var chain = TextureMipChain.Read(anchor);
                    if (chain == null) continue;
                    limit = score;
                    best = new LearnedLayout(anchor, chain, signals, hidden, cost);
                }
            }
            return best;
        }

        public override Texture2D CreateImage()
        {
            var image = basis.CopyFrom(0);
            if (TextureMipChain.EnableStreaming(image, Prototype.streamingMipmapsPriority))
            {
                image.name = Prototype.name + " (TENOR " + Label + ")";
                return image;
            }
            UnityEngine.Object.DestroyImmediate(image);
            return null;
        }

        public override string EmitMethods(MaterialSampleSymbols names)
        {
            var values = new string[signals.Length];
            for (int i = 0; i < values.Length; i++) values[i] = signals[i]?.Expression() ?? "v";
            return NativeReads(names, "return " + Choose(names.ImageIndex, values) + ";");
        }
    }
}
