using System;
using System.Collections.Generic;
using System.Linq;
using Noname.AvatarTools.Materials;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Noname.AvatarTools.Tenor
{
    // The unit of allocation is a physical image across the whole build.
    // A renderer, shader, pass or material is never a partition key.
    internal sealed class TextureSharingPlan : IDisposable
    {
        internal sealed class Choice
        {
            internal Texture2D Original, Candidate;
            internal TextureChannels Channels;
            internal TextureMeaning Meaning;
            internal AlphaThresholds Thresholds;
            internal float Risk;
            internal bool Filtered;
            internal Texture2D Image => Candidate != null ? Candidate : Original;
        }

        internal sealed class Group
        {
            internal readonly List<Choice> Members = new();
            internal Texture2D Output;
            internal TextureChannels Channels;
            internal long Bytes;
            internal float MaxRisk;
            internal Group(Choice item)
            {
                Output = item.Image;
                Members.Add(item);
                Channels = item.Channels;
                Bytes = TextureSelection.Size(Output);
                MaxRisk = item.Risk;
            }
        }

        private readonly List<Choice> inputs = new();
        private readonly HashSet<Texture2D> owned = new();
        private readonly TextureMetrics metrics;
        private readonly TextureQualitySettings quality;
        private readonly bool lossy;
        internal TextureSharingPlan(TextureMetrics metrics, TextureQualitySettings quality, bool lossy)
        {
            this.metrics = metrics;
            this.quality = quality;
            this.lossy = lossy && metrics != null;
        }

        internal void Add(Choice item)
        {
            if (item.Candidate != null) owned.Add(item.Candidate);
            inputs.Add(item);
        }

        private static int Bits(TextureChannels channels)
        {
            int count = 0;
            for (int n = (int)channels; n != 0; n &= n - 1) count++;
            return count;
        }

        internal IEnumerable<Group> Solve(bool share)
        {
            if (!share)
            {
                foreach (var item in inputs) yield return new Group(item);
                yield break;
            }

            // The coarse index only reduces comparisons. NativePlanes checks
            // the complete sampler contract before any decision.
            foreach (var bucket in inputs.GroupBy(v => (v.Image.width, v.Image.height, v.Image.mipmapCount,
                         v.Image.isDataSRGB, v.Image.filterMode, v.Image.wrapModeU, v.Image.wrapModeV)))
            {
                var bins = new List<Group>();
                var signatures = new Dictionary<Texture2D, Vector4[]>();
                foreach (var item in bucket.OrderByDescending(t => Bits(t.Channels))
                             .ThenBy(t => TextureSelection.Size(t.Image)).ThenBy(t => t.Risk))
                {
                    Group group;
                    try { group = Find(bins, item, signatures); }
                    catch (Exception e) when (TextureSelection.Recoverable(e))
                    {
                        // One unreadable image or unavailable format must not
                        // prevent independent encodings from committing.
                        group = null;
                    }
                    if (group == null) bins.Add(new Group(item));
                    else
                    {
                        group.Channels |= item.Channels;
                        group.Members.Add(item);
                    }
                }
                foreach (var bin in bins) yield return bin;
            }
        }

        private Group Find(List<Group> bins, Choice item, Dictionary<Texture2D, Vector4[]> signatures)
        {
            var image = item.Image;
            foreach (var group in bins)
            {
                if (!NativePlanes.SameImage(group.Output, image)) continue;
                group.MaxRisk = Math.Max(group.MaxRisk, item.Risk);
                return group;
            }

            // An identical or visually interchangeable original is cheaper
            // than constructing another asset. Never infer A == C from two
            // approximate comparisons. Verify the final image against A.
            if (lossy && item.Filtered && item.Meaning != TextureMeaning.Normal)
            {
                var possible = new List<(Group Group, float Distance)>();
                foreach (var group in bins)
                {
                    var other = group.Output;
                    if (!NativePlanes.Compatible(image, other) || group.Members[0].Meaning != item.Meaning) continue;
                    float distance = Distance(image, other, item.Channels, signatures);
                    if (distance <= .02f) possible.Add((group, distance));
                }
                foreach (var pair in possible.OrderBy(p => p.Distance).Take(4))
                {
                    if (!Verify(item, pair.Group.Output, out float risk)) continue;
                    pair.Group.MaxRisk = Math.Max(pair.Group.MaxRisk, risk);
                    return pair.Group;
                }
            }

            // Composing disjoint lanes keeps all previously accepted samples
            // unchanged. Choose the arrangement with the largest net saving.
            Group best = null;
            Texture2D packed = null;
            long saved = 0;
            try
            {
                foreach (var group in bins)
                {
                    if ((group.Channels & item.Channels) != 0) continue;
                    var value = NativePlanes.Compose(group.Output, group.Channels, image, item.Channels);
                    if (value == null) continue;
                    long gain = group.Bytes + TextureSelection.Size(image) - TextureSelection.Size(value);
                    if (gain <= saved) { Object.DestroyImmediate(value); continue; }
                    if (packed != null) Object.DestroyImmediate(packed);
                    best = group;
                    packed = value;
                    saved = gain;
                }
                if (packed == null) return null;
                owned.Add(packed);
                best.Output = packed;
                best.Bytes = TextureSelection.Size(packed);
                best.MaxRisk = Math.Max(best.MaxRisk, item.Risk);
                packed = null;
                return best;
            }
            finally { if (packed != null) Object.DestroyImmediate(packed); }
        }

        // A compact stratified signature rejects implausible candidates only.
        // A single isolated mark can still veto the match in Verify.
        private float Distance(Texture2D a, Texture2D b, TextureChannels channels, Dictionary<Texture2D, Vector4[]> cache)
        {
            Vector4[] Small(Texture2D image)
            {
                if (cache.TryGetValue(image, out var old)) return old;
                var samples = metrics.Samples(image);
                var values = new Vector4[128];
                for (int i = 0; i < values.Length; i++) values[i] = samples[(i * 811 + 79) % samples.Length];
                cache.Add(image, values);
                return values;
            }
            var x = Small(a);
            var y = Small(b);
            float sum = 0;
            for (int i = 0; i < x.Length; i++)
            {
                float error = 0;
                for (int k = 0; k < 4; k++)
                    if (((int)channels & (1 << k)) != 0)
                        error = Mathf.Max(error, Mathf.Abs(x[i][k] - y[i][k]));
                sum += error * error;
                if (sum > x.Length * .02f * .02f) return float.PositiveInfinity;
            }
            return Mathf.Sqrt(sum / x.Length);
        }

        private bool Verify(Choice item, Texture2D candidate, out float risk)
        {
            risk = 0;
            var source = item.Original;
            int skip = source.mipmapCount - candidate.mipmapCount;
            if (skip < 0 || Mathf.Max(1, source.width >> skip) != candidate.width ||
                Mathf.Max(1, source.height >> skip) != candidate.height) return false;
            for (int i = 0; i < source.mipmapCount; i++)
            {
                var error = metrics.Error(source, candidate, item.Meaning, i, Math.Max(0, i - skip),
                    item.Thresholds, item.Channels);
                risk = Mathf.Max(risk, error.Risk(quality, item.Meaning));
                // Sharing must not turn one mask region into another.
                if (error.Coverage > 0 || item.Meaning == TextureMeaning.Data && error.Boundaries > 0 ||
                    !(risk <= Mathf.Max(.45f, item.Risk))) return false;
            }
            return true;
        }

        internal void Commit(MaterialTextureReplacements changes, bool share, out int encoded, out int removed, out long saved,
            Action<Texture2D> noLossyPacking = null)
        {
            int count = 0, retired = 0;
            long delta = 0;
            void Stage(Group group)
            {
                var originals = group.Members.Select(v => v.Original).ToArray();
                if (!changes.TryReplaceAll(originals, group.Output))
                {
                    if (originals.Length > 1)
                        foreach (var choice in group.Members) Stage(new Group(choice));
                    return;
                }
                owned.Remove(group.Output);
                if (group.MaxRisk > 0 || group.Members.Any(x => x.Meaning == TextureMeaning.Normal))
                    noLossyPacking?.Invoke(group.Output);
                long difference = originals.Sum(TextureSelection.Size) - group.Bytes;
                delta += difference;
                retired += originals.Length - 1;
                count += originals.Count(img => img != group.Output);
                if (originals.Length > 1)
                    changes.Report($"TENOR shared {originals.Length} images in {group.Output.name}, saved {difference} bytes, maximum error ratio {group.MaxRisk:F3}.");
                else
                {
                    var source = originals[0];
                    var result = group.Output;
                    changes.Report($"TENOR {source.name} {source.width}x{source.height} {source.format} to " +
                        $"{result.width}x{result.height} {result.format}, saved {difference} bytes, error ratio {group.MaxRisk:F3}.");
                }
            }

            foreach (var group in Solve(share)) Stage(group);
            encoded = count;
            removed = retired;
            saved = delta;
        }

        public void Dispose()
        {
            foreach (var image in owned)
                if (image != null) Object.DestroyImmediate(image);
            owned.Clear();
        }
    }
}
