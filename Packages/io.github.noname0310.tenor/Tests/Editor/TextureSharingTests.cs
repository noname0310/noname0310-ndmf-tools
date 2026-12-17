using System;
using System.Linq;
using Noname.AvatarTools.Materials;
using NUnit.Framework;
using UnityEngine;

namespace Noname.AvatarTools.Tenor.Tests
{
    internal sealed partial class TextureMetricsTests
    {
        private static TextureSharingPlan.Choice Input(Texture2D image, TextureChannels channels = TextureChannels.All) =>
            new() { Original = image, Channels = channels, Meaning = TextureMeaning.Data, Thresholds = .5f, Filtered = true };

        [TestCase(false, 2)]
        [TestCase(true, 3)]
        [TestCase(true, 4)]
        public void PackMasksPreservesAuthoredMipLevelsAndHardwareColorSpace(bool srgb, int count)
        {
            var images = new[]
            {
                Make(64,64,(x,y)=>x < 32 ? Color.white : Color.black,!srgb),
                Make(64,64,(x,y)=>y >= 32 ? Color.white : Color.black,!srgb),
                Make(64,64,(x,y)=>x < 32 && y < 32 ? Color.white : Color.black,!srgb),
                Make(64,64,(x,y)=>x >= 32 && y < 32 ? Color.white : Color.black,!srgb)
            }.Take(count).ToArray();
            var channels = new [] { TextureChannels.Blue,TextureChannels.Red,TextureChannels.Green,TextureChannels.Red };
            images[1].SetPixel(0,0,Color.black,images[1].mipmapCount-1);
            images[1].Apply(false);
            long budget = images.Sum(TextureSelection.Size);
            var plan = MaskLayout.Plan(images,channels.Take(count).ToArray(),budget,TextureQuality.Balanced,1,metrics);
            Assert.That(plan, Is.Not.Null);
            var output = Own(plan.CreateImage());
            Assert.That(output.isDataSRGB, Is.EqualTo(srgb));
            Assert.That(output.streamingMipmaps, Is.True);
            Assert.That(TextureSelection.Size(output), Is.EqualTo(plan.Cost.Bytes).And.LessThan(budget));
            for (int i = 0; i < count; i++)
            for (int j = 0; j < images[i].mipmapCount; j++)
                Assert.That(metrics.CompareMask(images[i],output,channels[i],i,j)
                    .Risk(TextureQuality.Balanced,TextureMeaning.Data),Is.LessThanOrEqualTo(1));
            Assert.That(MaskLayout.Plan(images,channels.Take(count).ToArray(),plan.Cost.Bytes,TextureQuality.Balanced),Is.Null);
            channels[0] = TextureChannels.Green | TextureChannels.Alpha;
            Assert.That(MaskLayout.Plan(images,channels.Take(count).ToArray(),budget,TextureQuality.Balanced),Is.Null);
        }

        [Test]
        public void IndependentMaskPackingKeepsTheBestValidSubset()
        {
            var a = Make(64,64,(x,y)=>x >= 32 ? Color.white : Color.black);
            var b = Make(64,64,(x,y)=>y >= 32 ? Color.white : Color.black);
            var c = Make(64,64,(x,y)=>new Color(x/64f, y/64f, ((x^y)%64)/64f, ((x+y)%64)/64f));
            IndependentPacking.Input Use(Texture2D value, TextureChannels channels) => new()
            {
                Texture = value, AllowLoss = true, Channels = channels, Bytes = TextureSelection.Size(value)
            };
            var inputs = new[] { Use(a,TextureChannels.Rgb), Use(b,TextureChannels.Red),
                Use(c,TextureChannels.All) }.ToList();
            var proposals = IndependentPacking.Select(inputs, TextureQuality.Balanced).ToArray();
            Assert.That(proposals, Has.Length.EqualTo(1));
            CollectionAssert.AreEquivalent(new[] {a,b},proposals[0].Images);
            Assert.That(proposals[0].Plan, Is.TypeOf<MaskLayout>());
            inputs[0].AllowLoss = false;
            Assert.That(IndependentPacking.Select(inputs,TextureQuality.Balanced).Any(o => o.Plan is MaskLayout),Is.False);
        }

