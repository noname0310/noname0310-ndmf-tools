using System;
using Noname.AvatarTools.Materials;
using NUnit.Framework;
using UnityEngine;

namespace Noname.AvatarTools.Tenor.Tests
{
    internal sealed partial class TextureMetricsTests
    {
        [TestCase(TextureFormat.DXT1, BlockPaletteFit.Weights.Fractional)]
        [TestCase(TextureFormat.DXT5, BlockPaletteFit.Weights.Fractional)]
        [TestCase(TextureFormat.DXT1, BlockPaletteFit.Weights.FixedPoint)]
        [TestCase(TextureFormat.DXT5, BlockPaletteFit.Weights.FixedPoint)]
        public void RefittingNativeMipPreservesOtherLevelsAndSourceSamples(
            TextureFormat format, BlockPaletteFit.Weights weights)
        {
            if (!SystemInfo.SupportsTextureFormat(format) || !BitConverter.IsLittleEndian)
                Assert.Ignore("Requires native BC support.");
            var image = Own(new Texture2D(16,8,format,true,true));
            var words = image.GetRawTextureData<uint>();
            for (int i = 0; i < words.Length; i++) words[i] = 0;
            image.Apply(false, false);
            var original = image.GetRawTextureData<byte>().ToArray();
            var samples = new uint[32];
            for (int i = 0; i < samples.Length; i++)
            {
                if (format == TextureFormat.DXT1)
                    samples[i] = (i&3) == 0 ? 0U : (i&3) == 2 ? 0xff000000U : 0xffffffffU;
                else
                    samples[i] = ((uint)(i%4)*85 << 24) | ((i&1) != 0 ? 0xffffffU : 0);
            }
            var snapshot = (uint[])samples.Clone();
            Assert.That(BlockPaletteFit.TryRefit(image,1,samples,.5f,weights),Is.True);
            Assert.That(samples,Is.EqualTo(snapshot));

            int start = image.GetPixelData<byte>(0).Length;
            int end = start + image.GetPixelData<byte>(1).Length;
            var actual = image.GetRawTextureData<byte>();
            for (int i = 0; i < original.Length; i++)
                if (i < start || i >= end)
                    Assert.That(actual[i],Is.EqualTo(original[i]));

            var reference = Own(new Texture2D(8,4,TextureFormat.RGBA32,false,true));
            reference.SetPixelData(samples,0);
            reference.Apply(false,false);
            var error = metrics.Error(reference,image,TextureMeaning.Data,0,1,.5f,TextureChannels.All);
            Assert.That(error.Coverage, Is.Zero);
            Assert.That(error.Boundaries, Is.Zero);
            Assert.That(error.Peak, Is.LessThan(.06f));
        }

        [TestCase(TextureFormat.DXT1)]
        [TestCase(TextureFormat.DXT5)]
        public void BlockPaletteTailClampsPaddingAndRejectsIncompleteMips(TextureFormat format)
        {
            if (!SystemInfo.SupportsTextureFormat(format) || !BitConverter.IsLittleEndian)
                Assert.Ignore("Requires native BC support.");
            var image = Own(new Texture2D(8,4,format,true,true));
            var last = image.mipmapCount-1;
            var input = new uint[] { 0xffffffffU };
            Assert.That(BlockPaletteFit.TryRefit(image,last-1,input,.5f),Is.False);
            Assert.That(BlockPaletteFit.TryRefit(image,last+1,input,.5f),Is.False);
            Assert.That(BlockPaletteFit.TryRefit(image,last,input,.5f),Is.True);
            var expected = Own(new Texture2D(1,1,TextureFormat.RGBA32,false,true));
            expected.SetPixelData(input,0);
            expected.Apply(false,false);
            Assert.That(metrics.Error(expected,image,TextureMeaning.Data,0,last,.5f,TextureChannels.All).Peak,Is.Zero);
            Assert.That(BlockPaletteFit.TryRefit(expected,0,input,.5f),Is.False);
        }
    }
}
