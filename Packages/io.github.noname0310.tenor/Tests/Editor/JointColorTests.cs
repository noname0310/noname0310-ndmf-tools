using System;
using System.Linq;
using Noname.AvatarTools.Materials;
using NUnit.Framework;
using UnityEngine;

namespace Noname.AvatarTools.Tenor.Tests
{
    internal sealed partial class TextureMetricsTests
    {
        [Test]
        public void TrainingGridsRespectAuthoredRectangularMipsAndRestoreLevelZero()
        {
            var image = Own(new Texture2D(128, 32, TextureFormat.RGBA32, true, true));
            for (int mip = 0; mip < image.mipmapCount; mip++)
            {
                int size = Math.Max(1, image.width >> mip) * Math.Max(1, image.height >> mip);
                var color = new Color32((byte)(3 + 29 * mip), 13, 0, 255);
                image.SetPixels32(Enumerable.Repeat(color, size).ToArray(), mip);
            }
            image.Apply(false);
            var tail = metrics.SmallerMipSamples(image);
            Assert.That(tail.Length, Is.EqualTo(256 * (image.mipmapCount - 1)));
            for (int i = 0; i < tail.Length; i++)
                Assert.That(tail[i].x, Is.EqualTo((3 + 29 * (1 + i / 256)) / 255f).Within(.0001f));
            var top = metrics.Samples(image);
            Assert.That(top.Length, Is.EqualTo(4096));
            Assert.That(top.All(v => Mathf.Abs(v.x - 3 / 255f) < .0001f), Is.True);

            using var cached = TextureMetrics.Create(cacheInputSamples: true);
            Assert.That(cached.SmallerMipSamples(image), Is.EqualTo(tail));
            Assert.That(cached.Samples(image), Is.EqualTo(top));
            var single = Own(new Texture2D(64, 64, TextureFormat.RGBA32, false, true));
            Assert.That(cached.SmallerMipSamples(single), Is.Empty);
        }

        [Test]
        public void AffineFitCanUseAnIndependentColorVisibleOnlyInSmallerMips()
        {
            RequireD3D();
            if (QualitySettings.activeColorSpace != ColorSpace.Linear) Assert.Ignore("Linear editor required.");
            var a = Make(128, 128, (x,y) => Color.red, false);
            var b = Make(128, 128, (x,y) => Color.red, false);
            for (int i = 1; i < a.mipmapCount; i++)
            {
                int pixels = (128 >> i) * (128 >> i);
                a.SetPixels32(Enumerable.Repeat((Color32)Color.green, pixels).ToArray(), i);
                b.SetPixels32(Enumerable.Repeat((Color32)Color.blue, pixels).ToArray(), i);
            }
            a.Apply(false);
            b.Apply(false);
            var plan = LearnedLayout.Plan(new[] { a, b }, TextureSelection.Size(a) * 2, 1,
                TextureQuality.High, false, metrics);
            Assert.That(plan, Is.Not.Null);
            Assert.That(plan.Label, Is.EqualTo("Affine"));
            var reader = TestDecoder(plan, Own(plan.CreateImage()));
            CompareOnGpu(reader, a, 0, .005f);
            CompareOnGpu(reader, b, 1, .005f);
        }

