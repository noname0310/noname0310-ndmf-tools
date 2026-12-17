using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Noname.AvatarTools.Materials;
using UnityEngine;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.Tenor
{
    /// One candidate owns CPU data only. GPU and serialized objects are created
    /// after the renderer, vertex streams, and material rows have been checked.
    internal abstract class SamplingPlan : MaterialSampleEncoding
    {
        internal readonly EncodingCost Cost;
        internal readonly string Label;
        protected readonly Texture2D Prototype;
        protected SamplingPlan(Texture2D prototype, string label, EncodingCost cost)
        {
            Prototype = prototype;
            Label = label;
            Cost = cost;
        }

        protected Texture2D Upload(int width, int height, TextureFormat format, int levels, bool srgb, byte[] bytes)
        {
            return NativePlanes.Upload(Prototype, Label, width, height, format, levels, srgb, bytes.Length,
                t => t.LoadRawTextureData(bytes)) ??
                throw new InvalidOperationException("The generated texture layout or streaming settings are unsupported.");
        }

        // Arguments remain in the original sampling domain. This also
        // preserves custom transforms, MatCap projections and explicit LODs.
        protected static string NativeReads(MaterialSampleSymbols symbols, string decode)
        {
            var output = new StringBuilder();
            string Read(string method, string args, string extra) =>
                "float4 " + method + "(SamplerState s, float2 uv" + args + ") {\n" +
                "float4 v = " + symbols.Image + "." + method + "(s, uv" + extra + ");\n" + decode + "\n}\n";
            output.Append(Read("Sample", "", ""));
            output.Append(Read("SampleLevel", ", float lod", ", lod"));
            output.Append(Read("SampleBias", ", float bias", ", bias"));
            output.Append(Read("SampleGrad", ", float2 dx, float2 dy", ", dx, dy"));
            return output.ToString();
        }

        protected static string Choose(string index, IReadOnlyList<string> values)
        {
            var result = new StringBuilder();
            for (int i = 0; i < values.Count - 1; i++)
                result.Append(index).Append(" == ").Append(i).Append("u ? ").Append(values[i]).Append(" : ");
            return result.Append(values[values.Count - 1]).ToString();
        }
    }

    internal static class SamplingPlanner
    {
        // Coordinate math cannot change the hardware filter, anisotropy,
        // mip limits or bias. Keep separate bindings across sampler states.
        internal static bool Compatible(Texture2D a, Texture2D b) =>
            a != null && b != null && a.GetType() == typeof(Texture2D) && b.GetType() == typeof(Texture2D) &&
            a.filterMode == b.filterMode && a.anisoLevel == b.anisoLevel &&
            a.wrapModeU == b.wrapModeU && a.wrapModeV == b.wrapModeV && a.wrapModeW == b.wrapModeW &&
            a.mipMapBias.Equals(b.mipMapBias) && a.ignoreMipmapLimit == b.ignoreMipmapLimit &&
            a.streamingMipmaps == b.streamingMipmaps && a.streamingMipmapsPriority == b.streamingMipmapsPriority &&
            a.activeMipmapLimit == 0 && b.activeMipmapLimit == 0 && !a.vtOnly && !b.vtOnly &&
            (!a.streamingMipmaps || a.loadedMipmapLevel == 0 && b.loadedMipmapLevel == 0) &&
            string.IsNullOrEmpty(a.mipmapLimitGroup) && string.IsNullOrEmpty(b.mipmapLimitGroup) &&
            (a.mipmapCount > 1) == (b.mipmapCount > 1);

        internal static MaterialSampleEncoding Select(AvatarMaterialAnalysis analysis, Renderer renderer,
            MaterialSampler input, Func<Texture2D, bool> keep, TextureQualitySettings quality, bool lossy,
            ISet<Texture2D> noLossyPacking = null)
        {
            var images = input.Images;
            if (images.Count < 2 || images.Count > 8) return null;
            foreach (var t in images)
                if (!Compatible(images[0], t) || keep(t) || analysis.HasExternalReader(t)) return null;
            var rows = new HashSet<Material>(input.Materials);
            // Already-sized images can still share native blocks. Keep this
            // permission independent from the accumulated image error budget.
            bool allowSparse = lossy;
            lossy &= noLossyPacking == null || !images.Any(noLossyPacking.Contains);
            foreach (var m in rows)
            {
                var access = analysis.Sampling(m, input.Property);
                if (analysis.IsProtected(m) || analysis.MayChangeTexture(m, input.Property) ||
                    access == TextureSampling.Unknown) return null;
                if (access != TextureSampling.Filtered) allowSparse = false;
                // Normal maps can store a component in the alpha channel.
                // Generic color and scalar decoders have no angular error bound.
                int index = m.shader.FindPropertyIndex(input.Property);
                if (index < 0 || (m.shader.GetPropertyFlags(index) & ShaderPropertyFlags.Normal) != 0)
                    lossy = allowSparse = false;
            }

            // A duplicate of a still-live texture is additional memory. Charge
            // only for references that this particular draw can actually retire.
            var retired = new HashSet<Texture2D>(images);
            foreach (var slot in analysis.Textures())
                if (slot.Texture is Texture2D t && retired.Contains(t) &&
                    (slot.Property != input.Property || !rows.Contains(slot.Material) ||
                     analysis.Consumers(slot.Material).Any(r => r != renderer)))
                    retired.Remove(t);
            var masks = new Dictionary<Texture2D,TextureChannels>();
            foreach (var material in rows)
            {
                if (!(material.GetTexture(input.Property) is Texture2D image)) return null;
                masks.TryGetValue(image, out var previous);
                masks[image] = previous | analysis.SampledChannels(material, input.Property);
            }
            return Choose(images, retired.Sum(t => TextureSelection.Size(t)), quality, lossy,
                input.Strategy == MaterialMergeStrategy.MinimizeMaterialSlots,
                images.Select(t => masks.TryGetValue(t, out var mask) ? mask : TextureChannels.All).ToArray(),
                allowSparse: allowSparse);
        }

        internal static SamplingPlan Choose(IReadOnlyList<Texture2D> images, long budget,
            TextureQualitySettings quality, bool lossy, bool allowNonlinear = true,
            IReadOnlyList<TextureChannels> channels = null, TextureMetrics metrics = null, bool? allowSparse = null)
        {
            if (budget <= 0 || images.Count < 2 || images.Count > 8) return null;
            foreach (var image in images) if (!Compatible(images[0], image)) return null;
            double bestScore = 1;
            SamplingPlan best = null;
            void Consider(SamplingPlan candidate)
            {
                if (candidate == null) return;
                double score = candidate.Cost.Score(budget, quality);
                if (score < bestScore) { bestScore = score; best = candidate; }
            }

            Consider(ChannelLayout.Plan(images));
            if (lossy) Consider(MaskLayout.Plan(images, channels, budget, quality, bestScore, metrics));
            if (allowSparse ?? lossy) Consider(SparseLayout.Plan(images, budget, bestScore, quality, metrics));
            if (lossy) Consider(LearnedLayout.Plan(images, budget, bestScore, quality, allowNonlinear, metrics));
            return best;
        }
    }
}