        [Test]
        public void MixedDrawLeavesUnselectedBindingsAndCountsOnlyReleasedImages()
        {
            var inputs = Enumerable.Range(0, 3).Select(i =>
            {
                var image = Make(64, 64, (x, y) => ((x >> (i + 2)) + y / 8) % 2 == 0 ? Color.black : Color.white);
                return new IndependentPacking.Input
                {
                    Texture = image, Channels = TextureChannels.Red, AllowLoss = true, Bytes = TextureSelection.Size(image)
                };
            }).ToList();
            // A fourth binding supplied by the shader does not contribute to the memory budget.
            var missing = IndependentPacking.Select(inputs, TextureQuality.Balanced, subsetOf: 4).ToArray();
            Assert.That(missing.Any(o => o.Images.Length == 3), Is.True);
            var mixed = IndependentPacking.Select(inputs, TextureQuality.Balanced, subsetOf: 3).ToArray();
            Assert.That(mixed, Is.Not.Empty);
            foreach (var offer in mixed)
            {
                Assert.That(offer.Images, Has.Length.EqualTo(2));
                long bytes = offer.Images.Sum(TextureSelection.Size);
                Assert.That(offer.Benefit, Is.Positive.And.LessThanOrEqualTo(bytes - offer.Plan.Cost.Bytes + .001));
            }
            Assert.That(IndependentPacking.Select(inputs, TextureQuality.Balanced, subsetOf: 2), Is.Empty);
        }