        [Test]
        public void OnlyTheVariantThatNeedsANonlinearCurvePaysForIt()
        {
            RequireD3D();
            if (QualitySettings.activeColorSpace != ColorSpace.Linear) Assert.Ignore("Linear editor required.");
            // A non-tileable gradient, a channel swap and a bend at the
            // second quintile. The smallest mips also use this mapping.
            Texture2D Ramp(int mode)
            {
                var image = Own(new Texture2D(128, 64, TextureFormat.RGBA32, true, false));
                image.anisoLevel = 1;
                image.wrapMode = TextureWrapMode.Clamp;
                for (int mip = 0; mip < image.mipmapCount; mip++)
                {
                    int width = Math.Max(1, image.width >> mip);
                    int height = Math.Max(1, image.height >> mip);
                    var pixels = new Color32[width * height];
                    for (int i = 0; i < pixels.Length; i++)
                    {
                        // The two-texel mip starts at t = .4 so that its
                        // bilinear interval also stays on one side of the bend.
                        float t = (i % width + .8f) / width;
                        float r = .18f + .72f * t;
                        var c = mode == 0 ? new Color(r, .24f, .52f) :
                            mode == 1 ? new Color(.52f, .24f, r) :
                            new Color(.12f + .8f * Math.Max(0, r - .468f), .24f, .52f);
                        pixels[i] = c.gamma;
                    }
                    image.SetPixels32(pixels, mip);
                }
                image.Apply(false);
                return image;
            }
            var inputs = new[] { Ramp(0), Ramp(1), Ramp(2) };
            long budget = inputs.Sum(TextureSelection.Size);
            Assert.That(LearnedLayout.Plan(inputs, budget, 1, TextureQuality.Balanced, false, metrics), Is.Null);
            var plan = LearnedLayout.Plan(inputs, budget, 1, TextureQuality.Balanced, true, metrics);
            Assert.That(plan, Is.Not.Null);
            Assert.That(plan.Label, Is.EqualTo("ReLU"));
            Assert.That(plan.Cost.RelativeSampleCost, Is.EqualTo(1 + .18 + .76).Within(.0001));
            var reader = TestDecoder(plan, Own(plan.CreateImage()));
            for (int i = 0; i < inputs.Length; i++) CompareOnGpu(reader, inputs[i], i, .1f);

            // Repeating the ramp blends the two extrema across the seam.
            // The nonlinear transform cannot reproduce that interpolation.
            foreach (var image in inputs) image.wrapMode = TextureWrapMode.Repeat;
            Assert.That(LearnedLayout.Plan(inputs, budget, 1, TextureQuality.Balanced, true, metrics), Is.Null);
        }

        // The same dark/light pattern occurs both inside and outside an
        // accent. The color of a single source texel cannot identify the
        // other colorway in either direction. Aligned blocks let one RGB
        // texture store the three independent signals without rounding.
        private Texture2D Accent(TextureFormat format, bool alternate, bool changeTailAlpha = false, bool subtle = false)
        {
            RequireD3D();
            if (QualitySettings.activeColorSpace != ColorSpace.Linear || !SystemInfo.SupportsTextureFormat(format))
                Assert.Ignore("Requires native sRGB BC texture support.");
            var image = Own(new Texture2D(512, 256, format, true, false));
            image.filterMode = FilterMode.Trilinear;
            image.anisoLevel = 1;
            image.wrapMode = TextureWrapMode.Mirror;
            image.mipMapBias = -.125f;
            for (int mip = 0; mip < image.mipmapCount; mip++)
            {
                int cols = (Math.Max(1, image.width >> mip) + 3) / 4;
                int rows = (Math.Max(1, image.height >> mip) + 3) / 4;
                int stride = format == TextureFormat.DXT5 ? 16 : 8;
                var bytes = new byte[cols * rows * stride];
                for (int y = 0; y < rows; y++)
                for (int x = 0; x < cols; x++)
                {
                    int start = (x + y * cols) * stride;
                    if (format == TextureFormat.DXT5)
                    {
                        bytes[start] = (byte)(132 + mip);
                        if (changeTailAlpha && mip == image.mipmapCount - 1) bytes[start]++;
                        start += 8;
                    }
                    bool red = ((x + mip) & 1) == 0;
                    if (alternate && (subtle ? (x & 63) == 17 : (x & 14) == 6)) red = !red;
                    int redBits = subtle ? (red ? 19 : 15) : (red ? 31 : 0);
                    int color = (redBits << 11) | ((y & 1) == 1 ? 0x07e0 : 0);
                    bytes[start] = (byte)color;
                    bytes[start + 1] = (byte)(color >> 8);
                }
                image.SetPixelData(bytes, mip);
            }
            image.Apply(false);
            return image;
        }

