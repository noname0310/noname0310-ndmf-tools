using System;
using Noname.AvatarTools.Materials;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace Noname.AvatarTools.Tenor.Tests
{
    internal sealed partial class TextureMetricsTests
    {
        private Texture2D CutoutStripe(float width, float amplitude = 5)
        {
            if (QualitySettings.activeColorSpace != ColorSpace.Linear ||
                SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11 ||
                !SystemInfo.SupportsTextureFormat(TextureFormat.DXT5))
                Assert.Ignore("Requires a linear D3D11 editor with BC3.");
            var image = Make(512,512,(x,y) =>
            {
                double bend = amplitude * Math.Sin(2 * Math.PI * y / 128);
                float distance = Mathf.Abs(Mathf.Repeat((float)(x + bend),128) - 64);
                float alpha = Mathf.Clamp01(distance - .5f * width + .5f);
                return new Color(.3f,.4f,.5f,alpha);
            },false);
            image.wrapMode = TextureWrapMode.Repeat;
            EditorUtility.CompressTexture(image,TextureFormat.DXT5,TextureCompressionQuality.Best);
            image.Apply(false,false);
            return image;
        }

        [Test]
        public void CutoutSearchRequiresOneStaticCutAndKnownColorSampling()
        {
            var source = CutoutStripe(2.45f);
            bool Allows(AlphaThresholds cuts, bool inferred = false, bool primary = true,
                TextureChannels read = TextureChannels.All, BuildTarget target = BuildTarget.StandaloneWindows64)
                => CutoutRefit.Eligible(source, target, new SurfaceProfile(SurfaceRole.Color,primary),
                    TextureMeaning.Color, read, cuts, inferred);
            Assert.That(Allows(.45f), Is.True);
            Assert.That(Allows(AlphaThresholds.All), Is.False);
            Assert.That(Allows(((AlphaThresholds).5f).With(.25f)), Is.False);
            Assert.That(Allows(.5f,inferred:true), Is.False);
            Assert.That(Allows(.5f,read:TextureChannels.Rgb), Is.False);
            Assert.That(Allows(.5f,primary:false), Is.False);
            Assert.That(Allows(.5f,target:BuildTarget.Android), Is.False);
            source.wrapModeU = TextureWrapMode.Clamp;
            Assert.That(Allows(.5f), Is.False);
            source.wrapModeU = TextureWrapMode.Repeat;
            source.filterMode = FilterMode.Trilinear;
            Assert.That(Allows(.5f), Is.False);
        }

        [Test]
        public void FixedCutoutCandidatePreservesColorBlocksAndEverySmallerMip()
        {
            var image = CutoutStripe(2.45f);
            var profile = new SurfaceProfile(SurfaceRole.Color,true);
            const TextureQuality q = TextureQuality.Balanced;
            const TextureMeaning meaning = TextureMeaning.Color;
            var sourceBytes = image.GetRawTextureData();
            Texture2D Select(bool cut) => Own(TextureSelection.Select(metrics,image,q,meaning,true,.5f,
                BuildTarget.StandaloneWindows64,out _,TextureChannels.All,profile,fixedCutout:cut));
            var before = metrics.Error(image,image,meaning,0,1,.5f);
            Assert.That(before.LosesCoverage(q), Is.True);
            Assert.That(Select(false), Is.Null);
            var fit = Select(true);
            Assert.That(fit, Is.Not.Null);
            Assert.That(fit.width, Is.EqualTo(image.width / 2));
            var after = metrics.Error(image,fit,meaning,0,0,.5f);
            Assert.That(after.LostCoverage, Is.LessThan(before.LostCoverage));
            Assert.That(after.LosesCoverage(q), Is.False);
            Assert.That(metrics.Error(image,fit,meaning,1,0,.5f).Risk(q,meaning), Is.LessThanOrEqualTo(1));
            var old = image.GetPixelData<uint>(1);
            var next = fit.GetPixelData<uint>(0);
            Assert.That(old.Length, Is.EqualTo(next.Length));
            for (int i = 0; i < old.Length; i += 4)
                if (old[i+2] != next[i+2] || old[i+3] != next[i+3])
                    Assert.Fail("The color word changed.");
            for (int level = 1; level < fit.mipmapCount; level++)
                CollectionAssert.AreEqual(image.GetPixelData<uint>(level+1).ToArray(),fit.GetPixelData<uint>(level).ToArray());
            CollectionAssert.AreEqual(sourceBytes,image.GetRawTextureData());
        }

        [Test]
        public void ThinCutoutsStillFailTheOriginalErrorBudget()
        {
            var image = CutoutStripe(1.75f,31);
            var result = Own(TextureSelection.Select(metrics,image,TextureQuality.Balanced,TextureMeaning.Color,
                true,.5f,BuildTarget.StandaloneWindows64,out _,TextureChannels.All,
                new SurfaceProfile(SurfaceRole.Color,true),fixedCutout:true));
            Assert.That(result, Is.Null);
        }
    }
}
