using System;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Materials;
using UnityEngine;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.Tenor
{
    // Search the live output graph again after draw merging. Inputs are
    // partitioned by hardware state and storage, never by shader or slot.
    internal static class IndependentPacking
    {
        internal sealed class Input
        {
            internal Texture2D Texture;
            internal TextureChannels Channels;
            internal bool AllowLoss;
            internal bool ExplicitMip;
            internal bool AllowNativeAtlas;
            internal bool CanCrop => (AllowLoss || AllowNativeAtlas) && !ExplicitMip;
            internal long Bytes;
            private float[] pattern;
            internal bool IsMask;
            internal TextureActivity Activity;
            internal float[] Pattern(TextureMetrics metrics)
            {
                if (pattern != null) return pattern;
                var samples = metrics.Samples(Texture);
                var result = new float[128];
                float mean = 0;
                for (int i = 0; i < result.Length; i++)
                {
                    var a = samples[(i * 811 + 79) % samples.Length];
                    mean += result[i] = Vector4.Dot(a, new Vector4(.22f, .52f, .11f, .15f));
                }
                mean /= result.Length;
                float sum = 0;
                for (int i = 0; i < result.Length; i++)
                {
                    result[i] -= mean;
                    sum += result[i] * result[i];
                }
                float scale = 1f / Mathf.Sqrt(Mathf.Max(sum, 1e-10f));
                for (int i = 0; i < result.Length; i++) result[i] *= scale;
                return pattern = result;
            }
        }

        internal readonly struct Offer
        {
            internal readonly Texture2D[] Images;
            internal readonly SamplingPlan Plan;
            internal readonly double Benefit;
            internal Offer(Texture2D[] images, SamplingPlan plan, long bytes, TextureQualitySettings quality,
                IReadOnlyList<Input> group = null)
            {
                Images = images;
                Plan = plan;
                double separation = group == null ? 0 : TextureActivity.Separation(group, t => t.Activity, t => t.Bytes);
                Benefit = (1 - plan.Cost.Score(bytes, quality)) * bytes * (1 - .12 * separation);
            }
        }

        internal static void Apply(AvatarMaterialAnalysis analysis, MaterialTexturePacking packing, TextureQualitySettings quality,
            bool lossy, ISet<Texture2D> noLossyPacking)
        {
            var inputs = new List<Input>();
            foreach (var users in analysis.Textures().Where(u => u.Texture is Texture2D).GroupBy(u => (Texture2D)u.Texture))
            {
                var t = users.Key;
                if (t.width > 8192 || t.height > 8192 || t.width < 8 || t.height < 8 ||
                    t.filterMode == FilterMode.Point) continue;
                long available = packing.ReclaimableBytes(t);
                if (available == 0) continue;
                var item = new Input { Texture = t, Bytes = available, AllowNativeAtlas = lossy,
                    AllowLoss = lossy && !noLossyPacking.Contains(t) };
                item.Activity = new TextureActivity(users.SelectMany(u => analysis.Consumers(u.Material))
                    .Select(analysis.ActivationGroup));
                foreach (var use in users)
                {
                    item.Channels |= analysis.SampledChannels(use.Material, use.Property);
                    item.ExplicitMip |= analysis.Sampling(use.Material, use.Property) == TextureSampling.ExplicitMip;
                    var shader = use.Material.shader;
                    int index = shader.FindPropertyIndex(use.Property);
                    if (index < 0 || (shader.GetPropertyFlags(index) & ShaderPropertyFlags.Normal) != 0)
                        item.AllowLoss = item.AllowNativeAtlas = false;
                }
                inputs.Add(item);
            }
            if (inputs.Count == 0) return;
            foreach (var offer in Select(inputs, quality, packing.Report, allowSingles: true))
                packing.TryPack(offer.Images, offer.Plan);
        }

        // A draw may contain an implicit default or textures that must
        // retain their sampler. Search the remaining inputs with the same
        // cost model. Only count images that this draw can retire entirely.
        internal static IReadOnlyList<MaterialSampleSubset> ForDraw(AvatarMaterialAnalysis analysis, Renderer renderer,
            MaterialSampler input, Func<Texture2D,bool> keep, TextureQualitySettings quality, bool lossy,
            ISet<Texture2D> noLossyPacking)
        {
            if (input.Strategy != MaterialMergeStrategy.MinimizeMaterialSlots || input.Images.Count < 3) return null;
            var rows = new HashSet<Material>(input.Materials);
            var candidates = new Dictionary<Texture2D,Input>();
            foreach (var image in input.Images)
            {
                if (image == null || image.width > 8192 || image.height > 8192 ||
                    image.width < 8 || image.height < 8 || image.filterMode == FilterMode.Point ||
                    keep(image) || analysis.HasExternalReader(image)) continue;
                candidates.Add(image, new Input
                {
                    Texture = image,
                    Bytes = TextureSelection.Size(image),
                    AllowNativeAtlas = lossy, AllowLoss = lossy && noLossyPacking?.Contains(image) != true
                });
            }
            if (candidates.Count < 2) return null;
            foreach (var use in analysis.Textures())
            {
                if (!(use.Texture is Texture2D image) || !candidates.TryGetValue(image, out var item)) continue;
                var material = use.Material;
                if (use.Property != input.Property || !rows.Contains(material) || analysis.IsProtected(material) ||
                    analysis.MayChangeTexture(material, use.Property) || analysis.Consumers(material).Any(r => r != renderer))
                {
                    candidates.Remove(image);
                    continue;
                }
                var sampling = analysis.Sampling(material, use.Property);
                if (sampling == TextureSampling.Unknown)
                {
                    candidates.Remove(image);
                    continue;
                }
                item.ExplicitMip |= sampling == TextureSampling.ExplicitMip;
                item.Channels |= analysis.SampledChannels(material, use.Property);
                int index = material.shader.FindPropertyIndex(use.Property);
                if (index < 0 || (material.shader.GetPropertyFlags(index) & ShaderPropertyFlags.Normal) != 0)
                    item.AllowLoss = item.AllowNativeAtlas = false;
            }
            var inputs = candidates.Values.Where(item => item.Channels != TextureChannels.None).ToList();
            if (inputs.Count < 2) return null;
            return Select(inputs, quality, subsetOf: input.Images.Count)
                .Select(offer => new MaterialSampleSubset(offer.Images, offer.Plan)).ToArray();
        }

        // The signature only prioritizes experiments. The winning decoder
        // must satisfy the ordinary per-texel and per-mip checks.
        private static float Similarity(Input a, Input b, TextureMetrics metrics)
        {
            if (a.IsMask && b.IsMask) return 2;
            if (metrics == null || !a.AllowLoss || !b.AllowLoss) return 0;
            var x = a.Pattern(metrics);
            var y = b.Pattern(metrics);
            float sum = 0;
            for (int i = 0; i < x.Length; i++) sum += x[i] * y[i];
            return Mathf.Abs(sum);
        }

        internal static IEnumerable<Offer> Select(List<Input> inputs, TextureQualitySettings quality, Action<string> report = null,
            int subsetOf = 0, bool allowSingles = false)
        {
            using var metrics = inputs.Any(i => i.AllowLoss || i.CanCrop) ? TextureMetrics.Create(cacheInputSamples: true) : null;
            var buckets = inputs.GroupBy(t => (t.Texture.isDataSRGB, t.Texture.filterMode, t.Texture.anisoLevel,
                t.Texture.wrapModeU, t.Texture.wrapModeV, t.Texture.ignoreMipmapLimit, t.Texture.streamingMipmaps,
                t.Texture.streamingMipmapsPriority, t.Texture.mipMapBias));
            foreach (var bucket in buckets)
            {
                var ordered = bucket.OrderByDescending(t => t.Bytes).ThenBy(t => t.Activity.First).ToArray();
                if (ordered.Length < 2 && !allowSingles) continue;
                var offers = new List<Offer>();
                var survey = metrics == null ? null : new SparseLayout.Survey(metrics);
                int failures = 0;
                foreach (var item in ordered)
                {
                    item.IsMask = false;
                    if (!item.AllowLoss || metrics == null) continue;
                    try
                    {
                        item.IsMask = MaskLayout.Lane(item.Channels) >= 0 ||
                            MaskLayout.Scalar(metrics.Samples(item.Texture), item.Channels, quality);
                    }
                    catch (Exception e) when (TextureSelection.Recoverable(e))
                    {
                        if (++failures <= 3) report?.Invoke("TENOR retained " + item.Texture.name + ". " + e.Message);
                    }
                }
                for (int i = 0; i < ordered.Length - (allowSingles ? 0 : 1); i++)
                {
                    var item = ordered[i];
                    try
                    {
                        var next = new List<(Input Input,float Score)>();
                        var sparse = new List<Input>(3);
                        var first = item.Texture;
                        if (allowSingles && survey != null && item.CanCrop)
                        {
                            var source = new[] { first };
                            var single = SparseLayout.Plan(source, item.Bytes, 1, quality, survey: survey);
                            if (single != null) offers.Add(new Offer(source, single, item.Bytes, quality));
                        }
                        for (int j = i + 1; j < ordered.Length; j++)
                        {
                            var other = ordered[j];
                            var second = other.Texture;
                            if (!SamplingPlanner.Compatible(first, second)) continue;
                            if (survey != null && item.CanCrop &&
                                other.CanCrop && sparse.Count < 3 &&
                                survey.Match(first, second)) sparse.Add(other);
                            if (first.width != second.width || first.height != second.height ||
                                first.mipmapCount != second.mipmapCount) continue;
                            bool mask = item.IsMask && other.IsMask;
                            bool raw = first.format == TextureFormat.RGBA32 || first.format == TextureFormat.RGB24 ||
                                first.format == TextureFormat.R8 || first.format == TextureFormat.RG16 ||
                                first.format == TextureFormat.BGRA32 || first.format == TextureFormat.ARGB32;
                            if (!raw && !mask && (!first.isDataSRGB || !item.AllowLoss || !other.AllowLoss)) continue;
                            float score = Similarity(item, other, metrics);
                            if (mask || raw || score >= .7f) next.Add((other, score));
                        }
                        // Only count geometrically eligible peers toward the
                        // search limit. Large images with unrelated backgrounds
                        // must not hide recoverable sparse decals later on.
                        foreach (var group in Groups(item, sparse))
                        {
                            var pages = group.Select(t => t.Texture).ToArray();
                            long bytes = group.Sum(t => t.Bytes);
                            var crop = SparseLayout.Plan(pages, bytes, 1, quality, survey: survey);
                            if (crop != null) offers.Add(new Offer(pages, crop, bytes, quality, group));
                        }
                        var peers = next.OrderByDescending(p => p.Score - .06 * item.Activity.Distance(p.Input.Activity))
                            .Take(3).Select(p => p.Input).ToArray();
                        foreach (var group in Groups(item, peers))
                        {
                            long bytes = group.Sum(t => t.Bytes);
                            var images = group.Select(t => t.Texture).ToArray();
                            var channels = group.Select(t => t.Channels).ToArray();
                            var plan = SamplingPlanner.Choose(images, bytes, quality,
                                metrics != null && group.All(t => t.AllowLoss), true, channels, metrics, false);
                            if (plan != null) offers.Add(new Offer(images, plan, bytes, quality, group));
                        }
                    }
                    catch (Exception e) when (TextureSelection.Recoverable(e))
                    {
                        if (++failures <= 3) report?.Invoke("TENOR retained " + item.Texture.name + ". " + e.Message);
                    }
                }
                // A property can use several independent pages. Reserve
                // disjoint sets and leave native/default rows where they are.
                if (subsetOf > 0) offers.RemoveAll(offer => offer.Images.Length >= subsetOf);
                foreach (var offer in Allocate(offers)) yield return offer;
            }
        }

        // At most seven proposals per family and anchor. A rejected four-way
        // block never vetoes a smaller independent pair.
        private static IEnumerable<List<Input>> Groups(Input first, IReadOnlyList<Input> peers)
        {
            for (int n = 1; n < 1 << peers.Count; n++)
            {
                var group = new List<Input>(4) { first };
                for (int k = 0; k < peers.Count; k++)
                    if ((n & 1 << k) != 0) group.Add(peers[k]);
                yield return group;
            }
        }

        // Offers can overlap. Resolve independent connected components
        // separately, so two good pairs can beat a locally attractive triple.
        // The search is exact on the proposed sets for small components.
        internal static IEnumerable<Offer> Allocate(List<Offer> offers)
        {
            var candidates = offers.Where(o => o.Benefit > 0).OrderByDescending(o => o.Benefit).ToArray();
            var users = new Dictionary<Texture2D,List<int>>();
            for (int i = 0; i < candidates.Length; i++)
            foreach (var image in candidates[i].Images)
            {
                if (!users.TryGetValue(image, out var entries)) users.Add(image, entries = new List<int>());
                entries.Add(i);
            }
            var seen = new bool[candidates.Length];
            for (int i = 0; i < seen.Length; i++)
            {
                if (seen[i]) continue;
                var group = new List<int> { i };
                var ids = new Dictionary<Texture2D,int>();
                seen[i] = true;
                for (int j = 0; j < group.Count; j++)
                foreach (var image in candidates[group[j]].Images)
                {
                    if (!ids.TryAdd(image, ids.Count)) continue;
                    foreach (int other in users[image])
                    {
                        if (seen[other]) continue;
                        group.Add(other);
                        seen[other] = true;
                    }
                }

                if (ids.Count > 18)
                {
                    // Bound memory and work on pathological overlap graphs.
                    var greedy = new HashSet<Texture2D>();
                    group.Sort();
                    foreach (int index in group)
                    {
                        var candidate = candidates[index];
                        if (candidate.Images.Any(greedy.Contains)) continue;
                        greedy.UnionWith(candidate.Images);
                        yield return candidate;
                    }
                    continue;
                }

                var choices = new List<(int Index,int Mask)>[ids.Count];
                foreach (int index in group)
                {
                    int mask = 0;
                    foreach (var image in candidates[index].Images) mask |= 1 << ids[image];
                    foreach (var image in candidates[index].Images)
                        (choices[ids[image]] ??= new List<(int,int)>()).Add((index,mask));
                }
                var solved = new Dictionary<int,(double Benefit,int Pick,int Next)>();
                double Best(int free)
                {
                    if (free == 0) return 0;
                    if (solved.TryGetValue(free, out var entry)) return entry.Benefit;
                    int bit = 0;
                    while ((free & 1 << bit) == 0) bit++;
                    int next = free & (free - 1), pick = -1;
                    double best = Best(next);
                    foreach (var option in choices[bit])
                    {
                        if ((option.Mask & free) != option.Mask) continue;
                        double value = candidates[option.Index].Benefit + Best(free ^ option.Mask);
                        if (!(value > best)) continue;
                        next = free ^ option.Mask;
                        pick = option.Index;
                        best = value;
                    }
                    solved.Add(free, (best,pick,next));
                    return best;
                }
                int left = (1 << ids.Count) - 1;
                Best(left);
                while (left != 0)
                {
                    var match = solved[left];
                    if (match.Pick >= 0) yield return candidates[match.Pick];
                    left = match.Next;
                }
            }
        }
    }
}