        [Test]
        public void SubtleTrimOnRepeatedFabricKeepsItsLocalContrast()
        {
            var a = Accent(TextureFormat.DXT1, false, subtle: true);
            var b = Accent(TextureFormat.DXT1, true, subtle: true);
            var plan = LearnedLayout.Plan(new[] { a, b }, TextureSelection.Size(a) * 2, 1,
                TextureQuality.High, false, metrics);
            Assert.That(plan?.Label, Is.EqualTo("Joint colors"));
            var reader = TestDecoder(plan, Own(plan.CreateImage()));
            CompareOnGpu(reader, a, 0, .025f);
            CompareOnGpu(reader, b, 1, .025f);
        }

        [TestCase(TextureFormat.DXT1)]
        [TestCase(TextureFormat.DXT5)]
        public void SharedAccentSurvivesHardwareFilteringAndPreservesAlpha(TextureFormat format)
        {
            var a = Accent(format, false);
            var b = Accent(format, true);
            var inputs = new[] { a, b };
            long bytes = TextureSelection.Size(a) * 2;
            var original = a.GetRawTextureData();
            var plan = SamplingPlanner.Choose(inputs, bytes, TextureQuality.High, true, false,
                new[] { TextureChannels.All, TextureChannels.All }, metrics, false);
            Assert.That(plan, Is.TypeOf<LearnedLayout>());
            Assert.That(plan.Label, Is.EqualTo("Joint colors"));
            var image = Own(plan.CreateImage());
            Assert.That(image.format, Is.EqualTo(format));
            Assert.That(image.streamingMipmaps, Is.True);
            Assert.That(image.mipmapCount, Is.EqualTo(a.mipmapCount));
            Assert.That(image.wrapMode, Is.EqualTo(a.wrapMode));
            Assert.That(image.mipMapBias, Is.EqualTo(a.mipMapBias));
            Assert.That(TextureSelection.Size(image), Is.EqualTo(bytes / 2).And.EqualTo(plan.Cost.Bytes));
            var decoder = TestDecoder(plan, image);
            CompareOnGpu(decoder, a, 0, .005f);
            CompareOnGpu(decoder, b, 1, .005f);
            Assert.That(a.GetRawTextureData(), Is.EqualTo(original));
            if (format == TextureFormat.DXT5)
            {
                var generated = image.GetRawTextureData();
                for (int i = 0; i < original.Length; i += 16)
                    if (!original.AsSpan(i, 8).SequenceEqual(generated.AsSpan(i, 8)))
                        Assert.Fail("BC3 alpha changed at block " + i / 16);
            }
        }

        [Test]
        public void SharedAccentHonorsPermissionSamplersAndRetiredBytes()
        {
            var a = Accent(TextureFormat.DXT1, false);
            var b = Accent(TextureFormat.DXT1, true);
            var pair = new[] { a, b };
            long bytes = TextureSelection.Size(a);
            Assert.That(SamplingPlanner.Choose(pair, 2 * bytes, TextureQuality.Balanced, false), Is.Null);
            Assert.That(LearnedLayout.Plan(pair, bytes, 1, TextureQuality.Balanced, true, metrics), Is.Null);
            b.wrapModeV = TextureWrapMode.Clamp;
            Assert.That(LearnedLayout.Plan(pair, 2 * bytes, 1, TextureQuality.Balanced, true, metrics), Is.Null);
            b.wrapModeV = a.wrapModeV;
            a.filterMode = b.filterMode = FilterMode.Point;
            Assert.That(LearnedLayout.Plan(pair, 2 * bytes, 1, TextureQuality.Balanced, true, metrics), Is.Null);
        }

        [Test]
        public void SharedAccentRejectsEvenASingleAlphaStepInTheSmallestMip()
        {
            var a = Accent(TextureFormat.DXT5, false);
            var b = Accent(TextureFormat.DXT5, true, true);
            Assert.That(LearnedLayout.Plan(new[] { a, b }, 2 * TextureSelection.Size(a), 1,
                TextureQuality.Compact, true, metrics), Is.Null);
        }
    }
}
