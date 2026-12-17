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
        private Texture2D ThinMask(int amplitude = 27, int width = 5)
        {
            if (QualitySettings.activeColorSpace != ColorSpace.Linear ||
                SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11 ||
                !SystemInfo.SupportsTextureFormat(TextureFormat.DXT1))
                Assert.Ignore("Requires a linear D3D11 editor with BC1.");
            var image = Make(512,512,(x,y) =>
            {
                int offset = (int)Math.Round(amplitude*Math.Sin(2*Math.PI*y/128));
                return (x+offset+512)%512 < width ? Color.white : Color.black;
            });
            image.wrapMode = TextureWrapMode.Repeat;
            EditorUtility.CompressTexture(image,TextureFormat.DXT1,TextureCompressionQuality.Best);
            image.Apply(false,false);
            return image;
        }

        [Test]
        public void OnlyVerifiedBlendWeightsCanRefitTheirEndpoints()
        {
            var image = ThinMask();
            var features = metrics.Features(image,TextureMeaning.Data);
            var readers = new SurfaceConsumers();
            readers.Add(false,false,TextureChannels.All,SurfaceHint.BlendWeight);
            var profile = readers.Profile(image);
            bool Can(SurfaceProfile role, bool inferred = false, BuildTarget target = BuildTarget.StandaloneWindows64)
                => BlendWeightRefit.Eligible(image,target,role,features,inferred);

            Assert.That(Can(profile),Is.True);
            Assert.That(Can(profile,true),Is.False);
            Assert.That(Can(profile,target: BuildTarget.Android),Is.False);
            Assert.That(Can(profile,target: BuildTarget.iOS),Is.False);
            readers.Add(false,false,TextureChannels.All,SurfaceHint.Mask);
            Assert.That(Can(readers.Profile(image)),Is.False);
            image.wrapModeU = TextureWrapMode.Clamp;
            Assert.That(Can(profile),Is.False);
            image.wrapModeU = TextureWrapMode.Repeat;
            image.filterMode = FilterMode.Point;
            Assert.That(Can(profile),Is.False);
            image.filterMode = FilterMode.Bilinear;
            image.mipMapBias = 1;
            Assert.That(Can(profile),Is.False);
        }

        [TestCase(10,10.5,true)]
        [TestCase(10,12.7,false)]
        [TestCase(990,992.7,false)]
        [TestCase(0,0,true)]
        [TestCase(0,.01,false)]
        [TestCase(1000,999.99,false)]
        [TestCase(10,double.NaN,false)]
        public void MaskRefitProtectsTheMinorityWeight(double original, double proposed, bool approved)
        {
            Assert.That(BlendWeightRefit.Balanced(original,proposed,1000),Is.EqualTo(approved));
        }

        [Test]
        public void AThinCurveCrossingTheRepeatSeamCanRecoverItsBoundary()
        {
            var image = ThinMask();
            var source = TextureMipChain.Read(image);
            var original = image.GetRawTextureData<byte>().ToArray();
            const TextureQuality q = TextureQuality.Balanced;
            const TextureMeaning m = TextureMeaning.Data;
            var raw = Own(source.CopyFrom(2));
            var initial = metrics.Error(image,raw,m,0,0,.5f);
            Assert.That(BlendWeightRefit.NearBoundary(initial,q,2),Is.True);
            var readers = new SurfaceProfile(SurfaceRole.Mask,false,blendWeight: true);
            var result = Own(TextureSelection.Select(metrics,image,q,m,true,.5f,
                BuildTarget.StandaloneWindows64,out var score,TextureChannels.All,readers));
            Assert.That(result,Is.Not.Null);
            Assert.That(result.width,Is.EqualTo(128));
            Assert.That(result.format,Is.EqualTo(TextureFormat.DXT1));
            Assert.That(score.Risk,Is.InRange(0f,1f));
            Assert.That(result.GetPixelData<byte>(0).ToArray(),Is.Not.EqualTo(raw.GetPixelData<byte>(0).ToArray()));
            var fitted = metrics.Error(image,result,m,0,0,.5f);
            Assert.That(fitted.LostBoundary,Is.LessThan(initial.LostBoundary));
            Assert.That(fitted.LostBoundary,Is.LessThanOrEqualTo(.28f));
            Assert.That(metrics.Error(image,result,m,2,0,.5f).Risk(q,m),Is.LessThanOrEqualTo(1f));
            Assert.That(image.GetRawTextureData<byte>().ToArray(),Is.EqualTo(original));
            for (int i = 1; i < raw.mipmapCount; i++)
                Assert.That(result.GetPixelData<byte>(i).ToArray(),Is.EqualTo(raw.GetPixelData<byte>(i).ToArray()));

            var before = raw.GetPixelData<uint>(0);
            var after = result.GetPixelData<uint>(0);
            for (int i = 0; i < before.Length; i += 2)
            {
                if (before[i+1] != after[i+1]) Assert.Fail($"Block {i/2} changed its selectors.");
                if (((before[i]&65535) <= (before[i]>>16)) != ((after[i]&65535) <= (after[i]>>16)))
                    Assert.Fail($"Block {i/2} changed its palette mode.");
            }
        }

        [Test]
        public void AFailedRefitKeepsTheHigherResolutionAndDoesNotMutateTheInput()
        {
            var image = ThinMask(18,4);
            var before = image.GetRawTextureData<byte>().ToArray();
            var trial = Own(TextureSelection.Select(metrics,image,TextureQuality.Balanced,TextureMeaning.Data,
                true,.5f,BuildTarget.StandaloneWindows64,out _,TextureChannels.All,
                new SurfaceProfile(SurfaceRole.Mask,false,blendWeight: true)));
            Assert.That(trial == null || trial.width >= 256,Is.True);
            Assert.That(image.GetRawTextureData<byte>().ToArray(),Is.EqualTo(before));
        }
    }
}