        [Test]
        public void MultipleOverlappingPackingOffersChooseTheHighestCombinedBenefit()
        {
            var images = Enumerable.Range(0, 8).Select(i => Make(32,32,(_,__)=>Color.black)).ToArray();
            var plan = ChannelLayout.Plan(images.Take(2).ToArray());
            Assert.That(plan,Is.Not.Null);
            IndependentPacking.Offer Offer(long benefit, params int[] chosen) =>
                new(chosen.Select(i=>images[i]).ToArray(),plan,plan.Cost.Bytes + benefit,TextureQuality.High);
            var options = new[] { Offer(130,0,1,2), Offer(90,0,1), Offer(80,2,3), Offer(7,4,5) }.ToList();
            var chosen = IndependentPacking.Allocate(options).ToArray();
            Assert.That(chosen.Sum(o=>o.Benefit),Is.EqualTo(177).Within(.001));
            Assert.That(chosen.SelectMany(o=>o.Images).Distinct().Count(),Is.EqualTo(6));
            var random = new System.Random(4882);
            for (int n = 0; n < 25; n++)
            {
                options.Clear();
                for (int i = 0; i < 9; i++)
                {
                    var indices = Enumerable.Range(0,images.Length).OrderBy(_=>random.Next()).Take(random.Next(2,5));
                    options.Add(Offer(random.Next(1,100),indices.ToArray()));
                }
                double best = 0;
                for (int mask = 1; mask < 1 << options.Count; mask++)
                {
                    var combination = options.Where((o,i)=>(mask & 1 << i)!=0).ToArray();
                    var all = combination.SelectMany(o=>o.Images).ToArray();
                    if (all.Distinct().Count()==all.Length)
                        best = Math.Max(best,combination.Sum(o=>o.Benefit));
                }
                Assert.That(IndependentPacking.Allocate(options).Sum(o=>o.Benefit),Is.EqualTo(best).Within(.001));
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void GlobalShareJoinsDifferentPlanesWithoutChangingRawSamples(bool enable)
        {
            using var plan = new TextureSharingPlan(metrics, TextureQuality.Balanced, false);
            var a = Make(64,32,(x,y) => new Color(y/32f,.7f,x/64f,1));
            var b = Make(64,32,(x,y) => new Color(.3f,x/64f,0,(x+y)/96f));
            plan.Add(Input(a,TextureChannels.Red | TextureChannels.Blue));
            plan.Add(Input(b,TextureChannels.Green | TextureChannels.Alpha));
            var groups = plan.Solve(enable).ToArray();
            Assert.That(groups.Length, Is.EqualTo(enable ? 1 : 2));
            if (!enable) return;
            var packed = groups[0].Output;
            Assert.That(packed.streamingMipmaps);
            var data = packed.GetRawTextureData();
            var left = a.GetRawTextureData();
            var right = b.GetRawTextureData();
            Assert.That(data.Length, Is.EqualTo(left.Length));
            for (int i = 0; i < data.Length; i++) Assert.That(data[i], Is.EqualTo(i % 2 == 0 ? left[i] : right[i]));
        }

        [Test]
        public void IndependentChannelRiskSkipsOnlyUnobservedComponents()
        {
            var a = Make(64,64,(x,y) => new Color(x/64f, 1, 0, 1));
            var b = Make(64,64,(x,y) => new Color(x/64f, 0, 0, 0));
            var error = metrics.Error(a,b,TextureMeaning.Data,0,0,.5f,TextureChannels.Red);
            Assert.That(error.Risk(TextureQuality.Balanced,TextureMeaning.Data), Is.LessThan(.001f));
            Assert.That(metrics.Error(a,b,TextureMeaning.Data,0,0,.5f).Risk(TextureQuality.Balanced,TextureMeaning.Data), Is.GreaterThan(1));
        }

        [TestCase(true, false, false, false, 1)]
        [TestCase(false, false, false, false, 2)]
        [TestCase(true, true, false, false, 2)]
        [TestCase(true, false, true, false, 2)]
        [TestCase(true, false, false, true, 2)]
        public void GlobalReuseChecksEveryMipAndDoesNotLoseIsolatedMarks(bool lossy, bool spot,
            bool tail, bool wrap, int expected)
        {
            using var plan = new TextureSharingPlan(metrics,TextureQuality.Balanced,lossy);
            var a = Make(256,256,(x,y) => new Color(.21f,.2f,.2f,1));
            var b = Make(256,256,(x,y) => spot && x == 47 && y == 82 ? Color.white : new Color(.215f,.2f,.2f,1));
            if (tail) { b.SetPixel(0,0,Color.white,b.mipmapCount - 1); b.Apply(false); }
            if (wrap) b.wrapModeU = TextureWrapMode.Clamp;
            plan.Add(Input(a));
            plan.Add(Input(b));
            Assert.That(plan.Solve(true).Count(), Is.EqualTo(expected));
        }

        [Test]
        public void SharingKeepsExactDuplicatesButRejectsTransitiveLoss()
        {
            using var plan = new TextureSharingPlan(metrics, TextureQuality.Balanced, true);
            var a = Make(32,32,(x,y) => new Color(21/255f,.4f,.2f,1));
            var b = Make(32,32,(x,y) => new Color(22/255f,.4f,.2f,1));
            var c = Make(32,32,(x,y) => new Color(23/255f,.4f,.2f,1));
            var d = Own(UnityEngine.Object.Instantiate(a));
            plan.Add(Input(a)); plan.Add(Input(b)); plan.Add(Input(c)); plan.Add(Input(d));
            var result = plan.Solve(true).ToArray();
            Assert.That(result.Length, Is.EqualTo(2));
            Assert.That(result[0].Members.Count, Is.EqualTo(3));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void PlanePackCanKeepColorAndMaskBlocksByteExact(bool masks)
        {
            TextureFormat format = masks ? TextureFormat.BC5 : TextureFormat.DXT5;
            if (!SystemInfo.SupportsTextureFormat(format)) Assert.Ignore("Requires native blocks.");
            var a = Own(new Texture2D(64,64,format,true,true));
            var b = Own(new Texture2D(64,64,format,true,true));
            byte[] first = new byte[a.GetRawTextureData().Length];
            byte[] second = new byte[first.Length];
            new System.Random(60).NextBytes(first); new System.Random(75).NextBytes(second);
            a.LoadRawTextureData(first); a.Apply(false);
            b.LoadRawTextureData(second); b.Apply(false);
            TextureChannels left = masks ? TextureChannels.Red : TextureChannels.Rgb;
            TextureChannels right = masks ? TextureChannels.Green : TextureChannels.Alpha;
            var output = Own(NativePlanes.Compose(b,right,a,left));
            Assert.That(output, Is.Not.Null);
            var actual = output.GetRawTextureData();
            for (int i = 0; i < actual.Length; i++)
                Assert.That(actual[i], Is.EqualTo((i % 16 < 8) == masks ? first[i] : second[i]));
            Assert.That(NativePlanes.Compose(a, left, b, left), Is.Null);
            Assert.That(NativePlanes.Compose(a, left, b, TextureChannels.All), Is.Null);
        }
    }
}
