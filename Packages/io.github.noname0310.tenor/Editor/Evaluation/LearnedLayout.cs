using System;
using System.Collections.Generic;
using Noname.AvatarTools.Materials;
using UnityEngine;

namespace Noname.AvatarTools.Tenor
{
    internal sealed class LearnedLayout : SamplingPlan
    {
        private readonly TextureMipChain basis;
        private readonly byte[] blocks;
        private readonly ColorModel[] signals;
        private LearnedLayout(Texture2D prototype, TextureMipChain chain, ColorModel[] signals,
            bool nonlinear, EncodingCost cost) : base(prototype, nonlinear ? "ReLU" : "Affine", cost)
        {
            basis = chain;
            this.signals = signals;
        }

        private LearnedLayout(Texture2D first, Texture2D candidate, ColorModel[] signals, EncodingCost cost)
            : base(first, "Joint colors", cost)
        {
            blocks = candidate.GetRawTextureData();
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
            ColorModel model, TextureQualitySettings quality, bool checkInterpolation = false)
        {
            float worst = 0;
            bool fractional = target.filterMode == FilterMode.Trilinear || target.anisoLevel > 1;
            for (int mip = 0; mip < basis.mipmapCount; mip++)
            {
                int count = model.Nonlinear || checkInterpolation
                    ? (fractional && mip + 1 < basis.mipmapCount ? 5 : 4) : 1;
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

        private const float LinearCost = .18f;
        private const float NonlinearCost = .76f;

        private sealed class Family
        {
            internal readonly IReadOnlyList<Texture2D> Images;
            internal readonly TextureMetrics Metrics;
            internal readonly TextureQualitySettings Quality;
            internal readonly long Budget;
            private readonly Vector4[][] samples, pyramid;

            internal Family(IReadOnlyList<Texture2D> images, TextureMetrics metrics, TextureQualitySettings quality, long budget)
            {
                Images = images;
                Metrics = metrics;
                Quality = quality;
                Budget = budget;
                samples = new Vector4[images.Count][];
                pyramid = new Vector4[images.Count][];
            }

            private Vector4[] Samples(int row) => samples[row] ??= Metrics.Samples(Images[row]);

            internal Vector4[] Training(int row)
            {
                if (pyramid[row] != null) return pyramid[row];
                var first = Samples(row);
                var tail = Metrics.SmallerMipSamples(Images[row]);
                if (tail.Length == 0) return pyramid[row] = first;
                var combined = new Vector4[first.Length + tail.Length];
                first.CopyTo(combined, 0);
                tail.CopyTo(combined, first.Length);
                return pyramid[row] = combined;
            }

            // Every existing-image decoder passes alpha through unchanged.
            // A sampled mismatch disqualifies the whole family before fitting.
            internal bool CompatibleAlpha()
            {
                var first = Samples(0);
                for (int j = 1; j < Images.Count; j++)
                {
                    var other = Samples(j);
                    for (int i = 0; i < first.Length; i++)
                        if (first[i].w != other[i].w) return false;
                }
                return true;
            }

            private readonly struct Fit
            {
                internal readonly ColorModel Model;
                internal readonly float Risk;
                internal Fit(ColorModel model, float risk) { Model = model; Risk = risk; }
            }

            private Fit Evaluate(int pivot, int row, bool nonlinear, bool perceptual)
            {
                float peak = .01f + Quality.ImageError * TextureError.PeakTolerance(TextureMeaning.Color);
                var model = perceptual
                    ? ColorModel.Fit(Training(pivot), Training(row), false, perceptual: true, peakLimit: peak)
                    : ColorModel.Fit(Samples(pivot), Samples(row), nonlinear, peakLimit: peak);
                if (model == null || model.TrainingError > .085) return new Fit(null, float.PositiveInfinity);
                return new Fit(model, Verify(Metrics, Images[row], Images[pivot], model, Quality,
                    checkInterpolation: perceptual));
            }

            internal LearnedLayout FromAnchor(int pivot, bool allowNonlinear, ref double limit)
            {
                int n = Images.Count;
                var anchor = Images[pivot];
                long bytes = TextureSelection.Size(anchor);
                float work = 1 + LinearCost * (n - 1);
                if (new EncodingCost(bytes, 0, work).Score(Budget, Quality) >= limit) return null;
                var linear = new Fit[n];
                var nonlinear = new Fit?[n];
                for (int row = 0; row < n; row++)
                {
                    if (row == pivot) continue;
                    var plain = Evaluate(pivot, row, false, false);
                    // The fit on mip zero remains a candidate. A dark trim or a
                    // small accent can need a different fit on the authored mips.
                    if (plain.Risk > 0)
                    {
                        var robust = Evaluate(pivot, row, false, true);
                        if (robust.Risk < plain.Risk) plain = robust;
                    }
                    linear[row] = plain;
                    if (!allowNonlinear && plain.Risk > 1) return null;
                }

                // At most three reconstructed images. A single hard colorway
                // need not impose a nonlinear decoder on the other rows.
                int bestMask = -1;
                var bestCost = default(EncodingCost);
                double best = limit;
                for (int mask = 0; mask < (allowNonlinear ? 1 << n : 1); mask++)
                {
                    if ((mask & (1 << pivot)) != 0) continue;
                    float time = work, risk = 0;
                    for (int row = 0; row < n; row++)
                    {
                        if ((mask & (1 << row)) != 0) time += NonlinearCost - LinearCost;
                        else risk = Math.Max(risk, linear[row].Risk);
                    }
                    if (new EncodingCost(bytes, risk, time).Score(Budget, Quality) >= best) continue;
                    for (int row = 0; row < n; row++)
                    {
                        if ((mask & (1 << row)) == 0) continue;
                        var fit = nonlinear[row] ??= Evaluate(pivot, row, true, false);
                        risk = Math.Max(risk, fit.Risk);
                    }
                    var cost = new EncodingCost(bytes, risk, time);
                    double score = cost.Score(Budget, Quality);
                    if (!(score < best)) continue;
                    best = score;
                    bestMask = mask;
                    bestCost = cost;
                }
                if (bestMask < 0) return null;
                var chain = TextureMipChain.Read(anchor);
                if (chain == null) return null;
                var signals = new ColorModel[n];
                for (int i = 0; i < n; i++)
                    signals[i] = ((bestMask & (1 << i)) == 0 ? linear[i] : nonlinear[i].Value).Model;
                limit = best;
                return new LearnedLayout(anchor, chain, signals, bestMask != 0, bestCost);
            }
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
            var family = new Family(sources, metrics, quality, budget);
            if (!family.CompatibleAlpha()) return null;
            LearnedLayout best = null;
            for (int pivot = 0; pivot < sources.Count; pivot++)
                best = family.FromAnchor(pivot, allowNonlinear, ref limit) ?? best;

            return sources.Count == 2 ? FromPair(family, limit) ?? best : best;
        }

        private static LearnedLayout FromPair(Family family, double limit)
        {
            var a = family.Images[0];
            var b = family.Images[1];
            if (!JointColorBasis.CanEncode(a, b)) return null;
            long bytes = TextureSelection.Size(a);
            EncodingCost Cost(float risk) => new(bytes, risk, 1 + 2 * LinearCost);
            bool BeatsIncumbent(float risk) => Cost(risk).Score(family.Budget, family.Quality) < limit;
            if (!BeatsIncumbent(0)) return null;
            var projection = JointColorBasis.Select(family.Training(0), family.Training(1), family.Quality);
            if (projection == null) return null;

            float coarse = CoarseRisk(family, projection);
            if (!BeatsIncumbent(coarse)) return null;
            var image = projection.Encode(a, b);
            if (image == null) return null;
            try
            {
                float error = Verify(family.Metrics, a, image, projection.Models[0], family.Quality, true);
                if (!BeatsIncumbent(error)) return null;
                error = Math.Max(error, Verify(family.Metrics, b, image, projection.Models[1], family.Quality, true));
                return BeatsIncumbent(error) ? new LearnedLayout(a, image, projection.Models, Cost(error)) : null;
            }
            finally { UnityEngine.Object.DestroyImmediate(image); }
        }

        // BC1 stores one selector per texel for both images. A coarse block
        // spanning unrelated details can fail even if the top mip is accurate.
        // A failed tail rules out this encoding. A pass still requires the full
        // check, including filtered samples. BC3 also needs the original alpha
        // chain, so avoid reading it twice and go directly to the full check.
        private static float CoarseRisk(Family family, JointColorBasis projection)
        {
            var a = family.Images[0];
            int size = Math.Max(a.width, a.height);
            if (a.format != TextureFormat.DXT1 || size < 512) return 0;

            int first = 0;
            while (first + 1 < a.mipmapCount && (size >> first) > 64) first++;
            int width = Math.Max(1, a.width >> first);
            int height = Math.Max(1, a.height >> first);
            if (first == 0 || (width & 3) != 0 || (height & 3) != 0) return 0;
            var tail = projection.Encode(a, family.Images[1], first);
            if (tail == null) return 0;
            try
            {
                float worst = 0;
                for (int mip = 0; mip < tail.mipmapCount; mip++)
                for (int row = 0; row < 2; row++)
                {
                    var check = family.Metrics.Reconstructed(family.Images[row], tail,
                        projection.Models[row], first + mip, Vector4.zero, mip);
                    if (check.PeakAlpha != 0) return float.PositiveInfinity;
                    worst = Math.Max(worst, check.Risk(family.Quality, TextureMeaning.Color));
                    if (!(worst <= 1)) return float.PositiveInfinity;
                }
                return worst;
            }
            finally { UnityEngine.Object.DestroyImmediate(tail); }
        }

        public override Texture2D CreateImage()
        {
            if (blocks != null)
                return Upload(Prototype.width, Prototype.height, Prototype.format, Prototype.mipmapCount, true, blocks);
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
